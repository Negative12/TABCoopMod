using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Runtime.CompilerServices;
using DXVision;
using HarmonyLib;
using TABCoopMod.Core;
using TABCoopMod.Sync;
using ZX;

namespace TABCoopMod.Patches
{
    /// <summary>
    /// Phase 4 M4 N-stream swarm dispatching, late-wave lag-control compression,
    /// deterministic merge/pass-through routing, and CUnitGenerator target tagging.
    ///
    /// Hook chain:
    ///   1. ZXLevelEvent.#=zUMCW0sQ=()        -> Countdown periodic swarms: one stream per alive player, each
    ///                                           stream's edge drawn per wave from all 4 borders weighted by
    ///                                           distance rank (40/30/20/10; Waves 1-2 distinct & limited to
    ///                                           the 2 nearest edges, Wave 3+ 75% split / 20% 2-merge /
    ///                                           5% 3-merge). Roaming waves keep vanilla "N & S & E & W".
    ///   2. ZXLevelEvent.#=zHI6D76EGh68R()    -> Compress late/FinalSwarm T1/T2 overflow past per-stream
    ///                                           unit cap (850 periodic / 1400 FinalSwarm) into
    ///                                           tendency-weighted elites (7:1) + ZombieMutants (180:1)
    ///                                           (+1 ZombieGiant on FinalSwarm).
    ///   3. ZXLevelEvent.#=zrITPs$A=()        -> Open/close dispatch context around GenerationRequest queue.
    ///   4. CUnitGenerator.#=zERrxnH$byRKd()  -> Map request IDEvent -> targetPid & adjust GenerationSpeed
    ///                                           when merged or late-compressed.
    ///   5. CUnitGenerator.#=zzHXxhbjNa0Zf()  -> Tag newly created Zombies with targetPid before AddToScene().
    /// </summary>
    internal static class MultiWaveSwarmContext
    {
        internal sealed class PlannedDispatch
        {
            public readonly List<object> Generators = new List<object>();
            public readonly List<byte> TargetPids = new List<byte>();
            public readonly List<string> EdgeDirs = new List<string>();
            public int MergeFactor = 1;
            public bool IsMerged => MergeFactor > 1;
            public bool IsLateCompressed;
            public byte SwarmPidMask;
        }

        private static readonly object _sync = new object();
        private static ConditionalWeakTable<object, PlannedDispatch> _plannedByEvent =
            new ConditionalWeakTable<object, PlannedDispatch>();

        [ThreadStatic]
        private static object _activeTriggerEvent;

        [ThreadStatic]
        private static PlannedDispatch _activeTriggerPlan;

        [ThreadStatic]
        private static Dictionary<object, int> _activeBeforeRequestCounts;

        [ThreadStatic]
        private static bool _activeLateCompressed;

        // Observable telemetry for automated M4 verification & logs
        public static int TotalStreamsDispatched { get; private set; }
        public static int TotalMergedWaves { get; private set; }
        public static int TotalCompressedWaves { get; private set; }
        public static int TotalCompressedMutants { get; private set; }
        public static int TotalCompressedGiants { get; private set; }
        public static string LastDispatchSummary { get; private set; } = string.Empty;

        public static bool IsActive =>
            FactionOwnershipTracker.IsModCreatedLevel &&
            (CoopSessionManager.IsMultiFactionActive ||
             (FactionOwnershipTracker.IsInitialized && FactionOwnershipTracker.ActivePlayerCount >= 2));

        public static bool IsArchonBalancedPlusActive =>
            FactionOwnershipTracker.IsModCreatedLevel &&
            !IsActive &&
            ResolveEffectiveBalancePreset() == CoopBalancePreset.BalancedPlus;

        internal static bool IsPeriodicWavePinningActive =>
            IsActive ||
            (FactionOwnershipTracker.IsModCreatedLevel && ResolveEffectiveBalancePreset() != CoopBalancePreset.Vanilla);

        public static void Reset()
        {
            lock (_sync)
            {
                _plannedByEvent = new ConditionalWeakTable<object, PlannedDispatch>();
                TotalStreamsDispatched = 0;
                TotalMergedWaves = 0;
                TotalCompressedWaves = 0;
                TotalCompressedMutants = 0;
                TotalCompressedGiants = 0;
                LastDispatchSummary = string.Empty;
            }
            _activeTriggerEvent = null;
            _activeTriggerPlan = null;
            _activeBeforeRequestCounts = null;
            _activeLateCompressed = false;
        }

        /// <summary>
        /// Collects participating player slots (1..3) that currently have a healthy, uninfected CommandCenter.
        /// Used by custom-map choice/reward systems; periodic swarm dispatching uses
        /// <see cref="CollectSwarmPlayerSlots"/> so base infection does not shrink waves.
        /// </summary>
        internal static List<byte> CollectAlivePlayerSlots(out byte aliveMask)
        {
            var alivePids = new List<byte>(3);
            byte mask = 0;
            for (byte pid = 1; pid <= 3; pid++)
            {
                if (FactionOwnershipTracker.GetAliveCommandCentersForPlayer(pid).Count > 0)
                {
                    alivePids.Add(pid);
                    mask |= (byte)(1 << pid);
                }
            }
            if (alivePids.Count == 0)
            {
                alivePids.Add(1);
                mask = (byte)(1 << 1);
            }
            aliveMask = mask;
            return alivePids;
        }

        /// <summary>
        /// Collects all participating player slots (1..3) for swarm wave dispatching, keeping stream count
        /// and spawn edges unchanged even if a CommandCenter is currently infected or destroyed.
        /// Zombies targeting a fallen CommandCenter are redirected to surviving bases in
        /// <see cref="FactionOwnershipTracker.PickTargetCommandCenterForZombie"/>.
        /// </summary>
        internal static List<byte> CollectSwarmPlayerSlots(out byte swarmMask)
        {
            var swarmPids = FactionOwnershipTracker.GetSwarmParticipatingSlotsSorted();
            byte mask = 0;
            for (int i = 0; i < swarmPids.Count; i++)
            {
                byte pid = swarmPids[i];
                if (pid >= 1 && pid <= 3)
                    mask |= (byte)(1 << pid);
            }
            if (swarmPids.Count == 0)
            {
                swarmPids.Add(1);
                mask = (byte)(1 << 1);
            }
            swarmMask = mask;
            return swarmPids;
        }

        /// <summary>
        /// Invalidates pre-cached single/multi-stream dispatch plans and ZXLevelEvent generator lists
        /// when an explicit reset or re-selection is requested.
        /// </summary>
        public static void InvalidateCachedSwarmPlans()
        {
            lock (_sync)
            {
                _plannedByEvent = new ConditionalWeakTable<object, PlannedDispatch>();
            }
            try
            {
                var events = GameBridge.GetCurrentLevelEvents();
                if (events == null) return;
                foreach (object ev in events)
                {
                    if (ev == null) continue;
                    bool isPeriodic = GameBridge.IsLevelEventPeriodicSwarm(ev, out bool isFinal, out _, out bool attackCc, out _);
                    if (isPeriodic && !isFinal && attackCc)
                        GameBridge.SetLevelEventCurrentGenerators(ev, null);
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[M4Swarm] InvalidateCachedSwarmPlans error: {ex.Message}");
            }
        }

        internal static bool IsPickingCurrentTriggerWave(object levelEvent)
        {
            return levelEvent != null
                && ReferenceEquals(_activeTriggerEvent, levelEvent)
                && _activeTriggerPlan == null;
        }

        internal static void SetPlannedDispatch(object levelEvent, PlannedDispatch plan)
        {
            if (levelEvent == null || plan == null) return;
            lock (_sync)
            {
                _plannedByEvent.Remove(levelEvent);
                _plannedByEvent.Add(levelEvent, plan);
            }
            // Capture ONLY the first generator-selection inside #=zrITPs$A=() (line 1760),
            // never the end-of-method lookahead (line 1813) that prepares the next wave.
            if (ReferenceEquals(_activeTriggerEvent, levelEvent) && _activeTriggerPlan == null)
            {
                _activeTriggerPlan = plan;
            }
        }

        internal static PlannedDispatch GetPlannedDispatch(object levelEvent)
        {
            if (levelEvent == null) return null;
            lock (_sync)
            {
                return _plannedByEvent.TryGetValue(levelEvent, out var plan) ? plan : null;
            }
        }

        private static PropertyInfo _propUnitGenRequests;

        private static IList GetGeneratorRequests(object unitGen)
        {
            if (unitGen == null) return null;
            if (_propUnitGenRequests == null)
                _propUnitGenRequests = AccessTools.Property(unitGen.GetType(), "Requests");
            return _propUnitGenRequests?.GetValue(unitGen) as IList;
        }

        internal const int CompactPeriodicDispersion = 2;

        internal static Dictionary<object, int> SnapshotEdgeGeneratorRequestCounts()
        {
            var counts = new Dictionary<object, int>();
            var allGens = GameBridge.GetAllEdgeUnitGenerators();
            if (allGens == null) return counts;
            foreach (object g in allGens)
            {
                if (g == null) continue;
                var reqs = GetGeneratorRequests(g);
                counts[g] = reqs != null ? reqs.Count : 0;
            }
            return counts;
        }

        private static bool IsBorderStripGenerator(object unitGen, out DXEntity genEntity, out string genName)
        {
            genEntity = (unitGen as DXComponent)?.Entity;
            genName = GameBridge.GetUnitGeneratorName(unitGen) ?? string.Empty;
            if (genEntity == null) return false;
            if (genName == "N" || genName == "S" || genName == "E" || genName == "W"
                || genName == "NE" || genName == "NW" || genName == "SE" || genName == "SW")
            {
                return true;
            }
            RectangleF area = genEntity.Area;
            return area.Width > 6f || area.Height > 6f;
        }

        private static int MixPeriodicSpawnSeed(int baseSeed, int attempt)
        {
            uint z = unchecked((uint)baseSeed + (uint)attempt * 0x9E3779B9u);
            z ^= z >> 16;
            z *= 0x85EBCA6Bu;
            z ^= z >> 13;
            z *= 0xC2B2AE35u;
            z ^= z >> 16;
            return unchecked((int)z);
        }

        private static float DeterministicUnitFloat(int seed, uint salt)
        {
            uint z = unchecked((uint)seed ^ salt);
            z ^= z >> 16;
            z *= 0x85EBCA6Bu;
            z ^= z >> 13;
            z *= 0xC2B2AE35u;
            z ^= z >> 16;
            return (z >> 8) * (1.0f / 16777216.0f);
        }

        /// <summary>
        /// Computes a deterministic compact spawn box inside <paramref name="area"/> purely from
        /// <paramref name="seed"/> without invoking DXRandom (which ScopedEntityRngIsolationPatch
        /// overrides per-tick inside CUnitGenerator.Update).
        /// </summary>
        internal static RectangleF ComputePinnedSceneBox(RectangleF area, int dispersion, int seed)
        {
            RectangleF box = area;
            box.Width = Math.Min(box.Width, dispersion);
            box.Height = Math.Min(box.Height, dispersion);
            RectangleF r2 = area.Enlarge((0f - box.Width) / 2f, (0f - box.Height) / 2f);
            r2.Width = Math.Max(0f, r2.Width);
            r2.Height = Math.Max(0f, r2.Height);
            float u = DeterministicUnitFloat(seed, 0xA341316Cu);
            float v = DeterministicUnitFloat(seed, 0xC8013EA4u);
            PointF sceneCenter = new PointF(r2.Left + u * r2.Width, r2.Top + v * r2.Height);
            return box.SetCenter(sceneCenter);
        }

        private static bool IsArea3x3AvailableWithMask(Point center, uint blockMask)
        {
            if (!DXWorldGrid.ExistCell(center, 2))
                return false;
            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dy = -1; dy <= 1; dy++)
                {
                    if (!DXWorldGrid.IsCellAvailable(center.X + dx, center.Y + dy, blockMask))
                        return false;
                }
            }
            return true;
        }

