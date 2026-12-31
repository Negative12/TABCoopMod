using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Reflection;
using System.Threading;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Localization;
using TABCoopMod.Networking;
using TABCoopMod.Sync;
using TABCoopMod.Testing;
using ZX;
using ZX.GUI;

namespace TABCoopMod.UI
{
    public enum UnitRingUpdateMode
    {
        Option1 = 0,
        Legacy50ms = 1,
        LegacyFullFps = 2
    }

    /// <summary>
    /// Renders ally viewport rectangles on OMiniMap and handles Tactical Pings (Alt + Left Click).
    /// </summary>
    public static class AllyOverlayRenderer
    {
        public static volatile UnitRingUpdateMode RingMode = UnitRingUpdateMode.Option1;
        public static volatile int RingCapOverride = -1;
        public static int EffectiveRingCap => RingCapOverride >= 0 ? RingCapOverride : int.MaxValue;

        private struct RingCandidate
        {
            public DXEntity Entity;
            public byte Owner;
            public float Diameter;
            public bool IsArchon;
        }

        private static RingCandidate[][] _candidateBuffers =
        {
            new RingCandidate[512],
            new RingCandidate[512]
        };
        private static readonly int[] _candidateCounts = new int[2];
        private static int _activeCandidateIdx;
        private static readonly List<DXEntity> _simHumanScratch = new List<DXEntity>(512);
        private static byte[] _simOwnerScratch = new byte[512];
        private static readonly double _swToMs = 1000.0 / Stopwatch.Frequency;

        private static FieldInfo _miniMapField;
        private static MethodInfo _pingCellMethod;
        private static readonly Dictionary<long, DXObject> _pendingBuildGhosts = new Dictionary<long, DXObject>();
        private static readonly object _ghostsSync = new object();

        // Pooled world-space faction foot-rings for mobile player units
        private static readonly Dictionary<byte, DXImage> _ringImages = new Dictionary<byte, DXImage>();
        private static readonly List<DXObject> _unitRingPool = new List<DXObject>();
        private static readonly List<KeyValuePair<ulong, byte>> _trackedOwnersBuffer = new List<KeyValuePair<ulong, byte>>(256);
        private static int _activeRingCount;
        private static double _lastRingUpdateMs = -1000.0;
        private static DXObject _ringParent;

        public static int PendingBuildGhostCount
        {
            get
            {
                lock (_ghostsSync)
                    return _pendingBuildGhosts.Count;
            }
        }

