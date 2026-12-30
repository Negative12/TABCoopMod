using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
using DXVision;
using HarmonyLib;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Networking;
using TABCoopMod.Patches;
using TABCoopMod.Sync;
using Xunit;

namespace TABCoopMod.Tests
{
    public sealed class FreezeAndDeadlockGuardTests
    {
        private sealed class DummyDXGame : DXGame
        {
            protected override void OnLoad() { }
        }

        [Fact]
        public void MiniMapTextureReloadQueue_DefersOffThreadCalls_DeduplicatesAndFlushesOnMainThread()
        {
            int prevMainTid = LockstepClock.MainThreadId;
            DXGame prevGame = DXGame.Current;
            MethodInfo mainTidSetter = AccessTools.PropertySetter(typeof(LockstepClock), nameof(LockstepClock.MainThreadId));
            Assert.NotNull(mainTidSetter);

            var dummyGame = (DXGame)FormatterServices.GetUninitializedObject(typeof(DummyDXGame));
            var imgA = (DXImage)FormatterServices.GetUninitializedObject(typeof(DXImageBitmap));
            var imgB = (DXImage)FormatterServices.GetUninitializedObject(typeof(DXImageBitmap));

            MiniMapTextureReloadQueue.ResetCountersForTests();
            try
            {
                Assert.NotNull(DxImageReLoadInGpuDeferPatch.TargetMethod());
                Assert.NotNull(DxSceneRenderObjectGpuFlushPatch.TargetMethod());

                int mainTid = Thread.CurrentThread.ManagedThreadId;
                int workerTid = mainTid + 1;

                // Never defer when MainThreadId is unset, on MainThread, or when game is null/disposing.
                Assert.False(MiniMapTextureReloadQueue.ShouldDeferCurrentThread(0, workerTid, dummyGame));
                Assert.False(MiniMapTextureReloadQueue.ShouldDeferCurrentThread(mainTid, mainTid, dummyGame));
                Assert.False(MiniMapTextureReloadQueue.ShouldDeferCurrentThread(mainTid, workerTid, null));

                DXGame.Current = dummyGame;
                Assert.True(MiniMapTextureReloadQueue.ShouldDeferCurrentThread(mainTid, workerTid, dummyGame));

                // Passing through Prefix on main thread leaves immediate execution enabled.
                mainTidSetter.Invoke(null, new object[] { mainTid });
                Assert.True(DxImageReLoadInGpuDeferPatch.Prefix(imgA));
                Assert.Equal(0, MiniMapTextureReloadQueue.PendingCount);

                // Calling Prefix from a worker thread defers execution (returns false) and deduplicates repeats.
                mainTidSetter.Invoke(null, new object[] { workerTid });
                Assert.False(DxImageReLoadInGpuDeferPatch.Prefix(imgA));
                Assert.False(DxImageReLoadInGpuDeferPatch.Prefix(imgA));
                Assert.False(DxImageReLoadInGpuDeferPatch.Prefix(imgB));
                Assert.Equal(2, MiniMapTextureReloadQueue.PendingCount);
                Assert.Equal(2, MiniMapTextureReloadQueue.TotalDeferredCount);

                // Flushing isolates individual failures so imgB still reloads even if imgA throws.
                var flushedOrder = new List<DXImage>();
                int count = MiniMapTextureReloadQueue.FlushPendingOnMainThread(img =>
                {
                    flushedOrder.Add(img);
                    if (ReferenceEquals(img, imgA))
                        throw new InvalidOperationException("Simulated D3D9 device error");
                });

                Assert.Equal(1, count);
                Assert.Equal(0, MiniMapTextureReloadQueue.PendingCount);
                Assert.Equal(2, flushedOrder.Count);
                Assert.Same(imgA, flushedOrder[0]);
                Assert.Same(imgB, flushedOrder[1]);

                // Clear drops queued references cleanly.
                MiniMapTextureReloadQueue.Enqueue(imgA);
                Assert.Equal(1, MiniMapTextureReloadQueue.PendingCount);
                MiniMapTextureReloadQueue.Clear();
                Assert.Equal(0, MiniMapTextureReloadQueue.PendingCount);
            }
            finally
            {
                MiniMapTextureReloadQueue.ResetCountersForTests();
                mainTidSetter.Invoke(null, new object[] { prevMainTid });
                DXGame.Current = prevGame;
            }
        }

