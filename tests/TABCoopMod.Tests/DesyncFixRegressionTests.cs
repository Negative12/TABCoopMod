using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
using DXPlatform_Desktop;
using DXVision;
using HarmonyLib;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Patches;
using TABCoopMod.Sync;
using Xunit;

namespace TABCoopMod.Tests
{
    public sealed class DesyncFixRegressionTests
    {
        private sealed class DummyDXGame : DXGame
        {
            protected override void OnLoad() { }
        }

        [Fact]
        public void NonDrawingLogicContext_ClearsAndRestoresIDThreadDrawingAcrossNestedScopes()
        {
            DXGame prevGame = DXGame.Current;
            int prevIdThreadDrawing = DXGame.IDThreadDrawing;
            var dummyGame = (DXGame)FormatterServices.GetUninitializedObject(typeof(DummyDXGame));
            int currentTid = Thread.CurrentThread.ManagedThreadId;

            PropertyInfo propIdThreadDrawing = AccessTools.Property(typeof(DXGame), "IDThreadDrawing");
            Assert.NotNull(propIdThreadDrawing);
            MethodInfo setterIdThreadDrawing = propIdThreadDrawing.GetSetMethod(true);
            Assert.NotNull(setterIdThreadDrawing);

            DeterministicSandboxPatches.ResetNonDrawingLogicContext();
            DXGame.Current = dummyGame;
            try
            {
                setterIdThreadDrawing.Invoke(null, new object[] { currentTid });
                Assert.True(dummyGame.IsDrawingThread);
                Assert.Equal(currentTid, DXGame.IDThreadDrawing);

                // First enter: simulates main-thread sync UpdateIA+UpdatePhysics entering non-drawing context.
                DeterministicSandboxPatches.EnterNonDrawingLogicContext();
                Assert.Equal(0, DXGame.IDThreadDrawing);
                Assert.False(dummyGame.IsDrawingThread);

                // Nested enter: simulates catch-up/physics reentrancy without losing original TID.
                DeterministicSandboxPatches.EnterNonDrawingLogicContext();
                Assert.Equal(0, DXGame.IDThreadDrawing);
                Assert.False(dummyGame.IsDrawingThread);

                // Exiting inner scope keeps IDThreadDrawing cleared.
                DeterministicSandboxPatches.ExitNonDrawingLogicContext();
                Assert.Equal(0, DXGame.IDThreadDrawing);

                // Exiting outer scope restores exact original drawing TID.
                DeterministicSandboxPatches.ExitNonDrawingLogicContext();
                Assert.Equal(currentTid, DXGame.IDThreadDrawing);
                Assert.True(dummyGame.IsDrawingThread);

                // Unbalanced exit must be a safe no-op and never corrupt IDThreadDrawing.
                DeterministicSandboxPatches.ExitNonDrawingLogicContext();
                Assert.Equal(currentTid, DXGame.IDThreadDrawing);
            }
            finally
            {
                DeterministicSandboxPatches.ResetNonDrawingLogicContext();
                setterIdThreadDrawing.Invoke(null, new object[] { prevIdThreadDrawing });
                DXGame.Current = prevGame;
            }
        }

        [Fact]
        public void GatePhysicsRebuildTargets_ResolveCleanly_AndPatchGuardsDisposedOrInactiveState()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            bool resolved = GameBridge.ResolveGatePhysicsRebuildTargets(
                out MethodInfo rebuildPhysicsMethod,
                out FieldInfo pillarAField,
                out FieldInfo pillarBField,
                out MethodInfo isRotatedGetter);

            Assert.True(resolved, "Failed to resolve Gate physics rebuild targets from Gate.set_IsRotated.");
            Assert.NotNull(rebuildPhysicsMethod);
            Assert.NotNull(pillarAField);
            Assert.NotNull(pillarBField);
            Assert.NotNull(isRotatedGetter);
            Assert.NotEqual(pillarAField, pillarBField);
            Assert.Equal("get_IsRotated", isRotatedGetter.Name);
            Assert.Same(rebuildPhysicsMethod, GatePhysicsRebuildIsolationPatch.TargetMethod());