        public static void SetPendingBuildGhost(long ghostId, Rectangle footprint, byte playerId)
        {
            if (ghostId <= 0 || footprint.Width <= 0 || footprint.Height <= 0) return;

            try
            {
                var middle = DXIsometricGridObject.Current?.IsometricMiddle;
                if (middle == null) return;

                Color color = GetPlayerColor(playerId);
                lock (_ghostsSync)
                {
                    if (_pendingBuildGhosts.TryGetValue(ghostId, out var existing) && existing != null)
                    {
                        try { existing.RemoveFromScene(); } catch { }
                    }

                    var ghost = new DXObject($"CoopPendingBuild_{ghostId}", DXImage.FromColor(Color.FromArgb(88, color)))
                    {
                        Area = new RectangleF(footprint.X, footprint.Y, footprint.Width, footprint.Height),
                        Z = 150,
                        InheritImageAttributes = false,
                        MouseClickInteractionEnabled = false,
                        PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible,
                        Border = new DXShaderEffect_Border(
                            color,
                            3,
                            DXShaderEffect_Border.TBorderUnit.InPixels,
                            DXShaderEffect_Border.TBorderType.Frame)
                    };
                    _pendingBuildGhosts[ghostId] = ghost;
                    middle.AddObject(ghost);
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[AllyOverlayRenderer] SetPendingBuildGhost failed: {ex.Message}");
            }
        }

        public static void RemovePendingBuildGhost(long ghostId)
        {
            if (ghostId <= 0) return;

            lock (_ghostsSync)
            {
                if (_pendingBuildGhosts.TryGetValue(ghostId, out var ghost))
                {
                    _pendingBuildGhosts.Remove(ghostId);
                    if (ghost != null)
                    {
                        try { ghost.RemoveFromScene(); } catch { }
                    }
                }
            }
        }

        public static void ClearPendingBuildGhosts()
        {
            lock (_ghostsSync)
            {
                foreach (var ghost in _pendingBuildGhosts.Values)
                {
                    if (ghost != null)
                    {
                        try { ghost.RemoveFromScene(); } catch { }
                    }
                }
                _pendingBuildGhosts.Clear();
            }
        }

        public static Color GetPlayerColor(byte playerId)
        {
            switch (playerId)
            {
                case 1: return Color.DodgerBlue;
                case 2: return Color.SpringGreen;
                case 3: return Color.Orange;
                default: return Color.Cyan;
            }
        }

        public static void TriggerMinimapAndGroundPing(byte playerId, Point cell, string label)
        {
            try
            {
                var levelSys = GameBridge.LevelSystemInstance;
                if (levelSys == null) return;

                Color color = GetPlayerColor(playerId);
                PointF worldPos = DXWorldGrid.PointFromCell_Center(cell);

                // Show ground indicator ring
                AccessTools.Method(GameBridge.TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_ShowGroundIndicator)
                    ?.Invoke(levelSys, new object[] { worldPos, ZXCommandTargetIndicatorColor.Green, 1.5f });

                // Pulse minimap ping ring via OMiniMap.#=zvr$ku1Q=
                try
                {
                    if (_miniMapField == null && GameBridge.TypeZXSystemGameLevel != null)
                        _miniMapField = AccessTools.Field(GameBridge.TypeZXSystemGameLevel, ObfuscatedSymbols.Field_LevelSys_MiniMap);
                    object miniMap = _miniMapField?.GetValue(levelSys);
                    if (miniMap != null)
                    {
                        if (_pingCellMethod == null)
                            _pingCellMethod = AccessTools.Method(miniMap.GetType(), ObfuscatedSymbols.Method_OMiniMap_PingCell);
                        _pingCellMethod?.Invoke(miniMap, new object[] { cell, label ?? string.Empty, null, 2000 });
                    }
                }
                catch (Exception mmEx)
                {
                    ModLogger.Warn($"[AllyOverlayRenderer] Minimap ping failed: {mmEx.Message}");
                }

                // Show top banner alert
                GameBridge.ShowTopBanner(Loc.F("ping.banner", label, cell.X, cell.Y), color, 2500);
            }
            catch (Exception ex)
            {
                ModLogger.Error("[AllyOverlayRenderer] Error in TriggerMinimapAndGroundPing", ex);
            }
        }

        private static DXImage GetOrCreateFactionRingImage(byte playerId)
        {
            if (_ringImages.TryGetValue(playerId, out var img) && img != null)
                return img;

            Color c = GetPlayerColor(playerId);
            // Draw a true circle in a square texture: IsometricMiddle already applies the 45-deg
            // ground rotation and 1/sqrt(2) vertical foreshortening, projecting a world-space circle
            // into a level horizontal isometric ellipse on screen (matching CSelectable's native ring).
            img = DXImage.FromFunction(() =>
            {
                const int TexSize = 128;
                const float Margin = 12f;
                const float CircleSize = TexSize - Margin * 2f;
                var bmp = new Bitmap(TexSize, TexSize, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    using (var shadowPen = new Pen(Color.FromArgb(200, 10, 12, 16), 12.5f))
                        g.DrawEllipse(shadowPen, Margin, Margin, CircleSize, CircleSize);
                    using (var pen = new Pen(Color.FromArgb(245, c), 7.5f))
                        g.DrawEllipse(pen, Margin, Margin, CircleSize, CircleSize);
                }
                return bmp;
            });
            _ringImages[playerId] = img;
            return img;
        }

        public static void ClearUnitFactionRings()
        {
            for (int i = 0; i < _unitRingPool.Count; i++)
            {
                var r = _unitRingPool[i];
                if (r != null)
                {
                    r.Visible = false;
                    try { r.RemoveFromScene(); } catch { }
                }
            }
            _unitRingPool.Clear();
            _activeRingCount = 0;
            _ringParent = null;
            Volatile.Write(ref _candidateCounts[0], 0);
            Volatile.Write(ref _candidateCounts[1], 0);
        }

        public static bool ShowArchonOwnershipRings = true;
        private static readonly Dictionary<byte, DXImage> _archonRingImages = new Dictionary<byte, DXImage>();
        private static readonly HashSet<ulong> _archonRingVisitedIds = new HashSet<ulong>();

        private static DXObject GetOrCreatePooledRing(int slotIdx, DXObject middle)
        {
            if (slotIdx < _unitRingPool.Count)
                return _unitRingPool[slotIdx];

            var ring = new DXObject
            {
                // Sit underneath native CSelectable selection/hover rings (Z = 0) inside IsometricMiddle.
                Z = -10,
                InheritImageAttributes = false,
                MouseClickInteractionEnabled = false,
                PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible,
                ImageFilter = DXObject.TImageFilter.Linear
            };
            _unitRingPool.Add(ring);
            middle.AddObject(ring);
            return ring;
        }

        private static bool IsMultiFactionRingsEnabled() =>
            (!LocalPreferencesStore.HideUnitRings || RingBench.IsActive)
            && (CoopSessionManager.IsMultiFactionActive || RingBench.IsActive)
            && (CoopSessionManager.IsInSyncedLevel || RingBench.IsActive)
            && FactionOwnershipTracker.IsInitialized
            && !LockstepClock.LoadingLevel;

        private static bool IsArchonRingsEnabled() =>
            (!LocalPreferencesStore.HideUnitRings || RingBench.IsActive)
            && !CoopSessionManager.IsMultiFactionActive
            && ShowArchonOwnershipRings
            && CoopSessionManager.IsArchonStickyOwnerRingsActive
            && !LockstepClock.LoadingLevel;

        /// <summary>
        /// Option 1 producer: runs on DedicatedSimWorker (or sync tick fallback) at tick end,
        /// filtering only live mobile player units under DXGame.SyncLogic and publishing into a
        /// lock-free double buffer so the render thread never scans buildings/walls or acquires
        /// ownership locks.
        /// </summary>
        public static void PublishUnitFactionRingCandidates(DXGame game)
        {
            if (RingMode != UnitRingUpdateMode.Option1 || game == null || game.Disposing)
                return;

            bool isMultiFaction = IsMultiFactionRingsEnabled();
            bool isArchon = !isMultiFaction && IsArchonRingsEnabled();
            int writeIdx = 1 - Volatile.Read(ref _activeCandidateIdx);

            if (!isMultiFaction && !isArchon)
            {
                Volatile.Write(ref _candidateCounts[writeIdx], 0);
                Volatile.Write(ref _activeCandidateIdx, writeIdx);
                return;
            }

            long t0 = RingBench.IsActive ? Stopwatch.GetTimestamp() : 0L;
            try
            {
                _simHumanScratch.Clear();
                Type humanType = GameBridge.TypeHuman;
                lock (DXGame.SyncLogic)
                {
                    var src = humanType != null ? game.EntitiesOfType(humanType) : game.Entities;
                    if (src != null)
                    {
                        foreach (DXEntity ent in src)
                        {
                            if (ent == null || ent.Disposed || !ent.InScene) continue;
                            if (ent.PhysicalType != DXBodyType.Dynamic) continue;
                            if ((ent.ID & 0x8000000000000000UL) != 0) continue;
                            if (!GameBridge.IsPlayerEntity(ent)) continue;
                            if (!GameBridge.IsEntityAlive(ent)) continue;
                            _simHumanScratch.Add(ent);
                        }
                    }
                }

                int humanCount = _simHumanScratch.Count;
                if (humanCount == 0)
                {
                    Volatile.Write(ref _candidateCounts[writeIdx], 0);
                    Volatile.Write(ref _activeCandidateIdx, writeIdx);
                    if (t0 != 0L) RingBench.RecordPublishWork(Stopwatch.GetTimestamp() - t0, 0);
                    return;
                }

                if (_simOwnerScratch.Length < humanCount)
                    _simOwnerScratch = new byte[Math.Max(humanCount, _simOwnerScratch.Length * 2)];

                if (isMultiFaction)
                    FactionOwnershipTracker.FillOwnersForEntities(_simHumanScratch, _simOwnerScratch, humanCount);
                else
                    CoopSessionManager.FillArchonOwnersForEntities(_simHumanScratch, _simOwnerScratch, humanCount);

                RingCandidate[] dst = _candidateBuffers[writeIdx];
                if (dst.Length < humanCount)
                {
                    dst = new RingCandidate[Math.Max(humanCount, dst.Length * 2)];
                    Volatile.Write(ref _candidateBuffers[writeIdx], dst);
                }

                int outCount = 0;
                for (int i = 0; i < humanCount; i++)
                {
                    byte owner = _simOwnerScratch[i];
                    if (owner < 1 || owner > 3) continue;

                    DXEntity ent = _simHumanScratch[i];
                    float unitSpan = Math.Max(ent.Width, ent.Height);
                    float diameter = isArchon
                        ? Math.Max(1.05f, unitSpan * 1.45f)
                        : (unitSpan > 0.01f ? Math.Max(0.95f, unitSpan * 1.35f) : 1.0f);

                    dst[outCount++] = new RingCandidate
                    {
                        Entity = ent,
                        Owner = owner,
                        Diameter = diameter,
                        IsArchon = isArchon
                    };
                }

                Volatile.Write(ref _candidateCounts[writeIdx], outCount);
                Volatile.Write(ref _activeCandidateIdx, writeIdx);
                if (t0 != 0L) RingBench.RecordPublishWork(Stopwatch.GetTimestamp() - t0, outCount);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[AllyOverlayRenderer] PublishUnitFactionRingCandidates failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Option 1 consumer: invoked on the main thread inside DXGame.SetCamera while
        /// RenderVisualInterpolationPatch holds full-FPS interpolated entity positions.
        /// </summary>
        public static void OnSetCameraVisualWindow()
        {
            if (RingMode != UnitRingUpdateMode.Option1)
                return;

            bool isMultiFaction = IsMultiFactionRingsEnabled();
            bool isArchon = !isMultiFaction && IsArchonRingsEnabled();
            if (!isMultiFaction && !isArchon)
            {
                if (_unitRingPool.Count > 0) ClearUnitFactionRings();
                return;
            }

            var grid = DXIsometricGridObject.Current;
            var middle = grid?.IsometricMiddle;
            var game = DXGame.Current;
            if (middle == null || game == null)
            {
                if (_unitRingPool.Count > 0) ClearUnitFactionRings();
                return;
            }

            long t0 = RingBench.IsActive ? Stopwatch.GetTimestamp() : 0L;
            LockstepClock.EnterVisualVfxContext();
            try
            {
                if (!object.ReferenceEquals(_ringParent, middle))
                {
                    ClearUnitFactionRings();
                    _ringParent = middle;
                }

                int readIdx = Volatile.Read(ref _activeCandidateIdx);
                int candCount = Volatile.Read(ref _candidateCounts[readIdx]);
                RingCandidate[] candidates = Volatile.Read(ref _candidateBuffers[readIdx]);

                RectangleF camScene = DXScene.Current != null ? DXScene.Current.CameraArea : RectangleF.Empty;
                if (!camScene.IsEmpty) camScene.Inflate(4f, 4f);

                int maxCap = EffectiveRingCap;
                int used = 0;

                if (candidates != null && candCount > 0 && maxCap > 0)
                {
                    int safeCount = Math.Min(candCount, candidates.Length);
                    for (int i = 0; i < safeCount && used < maxCap; i++)
                    {
                        RingCandidate item = candidates[i];
                        DXEntity ent = item.Entity;
                        if (ent == null || ent.Disposed || !ent.InScene) continue;
                        if (ent.SceneObject != null && !ent.SceneObject.Visible) continue;

                        PointF pos = ent.Position;
                        PointF scenePos = DXWorldGrid.ScenePointFromWorldPoint(pos);
                        if (!camScene.IsEmpty && !camScene.Contains(scenePos)) continue;

                        DXObject ring = GetOrCreatePooledRing(used, middle);
                        DXImage targetImg = item.IsArchon
                            ? GetOrCreateArchonRingImage(item.Owner)
                            : GetOrCreateFactionRingImage(item.Owner);
                        if (!object.ReferenceEquals(ring.Image, targetImg))
                            ring.Image = targetImg;

                        float diameter = item.Diameter;
                        float half = diameter * 0.5f;
                        ring.Area = new RectangleF(pos.X - half, pos.Y - half, diameter, diameter);
                        ring.Visible = true;
                        used++;
                    }
                }

                for (int i = used; i < _activeRingCount && i < _unitRingPool.Count; i++)
                    _unitRingPool[i].Visible = false;
                _activeRingCount = used;

                if (t0 != 0L)
                {
                    double ms = (Stopwatch.GetTimestamp() - t0) * _swToMs;
                    RingBench.RecordMainRingWork(ms, true, used, _unitRingPool.Count, candCount);
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[AllyOverlayRenderer] OnSetCameraVisualWindow failed: {ex.Message}");
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }
        }

        private static DXImage GetOrCreateArchonRingImage(byte playerId)
        {
            if (_archonRingImages.TryGetValue(playerId, out var img) && img != null)
                return img;

            Color c = GetPlayerColor(playerId);
            img = DXImage.FromFunction(() =>
            {
                var bmp = new Bitmap(64, 64, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (var fillBrush = new SolidBrush(Color.FromArgb(24, c.R, c.G, c.B)))
                        g.FillEllipse(fillBrush, 5f, 5f, 54f, 54f);
                    using (var shadowPen = new Pen(Color.FromArgb(120, 0, 0, 0), 6.2f))
                        g.DrawEllipse(shadowPen, 5f, 5f, 54f, 54f);
                    using (var ringPen = new Pen(Color.FromArgb(215, c.R, c.G, c.B), 3.6f))
                        g.DrawEllipse(ringPen, 5f, 5f, 54f, 54f);
                }
                return bmp;
            });
            _archonRingImages[playerId] = img;
            return img;
        }

        private static void UpdateArchonUnitOwnershipRings()
        {
            if ((LocalPreferencesStore.HideUnitRings && !RingBench.IsActive)
                || !ShowArchonOwnershipRings
                || !CoopSessionManager.IsArchonStickyOwnerRingsActive
                || LockstepClock.LoadingLevel)
            {
                if (_unitRingPool.Count > 0) ClearUnitFactionRings();
                return;
            }

            try
            {
                var game = DXGame.Current;
                var middle = DXIsometricGridObject.Current?.IsometricMiddle;
                if (game == null || middle == null)
                {
                    if (_unitRingPool.Count > 0) ClearUnitFactionRings();
                    return;
                }

                if (!object.ReferenceEquals(_ringParent, middle))
                {
                    if (_unitRingPool.Count > 0) ClearUnitFactionRings();
                    _ringParent = middle;
                }

                double nowMs = DXHelper_Environment.Ticks;
                if (RingMode == UnitRingUpdateMode.Legacy50ms && _lastRingUpdateMs >= 0 && (nowMs - _lastRingUpdateMs) < 50.0)
                {
                    if (RingBench.IsActive)
                        RingBench.RecordMainRingWork(0.0, false, _activeRingCount, _unitRingPool.Count, _trackedOwnersBuffer.Count);
                    return;
                }
                _lastRingUpdateMs = nowMs;

                long t0 = RingBench.IsActive ? Stopwatch.GetTimestamp() : 0L;
                CoopSessionManager.CopyArchonUnitRingOwners(_trackedOwnersBuffer);
                RectangleF camScene = DXScene.Current != null ? DXScene.Current.CameraArea : RectangleF.Empty;
                RectangleF worldView = camScene.Width > 0f && camScene.Height > 0f
                    ? DXWorldGrid.WorldAreaContainingSceneArea(camScene)
                    : RectangleF.Empty;
                if (worldView.Width > 0f)
                    worldView.Inflate(3.0f, 3.0f);

                _archonRingVisitedIds.Clear();
                int idx = 0;
                int maxRings = EffectiveRingCap;
                for (int i = 0; i < _trackedOwnersBuffer.Count && idx < maxRings; i++)
                {
                    var kv = _trackedOwnersBuffer[i];
                    if (kv.Value < 1 || kv.Value > 3 || !_archonRingVisitedIds.Add(kv.Key))
                        continue;

                    DXEntity ent = game.GetEntityByID(kv.Key);
                    if (ent == null || ent.Disposed || !ent.InScene) continue;
                    if (ent.SceneObject != null && !ent.SceneObject.Visible) continue;

                    PointF pos = ent.Position;
                    if (worldView.Width > 0f && !worldView.Contains(pos)) continue;

                    DXObject ring;
                    if (idx < _unitRingPool.Count)
                    {
                        ring = _unitRingPool[idx];
                    }
                    else
                    {
                        ring = new DXObject($"CoopArchonRing_{idx}", DXImage.FromColor(Color.Transparent))
                        {
                            Z = -10,
                            InheritImageAttributes = false,
                            MouseClickInteractionEnabled = false
                        };
                        _unitRingPool.Add(ring);
                        middle.AddObject(ring);
                    }

                    DXImage targetImg = GetOrCreateArchonRingImage(kv.Value);
                    if (!object.ReferenceEquals(ring.Image, targetImg))
                        ring.Image = targetImg;

                    float size = Math.Max(1.05f, Math.Max(ent.Width, ent.Height) * 1.45f);
                    ring.Width = size;
                    ring.Height = size;
                    ring.Center = pos;
                    ring.Z = -10;
                    ring.Visible = true;
                    idx++;
                }

                for (int i = idx; i < _unitRingPool.Count; i++)
                    _unitRingPool[i].Visible = false;
                _activeRingCount = idx;
                if (t0 != 0L)
                    RingBench.RecordMainRingWork((Stopwatch.GetTimestamp() - t0) * _swToMs, true, idx, _unitRingPool.Count, _trackedOwnersBuffer.Count);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[AllyOverlayRenderer] UpdateArchonUnitOwnershipRings failed: {ex.Message}");
            }
        }

        public static void UpdateUnitFactionRings()
        {
            if (!CoopSessionManager.IsMultiFactionActive && !RingBench.IsActive)
            {
                UpdateArchonUnitOwnershipRings();
                return;
            }

            if (!IsMultiFactionRingsEnabled())
            {
                if (_unitRingPool.Count > 0) ClearUnitFactionRings();
                return;
            }

            double now = DXHelper_Environment.Ticks;
            if (RingMode == UnitRingUpdateMode.Legacy50ms && now - _lastRingUpdateMs < 50.0 && now >= _lastRingUpdateMs)
            {
                if (RingBench.IsActive)
                    RingBench.RecordMainRingWork(0.0, false, _activeRingCount, _unitRingPool.Count, _trackedOwnersBuffer.Count);
                return;
            }
            _lastRingUpdateMs = now;

            var grid = DXIsometricGridObject.Current;
            var middle = grid?.IsometricMiddle;
            var game = DXGame.Current;
            if (middle == null || game == null) return;

            long t0 = RingBench.IsActive ? Stopwatch.GetTimestamp() : 0L;
            LockstepClock.EnterVisualVfxContext();
            try
            {
                if (!object.ReferenceEquals(_ringParent, middle))
                {
                    ClearUnitFactionRings();
                    _ringParent = middle;
                }

                RectangleF camScene = DXScene.Current != null ? DXScene.Current.CameraArea : RectangleF.Empty;
                if (!camScene.IsEmpty) camScene.Inflate(4f, 4f);

                FactionOwnershipTracker.CopyTrackedOwners(_trackedOwnersBuffer);
                Type movableType = GameBridge.TypeCMovable;
                int used = 0;
                int maxRings = EffectiveRingCap;

                for (int i = 0; i < _trackedOwnersBuffer.Count && used < maxRings; i++)
                {
                    var kv = _trackedOwnersBuffer[i];
                    byte owner = kv.Value;
                    if (owner < 1 || owner > 3) continue;

                    var ent = game.GetEntityByID(kv.Key);
                    if (ent == null || ent.Disposed || !ent.InScene) continue;
                    if (ent.SceneObject != null && !ent.SceneObject.Visible) continue;

                    PointF pos = ent.Position;
                    PointF scenePos = DXWorldGrid.ScenePointFromWorldPoint(pos);
                    if (!camScene.IsEmpty && !camScene.Contains(scenePos)) continue;

                    if (!GameBridge.IsPlayerEntity(ent)) continue;
                    if (movableType != null && !GameBridge.HasComponent(ent, movableType)) continue;

                    DXObject ring;
                    if (used < _unitRingPool.Count)
                    {
                        ring = _unitRingPool[used];
                    }
                    else
                    {
                        ring = new DXObject
                        {
                            // Sit underneath native CSelectable selection/hover rings (Z = 0) inside IsometricMiddle.
                            Z = -10,
                            InheritImageAttributes = false,
                            MouseClickInteractionEnabled = false,
                            PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible,
                            ImageFilter = DXObject.TImageFilter.Linear
                        };
                        _unitRingPool.Add(ring);
                        middle.AddObject(ring);
                    }

                    // Keep Area strictly square in world-grid coordinates so IsometricMiddle's 45-deg
                    // rotation + 1/sqrt(2) Y-scale projects the circle into a level screen-space ellipse.
                    float unitSpan = Math.Max(ent.Width, ent.Height);
                    float diameter = unitSpan > 0.01f
                        ? Math.Max(0.95f, unitSpan * 1.35f)
                        : 1.0f;
                    float half = diameter * 0.5f;

                    ring.Image = GetOrCreateFactionRingImage(owner);
                    ring.Area = new RectangleF(pos.X - half, pos.Y - half, diameter, diameter);
                    ring.Visible = true;
                    used++;
                }

                for (int i = used; i < _activeRingCount && i < _unitRingPool.Count; i++)
                    _unitRingPool[i].Visible = false;
                _activeRingCount = used;
                if (t0 != 0L)
                    RingBench.RecordMainRingWork((Stopwatch.GetTimestamp() - t0) * _swToMs, true, used, _unitRingPool.Count, _trackedOwnersBuffer.Count);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[AllyOverlayRenderer] UpdateUnitFactionRings failed: {ex.Message}");
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }
        }
    }

    /// <summary>
    /// Captures Alt + Left Click on the world scene in an active co-op session and emits a
    /// synchronized tactical ping without disturbing local unit selection.
    /// </summary>
    [HarmonyPatch]
    public static class AllyTacticalPingInputPatch
    {
        private static FieldInfo _mouseCellField;

        public static MethodBase TargetMethod()
        {
            return AccessTools.Method(GameBridge.TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_OnSceneLeftClick);
        }

        [HarmonyPrefix]
        public static bool Prefix()
        {
            if (TacticalAdjutantPanel.IsInterceptingSceneLeftMouse)
                return false;

            if (!CoopSessionManager.IsSessionActive || !CoopSessionManager.IsInSyncedLevel) return true;
            if (LockstepClock.LoadingLevel || DXModalScreen.IsInModal) return true;

            var input = DXInputState.Current;
            if (input == null || !input.IsKeyPressed(DXKeys.Menu)) return true;

            object levelSys = GameBridge.LevelSystemInstance;
            if (levelSys == null) return true;

            if (_mouseCellField == null && GameBridge.TypeZXSystemGameLevel != null)
                _mouseCellField = AccessTools.Field(GameBridge.TypeZXSystemGameLevel, ObfuscatedSymbols.Field_LevelSys_MouseWorldCell);
            if (_mouseCellField == null) return true;

            Point cell = (Point)_mouseCellField.GetValue(levelSys);
            if (!DXWorldGrid.ExistCell(cell)) return true;

            CoopSessionManager.SendTacticalPing(cell);
            return false;
        }
    }

    /// <summary>
    /// Draws one colored viewport rectangle per ally on the minimap. Hooked on
    /// ZX.GUI.OMiniMap.OnRender (protected override); boxes are lazily created as children of the
    /// minimap and re-positioned each render from each ally's world-space camera area.
    /// </summary>
    [HarmonyPatch]
    public static class AllyMiniMapOverlayPatch
    {
        private static readonly Dictionary<byte, DXObject> _boxes = new Dictionary<byte, DXObject>();
        private static readonly object _boxesSync = new object();

        public static MethodBase TargetMethod()
        {
            var miniMapType = GameBridge.GameAssembly?.GetType("ZX.GUI.OMiniMap");
            return miniMapType == null ? null : AccessTools.Method(miniMapType, "OnRender", Type.EmptyTypes);
        }

        [HarmonyPostfix]
        public static void Postfix(DXObject __instance)
        {
            if (__instance == null || !CoopSessionManager.IsSessionActive || !CoopSessionManager.IsInSyncedLevel) return;
            if (DXLevel.Current == null) return;

            RectangleF playable = DXLevel.Current.PlayableArea;
            RectangleF inner = __instance.InnerArea;
            if (playable.Width <= 0f || playable.Height <= 0f || inner.Width <= 0f || inner.Height <= 0f) return;

            lock (_boxesSync)
            {
                foreach (var kv in _boxes)
                {
                    if (kv.Value != null && !CoopSessionManager.AllyStates.ContainsKey(kv.Key))
                        kv.Value.Visible = false;
                }

                foreach (var kv in CoopSessionManager.AllyStates)
                {
                    byte playerId = kv.Key;
                    var state = kv.Value;
                    if (state == null || state.CameraWorldArea.Width <= 0f) continue;

                    // Create a fresh overlay box whenever the minimap instance changes across level reloads;
                    // reusing a DXObject whose Parent points to a disposed old OMiniMap throws in AddObject.
                    if (!_boxes.TryGetValue(playerId, out var box) || box == null || !object.ReferenceEquals(box.Parent, __instance))
                    {
                        box = new DXObject("CoopAllyView" + playerId, DXImage.FromColor(Color.Transparent))
                        {
                            Z = 1001,
                            PixelAligned = true,
                            InheritImageAttributes = false,
                            Border = new DXShaderEffect_Border(
                                AllyOverlayRenderer.GetPlayerColor(playerId),
                                2,
                                DXShaderEffect_Border.TBorderUnit.InPixels,
                                DXShaderEffect_Border.TBorderType.Frame)
                        };
                        _boxes[playerId] = box;
                        __instance.AddObject(box);
                        ModLogger.Info($"[AllyOverlayRenderer] Created minimap viewport box for Player {playerId}");
                    }

                    RectangleF rect = Rectangle.Truncate(DXHelper_Rectangle.ChangeCoordinates(state.CameraWorldArea, playable, inner));
                    box.Area = rect;
                    box.Visible = true;
                }
            }
        }
    }
}
