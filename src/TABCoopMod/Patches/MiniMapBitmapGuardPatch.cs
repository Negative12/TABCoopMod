using System;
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
}
