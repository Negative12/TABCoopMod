using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using DXVision;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Sync;
using TABCoopMod.UI;
using ZX;

namespace TABCoopMod.Testing
{
    /// <summary>
    /// Controlled in-memory benchmark harness for measuring unit faction ring CPU/GPU cost across
    /// ring counts (0..2000+) and update strategies (Legacy50ms / LegacyFullFps / Option1).
    /// Zero overhead when IsActive is false.
    /// </summary>
    public static class RingBench
    {
        public static volatile bool IsActive;
        public static volatile bool ProtectBenchUnits = true;

        private sealed class PatrolEntry
        {
            public DXEntity Entity;
            public PointF PointA;
            public PointF PointB;
            public bool GoingToB;
        }

        private static readonly List<PatrolEntry> _patrolUnits = new List<PatrolEntry>(2048);
        private static readonly HashSet<ulong> _benchUnitIds = new HashSet<ulong>();
        private static readonly List<ulong> _fakeBuildingIds = new List<ulong>(2048);

        internal static bool IsProtectedBenchEntity(ulong entityId) =>
            IsActive && ProtectBenchUnits && entityId != 0UL && _benchUnitIds.Contains(entityId);

        public static Dictionary<string, object> PrepareOwnershipForSolo()
        {
            if (DXGame.Current == null || DXLevel.Current == null)
                throw new InvalidOperationException("No active level loaded");

            if (!LockstepClock.IsDeterministicModeActive)
                LockstepClock.CalibrateEntityIdCounterFromLoadedLevel(20261204);

            bool restoredFromSave = false;
            if (!FactionOwnershipTracker.IsInitialized)
                restoredFromSave = FactionOwnershipTracker.TryLoadLevelMetadataFromScriptVariables();

            CoopSessionManager.ApplySyncedMultiFactionSettings(CoopGameMode.MultiFaction, MultiFactionDefeatRule.AllBasesLost);

            if (!FactionOwnershipTracker.IsInitialized)
                FactionOwnershipTracker.AssignInitialOwnershipFromLevel(2);

            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["restoredFromSave"] = restoredFromSave,
                ["isModCreatedLevel"] = FactionOwnershipTracker.IsModCreatedLevel,
                ["trackedOwners"] = FactionOwnershipTracker.TrackedEntityCount,
                ["activePlayerCount"] = FactionOwnershipTracker.ActivePlayerCount,
                ["ccs"] = GameBridge.GetAllCommandCenters(aliveOnly: true).Count
            };
        }
        private static int _lastKickTick = -1;
        private static object _patrolCmd;
        private static object _travelCmd;

        // Windowed timing accumulators (main thread except publish counters guarded via Interlocked)
        private static long _windowStartTs;
        private static long _lastFrameWallTs;
        private static int _frameCount;
        private static double _sumFrameMs;
        private static double _maxFrameMs;
        private static readonly List<double> _frameSamples = new List<double>(2048);

        private static int _sceneSamples;
        private static double _sumSceneMs;
        private static double _sumDrawMs;
        private static double _sumSetCamMs;
        private static double _pendingSetCamMs;

        private static int _ringMainFrames;
        private static int _ringMainActualCalls;
        private static double _sumRingMainMs;
        private static double _maxRingMainMs;
        private static int _lastActiveRings;
        private static int _lastPoolSize;
        private static int _lastCandidateCount;

        private static long _publishTicksSum;
        private static long _publishTicksMax;
        private static int _publishCalls;
        private static int _lastPublishCandidates;
        private static readonly double _swToMs = 1000.0 / Stopwatch.Frequency;

