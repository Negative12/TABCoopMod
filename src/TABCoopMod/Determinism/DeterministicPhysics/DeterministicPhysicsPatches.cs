using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Reflection.Emit;
using DXVision;
using HarmonyLib;
using TABCoopMod.Core;

namespace TABCoopMod.Determinism.DeterministicPhysics
{
    /// <summary>
    /// Managed wrapper Harmony patches routing DXPhysicWorld and DXPhysicBody to
    /// DeterministicPhysicsWorld when active (TABCOOP_DET_PHYSICS=1 or Host-synced flag).
    ///
    /// Rules enforced:
    /// - Patches ONLY public managed wrappers in DXVision (never extern [DllImport] P/Invokes).
    /// - Every hook fast-exits in a single handle/space tag check when disabled -> 0 behavior
    ///   change and negligible overhead on default Chipmunk2D runs.
    /// - Zero obfuscated string literals -> 100% Vanilla &amp; TABModLoader compatible.
    /// </summary>
    internal static class DeterministicPhysicsBodyReflection
    {
        private static bool _init;
        private static FieldInfo _fEmpty;
        private static FieldInfo _fIndex;
        private static FieldInfo _fDisposing;
        private static FieldInfo _fDicSensors;
        private static PropertyInfo _pShape;
        private static ConstructorInfo _ctorEmpty;
        private static ConstructorInfo _ctorRegisterBool;
        private static ConstructorInfo _ctorEntity;
        private static MethodInfo _mEntityBodyCreated;
        private static FieldInfo _fEntitiesAtRegion;

        internal static void ResolveConstructors(
            Type bodyType,
            out ConstructorInfo ctorEntity,
            out ConstructorInfo ctorEmpty,
            out ConstructorInfo ctorRegisterBool)
        {
            // Must use DeclaredConstructor: AccessTools.Constructor walks up BaseType and
            // binds System.Object..ctor() when DXPhysicBody() is replaced by
            // DXPhysicBody(bool register = true) in TABModLoader v1.1.9's DXVision.dll.
            ctorEmpty = AccessTools.DeclaredConstructor(bodyType, Type.EmptyTypes);
            ctorRegisterBool = ctorEmpty == null
                ? AccessTools.DeclaredConstructor(bodyType, new[] { typeof(bool) })
                : null;
            ctorEntity = AccessTools.DeclaredConstructor(bodyType, new[] { typeof(DXEntity) });
        }

        internal static object InvokeConstructBody(
            object userData,
            Type bodyType,
            ConstructorInfo ctorEntity,
            ConstructorInfo ctorEmpty,
            ConstructorInfo ctorRegisterBool)
        {
            if (userData is DXEntity ent && ctorEntity != null && ctorEntity.DeclaringType == bodyType)
                return ctorEntity.Invoke(new object[] { ent });
            if (ctorEmpty != null && ctorEmpty.DeclaringType == bodyType)
                return ctorEmpty.Invoke(null);
            if (ctorRegisterBool != null && ctorRegisterBool.DeclaringType == bodyType)
                return ctorRegisterBool.Invoke(new object[] { true });
            throw new MissingMethodException(bodyType?.FullName ?? nameof(DXPhysicBody),
                "No declared () or (bool) constructor found.");
        }

        public static void EnsureInit()
        {
            if (_init) return;
            _init = true;
            _fEmpty = AccessTools.Field(typeof(DXPhysicBody), "Empty");
            _fIndex = AccessTools.Field(typeof(DXPhysicBody), "_Index");
            _fDisposing = AccessTools.Field(typeof(DXPhysicBody), "_Disposing");
            _fDicSensors = AccessTools.Field(typeof(DXPhysicBody), "_DicSensors");
            _pShape = AccessTools.Property(typeof(DXPhysicBody), nameof(DXPhysicBody.Shape));
            ResolveConstructors(typeof(DXPhysicBody), out _ctorEntity, out _ctorEmpty, out _ctorRegisterBool);
            _mEntityBodyCreated = AccessTools.Method(typeof(DXEntity), "BodyCreated", Type.EmptyTypes);
            _fEntitiesAtRegion = AccessTools.Field(typeof(DXPhysicWorld), "_EntitiesAtRegion");
        }

        public static DXPhysicBody GetEmptyBody()
        {
            EnsureInit();
            return _fEmpty?.GetValue(null) as DXPhysicBody;
        }

        public static DXPhysicBody ConstructBody(object userData)
        {
            EnsureInit();
            return (DXPhysicBody)InvokeConstructBody(
                userData, typeof(DXPhysicBody), _ctorEntity, _ctorEmpty, _ctorRegisterBool);
        }

        public static void SetShape(DXPhysicBody body, DXPhysicalShape shape)
        {
            EnsureInit();
            _pShape?.SetValue(body, shape, null);
        }

