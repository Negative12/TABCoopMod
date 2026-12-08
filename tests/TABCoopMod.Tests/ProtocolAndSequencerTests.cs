using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using TABCoopMod.Commands;
using TABCoopMod.Core;
using TABCoopMod.Networking;
using Xunit;

namespace TABCoopMod.Tests
{
    public sealed class ProtocolAndSequencerTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void NetCommand_AllCommandTypes_RoundTripBitExact(bool compactWire)
        {
            bool prevMode = NetCommand.UseCompactWireFormat;
            NetCommand.UseCompactWireFormat = compactWire;
            try
            {
                foreach (NetCommandType cmdType in Enum.GetValues(typeof(NetCommandType)))
                {
                    var original = new NetCommand
                    {
                        Type = cmdType,
                        PlayerId = 3,
                        TargetSimTick = 124567,
                        IsShiftQueued = ((int)cmdType & 1) == 1,
                        CommandId = -42,
                        BuildingTypeName = "ZX.Entities.CommandCenter",
                        // Deliberately unsorted + mixed causal 0x6000... and low IDs to exercise signed 64-bit ZigZag delta coding
                        ExecutorEntityIds = new ulong[]
                        {
                            0x6000123450000015UL,
                            104857UL,
                            0x6000123450000099UL,
                            0x6000000010000001UL
                        },
                        TargetEntityId = 0x6000ABCDE0000007UL,
                        TargetPosition = new PointF(-12.75f, 348.125f),
                        TargetSize = new SizeF(3.5f, 4.25f),
                        TargetOrigin = new PointF(100.5f, 200.25f),
                        BuildingCellArea = new Rectangle(-5, 128, 3, 3),
                        IsBonusBuilding = true,
                        InstantBuild = ((int)cmdType & 2) != 0,
                        QueueSlotIndex = 4,
                        TargetPausedState = true,
                        GameSpeed = 2.5f,
                        MayorId = "CoopMayor_ZeroTransferFee_市长测试",
                        MayorOptionIndex = 1,
                        IsMayorFinalDecision = true,
                        TraceId = 0x90ABCDEFu
                    };

                    byte[] bytes;
                    using (var ms = new MemoryStream())
                    using (var w = new BinaryWriter(ms))
                    {
                        original.WriteTo(w);
                        bytes = ms.ToArray();
                    }

                    NetCommand decoded;
                    using (var ms = new MemoryStream(bytes))
                    using (var r = new BinaryReader(ms))
                    {
                        decoded = NetCommand.ReadFrom(r);
                        Assert.Equal(ms.Length, ms.Position);
                    }

                    Assert.Equal(original.Type, decoded.Type);
                    Assert.Equal(original.PlayerId, decoded.PlayerId);
                    Assert.Equal(original.TargetSimTick, decoded.TargetSimTick);
                    Assert.Equal(original.IsShiftQueued, decoded.IsShiftQueued);
                    Assert.Equal(original.CommandId, decoded.CommandId);
                    Assert.Equal(original.BuildingTypeName, decoded.BuildingTypeName);
                    Assert.Equal(original.ExecutorEntityIds, decoded.ExecutorEntityIds);
                    Assert.Equal(original.TargetEntityId, decoded.TargetEntityId);
                    Assert.Equal(original.TargetPosition, decoded.TargetPosition);
                    Assert.Equal(original.TargetSize, decoded.TargetSize);
                    Assert.Equal(original.TargetOrigin, decoded.TargetOrigin);
                    Assert.Equal(original.BuildingCellArea, decoded.BuildingCellArea);
                    Assert.Equal(original.IsBonusBuilding, decoded.IsBonusBuilding);
                    Assert.Equal(original.InstantBuild, decoded.InstantBuild);
                    Assert.Equal(original.QueueSlotIndex, decoded.QueueSlotIndex);
                    Assert.Equal(original.TargetPausedState, decoded.TargetPausedState);
                    Assert.Equal(original.GameSpeed, decoded.GameSpeed);
                    Assert.Equal(original.MayorId, decoded.MayorId);
                    Assert.Equal(original.MayorOptionIndex, decoded.MayorOptionIndex);
                    Assert.Equal(original.IsMayorFinalDecision, decoded.IsMayorFinalDecision);
                    Assert.Equal(original.TraceId, decoded.TraceId);
                }
            }
            finally
            {
                NetCommand.UseCompactWireFormat = prevMode;
            }
        }