            LockstepClock.DisableDeterministicSandbox();
            try
            {
                // Outside deterministic co-op mode, prefix passes straight through even with null instance.
                Assert.True(GatePhysicsRebuildIsolationPatch.Prefix(null));

                LockstepClock.EnableDeterministicSandbox(20261213);
                Type gateType = rebuildPhysicsMethod.DeclaringType;
                Assert.NotNull(gateType);
                Assert.Equal("ZX.Entities.Gate", gateType.FullName);

                Type concreteGateType = null;
                foreach (Type candidate in AccessTools.GetTypesFromAssembly(gateType.Assembly))
                {
                    if (candidate != null && !candidate.IsAbstract && gateType.IsAssignableFrom(candidate))
                    {
                        concreteGateType = candidate;
                        break;
                    }
                }
                Assert.NotNull(concreteGateType);

                var unattachedGate = (DXEntity)FormatterServices.GetUninitializedObject(concreteGateType);
                // Gate without Scene or after Dispose must safely skip redundant rebuilds.
                Assert.False(GatePhysicsRebuildIsolationPatch.Prefix(unattachedGate));
            }
            finally
            {
                LockstepClock.DisableDeterministicSandbox();
            }
        }

        [Fact]
        public void ShowFallbackGameEnd_AndCampaignFinalizer_BehaveSafelyWhenInactiveOrNoLevelLoaded()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            // When no level is loaded, fallback end screen trigger & Archon recalc must return safely without throwing.
            Assert.False(GameBridge.ShowFallbackGameEnd(true));

            LockstepClock.EnableDeterministicSandbox(20261213);
            try
            {
                GameBridge.CallLevelStateRecalculate();
            }
            finally
            {
                LockstepClock.DisableDeterministicSandbox();
            }

            // Outside active co-op session, ShowCampaignEndSyncPatch.Finalizer must propagate the original exception.
            Assert.False(CoopSessionManager.IsSessionActive);
            MethodBase target = ShowCampaignEndSyncPatch.TargetMethod();
            Assert.NotNull(target);

