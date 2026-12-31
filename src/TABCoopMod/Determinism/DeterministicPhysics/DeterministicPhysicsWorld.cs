using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DXVision;
using HarmonyLib;
using TABCoopMod.Core;
using TABCoopMod.Sync;
using TABCoopMod.Testing;

namespace TABCoopMod.Determinism.DeterministicPhysics
{
    /// <summary>
    /// Singleton bridge owning the game's opt-in deterministic fixed-point physics backend,
    /// synthetic handle tagging, policy checks, and seamless native&lt;-&gt;deterministic migration
    /// when Host/Client negotiate backend selection in SessionStart.
    /// </summary>
    internal static class DeterministicPhysicsWorld
    {
        public static readonly IntPtr SyntheticSpaceHandle = new IntPtr(unchecked((long)0x44504859_FFFFFFFFUL));

        // Verified against DXPhysicsNative.dll (Body_GetType RVA 0x28E0, Body_SetType RVA 0x2866)
        // and LockstepClock.NativePhysicsDirectAccessor.
        private const int NativeBodyMassOffset = 0x10;
        private const int NativeBodyShapeListOffset = 0x88;
        private const int NativeBodyIdleTimeOffset = 0xB0;

        private static readonly DeterministicPhysicsEngine _engine = new DeterministicPhysicsEngine();
        private static volatile bool _forcingNativeInit;

        internal static bool IsForcingNativeInit => _forcingNativeInit;

        private static PropertyInfo _propWorldInitialized;
        private static MethodInfo _mFinishPhysics;
        private static MethodInfo _mBodyDisposeNative;
        private static MethodInfo _mBodyGetUserDataNative;
        private static MethodInfo _mBodySetUserDataNative;
        private static MethodInfo _mBodySetCollisionCbTypeNative;
        private static MethodInfo _mBodyCreateNative;
        private static MethodInfo _mBodyCreateCircleNative;
        private static MethodInfo _mBodyCreateRectNative;
        private static bool _metaInit;

        public static DeterministicPhysicsEngine Engine => _engine;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsSyntheticSpaceHandle(IntPtr h)
        {
            return h == SyntheticSpaceHandle;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsSyntheticBodyHandle(IntPtr h)
        {
            return DeterministicPhysicsEngine.IsSyntheticHandle(h);
        }

        /// <summary>
        /// True when the currently active DXPhysicWorld space is backed by the deterministic fixed-point engine.
        /// </summary>
        public static bool IsActive
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => DXPhysicWorld.Handle == SyntheticSpaceHandle;
        }

        /// <summary>
        /// Determines whether a freshly initialized or migrated level should use the deterministic physics backend.
        /// </summary>
        public static bool ShouldUseForNewWorld()
        {
            if (CoopSessionManager.IsInSyncedLevel)
                return CoopSessionManager.SyncedDeterministicPhysics;

            if (CoopSessionManager.IsSessionActive)
            {
                bool isHost = CoopSessionManager.Transport != null && CoopSessionManager.Transport.IsHost;
                return isHost
                    ? CoopSessionManager.ExperimentalPhysicsOverride
                    : CoopSessionManager.SyncedDeterministicPhysics;
            }

            if (!LockstepClock.IsDeterministicModeActive && !TestHarnessConfig.SoloDeterministicMode)
                return false;

            return TestHarnessConfig.HasDeterministicPhysicsEnv
                ? TestHarnessConfig.DeterministicPhysics
                : Core.LocalPreferencesStore.ExperimentalPhysicsOverride;
        }