        [Fact]
        public void TcpRxFrameBuffer_ReassemblesFragmentedHeaderAndPayload_WithoutBlockingOrOverReading()
        {
            byte[] payload1 = new byte[] { 10, 20, 30, 40, 50, 60, 70 };
            byte[] frame1 = LocalTcpLoopbackTransport.BuildFrameFromPayload(2, PacketType.TurnInputBroadcast, payload1);
            byte[] frame2 = LocalTcpLoopbackTransport.BuildFrameFromPayload(3, PacketType.RttPing, Array.Empty<byte>());

            byte[] wire = new byte[frame1.Length + frame2.Length];
            Buffer.BlockCopy(frame1, 0, wire, 0, frame1.Length);
            Buffer.BlockCopy(frame2, 0, wire, frame1.Length, frame2.Length);

            var rx = new TcpRxFrameBuffer();
            int cursor = 0;
            int chunkAllowance = 0;
            var decodedFrames = new List<(byte Sender, PacketType Type, byte[] Payload)>();

            // Drip-feed 1..3 bytes per poll tick so header and payload both split across PollEvents calls.
            int[] stepSizes = { 2, 3, 3, 2, 1, 4, 3, 2, 1, 2 };
            foreach (int step in stepSizes)
            {
                chunkAllowance = Math.Min(step, wire.Length - cursor);
                while (chunkAllowance > 0)
                {
                    var status = rx.FeedAvailable(
                        (buf, off, count) =>
                        {
                            Assert.True(count <= chunkAllowance, $"Read {count} exceeded available {chunkAllowance}");
                            Buffer.BlockCopy(wire, cursor, buf, off, count);
                            cursor += count;
                            chunkAllowance -= count;
                            return count;
                        },
                        () => chunkAllowance,
                        defaultSenderId: 9,
                        out byte senderId,
                        out PacketType pktType,
                        out byte[] payload);

                    if (status == TcpRxFeedStatus.NeedMoreData)
                        break;

                    Assert.Equal(TcpRxFeedStatus.FrameReady, status);
                    decodedFrames.Add((senderId, pktType, payload));
                }
            }

            Assert.Equal(wire.Length, cursor);
            Assert.False(rx.HasPartialFrame);
            Assert.Equal(2, decodedFrames.Count);
            Assert.Equal((byte)2, decodedFrames[0].Sender);
            Assert.Equal(PacketType.TurnInputBroadcast, decodedFrames[0].Type);
            Assert.Equal(payload1, decodedFrames[0].Payload);
            Assert.Equal((byte)3, decodedFrames[1].Sender);
            Assert.Equal(PacketType.RttPing, decodedFrames[1].Type);
            Assert.Empty(decodedFrames[1].Payload);

            // Corrupt magic header must fail deterministically as InvalidFrame.
            var corruptRx = new TcpRxFrameBuffer();
            byte[] badMagic = new byte[] { 0x00, 0x42, 0x01, 0x01, 0, 0, 0, 0 };
            int badOffset = 0;
            var badStatus = corruptRx.FeedAvailable(
                (buf, off, count) =>
                {
                    Buffer.BlockCopy(badMagic, badOffset, buf, off, count);
                    badOffset += count;
                    return count;
                },
                () => badMagic.Length - badOffset,
                defaultSenderId: 1,
                out _,
                out _,
                out _);
            Assert.Equal(TcpRxFeedStatus.InvalidFrame, badStatus);
        }