        public static int GetIndex(DXPhysicBody body)
        {
            EnsureInit();
            return _fIndex != null ? (int)_fIndex.GetValue(body) : (DXPhysicWorld.Bodies?.Count ?? 1) - 1;
        }

        public static bool GetDisposing(DXPhysicBody body)
        {
            EnsureInit();
            return _fDisposing != null && (bool)_fDisposing.GetValue(body);
        }

        public static void SetDisposing(DXPhysicBody body, bool value)
        {
            EnsureInit();
            _fDisposing?.SetValue(body, value);
        }

        public static Dictionary<IntPtr, DXPhysicSensor> GetAndClearSensors(DXPhysicBody body)
        {
            EnsureInit();
            if (_fDicSensors == null) return null;
            var dic = _fDicSensors.GetValue(body) as Dictionary<IntPtr, DXPhysicSensor>;
            if (dic != null) _fDicSensors.SetValue(body, null);
            return dic;
        }

        public static Dictionary<IntPtr, DXPhysicSensor> GetOrCreateSensors(DXPhysicBody body)
        {
            EnsureInit();
            if (_fDicSensors == null) return null;
            var dic = _fDicSensors.GetValue(body) as Dictionary<IntPtr, DXPhysicSensor>;
            if (dic == null)
            {
                dic = new Dictionary<IntPtr, DXPhysicSensor>();
                _fDicSensors.SetValue(body, dic);
            }
            return dic;
        }

        public static void InvokeBodyCreated(DXEntity entity)
        {
            if (entity == null) return;
            EnsureInit();
            _mEntityBodyCreated?.Invoke(entity, null);
        }

        public static List<DXEntity> GetOrCreateThreadEntitiesAtRegion()
        {
            EnsureInit();
            var list = _fEntitiesAtRegion?.GetValue(null) as List<DXEntity>;
            if (list == null)
            {
                list = new List<DXEntity>(100);
                _fEntitiesAtRegion?.SetValue(null, list);
            }
            else
            {
                list.Clear();
            }
            return list;
        }
    }

    // =========================================================================
    // DXPhysicWorld Patches
    // =========================================================================

    [HarmonyPatch(typeof(DXPhysicWorld), nameof(DXPhysicWorld.Init), new[] { typeof(int) })]
    public static class DetPhys_WorldInitPatch
    {
        private static int _deferredCreatePatchesApplied;

        [HarmonyPrefix]
        public static bool Prefix(int iterations)
        {
            if (DeterministicPhysicsWorld.IsForcingNativeInit || !DeterministicPhysicsWorld.ShouldUseForNewWorld())
                return true;
            DeterministicPhysicsWorld.InitWorld(iterations);
            return false;
        }

        /// <summary>
        /// Defers patching static DXPhysicBody.Create* factory methods until after DXPhysicWorld.Init()
        /// has allocated DXPhysicWorld.Bodies. Patching them at startup triggers DXPhysicBody..cctor()
        /// (Empty = new DXPhysicBody()) while Bodies == null, permanently poisoning DXPhysicBody with
        /// a cached TypeInitializationException (breaking SortEntitiesById and Empty access).
        /// </summary>
        [HarmonyPostfix]
        public static void Postfix()
        {
            if (System.Threading.Interlocked.Exchange(ref _deferredCreatePatchesApplied, 1) != 0)
                return;
            var harmony = TABCoopMod.Bootstrap.ModEntry.HarmonyInstance;
            if (harmony == null || DXPhysicWorld.Bodies == null)
            {
                System.Threading.Interlocked.Exchange(ref _deferredCreatePatchesApplied, 0);
                return;
            }

            try
            {
                int patched = 0;
                var mCreate = AccessTools.Method(typeof(DXPhysicBody), nameof(DXPhysicBody.Create),
                    new[] { typeof(float), typeof(PointF), typeof(float), typeof(DXBodyType), typeof(object) });
                if (mCreate != null)
                {
                    harmony.Patch(mCreate, prefix: new HarmonyMethod(typeof(DetPhys_BodyCreateNonePatch), nameof(DetPhys_BodyCreateNonePatch.Prefix)));
                    patched++;
                }

                var mCreateCircle = AccessTools.Method(typeof(DXPhysicBody), nameof(DXPhysicBody.CreateCircle),
                    new[] { typeof(float), typeof(PointF), typeof(float), typeof(DXBodyType), typeof(object) });
                if (mCreateCircle != null)
                {
                    harmony.Patch(mCreateCircle, prefix: new HarmonyMethod(typeof(DetPhys_BodyCreateCirclePatch), nameof(DetPhys_BodyCreateCirclePatch.Prefix)));
                    patched++;
                }

                var mCreateRect = AccessTools.Method(typeof(DXPhysicBody), nameof(DXPhysicBody.CreateRectangle),
                    new[] { typeof(float), typeof(RectangleF), typeof(DXBodyType), typeof(object) });
                if (mCreateRect != null)
                {
                    harmony.Patch(mCreateRect, prefix: new HarmonyMethod(typeof(DetPhys_BodyCreateRectanglePatch), nameof(DetPhys_BodyCreateRectanglePatch.Prefix)));
                    patched++;
                }

                ModLogger.Info($"[DetPhys] Applied deferred DXPhysicBody.Create* patches ({patched}/3).");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[DetPhys] Failed applying deferred DXPhysicBody.Create* patches: {ex.Message}");
            }
        }
    }

