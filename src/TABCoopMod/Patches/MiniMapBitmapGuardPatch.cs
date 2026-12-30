using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Threading;
using DXPlatform_Desktop;
using DXVision;
using HarmonyLib;
using TABCoopMod.Core;

namespace TABCoopMod.Patches
{
    public struct MiniMapLockScopeState
    {
        public int PrevDepth;
        public bool SyncDrawingTaken;
    }

    /// <summary>
    /// Shared thread-scoped GDI+ Bitmap.LockBits tracker and IL rewriter used to eliminate
    /// permanent bitmap lock leaks in DXRender_SlimDX texture uploads and guard unguarded
    /// ZX.GUI.OMiniMap layer updaters against cross-thread lock contention and crashes.
    /// </summary>
    internal static class ScopedBitmapLockTracker
    {
        private struct LockScopeEntry
        {
            public int Depth;
            public Bitmap Bitmap;
            public BitmapData Data;
        }

        private const int WarnThrottleMs = 5000;

        private static readonly MethodInfo MethodLockBits =
            AccessTools.Method(typeof(Bitmap), nameof(Bitmap.LockBits), new[] { typeof(Rectangle), typeof(ImageLockMode), typeof(PixelFormat) });

        private static readonly MethodInfo MethodUnlockBits =
            AccessTools.Method(typeof(Bitmap), nameof(Bitmap.UnlockBits), new[] { typeof(BitmapData) });

        private static readonly MethodInfo HelperTrackedLockBits =
            AccessTools.Method(typeof(ScopedBitmapLockTracker), nameof(TrackedLockBits));

        private static readonly MethodInfo HelperTrackedUnlockBits =
            AccessTools.Method(typeof(ScopedBitmapLockTracker), nameof(TrackedUnlockBits));

        [ThreadStatic]
        private static int _scopeDepth;

        [ThreadStatic]
        private static List<LockScopeEntry> _activeLocks;

        [ThreadStatic]
        private static Exception _lastLockBitsFailure;

        private static int _lastWarnTickMs;

        public static MiniMapLockScopeState EnterScope(bool acquireSyncDrawing)
        {
            bool syncTaken = false;
            if (acquireSyncDrawing && DXGame.SyncDrawing != null)
            {
                Monitor.Enter(DXGame.SyncDrawing, ref syncTaken);
            }

            int prevDepth = _scopeDepth;
            _scopeDepth = prevDepth + 1;
            return new MiniMapLockScopeState
            {
                PrevDepth = prevDepth,
                SyncDrawingTaken = syncTaken
            };
        }

        public static Exception ExitScopeAndReleaseLeaks(
            MiniMapLockScopeState state,
            Exception thrownException,
            bool swallowLockBitsFailure,
            string contextTag)
        {
            int leavingDepth = _scopeDepth;
            _scopeDepth = state.PrevDepth;

            Exception lastLockErr = _lastLockBitsFailure;
            bool isLockFailure = thrownException != null && ReferenceEquals(thrownException, lastLockErr);
            if (state.PrevDepth <= 0 || !swallowLockBitsFailure || isLockFailure || thrownException == null)
            {
                _lastLockBitsFailure = null;
            }

            try
            {
                var list = _activeLocks;
                if (list != null)
                {
                    for (int i = list.Count - 1; i >= 0; i--)
                    {
                        if (list[i].Depth >= leavingDepth)
                        {
                            LockScopeEntry entry = list[i];
                            list.RemoveAt(i);
                            try
                            {
                                entry.Bitmap?.UnlockBits(entry.Data);
                                LogThrottledWarn(
                                    $"[{contextTag}] Unlocked leaked Bitmap ({entry.Bitmap?.Width}x{entry.Bitmap?.Height}) after " +
                                    $"{thrownException?.GetType().Name ?? "exit"}: {thrownException?.Message}");
                            }
                            catch
                            {
                                // Ignore secondary GDI+ unlock failures during unwind.
                            }
                        }
                    }
                }
            }
            finally
            {
                if (state.SyncDrawingTaken && DXGame.SyncDrawing != null)
                {
                    Monitor.Exit(DXGame.SyncDrawing);
                }
            }

            if (swallowLockBitsFailure && isLockFailure)
            {
                LogThrottledWarn(
                    $"[{contextTag}] Suppressed GDI+ Bitmap.LockBits failure during minimap layer update: " +
                    $"{thrownException.GetType().Name}: {thrownException.Message}");
                return null;
            }

            return thrownException;
        }