        [Fact]
        public void MultipathCmdSequencer_DeduplicatesAndReordersScrambledDualPathEnvelopes()
        {
            var tx = new MultipathCmdSequencer("HostTx");
            var rx = new MultipathCmdSequencer("ClientRx");

            var envelopes = new Dictionary<uint, byte[]>();
            for (int i = 1; i <= 8; i++)
            {
                byte[] payload = BitConverter.GetBytes(i * 100);
                byte[] env = tx.WrapOutbound(targetPeerId: 2, PacketType.TurnInputBroadcast, payload, out uint seq);
                Assert.Equal((uint)i, seq);
                envelopes[seq] = env;
            }

            var delivered = new List<int>();
            void Feed(byte pathTag, uint seq)
            {
                using (var ms = new MemoryStream(envelopes[seq]))
                using (var reader = new BinaryReader(ms))
                {
                    rx.ReceiveEnvelope(senderId: 1, pathTag: pathTag, reader, (sender, pktType, innerReader) =>
                    {
                        Assert.Equal((byte)1, sender);
                        Assert.Equal(PacketType.TurnInputBroadcast, pktType);
                        delivered.Add(innerReader.ReadInt32());
                    });
                }
            }

            // Scrambled arrivals + redundant duplicates across Primary (0), DirectUDP (1), SteamP2P (2)
            Feed(1, 3);
            Feed(0, 2);
            Assert.Empty(delivered); // Waiting for seq 1

            Feed(2, 1); // Unlocks 1, 2, 3 immediately in FIFO order!
            Assert.Equal(new[] { 100, 200, 300 }, delivered);

            // Duplicate deliveries of 1, 2, 3 on slower paths must be dropped
            Feed(0, 1);
            Feed(1, 2);
            Feed(2, 3);
            Assert.Equal(3, delivered.Count);

            // Simulate primary path stalling on 4..6 while 7 arrives early on secondary, then failover replays recent ring
            Feed(1, 7);
            Assert.Equal(3, delivered.Count);

            List<byte[]> replayBatch = tx.GetRecentEnvelopesForFailover(targetPeerId: 2);
            Assert.NotNull(replayBatch);
            Assert.Equal(8, replayBatch.Count);

            foreach (byte[] replayEnv in replayBatch)
            {
                using (var ms = new MemoryStream(replayEnv))
                using (var reader = new BinaryReader(ms))
                {
                    rx.ReceiveEnvelope(senderId: 1, pathTag: 2, reader, (_, __, innerReader) =>
                    {
                        delivered.Add(innerReader.ReadInt32());
                    });
                }
            }

            Assert.Equal(new[] { 100, 200, 300, 400, 500, 600, 700, 800 }, delivered);

            // Generation bump on reconnect resets sequence back to 1 cleanly
            tx.ResetPeer(peerId: 2, bumpTxGeneration: true);
            byte[] freshEnv = tx.WrapOutbound(2, PacketType.PauseSyncControl, BitConverter.GetBytes(999), out uint freshSeq);
            Assert.Equal(1u, freshSeq);

            using (var ms = new MemoryStream(freshEnv))
            using (var reader = new BinaryReader(ms))
            {
                rx.ReceiveEnvelope(senderId: 1, pathTag: 0, reader, (_, pktType, innerReader) =>
                {
                    Assert.Equal(PacketType.PauseSyncControl, pktType);
                    delivered.Add(innerReader.ReadInt32());
                });
            }
            Assert.Equal(999, delivered[delivered.Count - 1]);
        }