            var sampleEx = new InvalidOperationException("campaign state unavailable");
            Exception returned = ShowCampaignEndSyncPatch.Finalizer(sampleEx, false);
            Assert.Same(sampleEx, returned);
            Assert.Null(ShowCampaignEndSyncPatch.Finalizer(null, true));
        }

        private sealed class FakeMiniMapAndUploader
        {
            public bool ReachedAfterLockBits;
            public bool ThrowInsideUpload;
            public bool ThrowUnrelatedAfterLock;

            public void SimulatedGpuUpload(Bitmap bmp)
            {
                BitmapData data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                if (ThrowInsideUpload)
                    throw new InvalidOperationException("simulated D3D texture failure");
                bmp.UnlockBits(data);
            }

            public void SimulatedMiniMapLayerUpdate(Bitmap bmp)
            {
                Assert.True(Monitor.IsEntered(DXGame.SyncDrawing));
                BitmapData data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                ReachedAfterLockBits = true;
                if (ThrowUnrelatedAfterLock)
                    throw new InvalidOperationException("unrelated non-lock exception");
                bmp.UnlockBits(data);
            }
        }

        [Fact]
        public void MiniMapBitmapGuard_ResolvesTargets_PreventsLockLeaks_AndSuppressesLockBitsFailure()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            // 1. Verify target discovery on both DXRender_SlimDX and obfuscated ZX.GUI.OMiniMap.
            List<MethodBase> renderTargets = DxRenderTextureUploadBitmapLockGuardPatch.TargetMethods().ToList();
            Assert.Equal(5, renderTargets.Count);
            Assert.All(renderTargets, m => Assert.Equal(typeof(DXRender_SlimDX), m.DeclaringType));

            List<MethodBase> miniMapTargets = OMiniMapLayerBitmapGuardPatch.TargetMethods().ToList();
            Assert.Equal(4, miniMapTargets.Count);
            Assert.All(miniMapTargets, m => Assert.Equal("ZX.GUI.OMiniMap", m.DeclaringType?.FullName));

            // 2. Patch synthetic methods with the exact Prefix + Transpiler + Finalizer hooks to test runtime IL behavior.
            var harmony = new Harmony("tabcoop.tests.minimapbitmapguard");
            MethodInfo mUpload = AccessTools.Method(typeof(FakeMiniMapAndUploader), nameof(FakeMiniMapAndUploader.SimulatedGpuUpload));
            MethodInfo mLayer = AccessTools.Method(typeof(FakeMiniMapAndUploader), nameof(FakeMiniMapAndUploader.SimulatedMiniMapLayerUpdate));
            Assert.NotNull(mUpload);
            Assert.NotNull(mLayer);

            try
            {
                harmony.Patch(
                    mUpload,
                    prefix: new HarmonyMethod(typeof(DxRenderTextureUploadBitmapLockGuardPatch), nameof(DxRenderTextureUploadBitmapLockGuardPatch.Prefix)),
                    transpiler: new HarmonyMethod(typeof(DxRenderTextureUploadBitmapLockGuardPatch), nameof(DxRenderTextureUploadBitmapLockGuardPatch.Transpile)),
                    finalizer: new HarmonyMethod(typeof(DxRenderTextureUploadBitmapLockGuardPatch), nameof(DxRenderTextureUploadBitmapLockGuardPatch.Finalizer)));

                harmony.Patch(
                    mLayer,
                    prefix: new HarmonyMethod(typeof(OMiniMapLayerBitmapGuardPatch), nameof(OMiniMapLayerBitmapGuardPatch.Prefix)),
                    transpiler: new HarmonyMethod(typeof(OMiniMapLayerBitmapGuardPatch), nameof(OMiniMapLayerBitmapGuardPatch.Transpile)),
                    finalizer: new HarmonyMethod(typeof(OMiniMapLayerBitmapGuardPatch), nameof(OMiniMapLayerBitmapGuardPatch.Finalizer)));

                using (var bmp = new Bitmap(16, 16, PixelFormat.Format32bppArgb))
                {
                    var sim = new FakeMiniMapAndUploader { ThrowInsideUpload = true };

                    // Simulated Texture failure inside GPU upload propagates cleanly to LoadImage's catch,
                    // while Finalizer guarantees Bitmap.UnlockBits already released the GDI+ lock.
                    var uploadEx = Assert.Throws<InvalidOperationException>(() => sim.SimulatedGpuUpload(bmp));
                    Assert.Equal("simulated D3D texture failure", uploadEx.Message);

                    // Next minimap layer update must succeed instead of hitting "Bitmap region is already locked".
                    sim.SimulatedMiniMapLayerUpdate(bmp);
                    Assert.True(sim.ReachedAfterLockBits);
                    Assert.False(Monitor.IsEntered(DXGame.SyncDrawing));

                    // If an external lock IS already active, OMiniMap layer update must skip gracefully without crashing.
                    sim.ReachedAfterLockBits = false;
                    BitmapData externalLock = bmp.LockBits(new Rectangle(0, 0, 16, 16), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                    try
                    {
                        sim.SimulatedMiniMapLayerUpdate(bmp);
                        Assert.False(sim.ReachedAfterLockBits);
                        Assert.False(Monitor.IsEntered(DXGame.SyncDrawing));
                    }
                    finally
                    {
                        bmp.UnlockBits(externalLock);
                    }

                    // An unrelated exception after LockBits must still unwind the Bitmap lock, release SyncDrawing,
                    // and propagate instead of being swallowed as a GDI+ LockBits failure.
                    sim.ReachedAfterLockBits = false;
                    sim.ThrowUnrelatedAfterLock = true;
                    var logicEx = Assert.Throws<InvalidOperationException>(() => sim.SimulatedMiniMapLayerUpdate(bmp));
                    Assert.Equal("unrelated non-lock exception", logicEx.Message);
                    Assert.True(sim.ReachedAfterLockBits);
                    Assert.False(Monitor.IsEntered(DXGame.SyncDrawing));

                    // Bitmap must remain unlocked after the unrelated failure.
                    sim.ThrowUnrelatedAfterLock = false;
                    sim.ReachedAfterLockBits = false;
                    sim.SimulatedMiniMapLayerUpdate(bmp);
                    Assert.True(sim.ReachedAfterLockBits);
                }
            }
            finally
            {
                harmony.UnpatchAll(harmony.Id);
            }
        }
    }
}