        public static BitmapData TrackedLockBits(Bitmap bitmap, Rectangle rect, ImageLockMode flags, PixelFormat format)
        {
            if (bitmap == null)
            {
                var nullEx = new InvalidOperationException("Bitmap instance was null during LockBits.");
                _lastLockBitsFailure = nullEx;
                throw nullEx;
            }

            try
            {
                BitmapData data = bitmap.LockBits(rect, flags, format);
                if (data != null && _scopeDepth > 0)
                {
                    var list = _activeLocks ?? (_activeLocks = new List<LockScopeEntry>(4));
                    list.Add(new LockScopeEntry
                    {
                        Depth = _scopeDepth,
                        Bitmap = bitmap,
                        Data = data
                    });
                }
                return data;
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is ArgumentException || ex is ExternalException)
            {
                _lastLockBitsFailure = ex;
                throw;
            }
        }

        public static void TrackedUnlockBits(Bitmap bitmap, BitmapData data)
        {
            try
            {
                bitmap.UnlockBits(data);
            }
            finally
            {
                var list = _activeLocks;
                if (list != null)
                {
                    for (int i = list.Count - 1; i >= 0; i--)
                    {
                        if (ReferenceEquals(list[i].Bitmap, bitmap) && ReferenceEquals(list[i].Data, data))
                        {
                            list.RemoveAt(i);
                            break;
                        }
                    }
                }
            }
        }

        public static bool MethodCallsBitmapLockBits(MethodBase method)
        {
            if (method == null || MethodLockBits == null)
                return false;

            try
            {
                foreach (CodeInstruction inst in PatchProcessor.GetOriginalInstructions(method))
                {
                    if ((inst.opcode == OpCodes.Call || inst.opcode == OpCodes.Callvirt)
                        && inst.operand is MethodBase called
                        && Equals(called, MethodLockBits))
                    {
                        return true;
                    }
                }
            }
            catch
            {
                return false;
            }

            return false;
        }

        public static IEnumerable<CodeInstruction> RewriteBitmapLockInstructions(IEnumerable<CodeInstruction> instructions)
        {
            foreach (CodeInstruction inst in instructions)
            {
                if ((inst.opcode == OpCodes.Call || inst.opcode == OpCodes.Callvirt)
                    && MethodLockBits != null
                    && HelperTrackedLockBits != null
                    && Equals(inst.operand, MethodLockBits))
                {
                    yield return new CodeInstruction(OpCodes.Call, HelperTrackedLockBits)
                    {
                        labels = inst.labels,
                        blocks = inst.blocks
                    };
                }
                else if ((inst.opcode == OpCodes.Call || inst.opcode == OpCodes.Callvirt)
                    && MethodUnlockBits != null
                    && HelperTrackedUnlockBits != null
                    && Equals(inst.operand, MethodUnlockBits))
                {
                    yield return new CodeInstruction(OpCodes.Call, HelperTrackedUnlockBits)
                    {
                        labels = inst.labels,
                        blocks = inst.blocks
                    };
                }
                else
                {
                    yield return inst;
                }
            }
        }

        private static void LogThrottledWarn(string message)
        {
            int now = Environment.TickCount;
            int prev = Volatile.Read(ref _lastWarnTickMs);
            if (prev == 0 || unchecked((uint)(now - prev)) >= WarnThrottleMs)
            {
                if (Interlocked.CompareExchange(ref _lastWarnTickMs, now == 0 ? 1 : now, prev) == prev)
                {
                    ModLogger.Warn(message);
                }
            }
        }
    }

    /// <summary>
    /// Serializes DXRender_SlimDX.LoadImage on DXGame.SyncDrawing even if called directly outside
    /// DXImage.LoadTextureInGPU, protecting shared _TempSize/_TempRect fields and _D3DDevice uploads.
    /// </summary>
    [HarmonyPatch(typeof(DXRender_SlimDX), nameof(DXRender_SlimDX.LoadImage), new[] { typeof(DXImage) })]
    public static class DxRenderLoadImageSyncGuardPatch
    {
        [HarmonyPrefix]
        public static void Prefix(out bool __state)
        {
            __state = false;
            if (DXGame.SyncDrawing != null)
            {
                Monitor.Enter(DXGame.SyncDrawing, ref __state);
            }
        }