        [Fact]
        public void MultipathCmdSequencer_EligibilityRules_ExcludeTransportControlFrames()
        {
            Assert.False(MultipathCmdSequencer.IsEligible(SendChannel.ReliableOrdered, PacketType.TurnInputBroadcast));
            Assert.False(MultipathCmdSequencer.IsEligible(SendChannel.UnreliableSequenced, PacketType.AllyCursorAndCamera));
            Assert.False(MultipathCmdSequencer.IsEligible(SendChannel.ReliableCommand, PacketType.HandshakeRequest));
            Assert.False(MultipathCmdSequencer.IsEligible(SendChannel.ReliableCommand, PacketType.DirectCutoverSync));
            Assert.False(MultipathCmdSequencer.IsEligible(SendChannel.ReliableCommand, PacketType.MultipathCmdEnvelope));

            Assert.True(MultipathCmdSequencer.IsEligible(SendChannel.ReliableCommand, PacketType.TurnInputBroadcast));
            Assert.True(MultipathCmdSequencer.IsEligible(SendChannel.ReliableCommand, PacketType.ClientInputReport));
            Assert.True(MultipathCmdSequencer.IsEligible(SendChannel.ReliableCommand, PacketType.SymmetricTurnInput));
        }

        [Fact]
        public void ChaosConfig_FromString_ParsesLatencyJitterLossSeedAndDisconnectWindows()
        {
            ChaosConfig cfg = ChaosConfig.FromString("latency=85;jitter=20;loss=0.04;disconnect=1500-2200,5000-6100;seed=777");

            Assert.True(cfg.Enabled);
            Assert.Equal(85, cfg.LatencyMs);
            Assert.Equal(20, cfg.JitterMs);
            Assert.Equal(0.04, cfg.LossRate, precision: 6);
            Assert.Equal(777, cfg.Seed);
            Assert.Equal(2, cfg.DisconnectWindows.Count);
            Assert.Equal(1500, cfg.DisconnectWindows[0].StartMs);
            Assert.Equal(2200, cfg.DisconnectWindows[0].EndMs);
            Assert.Equal(5000, cfg.DisconnectWindows[1].StartMs);
            Assert.Equal(6100, cfg.DisconnectWindows[1].EndMs);

            ChaosConfig clone = cfg.Clone();
            Assert.Equal(cfg.Seed, clone.Seed);
            Assert.Equal(2, clone.DisconnectWindows.Count);
        }

        [Fact]
        public void LocalTcpLoopbackTransport_ThreePlayerHandshake_SlotReuse_AndBulkCommandDelivery()
        {
            // Pick a free ephemeral loopback port so parallel sessions or active 27099 listeners never collide
            int port;
            var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            probe.Start();
            port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            using (var host = new LocalTcpLoopbackTransport { ListenPort = port })
            using (var clientA = new LocalTcpLoopbackTransport { JoinPort = port })
            using (var clientB = new LocalTcpLoopbackTransport { JoinPort = port })
            {
                byte[] receivedBulkOnB = null;
                int receivedCmdValueOnHost = 0;

                host.OnPacketReceived += (sender, type, r) =>
                {
                    if (type == PacketType.ClientInputReport)
                        receivedCmdValueOnHost = r.ReadInt32() + sender;
                };
                clientB.OnPacketReceived += (sender, type, r) =>
                {
                    if (type == PacketType.SnapshotChunk)
                    {
                        int len = r.ReadInt32();
                        receivedBulkOnB = r.ReadBytes(len);
                    }
                };

                host.StartHost(maxPlayers: 3);
                Assert.Single(host.ConnectedPeers); // Host itself occupies slot 1 in ConnectedPeers

                clientA.ConnectToHost($"127.0.0.1:{port}");
                PumpTransportsUntil(() => clientA.IsActive && clientA.LocalPlayerId == 2 && host.ConnectedPeers.Count == 2,
                    1500, host, clientA);
                Assert.Equal((byte)2, clientA.LocalPlayerId);

                clientB.ConnectToHost($"127.0.0.1:{port}");
                PumpTransportsUntil(() => clientB.IsActive && clientB.LocalPlayerId == 3 && host.ConnectedPeers.Count == 3,
                    1500, host, clientA, clientB);
                Assert.Equal((byte)3, clientB.LocalPlayerId);

                // Exchange ReliableCommand (ClientA -> Host) and 64 KB ReliableOrdered bulk (Host -> ClientB)
                var bulkPayload = new byte[65536];
                for (int i = 0; i < bulkPayload.Length; i++)
                    bulkPayload[i] = (byte)((i * 31 + 7) & 0xFF);

                clientA.SendToPeer(1, SendChannel.ReliableCommand, PacketType.ClientInputReport, w => w.Write(4200));
                host.SendToPeer(3, SendChannel.ReliableOrdered, PacketType.SnapshotChunk, w =>
                {
                    w.Write(bulkPayload.Length);
                    w.Write(bulkPayload);
                });

                PumpTransportsUntil(() => receivedCmdValueOnHost == 4202 && receivedBulkOnB != null,
                    2000, host, clientA, clientB);
                Assert.Equal(4202, receivedCmdValueOnHost);
                Assert.Equal(bulkPayload, receivedBulkOnB);

                // Regression check for v0.1.5 slot reuse: P2 leaves while P3 stays -> next client must reuse slot 2 (not drift to P4)
                clientA.Dispose();
                PumpTransportsUntil(() => host.ConnectedPeers.Count == 2, 1500, host, clientB);

                using (var clientRejoin = new LocalTcpLoopbackTransport { JoinPort = port })
                {
                    clientRejoin.ConnectToHost($"127.0.0.1:{port}");
                    PumpTransportsUntil(() => clientRejoin.IsActive && clientRejoin.LocalPlayerId == 2 && host.ConnectedPeers.Count == 3,
                        1500, host, clientB, clientRejoin);
                    Assert.Equal((byte)2, clientRejoin.LocalPlayerId);
                }
            }
        }