    [HarmonyPatch(typeof(DXPhysicWorld), nameof(DXPhysicWorld.Step), new[] { typeof(double) })]
    public static class DetPhys_WorldStepPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(double time)
        {
            if (!DeterministicPhysicsWorld.IsActive)
                return true;
            DeterministicPhysicsWorld.StepWorld((float)time);
            return false;
        }
    }

    [HarmonyPatch(typeof(DXPhysicWorld), nameof(DXPhysicWorld.GetEntityInPath), new[] { typeof(PointF), typeof(PointF), typeof(uint) })]
    public static class DetPhys_GetEntityInPathPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(PointF a, PointF b, uint mask, ref DXEntity __result, out bool __state)
        {
            __state = false;
            if (!DeterministicPhysicsWorld.IsActive)
            {
                if (LockstepClock.IsParallelLogicSubWorker)
                    System.Threading.Monitor.Enter(DXPhysicWorld.Sync, ref __state);
                return true;
            }
            __result = DeterministicPhysicsWorld.RayCastEntity(a, b, mask);
            return false;
        }

        [HarmonyFinalizer]
        public static void Finalizer(bool __state)
        {
            if (__state) System.Threading.Monitor.Exit(DXPhysicWorld.Sync);
        }
    }

    [HarmonyPatch(typeof(DXPhysicWorld), nameof(DXPhysicWorld.IsFreePath), new[] { typeof(PointF), typeof(PointF), typeof(uint) })]
    public static class DetPhys_IsFreePathPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(PointF a, PointF b, uint mask, ref bool __result, out bool __state)
        {
            __state = false;
            if (!DeterministicPhysicsWorld.IsActive)
            {
                if (LockstepClock.IsParallelLogicSubWorker)
                    System.Threading.Monitor.Enter(DXPhysicWorld.Sync, ref __state);
                return true;
            }
            __result = DeterministicPhysicsWorld.IsFreePath(a, b, mask);
            return false;
        }

        [HarmonyFinalizer]
        public static void Finalizer(bool __state)
        {
            if (__state) System.Threading.Monitor.Exit(DXPhysicWorld.Sync);
        }
    }

    [HarmonyPatch(typeof(DXPhysicWorld), nameof(DXPhysicWorld.Space_GetAvailableSpace), new[] { typeof(PointF), typeof(PointF), typeof(float), typeof(uint) })]
    public static class DetPhys_AvailableSpacePatch
    {
        [HarmonyPrefix]
        public static bool Prefix(PointF a, PointF b, float radius, uint mask, ref float __result, out bool __state)
        {
            __state = false;
            if (!DeterministicPhysicsWorld.IsActive)
            {
                if (LockstepClock.IsParallelLogicSubWorker)
                    System.Threading.Monitor.Enter(DXPhysicWorld.Sync, ref __state);
                return true;
            }
            __result = DeterministicPhysicsWorld.GetAvailableSpace(a, b, radius, mask);
            return false;
        }

        [HarmonyFinalizer]
        public static void Finalizer(bool __state)
        {
            if (__state) System.Threading.Monitor.Exit(DXPhysicWorld.Sync);
        }
    }

    [HarmonyPatch(typeof(DXPhysicWorld), nameof(DXPhysicWorld.GetNearestEntity), new[] { typeof(PointF), typeof(float), typeof(uint) })]
    public static class DetPhys_GetNearestEntityPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(PointF p, float radius, uint mask, ref DXEntity __result, out bool __state)
        {
            __state = false;
            if (!DeterministicPhysicsWorld.IsActive)
            {
                if (LockstepClock.IsParallelLogicSubWorker)
                    System.Threading.Monitor.Enter(DXPhysicWorld.Sync, ref __state);
                return true;
            }
            __result = DeterministicPhysicsWorld.Engine.GetNearestEntity(p, radius, mask);
            return false;
        }

        [HarmonyFinalizer]
        public static void Finalizer(bool __state)
        {
            if (__state) System.Threading.Monitor.Exit(DXPhysicWorld.Sync);
        }
    }

    [HarmonyPatch(typeof(DXPhysicWorld), nameof(DXPhysicWorld.EntitiesAt), new[] { typeof(PointF), typeof(float), typeof(uint), typeof(List<DXEntity>) })]
    public static class DetPhys_EntitiesAtRadiusPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(PointF position, float radius, uint mask, List<DXEntity> l, ref List<DXEntity> __result, out bool __state)
        {
            __state = false;
            if (!DeterministicPhysicsWorld.IsActive)
            {
                if (LockstepClock.IsParallelLogicSubWorker)
                    System.Threading.Monitor.Enter(DXPhysicWorld.Sync, ref __state);
                return true;
            }
            if (l == null)
                l = DeterministicPhysicsBodyReflection.GetOrCreateThreadEntitiesAtRegion();
            else
                l.Clear();
            DeterministicPhysicsWorld.Engine.QueryRadius(position, radius, mask, l);
            __result = l;
            return false;
        }

        [HarmonyFinalizer]
        public static void Finalizer(bool __state)
        {
            if (__state) System.Threading.Monitor.Exit(DXPhysicWorld.Sync);
        }
    }

    [HarmonyPatch(typeof(DXPhysicWorld), nameof(DXPhysicWorld.FastEntitiesAt), new[] { typeof(PointF), typeof(float), typeof(uint), typeof(List<DXEntity>) })]
    public static class DetPhys_FastEntitiesAtPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(PointF position, float radius, uint mask, List<DXEntity> l, ref List<DXEntity> __result, out bool __state)
        {
            __state = false;
            if (!DeterministicPhysicsWorld.IsActive)
            {
                if (LockstepClock.IsParallelLogicSubWorker)
                    System.Threading.Monitor.Enter(DXPhysicWorld.Sync, ref __state);
                return true;
            }
            if (l == null)
                l = DeterministicPhysicsBodyReflection.GetOrCreateThreadEntitiesAtRegion();
            else
                l.Clear();
            DeterministicPhysicsWorld.Engine.QueryRadius(position, radius, mask, l, maxResults: 1000);
            __result = l;
            return false;
        }

        [HarmonyFinalizer]
        public static void Finalizer(bool __state)
        {
            if (__state) System.Threading.Monitor.Exit(DXPhysicWorld.Sync);
        }
    }

    // =========================================================================
    // DXPhysicBody Creation & Disposal Patches
    // =========================================================================

    // Deferred to DetPhys_WorldInitPatch.Postfix() so DXPhysicBody..cctor() is never triggered
    // before DXPhysicWorld.Init() allocates DXPhysicWorld.Bodies.
    public static class DetPhys_BodyCreateNonePatch
    {
        public static bool Prefix(float mass, PointF position, float radius, DXBodyType bodyType, object userData, ref DXPhysicBody __result)
        {
            if (!DeterministicPhysicsWorld.IsActive)
                return true;
            if (!DXPhysicWorld.Enabled)
            {
                __result = DeterministicPhysicsBodyReflection.GetEmptyBody();
                return false;
            }
            lock (DXPhysicWorld.Sync)
            {
                var body = DeterministicPhysicsBodyReflection.ConstructBody(userData);
                body.PositionComputed = position;
                body.LastPositionComputed = position;
                DeterministicPhysicsBodyReflection.SetShape(body, DXPhysicalShape.None);
                IntPtr h = DeterministicPhysicsWorld.Engine.CreateBody(DXPhysicalShape.None, mass, position.X, position.Y, radius, 0f, bodyType, body, userData);
                body.Handle = h;
                body.UserData = userData;
                if (userData is DXEntity ent)
                {
                    DeterministicPhysicsWorld.Engine.SetCategoryMask(h, ent.BodyCategoryMask);
                    DeterministicPhysicsWorld.Engine.SetCollisionMask(h, ent.BodyCollisionMask);
                }
                DeterministicPhysicsBodyReflection.InvokeBodyCreated(body.GameEntity);
                __result = body;
                return false;
            }
        }
    }

    // Deferred to DetPhys_WorldInitPatch.Postfix() (see above).
    public static class DetPhys_BodyCreateCirclePatch
    {
        public static bool Prefix(float mass, PointF position, float radius, DXBodyType bodyType, object userData, ref DXPhysicBody __result)
        {
            if (!DeterministicPhysicsWorld.IsActive)
                return true;
            if (!DXPhysicWorld.Enabled)
            {
                __result = DeterministicPhysicsBodyReflection.GetEmptyBody();
                return false;
            }
            lock (DXPhysicWorld.Sync)
            {
                var body = DeterministicPhysicsBodyReflection.ConstructBody(userData);
                body.PositionComputed = position;
                body.LastPositionComputed = position;
                DeterministicPhysicsBodyReflection.SetShape(body, DXPhysicalShape.Circle);
                IntPtr h = DeterministicPhysicsWorld.Engine.CreateBody(DXPhysicalShape.Circle, mass, position.X, position.Y, radius, 0f, bodyType, body, userData);
                body.Handle = h;
                body.UserData = userData;
                if (userData is DXEntity ent)
                {
                    DeterministicPhysicsWorld.Engine.SetCategoryMask(h, ent.BodyCategoryMask);
                    DeterministicPhysicsWorld.Engine.SetCollisionMask(h, ent.BodyCollisionMask);
                }
                DeterministicPhysicsBodyReflection.InvokeBodyCreated(body.GameEntity);
                __result = body;
                return false;
            }
        }
    }

    // Deferred to DetPhys_WorldInitPatch.Postfix() (see above).
    public static class DetPhys_BodyCreateRectanglePatch
    {
        public static bool Prefix(float mass, RectangleF area, DXBodyType bodyType, object userData, ref DXPhysicBody __result)
        {
            if (!DeterministicPhysicsWorld.IsActive)
                return true;
            if (!DXPhysicWorld.Enabled)
            {
                __result = DeterministicPhysicsBodyReflection.GetEmptyBody();
                return false;
            }
            lock (DXPhysicWorld.Sync)
            {
                var body = DeterministicPhysicsBodyReflection.ConstructBody(userData);
                var center = new PointF(area.X + area.Width * 0.5f, area.Y + area.Height * 0.5f);
                body.PositionComputed = center;
                body.LastPositionComputed = center;
                DeterministicPhysicsBodyReflection.SetShape(body, DXPhysicalShape.Rectangle);
                IntPtr h = DeterministicPhysicsWorld.Engine.CreateBody(DXPhysicalShape.Rectangle, mass, center.X, center.Y, area.Width, area.Height, bodyType, body, userData);
                body.Handle = h;
                body.UserData = userData;
                if (userData is DXEntity ent)
                {
                    DeterministicPhysicsWorld.Engine.SetCategoryMask(h, ent.BodyCategoryMask);
                    DeterministicPhysicsWorld.Engine.SetCollisionMask(h, ent.BodyCollisionMask);
                    DeterministicPhysicsBodyReflection.InvokeBodyCreated(body.GameEntity);
                }
                __result = body;
                return false;
            }
        }
    }

    [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.Dispose))]
    public static class DetPhys_BodyDisposePatch
    {
        [HarmonyPrefix]
        public static bool Prefix(DXPhysicBody __instance)
        {
            IntPtr h = __instance.Handle;
            if (!DeterministicPhysicsWorld.IsSyntheticBodyHandle(h))
                return true;

            object syncObj = DXPhysicWorld.Sync;
            bool lockTaken = false;
            try
            {
                if (syncObj != null)
                    System.Threading.Monitor.Enter(syncObj, ref lockTaken);

                h = __instance.Handle;
                if (!DeterministicPhysicsWorld.IsSyntheticBodyHandle(h))
                    return true;

                if (DeterministicPhysicsBodyReflection.GetDisposing(__instance))
                    return false;
                DeterministicPhysicsBodyReflection.SetDisposing(__instance, true);

                if (__instance.GameEntity != null)
                    __instance.GameEntity.Body = null;

                var bodies = DXPhysicWorld.Bodies;
                if (bodies != null && bodies.Count > 0)
                {
                    int start = Math.Min(bodies.Count - 1, DeterministicPhysicsBodyReflection.GetIndex(__instance));
                    for (int i = start; i >= 0; i--)
                    {
                        if (ReferenceEquals(bodies[i], __instance))
                        {
                            bodies.RemoveAt(i);
                            break;
                        }
                    }
                }

                __instance.GameEntity = null;
                __instance.UserData = null;
                DeterministicPhysicsWorld.Engine.DisposeBody(h);
                __instance.Handle = IntPtr.Zero;

                var sensors = DeterministicPhysicsBodyReflection.GetAndClearSensors(__instance);
                if (sensors != null)
                {
                    foreach (var sen in sensors.Values)
                    {
                        if (sen != null) sen.Handle = IntPtr.Zero;
                    }
                }
                return false;
            }
            finally
            {
                if (lockTaken)
                    System.Threading.Monitor.Exit(syncObj);
            }
        }
    }

    // =========================================================================
    // DXPhysicBody Property & Force/Impulse Accessor Patches
    // =========================================================================

    [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.UserData), MethodType.Getter)]
    public static class DetPhys_GetUserDataPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(DXPhysicBody __instance, ref object __result)
        {
            IntPtr h = __instance.Handle;
            if (!DeterministicPhysicsWorld.IsSyntheticBodyHandle(h)) return true;
            __result = DeterministicPhysicsWorld.Engine.GetUserData(h);
            return false;
        }
    }

    [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.UserData), MethodType.Setter)]
    public static class DetPhys_SetUserDataPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(DXPhysicBody __instance, object value)
        {
            IntPtr h = __instance.Handle;
            if (!DeterministicPhysicsWorld.IsSyntheticBodyHandle(h)) return true;
            DeterministicPhysicsWorld.Engine.SetUserData(h, value);
            // Allow the managed auto-property backing field to stay in sync so migrating
            // back to native Chipmunk2D never observes a null DXPhysicBody.UserData.
            return true;
        }
    }

    /// <summary>
    /// Redirects the closed-generic <c>DXPhysicWorld.EntitiesAt&lt;ZXEntity&gt;(RectangleF, uint, List&lt;ZXEntity&gt;)</c>
    /// call site in <c>ZXSystemGameLevel.OnKeyUp</c> via a transpiler because HarmonyX on Desktop CLR 4.6
    /// throws <c>NotImplementedException</c> when patching closed-generic static methods directly.
    /// </summary>
    [HarmonyPatch]
    public static class DetPhys_EntitiesAtAreaZXEntityPatch
    {
        private static MethodInfo _targetEntitiesAtClosed;
        private static readonly MethodInfo RedirectMethod =
            AccessTools.Method(typeof(DetPhys_EntitiesAtAreaZXEntityPatch), nameof(EntitiesAtAreaZXEntityRedirect),
                new[] { typeof(RectangleF), typeof(uint), typeof(List<ZX.Entities.ZXEntity>) });

        [HarmonyTargetMethod]
        public static MethodBase TargetMethod()
        {
            var zxEntityType = typeof(ZX.Entities.ZXEntity);
            _targetEntitiesAtClosed = null;
            foreach (var m in typeof(DXPhysicWorld).GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (m.Name != nameof(DXPhysicWorld.EntitiesAt) || !m.IsGenericMethodDefinition) continue;
                var ps = m.GetParameters();
                if (ps.Length == 3 && ps[0].ParameterType == typeof(RectangleF) && ps[1].ParameterType == typeof(uint))
                {
                    _targetEntitiesAtClosed = m.MakeGenericMethod(zxEntityType);
                    break;
                }
            }

            Type lvlType = GameBridge.TypeZXSystemGameLevel ?? AccessTools.TypeByName(ObfuscatedSymbols.Type_ZXSystemGameLevel);
            return lvlType != null ? AccessTools.DeclaredMethod(lvlType, "OnKeyUp", new[] { typeof(DXKeys) }) : null;
        }

        public static List<ZX.Entities.ZXEntity> EntitiesAtAreaZXEntityRedirect(RectangleF area, uint mask, List<ZX.Entities.ZXEntity> l)
        {
            if (!DeterministicPhysicsWorld.IsActive)
                return DXPhysicWorld.EntitiesAt<ZX.Entities.ZXEntity>(area, mask, l);

            if (l == null) l = new List<ZX.Entities.ZXEntity>();
            else l.Clear();
            var raw = new List<DXEntity>(32);
            DeterministicPhysicsWorld.Engine.QueryArea(area, mask, raw);
            for (int i = 0; i < raw.Count; i++)
            {
                if (raw[i] is ZX.Entities.ZXEntity zxe)
                    l.Add(zxe);
            }
            return l;
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            int replaced = 0;
            foreach (CodeInstruction inst in instructions)
            {
                if ((inst.opcode == OpCodes.Call || inst.opcode == OpCodes.Callvirt)
                    && _targetEntitiesAtClosed != null
                    && RedirectMethod != null
                    && Equals(inst.operand, _targetEntitiesAtClosed))
                {
                    yield return new CodeInstruction(OpCodes.Call, RedirectMethod)
                    {
                        labels = inst.labels,
                        blocks = inst.blocks
                    };
                    replaced++;
                }
                else
                {
                    yield return inst;
                }
            }

            if (replaced > 0)
                ModLogger.Info($"[DetPhys] Transpiled ZXSystemGameLevel.OnKeyUp EntitiesAt<ZXEntity> (replaced={replaced}).");
            else
                ModLogger.Warn("[DetPhys] DetPhys_EntitiesAtAreaZXEntityPatch found 0 EntitiesAt<ZXEntity> call sites in OnKeyUp.");
        }
    }

    [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.PhysicPosition), MethodType.Getter)]
    public static class DetPhys_GetPositionPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(DXPhysicBody __instance, ref PointF __result)
        {
            IntPtr h = __instance.Handle;
            if (!DeterministicPhysicsWorld.IsSyntheticBodyHandle(h)) return true;
            __result = DeterministicPhysicsWorld.Engine.GetPosition(h);
            return false;
        }
    }

    [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.PhysicPosition), MethodType.Setter)]
    public static class DetPhys_SetPositionPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(DXPhysicBody __instance, PointF value)
        {
            IntPtr h = __instance.Handle;
            if (!DeterministicPhysicsWorld.IsSyntheticBodyHandle(h)) return true;
            DeterministicPhysicsWorld.Engine.SetPosition(h, value.X, value.Y);
            return false;
        }
    }

    [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.PhysicVelocity), MethodType.Getter)]
    public static class DetPhys_GetVelocityPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(DXPhysicBody __instance, ref PointF __result)
        {
            IntPtr h = __instance.Handle;
            if (!DeterministicPhysicsWorld.IsSyntheticBodyHandle(h)) return true;
            __result = DeterministicPhysicsWorld.Engine.GetVelocity(h);
            return false;
        }
    }

    [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.PhysicVelocity), MethodType.Setter)]
    public static class DetPhys_SetVelocityPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(DXPhysicBody __instance, PointF value)
        {
            IntPtr h = __instance.Handle;
            if (!DeterministicPhysicsWorld.IsSyntheticBodyHandle(h)) return true;
            DeterministicPhysicsWorld.Engine.SetVelocity(h, value.X, value.Y);
            return false;
        }
    }

    [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.PhysicForce), MethodType.Getter)]
    public static class DetPhys_GetForcePatch
    {
        [HarmonyPrefix]
        public static bool Prefix(DXPhysicBody __instance, ref PointF __result)
        {
            IntPtr h = __instance.Handle;
            if (!DeterministicPhysicsWorld.IsSyntheticBodyHandle(h)) return true;
            __result = DeterministicPhysicsWorld.Engine.GetForce(h);
            return false;
        }
    }

    [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.PhysicForce), MethodType.Setter)]
    public static class DetPhys_SetForcePatch
    {
        [HarmonyPrefix]
        public static bool Prefix(DXPhysicBody __instance, PointF value)
        {
            IntPtr h = __instance.Handle;
            if (!DeterministicPhysicsWorld.IsSyntheticBodyHandle(h)) return true;
            DeterministicPhysicsWorld.Engine.SetForce(h, value.X, value.Y);
            return false;
        }
    }

    [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.PhysicAngle), MethodType.Getter)]
    public static class DetPhys_GetAnglePatch
    {
        [HarmonyPrefix]
        public static bool Prefix(DXPhysicBody __instance, ref float __result)
        {
            IntPtr h = __instance.Handle;
            if (!DeterministicPhysicsWorld.IsSyntheticBodyHandle(h)) return true;
            __result = DeterministicPhysicsWorld.Engine.GetAngleDegrees(h);
            return false;
        }
    }

    [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.PhysicAngle), MethodType.Setter)]
    public static class DetPhys_SetAnglePatch
    {
        [HarmonyPrefix]
        public static bool Prefix(DXPhysicBody __instance, float value)
        {
            IntPtr h = __instance.Handle;
            if (!DeterministicPhysicsWorld.IsSyntheticBodyHandle(h)) return true;
            DeterministicPhysicsWorld.Engine.SetAngleDegrees(h, value);
            return false;
        }
    }

    [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.PhysicMass), MethodType.Getter)]
    public static class DetPhys_GetMassPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(DXPhysicBody __instance, ref float __result)
        {
            IntPtr h = __instance.Handle;
            if (!DeterministicPhysicsWorld.IsSyntheticBodyHandle(h)) return true;
            __result = DeterministicPhysicsWorld.Engine.GetMass(h);
            return false;
        }
    }

    [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.PhysicMass), MethodType.Setter)]
    public static class DetPhys_SetMassPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(DXPhysicBody __instance, float value)
        {
            IntPtr h = __instance.Handle;
            if (!DeterministicPhysicsWorld.IsSyntheticBodyHandle(h)) return true;
            DeterministicPhysicsWorld.Engine.SetMass(h, value);
            return false;
        }
    }

    [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.BodyType), MethodType.Getter)]
    public static class DetPhys_GetBodyTypePatch
    {
        [HarmonyPrefix]
        public static bool Prefix(DXPhysicBody __instance, ref DXBodyType __result)
        {
            IntPtr h = __instance.Handle;
            if (!DeterministicPhysicsWorld.IsSyntheticBodyHandle(h)) return true;
            __result = DeterministicPhysicsWorld.Engine.GetBodyType(h);
            return false;
        }
    }

    [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.BodyType), MethodType.Setter)]
    public static class DetPhys_SetBodyTypePatch
    {
        [HarmonyPrefix]
        public static bool Prefix(DXPhysicBody __instance, DXBodyType value)
        {
            IntPtr h = __instance.Handle;
            if (!DeterministicPhysicsWorld.IsSyntheticBodyHandle(h)) return true;
            DeterministicPhysicsWorld.Engine.SetBodyType(h, value);
            return false;
        }
    }

    [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.PhysicSize), MethodType.Getter)]
    public static class DetPhys_GetSizePatch
    {
        [HarmonyPrefix]
        public static bool Prefix(DXPhysicBody __instance, ref SizeF __result)
        {
            IntPtr h = __instance.Handle;
            if (!DeterministicPhysicsWorld.IsSyntheticBodyHandle(h)) return true;
            __result = DeterministicPhysicsWorld.Engine.GetSize(h);
            return false;
        }
    }

    [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.PhysicSize), MethodType.Setter)]
    public static class DetPhys_SetSizePatch
    {
        [HarmonyPrefix]
        public static bool Prefix(DXPhysicBody __instance, SizeF value)
        {
            IntPtr h = __instance.Handle;
            if (!DeterministicPhysicsWorld.IsSyntheticBodyHandle(h)) return true;
            DeterministicPhysicsWorld.Engine.SetSize(h, value.Width, value.Height);
            return false;
        }
    }

    [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.CategoryMask), MethodType.Getter)]
    public static class DetPhys_GetCategoryMaskPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(DXPhysicBody __instance, ref uint __result)
        {
            IntPtr h = __instance.Handle;
            if (!DeterministicPhysicsWorld.IsSyntheticBodyHandle(h)) return true;
            __result = DeterministicPhysicsWorld.Engine.GetCategoryMask(h);
            return false;
        }
    }

    [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.CategoryMask), MethodType.Setter)]
    public static class DetPhys_SetCategoryMaskPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(DXPhysicBody __instance, uint value)
        {
            IntPtr h = __instance.Handle;
            if (!DeterministicPhysicsWorld.IsSyntheticBodyHandle(h)) return true;
            DeterministicPhysicsWorld.Engine.SetCategoryMask(h, value);
            return false;
        }
    }

    [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.CollisionMask), MethodType.Getter)]
    public static class DetPhys_GetCollisionMaskPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(DXPhysicBody __instance, ref uint __result)
        {
            IntPtr h = __instance.Handle;
            if (!DeterministicPhysicsWorld.IsSyntheticBodyHandle(h)) return true;
            __result = DeterministicPhysicsWorld.Engine.GetCollisionMask(h);
            return false;
        }
    }

    [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.CollisionMask), MethodType.Setter)]
    public static class DetPhys_SetCollisionMaskPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(DXPhysicBody __instance, uint value)
        {
            IntPtr h = __instance.Handle;
            if (!DeterministicPhysicsWorld.IsSyntheticBodyHandle(h)) return true;
            DeterministicPhysicsWorld.Engine.SetCollisionMask(h, value);
            return false;
        }
    }

    [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.ApplyForceAtWorldPoint), new[] { typeof(PointF), typeof(PointF) })]
    public static class DetPhys_ApplyForcePatch
    {
        [HarmonyPrefix]
        public static bool Prefix(DXPhysicBody __instance, PointF Force)
        {
            IntPtr h = __instance.Handle;
            if (!DeterministicPhysicsWorld.IsSyntheticBodyHandle(h)) return true;
            DeterministicPhysicsWorld.Engine.AddForce(h, Force.X, Force.Y);
            return false;
        }
    }

    [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.ApplyImpulseAtWorldPoint), new[] { typeof(PointF), typeof(PointF) })]
    public static class DetPhys_ApplyImpulsePatch
    {
        [HarmonyPrefix]
        public static bool Prefix(DXPhysicBody __instance, PointF impulse)
        {
            IntPtr h = __instance.Handle;
            if (!DeterministicPhysicsWorld.IsSyntheticBodyHandle(h)) return true;
            DeterministicPhysicsWorld.Engine.ApplyImpulse(h, impulse.X, impulse.Y);
            return false;
        }
    }

    [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.CreateSensor), new[] { typeof(DXPhysicalShape), typeof(float), typeof(float), typeof(uint), typeof(uint) })]
    public static class DetPhys_CreateSensorPatch
    {
        private static long _nextSensorId = 1;

        [HarmonyPrefix]
        public static bool Prefix(DXPhysicBody __instance, DXPhysicalShape shape, float width, float height, uint categoryMask, uint collisionMask, ref DXPhysicSensor __result)
        {
            IntPtr h = __instance.Handle;
            if (!DeterministicPhysicsWorld.IsSyntheticBodyHandle(h)) return true;
            var sen = new DXPhysicSensor
            {
                PhysicalShape = shape,
                Width = width,
                Height = height,
                CategoryMask = categoryMask,
                CollisionMask = collisionMask,
                Handle = new IntPtr(unchecked((long)(0x4450534E00000000UL | (ulong)(System.Threading.Interlocked.Increment(ref _nextSensorId) & 0xFFFFFFFFL))))
            };
            var dic = DeterministicPhysicsBodyReflection.GetOrCreateSensors(__instance);
            if (dic != null) dic[sen.Handle] = sen;
            __result = sen;
            return false;
        }
    }
}