        [HarmonyFinalizer]
        public static Exception Finalizer(Exception __exception, bool __state)
        {
            if (__state && DXGame.SyncDrawing != null)
            {
                Monitor.Exit(DXGame.SyncDrawing);
            }
            return __exception;
        }
    }

    /// <summary>
    /// Guarantees Bitmap.UnlockBits runs on any exception during DXRender_SlimDX GPU texture uploads.
    /// In vanilla, LoadImage swallows all exceptions after TexturaFromImage/TexturaDeBitmap* throws
    /// inside Texture creation/LockRectangle, permanently leaving ImageLayerEnergy's Bitmap locked.
    /// </summary>
    [HarmonyPatch]
    public static class DxRenderTextureUploadBitmapLockGuardPatch
    {
        [HarmonyTargetMethods]
        public static IEnumerable<MethodBase> TargetMethods()
        {
            var renderType = typeof(DXRender_SlimDX);
            string[] methodNames =
            {
                nameof(DXRender_SlimDX.TexturaFromImage),
                nameof(DXRender_SlimDX.TexturaDeBitmapARGB4),
                nameof(DXRender_SlimDX.TexturaDeBitmap8BitsAlpha),
                nameof(DXRender_SlimDX.TexturaDeBitmapA4L4),
                nameof(DXRender_SlimDX.TexturaDeBitmapA4L4Old)
            };

            foreach (string name in methodNames)
            {
                MethodInfo method = AccessTools.Method(renderType, name, new[] { typeof(DXImage) });
                if (method != null)
                    yield return method;
                else
                    ModLogger.Warn($"[DxRenderBitmapGuard] Could not find DXRender_SlimDX.{name}(DXImage)");
            }
        }

        [HarmonyPrefix]
        public static void Prefix(out MiniMapLockScopeState __state)
        {
            __state = ScopedBitmapLockTracker.EnterScope(acquireSyncDrawing: false);
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions)
        {
            return ScopedBitmapLockTracker.RewriteBitmapLockInstructions(instructions);
        }

        [HarmonyFinalizer]
        public static Exception Finalizer(Exception __exception, MiniMapLockScopeState __state)
        {
            return ScopedBitmapLockTracker.ExitScopeAndReleaseLeaks(
                __state,
                __exception,
                swallowLockBitsFailure: false,
                contextTag: "DxRenderBitmapGuard");
        }
    }

    /// <summary>
    /// Synchronizes ZX.GUI.OMiniMap layer updaters (Entities, Shadow, Energy, Fog) with
    /// DXGame.SyncDrawing so they cannot race MaskImage GPU uploads during RenderRootChildren,
    /// guarantees UnlockBits cleanup via Finalizer, and gracefully skips transient LockBits
    /// failures across all four layers (matching vanilla's Entities layer catch guard).
    /// </summary>
    [HarmonyPatch]
    public static class OMiniMapLayerBitmapGuardPatch
    {
        [HarmonyTargetMethods]
        public static IEnumerable<MethodBase> TargetMethods()
        {
            Type miniMapType = GameBridge.GameAssembly?.GetType("ZX.GUI.OMiniMap");
            if (miniMapType == null)
                yield break;

            foreach (MethodInfo method in miniMapType.GetMethods(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (method.ReturnType != typeof(void) || method.GetParameters().Length != 0)
                    continue;

                if (ScopedBitmapLockTracker.MethodCallsBitmapLockBits(method))
                    yield return method;
            }
        }

        [HarmonyPrefix]
        public static void Prefix(out MiniMapLockScopeState __state)
        {
            __state = ScopedBitmapLockTracker.EnterScope(acquireSyncDrawing: true);
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions)
        {
            return ScopedBitmapLockTracker.RewriteBitmapLockInstructions(instructions);
        }

        [HarmonyFinalizer]
        public static Exception Finalizer(Exception __exception, MiniMapLockScopeState __state)
        {
            return ScopedBitmapLockTracker.ExitScopeAndReleaseLeaks(
                __state,
                __exception,
                swallowLockBitsFailure: true,
                contextTag: "OMiniMapBitmapGuard");
        }
    }