        [Fact]
        public void LocalTcpLoopbackTransport_PollEvents_DoesNotBlockOnPartialTcpSegment()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            using (var host = new LocalTcpLoopbackTransport { ListenPort = port })
            using (var rawClient = new TcpClient())
            {
                PeerInfo joinedPeer = null;
                host.OnPeerConnected += p => joinedPeer = p;
                host.StartHost(maxPlayers: 2);

                rawClient.NoDelay = true;
                rawClient.Connect(IPAddress.Loopback, port);
                using (NetworkStream rawStream = rawClient.GetStream())
                {
                    byte[] handshakeFrame = LocalTcpLoopbackTransport.BuildFrame(0, PacketType.HandshakeRequest, w =>
                    {
                        w.Write("SlowSegmentPeer");
                        w.Write(ModInfo.HandshakeVersionTag);
                        w.Write(true);
                    });

                    // Split the 8-byte header cleanly in half (4 bytes) so DataAvailable=true with incomplete frame.
                    rawStream.Write(handshakeFrame, 0, 4);
                    rawStream.Flush();
                    Thread.Sleep(25);

                    var sw = Stopwatch.StartNew();
                    host.PollEvents();
                    sw.Stop();
                    Assert.True(sw.ElapsedMilliseconds < 250, $"Host PollEvents blocked on partial header ({sw.ElapsedMilliseconds}ms)");
                    Assert.Null(joinedPeer);

                    // Send remaining header bytes + 2 bytes of payload (still incomplete frame).
                    rawStream.Write(handshakeFrame, 4, 6);
                    rawStream.Flush();
                    Thread.Sleep(25);

                    sw.Restart();
                    host.PollEvents();
                    sw.Stop();
                    Assert.True(sw.ElapsedMilliseconds < 250, $"Host PollEvents blocked on partial payload ({sw.ElapsedMilliseconds}ms)");
                    Assert.Null(joinedPeer);

                    // Send final tail of handshake frame; Host finishes reassembling without stall.
                    rawStream.Write(handshakeFrame, 10, handshakeFrame.Length - 10);
                    rawStream.Flush();

                    long deadline = Environment.TickCount + 1500;
                    while (joinedPeer == null && Environment.TickCount < deadline)
                    {
                        host.PollEvents();
                        Thread.Sleep(10);
                    }

                    Assert.NotNull(joinedPeer);
                    Assert.StartsWith("SlowSegmentPeer#", joinedPeer.PlayerName);
                }
            }
        }

        [Fact]
        public void MapDrawerEnergyLockGuardPatch_ReleasesLeakedLockOnException_WithoutClearingPreHeldLock()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            MethodBase target = MapDrawerEnergyLockGuardPatch.TargetMethod();
            Assert.NotNull(target);
            Assert.Equal(ObfuscatedSymbols.Method_MapLayers_UpdateEnergyCells, target.Name);