        public static void ResetStats()
        {
            _windowStartTs = Stopwatch.GetTimestamp();
            _lastFrameWallTs = 0L;
            _frameCount = 0;
            _sumFrameMs = 0.0;
            _maxFrameMs = 0.0;
            _frameSamples.Clear();

            _sceneSamples = 0;
            _sumSceneMs = 0.0;
            _sumDrawMs = 0.0;
            _sumSetCamMs = 0.0;
            _pendingSetCamMs = 0.0;

            _ringMainFrames = 0;
            _ringMainActualCalls = 0;
            _sumRingMainMs = 0.0;
            _maxRingMainMs = 0.0;

            System.Threading.Interlocked.Exchange(ref _publishTicksSum, 0L);
            System.Threading.Interlocked.Exchange(ref _publishTicksMax, 0L);
            System.Threading.Interlocked.Exchange(ref _publishCalls, 0);
        }

        public static void RecordFrameWallTick()
        {
            if (!IsActive) return;
            long now = Stopwatch.GetTimestamp();
            if (_lastFrameWallTs > 0L)
            {
                double dt = (now - _lastFrameWallTs) * _swToMs;
                if (dt > 0.0 && dt < 2000.0)
                {
                    _frameCount++;
                    _sumFrameMs += dt;
                    if (dt > _maxFrameMs) _maxFrameMs = dt;
                    if (_frameSamples.Count < 4096)
                        _frameSamples.Add(dt);
                }
            }
            _lastFrameWallTs = now;
        }

        public static void RecordSetCameraDuration(double setCameraMs)
        {
            if (!IsActive) return;
            _pendingSetCamMs = setCameraMs;
        }

        public static void RecordSceneRenderSample(double sceneMs, double drawMs)
        {
            if (!IsActive) return;
            _sceneSamples++;
            _sumSceneMs += sceneMs;
            _sumDrawMs += drawMs;
            _sumSetCamMs += _pendingSetCamMs;
            _pendingSetCamMs = 0.0;
        }

        public static void RecordMainRingWork(double elapsedMs, bool executedWork, int activeRings, int poolSize, int candidateCount)
        {
            if (!IsActive) return;
            _ringMainFrames++;
            if (executedWork)
            {
                _ringMainActualCalls++;
                _sumRingMainMs += elapsedMs;
                if (elapsedMs > _maxRingMainMs) _maxRingMainMs = elapsedMs;
            }
            _lastActiveRings = activeRings;
            _lastPoolSize = poolSize;
            _lastCandidateCount = candidateCount;
        }

        public static void RecordPublishWork(long elapsedStopwatchTicks, int candidateCount)
        {
            if (!IsActive) return;
            System.Threading.Interlocked.Add(ref _publishTicksSum, elapsedStopwatchTicks);
            System.Threading.Interlocked.Increment(ref _publishCalls);
            System.Threading.Volatile.Write(ref _lastPublishCandidates, candidateCount);
            while (true)
            {
                long curMax = System.Threading.Volatile.Read(ref _publishTicksMax);
                if (elapsedStopwatchTicks <= curMax) break;
                if (System.Threading.Interlocked.CompareExchange(ref _publishTicksMax, elapsedStopwatchTicks, curMax) == curMax)
                    break;
            }
        }

        public static object Setup(int unitCount, int fakeBuildings, float camWidth, float clearRadius = 65f, bool protectBenchUnits = true)
        {
            var game = DXGame.Current;
            var scene = DXScene.Current;
            if (game == null || scene == null || DXLevel.Current == null)
                throw new InvalidOperationException("No active level loaded for RingBench.Setup");

            CleanupPreviousBenchEntities(game);
            ProtectBenchUnits = protectBenchUnits;

            if (camWidth <= 10f) camWidth = 72f;
            if (clearRadius < 0f) clearRadius = 0f;

            // Ensure deterministic sandbox + Multi-Faction ownership state is initialized locally.
            PrepareOwnershipForSolo();

            DXEntity cc1 = FactionOwnershipTracker.GetPrimaryCommandCenterForPlayer(1)
                ?? GameBridge.GetCommandCenterEntity();
            PointF centerWorld = cc1 != null
                ? cc1.Position
                : new PointF(DXWorldGrid.NCells * 0.5f, DXWorldGrid.NCells * 0.5f);