    /// <summary>
    /// Thread-safe deduplicated queue of DXImage GPU operations invoked from background threads
    /// (e.g., RenderRootChildren TPL workers updating OMiniMap layers, calling LoadObjectImages,
    /// or ~DXImage() running on the GC finalizer thread). SlimDX Direct3D9 devices created without
    /// CreateFlags.Multithreaded can deadlock or crash on off-thread GPU resource destroy/create calls;
    /// deferring them until main-thread DXScene.RenderObject(RootObject) Postfix (or DXImage.ClearGPU()
    /// Prefix) keeps all D3D9 resource operations on the device-owning main thread.
    /// </summary>
    public static class MiniMapTextureReloadQueue
    {
        private struct PendingEntry
        {
            public DXImage Image;
            public bool NeedsReload;
        }

        private static readonly object _queueLock = new object();
        private static readonly object _gpuTexExchangeLock = new object();
        private static readonly List<PendingEntry> _pending = new List<PendingEntry>(8);
        private static readonly ConcurrentQueue<object> _pendingDisposes = new ConcurrentQueue<object>();
        private static readonly FieldInfo FieldRemoveFromInstances =
            AccessTools.Field(typeof(DXImage), "_RemoveFromInstances");
        private static readonly FieldInfo FieldBackingBitmap =
            AccessTools.Field(typeof(DXImage), "_Bitmap");
        private static int _hasPending;
        private static int _hasPendingDisposes;
        private static int _totalDeferredCount;
        private static int _totalFlushedCount;
        private static int _totalDeferredDisposeCount;
        private static int _totalFlushedDisposeCount;
        private static long _lastErrorLogTs;

        [ThreadStatic]
        private static bool _inFlushOnCurrentThread;

        public static int PendingCount
        {
            get
            {
                lock (_queueLock)
                    return _pending.Count;
            }
        }

        public static int PendingDisposeCount => _pendingDisposes.Count;
        public static int TotalDeferredCount => System.Threading.Volatile.Read(ref _totalDeferredCount);
        public static int TotalFlushedCount => System.Threading.Volatile.Read(ref _totalFlushedCount);
        public static int TotalDeferredDisposeCount => System.Threading.Volatile.Read(ref _totalDeferredDisposeCount);
        public static int TotalFlushedDisposeCount => System.Threading.Volatile.Read(ref _totalFlushedDisposeCount);
        internal static bool IsFlushingOnCurrentThread => _inFlushOnCurrentThread;

        public static bool ShouldDeferCurrentThread(int mainThreadId, int currentThreadId, DXGame game)
        {
            return !_inFlushOnCurrentThread
                && mainThreadId != 0
                && currentThreadId != mainThreadId
                && game != null
                && !game.Disposing;
        }

        public static void Enqueue(DXImage image)
        {
            EnqueueInternal(image, needsReload: true);
        }

        public static void EnqueueLoad(DXImage image)
        {
            EnqueueInternal(image, needsReload: false);
        }

        private static void EnqueueInternal(DXImage image, bool needsReload)
        {
            if (image == null)
                return;

            lock (_queueLock)
            {
                for (int i = 0; i < _pending.Count; i++)
                {
                    if (ReferenceEquals(_pending[i].Image, image))
                    {
                        // Never downgrade a queued ReLoadInGPU() back to a plain LoadInGPU().
                        if (needsReload && !_pending[i].NeedsReload)
                        {
                            PendingEntry upgraded = _pending[i];
                            upgraded.NeedsReload = true;
                            _pending[i] = upgraded;
                        }
                        return;
                    }
                }

                _pending.Add(new PendingEntry { Image = image, NeedsReload = needsReload });
                System.Threading.Volatile.Write(ref _hasPending, 1);
                Interlocked.Increment(ref _totalDeferredCount);
            }
        }

        public static object DetachGpuTextureForDeferredDispose(DXImage image)
        {
            if (image == null)
                return null;

            lock (_gpuTexExchangeLock)
            {
                object gpuTexture = image.GPUTexture;
                if (gpuTexture == null)
                    return null;
                image.GPUTexture = null;
                return gpuTexture;
            }
        }

        public static void EnqueueDispose(object gpuTexture)
        {
            if (gpuTexture == null)
                return;

            _pendingDisposes.Enqueue(gpuTexture);
            System.Threading.Volatile.Write(ref _hasPendingDisposes, 1);
            Interlocked.Increment(ref _totalDeferredDisposeCount);
        }