        private static void PumpTransportsUntil(Func<bool> condition, int timeoutMs, params INetworkTransport[] transports)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                for (int i = 0; i < transports.Length; i++)
                    transports[i]?.PollEvents();
                if (condition())
                    return;
                System.Threading.Thread.Sleep(5);
            }
            for (int i = 0; i < transports.Length; i++)
                transports[i]?.PollEvents();
            Assert.True(condition(), $"Transport condition timed out after {timeoutMs} ms.");
        }

        [Fact]
        public void ModLoaderSubModAuditor_ConcurrentAuditMod_IsThreadSafe()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "TABCoopMod_AuditorConcTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            try
            {
                string safeDir = Path.Combine(tempRoot, "SafeQoL");
                string unsafeDir = Path.Combine(tempRoot, "RulesMod");
                Directory.CreateDirectory(safeDir);
                Directory.CreateDirectory(unsafeDir);
                File.WriteAllText(Path.Combine(safeDir, "notes.txt"), "safe");
                File.WriteAllText(Path.Combine(unsafeDir, "ZXRules.dat"), "rules");

                const int workerCount = 8;
                const int iterationsPerWorker = 40;
                Parallel.For(0, workerCount, w =>
                {
                    for (int i = 0; i < iterationsPerWorker; i++)
                    {
                        // Vary id slightly so multiple threads race through cache-miss + LoggedAuditKeys.Add simultaneously.
                        string id = $"conc.mod.{i % 12}";
                        bool rules = (i & 1) == 1;
                        SubModAuditRecord rec = ModLoaderSubModAuditor.AuditMod(
                            id,
                            "ConcMod-" + (i % 12),
                            "1.0." + (i % 4),
                            isCampaign: false,
                            modPath: rules ? unsafeDir : safeDir,
                            primaryModAssembly: null);
                        Assert.Equal(rules ? SubModSyncSafety.SyncAffecting : SubModSyncSafety.ClientSafe, rec.Safety);
                    }
                });
            }
            finally
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }

        [Fact]
        public void CompareSymmetricTurnCommand_SortsDeterministicallyAcrossPeersInAllModes()
        {
            var cmds = new List<NetCommand>
            {
                new NetCommand { TargetSimTick = 120, PlayerId = 2, TraceId = 40, Type = NetCommandType.GroupMoveOrPatrol, CommandId = 2 },
                new NetCommand { TargetSimTick = 120, PlayerId = 1, TraceId = 99, Type = NetCommandType.PlaceBuilding, CommandId = 5 },
                new NetCommand { TargetSimTick = 120, PlayerId = 2, TraceId = 12, Type = NetCommandType.CancelQueuedOrder, CommandId = 3 },
                new NetCommand { TargetSimTick = 119, PlayerId = 3, TraceId = 5, Type = NetCommandType.ExecuteCommand, CommandId = 1 },
                // Identical (Tick, PlayerId, TraceId) falls back to (Type, CommandId)
                new NetCommand { TargetSimTick = 120, PlayerId = 1, TraceId = 99, Type = NetCommandType.ExecuteCommand, CommandId = 8 },
            };

            cmds.Sort(Sync.CoopSessionManager.CompareSymmetricTurnCommand);

            Assert.Equal(119, cmds[0].TargetSimTick);
            Assert.Equal((byte)1, cmds[1].PlayerId);
            Assert.Equal(NetCommandType.ExecuteCommand, cmds[1].Type);
            Assert.Equal((byte)1, cmds[2].PlayerId);
            Assert.Equal(NetCommandType.PlaceBuilding, cmds[2].Type);
            Assert.Equal(12u, cmds[3].TraceId);
            Assert.Equal(40u, cmds[4].TraceId);
        }

        [Fact]
        public void SessionStartConfigDigest_DetectsAnyParameterDifference()
        {
            ulong baseline = Sync.CoopSessionManager.ComputeSessionStartConfigDigest(
                startTick: 100,
                seed: 20261208,
                idCounter: 500000L,
                protoFlags: 0x3D,
                posQuant: 1024,
                velQuant: 0,
                balancePreset: Sync.CoopBalancePreset.Balanced,
                gameMode: Sync.CoopGameMode.Archon,
                spawnMode: Sync.MultiFactionSpawnMode.Separated,
                defeatRule: Sync.MultiFactionDefeatRule.AllBasesLost,
                isModCreatedLevel: true,
                swarmOptFlags: 7,
                waveCapDiv10: 2500,
                farKinMinDiv10: 1000,
                occupiedSlotMask: 0b011);

            ulong identical = Sync.CoopSessionManager.ComputeSessionStartConfigDigest(
                100, 20261208, 500000L, 0x3D, 1024, 0,
                Sync.CoopBalancePreset.Balanced, Sync.CoopGameMode.Archon,
                Sync.MultiFactionSpawnMode.Separated, Sync.MultiFactionDefeatRule.AllBasesLost,
                true, 7, 2500, 1000, 0b011);
            Assert.Equal(baseline, identical);

            // Mutating any lobby/session field must produce a different digest.
            Assert.NotEqual(baseline, Sync.CoopSessionManager.ComputeSessionStartConfigDigest(
                100, 20261208, 500000L, 0x3D, 1024, 0,
                Sync.CoopBalancePreset.BalancedPlus, Sync.CoopGameMode.Archon,
                Sync.MultiFactionSpawnMode.Separated, Sync.MultiFactionDefeatRule.AllBasesLost,
                true, 7, 2500, 1000, 0b011));
            Assert.NotEqual(baseline, Sync.CoopSessionManager.ComputeSessionStartConfigDigest(
                100, 20261208, 500000L, 0x3D, 1024, 0,
                Sync.CoopBalancePreset.Balanced, Sync.CoopGameMode.MultiFaction,
                Sync.MultiFactionSpawnMode.Separated, Sync.MultiFactionDefeatRule.AllBasesLost,
                true, 7, 2500, 1000, 0b011));
            Assert.NotEqual(baseline, Sync.CoopSessionManager.ComputeSessionStartConfigDigest(
                100, 20261208, 500000L, 0x3D, 1024, 0,
                Sync.CoopBalancePreset.Balanced, Sync.CoopGameMode.Archon,
                Sync.MultiFactionSpawnMode.Separated, Sync.MultiFactionDefeatRule.AllBasesLost,
                false, 7, 2500, 1000, 0b011));
            Assert.NotEqual(baseline, Sync.CoopSessionManager.ComputeSessionStartConfigDigest(
                100, 20261208, 500000L, 0x3D, 1024, 0,
                Sync.CoopBalancePreset.Balanced, Sync.CoopGameMode.Archon,
                Sync.MultiFactionSpawnMode.Separated, Sync.MultiFactionDefeatRule.AllBasesLost,
                true, 7, 2500, 1000, 0b111));
        }
    }
}