            // Optionally clear zombies near arena center so bench units do not collapse mid-sweep.
            var toRemove = new List<DXEntity>();
            if (clearRadius > 0.1f)
            {
                float rSq = clearRadius * clearRadius;
                foreach (DXEntity e in game.Entities)
                {
                    if (e == null || e.Disposed) continue;
                    if (GameBridge.IsZombieType(e.GetType()))
                    {
                        float dx = e.Position.X - centerWorld.X;
                        float dy = e.Position.Y - centerWorld.Y;
                        if (dx * dx + dy * dy <= rSq)
                            toRemove.Add(e);
                    }
                }
            }
            for (int i = 0; i < toRemove.Count; i++)
            {
                try
                {
                    toRemove[i].RemoveFromScene();
                    toRemove[i].Dispose();
                }
                catch { }
            }

            if (!GameBridge.SetCameraWorld(centerWorld, camWidth))
                throw new InvalidOperationException("SetCameraWorld failed");

            RectangleF camScene = scene.CameraArea;
            RectangleF innerCam = camScene;
            innerCam.Inflate(-Math.Min(6f, camScene.Width * 0.12f), -Math.Min(4.5f, camScene.Height * 0.14f));

            uint[,] grid1 = null;
            var gridsDict = HarmonyLib.AccessTools.Field(typeof(DXWorldGrid), "Grids")?.GetValue(null) as Dictionary<int, uint[,]>;
            gridsDict?.TryGetValue(1, out grid1);
            int gN = DXWorldGrid.NCells;

            var walkableCells = new List<Point>(1024);
            var cellSet = new HashSet<long>();
            int minWx = Math.Max(4, (int)Math.Floor(centerWorld.X - 42));
            int maxWx = Math.Min(gN - 5, (int)Math.Ceiling(centerWorld.X + 42));
            int minWy = Math.Max(4, (int)Math.Floor(centerWorld.Y - 42));
            int maxWy = Math.Min(gN - 5, (int)Math.Ceiling(centerWorld.Y + 42));

            for (int wx = minWx; wx <= maxWx; wx++)
            {
                for (int wy = minWy; wy <= maxWy; wy++)
                {
                    if (grid1 != null && (grid1[wx, wy] & 1u) != 0u) continue;
                    PointF wpt = new PointF(wx + 0.5f, wy + 0.5f);
                    PointF spt = DXWorldGrid.ScenePointFromWorldPoint(wpt);
                    if (!innerCam.Contains(spt)) continue;
                    walkableCells.Add(new Point(wx, wy));
                    cellSet.Add(((long)wx << 32) | (uint)wy);
                }
            }

            if (walkableCells.Count == 0)
                throw new InvalidOperationException("No walkable cells found inside camera area");

            // Pick a clean center-most subset of walkable cells that can horizontally oscillate inside innerCam.
            DXEntityTemplate rangerTpl = GameBridge.GetEntityTemplateByType(GameBridge.TypeRanger);
            if (rangerTpl == null)
                throw new InvalidOperationException("Ranger template not found");

            EnsureCommandsResolved();

            long nextId = 8500000000L;
            while (game.GetEntityByID((ulong)nextId) != null)
                nextId += 10000L;

            float halfSweepScene = Math.Max(8f, Math.Min(16f, innerCam.Width * 0.28f));