        public static bool TryDeferOffThreadUnload(DXImage image, bool unloadBitmapIfConfigured = true)
        {
            if (image == null || !image.InGPU)
                return false;

            if (!ShouldDeferCurrentThread(
                    Determinism.LockstepClock.MainThreadId,
                    Thread.CurrentThread.ManagedThreadId,
                    DXGame.Current))
            {
                return false;
            }

            object detachedTex = DetachGpuTextureForDeferredDispose(image);
            if (detachedTex != null)
                EnqueueDispose(detachedTex);

            if (unloadBitmapIfConfigured
                && image.HasBitmap
                && image.InMemory
                && image.BitmapLife == DXImage.TBitmapLife.DisposeWhenUnloadFromGPU)
            {
                image.UnloadBitmap();
            }

            return true;
        }

        internal static bool IsSameBackingBitmap(DXImage image, Bitmap candidate)
        {
            if (image == null || candidate == null || FieldBackingBitmap == null)
                return false;
            try
            {
                return ReferenceEquals(FieldBackingBitmap.GetValue(image), candidate);
            }
            catch
            {
                return false;
            }
        }

        public static int FlushPendingDisposesOnMainThread(Action<object> unloadAction = null)
        {
            if (System.Threading.Volatile.Read(ref _hasPendingDisposes) == 0)
                return 0;

            int flushed = 0;
            while (_pendingDisposes.TryDequeue(out object tex))
            {
                if (tex == null)
                    continue;

                try
                {
                    if (unloadAction != null)
                    {
                        unloadAction(tex);
                    }
                    else
                    {
                        var renderer = DXPlatform.Current?.GetRenderer();
                        if (renderer != null)
                        {
                            if (DXGame.SyncDrawing != null)
                            {
                                lock (DXGame.SyncDrawing)
                                {
                                    renderer.UnloadImage(tex);
                                }
                            }
                            else
                            {
                                renderer.UnloadImage(tex);
                            }
                        }
                    }

                    flushed++;
                    Interlocked.Increment(ref _totalFlushedDisposeCount);
                }
                catch (Exception ex)
                {
                    LogThrottledFlushError("Deferred UnloadImage", ex);
                }
            }

            if (_pendingDisposes.IsEmpty)
            {
                System.Threading.Volatile.Write(ref _hasPendingDisposes, 0);
                // Guard against a concurrent enqueue racing between TryDequeue returning false and Write(0).
                if (!_pendingDisposes.IsEmpty)
                    System.Threading.Volatile.Write(ref _hasPendingDisposes, 1);
            }

            return flushed;
        }

        public static int FlushPendingOnMainThread(Action<DXImage> reloadAction = null)
        {
            return FlushPendingOnMainThread(reloadAction, null);
        }

        public static int FlushPendingOnMainThread(Action<DXImage> reloadAction, Action<object> unloadAction)
        {
            // Release detached GPU textures first so VRAM is reclaimed before uploading new/reloaded ones.
            FlushPendingDisposesOnMainThread(unloadAction);

            if (System.Threading.Volatile.Read(ref _hasPending) == 0)
                return 0;

            PendingEntry[] batch;
            lock (_queueLock)
            {
                if (_pending.Count == 0)
                {
                    System.Threading.Volatile.Write(ref _hasPending, 0);
                    return 0;
                }

                batch = _pending.ToArray();
                _pending.Clear();
                System.Threading.Volatile.Write(ref _hasPending, 0);
            }

            int flushed = 0;
            bool prevInFlush = _inFlushOnCurrentThread;
            _inFlushOnCurrentThread = true;
            try
            {
                for (int i = 0; i < batch.Length; i++)
                {
                    PendingEntry entry = batch[i];
                    DXImage img = entry.Image;
                    if (img == null || IsImageDisposed(img))
                        continue;

                    try
                    {
                        if (reloadAction != null)
                            reloadAction(img);
                        else if (entry.NeedsReload)
                            img.ReLoadInGPU();
                        else if (!img.InGPU)
                            img.LoadInGPU();

                        flushed++;
                        Interlocked.Increment(ref _totalFlushedCount);
                    }
                    catch (Exception ex)
                    {
                        LogThrottledFlushError(entry.NeedsReload ? "Deferred ReLoadInGPU" : "Deferred LoadInGPU", ex);
                    }
                }
            }
            finally
            {
                _inFlushOnCurrentThread = prevInFlush;
            }

            return flushed;
        }

        public static void Clear()
        {
            // Only clear pending load/reload image references; intentionally retain detached GPU textures
            // in _pendingDisposes so they are released on the main thread rather than leaking back to the GC finalizer.
            lock (_queueLock)
            {
                _pending.Clear();
                System.Threading.Volatile.Write(ref _hasPending, 0);
            }
        }