            Type mapLayersType = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXSystemMapLayers);
            Assert.NotNull(mapLayersType);

            object fakeMapLayers = FormatterServices.GetUninitializedObject(mapLayersType);
            FieldInfo lockField = AccessTools.Field(mapLayersType, ObfuscatedSymbols.Field_MapLayers_EnergyLock);
            Assert.NotNull(lockField);

            var energyLock = new DXSimpleLock();
            lockField.SetValue(fakeMapLayers, energyLock);
            Assert.True(energyLock.Available);

            // Case 1: Lock was available on entry, acquired by body, then exception escaped -> Finalizer must Exit().
            MapDrawerEnergyLockGuardPatch.Prefix(fakeMapLayers, out DXSimpleLock captured);
            Assert.Same(energyLock, captured);

            energyLock.Enter();
            Assert.False(energyLock.Available);

            var simulatedEx = new InvalidOperationException("Simulated PathFinder failure");
            Exception returned = MapDrawerEnergyLockGuardPatch.Finalizer(simulatedEx, captured);
            Assert.Same(simulatedEx, returned);
            Assert.True(energyLock.Available);

            // Normal completion with null exception leaves lock alone.
            energyLock.Enter();
            Assert.Null(MapDrawerEnergyLockGuardPatch.Finalizer(null, captured));
            Assert.False(energyLock.Available);
            energyLock.Exit();
            Assert.True(energyLock.Available);

            // Case 2: Lock was already held before Prefix entered -> Prefix must NOT capture it for forced unlock.
            energyLock.Enter();
            MapDrawerEnergyLockGuardPatch.Prefix(fakeMapLayers, out DXSimpleLock notCaptured);
            Assert.Null(notCaptured);
            Exception propagated = MapDrawerEnergyLockGuardPatch.Finalizer(simulatedEx, notCaptured);
            Assert.Same(simulatedEx, propagated);
            Assert.False(energyLock.Available);
            energyLock.Exit();
        }

        [Fact]
        public void MiniMapTextureReloadQueue_DefersOffThreadLoadAndUnload_PreservesDisposesAcrossClear_AndSkipsDisposedImages()
        {
            int prevMainTid = LockstepClock.MainThreadId;
            DXGame prevGame = DXGame.Current;
            MethodInfo mainTidSetter = AccessTools.PropertySetter(typeof(LockstepClock), nameof(LockstepClock.MainThreadId));
            FieldInfo removeFlagField = AccessTools.Field(typeof(DXImage), "_RemoveFromInstances");
            Assert.NotNull(mainTidSetter);
            Assert.NotNull(removeFlagField);

            var dummyGame = (DXGame)FormatterServices.GetUninitializedObject(typeof(DummyDXGame));
            var imgLoad = (DXImage)FormatterServices.GetUninitializedObject(typeof(DXImageBitmap));
            var imgDisposed = (DXImage)FormatterServices.GetUninitializedObject(typeof(DXImageBitmap));
            var imgUnload = (DXImage)FormatterServices.GetUninitializedObject(typeof(DXImageBitmap));
            var imgNative = (DXImage)FormatterServices.GetUninitializedObject(typeof(DXImageNativeTexture));
            var fakeTex = new object();

            MiniMapTextureReloadQueue.ResetCountersForTests();
            try
            {
                Assert.NotNull(DxImageLoadInGpuDeferPatch.TargetMethod());
                MethodBase disposeTarget = DxImageDisposeUnloadDeferPatch.TargetMethod();
                MethodBase setBitmapTarget = DxImageSetBitmapUnloadDeferPatch.TargetMethod();
                Assert.NotNull(disposeTarget);
                Assert.NotNull(setBitmapTarget);
                Assert.NotNull(DxImageClearGpuFlushPatch.TargetMethod());

                // Neither replacement target may contain IL exception filters (which break MonoMod rewriting).
                Assert.DoesNotContain(
                    disposeTarget.GetMethodBody().ExceptionHandlingClauses,
                    c => c.Flags == ExceptionHandlingClauseOptions.Filter);
                Assert.DoesNotContain(
                    setBitmapTarget.GetMethodBody().ExceptionHandlingClauses,
                    c => c.Flags == ExceptionHandlingClauseOptions.Filter);

                int mainTid = Thread.CurrentThread.ManagedThreadId;
                int workerTid = mainTid + 1;
                DXGame.Current = dummyGame;

                // On main thread: LoadInGPU, Dispose unload guard, and SetBitmap unload guard pass through.
                mainTidSetter.Invoke(null, new object[] { mainTid });
                imgUnload.GPUTexture = fakeTex;
                Assert.True(DxImageLoadInGpuDeferPatch.Prefix(imgLoad));
                Assert.True(DxImageDisposeUnloadDeferPatch.Prefix(imgUnload));
                Assert.Same(fakeTex, imgUnload.GPUTexture);
                Assert.True(DxImageSetBitmapUnloadDeferPatch.Prefix(imgUnload, null, out bool setBmpDeferredMain));
                Assert.False(setBmpDeferredMain);
                Assert.Same(fakeTex, imgUnload.GPUTexture);
                Assert.Equal(0, MiniMapTextureReloadQueue.PendingCount);
                Assert.Equal(0, MiniMapTextureReloadQueue.PendingDisposeCount);

                // On worker thread: already-loaded images pass through, while unloaded DXImageNativeTexture
                // binds NativeData directly without entering DXImage.LoadTextureInGPU()'s lock(DXGame.SyncDrawing)
                // (or defers cleanly if NativeData is still null).
                mainTidSetter.Invoke(null, new object[] { workerTid });
                var nativeBacking = new object();
                ((DXImageNativeTexture)imgNative).NativeData = nativeBacking;
                Assert.False(DxImageLoadInGpuDeferPatch.Prefix(imgNative));
                Assert.Same(nativeBacking, imgNative.GPUTexture);
                Assert.Equal(0, MiniMapTextureReloadQueue.PendingCount);
                Assert.True(DxImageLoadInGpuDeferPatch.Prefix(imgNative));
                Assert.True(DxImageLoadInGpuDeferPatch.Prefix(imgUnload));
                Assert.Equal(0, MiniMapTextureReloadQueue.PendingCount);

                var imgNativeEmpty = (DXImageNativeTexture)FormatterServices.GetUninitializedObject(typeof(DXImageNativeTexture));
                Assert.False(DxImageLoadInGpuDeferPatch.Prefix(imgNativeEmpty));
                Assert.Equal(1, MiniMapTextureReloadQueue.PendingCount);
                MiniMapTextureReloadQueue.Clear();

                // Unloaded image on worker thread is deferred with IsUsedInGPU set; Load->Reload upgrades cleanly.
                Assert.False(DxImageLoadInGpuDeferPatch.Prefix(imgLoad));
                Assert.True(imgLoad.IsUsedInGPU);
                Assert.False(DxImageReLoadInGpuDeferPatch.Prefix(imgLoad));
                Assert.False(DxImageLoadInGpuDeferPatch.Prefix(imgLoad));
                Assert.Equal(1, MiniMapTextureReloadQueue.PendingCount);

                // Already-disposed image is skipped when flushed.
                Assert.False(DxImageLoadInGpuDeferPatch.Prefix(imgDisposed));
                removeFlagField.SetValue(imgDisposed, true);
                Assert.Equal(2, MiniMapTextureReloadQueue.PendingCount);

                // Dispose() on worker thread detaches GPUTexture immediately and enqueues raw handle while letting Dispose finish.
                Assert.True(DxImageDisposeUnloadDeferPatch.Prefix(imgUnload));
                Assert.Null(imgUnload.GPUTexture);
                Assert.Equal(1, MiniMapTextureReloadQueue.PendingDisposeCount);
                Assert.Equal(1, MiniMapTextureReloadQueue.TotalDeferredDisposeCount);

                // Clear() drops pending image loads/reloads but retains detached GPU texture disposals.
                MiniMapTextureReloadQueue.Clear();
                Assert.Equal(0, MiniMapTextureReloadQueue.PendingCount);
                Assert.Equal(1, MiniMapTextureReloadQueue.PendingDisposeCount);

                // Re-enqueue imgLoad and imgDisposed, then verify disposes flush BEFORE loads and disposed images are skipped.
                Assert.False(DxImageLoadInGpuDeferPatch.Prefix(imgLoad));
                Assert.False(DxImageLoadInGpuDeferPatch.Prefix(imgDisposed));
                var events = new List<string>();
                int flushedLoads = MiniMapTextureReloadQueue.FlushPendingOnMainThread(
                    img => events.Add(ReferenceEquals(img, imgLoad) ? "load:imgLoad" : "load:other"),
                    tex =>
                    {
                        Assert.Same(fakeTex, tex);
                        events.Add("dispose:fakeTex");
                    });

                Assert.Equal(1, flushedLoads);
                Assert.Equal(0, MiniMapTextureReloadQueue.PendingCount);
                Assert.Equal(0, MiniMapTextureReloadQueue.PendingDisposeCount);
                Assert.Equal(1, MiniMapTextureReloadQueue.TotalFlushedDisposeCount);
                Assert.Equal(new[] { "dispose:fakeTex", "load:imgLoad" }, events);

                // SetBitmap() on worker thread detaches old texture AND Postfix re-enqueues LoadInGPU on main thread.
                imgUnload.GPUTexture = fakeTex;
                Assert.True(DxImageSetBitmapUnloadDeferPatch.Prefix(imgUnload, null, out bool setBmpDeferredWorker));
                Assert.True(setBmpDeferredWorker);
                Assert.Null(imgUnload.GPUTexture);
                Assert.Equal(1, MiniMapTextureReloadQueue.PendingDisposeCount);
                DxImageSetBitmapUnloadDeferPatch.Postfix(imgUnload, setBmpDeferredWorker);
                Assert.True(imgUnload.IsUsedInGPU);
                Assert.Equal(1, MiniMapTextureReloadQueue.PendingCount);

                var drained = new List<object>();
                Assert.Equal(1, MiniMapTextureReloadQueue.FlushPendingDisposesOnMainThread(t => drained.Add(t)));
                Assert.Single(drained);
                Assert.Same(fakeTex, drained[0]);
                Assert.Equal(0, MiniMapTextureReloadQueue.PendingDisposeCount);
            }
            finally
            {
                MiniMapTextureReloadQueue.ResetCountersForTests();
                mainTidSetter.Invoke(null, new object[] { prevMainTid });
                DXGame.Current = prevGame;
            }
        }

        [Fact]
        public void CoopSessionManager_AllyStates_HandlesConcurrentReadWriteAndClearWithoutException()
        {
            CoopSessionManager.AllyStates.Clear();
            Exception writerEx = null;
            Exception readerEx = null;
            int stop = 0;

            try
            {
                var writer = new Thread(() =>
                {
                    try
                    {
                        for (int i = 0; i < 4000; i++)
                        {
                            byte pid = (byte)((i % 3) + 1);
                            CoopSessionManager.AllyStates[pid] = new CoopSessionManager.AllyVisualState
                            {
                                PlayerId = pid,
                                LastUpdatedUtc = DateTime.UtcNow
                            };
                            if ((i & 7) == 0)
                                CoopSessionManager.AllyStates.TryRemove(pid, out _);
                            if ((i & 63) == 0)
                                CoopSessionManager.AllyStates.Clear();
                        }
                    }
                    catch (Exception ex)
                    {
                        writerEx = ex;
                    }
                    finally
                    {
                        Volatile.Write(ref stop, 1);
                    }
                });

                var reader = new Thread(() =>
                {
                    try
                    {
                        while (Volatile.Read(ref stop) == 0)
                        {
                            _ = CoopSessionManager.AllyStates.ContainsKey(2);
                            foreach (var kv in CoopSessionManager.AllyStates)
                            {
                                _ = kv.Key;
                                _ = kv.Value?.PlayerId;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        readerEx = ex;
                    }
                });

                writer.Start();
                reader.Start();
                writer.Join();
                reader.Join();

                Assert.Null(writerEx);
                Assert.Null(readerEx);
            }
            finally
            {
                CoopSessionManager.AllyStates.Clear();
            }
        }

        [Fact]
        public void DeterministicTaskPatch_SerializesAllForOverloadsWhenHoldingSyncDrawing_EvenOutsideDeterministicMode()
        {
            object prevSyncDrawing = DXGame.SyncDrawing;
            bool prevDet = LockstepClock.IsDeterministicModeActive;
            var testLock = new object();
            try
            {
                DXGame.SyncDrawing = testLock;
                typeof(LockstepClock).GetProperty(nameof(LockstepClock.IsDeterministicModeActive))
                    ?.SetValue(null, false);

                Assert.False(DeterministicTaskPatch.ShouldSerializeForSyncDrawing(null));
                Assert.False(DeterministicTaskPatch.ShouldSerializeForSyncDrawing(testLock));

                int sumIdx = 0;
                int rangeStart = -1, rangeEnd = -1;
                int threadArg = -1;

                // Without holding DXGame.SyncDrawing and outside deterministic mode: passes through to TPL.
                Assert.True(DeterministicTaskPatch.ForIndex.Prefix(0, 4, i => sumIdx += i));
                Assert.True(DeterministicTaskPatch.ForRange.Prefix(2, 6, (a, b) => { rangeStart = a; rangeEnd = b; }));
                Assert.True(DeterministicTaskPatch.ForRangeWithThread.Prefix(1, 5, (a, b, t) => { threadArg = t; }));
                Assert.Equal(0, sumIdx);
                Assert.Equal(-1, rangeStart);
                Assert.Equal(-1, threadArg);

                // While holding DXGame.SyncDrawing (e.g. ZXSystemGameLevel minimap terrain bake -> RenderObjectToBitmap):
                // all 3 overloads must run sequentially on the calling thread instead of Task.WaitAll across TPL workers.
                lock (testLock)
                {
                    Assert.True(DeterministicTaskPatch.ShouldSerializeForSyncDrawing(testLock));
                    Assert.False(DeterministicTaskPatch.ForIndex.Prefix(1, 5, i => sumIdx += i));
                    Assert.False(DeterministicTaskPatch.ForRange.Prefix(2, 7, (a, b) => { rangeStart = a; rangeEnd = b; }));
                    Assert.False(DeterministicTaskPatch.ForRangeWithThread.Prefix(3, 9, (a, b, t) => { rangeStart += a; rangeEnd += b; threadArg = t; }));
                }

                Assert.Equal(1 + 2 + 3 + 4, sumIdx);
                Assert.Equal(5, rangeStart);
                Assert.Equal(16, rangeEnd);
                Assert.Equal(0, threadArg);
            }
            finally
            {
                DXGame.SyncDrawing = prevSyncDrawing;
                typeof(LockstepClock).GetProperty(nameof(LockstepClock.IsDeterministicModeActive))
                    ?.SetValue(null, prevDet);
            }
        }

        [Fact]
        public void DXSystemLockSystemsLeakGuard_RecoversLeakedReadersSoEnterWriteLockDoesNotSpinForever()
        {
            int prevMainTid = LockstepClock.MainThreadId;
            bool prevLogicActive = LockstepClock.LogicTickActive;
            MethodInfo mainTidSetter = AccessTools.PropertySetter(typeof(LockstepClock), nameof(LockstepClock.MainThreadId));
            Assert.NotNull(mainTidSetter);

            try
            {
                var targets = new List<MethodBase>(DXSystemLockSystemsLeakGuardPatch.TargetMethods());
                Assert.Equal(2, targets.Count);

                mainTidSetter.Invoke(null, new object[] { Thread.CurrentThread.ManagedThreadId });
                LockstepClock.LogicTickActive = false;

                var rwLock = new DXSimpleReadWriteLock();

                // Fast path: 0 readers -> does nothing and returns false immediately.
                Assert.False(DXSystemLockSystemsLeakGuardPatch.RecoverLeakedReadersBeforeWriteLock(
                    rwLock, game: null, maxWaitMs: 300, idleConfirmMs: 30));

                // Active reader that releases promptly -> waits cleanly without forced recovery.
                rwLock.EnterReadLock();
                LockstepClock.LogicTickActive = true;
                var releaser = new Thread(() =>
                {
                    Thread.Sleep(25);
                    rwLock.ExitReadLock();
                    LockstepClock.LogicTickActive = false;
                });
                releaser.Start();
                Assert.False(DXSystemLockSystemsLeakGuardPatch.RecoverLeakedReadersBeforeWriteLock(
                    rwLock, game: null, maxWaitMs: 500, idleConfirmMs: 40));
                releaser.Join();

                // Simulate a leaked EnterReadLock() (exception skipped ExitReadLock in DXGame.UpdateGameLogic/SetCamera).
                rwLock.EnterReadLock();
                LockstepClock.LogicTickActive = false;
                Assert.True(DXSystemLockSystemsLeakGuardPatch.RecoverLeakedReadersBeforeWriteLock(
                    rwLock, game: null, maxWaitMs: 500, idleConfirmMs: 30));

                // EnterWriteLock must now succeed immediately instead of spinlocking forever at 100% CPU.
                rwLock.EnterWriteLock();
                rwLock.ExitWriteLock();
            }
            finally
            {
                LockstepClock.LogicTickActive = prevLogicActive;
                mainTidSetter.Invoke(null, new object[] { prevMainTid });
            }
        }

        [Fact]
        public void CampaignLaunchNoticeAndSteamP2PTransport_MarshalOffThreadCallsToMainThread()
        {
            int curTid = Thread.CurrentThread.ManagedThreadId;
            int otherTid = curTid + 77;

            Assert.False(CampaignHubSyncManager.ShouldDeferHostLaunchNoticeToMainThread(0, curTid));
            Assert.False(CampaignHubSyncManager.ShouldDeferHostLaunchNoticeToMainThread(curTid, curTid));
            Assert.True(CampaignHubSyncManager.ShouldDeferHostLaunchNoticeToMainThread(otherTid, curTid));

            Assert.False(SteamP2PTransport.ShouldMarshalSendToMainThread(0, curTid));
            Assert.False(SteamP2PTransport.ShouldMarshalSendToMainThread(curTid, curTid));
            Assert.True(SteamP2PTransport.ShouldMarshalSendToMainThread(otherTid, curTid));

            // Verify SteamP2PTransport.SendToPeer / Broadcast called from a worker thread enqueue onto
            // _mainThreadActions without touching non-thread-safe dictionaries.
            int prevMainTid = LockstepClock.MainThreadId;
            MethodInfo mainTidSetter = AccessTools.PropertySetter(typeof(LockstepClock), nameof(LockstepClock.MainThreadId));
            Assert.NotNull(mainTidSetter);

            var steam = (SteamP2PTransport)FormatterServices.GetUninitializedObject(typeof(SteamP2PTransport));
            var mainActions = new System.Collections.Concurrent.ConcurrentQueue<Action>();
            AccessTools.Field(typeof(SteamP2PTransport), "_mainThreadActions").SetValue(steam, mainActions);
            AccessTools.Property(typeof(SteamP2PTransport), nameof(SteamP2PTransport.IsActive))
                .GetSetMethod(true)
                .Invoke(steam, new object[] { true });

            try
            {
                mainTidSetter.Invoke(null, new object[] { otherTid });
                steam.SendToPeer(2, SendChannel.ReliableCommand, PacketType.CampaignHubAction, w => w.Write((byte)6));
                steam.Broadcast(SendChannel.ReliableCommand, PacketType.LobbyRosterSync, w => w.Write(123));

                Assert.Equal(2, mainActions.Count);

                // Verify CampaignHubSyncManager.Reset() clears any pending deferred host launch notice.
                AccessTools.Field(typeof(CampaignHubSyncManager), "_hasPendingHostLaunchNotice").SetValue(null, true);
                Assert.True(CampaignHubSyncManager.HasPendingHostLaunchNoticeForTest);
                CampaignHubSyncManager.Reset();
                Assert.False(CampaignHubSyncManager.HasPendingHostLaunchNoticeForTest);
            }
            finally
            {
                mainTidSetter.Invoke(null, new object[] { prevMainTid });
            }
        }
    }
}