        private static bool TryGetBaseConnectivityContext(
            uint blockMask,
            out int[] compIds,
            out int width,
            out int height,
            out HashSet<int> reachableCompIds)
        {
            compIds = null;
            width = 0;
            height = 0;
            reachableCompIds = null;

            var ccs = GameBridge.GetAllCommandCenters();
            if (ccs == null || ccs.Count == 0)
                return false;

            var seeds = new List<Point>(ccs.Count * 16);
            for (int i = 0; i < ccs.Count; i++)
            {
                DXEntity cc = ccs[i];
                if (cc == null || cc.Disposed) continue;
                Rectangle area = cc.CellArea;
                if (area.Width > 0 && area.Height > 0)
                {
                    for (int x = area.Left - 1; x <= area.Right; x++)
                    {
                        seeds.Add(new Point(x, area.Top - 1));
                        seeds.Add(new Point(x, area.Bottom));
                    }
                    for (int y = area.Top; y < area.Bottom; y++)
                    {
                        seeds.Add(new Point(area.Left - 1, y));
                        seeds.Add(new Point(area.Right, y));
                    }
                }
                else
                {
                    seeds.Add(cc.Cell);
                }
            }

            if (seeds.Count == 0)
                return false;

            // Exclude OutsideMap and player-built Structure bits so border wave boxes and player walls
            // never falsely mark a valid exterior approach lane as permanently disconnected.
            uint geoMask = (blockMask & ~((uint)ZXBlockMask.OutsideMap | (uint)ZXBlockMask.Structure)) | (uint)ZXBlockMask.Geography;
            return Determinism.DeterministicPathfindingPatch.TryCollectReachableComponentIds(
                1,
                geoMask,
                seeds,
                out compIds,
                out width,
                out height,
                out reachableCompIds);
        }

        private static int ScoreSpawnBoxForSeed(
            RectangleF area,
            bool isWorldCoords,
            int dispersion,
            uint blockMask,
            int candidateSeed,
            int[] compIds,
            int compW,
            int compH,
            HashSet<int> ccCompIds,
            out bool centerClear3x3,
            out bool centerReachable,
            out int reachableSamples,
            out PointF worldCenter)
        {
            RectangleF box = ComputePinnedSceneBox(area, dispersion, candidateSeed);
            PointF sceneCenter = box.GetCenter();

            worldCenter = isWorldCoords ? sceneCenter : DXWorldGrid.WorldPointFromScenePoint(sceneCenter);
            Point centerCell = DXWorldGrid.CellFromPoint(worldCenter);
            centerClear3x3 = IsArea3x3AvailableWithMask(centerCell, blockMask);
            bool hasConn = ccCompIds != null && ccCompIds.Count > 0;
            centerReachable = !hasConn || Determinism.DeterministicPathfindingPatch.IsCellInAnyComponent(
                compIds, compW, compH, centerCell.X, centerCell.Y, ccCompIds);

            int openCount = 0;
            reachableSamples = 0;
            for (int iu = 0; iu < 5; iu++)
            {
                float sx = box.Left + box.Width * ((iu + 0.5f) * 0.2f);
                for (int iv = 0; iv < 5; iv++)
                {
                    float sy = box.Top + box.Height * ((iv + 0.5f) * 0.2f);
                    PointF wp = isWorldCoords ? new PointF(sx, sy) : DXWorldGrid.WorldPointFromScenePoint(new PointF(sx, sy));
                    Point wc = DXWorldGrid.CellFromPoint(wp);
                    if (DXWorldGrid.ExistCell(wc, 1) && DXWorldGrid.IsCellAvailable(wc, blockMask))
                    {
                        openCount++;
                        if (!hasConn || Determinism.DeterministicPathfindingPatch.IsCellInAnyComponent(
                            compIds, compW, compH, wc.X, wc.Y, ccCompIds))
                        {
                            reachableSamples++;
                        }
                    }
                }
            }
            return openCount;
        }