        internal static void ResetCountersForTests()
        {
            Clear();
            while (_pendingDisposes.TryDequeue(out _)) { }
            System.Threading.Volatile.Write(ref _hasPendingDisposes, 0);
            Interlocked.Exchange(ref _totalDeferredCount, 0);
            Interlocked.Exchange(ref _totalFlushedCount, 0);
            Interlocked.Exchange(ref _totalDeferredDisposeCount, 0);
            Interlocked.Exchange(ref _totalFlushedDisposeCount, 0);
            Interlocked.Exchange(ref _lastErrorLogTs, 0);
        }

        private static bool IsImageDisposed(DXImage img)
        {
            if (FieldRemoveFromInstances == null)
                return false;
            try
            {
                return (bool)FieldRemoveFromInstances.GetValue(img);
            }
            catch
            {
                return false;
            }
        }

        private static void LogThrottledFlushError(string phase, Exception ex)
        {
            ModLogger.WarnThrottled(
                ref _lastErrorLogTs,
                5000.0,
                $"[MiniMapTextureReloadQueue] {phase} failed on main thread: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Redirects off-thread DXImage.ReLoadInGPU() calls (such as OMiniMap updates on TPL workers
    /// during DXScene.RenderObject) onto MiniMapTextureReloadQueue so D3D9 texture unload/load
    /// only executes on the device-owning main thread before DrawScene.
    /// </summary>
    [HarmonyPatch]
    public static class DxImageReLoadInGpuDeferPatch
    {
        public static MethodBase TargetMethod()
        {
            return AccessTools.Method(typeof(DXImage), nameof(DXImage.ReLoadInGPU), Type.EmptyTypes);
        }

        [HarmonyPrefix]
        public static bool Prefix(DXImage __instance)
        {
            if (__instance == null)
                return true;

            if (!MiniMapTextureReloadQueue.ShouldDeferCurrentThread(
                    Determinism.LockstepClock.MainThreadId,
                    Thread.CurrentThread.ManagedThreadId,
                    DXGame.Current))
            {
                return true;
            }

            MiniMapTextureReloadQueue.Enqueue(__instance);
            return false;
        }
    }

    /// <summary>
    /// Redirects off-thread DXImage.LoadInGPU() calls when !InGPU (e.g., DXScene.LoadObjectImages
    /// on RenderRootChildren workers after ClearGPU()/device reset) onto MiniMapTextureReloadQueue
    /// so D3D9 texture creation executes on the device-owning main thread before DrawScene.
    /// </summary>
    [HarmonyPatch]
    public static class DxImageLoadInGpuDeferPatch
    {
        public static MethodBase TargetMethod()
        {
            return AccessTools.Method(typeof(DXImage), nameof(DXImage.LoadInGPU), Type.EmptyTypes);
        }

        [HarmonyPrefix]
        public static bool Prefix(DXImage __instance)
        {
            if (__instance == null || __instance.InGPU)
                return true;

            if (!MiniMapTextureReloadQueue.ShouldDeferCurrentThread(
                    Determinism.LockstepClock.MainThreadId,
                    Thread.CurrentThread.ManagedThreadId,
                    DXGame.Current))
            {
                return true;
            }

            var scene = DXScene.Current;
            if (scene != null)
                __instance.LastTimeAccess = scene.VirtualTimeInt;
            __instance.IsUsedInGPU = true;
            if (__instance is DXImageNativeTexture nativeTex)
            {
                // DXImage.LoadTextureInGPU() acquires lock(DXGame.SyncDrawing) before checking
                // `this is DXImageNativeTexture`; bind NativeData directly without entering
                // DXGame.SyncDrawing off-thread (or defer if NativeData is not ready yet).
                object nativeData = nativeTex.NativeData;
                if (nativeData != null)
                {
                    __instance.GPUTexture = nativeData;
                    return false;
                }
            }
            MiniMapTextureReloadQueue.EnqueueLoad(__instance);
            return false;
        }
    }

    /// <summary>
    /// Detaches GPUTexture on off-thread DXImage.Dispose() calls (especially ~DXImage() on the GC
    /// finalizer thread) and queues the raw texture handle for release on the main thread, avoiding
    /// finalizer vs DXGame.SyncDrawing deadlocks and off-thread D3D9 Texture.Dispose() calls.
    /// Hooked on Dispose() rather than UnloadFromGPU() because UnloadFromGPU() contains a nested
    /// C# exception filter (catch when) that MonoMod ILGenerator cannot rewrite.
    /// </summary>
    [HarmonyPatch]
    public static class DxImageDisposeUnloadDeferPatch
    {
        public static MethodBase TargetMethod()
        {
            return AccessTools.Method(typeof(DXImage), nameof(DXImage.Dispose), Type.EmptyTypes);
        }

        [HarmonyPrefix]
        public static bool Prefix(DXImage __instance)
        {
            MiniMapTextureReloadQueue.TryDeferOffThreadUnload(__instance);
            return true;
        }
    }

    /// <summary>
    /// Detaches the old GPUTexture on off-thread DXImage.SetBitmap(Bitmap) calls so the body skips
    /// UnloadFromGPU() (which cannot be patched directly due to its catch-when exception filter),
    /// then queues a main-thread LoadInGPU() in Postfix to preserve SetBitmap's reload behavior.
    /// </summary>
    [HarmonyPatch]
    public static class DxImageSetBitmapUnloadDeferPatch
    {
        public static MethodBase TargetMethod()
        {
            return AccessTools.Method(typeof(DXImage), nameof(DXImage.SetBitmap), new[] { typeof(Bitmap) });
        }

        [HarmonyPrefix]
        public static bool Prefix(DXImage __instance, Bitmap __0, out bool __state)
        {
            __state = false;
            if (__instance == null || !__instance.HasBitmap || !__instance.InGPU)
                return true;

            bool unloadOldBitmap = !MiniMapTextureReloadQueue.IsSameBackingBitmap(__instance, __0);
            __state = MiniMapTextureReloadQueue.TryDeferOffThreadUnload(__instance, unloadOldBitmap);
            return true;
        }

        [HarmonyPostfix]
        public static void Postfix(DXImage __instance, bool __state)
        {
            if (!__state || __instance == null || __instance.InGPU)
                return;

            var scene = DXScene.Current;
            if (scene != null)
                __instance.LastTimeAccess = scene.VirtualTimeInt;
            __instance.IsUsedInGPU = true;
            MiniMapTextureReloadQueue.EnqueueLoad(__instance);
        }
    }

    /// <summary>
    /// Flushes deferred GPU texture disposals on the main thread before DXImage.ClearGPU() runs
    /// (before entering DXImage.Sync), ensuring no detached Pool.Default textures remain alive
    /// across D3D9 device reset.
    /// </summary>
    [HarmonyPatch]
    public static class DxImageClearGpuFlushPatch
    {
        public static MethodBase TargetMethod()
        {
            return AccessTools.Method(typeof(DXImage), nameof(DXImage.ClearGPU), Type.EmptyTypes);
        }

        [HarmonyPrefix]
        public static void Prefix()
        {
            int mainId = Determinism.LockstepClock.MainThreadId;
            bool onMainThread = mainId != 0
                ? Thread.CurrentThread.ManagedThreadId == mainId
                : (DXGame.Current == null || DXGame.Current.IsDrawingThread);
            if (onMainThread)
                MiniMapTextureReloadQueue.FlushPendingDisposesOnMainThread();
        }
    }

    /// <summary>
    /// Drains any deferred DXImage GPU texture disposals and loads/reloads on the main thread right
    /// when DXScene.RenderObject(RootObject) finishes (after all RenderRootChildren workers have
    /// joined and right before DXScene.DrawScene() draws the current frame).
    /// Hooked on RenderObject instead of DrawScene because DrawScene contains C# exception
    /// filters that MonoMod cannot rewrite.
    /// </summary>
    [HarmonyPatch]
    public static class DxSceneRenderObjectGpuFlushPatch
    {
        public static MethodBase TargetMethod()
        {
            return AccessTools.Method(typeof(DXScene), "RenderObject", new[] { typeof(DXObject) });
        }

        [HarmonyPostfix]
        public static void Postfix(DXScene __instance, DXObject __0)
        {
            if (__instance == null || __0 == null || !ReferenceEquals(__0, __instance.RootObject))
                return;

            int mainId = Determinism.LockstepClock.MainThreadId;
            bool onMainThread = mainId != 0
                ? Thread.CurrentThread.ManagedThreadId == mainId
                : (DXGame.Current == null || DXGame.Current.IsDrawingThread);
            if (onMainThread)
                MiniMapTextureReloadQueue.FlushPendingOnMainThread();
        }
    }
}