        /// <summary>
        /// Safe universal replacement for raw Marshal.ReadIntPtr(body.Handle, 0x88) != IntPtr.Zero.
        /// Works identically for both native Chipmunk handles and synthetic deterministic handles.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool HasCollisionShape(DXPhysicBody body)
        {
            if (body == null) return false;
            IntPtr h = body.Handle;
            if (h == IntPtr.Zero) return false;
            if (IsSyntheticBodyHandle(h))
                return _engine.HasShape(h);
            return Marshal.ReadIntPtr(h, NativeBodyShapeListOffset) != IntPtr.Zero;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool HasCollisionShape(IntPtr handle)
        {
            if (handle == IntPtr.Zero) return false;
            if (IsSyntheticBodyHandle(handle))
                return _engine.HasShape(handle);
            return Marshal.ReadIntPtr(handle, NativeBodyShapeListOffset) != IntPtr.Zero;
        }

        /// <summary>
        /// Classifies a shapeless native Chipmunk2D cpBody using the exact non-sensor fallback of
        /// DXPhysicsNative.Body_GetType (idleTime == +Inf => Static, mass == +Inf => Kinematic,
        /// otherwise Dynamic). Avoids Body_GetType's unchecked dereference of [body + 0x88].
        /// </summary>
        internal static DXBodyType ClassifyShapelessNativeBody(float idleTime, float mass)
        {
            if (idleTime == float.PositiveInfinity) return DXBodyType.Static;
            if (mass == float.PositiveInfinity) return DXBodyType.Kinematic;
            return DXBodyType.Dynamic;
        }

        internal static unsafe DXBodyType ReadShapelessNativeBodyType(IntPtr nativeHandle)
        {
            if (nativeHandle == IntPtr.Zero) return DXBodyType.None;
            byte* ptr = (byte*)nativeHandle;
            float idleTime = *(float*)(ptr + NativeBodyIdleTimeOffset);
            float mass = *(float*)(ptr + NativeBodyMassOffset);
            return ClassifyShapelessNativeBody(idleTime, mass);
        }

        private static void EnsureMeta()
        {
            if (_metaInit) return;
            _metaInit = true;
            _propWorldInitialized = AccessTools.Property(typeof(DXPhysicWorld), nameof(DXPhysicWorld.Initialized));
            _mFinishPhysics = AccessTools.Method(typeof(DXPhysicWorld), "FinishPhysics", Type.EmptyTypes);

            var tNative = typeof(DXPhysicWorld).Assembly.GetType("DXVision.DXPhysicsNative");
            if (tNative != null)
            {
                _mBodyDisposeNative = AccessTools.Method(tNative, "Body_Dispose", new[] { typeof(IntPtr) });
                _mBodyGetUserDataNative = AccessTools.Method(tNative, "Body_GetUserData", new[] { typeof(IntPtr) });
                _mBodySetUserDataNative = AccessTools.Method(tNative, "Body_SetUserData", new[] { typeof(IntPtr), typeof(IntPtr) });
                _mBodySetCollisionCbTypeNative = AccessTools.Method(tNative, "Body_SetCollisionCallbackType", new[] { typeof(IntPtr), typeof(uint) });
                _mBodyCreateNative = AccessTools.Method(tNative, "Body_Create", new[] { typeof(IntPtr), typeof(float), typeof(float), typeof(float), typeof(float) });
                _mBodyCreateCircleNative = AccessTools.Method(tNative, "Body_CreateCircle", new[] { typeof(IntPtr), typeof(float), typeof(float), typeof(float), typeof(float) });
                _mBodyCreateRectNative = AccessTools.Method(tNative, "Body_CreateRectangle", new[] { typeof(IntPtr), typeof(float), typeof(float), typeof(float), typeof(float), typeof(float) });
            }
        }

        public static void ApplyConfiguredParameters()
        {
            int iters = TestHarnessConfig.DeterministicPhysicsIterations > 0
                ? TestHarnessConfig.DeterministicPhysicsIterations
                : DeterministicPhysicsEngine.DefaultIterations;
            int workers = TestHarnessConfig.DeterministicPhysicsWorkers > 0
                ? TestHarnessConfig.DeterministicPhysicsWorkers
                : Math.Max(1, Math.Min(DeterministicPhysicsWorkerPool.MaxWorkers, TestHarnessConfig.ParallelWorkers));
            _engine.Iterations = iters;
            _engine.ConfiguredWorkers = workers;
        }

        public static void InitWorld(int iterations)
        {
            EnsureMeta();
            ApplyConfiguredParameters();
            _engine.Clear();
            DXPhysicWorld.Handle = SyntheticSpaceHandle;
            DXPhysicWorld.Bodies = new List<DXPhysicBody>(10000);
            _propWorldInitialized?.SetValue(null, true, null);
            ModLogger.Info($"[DetPhysics] Initialized deterministic fixed-point physics world (iters={_engine.Iterations}, workers={_engine.ConfiguredWorkers}).");
        }

        public static void ResetOnClear()
        {
            _engine.Clear();
        }

        public static void StepWorld(float dt)
        {
            ApplyConfiguredParameters();
            _engine.Step(dt);
        }

        public static void SortCanonicalOrder()
        {
            _engine.MarkTopologyDirty();
        }

        public static void PrepareForParallelQueries()
        {
            if (IsActive)
                _engine.PrepareForParallelQueries();
        }

        public static bool TryGetPosVelFast(IntPtr handle, out PointF pos, out PointF vel)
        {
            return _engine.TryGetPosVel(handle, out pos, out vel);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsBodyAtRestZeroVelAndForce(IntPtr handle)
        {
            return _engine.IsBodyAtRestZeroVelAndForce(handle);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadVelFast(IntPtr handle, out PointF vel)
        {
            return _engine.TryReadVelFast(handle, out vel);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadVelQ16(IntPtr handle, out int vxQ16, out int vyQ16)
        {
            return _engine.TryReadVelQ16(handle, out vxQ16, out vyQ16);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadStateForPhys1(IntPtr handle, out PointF vel, out float mass, out PointF force)
        {
            return _engine.TryReadStateForPhys1(handle, out vel, out mass, out force);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadStateForPhys1Q16(IntPtr handle, out int vxQ16, out int vyQ16, out int massQ8, out long fxQ16, out long fyQ16)
        {
            return _engine.TryReadStateForPhys1Q16(handle, out vxQ16, out vyQ16, out massQ8, out fxQ16, out fyQ16);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool WriteForceDirect(IntPtr handle, PointF force)
        {
            return _engine.WriteForceDirect(handle, force);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool WriteForceDirectQ16(IntPtr handle, long fxQ16, long fyQ16)
        {
            return _engine.WriteForceDirectQ16(handle, fxQ16, fyQ16);
        }

        public static DXEntity RayCastEntity(PointF a, PointF b, uint mask)
        {
            var body = _engine.RayCastBody(a, b, mask, out _);
            return body?.UserData as DXEntity;
        }

        public static bool IsFreePath(PointF a, PointF b, uint mask)
        {
            return _engine.RayCastBody(a, b, mask, out _) == null;
        }

        public static float GetAvailableSpace(PointF a, PointF b, float radius, uint mask)
        {
            var body = _engine.RayCastBody(a, b, mask, out float frac, radius > 0f ? radius : 0f);
            if (body == null) return 1f;
            return frac;
        }

        /// <summary>
        /// Ensures the currently loaded DXPhysicWorld backend matches ShouldUseForNewWorld().
        /// Enables Host-driven TABCOOP_DET_PHYSICS=1 to propagate automatically to Clients upon
        /// SessionStart without requiring manual env vars on the Client machine.
        /// </summary>
        public static void EnsureBackendMatchesPolicy()
        {
            if (!DXPhysicWorld.Initialized) return;
            bool desired = ShouldUseForNewWorld();
            if (desired && !IsActive)
            {
                MigrateNativeWorldToDeterministic();
            }
            else if (!desired && IsActive)
            {
                MigrateDeterministicWorldToNative();
            }
        }

        public static void RestoreNativeSpaceAfterClear()
        {
            EnsureMeta();
            lock (DXPhysicWorld.Sync)
            {
                if (!DXPhysicWorld.Initialized || !IsSyntheticSpaceHandle(DXPhysicWorld.Handle))
                    return;
                _mFinishPhysics?.Invoke(null, null);
                ResetOnClear();
                DXPhysicWorld.Handle = IntPtr.Zero;
                _forcingNativeInit = true;
                try
                {
                    DXPhysicWorld.Init(10);
                }
                finally
                {
                    _forcingNativeInit = false;
                }
                Physics1uGrid.Invalidate();
                ModLogger.Info($"[DetPhysics] Restored native Chipmunk2D space after clear (newSpace=0x{DXPhysicWorld.Handle.ToInt64():X}).");
            }
        }

        public static void MigrateNativeWorldToDeterministic()
        {
            EnsureMeta();
            // Unpark any off-map kinematic/dormant bodies before migrating so bodies start at real on-map positions.
            SwarmAlgorithmicOptManager.FlushAllKinematicBodiesToPhysics();
            ZombieSimulationLodManager.FlushAllDormantBucketsAndRestoreMasks();
            lock (DXPhysicWorld.Sync)
            {
                if (IsActive) return;
                _mFinishPhysics?.Invoke(null, null);

                ApplyConfiguredParameters();
                _engine.Clear();

                var bodies = DXPhysicWorld.Bodies;
                int migrated = 0;
                int shapelessMigrated = 0;
                if (bodies != null)
                {
                    // Migrate in canonical order (EntityId, Position, Shape) so shared-ID bodies (e.g. Gates,
                    // terrain rects) receive identical CreationSeq regardless of native Chipmunk creation order.
                    var sortedBodies = new List<DXPhysicBody>(bodies.Count);
                    for (int i = 0; i < bodies.Count; i++)
                    {
                        var b = bodies[i];
                        if (b != null && b.Handle != IntPtr.Zero && !IsSyntheticBodyHandle(b.Handle))
                            sortedBodies.Add(b);
                    }
                    sortedBodies.Sort((a, b) =>
                    {
                        ulong idA = a.GameEntity != null ? a.GameEntity.ID : ((a.UserData as DXEntity)?.ID ?? 0UL);
                        ulong idB = b.GameEntity != null ? b.GameEntity.ID : ((b.UserData as DXEntity)?.ID ?? 0UL);
                        int c = idA.CompareTo(idB);
                        if (c != 0) return c;
                        c = a.PositionComputed.X.CompareTo(b.PositionComputed.X);
                        if (c != 0) return c;
                        c = a.PositionComputed.Y.CompareTo(b.PositionComputed.Y);
                        if (c != 0) return c;
                        return ((int)a.Shape).CompareTo((int)b.Shape);
                    });

                    for (int i = 0; i < sortedBodies.Count; i++)
                    {
                        var body = sortedBodies[i];
                        IntPtr oldH = body.Handle;

                        bool hasShape = Marshal.ReadIntPtr(oldH, NativeBodyShapeListOffset) != IntPtr.Zero;
                        PointF pos = body.PhysicPosition;
                        PointF vel = body.PhysicVelocity;
                        PointF force = body.PhysicForce;
                        float angle = body.PhysicAngle;
                        float mass = body.PhysicMass;
                        // DXPhysicsNative.Body_GetType dereferences [cpBody + 0x88] (shapeList->sensor)
                        // without a null check, crashing at DXPhysicsNative.dll+0x28e7 on shapeless bodies.
                        DXBodyType bType = hasShape
                            ? body.BodyType
                            : ReadShapelessNativeBodyType(oldH);
                        SizeF size = hasShape ? body.PhysicSize : SizeF.Empty;
                        uint catMask = hasShape ? body.CategoryMask : 0u;
                        uint colMask = hasShape ? body.CollisionMask : 0u;
                        DXPhysicalShape shape = hasShape ? body.Shape : DXPhysicalShape.None;
                        if (!hasShape) shapelessMigrated++;
                        if (hasShape && shape == DXPhysicalShape.None)
                            shape = size.Height < 0f ? DXPhysicalShape.Rectangle : DXPhysicalShape.Circle;

                        float arg1 = shape == DXPhysicalShape.Rectangle
                            ? Math.Abs(size.Width)
                            : Math.Abs(size.Width) * 0.5f;
                        float arg2 = shape == DXPhysicalShape.Rectangle
                            ? Math.Abs(size.Height)
                            : 0f;

                        IntPtr newH = _engine.CreateBody(shape, mass, pos.X, pos.Y, arg1, arg2, bType, body, body.UserData);
                        _engine.SetVelocity(newH, vel.X, vel.Y);
                        _engine.SetForce(newH, force.X, force.Y);
                        _engine.SetAngleDegrees(newH, angle);
                        _engine.SetCategoryMask(newH, catMask);
                        _engine.SetCollisionMask(newH, colMask);

                        // Free native GCHandle and cpBody without removing DXPhysicBody from DXPhysicWorld.Bodies
                        try
                        {
                            if (_mBodyGetUserDataNative != null)
                            {
                                IntPtr udPtr = (IntPtr)_mBodyGetUserDataNative.Invoke(null, new object[] { oldH });
                                if (udPtr != IntPtr.Zero)
                                {
                                    _mBodySetUserDataNative?.Invoke(null, new object[] { oldH, IntPtr.Zero });
                                    try { GCHandle.FromIntPtr(udPtr).Free(); } catch { }
                                }
                            }
                            _mBodyDisposeNative?.Invoke(null, new object[] { oldH });
                        }
                        catch { }

                        body.Handle = newH;
                        migrated++;
                    }
                }

                DXPhysicWorld.Handle = SyntheticSpaceHandle;
                Physics1uGrid.Invalidate();
                ModLogger.Info($"[DetPhysics] Migrated {migrated} bodies (shapeless={shapelessMigrated}) from native Chipmunk2D to deterministic fixed-point physics (iters={_engine.Iterations}, workers={_engine.ConfiguredWorkers}).");
            }
        }

        public static void MigrateDeterministicWorldToNative()
        {
            EnsureMeta();
            // Flush parked M6/dormant bodies back to real on-map positions and restore masks before migrating.
            SwarmAlgorithmicOptManager.FlushAllKinematicBodiesToPhysics();
            ZombieSimulationLodManager.FlushAllDormantBucketsAndRestoreMasks();
            lock (DXPhysicWorld.Sync)
            {
                if (!IsActive) return;
                _mFinishPhysics?.Invoke(null, null);

                // Re-initialize a fresh native Chipmunk space while preserving existing DXPhysicBody wrappers
                var existingBodies = DXPhysicWorld.Bodies != null ? new List<DXPhysicBody>(DXPhysicWorld.Bodies) : new List<DXPhysicBody>();
                DXPhysicWorld.Handle = IntPtr.Zero;
                _forcingNativeInit = true;
                try
                {
                    DXPhysicWorld.Init(10);
                }
                finally
                {
                    _forcingNativeInit = false;
                }
                IntPtr nativeSpace = DXPhysicWorld.Handle;

                int migrated = 0;
                if (DXPhysicWorld.Bodies != null)
                {
                    DXPhysicWorld.Bodies.Clear();
                    var fIndex = AccessTools.Field(typeof(DXPhysicBody), "_Index");
                    for (int i = 0; i < existingBodies.Count; i++)
                    {
                        var body = existingBodies[i];
                        if (body == null) continue;
                        IntPtr oldH = body.Handle;
                        if (!IsSyntheticBodyHandle(oldH)) continue;

                        bool hasShape = _engine.HasShape(oldH);
                        object userData = _engine.GetUserData(oldH) ?? body.GameEntity;
                        PointF pos = _engine.GetPosition(oldH);
                        PointF vel = _engine.GetVelocity(oldH);
                        PointF force = _engine.GetForce(oldH);
                        float angle = _engine.GetAngleDegrees(oldH);
                        float mass = _engine.GetMass(oldH);
                        DXBodyType bType = _engine.GetBodyType(oldH);
                        SizeF size = _engine.GetSize(oldH);
                        uint catMask = _engine.GetCategoryMask(oldH);
                        uint colMask = _engine.GetCollisionMask(oldH);

                        IntPtr newH = IntPtr.Zero;
                        if (!hasShape || body.Shape == DXPhysicalShape.None)
                            newH = (IntPtr)_mBodyCreateNative.Invoke(null, new object[] { nativeSpace, mass, pos.X, pos.Y, Math.Abs(size.Width) * 0.5f });
                        else if (body.Shape == DXPhysicalShape.Rectangle)
                            newH = (IntPtr)_mBodyCreateRectNative.Invoke(null, new object[] { nativeSpace, mass, pos.X, pos.Y, Math.Abs(size.Width), Math.Abs(size.Height) });
                        else
                            newH = (IntPtr)_mBodyCreateCircleNative.Invoke(null, new object[] { nativeSpace, mass, pos.X, pos.Y, Math.Abs(size.Width) * 0.5f });

                        body.Handle = newH;
                        body.UserData = userData;
                        GCHandle gch = GCHandle.Alloc(body);
                        _mBodySetUserDataNative?.Invoke(null, new object[] { newH, GCHandle.ToIntPtr(gch) });
                        body.BodyType = bType;
                        body.PhysicVelocity = vel;
                        body.PhysicForce = force;
                        if (angle != 0f) body.PhysicAngle = angle;
                        // DXPhysicsNative.Body_SetCollisionCallbackType also dereferences [cpBody + 0x88]
                        // without a null check; guard mask/callback writes on actual native shape presence.
                        bool nativeHasShape = newH != IntPtr.Zero && Marshal.ReadIntPtr(newH, NativeBodyShapeListOffset) != IntPtr.Zero;
                        if (nativeHasShape)
                        {
                            body.CategoryMask = catMask;
                            body.CollisionMask = colMask;
                            if (body.GameEntity != null && body.GameEntity.BodyCollisionCallbackActive)
                                _mBodySetCollisionCbTypeNative?.Invoke(null, new object[] { newH, 1u });
                        }

                        _engine.DisposeBody(oldH);
                        DXPhysicWorld.Bodies.Add(body);
                        fIndex?.SetValue(body, DXPhysicWorld.Bodies.Count - 1);
                        migrated++;
                    }
                }

                _engine.Clear();
                Physics1uGrid.Invalidate();
                ModLogger.Info($"[DetPhysics] Migrated {migrated} bodies from deterministic physics back to native Chipmunk2D.");
            }
        }
    }
}
