using System;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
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
    }
}