            LockstepClock.EnterVisualVfxContext();
            try
            {
                for (int i = 0; i < unitCount; i++)
                {
                    Point baseCell = walkableCells[(i * 17) % walkableCells.Count];
                    float jx = ((i % 3) - 1) * 0.22f;
                    float jy = (((i / 3) % 3) - 1) * 0.22f;
                    PointF spawnPos = new PointF(
                        LockstepClock.QuantizeCoord(baseCell.X + 0.5f + jx),
                        LockstepClock.QuantizeCoord(baseCell.Y + 0.5f + jy));

                    DXEntity ent = rangerTpl.CreateInstance() as DXEntity;
                    if (ent == null) continue;

                    ulong eid = (ulong)(nextId + i);
                    ent.ID = eid;
                    byte owner = (byte)((i % 3) + 1);
                    FactionOwnershipTracker.SetOwner(eid, owner);
                    GameBridge.SetEntityTeamAndRelation(ent, ZXTeamType.Player, ZXRelationshipType.Friend);
                    ent.LastPosition = spawnPos;
                    ent.Position = spawnPos;
                    ent.InvokeAddToScene();

                    PointF sOrig = DXWorldGrid.ScenePointFromWorldPoint(spawnPos);
                    float targetSx = sOrig.X <= innerCam.X + innerCam.Width * 0.5f
                        ? Math.Min(innerCam.Right - 1.5f, sOrig.X + halfSweepScene)
                        : Math.Max(innerCam.Left + 1.5f, sOrig.X - halfSweepScene);
                    PointF sTarget = new PointF(targetSx, sOrig.Y);
                    PointF wTarget = DXWorldGrid.WorldPointFromScenePoint(sTarget);
                    Point targetCell = FindNearestWalkableInSet(wTarget, cellSet, walkableCells, baseCell);
                    PointF ptB = new PointF(targetCell.X + 0.5f, targetCell.Y + 0.5f);

                    _benchUnitIds.Add(eid);
                    _patrolUnits.Add(new PatrolEntry
                    {
                        Entity = ent,
                        PointA = spawnPos,
                        PointB = ptB,
                        GoingToB = true
                    });
                }

                GameBridge.FlushStartFramePostMethods();

                for (int i = 0; i < _patrolUnits.Count; i++)
                {
                    var p = _patrolUnits[i];
                    byte owner = FactionOwnershipTracker.GetOwner(p.Entity.ID);
                    if (owner >= 1 && owner <= 3)
                        GameBridge.RefreshEntityFactionColor(p.Entity, FactionOwnershipTracker.GetPlayerColor(owner));
                    if (p.Entity.SceneObject != null)
                    {
                        p.Entity.SceneObject.Visible = true;
                        p.Entity.SceneObject.Opacity = 1f;
                    }
                    IssueUnitTravel(p.Entity, p.PointB);
                }

                // Optional synthetic building IDs in FactionOwnershipTracker to mirror mid/late Multi-Faction maps.
                for (int b = 0; b < fakeBuildings; b++)
                {
                    ulong fakeId = 9500000000UL + (ulong)b;
                    FactionOwnershipTracker.SetOwner(fakeId, (byte)((b % 3) + 1));
                    _fakeBuildingIds.Add(fakeId);
                }
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }

            IsActive = true;
            _lastKickTick = game.IAIterationInt;
            game.Paused = false;
            AllyOverlayRenderer.PublishUnitFactionRingCandidates(game);
            ResetStats();

            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["spawned"] = _patrolUnits.Count,
                ["walkableCellsInView"] = walkableCells.Count,
                ["fakeBuildings"] = _fakeBuildingIds.Count,
                ["camSceneW"] = Math.Round(camScene.Width, 2),
                ["camSceneH"] = Math.Round(camScene.Height, 2),
                ["zombiesRemoved"] = toRemove.Count,
                ["mode"] = AllyOverlayRenderer.RingMode.ToString(),
                ["ringCap"] = AllyOverlayRenderer.EffectiveRingCap
            };
        }

        private static void CleanupPreviousBenchEntities(DXGame game)
        {
            IsActive = false;
            for (int i = 0; i < _patrolUnits.Count; i++)
            {
                var ent = _patrolUnits[i].Entity;
                if (ent != null && !ent.Disposed)
                {
                    FactionOwnershipTracker.RemoveEntity(ent.ID);
                    try
                    {
                        ent.RemoveFromScene();
                        ent.Dispose();
                    }
                    catch { }
                }
            }
            _patrolUnits.Clear();
            _benchUnitIds.Clear();

            for (int i = 0; i < _fakeBuildingIds.Count; i++)
                FactionOwnershipTracker.RemoveEntity(_fakeBuildingIds[i]);
            _fakeBuildingIds.Clear();

            AllyOverlayRenderer.ClearUnitFactionRings();
            ResetStats();
        }

        private static void EnsureCommandsResolved()
        {
            if (_patrolCmd == null)
            {
                Type tPatrol = GameBridge.GameAssembly?.GetType("ZX.Commands.Patrol");
                if (tPatrol != null) _patrolCmd = GameBridge.GetCommandGeneric(tPatrol);
            }
            if (_travelCmd == null)
            {
                Type tTravel = GameBridge.GameAssembly?.GetType("ZX.Commands.Travel");
                if (tTravel != null) _travelCmd = GameBridge.GetCommandGeneric(tTravel);
            }
        }

        private static Point FindNearestWalkableInSet(PointF target, HashSet<long> cellSet, List<Point> fallbackList, Point fallback)
        {
            int tx = (int)Math.Round(target.X);
            int ty = (int)Math.Round(target.Y);
            for (int r = 0; r <= 6; r++)
            {
                for (int dx = -r; dx <= r; dx++)
                {
                    for (int dy = -r; dy <= r; dy++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r) continue;
                        int cx = tx + dx, cy = ty + dy;
                        if (cellSet.Contains(((long)cx << 32) | (uint)cy))
                            return new Point(cx, cy);
                    }
                }
            }
            return fallback;
        }

        private static void IssueUnitPatrol(DXEntity unit, PointF target)
        {
            if (_patrolCmd == null || unit == null || unit.Disposed) return;
            object targetObj = GameBridge.CreateCommandTarget(target, SizeF.Empty, target, 0UL);
            if (targetObj != null)
                GameBridge.ExecuteCommandOnEntity(_patrolCmd, unit, targetObj);
        }

        private static void IssueUnitTravel(DXEntity unit, PointF target)
        {
            if (_travelCmd == null || unit == null || unit.Disposed) return;
            object targetObj = GameBridge.CreateCommandTarget(target, SizeF.Empty, target, 0UL);
            if (targetObj != null)
                GameBridge.ExecuteCommandOnEntity(_travelCmd, unit, targetObj);
        }

        public static void OnSimulationTick(int simTick)
        {
            if (!IsActive || _patrolUnits.Count == 0) return;
            if (_lastKickTick >= 0 && simTick - _lastKickTick < 12) return;
            _lastKickTick = simTick;

            EnsureCommandsResolved();
            LockstepClock.EnterVisualVfxContext();
            try
            {
                for (int i = 0; i < _patrolUnits.Count; i++)
                {
                    var p = _patrolUnits[i];
                    var e = p.Entity;
                    if (e == null || e.Disposed || !e.InScene) continue;

                    // Flip before arriving so Travel-ordered units keep marching without sitting idle in combat.
                    PointF dest = p.GoingToB ? p.PointB : p.PointA;
                    float dx = e.Position.X - dest.X;
                    float dy = e.Position.Y - dest.Y;
                    bool nearDest = (dx * dx + dy * dy) <= 6.25f;
                    bool idle = !GameBridge.IsEntityActivelyMoving(e) && !GameBridge.HasActiveUnitMoveOrActionOrder(e);
                    if (nearDest || idle)
                    {
                        p.GoingToB = !p.GoingToB;
                        PointF nextDest = p.GoingToB ? p.PointB : p.PointA;
                        IssueUnitTravel(e, nextDest);
                    }
                }
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }
        }

        public static object Configure(string modeStr, int ringCap, bool resetStats)
        {
            var prevMode = AllyOverlayRenderer.RingMode;
            int prevCap = AllyOverlayRenderer.EffectiveRingCap;

            if (!string.IsNullOrEmpty(modeStr))
            {
                switch (modeStr.Trim().ToLowerInvariant())
                {
                    case "option1":
                        AllyOverlayRenderer.RingMode = UnitRingUpdateMode.Option1;
                        break;
                    case "legacy_50ms":
                    case "legacy50ms":
                        AllyOverlayRenderer.RingMode = UnitRingUpdateMode.Legacy50ms;
                        break;
                    case "legacy_fps":
                    case "legacyfps":
                        AllyOverlayRenderer.RingMode = UnitRingUpdateMode.LegacyFullFps;
                        break;
                    default:
                        throw new ArgumentException($"Unknown ring_bench mode '{modeStr}'");
                }
            }

            if (ringCap >= -1)
                AllyOverlayRenderer.RingCapOverride = ringCap;

            if (prevMode != AllyOverlayRenderer.RingMode || AllyOverlayRenderer.EffectiveRingCap < prevCap)
                AllyOverlayRenderer.ClearUnitFactionRings();

            if (AllyOverlayRenderer.RingMode == UnitRingUpdateMode.Option1 && DXGame.Current != null)
                AllyOverlayRenderer.PublishUnitFactionRingCandidates(DXGame.Current);

            if (resetStats)
                ResetStats();

            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["mode"] = AllyOverlayRenderer.RingMode.ToString(),
                ["ringCap"] = AllyOverlayRenderer.EffectiveRingCap,
                ["resetStats"] = resetStats
            };
        }

        public static Dictionary<string, object> GetStats()
        {
            double elapsedSec = _windowStartTs > 0L
                ? Math.Max(0.001, (Stopwatch.GetTimestamp() - _windowStartTs) * _swToMs / 1000.0)
                : 0.0;
            double fps = _frameCount > 0 && elapsedSec > 0.0 ? _frameCount / elapsedSec : 0.0;
            double avgFrameMs = _frameCount > 0 ? _sumFrameMs / _frameCount : 0.0;
            double p95FrameMs = 0.0;
            if (_frameSamples.Count > 0)
            {
                var sorted = new List<double>(_frameSamples);
                sorted.Sort();
                int idx = Math.Min(sorted.Count - 1, (int)(sorted.Count * 0.95));
                p95FrameMs = sorted[idx];
            }

            double avgSceneMs = _sceneSamples > 0 ? _sumSceneMs / _sceneSamples : 0.0;
            double avgDrawMs = _sceneSamples > 0 ? _sumDrawMs / _sceneSamples : 0.0;
            double avgSetCamMs = _sceneSamples > 0 ? _sumSetCamMs / _sceneSamples : 0.0;
            double avgRingMainPerFrameMs = _ringMainFrames > 0 ? _sumRingMainMs / _ringMainFrames : 0.0;
            double avgRingMainPerCallMs = _ringMainActualCalls > 0 ? _sumRingMainMs / _ringMainActualCalls : 0.0;

            long pubSum = System.Threading.Volatile.Read(ref _publishTicksSum);
            long pubMax = System.Threading.Volatile.Read(ref _publishTicksMax);
            int pubCalls = System.Threading.Volatile.Read(ref _publishCalls);
            double avgPubMs = pubCalls > 0 ? (pubSum * _swToMs) / pubCalls : 0.0;
            double maxPubMs = pubMax * _swToMs;

            int movingCount = 0;
            int aliveBenchUnits = 0;
            for (int i = 0; i < _patrolUnits.Count; i++)
            {
                var e = _patrolUnits[i].Entity;
                if (e != null && !e.Disposed && e.InScene && GameBridge.IsEntityAlive(e))
                {
                    aliveBenchUnits++;
                    if (GameBridge.IsEntityActivelyMoving(e))
                        movingCount++;
                }
            }

            int totalEntities = 0;
            int aliveZombies = 0;
            int playerStructures = 0;
            int playerUnits = 0;
            var game = DXGame.Current;
            Type tStruct = GameBridge.TypeStructure;
            Type tHuman = GameBridge.TypeHuman;
            if (game?.Entities != null)
            {
                foreach (DXEntity e in game.Entities)
                {
                    if (e == null || e.Disposed) continue;
                    if ((e.ID & 0x8000000000000000UL) != 0) continue;
                    totalEntities++;
                    if (!e.InScene) continue;
                    if (GameBridge.IsZombieType(e.GetType()))
                    {
                        if (GameBridge.IsEntityAlive(e)) aliveZombies++;
                    }
                    else if (GameBridge.IsPlayerEntity(e) && GameBridge.IsEntityAlive(e))
                    {
                        if (tStruct != null && tStruct.IsInstanceOfType(e)) playerStructures++;
                        else if (tHuman != null && tHuman.IsInstanceOfType(e)) playerUnits++;
                    }
                }
            }
            int physBodies = 0;
            try { physBodies = DXPhysicWorld.Bodies?.Count ?? 0; } catch { }

            DeterministicSandboxPatches.GetPerfMetrics(out double mspt, out double tps);

            return new Dictionary<string, object>
            {
                ["active"] = IsActive,
                ["mode"] = AllyOverlayRenderer.RingMode.ToString(),
                ["ringCap"] = AllyOverlayRenderer.EffectiveRingCap,
                ["unitCount"] = _patrolUnits.Count,
                ["aliveBenchUnits"] = aliveBenchUnits,
                ["movingUnits"] = movingCount,
                ["fakeBuildings"] = _fakeBuildingIds.Count,
                ["totalEntities"] = totalEntities,
                ["aliveZombies"] = aliveZombies,
                ["playerStructures"] = playerStructures,
                ["playerUnits"] = playerUnits,
                ["trackedOwners"] = FactionOwnershipTracker.TrackedEntityCount,
                ["physBodies"] = physBodies,
                ["activeUpdateEntities"] = DeterministicSandboxPatches.DiagActiveUpdateEntitiesCount,
                ["elapsedSec"] = Math.Round(elapsedSec, 2),
                ["frames"] = _frameCount,
                ["fps"] = Math.Round(fps, 1),
                ["avgFrameMs"] = Math.Round(avgFrameMs, 3),
                ["p95FrameMs"] = Math.Round(p95FrameMs, 3),
                ["maxFrameMs"] = Math.Round(_maxFrameMs, 3),
                ["avgSceneMs"] = Math.Round(avgSceneMs, 3),
                ["avgDrawMs"] = Math.Round(avgDrawMs, 3),
                ["avgSetCamMs"] = Math.Round(avgSetCamMs, 3),
                ["avgRingMainPerFrameMs"] = Math.Round(avgRingMainPerFrameMs, 4),
                ["avgRingMainPerCallMs"] = Math.Round(avgRingMainPerCallMs, 4),
                ["maxRingMainMs"] = Math.Round(_maxRingMainMs, 4),
                ["ringMainFrames"] = _ringMainFrames,
                ["ringMainCalls"] = _ringMainActualCalls,
                ["avgRingPublishMs"] = Math.Round(avgPubMs, 4),
                ["maxRingPublishMs"] = Math.Round(maxPubMs, 4),
                ["ringPublishCalls"] = pubCalls,
                ["activeRings"] = _lastActiveRings,
                ["poolSize"] = _lastPoolSize,
                ["candidateCount"] = _lastCandidateCount,
                ["publishCandidates"] = System.Threading.Volatile.Read(ref _lastPublishCandidates),
                ["mspt"] = Math.Round(mspt, 2),
                ["tps"] = Math.Round(tps, 1),
                ["avgLogicMs"] = Math.Round(DeterministicSandboxPatches.DiagAvgTickLogicMs, 2),
                ["avgPhysMs"] = Math.Round(DeterministicSandboxPatches.DiagAvgPhysicsMs, 2),
                ["waitMs"] = Math.Round(DeterministicSandboxPatches.DiagAsyncWaitMs, 2),
                ["simTick"] = game?.IAIterationInt ?? 0
            };
        }
    }
}
