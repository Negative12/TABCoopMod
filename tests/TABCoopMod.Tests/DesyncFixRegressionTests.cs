using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
using DXPlatform_Desktop;
using DXVision;
using HarmonyLib;
using TABCoopMod.Commands;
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

        private static DXEntity CreateSyntheticEntity(Type entityType, ulong id, Point cell)
        {
            var ent = (DXEntity)FormatterServices.GetUninitializedObject(entityType);
            ent.ID = id;
            FieldInfo fCell = AccessTools.Field(typeof(DXEntity), "_Cell");
            Assert.NotNull(fCell);
            fCell.SetValue(ent, cell);
            return ent;
        }

        private static void SetSyntheticInScene(DXEntity ent, bool inScene)
        {
            if (inScene)
            {
                var obj = (DXObject)FormatterServices.GetUninitializedObject(typeof(DXObject));
                var scene = (DXScene)FormatterServices.GetUninitializedObject(typeof(DXScene));
                FieldInfo fScene = AccessTools.Field(typeof(DXObject), "_Scene");
                Assert.NotNull(fScene);
                fScene.SetValue(obj, scene);
                ent.SceneObject = obj;
            }
            else
            {
                ent.SceneObject = null;
            }
        }

        private static void SetSyntheticDisposed(DXEntity ent, bool disposed)
        {
            MethodInfo setter = AccessTools.Property(typeof(DXEntity), "Disposed")?.GetSetMethod(true);
            Assert.NotNull(setter);
            setter.Invoke(ent, new object[] { disposed });
        }

        [Fact]
        public void GateVisualAndCWallRefreshGuards_AndSelectCcPatch_ResolveTargetsAndGuardLifecycle()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            MethodInfo gateVisualMethod = GameBridge.ResolveGateVisualUpdateMethod();
            Assert.NotNull(gateVisualMethod);
            Assert.Equal("ZX.Entities.Gate", gateVisualMethod.DeclaringType?.FullName);
            Assert.Equal(gateVisualMethod, GateVisualUpdateIsolationPatch.TargetMethod());

            MethodInfo cWallRefreshMethod = GameBridge.ResolveCWallRefreshVisualMethod();
            Assert.NotNull(cWallRefreshMethod);
            Assert.Equal("ZX.Components.CWall", cWallRefreshMethod.DeclaringType?.FullName);
            Assert.Equal(cWallRefreshMethod, CWallRefreshVisualGuardPatch.TargetMethod());

            MethodInfo selectCcMethod = GameBridge.ResolveLevelSysSelectCommandCenterMethod();
            Assert.NotNull(selectCcMethod);
            Assert.Equal(GameBridge.TypeZXSystemGameLevel, selectCcMethod.DeclaringType);
            Assert.Equal(selectCcMethod, Patch_LevelSys_SelectCommandCenter.TargetMethod());

            // Verify Gate visual guard skips null, out-of-scene, and disposed Gates while allowing live in-scene Gates.
            Type gateBase = GameBridge.GameAssembly.GetType("ZX.Entities.Gate");
            Type concreteGate = AccessTools.GetTypesFromAssembly(gateBase.Assembly)
                .First(t => t != null && !t.IsAbstract && gateBase.IsAssignableFrom(t));
            var gate = CreateSyntheticEntity(concreteGate, 5001UL, new Point(10, 10));

            Assert.False(GateVisualUpdateIsolationPatch.Prefix(null));
            Assert.False(GateVisualUpdateIsolationPatch.Prefix(gate)); // SceneObject == null => !InScene

            SetSyntheticInScene(gate, true);
            Assert.True(GateVisualUpdateIsolationPatch.Prefix(gate));

            SetSyntheticDisposed(gate, true);
            Assert.False(GateVisualUpdateIsolationPatch.Prefix(gate));

            // Verify CWall visual refresh guard skips null, detached, out-of-scene, and disposed Walls.
            Type cWallType = GameBridge.GameAssembly.GetType("ZX.Components.CWall");
            var cWall = (DXComponent)FormatterServices.GetUninitializedObject(cWallType);
            Assert.False(CWallRefreshVisualGuardPatch.Prefix(null));
            Assert.False(CWallRefreshVisualGuardPatch.Prefix(cWall)); // Entity == null

            var liveWall = CreateSyntheticEntity(concreteGate, 5002UL, new Point(12, 12));
            PropertyInfo pCompEntity = AccessTools.Property(typeof(DXComponent), "Entity");
            Assert.NotNull(pCompEntity);
            pCompEntity.SetValue(cWall, liveWall);
            Assert.False(CWallRefreshVisualGuardPatch.Prefix(cWall)); // !InScene

            SetSyntheticInScene(liveWall, true);
            Assert.True(CWallRefreshVisualGuardPatch.Prefix(cWall));

            SetSyntheticDisposed(liveWall, true);
            Assert.False(CWallRefreshVisualGuardPatch.Prefix(cWall));
        }

        [Fact]
        public void FlushStartFramePostMethods_DrainsDeepNestedOverwriteChainsBeyondThreeWaves()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            DXGame prevGame = DXGame.Current;
            bool prevDefer = DeterministicSandboxPatches.DeferPreTickPostMethods;
            Assert.False(DeterministicSandboxPatches.IsAsyncTickInFlight);
            var dummyGame = (DXGame)FormatterServices.GetUninitializedObject(typeof(DummyDXGame));

            FieldInfo fPostStart = AccessTools.Field(typeof(DXGame), "PostMethods_OnStartFrame");
            PropertyInfo pPostStart = AccessTools.Property(typeof(DXGame), "PostMethods_OnStartFrame");
            var postMgr = new DXPostMethodManager();
            if (fPostStart != null)
                fPostStart.SetValue(dummyGame, postMgr);
            else if (pPostStart != null && pPostStart.GetSetMethod(true) != null)
                pPostStart.GetSetMethod(true).Invoke(dummyGame, new object[] { postMgr });
            else
            {
                FieldInfo backing = AccessTools.Field(typeof(DXGame), "<PostMethods_OnStartFrame>k__BackingField");
                Assert.NotNull(backing);
                backing.SetValue(dummyGame, postMgr);
            }

            DXGame.Current = dummyGame;
            try
            {
                int executedWaves = 0;
                const int TotalWaves = 6; // Exceeds the old hardcoded 3-pass limit (e.g. 4-wall WatchTower / 5-wall overwrite chains).

                void ScheduleWave(int wave)
                {
                    DeterministicSandboxPatches.EnqueueDeferredAsyncPostMethod(
                        DeterministicSandboxPatches.DeferredPostQueueKind.StartFrame,
                        () =>
                        {
                            executedWaves++;
                            if (wave < TotalWaves)
                                ScheduleWave(wave + 1);
                        });
                }

                ScheduleWave(1);
                Assert.True(DeterministicSandboxPatches.HasDeferredStartFrameMethods());

                GameBridge.FlushStartFramePostMethods();

                Assert.Equal(TotalWaves, executedWaves);
                Assert.False(DeterministicSandboxPatches.HasDeferredStartFrameMethods());
            }
            finally
            {
                DeterministicSandboxPatches.DeferPreTickPostMethods = prevDefer;
                DXGame.Current = prevGame;
            }
        }

        [Fact]
        public void CommandCenterOwnership_NeverHijackedByCommandContext_AndSelfHealsUnownedAndDuplicate()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            byte prevCmdPlayer = CommandExecutor.ActiveCommandPlayerId;
            byte prevSpawnOwner = FactionSpawnContext.ActiveSpawningOwner;
            DXGame prevGame = DXGame.Current;

            const BindingFlags StaticAll = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            PropertyInfo pInit = typeof(FactionOwnershipTracker).GetProperty(nameof(FactionOwnershipTracker.IsInitialized), StaticAll);
            PropertyInfo pCount = typeof(FactionOwnershipTracker).GetProperty(nameof(FactionOwnershipTracker.ActivePlayerCount), StaticAll);
            FieldInfo fLastKnownCcCells = typeof(FactionOwnershipTracker).GetField("_lastKnownCcCells", StaticAll);
            FieldInfo fExiled = typeof(FactionOwnershipTracker).GetField("_exiledPlayers", StaticAll);
            Assert.NotNull(pInit);
            Assert.NotNull(pCount);
            Assert.NotNull(fLastKnownCcCells);
            Assert.NotNull(fExiled);

            try
            {
                DXGame.Current = null;
                FactionOwnershipTracker.Reset();
                pInit.GetSetMethod(true).Invoke(null, new object[] { true });
                pCount.GetSetMethod(true).Invoke(null, new object[] { (byte)2 });

                var ccCells = (Dictionary<byte, Point>)fLastKnownCcCells.GetValue(null);
                var exiledSet = (HashSet<byte>)fExiled.GetValue(null);

                Type ccType = GameBridge.TypeCommandCenter;
                Type wallType = GameBridge.GameAssembly.GetType("ZX.Entities.WallWood") ?? GameBridge.TypeStructure;
                Assert.NotNull(ccType);
                Assert.NotNull(wallType);

                var cc1 = CreateSyntheticEntity(ccType, 1001UL, new Point(40, 40));
                var cc2 = CreateSyntheticEntity(ccType, 1002UL, new Point(200, 200));
                var p1Wall = CreateSyntheticEntity(wallType, 2001UL, new Point(44, 42));
                var p2Wall = CreateSyntheticEntity(wallType, 2002UL, new Point(204, 202));

                ccCells[1] = cc1.Cell;
                ccCells[2] = cc2.Cell;
                FactionOwnershipTracker.SetOwner(cc2.ID, 2);
                FactionOwnershipTracker.SetOwner(p1Wall.ID, 1);
                FactionOwnershipTracker.SetOwner(p2Wall.ID, 2);

                // Scenario 1: cc1 lost its owner entry while P2 is executing a command.
                // ResolveOrAssignOwner must NOT hijack cc1 to P2 via ActiveCommandPlayerId/ActiveSpawningOwner;
                // it must deterministically restore P1 via _lastKnownCcCells / missing non-exiled slot.
                CommandExecutor.ActiveCommandPlayerId = 2;
                FactionSpawnContext.ActiveSpawningOwner = 2;
                byte resolvedCc1 = FactionOwnershipTracker.ResolveOrAssignOwner(cc1);
                Assert.Equal((byte)1, resolvedCc1);
                Assert.Equal((byte)1, FactionOwnershipTracker.GetOwner(cc1.ID));

                // Scenario 2: Corrupted save where P1 is non-exiled with 0 CCs and P2 erroneously owns BOTH alive CCs.
                // RepairAliveCommandCenterOwnersCore must restore cc1 back to P1 and keep cc2 on P2.
                FactionOwnershipTracker.SetOwner(cc1.ID, 2);
                Assert.Equal((byte)2, FactionOwnershipTracker.GetOwner(cc1.ID));

                int repairedDup = FactionOwnershipTracker.RepairAliveCommandCenterOwnersCore(
                    new DXEntity[] { cc1, cc2 },
                    new DXEntity[] { cc1, cc2, p1Wall, p2Wall },
                    "UnitTest_CorruptedSave");
                Assert.Equal(1, repairedDup);
                Assert.Equal((byte)1, FactionOwnershipTracker.GetOwner(cc1.ID));
                Assert.Equal((byte)2, FactionOwnershipTracker.GetOwner(cc2.ID));

                // Scenario 3: Corrupted save WITHOUT _lastKnownCcCells (legacy v1..v5 save) must still recover via nearby owned structures.
                ccCells.Clear();
                FactionOwnershipTracker.SetOwner(cc1.ID, 2);
                int repairedByStructures = FactionOwnershipTracker.RepairAliveCommandCenterOwnersCore(
                    new DXEntity[] { cc1, cc2 },
                    new DXEntity[] { cc1, cc2, p1Wall, p2Wall },
                    "UnitTest_LegacySaveByStructures");
                Assert.Equal(1, repairedByStructures);
                Assert.Equal((byte)1, FactionOwnershipTracker.GetOwner(cc1.ID));
                Assert.Equal((byte)2, FactionOwnershipTracker.GetOwner(cc2.ID));

                // Scenario 4: AssignEntityToNearestCcLocked must never assign an unowned CommandCenter to a teammate's CC.
                FactionOwnershipTracker.SetOwner(cc1.ID, 0);
                MethodInfo mAssignNearest = typeof(FactionOwnershipTracker).GetMethod("AssignEntityToNearestCcLocked", StaticAll);
                Assert.NotNull(mAssignNearest);
                mAssignNearest.Invoke(null, new object[] { cc1, new List<(DXEntity Cc, byte PlayerId)> { (cc2, 2) } });
                Assert.Equal((byte)0, FactionOwnershipTracker.GetOwner(cc1.ID));

                // Scenario 5: Legitimately exiled P1 must NEVER steal P2's surviving CC.
                exiledSet.Add(1);
                int repairedWhileExiled = FactionOwnershipTracker.RepairAliveCommandCenterOwnersCore(
                    new DXEntity[] { cc2 },
                    new DXEntity[] { cc2, p2Wall },
                    "UnitTest_ExiledP1");
                Assert.Equal(0, repairedWhileExiled);
                Assert.Equal((byte)2, FactionOwnershipTracker.GetOwner(cc2.ID));
            }
            finally
            {
                CommandExecutor.ActiveCommandPlayerId = prevCmdPlayer;
                FactionSpawnContext.ActiveSpawningOwner = prevSpawnOwner;
                DXGame.Current = prevGame;
                FactionOwnershipTracker.Reset();
            }
        }

        [Fact]
        public void CommandExecutor_ApplyAndRestoreReplayShiftState_HandlesAllShiftVariants()
        {
            DXGame prevGame = DXGame.Current;
            var dummyGame = (DXGame)FormatterServices.GetUninitializedObject(typeof(DummyDXGame));
            var input = new DXInputState();
            var pInput = AccessTools.Property(typeof(DXGame), "InputState");
            if (pInput != null && pInput.CanWrite)
                pInput.SetValue(dummyGame, input);
            else
                AccessTools.Field(typeof(DXGame), "_InputState")?.SetValue(dummyGame, input);
            DXGame.Current = dummyGame;
            Assert.Same(input, DXInputState.Current);
            try
            {
                // 1. Non-Shift replay while receiver physically holds LShiftKey / RShiftKey / ShiftKey / Shift (+ duplicate)
                //    must make DXHelper_Keyboard.IsKeyPressed(DXKeys.Shift) return false, then restore every variant.
                input.Keys.Clear();
                input.Keys.Add(DXKeys.F);
                input.Keys.Add(DXKeys.LShiftKey);
                input.Keys.Add(DXKeys.RShiftKey);
                input.Keys.Add(DXKeys.ShiftKey);
                input.Keys.Add(DXKeys.Shift);
                input.Keys.Add(DXKeys.LShiftKey);
                Assert.True(DXHelper_Keyboard.IsKeyPressed(DXKeys.Shift));

                var snap1 = CommandExecutor.ApplyReplayShiftState(input.Keys, isShiftQueued: false);
                Assert.False(DXHelper_Keyboard.IsKeyPressed(DXKeys.Shift));
                Assert.Contains(DXKeys.F, input.Keys);
                Assert.DoesNotContain(DXKeys.Shift, input.Keys);
                Assert.DoesNotContain(DXKeys.ShiftKey, input.Keys);
                Assert.DoesNotContain(DXKeys.LShiftKey, input.Keys);
                Assert.DoesNotContain(DXKeys.RShiftKey, input.Keys);

                CommandExecutor.RestoreReplayShiftState(input.Keys, in snap1);
                Assert.True(DXHelper_Keyboard.IsKeyPressed(DXKeys.Shift));
                Assert.Contains(DXKeys.F, input.Keys);
                Assert.Contains(DXKeys.Shift, input.Keys);
                Assert.Contains(DXKeys.ShiftKey, input.Keys);
                Assert.Contains(DXKeys.LShiftKey, input.Keys);
                Assert.Contains(DXKeys.RShiftKey, input.Keys);

                // 2. Shift-queued replay with no local keys held adds synthetic Shift and removes it cleanly.
                input.Keys.Clear();
                var snap2 = CommandExecutor.ApplyReplayShiftState(input.Keys, isShiftQueued: true);
                Assert.True(DXHelper_Keyboard.IsKeyPressed(DXKeys.Shift));
                CommandExecutor.RestoreReplayShiftState(input.Keys, in snap2);
                Assert.Empty(input.Keys);
                Assert.False(DXHelper_Keyboard.IsKeyPressed(DXKeys.Shift));

                // 3. Shift-queued replay while local user holds LShiftKey preserves LShiftKey without leaving synthetic Shift.
                input.Keys.Clear();
                input.Keys.Add(DXKeys.LShiftKey);
                var snap3 = CommandExecutor.ApplyReplayShiftState(input.Keys, isShiftQueued: true);
                Assert.True(DXHelper_Keyboard.IsKeyPressed(DXKeys.Shift));
                CommandExecutor.RestoreReplayShiftState(input.Keys, in snap3);
                Assert.Single(input.Keys);
                Assert.Contains(DXKeys.LShiftKey, input.Keys);
            }
            finally
            {
                DXGame.Current = prevGame;
            }
        }

        [Fact]
        public void CUnitsHolderEnterUnitDeterministicPatch_ResolvesAndTranspilesCallSiteCleanly()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            MethodInfo enterMethod = CUnitsHolderEnterUnitDeterministicPatch.ResolveEnterUnitMethod();
            Assert.NotNull(enterMethod);
            Assert.Equal("#=zv3e0YjU=", enterMethod.Name);
            Assert.Equal(typeof(bool), enterMethod.ReturnType);
            ParameterInfo[] ps = enterMethod.GetParameters();
            Assert.Single(ps);
            Assert.Equal(typeof(DXEntity), ps[0].ParameterType);

            MethodInfo mLayout = AccessTools.Method(GameBridge.TypeCUnitsHolder, ObfuscatedSymbols.Method_CUnitsHolder_LayoutUnits, Type.EmptyTypes);
            Assert.NotNull(mLayout);

            Assert.NotNull(GameBridge.GameAssembly.GetType("ZX.Components.CInsideBuilding"));
            Assert.False(GameBridge.HasInsideBuildingComponent(null));

            var callSites = CUnitsHolderEnterUnitDeterministicPatch.TargetMethods().ToList();
            Assert.Single(callSites);

            MethodInfo wrapper = AccessTools.Method(
                typeof(CUnitsHolderEnterUnitDeterministicPatch),
                nameof(CUnitsHolderEnterUnitDeterministicPatch.EnterUnitWithDeterministicCleanup));
            Assert.NotNull(wrapper);

            var orig = PatchProcessor.GetOriginalInstructions(callSites[0]);
            var rewritten = CUnitsHolderEnterUnitDeterministicPatch.Transpiler(orig).ToList();
            Assert.Contains(rewritten, ci => ci.operand is MethodInfo mi && mi == wrapper);
            Assert.DoesNotContain(rewritten, ci => ci.operand is MethodInfo mi && mi == enterMethod);

            string harmonyId = "TABCoopMod.Tests.CUnitsHolderEnter." + Guid.NewGuid().ToString("N");
            var harmony = new Harmony(harmonyId);
            try
            {
                harmony.CreateClassProcessor(typeof(CUnitsHolderEnterUnitDeterministicPatch)).Patch();
            }
            finally
            {
                harmony.UnpatchAll(harmonyId);
            }
        }

        [Fact]
        public void InfectionNestSpawnToScenePatch_FiltersEmptyLists_AndBindsHarmonyCleanly()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            MethodInfo target = WorldSpawnScheduler.ResolveInfectionNestSpawnToSceneMethod();
            Assert.NotNull(target);
            Assert.Same(target, Patch_CInfectionNest_SpawnToScene_Scheduled.TargetMethod());

            ParameterInfo[] targetParams = target.GetParameters();
            Assert.Equal(3, targetParams.Length);
            Assert.True(typeof(IList).IsAssignableFrom(targetParams[0].ParameterType));
            Assert.Equal(typeof(bool), targetParams[1].ParameterType);
            Assert.Equal(typeof(Point?), targetParams[2].ParameterType);

            MethodInfo prefix = AccessTools.Method(typeof(Patch_CInfectionNest_SpawnToScene_Scheduled), "Prefix");
            Assert.NotNull(prefix);
            ParameterInfo listParam = prefix.GetParameters().FirstOrDefault(p => p.Name == "__0");
            Assert.NotNull(listParam);
            Assert.Equal(typeof(IList), listParam.ParameterType);

            // Empty / null generated zombie lists (e.g. CInfectionNest.OnMessage passing self,
            // cooling-down, or exhausted neighbors unconditionally) must never schedule a batch
            // and must clear any matching stale pending Host nest state.
            Type tNest = GameBridge.GameAssembly.GetType(ObfuscatedSymbols.Type_CInfectionNest);
            Assert.NotNull(tNest);
            var nestA = (DXComponent)Activator.CreateInstance(tNest, nonPublic: true);
            var nestB = (DXComponent)Activator.CreateInstance(tNest, nonPublic: true);
            FieldInfo fPendingComp = typeof(WorldSpawnScheduler).GetField("_pendingHostNestComp", BindingFlags.NonPublic | BindingFlags.Static);
            FieldInfo fPendingFactor = typeof(WorldSpawnScheduler).GetField("_pendingHostNestFactor", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(fPendingComp);
            Assert.NotNull(fPendingFactor);

            try
            {
                var emptyList = new ArrayList();
                var nonEmptyList = new ArrayList { new object() };

                fPendingComp.SetValue(null, nestA);
                fPendingFactor.SetValue(null, 3.0f);
                Assert.False(WorldSpawnScheduler.ShouldScheduleHostNestSpawnToScene(nestB, null));
                Assert.False(WorldSpawnScheduler.ShouldScheduleHostNestSpawnToScene(nestB, emptyList));
                Assert.Same(nestA, fPendingComp.GetValue(null));

                Assert.False(WorldSpawnScheduler.ShouldScheduleHostNestSpawnToScene(nestA, emptyList));
                Assert.Null(fPendingComp.GetValue(null));
                Assert.Equal(0.0f, (float)fPendingFactor.GetValue(null));

                Assert.True(WorldSpawnScheduler.ShouldScheduleHostNestSpawnToScene(nestA, nonEmptyList));

                string harmonyId = "TABCoopMod.Tests.NestSpawnToScene." + Guid.NewGuid().ToString("N");
                var harmony = new Harmony(harmonyId);
                try
                {
                    harmony.CreateClassProcessor(typeof(Patch_CInfectionNest_SpawnToScene_Scheduled)).Patch();
                }
                finally
                {
                    harmony.UnpatchAll(harmonyId);
                }
            }
            finally
            {
                WorldSpawnScheduler.ResetSessionState();
            }
        }

        private sealed class FakeNestDefaultParams
        {
            public int InfectionNestSize { get; set; }
            public int InfectionNestMaxUnits { get; set; }
        }

        [Fact]
        public void OwnershipAuditSlice_And_NestDefaultParamPropsCache_AreDeterministicAndComplete()
        {
            FieldInfo fInterval = typeof(CoopSessionManager).GetField("OwnershipAuditIntervalTicks", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(fInterval);
            Assert.Equal(FactionOwnershipTracker.AuditIntervalTicks, (int)fInterval.GetValue(null));

            // Empty and small entity tables scan in full
            FactionOwnershipTracker.ComputeAuditSlice(30, 0, out int s0, out int e0);
            Assert.Equal(0, s0);
            Assert.Equal(0, e0);

            FactionOwnershipTracker.ComputeAuditSlice(60, FactionOwnershipTracker.AuditFullScanThreshold, out s0, out e0);
            Assert.Equal(0, s0);
            Assert.Equal(FactionOwnershipTracker.AuditFullScanThreshold, e0);

            // Large entity table shards contiguously with zero gaps or overlaps across one full cycle
            const int total = 130003;
            int prevEnd = 0;
            int interval = FactionOwnershipTracker.AuditIntervalTicks;
            for (int k = 1; k <= FactionOwnershipTracker.AuditShardCount; k++)
            {
                int tick = k * interval;
                FactionOwnershipTracker.ComputeAuditSlice(tick, total, out int start, out int end);
                int expectIdx = k % FactionOwnershipTracker.AuditShardCount;
                if (expectIdx == 1)
                {
                    Assert.Equal((int)(((long)total * 1) / FactionOwnershipTracker.AuditShardCount), start);
                }
                Assert.True(start >= 0 && end >= start && end <= total);

                // Verify exact repeat one full cycle later (stateless across reloads)
                FactionOwnershipTracker.ComputeAuditSlice(tick + interval * FactionOwnershipTracker.AuditShardCount, total, out int rStart, out int rEnd);
                Assert.Equal(start, rStart);
                Assert.Equal(end, rEnd);
            }

            for (int k = 0; k < FactionOwnershipTracker.AuditShardCount; k++)
            {
                FactionOwnershipTracker.ComputeAuditSlice(k * interval, total, out int start, out int end);
                Assert.Equal(prevEnd, start);
                Assert.True(end > start);
                prevEnd = end;
            }
            Assert.Equal(total, prevEnd);

            // Negative tick safety
            FactionOwnershipTracker.ComputeAuditSlice(-interval, total, out int nStart, out int nEnd);
            Assert.True(nStart >= 0 && nEnd > nStart && nEnd <= total);

            // Nest default param PropertyInfo cache
            WorldSpawnScheduler.ResolveNestDefaultParamProps(null, out PropertyInfo nullSize, out PropertyInfo nullMax);
            Assert.Null(nullSize);
            Assert.Null(nullMax);

            WorldSpawnScheduler.ResolveNestDefaultParamProps(typeof(FakeNestDefaultParams), out PropertyInfo pSize1, out PropertyInfo pMax1);
            WorldSpawnScheduler.ResolveNestDefaultParamProps(typeof(FakeNestDefaultParams), out PropertyInfo pSize2, out PropertyInfo pMax2);
            Assert.NotNull(pSize1);
            Assert.NotNull(pMax1);
            Assert.Same(pSize1, pSize2);
            Assert.Same(pMax1, pMax2);
            Assert.Equal("InfectionNestSize", pSize1.Name);
            Assert.Equal("InfectionNestMaxUnits", pMax1.Name);

            WorldSpawnScheduler.ResolveNestDefaultParamProps(typeof(object), out PropertyInfo objSize, out PropertyInfo objMax);
            Assert.Null(objSize);
            Assert.Null(objMax);
        }

        [Fact]
        public void AsyncAlign_ZombieSnapSegmentClear_BlocksWallsTerrainAndDiagonalCorners()
        {
            Type gridType = typeof(CoopSessionManager).GetNestedType("PlayerDefenseCoarseGrid", BindingFlags.NonPublic);
            Assert.NotNull(gridType);

            uint terrainAndWallMask = (uint)gridType.GetField("ZombieSolidTerrainAndWallMask", BindingFlags.Public | BindingFlags.Static).GetRawConstantValue();
            uint structureMask = (uint)gridType.GetField("ZombieSolidStructureMask", BindingFlags.Public | BindingFlags.Static).GetRawConstantValue();
            MethodInfo mClear = gridType.GetMethod(
                "IsZombieSnapSegmentClear",
                BindingFlags.NonPublic | BindingFlags.Static,
                null,
                new[] { typeof(float), typeof(float), typeof(float), typeof(float), typeof(int), typeof(uint), typeof(Func<int, int, uint, bool>) },
                null);
            Assert.NotNull(mClear);

            uint[,] map = new uint[32, 32];
            Func<int, int, uint, bool> avail = (x, y, mask) => (uint)x < 32u && (uint)y < 32u && (map[x, y] & mask) == 0u;
            bool Check(float sx, float sy, float ex, float ey, uint mask) =>
                (bool)mClear.Invoke(null, new object[] { sx, sy, ex, ey, 32, mask, avail });

            // Open ground & same-cell micro-nudges pass
            Assert.True(Check(5.2f, 5.2f, 5.8f, 5.9f, terrainAndWallMask));
            Assert.True(Check(2.5f, 2.5f, 8.5f, 4.5f, terrainAndWallMask));

            // 1-cell wooden/stone wall (0x800), closed door (0x1000), building (0x2000), mountain (1u)
            map[10, 5] = 0x800u;
            Assert.False(Check(9.5f, 5.5f, 12.5f, 5.5f, terrainAndWallMask));
            Assert.False(Check(9.5f, 5.5f, 10.5f, 5.5f, terrainAndWallMask)); // landing inside wall cell
            Assert.True(Check(10.5f, 5.5f, 9.5f, 5.5f, terrainAndWallMask));  // exiting start cell onto open cell
            Assert.False(Check(9.5f, 5.5f, 12.5f, 5.5f, structureMask));

            map[10, 8] = 0x1000u;
            Assert.False(Check(9.5f, 8.5f, 11.5f, 8.5f, terrainAndWallMask));
            map[10, 11] = 0x2000u;
            Assert.False(Check(9.5f, 11.5f, 11.5f, 11.5f, terrainAndWallMask));

            // Rock/Geography (1u) blocked by terrainAndWallMask, allowed by structure-only wilderness mask
            map[10, 14] = 1u;
            Assert.False(Check(9.5f, 14.5f, 12.5f, 14.5f, terrainAndWallMask));
            Assert.True(Check(9.5f, 14.5f, 12.5f, 14.5f, structureMask));

            // Diagonal corner pinch sealed by (16, 15) and (15, 16)
            map[16, 15] = 0x800u;
            map[15, 16] = 0x800u;
            Assert.False(Check(15.5f, 15.5f, 16.5f, 16.5f, terrainAndWallMask));

            // Out-of-bounds / NaN rejected
            Assert.False(Check(float.NaN, 5f, 6f, 5f, terrainAndWallMask));
            Assert.False(Check(1f, 1f, 35f, 1f, terrainAndWallMask));
        }

        [Fact]
        public void MultiBaseMapGenerator_StaticExtraEntityBlocking_CoversOldTowersRuinsAndBarricades()
        {
            var smallRect = new Rectangle(100, 100, 3, 3);
            var pointRect = new Rectangle(50, 50, 0, 0);
            var hugeSpawnerRect = new Rectangle(10, 10, 350, 2);

            // Pre-placed static map buildings/props must block base placement.
            Assert.True(MultiBaseMapGenerator.ShouldBlockBaseForExtraEntity(false, false, false, false, false, false, "Executor", smallRect));
            Assert.True(MultiBaseMapGenerator.ShouldBlockBaseForExtraEntity(false, false, false, false, false, false, "PowerPlant", smallRect));
            Assert.True(MultiBaseMapGenerator.ShouldBlockBaseForExtraEntity(false, false, false, false, false, false, "WoodWall", new Rectangle(101, 99, 1, 1)));
            Assert.True(MultiBaseMapGenerator.ShouldBlockBaseForExtraEntity(false, false, false, false, false, false, "Ruin", new Rectangle(80, 80, 4, 4)));
            Assert.True(MultiBaseMapGenerator.ShouldBlockBaseForExtraEntity(false, false, false, false, false, false, "OilSource", new Rectangle(70, 70, 2, 2)));
            Assert.True(MultiBaseMapGenerator.ShouldBlockBaseForExtraEntity(false, false, false, false, false, false, "PickableItem", pointRect));

            // Non-obstacle entities and map-wide edge spawners must stay excluded.
            Assert.False(MultiBaseMapGenerator.ShouldBlockBaseForExtraEntity(true, false, false, false, false, false, "CommandCenter", smallRect));
            Assert.False(MultiBaseMapGenerator.ShouldBlockBaseForExtraEntity(false, true, false, false, false, false, "Ranger", pointRect));
            Assert.False(MultiBaseMapGenerator.ShouldBlockBaseForExtraEntity(false, false, true, false, false, false, "InfectedBuilding", smallRect));
            Assert.False(MultiBaseMapGenerator.ShouldBlockBaseForExtraEntity(false, false, false, true, false, false, "ZombieGiant", pointRect));
            Assert.False(MultiBaseMapGenerator.ShouldBlockBaseForExtraEntity(false, false, false, false, true, false, "UnitGenerator", smallRect));
            Assert.False(MultiBaseMapGenerator.ShouldBlockBaseForExtraEntity(false, false, false, false, false, true, "Decal", pointRect));
            Assert.False(MultiBaseMapGenerator.ShouldBlockBaseForExtraEntity(false, false, false, false, false, false, "Raven", pointRect));
            Assert.False(MultiBaseMapGenerator.ShouldBlockBaseForExtraEntity(false, false, false, false, false, false, "Colonist", pointRect));
            Assert.False(MultiBaseMapGenerator.ShouldBlockBaseForExtraEntity(false, false, false, false, false, false, "TriggerZone", hugeSpawnerRect));

            // AddBlockedArea pads 3x3 and 0x0 rectangles properly and clamps to map bounds.
            var blocked = new HashSet<long>();
            MultiBaseMapGenerator.AddBlockedArea(blocked, smallRect, pad: 2, gN: 256);
            MultiBaseMapGenerator.AddBlockedArea(blocked, new Rectangle(0, 0, 0, 0), pad: 2, gN: 256);
            long Pack(int x, int y) => ((long)x << 32) | (uint)y;
            Assert.Contains(Pack(98, 98), blocked);
            Assert.Contains(Pack(104, 104), blocked);
            Assert.DoesNotContain(Pack(97, 98), blocked);
            Assert.DoesNotContain(Pack(105, 104), blocked);
            Assert.Contains(Pack(0, 0), blocked);
            Assert.Contains(Pack(2, 2), blocked);
            Assert.DoesNotContain(Pack(3, 0), blocked);

            // Overlap guard flags a 5x5 CC intersecting an OldTower footprint and accepts cleared spots.
            var obstacles = new List<Rectangle> { smallRect, new Rectangle(103, 100, 1, 1) };
            Assert.True(MultiBaseMapGenerator.DoesAnyBaseOverlapBlockedArea(
                new[] { new Point(101, 101) }, obstacles, ccHalfPad: 2, out Point hitBase, out Rectangle hitArea));
            Assert.Equal(new Point(101, 101), hitBase);
            Assert.Equal(smallRect, hitArea);

            Assert.True(MultiBaseMapGenerator.DoesAnyBaseOverlapBlockedArea(
                new[] { new Point(105, 100) }, obstacles, ccHalfPad: 2, out _, out Rectangle wallHit));
            Assert.Equal(new Rectangle(103, 100, 1, 1), wallHit);

            Assert.False(MultiBaseMapGenerator.DoesAnyBaseOverlapBlockedArea(
                new[] { new Point(97, 101), new Point(106, 100) }, obstacles, ccHalfPad: 2, out _, out _));
        }

        [Fact]
        public void AsyncSpawnAlign_DynamicSpawnFlagsAndExp_RoundTripsVeteranAndLegacyV7()
        {
            // 1. Zombie (no veteran, no experience) stays 1 byte in v8.
            byte[] zombieBytes;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                CoopSessionManager.WriteDynamicSpawnFlagsAndExp(bw, attackCommandCenter: true, isVeteran: false, experience: 0);
                zombieBytes = ms.ToArray();
            }
            Assert.Single(zombieBytes);
            using (var ms = new MemoryStream(zombieBytes))
            using (var br = new BinaryReader(ms))
            {
                CoopSessionManager.ReadDynamicSpawnFlagsAndExp(br, ver: 8, out bool atkCc, out bool isVet, out int exp);
                Assert.True(atkCc);
                Assert.False(isVet);
                Assert.Equal(0, exp);
            }

            // 2. Veteran Human with experience round-trips exact IsVeteran + Experience in v8.
            byte[] vetBytes;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                CoopSessionManager.WriteDynamicSpawnFlagsAndExp(bw, attackCommandCenter: false, isVeteran: true, experience: 185);
                vetBytes = ms.ToArray();
            }
            using (var ms = new MemoryStream(vetBytes))
            using (var br = new BinaryReader(ms))
            {
                CoopSessionManager.ReadDynamicSpawnFlagsAndExp(br, ver: 8, out bool atkCc, out bool isVet, out int exp);
                Assert.False(atkCc);
                Assert.True(isVet);
                Assert.Equal(185, exp);
            }

            // 3. Experienced rookie (not yet veteran) preserves Experience without falsely promoting.
            byte[] expRookieBytes;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                CoopSessionManager.WriteDynamicSpawnFlagsAndExp(bw, attackCommandCenter: false, isVeteran: false, experience: 42);
                expRookieBytes = ms.ToArray();
            }
            using (var ms = new MemoryStream(expRookieBytes))
            using (var br = new BinaryReader(ms))
            {
                CoopSessionManager.ReadDynamicSpawnFlagsAndExp(br, ver: 8, out bool atkCc, out bool isVet, out int exp);
                Assert.False(atkCc);
                Assert.False(isVet);
                Assert.Equal(42, exp);
            }

            // 4. Legacy v7 compatibility reads single AttackCommandCenter byte cleanly.
            using (var ms = new MemoryStream(new byte[] { 1 }))
            using (var br = new BinaryReader(ms))
            {
                CoopSessionManager.ReadDynamicSpawnFlagsAndExp(br, ver: 7, out bool atkCc, out bool isVet, out int exp);
                Assert.True(atkCc);
                Assert.False(isVet);
                Assert.Equal(0, exp);
            }
        }

        [Fact]
        public void WorldSpawnScheduler_BeingBuiltInfectedDisposeSuppression_DefersOnceOnSameTickOnly()
        {
            WorldSpawnScheduler.ClearImmediateBeingBuiltDisposeSuppression();
            var building = new DXVision.DXEntity { ID = 4200UL };
            var other = new DXVision.DXEntity { ID = 4201UL };

            try
            {
                // Armed at tick 500 -> ignores unrelated entity, suppresses target once, then disarms.
                WorldSpawnScheduler.ArmImmediateBeingBuiltDisposeSuppression(building.ID, 500);
                Assert.False(WorldSpawnScheduler.TryConsumeImmediateBeingBuiltDisposeSuppression(other, 500));
                Assert.True(WorldSpawnScheduler.TryConsumeImmediateBeingBuiltDisposeSuppression(building, 500));
                Assert.False(WorldSpawnScheduler.TryConsumeImmediateBeingBuiltDisposeSuppression(building, 500));

                // Stale tick automatically clears without suppressing.
                WorldSpawnScheduler.ArmImmediateBeingBuiltDisposeSuppression(building.ID, 500);
                Assert.False(WorldSpawnScheduler.TryConsumeImmediateBeingBuiltDisposeSuppression(building, 501));
                Assert.False(WorldSpawnScheduler.TryConsumeImmediateBeingBuiltDisposeSuppression(building, 500));

                // ScheduledWorldSpawn execution itself must never be suppressed.
                WorldSpawnScheduler.ArmImmediateBeingBuiltDisposeSuppression(building.ID, 502);
                WorldSpawnScheduler.IsExecutingScheduledSpawn = true;
                try
                {
                    Assert.False(WorldSpawnScheduler.TryConsumeImmediateBeingBuiltDisposeSuppression(building, 502));
                }
                finally
                {
                    WorldSpawnScheduler.IsExecutingScheduledSpawn = false;
                }
            }
            finally
            {
                WorldSpawnScheduler.ClearImmediateBeingBuiltDisposeSuppression();
            }
        }

        [Fact]
        public void PickupItem_ClientSimThreadFlushAndDedupGuard_NeverRaceOrPoisonCooldown()
        {
            Assert.True(CoopSessionManager.ShouldFlushClientCommandsImmediately(isTransportActive: true, isSimulationThreadActive: false));
            Assert.False(CoopSessionManager.ShouldFlushClientCommandsImmediately(isTransportActive: true, isSimulationThreadActive: true));
            Assert.False(CoopSessionManager.ShouldFlushClientCommandsImmediately(isTransportActive: false, isSimulationThreadActive: false));

            Patch_PickableItem_Consume_Context.ResetPickupDispatchDedup();
            try
            {
                // Dropped during sync barrier must NOT poison the 45-tick dedup window.
                Assert.False(Patch_PickableItem_Consume_Context.TryClaimPickupDispatchWindow(8801UL, curTick: 200, isGameplayInputLocked: true));
                Assert.True(Patch_PickableItem_Consume_Context.TryClaimPickupDispatchWindow(8801UL, curTick: 200, isGameplayInputLocked: false));

                // Within 45 ticks, duplicate pickup dispatches are suppressed; at +45 ticks, retry is permitted.
                Assert.False(Patch_PickableItem_Consume_Context.TryClaimPickupDispatchWindow(8801UL, curTick: 244, isGameplayInputLocked: false));
                Assert.True(Patch_PickableItem_Consume_Context.TryClaimPickupDispatchWindow(8801UL, curTick: 245, isGameplayInputLocked: false));

                // Reset clears dedup cache cleanly.
                Patch_PickableItem_Consume_Context.ResetPickupDispatchDedup();
                Assert.True(Patch_PickableItem_Consume_Context.TryClaimPickupDispatchWindow(8801UL, curTick: 245, isGameplayInputLocked: false));
            }
            finally
            {
                Patch_PickableItem_Consume_Context.ResetPickupDispatchDedup();
            }
        }

        [Fact]
        public void PickupItem_HostIncomingOwnerResolution_PreservesPickerOwnerInMultiFaction()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();
            CoopSessionManager.StopSession();
            try
            {
                typeof(FactionOwnershipTracker)
                    .GetProperty(nameof(FactionOwnershipTracker.IsInitialized), BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                    .GetSetMethod(nonPublic: true)
                    .Invoke(null, new object[] { true });
                FactionOwnershipTracker.SetOwner(9001UL, 1);
                FactionOwnershipTracker.SetOwner(9002UL, 2);

                // Client (P2) reporting a pickup triggered by Host's unit (P1) must resolve to P1 in Multi-Faction.
                var hostUnitPickup = new NetCommand
                {
                    Type = NetCommandType.PickupItem,
                    PlayerId = 1,
                    ExecutorEntityIds = new[] { 9001UL },
                    TargetEntityId = 7777UL
                };
                Assert.Equal((byte)1, CoopSessionManager.ResolveAuthoritativeIncomingCommandPlayerId(hostUnitPickup, senderFactionSlot: 2, isMultiFactionOverride: true));
                Assert.Equal((byte)2, CoopSessionManager.ResolveAuthoritativeIncomingCommandPlayerId(hostUnitPickup, senderFactionSlot: 2, isMultiFactionOverride: false));

                // Client (P2) unit pickup resolves to P2.
                var clientUnitPickup = new NetCommand
                {
                    Type = NetCommandType.PickupItem,
                    PlayerId = 2,
                    ExecutorEntityIds = new[] { 9002UL },
                    TargetEntityId = 7778UL
                };
                Assert.Equal((byte)2, CoopSessionManager.ResolveAuthoritativeIncomingCommandPlayerId(clientUnitPickup, senderFactionSlot: 2, isMultiFactionOverride: true));

                // Non-PickupItem commands always enforce senderFactionSlot even if ExecutorEntityIds belongs to another player.
                var spoofedCmd = new NetCommand
                {
                    Type = NetCommandType.ExecuteCommand,
                    PlayerId = 1,
                    ExecutorEntityIds = new[] { 9001UL }
                };
                Assert.Equal((byte)2, CoopSessionManager.ResolveAuthoritativeIncomingCommandPlayerId(spoofedCmd, senderFactionSlot: 2, isMultiFactionOverride: true));
            }
            finally
            {
                CoopSessionManager.StopSession();
            }
        }

        [Fact]
        public void CommandCenterInfectionSync_PendingStateDedupesExpiresAndResets()
        {
            const ulong ccId = 55001UL;
            FactionOwnershipTracker.Reset();
            try
            {
                Assert.False(FactionOwnershipTracker.IsPendingCcInfectionSync(ccId, 100));
                Assert.True(FactionOwnershipTracker.TryMarkPendingCcInfectionSync(ccId, 100));
                Assert.True(FactionOwnershipTracker.IsPendingCcInfectionSync(ccId, 100));
                Assert.True(FactionOwnershipTracker.IsPendingCcInfectionSync(ccId, 150));
                Assert.False(FactionOwnershipTracker.TryMarkPendingCcInfectionSync(ccId, 150));

                // Expires cleanly after timeout window so a dropped/interrupted sync can never wedge forever.
                Assert.False(FactionOwnershipTracker.IsPendingCcInfectionSync(ccId, 450));
                Assert.True(FactionOwnershipTracker.TryMarkPendingCcInfectionSync(ccId, 450));

                FactionOwnershipTracker.ClearPendingCcInfectionSync(ccId);
                Assert.False(FactionOwnershipTracker.IsPendingCcInfectionSync(ccId, 455));

                Assert.True(FactionOwnershipTracker.TryMarkPendingCcInfectionSync(ccId, 500));
                FactionOwnershipTracker.Reset();
                Assert.False(FactionOwnershipTracker.IsPendingCcInfectionSync(ccId, 505));
            }
            finally
            {
                FactionOwnershipTracker.Reset();
            }
        }

        [Fact]
        public void RedirectedZombieSwarmTarget_ReassignsOnlyExistingEntries_AndStaysPinnedAfterBaseRepair()
        {
            FactionOwnershipTracker.Reset();
            try
            {
                const ulong taggedZombieId = 71001UL; // odd ID -> would pick slot 1 if untagged, use even ID to prove pinning!
                const ulong evenTaggedZombieId = 71002UL;
                const ulong untaggedZombieId = 71004UL;

                FactionOwnershipTracker.SetZombieSwarmTarget(evenTaggedZombieId, 2);
                Assert.Equal((byte)2, FactionOwnershipTracker.GetZombieSwarmTarget(evenTaggedZombieId));

                // Redirecting P2 wave zombie to P1 updates existing swarm tag without creating entries for untagged roamers.
                FactionOwnershipTracker.ReassignZombieSwarmTargetIfPresent(evenTaggedZombieId, 1);
                FactionOwnershipTracker.ReassignZombieSwarmTargetIfPresent(untaggedZombieId, 1);
                Assert.Equal((byte)1, FactionOwnershipTracker.GetZombieSwarmTarget(evenTaggedZombieId));
                Assert.Equal((byte)0, FactionOwnershipTracker.GetZombieSwarmTarget(untaggedZombieId));

                var cc1 = (DXEntity)FormatterServices.GetUninitializedObject(typeof(DummyEntity));
                var cc2 = (DXEntity)FormatterServices.GetUninitializedObject(typeof(DummyEntity));
                var z = (DXEntity)FormatterServices.GetUninitializedObject(typeof(DummyEntity));
                SetEntityIdAndCell(cc1, 1001UL, 80, 80);
                SetEntityIdAndCell(cc2, 1002UL, 240, 240);
                SetEntityIdAndCell(z, evenTaggedZombieId, 220, 220); // Close to newly repaired CC2 (>35 cells from CC1, 20 cells from CC2)

                var owners = new Dictionary<ulong, byte> { [1001UL] = 1, [1002UL] = 2 };
                DXEntity chosen = FactionOwnershipTracker.SelectTargetCommandCenterFromHealthyList(
                    z,
                    new[] { cc1, cc2 },
                    FactionOwnershipTracker.GetZombieSwarmTarget(z.ID),
                    splitDistantById: true,
                    id => owners.TryGetValue(id, out byte p) ? p : (byte)0);

                // After CC2 is repaired, the already-redirected zombie stays committed to CC1 instead of flipping back.
                Assert.Same(cc1, chosen);

                // Sanity: untagged zombie tag remains 0.
                Assert.Equal((byte)0, FactionOwnershipTracker.GetZombieSwarmTarget(taggedZombieId));
            }
            finally
            {
                FactionOwnershipTracker.Reset();
            }
        }

        [Fact]
        public void MacroZombieDestinationAlign_TriggersOnlyForLargeBaseSplitAndValidCoords()
        {
            Assert.True(GameBridge.ShouldAlignMacroDestinationCoords(true, 80f, 80f, 240f, 240f, 16f));
            Assert.True(GameBridge.ShouldAlignMacroDestinationCoords(true, 100f, 100f, 116f, 100f, 16f));
            Assert.False(GameBridge.ShouldAlignMacroDestinationCoords(true, 100f, 100f, 115.9f, 100f, 16f));
            Assert.False(GameBridge.ShouldAlignMacroDestinationCoords(true, 100f, 100f, 103f, 102f, 16f));
            Assert.False(GameBridge.ShouldAlignMacroDestinationCoords(false, 80f, 80f, 240f, 240f, 16f));
            Assert.False(GameBridge.ShouldAlignMacroDestinationCoords(true, float.NaN, 80f, 240f, 240f, 16f));
            Assert.False(GameBridge.ShouldAlignMacroDestinationCoords(true, 80f, 80f, float.PositiveInfinity, 240f, 16f));
        }

        [Fact]
        public void SyncCommandCenterState_RoundTripsSyncedLifeInCompactAndLegacyWireFormats()
        {
            var original = new NetCommand
            {
                Type = NetCommandType.SyncCommandCenterState,
                PlayerId = 1,
                TargetSimTick = 12345,
                TargetEntityId = 987654321UL,
                MayorOptionIndex = 1,
                CommandId = 600
            };

            bool prevCompact = NetCommand.UseCompactWireFormat;
            try
            {
                NetCommand.UseCompactWireFormat = true;
                byte[] compactBytes;
                using (var ms = new MemoryStream())
                using (var w = new BinaryWriter(ms))
                {
                    original.WriteTo(w);
                    compactBytes = ms.ToArray();
                }
                using (var ms = new MemoryStream(compactBytes))
                using (var r = new BinaryReader(ms))
                {
                    var decoded = NetCommand.ReadFrom(r);
                    Assert.Equal(NetCommandType.SyncCommandCenterState, decoded.Type);
                    Assert.Equal(12345, decoded.TargetSimTick);
                    Assert.Equal(987654321UL, decoded.TargetEntityId);
                    Assert.Equal((byte)1, decoded.MayorOptionIndex);
                    Assert.Equal(600, decoded.CommandId);
                }

                NetCommand.UseCompactWireFormat = false;
                byte[] legacyBytes;
                using (var ms = new MemoryStream())
                using (var w = new BinaryWriter(ms))
                {
                    original.WriteTo(w);
                    legacyBytes = ms.ToArray();
                }
                using (var ms = new MemoryStream(legacyBytes))
                using (var r = new BinaryReader(ms))
                {
                    var decoded = NetCommand.ReadFrom(r);
                    Assert.Equal(NetCommandType.SyncCommandCenterState, decoded.Type);
                    Assert.Equal(12345, decoded.TargetSimTick);
                    Assert.Equal(987654321UL, decoded.TargetEntityId);
                    Assert.Equal((byte)1, decoded.MayorOptionIndex);
                    Assert.Equal(600, decoded.CommandId);
                }
            }
            finally
            {
                NetCommand.UseCompactWireFormat = prevCompact;
            }
        }

        private sealed class DummyEntity : DXEntity
        {
        }

        private class DummyStaticBlockerEntity : DXEntity
        {
            public override DXBodyType PhysicalType => DXBodyType.Static;
            public override uint PathfindingBlockMask => 2u;
        }

        private sealed class DummyGateBlockerEntity : DummyStaticBlockerEntity
        {
            public bool GateClosed { get; set; } = true;

            public override void UpdateWorldGrid(bool add)
            {
                Rectangle cellArea = CellArea;
                DXWorldGrid.SetCell(cellArea.Left, cellArea.Top, PathfindingBlockMask, !add);
                DXWorldGrid.SetCell(cellArea.Left + 2, cellArea.Top, PathfindingBlockMask, !add);
                if (GateClosed)
                    DXWorldGrid.SetCell(cellArea.Left + 1, cellArea.Top, 4096u, !add);
            }
        }

        [Fact]
        public void Doc29_ResidualFixes_TargetsAndTranspilers_ResolveAndPatchCleanly()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            // #10: DetectCellWithActivity uses dedicated ScopedNoiseActivityRngPatch (NOT EntityUpdate or SpawnerGuid)
            MethodInfo mDetectNoise = GameBridge.TypeZXEntity.GetMethod(
                ObfuscatedSymbols.Method_ZXEntity_DetectCellWithActivity,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, Type.EmptyTypes, null);
            Assert.NotNull(mDetectNoise);
            Assert.Equal(mDetectNoise, ScopedNoiseActivityRngPatch.TargetMethod());
            Assert.DoesNotContain(mDetectNoise, ScopedEntityAndComponentRngPatch.TargetMethods().ToList());
            Assert.DoesNotContain(mDetectNoise, ScopedSpawnerGuidIsolationPatch.TargetMethods().ToList());

            // #45: StaticEntityUpdateWorldGridDedupPatch covers DXEntity base AND Gate override
            var dedupTargets = StaticEntityUpdateWorldGridDedupPatch.TargetMethods().ToList();
            MethodInfo mBaseUpdateGrid = AccessTools.DeclaredMethod(typeof(DXEntity), nameof(DXEntity.UpdateWorldGrid), new[] { typeof(bool) });
            Type tGate = GameBridge.GameAssembly.GetType("ZX.Entities.Gate");
            Assert.NotNull(tGate);
            MethodInfo mGateUpdateGrid = AccessTools.DeclaredMethod(tGate, nameof(DXEntity.UpdateWorldGrid), new[] { typeof(bool) });
            Assert.NotNull(mBaseUpdateGrid);
            Assert.NotNull(mGateUpdateGrid);
            Assert.Contains(mBaseUpdateGrid, dedupTargets);
            Assert.Contains(mGateUpdateGrid, dedupTargets);

            // #21: VisualVfxIsolationPatch includes DXComponentAtlasClip.OnSceneAdded and DXProjectObject_Sprite.GetClip
            var vfxMethods = VisualVfxIsolationPatch.TargetMethods().ToList();
            MethodInfo mAtlasAdded = AccessTools.DeclaredMethod(typeof(DXComponentAtlasClip), "OnSceneAdded", Type.EmptyTypes);
            MethodInfo mSpriteClip = AccessTools.DeclaredMethod(typeof(DXProjectObject_Sprite), "GetClip", Type.EmptyTypes);
            Assert.NotNull(mAtlasAdded);
            Assert.NotNull(mSpriteClip);
            Assert.Contains(mAtlasAdded, vfxMethods);
            Assert.Contains(mSpriteClip, vfxMethods);

            // #21: ProyectileVenomVfxRngIsolationPatch replaces DXRandom.get_Global with GetVenomVfxRandom
            MethodBase mProjImpact = ProyectileVenomVfxRngIsolationPatch.TargetMethod();
            Assert.NotNull(mProjImpact);
            var projIl = ProyectileVenomVfxRngIsolationPatch.Transpiler(PatchProcessor.GetOriginalInstructions(mProjImpact)).ToList();
            MethodInfo mVenomRng = AccessTools.Method(typeof(ProyectileVenomVfxRngIsolationPatch), nameof(ProyectileVenomVfxRngIsolationPatch.GetVenomVfxRandom));
            Assert.Equal(1, projIl.Count(ci => ci.operand is MethodInfo mi && mi == mVenomRng));

            // #35: CSprite & CShadow death lift transpilers resolve uniquely and rewrite H/HInterpolated
            MethodBase mSpriteUpd = SpriteDeathLiftIsolationPatch.TargetMethod();
            MethodBase mShadowUpd = CShadowDeathLiftIsolationPatch.TargetMethod();
            Assert.NotNull(mSpriteUpd);
            Assert.NotNull(mShadowUpd);
            var spriteIl = SpriteDeathLiftIsolationPatch.Transpiler(PatchProcessor.GetOriginalInstructions(mSpriteUpd)).ToList();
            MethodInfo mSetLift = AccessTools.Method(typeof(SpriteDeathLiftIsolationPatch), nameof(SpriteDeathLiftIsolationPatch.SetDeathDrawingLift));
            MethodInfo mRenderHInterp = AccessTools.Method(typeof(SpriteDeathLiftIsolationPatch), nameof(SpriteDeathLiftIsolationPatch.GetRenderHInterpolated));
            MethodInfo mRenderH = AccessTools.Method(typeof(SpriteDeathLiftIsolationPatch), nameof(SpriteDeathLiftIsolationPatch.GetRenderH));
            Assert.Equal(1, spriteIl.Count(ci => ci.operand is MethodInfo mi && mi == mSetLift));
            Assert.True(spriteIl.Count(ci => ci.operand is MethodInfo mi && mi == mRenderHInterp) >= 1);
            var shadowIl = CShadowDeathLiftIsolationPatch.Transpiler(PatchProcessor.GetOriginalInstructions(mShadowUpd)).ToList();
            Assert.Equal(1, shadowIl.Count(ci => ci.operand is MethodInfo mi && mi == mRenderH));
            Assert.Equal(1, shadowIl.Count(ci => ci.operand is MethodInfo mi && mi == mRenderHInterp));

            // #38: DXComponentVisual.UpdateArea replaces DXEntity.set_Area exactly once
            MethodInfo mUpdateArea = AccessTools.DeclaredMethod(typeof(DXComponentVisual), "UpdateArea", new[] { typeof(DXObject) });
            Assert.NotNull(mUpdateArea);
            var areaIl = DXComponentVisualUpdateAreaGuardPatch.Transpiler(PatchProcessor.GetOriginalInstructions(mUpdateArea)).ToList();
            MethodInfo mSetAreaGuard = AccessTools.Method(typeof(DXComponentVisualUpdateAreaGuardPatch), nameof(DXComponentVisualUpdateAreaGuardPatch.SetEntityAreaGuarded));
            Assert.Equal(1, areaIl.Count(ci => ci.operand is MethodInfo mi && mi == mSetAreaGuard));

            // #39: CommandCenter.OnUpdateSceneObject replaces set_ShowFullMap exactly once, and OnUpdate resolves
            MethodBase mCcRender = CommandCenterTelescopeRenderGuardPatch.TargetMethod();
            MethodBase mCcLogic = CommandCenterTelescopeLogicSyncPatch.TargetMethod();
            Assert.NotNull(mCcRender);
            Assert.NotNull(mCcLogic);
            var ccIl = CommandCenterTelescopeRenderGuardPatch.Transpiler(PatchProcessor.GetOriginalInstructions(mCcRender)).ToList();
            MethodInfo mShowGuard = AccessTools.Method(typeof(CommandCenterTelescopeRenderGuardPatch), nameof(CommandCenterTelescopeRenderGuardPatch.SetShowFullMapFromRenderGuarded));
            Assert.Equal(1, ccIl.Count(ci => ci.operand is MethodInfo mi && mi == mShowGuard));

            // #30: CUnitsHolder extract slot + guards resolve cleanly
            Assert.NotNull(CUnitsHolderExtractDeterministicPatch.TargetMethod());
            Assert.NotNull(CUnitsHolderExtractDeterministicPatch.ResolveGetUnitAtSlotMethod());
            Assert.NotNull(SelectableEnabledInsideBuildingGuardPatch.TargetMethod());
        }

        [Fact]
        public void Doc29_Item10_NoiseActivityRng_UsesDedicatedDomainDistinctFromEntityUpdate()
        {
            bool prevDet = LockstepClock.IsDeterministicModeActive;
            bool prevLoading = LockstepClock.LoadingLevel;
            var pDet = typeof(LockstepClock).GetProperty(nameof(LockstepClock.IsDeterministicModeActive), BindingFlags.Public | BindingFlags.Static);
            try
            {
                pDet.GetSetMethod(true).Invoke(null, new object[] { true });
                LockstepClock.LoadingLevel = false;

                var ent = new DummyEntity();
                SetEntityIdAndCell(ent, 777UL, 10, 10);

                // First draw in EntityUpdate domain (used by CInfectionNest.GenerateUnits)
                LockstepClock.PushRngScope(ent.ID, LockstepClock.RngDomainTag.EntityUpdate);
                Assert.True(LockstepClock.TryNextScopedRandomUInt(out uint entityUpdateDraw));
                LockstepClock.PopRngScope();

                // First draw in NoiseActivityDetect domain via ScopedNoiseActivityRngPatch
                ScopedNoiseActivityRngPatch.Prefix(ent, out bool pushed);
                Assert.True(pushed);
                Assert.True(LockstepClock.TryNextScopedRandomUInt(out uint noisePatchDraw));
                ScopedNoiseActivityRngPatch.Finalizer(pushed);

                // Direct NoiseActivityDetect push must reproduce the exact same stream and differ from EntityUpdate
                LockstepClock.PushRngScope(ent.ID, LockstepClock.RngDomainTag.NoiseActivityDetect);
                Assert.True(LockstepClock.TryNextScopedRandomUInt(out uint noiseDirectDraw));
                LockstepClock.PopRngScope();

                Assert.Equal(noiseDirectDraw, noisePatchDraw);
                Assert.NotEqual(entityUpdateDraw, noisePatchDraw);
            }
            finally
            {
                pDet.GetSetMethod(true).Invoke(null, new object[] { prevDet });
                LockstepClock.LoadingLevel = prevLoading;
            }
        }

        [Fact]
        public void Doc29_Item35_SpriteDeathLift_IsolatesLogicalH_AndResetsOnReuse()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            bool prevDet = LockstepClock.IsDeterministicModeActive;
            var pDet = typeof(LockstepClock).GetProperty(nameof(LockstepClock.IsDeterministicModeActive), BindingFlags.Public | BindingFlags.Static);
            try
            {
                SpriteDeathLiftIsolationPatch.Reset();
                pDet.GetSetMethod(true).Invoke(null, new object[] { true });

                var ent = new DummyEntity();
                ent.H = 0f;
                ent.LastH = 0f;

                // Simulate render-thread CSprite death bounce: logical H stays 0, visual lift is 0.22f.
                SpriteDeathLiftIsolationPatch.SetDeathDrawingLift(ent, 0.22f);
                Assert.Equal(0f, ent.H);
                Assert.Equal(1, SpriteDeathLiftIsolationPatch.ActiveDeathLiftCountForTest);
                Assert.Equal(0.22f, SpriteDeathLiftIsolationPatch.GetDeathDrawingLift(ent), 5);
                Assert.Equal(0.22f, SpriteDeathLiftIsolationPatch.GetRenderH(ent), 5);
                Assert.Equal(0.22f, SpriteDeathLiftIsolationPatch.GetRenderHInterpolated(ent), 5);

                // When the next render pass finishes without hitting the death-bounce branch, Finalizer clears lift.
                var fakeComp = (DXComponent)FormatterServices.GetUninitializedObject(typeof(DXComponentAnimation));
                AccessTools.Field(typeof(DXComponent), "_Entity")?.SetValue(fakeComp, ent);
                SpriteDeathLiftIsolationPatch.Prefix(fakeComp, out object stateBox);
                Assert.NotNull(stateBox);
                SpriteDeathLiftIsolationPatch.Finalizer(stateBox);
                Assert.Equal(0f, SpriteDeathLiftIsolationPatch.GetDeathDrawingLift(ent));
                Assert.Equal(0, SpriteDeathLiftIsolationPatch.ActiveDeathLiftCountForTest);

                // Scene removal (DXEntityPool.Free under/over pool cap) immediately releases lift without waiting for GC.
                SpriteDeathLiftIsolationPatch.SetDeathDrawingLift(ent, 0.19f);
                Assert.Equal(1, SpriteDeathLiftIsolationPatch.ActiveDeathLiftCountForTest);
                DXEntitySceneChangedMutationSafePatch.DispatchComponentsSceneChanged(ent, null);
                Assert.Equal(0f, SpriteDeathLiftIsolationPatch.GetDeathDrawingLift(ent));
                Assert.Equal(0, SpriteDeathLiftIsolationPatch.ActiveDeathLiftCountForTest);

                // Dispose() also releases any active lift even without a scene removal callback.
                SpriteDeathLiftIsolationPatch.SetDeathDrawingLift(ent, 0.25f);
                Assert.Equal(1, SpriteDeathLiftIsolationPatch.ActiveDeathLiftCountForTest);
                StaticEntityDisposeGridSyncPatch.Prefix(ent, out _);
                Assert.Equal(0f, SpriteDeathLiftIsolationPatch.GetDeathDrawingLift(ent));
                Assert.Equal(0, SpriteDeathLiftIsolationPatch.ActiveDeathLiftCountForTest);

                // Pool reuse on non-projectile clears leftover H / LastH and death lift.
                ent.H = 0.35f;
                ent.LastH = 0.35f;
                SpriteDeathLiftIsolationPatch.SetDeathDrawingLift(ent, 0.18f);
                DXEntityOnPoolNewPatch.Prefix(ent, out byte kindState);
                DXEntityOnPoolNewPatch.Finalizer(kindState);
                Assert.Equal(0f, ent.H);
                Assert.Equal(0f, ent.LastH);
                Assert.Equal(0f, SpriteDeathLiftIsolationPatch.GetDeathDrawingLift(ent));
                Assert.Equal(0, SpriteDeathLiftIsolationPatch.ActiveDeathLiftCountForTest);

                // Lock-free parallel safety sanity: concurrent render workers reading/writing/clearing distinct corpses.
                var parallelEnts = Enumerable.Range(0, 64).Select(_ => new DummyEntity()).ToArray();
                System.Threading.Tasks.Parallel.For(0, parallelEnts.Length, i =>
                {
                    var e = parallelEnts[i];
                    SpriteDeathLiftIsolationPatch.SetDeathDrawingLift(e, 0.1f + (i * 0.01f));
                    float rh = SpriteDeathLiftIsolationPatch.GetRenderH(e);
                    Assert.True(rh > 0f);
                    SpriteDeathLiftIsolationPatch.ClearDeathLift(e);
                });
                Assert.Equal(0, SpriteDeathLiftIsolationPatch.ActiveDeathLiftCountForTest);

                // Pool reuse on Proyectile preserves H = 0.5f set by OnDisposedFromPool.
                Type tProj = GameBridge.GameAssembly.GetType("ZX.Entities.Proyectile");
                Assert.NotNull(tProj);
                var proj = (DXEntity)FormatterServices.GetUninitializedObject(tProj);
                proj.H = 0.5f;
                proj.LastH = 0.5f;
                DXEntityOnPoolNewPatch.Prefix(proj, out byte projState);
                DXEntityOnPoolNewPatch.Finalizer(projState);
                Assert.Equal(0.5f, proj.H);
                Assert.Equal(0.5f, proj.LastH);
            }
            finally
            {
                SpriteDeathLiftIsolationPatch.Reset();
                pDet.GetSetMethod(true).Invoke(null, new object[] { prevDet });
            }
        }

        [Fact]
        public void Doc29_Item38_Free2DUpdateAreaGuard_PreservesLogicalAreaOnlyInDeterministicMode()
        {
            bool prevDet = LockstepClock.IsDeterministicModeActive;
            var pDet = typeof(LockstepClock).GetProperty(nameof(LockstepClock.IsDeterministicModeActive), BindingFlags.Public | BindingFlags.Static);
            try
            {
                var ent = new DummyEntity();
                var origArea = new RectangleF(10f, 12f, 2f, 2f);
                var visualArea = new RectangleF(99f, 88f, 4f, 4f);
                ent.Area = origArea;

                pDet.GetSetMethod(true).Invoke(null, new object[] { true });
                DXComponentVisualUpdateAreaGuardPatch.SetEntityAreaGuarded(ent, visualArea);
                Assert.Equal(origArea, ent.Area);

                pDet.GetSetMethod(true).Invoke(null, new object[] { false });
                DXComponentVisualUpdateAreaGuardPatch.SetEntityAreaGuarded(ent, visualArea);
                Assert.Equal(visualArea, ent.Area);
            }
            finally
            {
                pDet.GetSetMethod(true).Invoke(null, new object[] { prevDet });
            }
        }

        [Fact]
        public void Doc29_Item30_InsideBuildingGuards_RejectStalePhysicsAndSelectableReEnable()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            bool prevDet = LockstepClock.IsDeterministicModeActive;
            var pDet = typeof(LockstepClock).GetProperty(nameof(LockstepClock.IsDeterministicModeActive), BindingFlags.Public | BindingFlags.Static);
            try
            {
                pDet.GetSetMethod(true).Invoke(null, new object[] { true });

                var unit = new DummyEntity();
                Type tInside = GameBridge.GameAssembly.GetType("ZX.Components.CInsideBuilding");
                Type tSel = GameBridge.GameAssembly.GetType("ZX.Components.CSelectable");
                Assert.NotNull(tInside);
                Assert.NotNull(tSel);

                var insideComp = (DXComponent)FormatterServices.GetUninitializedObject(tInside);
                var selComp = (DXComponent)FormatterServices.GetUninitializedObject(tSel);
                AccessTools.Field(typeof(DXComponent), "_Entity")?.SetValue(selComp, unit);
                unit.AddComponent(insideComp);

                // While garrisoned (has CInsideBuilding), stale false/true flips must be rejected.
                Assert.False(EntityPhysicsDisabledInsideBuildingGuardPatch.Prefix(unit, false));
                Assert.True(EntityPhysicsDisabledInsideBuildingGuardPatch.Prefix(unit, true));
                Assert.False(SelectableEnabledInsideBuildingGuardPatch.Prefix(selComp, true));
                Assert.True(SelectableEnabledInsideBuildingGuardPatch.Prefix(selComp, false));

                // Once ungarrisoned, re-enabling physics and selection must succeed.
                unit.RemoveComponent(insideComp);
                Assert.True(EntityPhysicsDisabledInsideBuildingGuardPatch.Prefix(unit, false));
                Assert.True(SelectableEnabledInsideBuildingGuardPatch.Prefix(selComp, true));
            }
            finally
            {
                pDet.GetSetMethod(true).Invoke(null, new object[] { prevDet });
            }
        }

        private sealed class FakeLevelStateForTelescope
        {
            public bool ShowFullMap { get; set; }
        }

        [Fact]
        public void Doc29_Item39_CommandCenterTelescopeRenderGuard_BlocksRenderWriteInDeterministicMode()
        {
            bool prevDet = LockstepClock.IsDeterministicModeActive;
            var pDet = typeof(LockstepClock).GetProperty(nameof(LockstepClock.IsDeterministicModeActive), BindingFlags.Public | BindingFlags.Static);
            try
            {
                var fakeLs = new FakeLevelStateForTelescope { ShowFullMap = false };
                pDet.GetSetMethod(true).Invoke(null, new object[] { true });
                CommandCenterTelescopeRenderGuardPatch.SetShowFullMapFromRenderGuarded(fakeLs, true);
                Assert.False(fakeLs.ShowFullMap);

                pDet.GetSetMethod(true).Invoke(null, new object[] { false });
                CommandCenterTelescopeRenderGuardPatch.SetShowFullMapFromRenderGuarded(fakeLs, true);
                Assert.True(fakeLs.ShowFullMap);
            }
            finally
            {
                pDet.GetSetMethod(true).Invoke(null, new object[] { prevDet });
            }
        }

        [Fact]
        public void Doc29_Item45_StaticDisposeGridSync_ClearsImmediatelyAndProtectsSameTickRebuild()
        {
            bool prevDet = LockstepClock.IsDeterministicModeActive;
            bool prevLoading = LockstepClock.LoadingLevel;
            int prevLogicTid = LockstepClock.LogicThreadId;
            var pDet = typeof(LockstepClock).GetProperty(nameof(LockstepClock.IsDeterministicModeActive), BindingFlags.Public | BindingFlags.Static);
            try
            {
                StaticEntityDisposeGridSyncPatch.Reset();
                pDet.GetSetMethod(true).Invoke(null, new object[] { true });
                LockstepClock.LoadingLevel = false;
                LockstepClock.LogicThreadId = Thread.CurrentThread.ManagedThreadId;

                DXWorldGrid.Create(16, nThreads: 1, nCellSizes: 2, usePathFinding: false);
                var gridsDict = (AccessTools.Field(typeof(DXWorldGrid), "Grids")?.GetValue(null)
                    ?? AccessTools.Property(typeof(DXWorldGrid), "Grids")?.GetValue(null, null)) as IDictionary;
                Assert.NotNull(gridsDict);
                gridsDict[1] = new uint[16, 16];
                gridsDict[2] = new uint[16, 16];
                AccessTools.Field(typeof(DXWorldGrid), "_NCellSizes")?.SetValue(null, 2);
                var fakeScene = (DXScene)FormatterServices.GetUninitializedObject(typeof(DXScene));
                var fakeObj = (DXObject)FormatterServices.GetUninitializedObject(typeof(DXObject));
                AccessTools.Field(typeof(DXObject), "_Scene")?.SetValue(fakeObj, fakeScene);

                var oldWall = new DummyStaticBlockerEntity();
                oldWall.Position = new PointF(5.5f, 5.5f);
                oldWall.Size = new SizeF(1f, 1f);
                AccessTools.PropertySetter(typeof(DXEntity), nameof(DXEntity.SceneObject))?.Invoke(oldWall, new object[] { fakeObj });
                Assert.True(oldWall.InScene);
                oldWall.UpdateWorldGrid(add: true);
                Assert.False(DXWorldGrid.IsCellAvailable(5, 5, oldWall.PathfindingBlockMask));

                // Simulate DXEntity.Dispose() firing synchronously on logic tick.
                StaticEntityDisposeGridSyncPatch.Prefix(oldWall, out bool shouldClear);
                Assert.True(shouldClear);
                AccessTools.PropertySetter(typeof(DXEntity), nameof(DXEntity.Disposed))?.Invoke(oldWall, new object[] { true });
                StaticEntityDisposeGridSyncPatch.Postfix(oldWall, shouldClear);

                // Cell must be unblocked immediately at Dispose(), not waiting for tick-end RemoveFromScene().
                Assert.True(DXWorldGrid.IsCellAvailable(5, 5, oldWall.PathfindingBlockMask));

                // Same tick: player builds a new wall on tile (5,5) before oldWall's deferred RemoveFromScene runs.
                var newWall = new DummyStaticBlockerEntity();
                newWall.Position = new PointF(5.5f, 5.5f);
                newWall.Size = new SizeF(1f, 1f);
                newWall.UpdateWorldGrid(add: true);
                Assert.False(DXWorldGrid.IsCellAvailable(5, 5, newWall.PathfindingBlockMask));

                // Tick-end deferred RemoveFromScene() invokes oldWall.UpdateWorldGrid(false): must be deduplicated!
                bool allowSecondClear = StaticEntityUpdateWorldGridDedupPatch.Prefix(oldWall, false);
                Assert.False(allowSecondClear);
                Assert.False(DXWorldGrid.IsCellAvailable(5, 5, newWall.PathfindingBlockMask));

                // Gate-like override that does not call base and calls UpdateWorldGrid(false) TWICE during SceneChanged(null):
                var oldGate = new DummyGateBlockerEntity();
                oldGate.Position = new PointF(9.5f, 5.5f);
                oldGate.Size = new SizeF(3f, 1f);
                AccessTools.PropertySetter(typeof(DXEntity), nameof(DXEntity.SceneObject))?.Invoke(oldGate, new object[] { fakeObj });
                oldGate.UpdateWorldGrid(true);
                Rectangle gateArea = oldGate.CellArea;
                Assert.False(DXWorldGrid.IsCellAvailable(gateArea.Left, gateArea.Top, oldGate.PathfindingBlockMask));
                Assert.False(DXWorldGrid.IsCellAvailable(gateArea.Left + 1, gateArea.Top, 4096u));
                Assert.False(DXWorldGrid.IsCellAvailable(gateArea.Left + 2, gateArea.Top, oldGate.PathfindingBlockMask));

                StaticEntityDisposeGridSyncPatch.Prefix(oldGate, out bool shouldClearGate);
                Assert.True(shouldClearGate);
                AccessTools.PropertySetter(typeof(DXEntity), nameof(DXEntity.Disposed))?.Invoke(oldGate, new object[] { true });
                StaticEntityDisposeGridSyncPatch.Postfix(oldGate, shouldClearGate);
                Assert.True(DXWorldGrid.IsCellAvailable(gateArea.Left, gateArea.Top, oldGate.PathfindingBlockMask));
                Assert.True(DXWorldGrid.IsCellAvailable(gateArea.Left + 1, gateArea.Top, 4096u));
                Assert.True(DXWorldGrid.IsCellAvailable(gateArea.Left + 2, gateArea.Top, oldGate.PathfindingBlockMask));

                // Same-tick rebuild places a new gate on the exact same tiles; BOTH deferred UpdateWorldGrid(false) calls must be skipped!
                var newGate = new DummyGateBlockerEntity();
                newGate.Position = new PointF(9.5f, 5.5f);
                newGate.Size = new SizeF(3f, 1f);
                newGate.UpdateWorldGrid(true);
                Assert.False(StaticEntityUpdateWorldGridDedupPatch.Prefix(oldGate, false)); // Gate.OnSceneRemoved()
                Assert.False(StaticEntityUpdateWorldGridDedupPatch.Prefix(oldGate, false)); // DXEntity.SceneChanged(null)
                Assert.False(DXWorldGrid.IsCellAvailable(gateArea.Left, gateArea.Top, newGate.PathfindingBlockMask));
                Assert.False(DXWorldGrid.IsCellAvailable(gateArea.Left + 1, gateArea.Top, 4096u));
                Assert.False(DXWorldGrid.IsCellAvailable(gateArea.Left + 2, gateArea.Top, newGate.PathfindingBlockMask));

                // Re-adding (UpdateWorldGrid(true)) clears the pre-cleared marker cleanly.
                Assert.True(StaticEntityUpdateWorldGridDedupPatch.Prefix(oldGate, true));
                Assert.False(StaticEntityDisposeGridSyncPatch.IsPreCleared(oldGate));

                // Parallel sub-worker thread must never run immediate world-grid clear.
                var workerWall = new DummyStaticBlockerEntity();
                workerWall.Position = new PointF(3.5f, 3.5f);
                workerWall.Size = new SizeF(1f, 1f);
                AccessTools.PropertySetter(typeof(DXEntity), nameof(DXEntity.SceneObject))?.Invoke(workerWall, new object[] { fakeObj });
                LockstepClock.IsParallelLogicSubWorker = true;
                try
                {
                    StaticEntityDisposeGridSyncPatch.Prefix(workerWall, out bool workerClear);
                    Assert.False(workerClear);
                }
                finally
                {
                    LockstepClock.IsParallelLogicSubWorker = false;
                }

                // Upgrade safety: if entity was already removed from scene before Dispose(), Prefix does not clear.
                var upgradedOld = new DummyStaticBlockerEntity();
                upgradedOld.Position = new PointF(5.5f, 5.5f);
                StaticEntityDisposeGridSyncPatch.Prefix(upgradedOld, out bool upgradeClear);
                Assert.False(upgradeClear);
            }
            finally
            {
                StaticEntityDisposeGridSyncPatch.Reset();
                pDet.GetSetMethod(true).Invoke(null, new object[] { prevDet });
                LockstepClock.LoadingLevel = prevLoading;
                LockstepClock.LogicThreadId = prevLogicTid;
            }
        }

        [Fact]
        public void PureLockstepL3Reload_EscalatesUnhealableCombatEconAndIdDriftOnlyWhenAsyncAlignDisabled()
        {
            // When async alignment is still active, pure-lockstep L3 escalation stays off.
            Assert.False(CoopSessionManager.EvaluatePureLockstepL3Reload(false, 10, 10, 10, out string r0));
            Assert.Null(r0);

            // Below thresholds in pure-lockstep mode -> no premature reload.
            Assert.False(CoopSessionManager.EvaluatePureLockstepL3Reload(true, 2, 1, 2, out string r1));
            Assert.Null(r1);

            // Persistent combat divergence (3 epochs = ~6s) -> L3 lockstepCombat.
            Assert.True(CoopSessionManager.EvaluatePureLockstepL3Reload(true, 3, 0, 0, out string r2));
            Assert.Equal("L3:lockstepCombat x3", r2);

            // Persistent economy divergence (2 epochs = ~4s) -> L3 lockstepEcon (highest priority).
            Assert.True(CoopSessionManager.EvaluatePureLockstepL3Reload(true, 5, 2, 5, out string r3));
            Assert.Equal("L3:lockstepEcon x2", r3);

            // Persistent ID-counter divergence (3 epochs = ~6s) -> L3 lockstepIdDrift.
            Assert.True(CoopSessionManager.EvaluatePureLockstepL3Reload(true, 1, 0, 3, out string r4));
            Assert.Equal("L3:lockstepIdDrift x3", r4);

            // Persistent pure coarse-grid position divergence (4 epochs = ~8s) -> L3 lockstepCoarsePos.
            Assert.False(CoopSessionManager.EvaluatePureLockstepL3Reload(true, 0, 0, 0, out string r5a, consecutiveCoarsePosMismatch: 3));
            Assert.Null(r5a);
            Assert.True(CoopSessionManager.EvaluatePureLockstepL3Reload(true, 0, 0, 0, out string r5b, consecutiveCoarsePosMismatch: 4));
            Assert.Equal("L3:lockstepCoarsePos x4", r5b);
        }

        [Fact]
        public void RoomSyncRiskEvaluator_ClassifiesOptimalVanillaCrossPlatformTierBAndTierCAccurately()
        {
            var peers = new List<Networking.PeerInfo>
            {
                new Networking.PeerInfo { PlayerId = 1, PlayerName = "Host" },
                new Networking.PeerInfo { PlayerId = 2, PlayerName = "Client" }
            };
            var winFp = new RuntimeEnvFingerprint
            {
                PlatformKind = SyncPlatformKind.WindowsX64,
                Flags = RuntimeEnvFlags.Fma3Enabled,
                CoreMathHash = 0x1111UL,
                TransMathHash = 0x2222UL
            };
            var winNoFma = new RuntimeEnvFingerprint
            {
                PlatformKind = SyncPlatformKind.WindowsX64,
                Flags = RuntimeEnvFlags.None,
                CoreMathHash = 0x1111UL,
                TransMathHash = 0x3333UL
            };
            var protonFp = new RuntimeEnvFingerprint
            {
                PlatformKind = SyncPlatformKind.WineOrProton,
                Flags = RuntimeEnvFlags.Fma3Enabled,
                CoreMathHash = 0x1111UL,
                TransMathHash = 0x2222UL
            };
            var coreDiffFp = new RuntimeEnvFingerprint
            {
                PlatformKind = SyncPlatformKind.WindowsX64,
                Flags = RuntimeEnvFlags.Fma3Enabled,
                CoreMathHash = 0x9999UL,
                TransMathHash = 0x2222UL
            };

            // 1. Native Win x64 + DetPhys ON + matching core math (even with mixed FMA3) -> Low
            var rLow = RuntimeSyncEnvProbe.EvaluateRoomRisk(
                peers,
                new Dictionary<byte, RuntimeEnvFingerprint> { [1] = winFp, [2] = winNoFma },
                experimentalPhysicsOverride: true,
                experimentalParallelLogic: true,
                hasVersionMismatch: false,
                versionMismatchSummary: "",
                hasUnconfirmedMods: false,
                hasConfirmedMods: false,
                localAudits: Array.Empty<SubModAuditRecord>());
            Assert.Equal(RoomSyncRiskLevel.Low, rLow.Level);
            Assert.False(rLow.HasCrossPlatform);
            Assert.False(rLow.HasCoreMathMismatch);
            Assert.True(rLow.HasTransMathMismatch);
            Assert.Equal(string.Empty, rLow.BannerNotice);

            // 2. Native Win x64 + DetPhys OFF -> Info (advises Fixed-Point Physics)
            var rInfo = RuntimeSyncEnvProbe.EvaluateRoomRisk(
                peers,
                new Dictionary<byte, RuntimeEnvFingerprint> { [1] = winFp, [2] = winFp },
                experimentalPhysicsOverride: false,
                experimentalParallelLogic: false,
                hasVersionMismatch: false,
                versionMismatchSummary: "",
                hasUnconfirmedMods: false,
                hasConfirmedMods: false,
                localAudits: Array.Empty<SubModAuditRecord>());
            Assert.Equal(RoomSyncRiskLevel.Info, rInfo.Level);

            // 3. Cross-platform Proton/Wine peer -> Elevated + non-empty BannerNotice naming peer
            var rProton = RuntimeSyncEnvProbe.EvaluateRoomRisk(
                peers,
                new Dictionary<byte, RuntimeEnvFingerprint> { [1] = winFp, [2] = protonFp },
                experimentalPhysicsOverride: true,
                experimentalParallelLogic: true,
                hasVersionMismatch: false,
                versionMismatchSummary: "",
                hasUnconfirmedMods: false,
                hasConfirmedMods: false,
                localAudits: Array.Empty<SubModAuditRecord>());
            Assert.Equal(RoomSyncRiskLevel.Elevated, rProton.Level);
            Assert.True(rProton.HasCrossPlatform);
            Assert.Contains("P2", rProton.CompactSummary);
            Assert.False(string.IsNullOrEmpty(rProton.BannerNotice));

            // 4. Tier B script mod -> Elevated; Tier C script mod -> High
            var tierBAudit = new[] { new SubModAuditRecord { Id = "ModB", Name = "ModB", Version = "1.0", Safety = SubModSyncSafety.SyncAffecting, RiskTier = SubModSyncRiskTier.TierB_LogicDll, Reason = "Hook CLife.AddDamage" } };
            var rTierB = RuntimeSyncEnvProbe.EvaluateRoomRisk(
                peers,
                new Dictionary<byte, RuntimeEnvFingerprint> { [1] = winFp, [2] = winFp },
                true, true, false, "", true, false, tierBAudit);
            Assert.Equal(RoomSyncRiskLevel.Elevated, rTierB.Level);
            Assert.True(rTierB.HasTierBMod);
            Assert.False(rTierB.HasTierCMod);

            var tierCAudit = new[] { new SubModAuditRecord { Id = "ModC", Name = "ModC", Version = "1.0", Safety = SubModSyncSafety.SyncAffecting, RiskTier = SubModSyncRiskTier.TierC_HighRiskDll, Reason = "Random..ctor" } };
            var rTierC = RuntimeSyncEnvProbe.EvaluateRoomRisk(
                peers,
                new Dictionary<byte, RuntimeEnvFingerprint> { [1] = winFp, [2] = winFp },
                true, true, false, "", true, false, tierCAudit);
            Assert.Equal(RoomSyncRiskLevel.High, rTierC.Level);
            Assert.True(rTierC.HasTierCMod);

            // 5. Core Math/LUT probe mismatch -> High
            var rCoreDiff = RuntimeSyncEnvProbe.EvaluateRoomRisk(
                peers,
                new Dictionary<byte, RuntimeEnvFingerprint> { [1] = winFp, [2] = coreDiffFp },
                true, true, false, "", false, false, Array.Empty<SubModAuditRecord>());
            Assert.Equal(RoomSyncRiskLevel.High, rCoreDiff.Level);
            Assert.True(rCoreDiff.HasCoreMathMismatch);
            Assert.False(string.IsNullOrEmpty(rCoreDiff.FullDetailText));
        }

        [Fact]
        public void PrecomputedWatcherPatch_SuppressesUpdateWatchDuringLoadingOrInitLevel()
        {
            var setDet = AccessTools.Property(typeof(LockstepClock), nameof(LockstepClock.IsDeterministicModeActive)).GetSetMethod(true);
            bool prevDet = LockstepClock.IsDeterministicModeActive;
            bool prevIaDet = DXGame.IsIADeterministic;
            bool prevLoading = LockstepClock.LoadingLevel;
            try
            {
                setDet.Invoke(null, new object[] { false });
                LockstepClock.LoadingLevel = true;
                Assert.True(PrecomputedWatcherPatch.Prefix(null, false, out long stateOff));
                Assert.Equal(0L, stateOff);

                setDet.Invoke(null, new object[] { true });
                bool allowDuringLoad = PrecomputedWatcherPatch.Prefix(null, false, out long stateLoad);
                Assert.False(allowDuringLoad);
                Assert.Equal(0L, stateLoad);
                PrecomputedWatcherPatch.Postfix(stateLoad); // Must be a safe no-op

                LockstepClock.LoadingLevel = false;
                LockstepClock.EnterInitLevel();
                LockstepClock.EnterInitLevel(); // Nested depth == 2
                Assert.True(LockstepClock.InInitLevel);
                Assert.True(ZombieWatcherFastPathPatch.Prefix(null));
                bool allowDuringInit = PrecomputedWatcherPatch.Prefix(null, false, out long stateInit);
                Assert.False(allowDuringInit);
                Assert.Equal(0L, stateInit);

                LockstepClock.ExitInitLevel();
                Assert.True(LockstepClock.InInitLevel); // Still depth == 1
                LockstepClock.ExitInitLevel();
                Assert.False(LockstepClock.InInitLevel);
                LockstepClock.ExitInitLevel(); // Must clamp cleanly to 0, never underflow
                Assert.False(LockstepClock.InInitLevel);

                // Verify ShowScene Prefix -> Postfix / Finalizer exception-safe pairing
                LevelLoadCompletePatch.Prefix(out bool showState);
                Assert.True(showState);
                Assert.True(LockstepClock.InInitLevel);
                LevelLoadCompletePatch.Finalizer(new InvalidOperationException("simulated"), showState);
                Assert.False(LockstepClock.InInitLevel);

                LockstepClock.EnterInitLevel();
                LockstepClock.DisableDeterministicSandbox();
                Assert.False(LockstepClock.InInitLevel);
                Assert.False(LockstepClock.LoadingLevel);
            }
            finally
            {
                setDet.Invoke(null, new object[] { prevDet });
                DXGame.IsIADeterministic = prevIaDet;
                LockstepClock.LoadingLevel = prevLoading;
                while (LockstepClock.InInitLevel)
                    LockstepClock.ExitInitLevel();
            }
        }

        private static void SetEntityIdAndCell(DXEntity entity, ulong id, int cellX, int cellY)
        {
            var fId = AccessTools.Field(typeof(DXEntity), "_ID") ?? AccessTools.Field(typeof(DXEntity), "ID");
            if (fId != null)
                fId.SetValue(entity, id);
            else
                AccessTools.Property(typeof(DXEntity), "ID")?.GetSetMethod(true)?.Invoke(entity, new object[] { id });

            entity.Position = new PointF(cellX + 0.5f, cellY + 0.5f);
        }
    }
}