        internal static int ResolveWalkablePeriodicSpawnSeed(
            DXEntity genEntity,
            int dispersion,
            uint blockMask,
            int baseSeed,
            out PointF chosenWorldCenter,
            out int bestOpenSamples)
        {
            bool isWorld = genEntity.Template != null
                && genEntity.Template.DrawingLayer != DXEntityTemplate.TypeOfDrawingLayer.Object;
            RectangleF area = genEntity.Area;
            if (blockMask == 0u) blockMask = 1u;

            bool hasConn = TryGetBaseConnectivityContext(
                blockMask,
                out int[] compIds,
                out int compW,
                out int compH,
                out HashSet<int> ccCompIds);

            int bestSeed = baseSeed;
            int bestRank = -1;
            bestOpenSamples = 0;
            chosenWorldCenter = isWorld ? area.GetCenter() : DXWorldGrid.WorldPointFromScenePoint(area.GetCenter());

            const int maxAttempts = 256;
            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                int candSeed = attempt == 0 ? baseSeed : MixPeriodicSpawnSeed(baseSeed, attempt);
                int open = ScoreSpawnBoxForSeed(
                    area,
                    isWorld,
                    dispersion,
                    blockMask,
                    candSeed,
                    compIds,
                    compW,
                    compH,
                    ccCompIds,
                    out bool clear3,
                    out bool centerReachable,
                    out int reachableOpen,
                    out PointF wc);
                int rank = hasConn
                    ? (centerReachable ? 1000 : 0) + (clear3 ? 100 : 0) + reachableOpen * 2 + open
                    : (clear3 ? 100 : 0) + open;
                if (rank > bestRank)
                {
                    bestRank = rank;
                    bestSeed = candSeed;
                    bestOpenSamples = open;
                    chosenWorldCenter = wc;
                }
                if (clear3 && (!hasConn ? open >= 22 : (centerReachable && reachableOpen >= 22)))
                    return candSeed;
            }
            return bestSeed;
        }

        internal static bool TryGetBaseConnectivityForUnitSpawn(
            uint blockMask,
            out int[] compIds,
            out int width,
            out int height,
            out HashSet<int> reachableCompIds)
        {
            return TryGetBaseConnectivityContext(blockMask, out compIds, out width, out height, out reachableCompIds);
        }

        /// <summary>
        /// Only countdown periodic attack waves (ShowCountdown=true, e.g. Swarm Easy/Hard) should be
        /// pinned into compact 2x2 walkable spawn boxes; unannounced roaming harassment waves
        /// (ShowCountdown=false, e.g. Roaming Infected Weak/Medium) keep vanilla border-wide dispersion.
        /// </summary>
        internal static bool ShouldPinPeriodicWaveSpawn(bool isFinalSwarm, bool showCountdown, bool attackCC) =>
            !isFinalSwarm && showCountdown && attackCC;

        /// <summary>
        /// Pins all GenerationRequests queued onto each border generator during a single non-FinalSwarm
        /// countdown periodic wave trigger to one shared, verified-walkable compact spawn box (2x2 scene units).
        /// Different waves draw fresh GenerationSeeds so the spawn point still varies wave-to-wave,
        /// while within a single wave and single direction zombies never scatter across the border
        /// or hit obstacle fallback (num7 &gt; 100 -&gt; full Entity.Area).
        /// </summary>
        internal static void PinPeriodicWaveSpawnPoints(object levelEvent, Dictionary<object, int> beforeCounts)
        {
            if (levelEvent == null || beforeCounts == null || beforeCounts.Count == 0)
                return;
            if (!GameBridge.IsLevelEventPeriodicSwarm(levelEvent, out bool isFinalSwarm, out bool showCountdown, out bool attackCC, out _)
                || !ShouldPinPeriodicWaveSpawn(isFinalSwarm, showCountdown, attackCC))
            {
                return;
            }

            foreach (var kv in beforeCounts)
            {
                object g = kv.Key;
                int before = kv.Value;
                var reqs = GetGeneratorRequests(g);
                if (reqs == null || reqs.Count <= before)
                    continue;
                if (!IsBorderStripGenerator(g, out DXEntity genEntity, out string genName))
                    continue;

                uint combinedMask = 1u;
                for (int idx = before; idx < reqs.Count; idx++)
                {
                    var tpl = GameBridge.GetGenerationRequestTemplate(reqs[idx]);
                    if (tpl != null)
                        combinedMask |= (tpl.BlockCellMask & ~(uint)ZXBlockMask.OutsideMap);
                }

                int baseSeed = GameBridge.GetGenerationRequestSeed(reqs[before]);
                int pinnedSeed = ResolveWalkablePeriodicSpawnSeed(
                    genEntity,
                    CompactPeriodicDispersion,
                    combinedMask,
                    baseSeed,
                    out PointF worldCenter,
                    out int openSamples);

                for (int idx = before; idx < reqs.Count; idx++)
                {
                    object r = reqs[idx];
                    if (r == null) continue;
                    GameBridge.SetGenerationRequestMaxDispersion(r, CompactPeriodicDispersion);
                    GameBridge.SetGenerationRequestSeed(r, pinnedSeed);
                }

                ModLogger.Info($"[M4Swarm] Pinned periodic wave spawn on '{genName}' to ({worldCenter.X:F1},{worldCenter.Y:F1}) disp={CompactPeriodicDispersion} mask=0x{combinedMask:X} open={openSamples}/25 reqs={reqs.Count - before} (seedAdjusted={pinnedSeed != baseSeed}).");
            }
        }

        internal static void BeginTrigger(object levelEvent)
        {
            _activeTriggerEvent = levelEvent;
            _activeTriggerPlan = GetPlannedDispatch(levelEvent);
            if (_activeTriggerPlan != null)
            {
                CollectSwarmPlayerSlots(out byte liveSwarmMask);
                if (_activeTriggerPlan.SwarmPidMask != liveSwarmMask)
                    _activeTriggerPlan = null;
            }
            if (_activeTriggerPlan == null && levelEvent != null)
            {
                bool isPeriodic = GameBridge.IsLevelEventPeriodicSwarm(levelEvent, out bool isFinal, out _, out bool attackCc, out _);
                if (isPeriodic && !isFinal && attackCc)
                {
                    // Clear cached CurrentUnitGenerators AND serialized CurrentIDGenerators so #=zrITPs$A= invokes #=zUMCW0sQ=().
                    GameBridge.SetLevelEventCurrentGenerators(levelEvent, null);
                }
            }

            _activeBeforeRequestCounts = new Dictionary<object, int>();
            var allGens = GameBridge.GetAllEdgeUnitGenerators();
            if (allGens != null)
            {
                foreach (object g in allGens)
                {
                    if (g == null) continue;
                    var reqs = GetGeneratorRequests(g);
                    _activeBeforeRequestCounts[g] = reqs != null ? reqs.Count : 0;
                }
            }
            _activeLateCompressed = false;
        }

        internal static CoopBalancePreset ResolveEffectiveBalancePreset()
        {
            if (CoopBalanceManager.TestOverridePreset.HasValue)
                return CoopBalanceManager.TestOverridePreset.Value;
            if (!FactionOwnershipTracker.IsModCreatedLevel)
                return CoopBalancePreset.Vanilla;
            if (FactionOwnershipTracker.IsInitialized)
                return FactionOwnershipTracker.ActiveBalancePreset;
            return FactionOwnershipTracker.ActiveBalancePreset;
        }

        /// <summary>
        /// Strictly wave-index gated (W8, W9 = 4th &amp; 5th triggers of 5-repetition "Swarm Hard", plus FinalSwarm W10),
        /// completely decoupled from ColonyHours / game duration (80d/100d/120d/150d).
        /// </summary>
        internal static bool IsWaveEligibleForCompression(object levelEvent, out bool isFinalSwarm)
        {
            isFinalSwarm = false;
            if (levelEvent == null) return false;
            GameBridge.IsLevelEventPeriodicSwarm(levelEvent, out isFinalSwarm, out bool showCountdown, out bool attackCC, out int maxReps);
            if (!attackCC && !isFinalSwarm) return false;
            if (isFinalSwarm) return true;
            if (!showCountdown) return false;
            int nTriggered = Math.Max(1, GameBridge.GetLevelEventNTimesTriggered(levelEvent));
            return maxReps == 5 && nTriggered >= 4;
        }

        internal static bool IsAllLowTierSwarmTemplate(DXEntityTemplate tpl)
        {
            string id = tpl?.Entity?.GetType()?.FullName ?? string.Empty;
            return id == ObfuscatedSymbols.Type_ZombieWeakA
                || id == ObfuscatedSymbols.Type_ZombieWeakB
                || id == ObfuscatedSymbols.Type_ZombieWeakC
                || id == ObfuscatedSymbols.Type_ZombieWorkerA
                || id == ObfuscatedSymbols.Type_ZombieWorkerB
                || id == ObfuscatedSymbols.Type_ZombieMediumA
                || id == ObfuscatedSymbols.Type_ZombieMediumB
                || id == ObfuscatedSymbols.Type_ZombieDressedA;
        }

        internal static void GetTendencyWeights(MutationTendency tendency, out int chubby, out int venom, out int harpy)
        {
            switch (tendency)
            {
                case MutationTendency.HeavyArmor:
                    chubby = 70; venom = 15; harpy = 15;
                    break;
                case MutationTendency.Caustic:
                    chubby = 20; venom = 65; harpy = 15;
                    break;
                case MutationTendency.SwarmHunter:
                    chubby = 20; venom = 20; harpy = 60;
                    break;
                default:
                    chubby = 45; venom = 35; harpy = 20;
                    break;
            }
        }

        private sealed class QueuedSubSwarmBatch
        {
            public object Generator;
            public IList Reqs;
            public string GenName;
            public ulong EventId;
            public object PrototypeReq;
        }

        private static void AddOrIncrementBatchRequest(QueuedSubSwarmBatch batch, DXEntityTemplate tpl, int addCount)
        {
            if (batch == null || batch.Reqs == null || tpl == null || addCount <= 0)
                return;

            int lastBatchIdx = -1;
            for (int i = 0; i < batch.Reqs.Count; i++)
            {
                object r = batch.Reqs[i];
                if (r == null || GameBridge.GetGenerationRequestEventId(r) != batch.EventId)
                    continue;
                lastBatchIdx = i;
                var curTpl = GameBridge.GetGenerationRequestTemplate(r);
                if (ReferenceEquals(curTpl, tpl) || (curTpl != null && curTpl.ID == tpl.ID))
                {
                    GameBridge.SetGenerationRequestCount(r, GameBridge.GetGenerationRequestCount(r) + addCount);
                    return;
                }
            }

            object created = GameBridge.CloneGenerationRequestForTemplate(batch.PrototypeReq, tpl, addCount);
            if (created == null) return;
            if (lastBatchIdx >= 0 && lastBatchIdx + 1 <= batch.Reqs.Count)
                batch.Reqs.Insert(lastBatchIdx + 1, created);
            else
                batch.Reqs.Add(created);
        }

        private static void CompressQueuedRequestsCleanBalanced(object levelEvent, Dictionary<object, int> beforeCounts)
        {
            if (levelEvent == null || beforeCounts == null) return;
            if (ResolveEffectiveBalancePreset() != CoopBalancePreset.Balanced)
                return;
            if (TABCoopMod.Sync.CustomMapAnalyzer.IsActive50DaysChallenge
                || TABCoopMod.Sync.OneSixTwoZeroZeroManager.IsActive)
                return;
            if (!IsWaveEligibleForCompression(levelEvent, out bool isFinalSwarm))
                return;

            var batches = new List<QueuedSubSwarmBatch>(4);
            foreach (var kv in beforeCounts)
            {
                object g = kv.Key;
                if (g == null) continue;
                var reqs = GetGeneratorRequests(g);
                if (reqs == null || reqs.Count <= kv.Value) continue;

                string gName = GameBridge.GetUnitGeneratorName(g);
                ulong lastEvId = 0UL;
                for (int idx = kv.Value; idx < reqs.Count; idx++)
                {
                    object r = reqs[idx];
                    if (r == null) continue;
                    ulong evId = GameBridge.GetGenerationRequestEventId(r);
                    if (evId == 0UL || evId == lastEvId) continue;
                    lastEvId = evId;
                    batches.Add(new QueuedSubSwarmBatch
                    {
                        Generator = g,
                        Reqs = reqs,
                        GenName = gName,
                        EventId = evId,
                        PrototypeReq = r
                    });
                }
            }

            if (batches.Count == 0) return;

            float popFactor = FactionOwnershipTracker.ActiveZombiePopPercent > 0
                ? (FactionOwnershipTracker.ActiveZombiePopPercent / 100f)
                : GameBridge.GetCurrentSurvivalZombiePopFactor();
            if (popFactor <= 0.05f) popFactor = 1.0f;

            int capPerBatch = isFinalSwarm
                ? Math.Max(1850, (int)Math.Round(3500.0 * Math.Min(1.0, popFactor / 1.5)))
                : 850;

            var tendency = FactionOwnershipTracker.ActiveMutationTendency;
            GetTendencyWeights(tendency, out int wChubby, out int wVenom, out int wHarpy);
            int weightSum = Math.Max(1, wChubby + wVenom + wHarpy);
            float mutantBoost = tendency == MutationTendency.SwarmHunter ? 1.5f : 1.0f;
            int maxMutantsPerPlayer = tendency == MutationTendency.SwarmHunter ? 4 : 3;
            int nTriggeredCur = Math.Max(1, GameBridge.GetLevelEventNTimesTriggered(levelEvent));
            int periodicCapMutants = (!isFinalSwarm && nTriggeredCur <= 4)
                ? Math.Max(1, maxMutantsPerPlayer - 1)
                : maxMutantsPerPlayer;

            var tplChubby = GameBridge.GetEntityTemplateByType(GameBridge.TypeZombieStrongA);
            var tplVenom  = GameBridge.GetEntityTemplateByType(GameBridge.TypeZombieVenom);
            var tplHarpy  = GameBridge.GetEntityTemplateByType(GameBridge.TypeZombieHarpy);
            var tplMutant = GameBridge.GetEntityTemplateByType(GameBridge.TypeZombieMutant);
            var tplGiant  = GameBridge.GetEntityTemplateByType(GameBridge.TypeZombieGiant);

            int totalBeforeAll = 0;
            int totalRemovedAll = 0;
            int totalElitesAdded = 0;
            int totalMutantsAdded = 0;
            int totalGiantsAdded = 0;

            for (int bIdx = 0; bIdx < batches.Count; bIdx++)
            {
                var batch = batches[bIdx];
                int totEff = 0;
                var lowReqs = new List<object>(6);
                for (int i = 0; i < batch.Reqs.Count; i++)
                {
                    object r = batch.Reqs[i];
                    if (r == null || GameBridge.GetGenerationRequestEventId(r) != batch.EventId)
                        continue;
                    int cnt = GameBridge.GetGenerationRequestCount(r);
                    if (cnt <= 0) continue;
                    totEff += cnt;
                    if (IsAllLowTierSwarmTemplate(GameBridge.GetGenerationRequestTemplate(r)))
                        lowReqs.Add(r);
                }
                totalBeforeAll += totEff;

                if (totEff <= capPerBatch || lowReqs.Count == 0)
                    continue;

                int excess = totEff - capPerBatch;
                int totLow = 0;
                for (int i = 0; i < lowReqs.Count; i++)
                    totLow += GameBridge.GetGenerationRequestCount(lowReqs[i]);
                if (totLow <= 0) continue;

                int removedBatch = 0;
                int remExcess = excess;
                for (int i = 0; i < lowReqs.Count && remExcess > 0; i++)
                {
                    object r = lowReqs[i];
                    int orig = GameBridge.GetGenerationRequestCount(r);
                    int share = (i == lowReqs.Count - 1)
                        ? remExcess
                        : (int)Math.Round(excess * (orig / (double)totLow));
                    share = Math.Min(orig, Math.Max(0, share));
                    if (share > 0)
                    {
                        GameBridge.SetGenerationRequestCount(r, orig - share);
                        removedBatch += share;
                        remExcess -= share;
                    }
                }

                // Prune any request in this batch reduced to 0 count
                for (int i = batch.Reqs.Count - 1; i >= 0; i--)
                {
                    object r = batch.Reqs[i];
                    if (r != null
                        && GameBridge.GetGenerationRequestEventId(r) == batch.EventId
                        && GameBridge.GetGenerationRequestCount(r) <= 0)
                    {
                        batch.Reqs.RemoveAt(i);
                    }
                }

                if (removedBatch <= 0) continue;
                totalRemovedAll += removedBatch;

                double eliteBudget = removedBatch * 0.75;
                int cAdd = Math.Max(0, (int)Math.Round((eliteBudget * (wChubby / (double)weightSum)) / 8.0));
                int vAdd = Math.Max(0, (int)Math.Round((eliteBudget * (wVenom / (double)weightSum)) / 5.0));
                int hAdd = Math.Max(0, (int)Math.Round((eliteBudget * (wHarpy / (double)weightSum)) / 7.0));
                if (cAdd + vAdd + hAdd == 0 && eliteBudget >= 5.0)
                    vAdd = 1;

                AddOrIncrementBatchRequest(batch, tplChubby, cAdd);
                AddOrIncrementBatchRequest(batch, tplVenom, vAdd);
                AddOrIncrementBatchRequest(batch, tplHarpy, hAdd);
                totalElitesAdded += cAdd + vAdd + hAdd;

                if (!isFinalSwarm)
                {
                    int mStream = Math.Min(periodicCapMutants, (int)Math.Round(removedBatch * 0.25 * mutantBoost / 200.0));
                    if (mStream > 0)
                    {
                        AddOrIncrementBatchRequest(batch, tplMutant, mStream);
                        totalMutantsAdded += mStream;
                    }
                }
            }

            if (totalRemovedAll <= 0)
                return;

            if (isFinalSwarm)
            {
                int nPlayers = FactionOwnershipTracker.ActivePlayerCount >= 2
                    ? Math.Min(3, (int)FactionOwnershipTracker.ActivePlayerCount)
                    : Math.Max(2, Math.Min(3, CoopBalanceManager.TestOverridePlayerCount ?? 2));

                double remPerPlayer = totalRemovedAll / (double)nPlayers;
                int mPerPlayer = Math.Min(maxMutantsPerPlayer, (int)Math.Round(remPerPlayer * 0.25 * mutantBoost / 200.0));
                int finalMutants = mPerPlayer * nPlayers;
                int finalGiants = mPerPlayer > 0 ? nPlayers : 0;

                var sortedEdges = new List<QueuedSubSwarmBatch>(batches);
                sortedEdges.Sort((a, b) => string.CompareOrdinal(a.GenName, b.GenName));
                int seedOffset = Math.Abs(FactionOwnershipTracker.ActiveMapSeed) % sortedEdges.Count;

                for (int m = 0; m < finalMutants; m++)
                    AddOrIncrementBatchRequest(sortedEdges[(seedOffset + m) % sortedEdges.Count], tplMutant, 1);
                totalMutantsAdded += finalMutants;

                if (tplGiant != null)
                {
                    for (int g = 0; g < finalGiants; g++)
                        AddOrIncrementBatchRequest(sortedEdges[(seedOffset + 2 + g) % sortedEdges.Count], tplGiant, 1);
                    totalGiantsAdded += finalGiants;
                }
            }

            MarkLateCompressed(totalMutantsAdded, totalGiantsAdded);
            ModLogger.Info($"[M4Swarm] CleanBalanced compressed (final={isFinalSwarm}): batches={batches.Count} capPerBatch={capPerBatch} totalBefore={totalBeforeAll} removed={totalRemovedAll} -> elitesAdded={totalElitesAdded} mutants={totalMutantsAdded} giants={totalGiantsAdded} tendency={tendency}");
        }

        /// <summary>
        /// Single-colony promotion for Archon Mode "BalancedPlus" (联机均衡+):
        /// Operates strictly within the original Archon Balanced wave scale (2P 1.20x / 3P 1.40x)
        /// without adding external multipliers, condensing late/FinalSwarm low-tier overflow at
        /// siege-BTK equivalence (Chubby 8:1, Venom 5:1, Harpy 7:1) and capping Mutants/Giants
        /// for ONE shared colony economy rather than N independent bases.
        /// </summary>
        internal static void CompressQueuedRequestsArchonBalancedPlus(object levelEvent, Dictionary<object, int> beforeCounts)
        {
            if (levelEvent == null || beforeCounts == null || !IsArchonBalancedPlusActive)
                return;
            if (!IsWaveEligibleForCompression(levelEvent, out bool isFinalSwarm))
                return;

            var batches = new List<QueuedSubSwarmBatch>(4);
            foreach (var kv in beforeCounts)
            {
                object g = kv.Key;
                if (g == null) continue;
                var reqs = GetGeneratorRequests(g);
                if (reqs == null || reqs.Count <= kv.Value) continue;

                string gName = GameBridge.GetUnitGeneratorName(g);
                ulong lastEvId = 0UL;
                for (int idx = kv.Value; idx < reqs.Count; idx++)
                {
                    object r = reqs[idx];
                    if (r == null) continue;
                    ulong evId = GameBridge.GetGenerationRequestEventId(r);
                    if (evId == 0UL || evId == lastEvId) continue;
                    lastEvId = evId;
                    batches.Add(new QueuedSubSwarmBatch
                    {
                        Generator = g,
                        Reqs = reqs,
                        GenName = gName,
                        EventId = evId,
                        PrototypeReq = r
                    });
                }
            }

            if (batches.Count == 0) return;

            float popFactor = FactionOwnershipTracker.ActiveZombiePopPercent > 0
                ? (FactionOwnershipTracker.ActiveZombiePopPercent / 100f)
                : GameBridge.GetCurrentSurvivalZombiePopFactor();
            if (popFactor <= 0.05f) popFactor = 1.0f;

            int archonPlayers = Math.Max(2, Math.Min(3, (int)FactionOwnershipTracker.ArchonCreatedPlayerCount));
            double popScale = popFactor / 1.5;
            int capPerBatch = isFinalSwarm
                ? Math.Max(900, (int)Math.Round(3600.0 * popScale))
                : Math.Max(450, (int)Math.Round(2200.0 * popScale));

            var tendency = FactionOwnershipTracker.ActiveMutationTendency;
            GetTendencyWeights(tendency, out int wChubby, out int wVenom, out int wHarpy);
            int weightSum = Math.Max(1, wChubby + wVenom + wHarpy);
            float mutantBoost = tendency == MutationTendency.SwarmHunter ? 1.35f : 1.0f;
            int nTriggeredCur = Math.Max(1, GameBridge.GetLevelEventNTimesTriggered(levelEvent));
            int periodicCapMutants = nTriggeredCur <= 4
                ? 1
                : (archonPlayers >= 3 || tendency == MutationTendency.SwarmHunter ? 2 : 1);

            var tplChubby = GameBridge.GetEntityTemplateByType(GameBridge.TypeZombieStrongA);
            var tplVenom  = GameBridge.GetEntityTemplateByType(GameBridge.TypeZombieVenom);
            var tplHarpy  = GameBridge.GetEntityTemplateByType(GameBridge.TypeZombieHarpy);
            var tplMutant = GameBridge.GetEntityTemplateByType(GameBridge.TypeZombieMutant);
            var tplGiant  = GameBridge.GetEntityTemplateByType(GameBridge.TypeZombieGiant);

            int totalBeforeAll = 0;
            int totalRemovedAll = 0;
            int totalElitesAdded = 0;
            int totalMutantsAdded = 0;
            int totalGiantsAdded = 0;

            for (int bIdx = 0; bIdx < batches.Count; bIdx++)
            {
                var batch = batches[bIdx];
                int totEff = 0;
                var lowReqs = new List<object>(6);
                for (int i = 0; i < batch.Reqs.Count; i++)
                {
                    object r = batch.Reqs[i];
                    if (r == null || GameBridge.GetGenerationRequestEventId(r) != batch.EventId)
                        continue;
                    int cnt = GameBridge.GetGenerationRequestCount(r);
                    if (cnt <= 0) continue;
                    totEff += cnt;
                    if (IsAllLowTierSwarmTemplate(GameBridge.GetGenerationRequestTemplate(r)))
                        lowReqs.Add(r);
                }
                totalBeforeAll += totEff;

                if (totEff <= capPerBatch || lowReqs.Count == 0)
                    continue;

                int excess = totEff - capPerBatch;
                int totLow = 0;
                for (int i = 0; i < lowReqs.Count; i++)
                    totLow += GameBridge.GetGenerationRequestCount(lowReqs[i]);
                if (totLow <= 0) continue;

                int removedBatch = 0;
                int remExcess = excess;
                for (int i = 0; i < lowReqs.Count && remExcess > 0; i++)
                {
                    object r = lowReqs[i];
                    int orig = GameBridge.GetGenerationRequestCount(r);
                    int share = (i == lowReqs.Count - 1)
                        ? remExcess
                        : (int)Math.Round(excess * (orig / (double)totLow));
                    share = Math.Min(orig, Math.Max(0, share));
                    if (share > 0)
                    {
                        GameBridge.SetGenerationRequestCount(r, orig - share);
                        removedBatch += share;
                        remExcess -= share;
                    }
                }

                for (int i = batch.Reqs.Count - 1; i >= 0; i--)
                {
                    object r = batch.Reqs[i];
                    if (r != null
                        && GameBridge.GetGenerationRequestEventId(r) == batch.EventId
                        && GameBridge.GetGenerationRequestCount(r) <= 0)
                    {
                        batch.Reqs.RemoveAt(i);
                    }
                }

                if (removedBatch <= 0) continue;
                totalRemovedAll += removedBatch;

                double eliteBudget = removedBatch * 0.75;
                int cAdd = Math.Max(0, (int)Math.Round((eliteBudget * (wChubby / (double)weightSum)) / 8.0));
                int vAdd = Math.Max(0, (int)Math.Round((eliteBudget * (wVenom / (double)weightSum)) / 5.0));
                int hAdd = Math.Max(0, (int)Math.Round((eliteBudget * (wHarpy / (double)weightSum)) / 7.0));
                if (cAdd + vAdd + hAdd == 0 && eliteBudget >= 5.0)
                    vAdd = 1;

                AddOrIncrementBatchRequest(batch, tplChubby, cAdd);
                AddOrIncrementBatchRequest(batch, tplVenom, vAdd);
                AddOrIncrementBatchRequest(batch, tplHarpy, hAdd);
                totalElitesAdded += cAdd + vAdd + hAdd;

                if (!isFinalSwarm)
                {
                    int mStream = Math.Min(periodicCapMutants, (int)Math.Round(removedBatch * 0.25 * mutantBoost / 220.0));
                    if (mStream > 0)
                    {
                        AddOrIncrementBatchRequest(batch, tplMutant, mStream);
                        totalMutantsAdded += mStream;
                    }
                }
            }

            if (totalRemovedAll <= 0)
                return;

            if (isFinalSwarm)
            {
                int maxFinalMutants = (archonPlayers >= 3 ? 3 : 2) + (tendency == MutationTendency.SwarmHunter ? 1 : 0);
                int minFinalMutants = popFactor >= 0.5f ? 1 : 0;
                int finalMutants = Math.Min(
                    maxFinalMutants,
                    Math.Max(minFinalMutants, (int)Math.Round(totalRemovedAll * 0.25 * mutantBoost / 850.0)));
                int finalGiants = popFactor < 0.8f
                    ? 0
                    : (archonPlayers >= 3 && totalRemovedAll >= 8000 ? 2 : 1);

                var sortedEdges = new List<QueuedSubSwarmBatch>(batches);
                sortedEdges.Sort((a, b) => string.CompareOrdinal(a.GenName, b.GenName));
                int seedOffset = Math.Abs(FactionOwnershipTracker.ActiveMapSeed) % sortedEdges.Count;

                for (int m = 0; m < finalMutants; m++)
                    AddOrIncrementBatchRequest(sortedEdges[(seedOffset + m) % sortedEdges.Count], tplMutant, 1);
                totalMutantsAdded += finalMutants;

                if (tplGiant != null && finalGiants > 0)
                {
                    int step = sortedEdges.Count >= 4 ? 2 : 1;
                    for (int g = 0; g < finalGiants; g++)
                        AddOrIncrementBatchRequest(sortedEdges[(seedOffset + 2 + g * step) % sortedEdges.Count], tplGiant, 1);
                    totalGiantsAdded += finalGiants;
                }
            }

            foreach (var kv in beforeCounts)
            {
                var reqs = GetGeneratorRequests(kv.Key);
                if (reqs == null) continue;
                for (int idx = kv.Value; idx < reqs.Count; idx++)
                {
                    int curSpeed = GameBridge.GetGenerationRequestSpeed(reqs[idx]);
                    if (curSpeed > 4)
                        GameBridge.SetGenerationRequestSpeed(reqs[idx], 4);
                }
            }

            MarkLateCompressed(totalMutantsAdded, totalGiantsAdded);
            _activeLateCompressed = false;
            ModLogger.Info($"[ArchonSwarm] BalancedPlus single-colony compressed (final={isFinalSwarm}, players={archonPlayers}): batches={batches.Count} capPerBatch={capPerBatch} totalBefore={totalBeforeAll} removed={totalRemovedAll} -> elitesAdded={totalElitesAdded} mutants={totalMutantsAdded} giants={totalGiantsAdded} tendency={tendency}");
        }

        internal static void MarkLateCompressed(int mutantsAdded, int giantsAdded)
        {
            _activeLateCompressed = true;
            if (_activeTriggerPlan != null)
                _activeTriggerPlan.IsLateCompressed = true;

            lock (_sync)
            {
                TotalCompressedWaves++;
                TotalCompressedMutants += mutantsAdded;
                TotalCompressedGiants += giantsAdded;
            }
        }

        internal static void EndTrigger(object levelEvent)
        {
            var plan = _activeTriggerPlan;
            var beforeCounts = _activeBeforeRequestCounts;

            try
            {
                if (beforeCounts != null)
                {
                    CompressQueuedRequestsCleanBalanced(levelEvent, beforeCounts);

                    if (plan != null && plan.TargetPids.Count > 0 && plan.Generators.Count > 0)
                    {
                        var cursors = new Dictionary<object, int>(beforeCounts);
                        int limit = Math.Min(plan.Generators.Count, plan.TargetPids.Count);
                        for (int i = 0; i < limit; i++)
                        {
                            object g = plan.Generators[i];
                            if (g == null) continue;
                            var reqs = GetGeneratorRequests(g);
                            if (reqs == null) continue;

                            int cur = cursors.TryGetValue(g, out int c) ? c : 0;
                            if (cur >= reqs.Count) continue;

                            ulong firstEvId = GameBridge.GetGenerationRequestEventId(reqs[cur]);
                            byte targetPid = plan.TargetPids[i];
                            if (firstEvId != 0UL)
                                FactionOwnershipTracker.SetSubSwarmEventTarget(firstEvId, targetPid);

                            int speedCap = plan.MergeFactor > 1 ? Math.Max(2, 6 / plan.MergeFactor) : 12;
                            if (_activeLateCompressed) speedCap = Math.Min(speedCap, 4);

                            while (cur < reqs.Count && GameBridge.GetGenerationRequestEventId(reqs[cur]) == firstEvId)
                            {
                                if (speedCap < 12)
                                {
                                    int curSpeed = GameBridge.GetGenerationRequestSpeed(reqs[cur]);
                                    if (curSpeed > speedCap)
                                        GameBridge.SetGenerationRequestSpeed(reqs[cur], speedCap);
                                }
                                cur++;
                            }
                            cursors[g] = cur;
                        }
                    }
                    else if (_activeLateCompressed)
                    {
                        foreach (var kv in beforeCounts)
                        {
                            var reqs = GetGeneratorRequests(kv.Key);
                            if (reqs == null) continue;
                            for (int idx = kv.Value; idx < reqs.Count; idx++)
                            {
                                int curSpeed = GameBridge.GetGenerationRequestSpeed(reqs[idx]);
                                if (curSpeed > 4)
                                    GameBridge.SetGenerationRequestSpeed(reqs[idx], 4);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[M4Swarm] EndTrigger request tagging error: {ex.Message}");
            }

            if (plan != null && plan.TargetPids.Count > 0)
            {
                lock (_sync)
                {
                    TotalStreamsDispatched += plan.TargetPids.Count;
                    if (plan.IsMerged) TotalMergedWaves++;
                    LastDispatchSummary = $"streams={plan.TargetPids.Count} edges=[{string.Join(",", plan.EdgeDirs)}] pids=[{string.Join(",", plan.TargetPids)}] merge={plan.MergeFactor} compressed={_activeLateCompressed}";
                }
            }
            _activeTriggerEvent = null;
            _activeTriggerPlan = null;
            _activeBeforeRequestCounts = null;
            _activeLateCompressed = false;
        }

        internal static int GetLevelEventId(object levelEvent)
        {
            if (levelEvent == null) return 0;
            try
            {
                var prop = AccessTools.Property(levelEvent.GetType(), "ID");
                if (prop != null) return (int)prop.GetValue(levelEvent);
            }
            catch { }
            return 0;
        }

        /// <summary>
        /// Relative selection weights by distance rank (nearest -> farthest map edge) for a
        /// sub-swarm stream. Nearest edge is most likely, but every edge stays possible so no
        /// border remains permanently safe for the whole match.
        /// </summary>
        internal static readonly int[] EdgeRankWeights = { 40, 30, 20, 10 };

        /// <summary>Waves 1-2 restrict each stream to the player's two nearest edges (no early cross-map borrowing).</summary>
        internal const int EarlyWaveMaxEdgeRank = 2;

        internal static byte FindNearestSwarmOwnerForEdge(string dirName, int mapNCells, List<byte> swarmPids)
        {
            if (swarmPids == null || swarmPids.Count == 0)
                return 0;

            byte bestPid = swarmPids[0];
            int bestDist = int.MaxValue;
            int n = Math.Max(128, mapNCells);
            for (int i = 0; i < swarmPids.Count; i++)
            {
                byte pid = swarmPids[i];
                if (!FactionOwnershipTracker.TryGetSwarmAnchorCellForPlayer(pid, out Point ccCell))
                    continue;
                int d;
                switch (dirName)
                {
                    case "N": d = ccCell.Y; break;
                    case "S": d = n - 1 - ccCell.Y; break;
                    case "E": d = n - 1 - ccCell.X; break;
                    case "W": d = ccCell.X; break;
                    default: d = Math.Min(Math.Min(ccCell.X, n - 1 - ccCell.X), Math.Min(ccCell.Y, n - 1 - ccCell.Y)); break;
                }
                if (d < bestDist || (d == bestDist && pid < bestPid))
                {
                    bestDist = d;
                    bestPid = pid;
                }
            }
            return bestPid;
        }

        /// <summary>
        /// Returns the available N/E/S/W edge generators ordered from nearest to farthest for the
        /// given CommandCenter cell (ties broken by ordinal direction name for determinism).
        /// </summary>
        internal static List<string> RankEdgesByDistance(Point ccCell, int mapNCells, Dictionary<string, object> byDir)
        {
            int n = Math.Max(128, mapNCells);
            var candidates = new List<(string Dir, int Dist)>
            {
                ("N", ccCell.Y),
                ("E", n - 1 - ccCell.X),
                ("S", n - 1 - ccCell.Y),
                ("W", ccCell.X)
            };
            candidates.Sort((a, b) =>
            {
                int cmp = a.Dist.CompareTo(b.Dist);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.Dir, b.Dir);
            });

            var ranked = new List<string>(4);
            for (int i = 0; i < candidates.Count; i++)
            {
                if (byDir.ContainsKey(candidates[i].Dir))
                    ranked.Add(candidates[i].Dir);
            }
            return ranked;
        }

        /// <summary>
        /// Deterministically draws one edge from the first <paramref name="maxRank"/> entries of
        /// <paramref name="rankedDirs"/> using <see cref="EdgeRankWeights"/>, skipping forbidden edges.
        /// Returns null when no eligible edge remains.
        /// </summary>
        internal static string PickWeightedEdge(List<string> rankedDirs, int maxRank, HashSet<string> forbidden, Random rng)
        {
            if (rankedDirs == null || rankedDirs.Count == 0 || rng == null) return null;
            int limit = Math.Min(Math.Max(1, maxRank), rankedDirs.Count);

            int total = 0;
            for (int i = 0; i < limit; i++)
            {
                if (forbidden != null && forbidden.Contains(rankedDirs[i])) continue;
                total += EdgeRankWeights[Math.Min(i, EdgeRankWeights.Length - 1)];
            }
            if (total <= 0) return null;

            int roll = rng.Next(total);
            for (int i = 0; i < limit; i++)
            {
                if (forbidden != null && forbidden.Contains(rankedDirs[i])) continue;
                roll -= EdgeRankWeights[Math.Min(i, EdgeRankWeights.Length - 1)];
                if (roll < 0) return rankedDirs[i];
            }
            return null;
        }

        private static string PickStreamEdge(List<string> rankedDirs, int preferredMaxRank, HashSet<string> used, Random rng)
        {
            return PickWeightedEdge(rankedDirs, preferredMaxRank, used, rng)
                ?? PickWeightedEdge(rankedDirs, 4, used, rng)
                ?? PickWeightedEdge(rankedDirs, 4, null, rng);
        }

        /// <summary>
        /// Builds the per-player stream plan for a countdown periodic swarm ("Swarm Easy/Hard").
        /// Each stream's spawn edge is drawn per wave from all four borders weighted by distance
        /// rank to its target base (40/30/20/10), seeded purely by MapSeed + EventID + WaveIndex so
        /// every peer computes the identical plan. Waves 1-2 keep 100% distinct directions limited
        /// to each player's two nearest edges; Wave 3+ keeps 75% distinct / 20% 2-merge / 5% 3-merge.
        /// Roaming harassment waves (<paramref name="isRoamingWave"/>) return an empty plan so the
        /// vanilla "N &amp; S &amp; E &amp; W" all-border generation is preserved.
        /// </summary>
        internal static PlannedDispatch BuildDispatchPlan(
            int eventId,
            int waveIdxZeroBased,
            bool isRoamingWave,
            List<byte> swarmPids,
            Dictionary<string, object> edgeGensByDir,
            int mapNCells,
            out List<object> orderedGenerators)
        {
            orderedGenerators = new List<object>();
            var plan = new PlannedDispatch();
            if (isRoamingWave || swarmPids == null || swarmPids.Count == 0 || edgeGensByDir == null || edgeGensByDir.Count == 0)
                return plan;

            // Deterministic PRNG driven purely by MapSeed + EventID + WaveIndex
            int seed = FactionOwnershipTracker.ActiveMapSeed ^ (eventId * 7919) ^ (waveIdxZeroBased * 104729) ^ 0x51F04A17;
            var rng = new Random(seed);

            // Wave 1 & 2 (index 0, 1): 100% independent split generators
            // Wave 3+ (index >= 2): 75% distinct / 20% 2-wave merge / 5% 3-wave full merge (when 3 participating)
            int mergeMode = 0; // 0 = distinct, 1 = two-merge, 2 = three-merge
            if (waveIdxZeroBased >= 2)
            {
                int roll = rng.Next(100);
                if (swarmPids.Count >= 3 && roll >= 95)
                    mergeMode = 2;
                else if (roll >= 75)
                    mergeMode = 1;
            }

            var rankedByPid = new Dictionary<byte, List<string>>();
            foreach (byte pid in swarmPids)
            {
                Point ccCell = FactionOwnershipTracker.TryGetSwarmAnchorCellForPlayer(pid, out Point knownCell)
                    ? knownCell
                    : new Point(mapNCells / 2, mapNCells / 2);
                rankedByPid[pid] = RankEdgesByDistance(ccCell, mapNCells, edgeGensByDir);
            }

            int preferredMaxRank = waveIdxZeroBased < 2 ? EarlyWaveMaxEdgeRank : 4;
            var dirByPid = new Dictionary<byte, string>();
            var used = new HashSet<string>(StringComparer.Ordinal);

            if (mergeMode == 2 && swarmPids.Count >= 3)
            {
                byte anchorPid = swarmPids[rng.Next(swarmPids.Count)];
                string anchorDir = PickStreamEdge(rankedByPid[anchorPid], 4, null, rng);
                if (anchorDir != null)
                {
                    plan.MergeFactor = swarmPids.Count;
                    foreach (byte pid in swarmPids)
                        dirByPid[pid] = anchorDir;
                }
            }
            else if (mergeMode == 1 && swarmPids.Count >= 2)
            {
                int idxA = rng.Next(swarmPids.Count);
                int idxB = (idxA + 1 + rng.Next(swarmPids.Count - 1)) % swarmPids.Count;
                byte pidA = swarmPids[idxA];
                byte pidB = swarmPids[idxB];
                string mergeDir = PickStreamEdge(rankedByPid[pidA], 4, null, rng);
                if (mergeDir != null)
                {
                    plan.MergeFactor = 2;
                    dirByPid[pidA] = mergeDir;
                    dirByPid[pidB] = mergeDir;
                    used.Add(mergeDir);
                }
            }

            // Remaining (distinct) streams: shuffle draw order so no slot always gets first pick.
            var order = new List<byte>(swarmPids);
            for (int i = order.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                byte tmp = order[i];
                order[i] = order[j];
                order[j] = tmp;
            }
            foreach (byte pid in order)
            {
                if (dirByPid.ContainsKey(pid)) continue;
                string dir = PickStreamEdge(rankedByPid[pid], preferredMaxRank, used, rng);
                if (dir == null) continue;
                dirByPid[pid] = dir;
                used.Add(dir);
            }

            // Emit in swarmPids order (EndTrigger maps Generators[i] <-> TargetPids[i]).
            for (int i = 0; i < swarmPids.Count; i++)
            {
                byte pid = swarmPids[i];
                if (!dirByPid.TryGetValue(pid, out string dir)) continue;
                if (!edgeGensByDir.TryGetValue(dir, out object gen)) continue;
                plan.TargetPids.Add(pid);
                plan.EdgeDirs.Add(dir);
                orderedGenerators.Add(gen);
            }
            return plan;
        }

        internal static Dictionary<string, object> RunSwarmAudit(bool triggerLive, bool fullSchedule = false)
        {
            var res = new Dictionary<string, object>
            {
                ["ok"] = true,
                ["multiFactionActive"] = IsActive,
                ["archonBalancedPlusActive"] = IsArchonBalancedPlusActive,
                ["archonCreatedPlayers"] = (int)FactionOwnershipTracker.ArchonCreatedPlayerCount,
                ["balancePreset"] = ResolveEffectiveBalancePreset().ToString(),
                ["spawnMode"] = FactionOwnershipTracker.ActiveSpawnMode.ToString(),
                ["mutationTendency"] = FactionOwnershipTracker.ActiveMutationTendency.ToString()
            };

            var allEdgeGens = GameBridge.GetAllEdgeUnitGenerators();
            var byDir = new Dictionary<string, object>(StringComparer.Ordinal);
            if (allEdgeGens != null)
            {
                foreach (object g in allEdgeGens)
                {
                    string name = GameBridge.GetUnitGeneratorName(g);
                    if (name == "N" || name == "S" || name == "E" || name == "W")
                        byDir[name] = g;
                }
            }
            res["edgeGeneratorCount"] = byDir.Count;

            var alivePids = CollectAlivePlayerSlots(out _);
            var swarmPids = CollectSwarmPlayerSlots(out _);
            res["alivePlayers"] = alivePids.Count;
            res["swarmPlayers"] = swarmPids.Count;

            int mapNCells = GameBridge.GridNCells > 0 ? GameBridge.GridNCells : 360;
            int mergedIn25 = 0;
            bool w1Distinct = false;
            bool w2Distinct = false;
            string w1Edges = "";
            string w2Edges = "";
            var edgeHistogram = new SortedDictionary<string, int>(StringComparer.Ordinal);
            if (byDir.Count > 0)
            {
                for (int w = 0; w < 25; w++)
                {
                    var plan = BuildDispatchPlan(1000 + (w * 17), w, false, swarmPids, byDir, mapNCells, out _);
                    foreach (string d in plan.EdgeDirs)
                        edgeHistogram[d] = (edgeHistogram.TryGetValue(d, out int c) ? c : 0) + 1;
                    int uniqueDirs = new HashSet<string>(plan.EdgeDirs, StringComparer.Ordinal).Count;
                    bool isSplit = uniqueDirs == Math.Min(swarmPids.Count, byDir.Count) && !plan.IsMerged;
                    if (w == 0) { w1Distinct = isSplit; w1Edges = string.Join(",", plan.EdgeDirs); }
                    if (w == 1) { w2Distinct = isSplit; w2Edges = string.Join(",", plan.EdgeDirs); }
                    if (w >= 2 && plan.IsMerged) mergedIn25++;
                }
            }
            res["wave1Distinct"] = w1Distinct;
            res["wave2Distinct"] = w2Distinct;
            res["wave1Edges"] = w1Edges;
            res["wave2Edges"] = w2Edges;
            res["mergedWavesAcross23LateTrials"] = mergedIn25;
            var histParts = new List<string>(edgeHistogram.Count);
            foreach (var kv in edgeHistogram) histParts.Add($"{kv.Key}:{kv.Value}");
            res["edgeHistogram25"] = string.Join(",", histParts);
            res["distinctEdgesAcross25"] = edgeHistogram.Count;

            var events = GameBridge.GetCurrentLevelEvents();
            object periodicEv = null;
            object fallbackPeriodicEv = null;
            object finalEv = null;
            int totalEvents = events?.Count ?? 0;
            if (events != null)
            {
                foreach (object ev in events)
                {
                    if (ev == null) continue;
                    bool isPeriodic = GameBridge.IsLevelEventPeriodicSwarm(ev, out bool isFinal, out bool showCountdown, out bool attackCc, out int maxReps);
                    if (isFinal && finalEv == null) finalEv = ev;
                    else if (isPeriodic && attackCc)
                    {
                        if (fallbackPeriodicEv == null) fallbackPeriodicEv = ev;
                        if (showCountdown && maxReps > 0 && maxReps <= 5 && periodicEv == null)
                            periodicEv = ev;
                    }
                }
            }
            if (periodicEv == null) periodicEv = fallbackPeriodicEv;
            res["levelEventsCount"] = totalEvents;
            res["foundPeriodicSwarm"] = periodicEv != null;
            res["foundFinalSwarm"] = finalEv != null;

            if (triggerLive)
            {
                var tEvent = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXLevelEvent);
                var mTrigger = tEvent != null ? AccessTools.Method(tEvent, ObfuscatedSymbols.Method_LevelEvent_Trigger, Type.EmptyTypes) : null;
                var mBuild = tEvent != null ? AccessTools.Method(tEvent, ObfuscatedSymbols.Method_LevelEvent_BuildEntityCounts, Type.EmptyTypes) : null;
                int beforeStreams = TotalStreamsDispatched;
                int beforeCompressed = TotalCompressedWaves;

                int periodicBeforeDict = 0;
                if (periodicEv != null && mBuild != null)
                {
                    var pDict = mBuild.Invoke(periodicEv, null) as Dictionary<DXEntityTemplate, int>;
                    if (pDict != null) foreach (var kv in pDict) periodicBeforeDict += kv.Value;
                }
                if (periodicEv != null && mTrigger != null)
                {
                    mTrigger.Invoke(periodicEv, null);
                }

                // Also test FinalSwarm compression + trigger if FinalSwarm exists on map
                int finalRawUnits = 0;
                if (finalEv != null && mBuild != null)
                {
                    var dict = mBuild.Invoke(finalEv, null) as Dictionary<DXEntityTemplate, int>;
                    if (dict != null)
                    {
                        foreach (var kv in dict) finalRawUnits += kv.Value;
                    }
                    if (mTrigger != null) mTrigger.Invoke(finalEv, null);
                }

                // Count active requests queued on all edge generators
                int queuedRequests = 0;
                int queuedTotalUnits = 0;
                var taggedTargetPids = new HashSet<byte>();
                var seenEvIds = new HashSet<ulong>();
                if (allEdgeGens != null)
                {
                    var propReqs = allEdgeGens.Count > 0 ? AccessTools.Property(allEdgeGens[0].GetType(), "Requests") : null;
                    foreach (object g in allEdgeGens)
                    {
                        if (propReqs?.GetValue(g) is IList reqs)
                        {
                            queuedRequests += reqs.Count;
                            foreach (object r in reqs)
                            {
                                ulong eid = GameBridge.GetGenerationRequestEventId(r);
                                queuedTotalUnits += GameBridge.GetGenerationRequestCount(r);
                                if (eid != 0UL) seenEvIds.Add(eid);
                                byte p = FactionOwnershipTracker.GetSubSwarmEventTarget(eid);
                                if (p != 0) taggedTargetPids.Add(p);
                            }
                        }
                    }
                }

                res["livePeriodicDeltaStreams"] = TotalStreamsDispatched - beforeStreams;
                res["liveCompressedDelta"] = TotalCompressedWaves - beforeCompressed;
                res["periodicDictUnits"] = periodicBeforeDict;
                res["finalSwarmDictUnits"] = finalRawUnits;
                res["queuedGeneratorRequests"] = queuedRequests;
                res["queuedTotalUnits"] = queuedTotalUnits;
                res["queuedUniqueEventIds"] = seenEvIds.Count;
                res["taggedTargetPlayerCount"] = taggedTargetPids.Count;
            }

            if (fullSchedule && events != null && allEdgeGens != null && allEdgeGens.Count > 0)
            {
                var tEvent = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXLevelEvent);
                var mTrigger = tEvent != null ? AccessTools.Method(tEvent, ObfuscatedSymbols.Method_LevelEvent_Trigger, Type.EmptyTypes) : null;
                var mClone = tEvent != null ? AccessTools.Method(tEvent, "Clone", Type.EmptyTypes) : null;
                var propReqs = AccessTools.Property(allEdgeGens[0].GetType(), "Requests");

                object easyEv = null, hardEv = null;
                foreach (object ev in events)
                {
                    if (ev == null) continue;
                    bool isPer = GameBridge.IsLevelEventPeriodicSwarm(ev, out bool isFin, out bool showCd, out bool atkCc, out int maxR);
                    if (isPer && !isFin && showCd && atkCc)
                    {
                        if (maxR == 4 && easyEv == null) easyEv = ev;
                        else if (maxR == 5 && hardEv == null) hardEv = ev;
                    }
                }

                List<Dictionary<string, object>> schedule = new List<Dictionary<string, object>>(10);
                void ClearAllGenRequests()
                {
                    foreach (object g in allEdgeGens)
                        (propReqs?.GetValue(g) as IList)?.Clear();
                }

                Dictionary<string, object> TriggerAndSummarize(string waveLabel, object targetEv)
                {
                    ClearAllGenRequests();
                    mTrigger?.Invoke(targetEv, null);
                    int dressed = 0, medium = 0, worker = 0, weak = 0, chubby = 0, venom = 0, harpy = 0, mutant = 0, giant = 0, total = 0;
                    foreach (object g in allEdgeGens)
                    {
                        if (!(propReqs?.GetValue(g) is IList reqs)) continue;
                        foreach (object r in reqs)
                        {
                            int c = GameBridge.GetGenerationRequestCount(r);
                            if (c <= 0) continue;
                            total += c;
                            string tn = GameBridge.GetGenerationRequestTemplate(r)?.Entity?.GetType()?.Name ?? string.Empty;
                            if (tn.StartsWith("ZombieDressed", StringComparison.Ordinal)) dressed += c;
                            else if (tn.StartsWith("ZombieMedium", StringComparison.Ordinal)) medium += c;
                            else if (tn.StartsWith("ZombieWorker", StringComparison.Ordinal)) worker += c;
                            else if (tn.StartsWith("ZombieWeak", StringComparison.Ordinal)) weak += c;
                            else if (tn.StartsWith("ZombieStrong", StringComparison.Ordinal)) chubby += c;
                            else if (tn == "ZombieVenom") venom += c;
                            else if (tn == "ZombieHarpy") harpy += c;
                            else if (tn == "ZombieMutant") mutant += c;
                            else if (tn == "ZombieGiant") giant += c;
                        }
                    }
                    ClearAllGenRequests();
                    return new Dictionary<string, object>
                    {
                        ["wave"] = waveLabel,
                        ["dressed"] = dressed,
                        ["medium"] = medium,
                        ["worker"] = worker,
                        ["weak"] = weak,
                        ["chubby"] = chubby,
                        ["venom"] = venom,
                        ["harpy"] = harpy,
                        ["mutant"] = mutant,
                        ["giant"] = giant,
                        ["total"] = total
                    };
                }

                if (mTrigger != null && mClone != null)
                {
                    if (easyEv != null)
                    {
                        object cEasy = mClone.Invoke(easyEv, null);
                        for (int w = 1; w <= 4; w++)
                            schedule.Add(TriggerAndSummarize($"W{w}", cEasy));
                    }
                    if (hardEv != null)
                    {
                        object cHard = mClone.Invoke(hardEv, null);
                        for (int w = 5; w <= 9; w++)
                            schedule.Add(TriggerAndSummarize($"W{w}", cHard));
                    }
                    if (finalEv != null)
                    {
                        object cFinal = mClone.Invoke(finalEv, null);
                        schedule.Add(TriggerAndSummarize("W10", cFinal));
                    }
                }
                res["waveSchedule"] = schedule;
            }

            res["totalStreamsDispatched"] = TotalStreamsDispatched;
            res["totalMergedWaves"] = TotalMergedWaves;
            res["totalCompressedWaves"] = TotalCompressedWaves;
            res["totalCompressedMutants"] = TotalCompressedMutants;
            res["totalCompressedGiants"] = TotalCompressedGiants;
            res["lastDispatchSummary"] = LastDispatchSummary;
            return res;
        }
    }

    [HarmonyPatch]
    internal static class LevelEventPickGeneratorsPatch
    {
        static MethodBase TargetMethod()
        {
            var type = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXLevelEvent);
            return type != null ? AccessTools.Method(type, ObfuscatedSymbols.Method_LevelEvent_PickGenerators) : null;
        }

        static void Postfix(object __instance, ref object __result)
        {
            if (!MultiWaveSwarmContext.IsActive || __instance == null) return;

            try
            {
                bool isPeriodic = GameBridge.IsLevelEventPeriodicSwarm(__instance, out bool isFinalSwarm, out bool showCountdown, out bool attackCC, out int maxReps);
                if (!isPeriodic || isFinalSwarm || !attackCC) return;

                // Roaming harassment waves ("Roaming Infected Weak/Medium": no countdown, vanilla
                // generators "N & S & E & W") keep the vanilla simultaneous all-border spawn.
                // Keyed on ShowCountdown rather than MaxRepetitions because the generator lowers
                // their MaxRepetitions to 5 when FactorZombiePopulation < 0.5.
                bool isRoamingWave = !showCountdown;
                if (isRoamingWave) return;

                var allEdgeGens = GameBridge.GetAllEdgeUnitGenerators();
                if (allEdgeGens == null || allEdgeGens.Count == 0) return;

                var byDir = new Dictionary<string, object>(StringComparer.Ordinal);
                var taggedBySlot = new Dictionary<byte, object>(3);
                foreach (object g in allEdgeGens)
                {
                    string name = GameBridge.GetUnitGeneratorName(g);
                    if (name == "N" || name == "S" || name == "E" || name == "W")
                        byDir[name] = g;

                    string entityNameId = GameBridge.GetEntityNameId((g as DXComponent)?.Entity);
                    string tag = !string.IsNullOrEmpty(entityNameId) ? entityNameId : name;
                    if (string.Equals(tag, "SPAWN_P1", StringComparison.OrdinalIgnoreCase)) taggedBySlot[1] = g;
                    else if (string.Equals(tag, "SPAWN_P2", StringComparison.OrdinalIgnoreCase)) taggedBySlot[2] = g;
                    else if (string.Equals(tag, "SPAWN_P3", StringComparison.OrdinalIgnoreCase)) taggedBySlot[3] = g;
                }

                var swarmPids = MultiWaveSwarmContext.CollectSwarmPlayerSlots(out byte swarmMask);

                int rawTriggered = GameBridge.GetLevelEventNTimesTriggered(__instance);
                int nTriggered = MultiWaveSwarmContext.IsPickingCurrentTriggerWave(__instance)
                    ? Math.Max(0, rawTriggered - 1)
                    : rawTriggered;
                int eventId = MultiWaveSwarmContext.GetLevelEventId(__instance);

                if (TABCoopMod.Sync.CustomMapAnalyzer.ActiveProfile?.HasHandCraftedMultiFactionPlaceholders == true
                    && taggedBySlot.Count > 0
                    && swarmPids.Count > 0)
                {
                    var customPlan = new MultiWaveSwarmContext.PlannedDispatch { SwarmPidMask = swarmMask };
                    var customOrdered = new List<object>(swarmPids.Count);
                    object fallbackGen = null;
                    foreach (var kv in taggedBySlot) { fallbackGen = kv.Value; break; }

                    for (int i = 0; i < swarmPids.Count; i++)
                    {
                        byte pid = swarmPids[i];
                        if (!taggedBySlot.TryGetValue(pid, out object g))
                            g = fallbackGen;
                        if (g == null) continue;
                        customOrdered.Add(g);
                        customPlan.Generators.Add(g);
                        customPlan.TargetPids.Add(pid);
                        customPlan.EdgeDirs.Add($"SPAWN_P{pid}");
                    }
                    if (customOrdered.Count > 0)
                    {
                        IList customTyped = GameBridge.CreateTypedUnitGeneratorList(customOrdered);
                        if (customTyped != null && customTyped.Count > 0)
                        {
                            __result = customTyped;
                            MultiWaveSwarmContext.SetPlannedDispatch(__instance, customPlan);
                            ModLogger.Verbose($"[M4Swarm] HandCrafted Event#{eventId} waveIdx={nTriggered}: pids=[{string.Join(",", customPlan.TargetPids)}] via SPAWN_P* tags.");
                            return;
                        }
                    }
                }

                if (byDir.Count == 0) return;
                int mapNCells = GameBridge.GridNCells > 0 ? GameBridge.GridNCells : 360;

                if (TABCoopMod.Sync.OneSixTwoZeroZeroManager.IsActive && __result is IList origSelected && origSelected.Count > 0)
                {
                    var keepPlan = new MultiWaveSwarmContext.PlannedDispatch { SwarmPidMask = swarmMask };
                    for (int i = 0; i < origSelected.Count; i++)
                    {
                        object g = origSelected[i];
                        if (g == null) continue;
                        string dir = GameBridge.GetUnitGeneratorName(g) ?? string.Empty;
                        byte nearestPid = MultiWaveSwarmContext.FindNearestSwarmOwnerForEdge(dir, mapNCells, swarmPids);
                        if (nearestPid == 0) continue;
                        keepPlan.Generators.Add(g);
                        keepPlan.TargetPids.Add(nearestPid);
                        keepPlan.EdgeDirs.Add(dir);
                    }
                    if (keepPlan.Generators.Count > 0)
                        MultiWaveSwarmContext.SetPlannedDispatch(__instance, keepPlan);
                    return;
                }

                var plan = MultiWaveSwarmContext.BuildDispatchPlan(
                    eventId,
                    nTriggered,
                    false,
                    swarmPids,
                    byDir,
                    mapNCells,
                    out var orderedGenerators);
                plan.SwarmPidMask = swarmMask;

                if (orderedGenerators != null && orderedGenerators.Count > 0)
                {
                    plan.Generators.AddRange(orderedGenerators);
                    IList typed = GameBridge.CreateTypedUnitGeneratorList(orderedGenerators);
                    if (typed != null && typed.Count > 0)
                    {
                        __result = typed;
                        MultiWaveSwarmContext.SetPlannedDispatch(__instance, plan);
                        ModLogger.Verbose($"[M4Swarm] Event#{eventId} waveIdx={nTriggered} (maxReps={maxReps}): edges=[{string.Join(",", plan.EdgeDirs)}] pids=[{string.Join(",", plan.TargetPids)}] merge={plan.MergeFactor}");
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[M4Swarm] LevelEventPickGeneratorsPatch error: {ex.Message}");
            }
        }
    }

    [HarmonyPatch]
    internal static class LevelEventBuildEntityCountsPatch
    {
        static MethodBase TargetMethod()
        {
            var type = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXLevelEvent);
            return type != null ? AccessTools.Method(type, ObfuscatedSymbols.Method_LevelEvent_BuildEntityCounts) : null;
        }

        static void Postfix(object __instance, Dictionary<DXEntityTemplate, int> __result)
        {
            if (!MultiWaveSwarmContext.IsActive || __instance == null || __result == null || __result.Count == 0)
                return;
            if (TABCoopMod.Sync.OneSixTwoZeroZeroManager.IsActive)
                return;

            // Legacy high-multiplier pre-repMult compression is now strictly isolated to the opt-in
            // "BalancedPlus" (联机均衡+) preset; default "Balanced" runs post-repMult in EndTrigger,
            // and "Vanilla" skips wave compression completely.
            if (MultiWaveSwarmContext.ResolveEffectiveBalancePreset() != CoopBalancePreset.BalancedPlus)
                return;

            try
            {
                if (!MultiWaveSwarmContext.IsWaveEligibleForCompression(__instance, out bool isFinalSwarm))
                    return;

                int nTriggered = Math.Max(1, GameBridge.GetLevelEventNTimesTriggered(__instance));
                GameBridge.GetLevelEventRepetitionScale(__instance, out float factorPerRep, out float maxFactor);
                float repNum = factorPerRep != 0f ? (nTriggered - 1) * factorPerRep : 0f;
                if (maxFactor > 0f) repNum = Math.Min(maxFactor, repNum);
                float repMult = Math.Max(0.1f, 1f + repNum);

                int cap = isFinalSwarm ? 1400 : 850;
                int totalEffective = 0;
                var compressibleKeys = new List<DXEntityTemplate>();

                foreach (var kv in __result)
                {
                    if (kv.Key == null || kv.Value <= 0) continue;
                    int eff = Math.Max(1, (int)Math.Round(kv.Value * repMult));
                    totalEffective += eff;
                    if (IsLowTierSwarmTemplate(kv.Key))
                        compressibleKeys.Add(kv.Key);
                }

                if (totalEffective <= cap || compressibleKeys.Count == 0)
                    return;

                int excess = totalEffective - cap;
                int totalLowEff = 0;
                foreach (var tpl in compressibleKeys)
                    totalLowEff += Math.Max(1, (int)Math.Round(__result[tpl] * repMult));

                if (totalLowEff <= 0) return;

                int actualRemovedEff = 0;
                int remainingExcess = excess;
                for (int i = 0; i < compressibleKeys.Count && remainingExcess > 0; i++)
                {
                    var tpl = compressibleKeys[i];
                    int origRaw = __result[tpl];
                    int origEff = Math.Max(1, (int)Math.Round(origRaw * repMult));
                    int shareEff = (i == compressibleKeys.Count - 1)
                        ? remainingExcess
                        : (int)Math.Round(excess * (origEff / (double)totalLowEff));
                    shareEff = Math.Min(origEff, Math.Max(0, shareEff));

                    int rawReduce = Math.Min(origRaw, (int)Math.Ceiling(shareEff / repMult));
                    if (rawReduce <= 0 && shareEff > 0 && origRaw > 0)
                        rawReduce = 1;

                    if (rawReduce > 0)
                    {
                        int effRemoved = (int)Math.Round(rawReduce * repMult);
                        actualRemovedEff += effRemoved;
                        remainingExcess = Math.Max(0, remainingExcess - effRemoved);

                        int newRaw = origRaw - rawReduce;
                        if (newRaw <= 0) __result.Remove(tpl);
                        else __result[tpl] = newRaw;
                    }
                }

                if (actualRemovedEff <= 0) return;

                // Defense-aware differential condensation for 75% overflow:
                // Chubby 8:1 (wall tank, survives AoE), Venom 5:1 (ranged AoE over walls), Harpy 7:1 (wall-jumper);
                // 25% at 180:1 into 1-3 (4 for SwarmHunter) ZombieMutants.
                var tendency = FactionOwnershipTracker.ActiveMutationTendency;
                GetTendencyWeights(tendency, out int wChubby, out int wVenom, out int wHarpy);
                int weightSum = Math.Max(1, wChubby + wVenom + wHarpy);

                double eliteBudget = actualRemovedEff * 0.75;
                int chubbyEff = Math.Max(0, (int)Math.Round((eliteBudget * (wChubby / (double)weightSum)) / 8.0));
                int venomEff = Math.Max(0, (int)Math.Round((eliteBudget * (wVenom / (double)weightSum)) / 5.0));
                int harpyEff = Math.Max(0, (int)Math.Round((eliteBudget * (wHarpy / (double)weightSum)) / 7.0));
                int elitesEff = chubbyEff + venomEff + harpyEff;
                if (elitesEff == 0 && eliteBudget > 0)
                {
                    venomEff = 1;
                    elitesEff = 1;
                }

                AddTemplateEffective(__result, GameBridge.GetEntityTemplateByType(GameBridge.TypeZombieStrongA), chubbyEff, repMult);
                AddTemplateEffective(__result, GameBridge.GetEntityTemplateByType(GameBridge.TypeZombieVenom), venomEff, repMult);
                AddTemplateEffective(__result, GameBridge.GetEntityTemplateByType(GameBridge.TypeZombieHarpy), harpyEff, repMult);

                float mutantBoost = tendency == MutationTendency.SwarmHunter ? 1.5f : 1.0f;
                int maxMutants = tendency == MutationTendency.SwarmHunter ? 4 : 3;
                int mutantsEff = Math.Max(1, Math.Min(maxMutants, (int)Math.Round(actualRemovedEff * 0.25 * mutantBoost / 180.0)));
                AddTemplateEffective(__result, GameBridge.GetEntityTemplateByType(GameBridge.TypeZombieMutant), mutantsEff, repMult);

                int giantsAdded = 0;
                if (isFinalSwarm)
                {
                    var giantTpl = GameBridge.GetEntityTemplateByType(GameBridge.TypeZombieGiant);
                    if (giantTpl != null)
                    {
                        AddTemplateEffective(__result, giantTpl, 1, repMult);
                        giantsAdded = 1;
                    }
                }

                MultiWaveSwarmContext.MarkLateCompressed(mutantsEff, giantsAdded);
                ModLogger.Info($"[M4Swarm] Compressed overflow: totalEff={totalEffective} cap={cap} removedEff={actualRemovedEff} -> elites={elitesEff} (C={chubbyEff}/V={venomEff}/H={harpyEff}) mutants={mutantsEff} giants={giantsAdded} tendency={tendency}");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[M4Swarm] LevelEventBuildEntityCountsPatch error: {ex.Message}");
            }
        }

        private static bool IsLowTierSwarmTemplate(DXEntityTemplate tpl)
        {
            string id = tpl?.Entity?.GetType()?.FullName ?? string.Empty;
            return id == ObfuscatedSymbols.Type_ZombieWeakA
                || id == ObfuscatedSymbols.Type_ZombieWorkerA
                || id == ObfuscatedSymbols.Type_ZombieMediumA
                || id == ObfuscatedSymbols.Type_ZombieDressedA;
        }

        private static void GetTendencyWeights(MutationTendency tendency, out int chubby, out int venom, out int harpy)
        {
            switch (tendency)
            {
                case MutationTendency.HeavyArmor:
                    chubby = 70; venom = 15; harpy = 15;
                    break;
                case MutationTendency.Caustic:
                    chubby = 20; venom = 65; harpy = 15;
                    break;
                case MutationTendency.SwarmHunter:
                    chubby = 20; venom = 20; harpy = 60;
                    break;
                default:
                    chubby = 45; venom = 35; harpy = 20;
                    break;
            }
        }

        private static void AddTemplateEffective(Dictionary<DXEntityTemplate, int> dict, DXEntityTemplate tpl, int effCount, float repMult)
        {
            if (dict == null || tpl == null || effCount <= 0) return;
            int rawAdd = Math.Max(1, (int)Math.Round(effCount / repMult));
            if (dict.TryGetValue(tpl, out int existing))
                dict[tpl] = existing + rawAdd;
            else
                dict[tpl] = rawAdd;
        }
    }

    [HarmonyPatch]
    internal static class LevelEventTriggerPatch
    {
        static MethodBase TargetMethod()
        {
            var type = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXLevelEvent);
            return type != null ? AccessTools.Method(type, ObfuscatedSymbols.Method_LevelEvent_Trigger) : null;
        }

        static void Prefix(object __instance, out Dictionary<object, int> __state)
        {
            __state = null;
            if (__instance == null) return;

            bool wantArchonPlus = MultiWaveSwarmContext.IsArchonBalancedPlusActive
                && MultiWaveSwarmContext.IsWaveEligibleForCompression(__instance, out _);
            bool wantPeriodicPin = MultiWaveSwarmContext.IsPeriodicWavePinningActive
                && GameBridge.IsLevelEventPeriodicSwarm(__instance, out bool isFinal, out bool showCountdown, out bool attackCc, out _)
                && MultiWaveSwarmContext.ShouldPinPeriodicWaveSpawn(isFinal, showCountdown, attackCc);

            if (wantArchonPlus || wantPeriodicPin)
            {
                __state = MultiWaveSwarmContext.SnapshotEdgeGeneratorRequestCounts();
            }

            if (MultiWaveSwarmContext.IsActive)
                MultiWaveSwarmContext.BeginTrigger(__instance);
        }

        static void Postfix(object __instance, Dictionary<object, int> __state)
        {
            if (__instance == null) return;
            if (MultiWaveSwarmContext.IsActive)
                MultiWaveSwarmContext.EndTrigger(__instance);
            else if (__state != null && MultiWaveSwarmContext.IsArchonBalancedPlusActive)
                MultiWaveSwarmContext.CompressQueuedRequestsArchonBalancedPlus(__instance, __state);

            if (__state != null && MultiWaveSwarmContext.IsPeriodicWavePinningActive)
                MultiWaveSwarmContext.PinPeriodicWaveSpawnPoints(__instance, __state);
            if (GameBridge.IsLevelEventAllInfectedToCC(__instance))
                GameBridge.PrewarmFinalSwarmMapZombiesParallel();
        }
    }

    [HarmonyPatch]
    internal static class UnitGeneratorUpdatePatch
    {
        private static FieldInfo _fieldSpawnBuffer;
        private static PropertyInfo _propRequests;

        internal struct ReqSnapshot
        {
            public object Req;
            public ulong EventId;
            public int BeforeCount;
            public int Dispersion;
            public int Seed;
        }

        internal struct UpdateState
        {
            public bool HasSpawnCheck;
            public int PrevBufCount;
            public List<ReqSnapshot> Snapshots;
            public DXEntity GenEntity;
            public RectangleF SavedArea;
            public bool RestoresArea;
            public bool NeedsPerReqPin;
        }

        static MethodBase TargetMethod()
        {
            var type = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CUnitGenerator);
            if (type == null) return null;
            _fieldSpawnBuffer = AccessTools.Field(type, ObfuscatedSymbols.Field_CUnitGenerator_SpawnBuffer);
            _propRequests = AccessTools.Property(type, "Requests");
            return AccessTools.Method(type, ObfuscatedSymbols.Method_CUnitGenerator_Update);
        }

        static void Prefix(object __instance, out UpdateState __state)
        {
            __state = default(UpdateState);
            if (__instance == null || _fieldSpawnBuffer == null || _propRequests == null)
                return;

            try
            {
                var reqs = _propRequests.GetValue(__instance) as IList;
                if (reqs == null || reqs.Count == 0)
                    return;

                bool multiWaveActive = MultiWaveSwarmContext.IsActive;
                bool wantPrewarm = Determinism.LockstepClock.IsDeterministicModeActive;

                DXEntity genEntity = (__instance as DXComponent)?.Entity;
                RectangleF origArea = genEntity != null ? genEntity.Area : RectangleF.Empty;
                bool isStrip = genEntity != null && (origArea.Width > 6f || origArea.Height > 6f);

                bool anyPinnedPeriodic = false;
                bool allSamePinnedBox = isStrip;
                int commonSeed = 0;
                bool hasFirstSeed = false;

                for (int i = 0; i < reqs.Count; i++)
                {
                    object r = reqs[i];
                    if (r == null) continue;
                    int disp = GameBridge.GetGenerationRequestMaxDispersion(r);
                    int seed = GameBridge.GetGenerationRequestSeed(r);
                    if (disp == MultiWaveSwarmContext.CompactPeriodicDispersion && isStrip)
                    {
                        anyPinnedPeriodic = true;
                        if (!hasFirstSeed)
                        {
                            commonSeed = seed;
                            hasFirstSeed = true;
                        }
                        else if (seed != commonSeed)
                        {
                            allSamePinnedBox = false;
                        }
                    }
                    else
                    {
                        allSamePinnedBox = false;
                    }
                }

                if (!multiWaveActive && !wantPrewarm && !anyPinnedPeriodic)
                    return;

                var buf = _fieldSpawnBuffer.GetValue(__instance) as List<DXEntity>;
                if (buf == null) return;

                bool restoresArea = false;
                bool needsPerReqPin = false;
                if (anyPinnedPeriodic && genEntity != null)
                {
                    if (allSamePinnedBox && hasFirstSeed)
                    {
                        genEntity.Area = MultiWaveSwarmContext.ComputePinnedSceneBox(
                            origArea,
                            MultiWaveSwarmContext.CompactPeriodicDispersion,
                            commonSeed);
                        restoresArea = true;
                    }
                    else
                    {
                        needsPerReqPin = true;
                    }
                }

                List<ReqSnapshot> snaps = null;
                if (multiWaveActive || needsPerReqPin)
                {
                    snaps = new List<ReqSnapshot>(reqs.Count);
                    for (int i = reqs.Count - 1; i >= 0; i--)
                    {
                        object r = reqs[i];
                        if (r == null) continue;
                        ulong evId = GameBridge.GetGenerationRequestEventId(r);
                        int cnt = GameBridge.GetGenerationRequestCount(r);
                        int disp = GameBridge.GetGenerationRequestMaxDispersion(r);
                        int seed = GameBridge.GetGenerationRequestSeed(r);
                        snaps.Add(new ReqSnapshot
                        {
                            Req = r,
                            EventId = evId,
                            BeforeCount = cnt,
                            Dispersion = disp,
                            Seed = seed
                        });
                    }
                }

                __state = new UpdateState
                {
                    HasSpawnCheck = true,
                    PrevBufCount = buf.Count,
                    Snapshots = snaps,
                    GenEntity = genEntity,
                    SavedArea = origArea,
                    RestoresArea = restoresArea,
                    NeedsPerReqPin = needsPerReqPin
                };
            }
            catch { }
        }

        static Exception Finalizer(Exception __exception, UpdateState __state)
        {
            if (__exception != null && __state.RestoresArea && __state.GenEntity != null)
            {
                try { __state.GenEntity.Area = __state.SavedArea; } catch { }
            }
            return __exception;
        }

        static void Postfix(object __instance, UpdateState __state)
        {
            if (__state.RestoresArea && __state.GenEntity != null)
            {
                try { __state.GenEntity.Area = __state.SavedArea; } catch { }
            }

            if (!__state.HasSpawnCheck || __instance == null || _fieldSpawnBuffer == null)
                return;

            try
            {
                var buf = _fieldSpawnBuffer.GetValue(__instance) as List<DXEntity>;
                if (buf == null || buf.Count <= __state.PrevBufCount)
                    return;

                if (__state.Snapshots != null)
                {
                    bool isWorld = __state.GenEntity?.Template != null
                        && __state.GenEntity.Template.DrawingLayer != DXEntityTemplate.TypeOfDrawingLayer.Object;
                    int cursor = __state.PrevBufCount;
                    for (int i = 0; i < __state.Snapshots.Count && cursor < buf.Count; i++)
                    {
                        var snap = __state.Snapshots[i];
                        int afterCount = GameBridge.GetGenerationRequestCount(snap.Req);
                        int spawned = snap.BeforeCount - afterCount;
                        if (spawned <= 0) continue;

                        byte targetPid = FactionOwnershipTracker.GetSubSwarmEventTarget(snap.EventId);
                        int end = Math.Min(buf.Count, cursor + spawned);

                        if (__state.NeedsPerReqPin && __state.GenEntity != null
                            && snap.Dispersion == MultiWaveSwarmContext.CompactPeriodicDispersion)
                        {
                            RectangleF box = MultiWaveSwarmContext.ComputePinnedSceneBox(
                                __state.SavedArea,
                                snap.Dispersion,
                                snap.Seed);
                            uint pinConnMask = 1u;
                            if (cursor < end && buf[cursor] != null)
                                pinConnMask |= buf[cursor].PathfindingBlockMask;
                            bool hasPinConn = MultiWaveSwarmContext.TryGetBaseConnectivityForUnitSpawn(
                                pinConnMask,
                                out int[] pinCompIds,
                                out int pinCompW,
                                out int pinCompH,
                                out HashSet<int> pinCcComps);
                            for (int k = cursor; k < end; k++)
                            {
                                var z = buf[k];
                                if (z == null || z.Disposed) continue;
                                PointF fallbackWp = PointF.Empty;
                                bool hasFallback = false;
                                bool placedReachable = false;
                                for (int t = 0; t < 16; t++)
                                {
                                    int sMix = snap.Seed ^ (int)z.ID ^ (t * 0x45D9F3B);
                                    float sx = box.Left + box.Width * (((uint)sMix & 0xFFFFu) / 65536f);
                                    float sy = box.Top + box.Height * ((((uint)sMix >> 16) & 0xFFFFu) / 65536f);
                                    PointF wp = isWorld ? new PointF(sx, sy) : DXWorldGrid.WorldPointFromScenePoint(new PointF(sx, sy));
                                    Point wc = DXWorldGrid.CellFromPoint(wp);
                                    if (DXWorldGrid.ExistCell(wc, 1) && DXWorldGrid.IsCellAvailable(wc, z.PathfindingBlockMask))
                                    {
                                        if (!hasFallback)
                                        {
                                            fallbackWp = wp;
                                            hasFallback = true;
                                        }
                                        if (!hasPinConn || Determinism.DeterministicPathfindingPatch.IsCellInAnyComponent(
                                            pinCompIds, pinCompW, pinCompH, wc.X, wc.Y, pinCcComps))
                                        {
                                            z.Position = wp;
                                            if (z.SceneObject != null)
                                            {
                                                z.SceneObject.Area = z.Area;
                                                z.SceneObject.Z = z.GetZ();
                                            }
                                            placedReachable = true;
                                            break;
                                        }
                                    }
                                }
                                if (!placedReachable && hasFallback)
                                {
                                    z.Position = fallbackWp;
                                    if (z.SceneObject != null)
                                    {
                                        z.SceneObject.Area = z.Area;
                                        z.SceneObject.Z = z.GetZ();
                                    }
                                }
                            }
                        }

                        if (targetPid != 0)
                        {
                            for (int k = cursor; k < end; k++)
                            {
                                var z = buf[k];
                                if (z != null && z.ID != 0UL)
                                    FactionOwnershipTracker.SetZombieSwarmTarget(z.ID, targetPid);
                            }
                        }
                        cursor = end;
                    }
                }

                // Proactively pre-solve unique 2x2-clustered A* paths for spawned attack-wave
                // zombies in parallel before DXGame.InvokeOnStartFrame -> AddToScene triggers CMovable.
                int spawnedTotal = buf.Count - __state.PrevBufCount;
                if (spawnedTotal >= 4 && Determinism.LockstepClock.IsDeterministicModeActive)
                {
                    bool isMultiFaction = CoopSessionManager.IsMultiFactionActive
                        || (FactionOwnershipTracker.IsInitialized && FactionOwnershipTracker.ActivePlayerCount >= 2);
                    DXEntity sharedCc = isMultiFaction ? null : GameBridge.GetCommandCenterEntity();
                    Point sharedCcCell = sharedCc != null && !sharedCc.Disposed ? sharedCc.Cell : Point.Empty;
                    bool hasSharedCc = sharedCc != null && !sharedCc.Disposed;

                    var batch = new List<Determinism.DeterministicPathfindingPatch.PathPrewarmItem>(spawnedTotal);
                    for (int k = __state.PrevBufCount; k < buf.Count; k++)
                    {
                        var z = buf[k];
                        if (z == null || z.Disposed) continue;
                        if (!GameBridge.GetUnitAttackCommandCenter(z)) continue;

                        Point endCell;
                        if (isMultiFaction)
                        {
                            var cc = FactionOwnershipTracker.PickTargetCommandCenterForZombie(z, splitDistantById: true);
                            if (cc == null || cc.Disposed) continue;
                            endCell = cc.Cell;
                        }
                        else
                        {
                            if (!hasSharedCc) continue;
                            endCell = sharedCcCell;
                        }

                        int cs = (int)Math.Ceiling(2f * z.Radius);
                        if (cs < 1) cs = 1;
                        else if (cs > 3) cs = 3;

                        uint mask = GameBridge.GetEntityPathfindingMask(z);
                        batch.Add(new Determinism.DeterministicPathfindingPatch.PathPrewarmItem
                        {
                            CellSize = cs,
                            Start = z.Cell,
                            End = endCell,
                            Mask = mask,
                            MaxNodes = null
                        });
                    }
                    if (batch.Count >= 4)
                        Determinism.DeterministicPathfindingPatch.PrewarmUniquePathsParallel(batch);
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[M4Swarm] UnitGeneratorUpdatePatch Postfix error: {ex.Message}");
            }
        }
    }
}
