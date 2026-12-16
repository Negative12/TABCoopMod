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
    }
}
