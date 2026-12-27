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
                string dataDir = Path.Combine(tempRoot, "RulesMod");
                string dllDir = Path.Combine(tempRoot, "LogicDllMod");
                Directory.CreateDirectory(safeDir);
                Directory.CreateDirectory(dataDir);
                Directory.CreateDirectory(dllDir);
                File.WriteAllText(Path.Combine(safeDir, "notes.txt"), "safe");
                File.WriteAllText(Path.Combine(dataDir, "ZXRules.dat"), "rules");
                File.WriteAllText(Path.Combine(dllDir, "ZXRules.dat"), "rules");
                File.WriteAllBytes(Path.Combine(dllDir, "Custom.dll"), new byte[] { 0x4D, 0x5A, 0x01 });

                const int workerCount = 8;
                const int iterationsPerWorker = 40;
                Parallel.For(0, workerCount, w =>
                {
                    for (int i = 0; i < iterationsPerWorker; i++)
                    {
                        // Vary id slightly so multiple threads race through cache-miss + LoggedAuditKeys.Add simultaneously.
                        string id = $"conc.mod.{i % 12}";
                        int bucket = i % 3;
                        string dir = bucket == 0 ? safeDir : (bucket == 1 ? dataDir : dllDir);
                        SubModSyncSafety expected = bucket == 0
                            ? SubModSyncSafety.ClientSafe
                            : (bucket == 1 ? SubModSyncSafety.CertifiedSynced : SubModSyncSafety.SyncAffecting);
                        SubModAuditRecord rec = ModLoaderSubModAuditor.AuditMod(
                            id,
                            "ConcMod-" + (i % 12),
                            "1.0." + (i % 4),
                            isCampaign: false,
                            modPath: dir,
                            primaryModAssembly: null);
                        Assert.Equal(expected, rec.Safety);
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

        [Fact]
        public void LanEndpointStore_ParsesNormalizesAndPersistsMultiHistoryAndLegacyFiles()
        {
            string tempFile = Path.Combine(Path.GetTempPath(), $"TABCoopMod_LanStore_{Guid.NewGuid():N}.txt");
            try
            {
                Assert.True(LanEndpointStore.TryParseEndpoint("192.168.1.10:27099", out string h1, out int p1, out string n1));
                Assert.Equal("192.168.1.10", h1);
                Assert.Equal(27099, p1);
                Assert.Equal("192.168.1.10:27099", n1);

                Assert.True(LanEndpointStore.TryParseEndpoint("  node.sakurafrp.com:37099 ", out string h2, out int p2, out string n2));
                Assert.Equal("node.sakurafrp.com", h2);
                Assert.Equal(37099, p2);
                Assert.Equal("node.sakurafrp.com:37099", n2);

                Assert.True(LanEndpointStore.TryParseEndpoint("frp.example.org", out string h3, out int p3, out string n3));
                Assert.Equal("frp.example.org", h3);
                Assert.Equal(27099, p3);
                Assert.Equal("frp.example.org:27099", n3);

                Assert.True(LanEndpointStore.TryParseEndpoint("[2001:db8::1]:38000", out string h4, out int p4, out string n4));
                Assert.Equal("2001:db8::1", h4);
                Assert.Equal(38000, p4);
                Assert.Equal("[2001:db8::1]:38000", n4);

                Assert.False(LanEndpointStore.TryParseEndpoint("http://frp.example.org:27099", out _, out _, out _));
                Assert.False(LanEndpointStore.TryParseEndpoint("192.168.1.10:99999", out _, out _, out _));
                Assert.False(LanEndpointStore.TryParseEndpoint("bad host:27099", out _, out _, out _));

                // Seed legacy single-entry format
                File.WriteAllText(tempFile, "# legacy\nlast_join=legacy.frp.net:31000\nlast_host_port=27105\n");
                LanEndpointStore.SetTestFilePath(tempFile);
                Assert.Equal("legacy.frp.net:31000", LanEndpointStore.LastJoinAddress);
                Assert.Equal(27105, LanEndpointStore.LastHostPort);
                Assert.Single(LanEndpointStore.SavedJoinAddresses);

                // Default 127.0.0.1:27099 is not added to auto-probe history, but custom tunnel port 127.0.0.1:27100 is.
                LanEndpointStore.SaveLastJoin("127.0.0.1:27099");
                Assert.Equal("127.0.0.1:27099", LanEndpointStore.LastJoinAddress);
                Assert.Single(LanEndpointStore.SavedJoinAddresses);

                LanEndpointStore.SaveLastJoin("127.0.0.1:27100");
                for (int i = 1; i <= 10; i++)
                    LanEndpointStore.SaveLastJoin($"tunnel{i}.sakurafrp.com:{37000 + i}");

                Assert.Equal(LanEndpointStore.MaxHistoryCount, LanEndpointStore.SavedJoinAddresses.Count);
                Assert.Equal("tunnel10.sakurafrp.com:37010", LanEndpointStore.SavedJoinAddresses[0]);

                // Re-joining an older entry promotes it to MRU slot 0 without duplicating
                LanEndpointStore.SaveLastJoin("tunnel5.sakurafrp.com:37005");
                Assert.Equal(LanEndpointStore.MaxHistoryCount, LanEndpointStore.SavedJoinAddresses.Count);
                Assert.Equal("tunnel5.sakurafrp.com:37005", LanEndpointStore.SavedJoinAddresses[0]);

                // Reload from disk preserves history & MRU ordering
                LanEndpointStore.SetTestFilePath(tempFile);
                Assert.Equal("tunnel5.sakurafrp.com:37005", LanEndpointStore.LastJoinAddress);
                Assert.Equal(LanEndpointStore.MaxHistoryCount, LanEndpointStore.SavedJoinAddresses.Count);

                Assert.True(LanEndpointStore.RemoveSavedJoin("tunnel5.sakurafrp.com:37005"));
                Assert.Equal("tunnel10.sakurafrp.com:37010", LanEndpointStore.LastJoinAddress);

                LanEndpointStore.ClearSavedJoins();
                Assert.Empty(LanEndpointStore.SavedJoinAddresses);
                Assert.Equal(string.Empty, LanEndpointStore.LastJoinAddress);
            }
            finally
            {
                LanEndpointStore.SetTestFilePath(null);
                try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
            }
        }

        [Fact]
        public async Task LanRoomDiscovery_DiscoversLoopbackLanUdpAndSavedEndpoints_AndDeduplicatesByRoomId()
        {
            int AllocateFreeTcpPort()
            {
                var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                l.Start();
                int p = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
                l.Stop();
                return p;
            }

            int AllocateFreeUdpPort()
            {
                using (var u = new System.Net.Sockets.UdpClient(0))
                    return ((System.Net.IPEndPoint)u.Client.LocalEndPoint).Port;
            }

            int loopTcpPort = AllocateFreeTcpPort();
            int lanTcpPort = AllocateFreeTcpPort();
            int frpTcpPort = AllocateFreeTcpPort();
            int lanUdpPort = AllocateFreeUdpPort();
            int unusedUdpPort = AllocateFreeUdpPort();

            using (var loopHost = new LocalTcpLoopbackTransport
            {
                IsLanMode = false,
                ListenPort = loopTcpPort
            })
            using (var lanHost = new LocalTcpLoopbackTransport
            {
                IsLanMode = true,
                BindAddress = "0.0.0.0",
                HostDisplayName = "LanHostAlpha",
                ListenPort = lanTcpPort,
                DiscoveryUdpPortOverride = lanUdpPort
            })
            using (var frpHost = new LocalTcpLoopbackTransport
            {
                IsLanMode = true,
                BindAddress = "0.0.0.0",
                HostDisplayName = "FrpHostBeta",
                ListenPort = frpTcpPort,
                DiscoveryUdpPortOverride = unusedUdpPort // Not scanned by UDP; must be found via saved TCP probe
            })
            {
                loopHost.StartHost(3);
                lanHost.StartHost(3);
                frpHost.StartHost(3);

                var savedEndpoints = new[]
                {
                    $"127.0.0.1:{lanTcpPort}", // Also reachable by UDP; must deduplicate with LAN discovery
                    $"127.0.0.1:{frpTcpPort}"  // Only reachable via TCP saved/frp probe
                };

                Task<DiscoveryPassResult> scanTask = Task.Run(() => LanRoomDiscovery.DiscoverRooms(
                    savedEndpoints: savedEndpoints,
                    probeLoopback: true,
                    probeLanUdp: true,
                    probeSavedTcp: true,
                    loopbackPort: loopTcpPort,
                    udpDiscoveryPort: lanUdpPort,
                    loopbackTimeoutMs: 500,
                    udpListenWindowMs: 400,
                    savedTcpTimeoutMs: 900));

                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (!scanTask.IsCompleted && sw.ElapsedMilliseconds < 5000)
                {
                    loopHost.PollEvents();
                    lanHost.PollEvents();
                    frpHost.PollEvents();
                    await Task.Delay(5);
                }

                Assert.True(scanTask.IsCompleted, "Discovery scan did not finish within timeout.");
                DiscoveryPassResult result = await scanTask;
                Assert.Equal(2, result.SavedEndpointsProbed);

                // Expect exactly 3 distinct rooms (lanHost deduplicated across UDP + saved TCP).
                Assert.Equal(3, result.Rooms.Count);

                var loopRoom = result.Rooms.Find(r => r.TcpPort == loopTcpPort);
                Assert.NotNull(loopRoom);
                Assert.Equal(DiscoveredRoomSource.LocalLoopback, loopRoom.Source);
                Assert.False(loopRoom.IsLanMode);
                Assert.True(loopRoom.IsJoinable);
                Assert.Equal("[本机]", loopRoom.GetSourceLabel());

                var lanRoom = result.Rooms.Find(r => r.TcpPort == lanTcpPort);
                Assert.NotNull(lanRoom);
                Assert.Equal("LanHostAlpha", lanRoom.HostName);
                Assert.True(lanRoom.IsLanMode);
                Assert.True(lanRoom.VersionMatched);
                Assert.True(lanRoom.IsJoinable);

                var frpRoom = result.Rooms.Find(r => r.TcpPort == frpTcpPort);
                Assert.NotNull(frpRoom);
                Assert.Equal(DiscoveredRoomSource.SavedEndpoint, frpRoom.Source);
                Assert.Equal("FrpHostBeta", frpRoom.HostName);
                Assert.True(frpRoom.IsLanMode);
                Assert.True(frpRoom.VersionMatched);
                Assert.True(frpRoom.IsJoinable);
            }
        }

        [Fact]
        public void LanRoomDiscovery_ReplyWireAndMergeSort_PrefersLanOverFrpAndFlagsVersionMismatch()
        {
            const uint nonce = 0x12345678u;
            byte[] replyCurrent = LanRoomDiscovery.BuildDiscoveryReply(nonce, new LanDiscoveryHostSnapshot
            {
                RoomInstanceId = 999UL,
                TcpPort = 27100,
                PlayerCount = 1,
                MaxPlayers = 3,
                RoomPhase = 1,
                GameMode = 1,
                IsLanMode = true,
                HostName = "Alice",
                VersionTag = ModInfo.HandshakeVersionTag
            });

            Assert.True(LanRoomDiscovery.TryParseDiscoveryReply(
                replyCurrent,
                replyCurrent.Length,
                nonce,
                System.Net.IPAddress.Parse("192.168.1.42").MapToIPv6(),
                2.5,
                out var lanRoom));
            Assert.Equal(DiscoveredRoomSource.LanBroadcast, lanRoom.Source);
            Assert.Equal("192.168.1.42:27100", lanRoom.ConnectTarget);
            Assert.Equal("[局域网]", lanRoom.GetSourceLabel());
            Assert.True(lanRoom.VersionMatched);
            Assert.True(lanRoom.IsJoinable);

            // Wrong nonce must be ignored
            Assert.False(LanRoomDiscovery.TryParseDiscoveryReply(
                replyCurrent, replyCurrent.Length, nonce + 1,
                System.Net.IPAddress.Parse("192.168.1.42"), 1.0, out _));

            // Simulate same room also seen via saved frp endpoint + another mismatched version room
            var frpDup = new DiscoveredRoomInfo
            {
                Source = DiscoveredRoomSource.SavedEndpoint,
                ConnectTarget = "node.sakurafrp.com:37099",
                HostAddress = "203.0.113.10",
                TcpPort = 37099,
                RoomInstanceId = 999UL,
                HostName = "Alice",
                PlayerCount = 1,
                MaxPlayers = 3,
                VersionTag = ModInfo.HandshakeVersionTag,
                RttMs = 35.0,
                IsLanMode = true
            };
            Assert.Equal("[frp/远程]", frpDup.GetSourceLabel());

            var mismatchRoom = new DiscoveredRoomInfo
            {
                Source = DiscoveredRoomSource.LanBroadcast,
                ConnectTarget = "192.168.1.88:27099",
                HostAddress = "192.168.1.88",
                TcpPort = 27099,
                RoomInstanceId = 888UL,
                HostName = "OldHost",
                PlayerCount = 1,
                MaxPlayers = 3,
                VersionTag = "0.0.1-old",
                RttMs = 1.0,
                IsLanMode = true
            };
            Assert.False(mismatchRoom.VersionMatched);
            Assert.False(mismatchRoom.IsJoinable);

            var merged = new List<DiscoveredRoomInfo>();
            LanRoomDiscovery.MergeAndSortRooms(new[] { frpDup, mismatchRoom, lanRoom }, merged);
            Assert.Equal(2, merged.Count);
            Assert.Equal("192.168.1.42:27100", merged[0].ConnectTarget); // Joinable LAN beat frp dup & mismatch
            Assert.Equal("192.168.1.88:27099", merged[1].ConnectTarget);
        }

        [Fact]
        public void CoopSessionManager_SnapshotChunk_StaleTokenAndDuplicateBeginAreIgnoredCleanly()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            const System.Reflection.BindingFlags StaticAll =
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            var mOnPacket = typeof(TABCoopMod.Sync.CoopSessionManager).GetMethod("OnPacketReceived", StaticAll);
            var fIncoming = typeof(TABCoopMod.Sync.CoopSessionManager).GetField("_incomingChunks", StaticAll);
            var fExpected = typeof(TABCoopMod.Sync.CoopSessionManager).GetField("_expectedChunks", StaticAll);
            var fLastAssemToken = typeof(TABCoopMod.Sync.CoopSessionManager).GetField("_lastAssembledSnapshotToken", StaticAll);
            var fLastAssemChunks = typeof(TABCoopMod.Sync.CoopSessionManager).GetField("_lastAssembledChunks", StaticAll);
            var fIncomingToken = typeof(TABCoopMod.Sync.CoopSessionManager).GetField("_incomingSnapshotToken", StaticAll);

            Assert.NotNull(mOnPacket);
            Assert.NotNull(fIncoming);
            Assert.NotNull(fExpected);
            Assert.NotNull(fLastAssemToken);
            Assert.NotNull(fLastAssemChunks);
            Assert.NotNull(fIncomingToken);

            TABCoopMod.Sync.CoopSessionManager.StopSession();
            try
            {
                fLastAssemToken.SetValue(null, 5);
                fLastAssemChunks.SetValue(null, 3);
                fExpected.SetValue(null, 0);
                fIncomingToken.SetValue(null, 0);

                var incoming = (System.Collections.IDictionary)fIncoming.GetValue(null);
                Assert.Empty(incoming);

                void Deliver(PacketType pt, Action<System.IO.BinaryWriter> write)
                {
                    using (var ms = new System.IO.MemoryStream())
                    using (var bw = new System.IO.BinaryWriter(ms))
                    {
                        write(bw);
                        bw.Flush();
                        ms.Position = 0;
                        using (var br = new System.IO.BinaryReader(ms))
                        {
                            mOnPacket.Invoke(null, new object[] { (byte)1, pt, br });
                        }
                    }
                }

                // Retransmitted chunk from already-assembled token=5 or older token=4 must NOT enter _incomingChunks.
                byte[] dummy = { 1, 2, 3, 4 };
                Deliver(PacketType.SnapshotChunk, w => { w.Write(1); w.Write(dummy.Length); w.Write(dummy); w.Write(5); });
                Deliver(PacketType.SnapshotChunk, w => { w.Write(2); w.Write(dummy.Length); w.Write(dummy); w.Write(4); });
                Assert.Empty(incoming);
                Assert.Equal(0, (int)fIncomingToken.GetValue(null));

                // Duplicate SnapshotBegin from assembled token=5 must stay ignored without buffering anything.
                Deliver(PacketType.SnapshotBegin, w =>
                {
                    w.Write(12);
                    w.Write(3);
                    w.Write("chk");
                    w.Write(99);
                    w.Write(1000L);
                    w.Write("stem");
                    w.Write(5);
                });
                Assert.Empty(incoming);
                Assert.Equal(0, (int)fExpected.GetValue(null));

                // Newer snapshot token=6 arriving ahead of SnapshotBegin is buffered properly.
                Deliver(PacketType.SnapshotChunk, w => { w.Write(0); w.Write(dummy.Length); w.Write(dummy); w.Write(6); });
                Assert.Single(incoming);
                Assert.Equal(6, (int)fIncomingToken.GetValue(null));
            }
            finally
            {
                TABCoopMod.Sync.CoopSessionManager.StopSession();
            }
        }

        [Fact]
        public void DirectFastPath_AsymmetricTx_StillFlushesAcks_AndLobbyResetClearsBreaker()
        {
            using (var host = new DirectFastPathManager(isHost: true))
            using (var client = new DirectFastPathManager(isHost: false))
            {
                host.SetLocalPlayerId(1);
                client.SetLocalPlayerId(2);

                int hostCutovers = 0;
                host.PeerDirectCutoverNeeded += (pid, _) => System.Threading.Interlocked.Increment(ref hostCutovers);

                host.SetRemotePeerCandidates(2, host.SessionToken, new[]
                {
                    new DirectEndpointCandidate
                    {
                        Kind = DirectCandidateKind.LanIPv4,
                        Address = System.Net.IPAddress.Loopback,
                        Port = client.LocalUdpPort
                    }
                });
                client.SetRemotePeerCandidates(1, host.SessionToken, new[]
                {
                    new DirectEndpointCandidate
                    {
                        Kind = DirectCandidateKind.LanIPv4,
                        Address = System.Net.IPAddress.Loopback,
                        Port = host.LocalUdpPort
                    }
                });

                // Wait for ProbePing / ProbePong handshake in both directions
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 2500 && System.Threading.Volatile.Read(ref hostCutovers) == 0)
                    System.Threading.Thread.Sleep(10);
                Assert.True(System.Threading.Volatile.Read(ref hostCutovers) > 0, "DirectFastPath did not verify bidirectional probe in time.");

                // Enable TX ONLY on Host (asymmetric state: Client TX remains false!)
                host.EnableDirectTxAfterBarrier(2, peerSide: true);
                Assert.True(host.IsPeerDirectActive(2));
                Assert.False(client.IsPeerDirectActive(1));

                byte[] received = null;
                byte[] sample = new byte[512];
                for (int i = 0; i < sample.Length; i++) sample[i] = (byte)(i & 0xFF);
                Assert.True(host.TrySendPacket(2, SendChannel.ReliableCommand, PacketType.SessionStart, sample));

                sw.Restart();
                bool ackedOnHost = false;
                while (sw.ElapsedMilliseconds < 2000)
                {
                    while (client.TryDequeueIncoming(out var pkt))
                    {
                        if (pkt.Type == PacketType.SessionStart)
                            received = pkt.Payload;
                    }
                    // Verify Host TX drained its unacked message (proving Client sent KindAckOnly despite TxEnabled==false)
                    const System.Reflection.BindingFlags InstAll =
                        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;
                    var peersMap = (System.Collections.IDictionary)typeof(DirectFastPathManager).GetField("_peers", InstAll).GetValue(host);
                    object peer2 = peersMap[(byte)2];
                    object cmdTx = peer2.GetType().GetField("CmdTx", InstAll).GetValue(peer2);
                    var unacked = (System.Collections.ICollection)cmdTx.GetType().GetField("UnackedMessages", InstAll).GetValue(cmdTx);
                    if (received != null && unacked.Count == 0)
                    {
                        ackedOnHost = true;
                        break;
                    }
                    System.Threading.Thread.Sleep(10);
                }

                Assert.NotNull(received);
                Assert.Equal(sample, received);
                Assert.True(ackedOnHost, "Host CmdTx did not receive KindAckOnly from Client while Client TxEnabled == false.");
                Assert.False(host.IsPeerCircuitBroken(2));

                // Simulate a tripped circuit breaker on Host and verify Return-to-Lobby reset clears it cleanly
                const System.Reflection.BindingFlags Any =
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;
                var hPeers = (System.Collections.IDictionary)typeof(DirectFastPathManager).GetField("_peers", Any).GetValue(host);
                object hp2 = hPeers[(byte)2];
                hp2.GetType().GetField("CircuitBroken", Any).SetValue(hp2, true);
                hp2.GetType().GetField("ConsecutiveDataStalls", Any).SetValue(hp2, 3);
                Assert.True(host.IsPeerCircuitBroken(2));

                host.ResetCircuitBreakersAndProbesForLobby();
                Assert.False(host.IsPeerCircuitBroken(2));
                Assert.Equal(0, (int)hp2.GetType().GetField("ConsecutiveDataStalls", Any).GetValue(hp2));
            }
        }

        [Fact]
        public void CoopSessionManager_AdaptiveSnapshotBackoffAndOrderedRetransmitDedup()
        {
            double scale = TABCoopMod.Testing.TestHarnessConfig.TimeoutScale;
            // Unmeasured / fast links start at >= 5s and request up to 64 chunks
            Assert.True(Sync.CoopSessionManager.ComputeAdaptiveSnapshotStallThresholdMs(0.0, 0) >= 5000.0 * scale);
            Assert.Equal(64, Sync.CoopSessionManager.ComputeAdaptiveSnapshotRequestBatchCap(1024.0 * 1024.0));

            // Slow 15 KB/s link (~2.13s/chunk): wait > 6.5s so normal streaming does not retransmit, and cap batch at 16
            double slowWait0 = Sync.CoopSessionManager.ComputeAdaptiveSnapshotStallThresholdMs(15.0 * 1024.0, 0);
            double slowWait2 = Sync.CoopSessionManager.ComputeAdaptiveSnapshotStallThresholdMs(15.0 * 1024.0, 2);
            Assert.True(slowWait0 > 6500.0 * scale, $"Expected >{6500.0 * scale}ms on 15 KB/s link, got {slowWait0}");
            Assert.True(slowWait2 > slowWait0, "Expected exponential backoff across stall streaks");
            Assert.True(slowWait2 <= 22000.0 * scale);
            Assert.Equal(16, Sync.CoopSessionManager.ComputeAdaptiveSnapshotRequestBatchCap(15.0 * 1024.0));

            // Ordered retransmit dedup:
            // 1) Never sent via ordered stream -> do not skip (DirectUDP fallback recovery)
            Assert.False(Sync.CoopSessionManager.ShouldSkipOrderedSnapshotRetransmit(0.0, 50000.0, 200000, 1.0));
            // 2) Sent 4s ago -> skip regardless of queue bytes
            Assert.True(Sync.CoopSessionManager.ShouldSkipOrderedSnapshotRetransmit(10000.0, 14000.0, 0, 1.0));
            // 3) Sent 20s ago while queue still has backlog -> skip duplicate re-enqueue
            Assert.True(Sync.CoopSessionManager.ShouldSkipOrderedSnapshotRetransmit(10000.0, 30000.0, 128000, 1.0));
            // 4) Sent 10s ago and queue has drained -> allow retransmit
            Assert.False(Sync.CoopSessionManager.ShouldSkipOrderedSnapshotRetransmit(10000.0, 20000.0, 0, 1.0));
            // 5) Sent 50s ago even with backlog -> allow fallback retransmit
            Assert.False(Sync.CoopSessionManager.ShouldSkipOrderedSnapshotRetransmit(10000.0, 60000.0, 128000, 1.0));
        }

        [Fact]
        public void LanTcpBulkStallLimit_VirtualLanRouteSelection_FastRecovery_AndHeavySwarmL3Thresholds()
        {
            double scale = TABCoopMod.Testing.TestHarnessConfig.TimeoutScale;

            // 1. VirtualLan bulk snapshot streaming must tolerate normal TCP congestion pauses (>963ms)
            Assert.Equal(1500.0, LanTcpUpgradeManager.ComputeStallDemoteLimitMs(DirectCandidateKind.VirtualLan, 0L, 1.0));
            Assert.Equal(4500.0, LanTcpUpgradeManager.ComputeStallDemoteLimitMs(DirectCandidateKind.VirtualLan, 512 * 1024L, 1.0));
            Assert.Equal(2800.0, LanTcpUpgradeManager.ComputeStallDemoteLimitMs(DirectCandidateKind.LanIPv4, 0L, 1.0));
            Assert.Equal(6000.0, LanTcpUpgradeManager.ComputeStallDemoteLimitMs(DirectCandidateKind.LanIPv4, 512 * 1024L, 1.0));

            // 2. Unmeasured VirtualLan (0 KB/s after reconnect) yields to proven >=2 MB/s Direct StunIPv4;
            //    physical LanIPv4 stays on LAN TCP.
            Assert.True(SteamP2PTransport.ShouldPreferAlternateSnapshotRouteOverVirtualLan(DirectCandidateKind.VirtualLan, 0u, 3086u));
            Assert.False(SteamP2PTransport.ShouldPreferAlternateSnapshotRouteOverVirtualLan(DirectCandidateKind.VirtualLan, 0u, 1500u));
            Assert.False(SteamP2PTransport.ShouldPreferAlternateSnapshotRouteOverVirtualLan(DirectCandidateKind.LanIPv4, 0u, 3086u));
            Assert.True(SteamP2PTransport.ShouldPreferAlternateSnapshotRouteOverVirtualLan(DirectCandidateKind.VirtualLan, 1000u, 1600u));

            // 3. Collapsed stall rate (0.1 KB/s = 102 B/s) requests 64 chunks, and active recovery with
            //    progress uses short burst wait (900..1500ms) and 128-chunk batches instead of 5s x 16 chunks.
            Assert.Equal(64, Sync.CoopSessionManager.ComputeAdaptiveSnapshotRequestBatchCap(102.4));
            Assert.Equal(16, Sync.CoopSessionManager.ComputeAdaptiveSnapshotRequestBatchCap(15.0 * 1024.0));
            Assert.True(Sync.CoopSessionManager.ComputeSnapshotRecoveryWaitMs(102.4, 0, recoveryActive: false, madeProgressSinceLastReq: false) >= 5000.0 * scale);
            Assert.Equal(1500.0 * scale, Sync.CoopSessionManager.ComputeSnapshotRecoveryWaitMs(102.4, 0, recoveryActive: true, madeProgressSinceLastReq: true));
            Assert.Equal(900.0 * scale, Sync.CoopSessionManager.ComputeSnapshotRecoveryWaitMs(512.0 * 1024.0, 0, recoveryActive: true, madeProgressSinceLastReq: true));
            Assert.Equal(128, Sync.CoopSessionManager.ComputeSnapshotRecoveryBatchCap(102.4, recoveryActive: true, madeProgressSinceLastReq: true));
            Assert.Equal(128, Sync.CoopSessionManager.ComputeSnapshotRecoveryBatchCap(512.0 * 1024.0, recoveryActive: true, madeProgressSinceLastReq: true));
            Assert.Equal(16, Sync.CoopSessionManager.ComputeSnapshotRecoveryBatchCap(15.0 * 1024.0, recoveryActive: true, madeProgressSinceLastReq: true));

            // 4. Heavy-swarm L3 SevereNearPosDrift raises threshold/streak/cooldown while preserving
            //    normal-play sensitivity and structural L3 20s floor.
            Assert.Equal(100, Sync.CoopSessionManager.ComputeSevereNearPosL3Threshold(nearPlayerCompared: 5000, missingNonZombieOnClient: 0, isHeavySwarm: false));
            Assert.Equal(4, Sync.CoopSessionManager.ComputeSevereNearPosL3RequiredStreak(isHeavySwarm: false));
            Assert.Equal(20000.0, Sync.CoopSessionManager.ComputeL3ResyncCooldownMs(isPurePosOnlyL3: true, isHeavySwarm: false));

            Assert.Equal(300, Sync.CoopSessionManager.ComputeSevereNearPosL3Threshold(nearPlayerCompared: 3000, missingNonZombieOnClient: 0, isHeavySwarm: true));
            Assert.Equal(600, Sync.CoopSessionManager.ComputeSevereNearPosL3Threshold(nearPlayerCompared: 9000, missingNonZombieOnClient: 0, isHeavySwarm: true));
            Assert.Equal(150, Sync.CoopSessionManager.ComputeSevereNearPosL3Threshold(nearPlayerCompared: 9000, missingNonZombieOnClient: 6, isHeavySwarm: true));
            Assert.Equal(6, Sync.CoopSessionManager.ComputeSevereNearPosL3RequiredStreak(isHeavySwarm: true));
            Assert.Equal(120000.0, Sync.CoopSessionManager.ComputeL3ResyncCooldownMs(isPurePosOnlyL3: true, isHeavySwarm: true));
            Assert.Equal(20000.0, Sync.CoopSessionManager.ComputeL3ResyncCooldownMs(isPurePosOnlyL3: false, isHeavySwarm: true));
        }

        [Fact]
        public void AsyncPosAlign_DefenseFavorDeadlockClosed_AndWidePosDriftAbsorbsZeroCombatMicroDrift()
        {
            // 1. Client/Host defense-zone favorKeepFar pairing must have ZERO deadlock band:
            //    whenever Client defers an engaged zombie at dist >= 1.25 cells, Host accepts pulling it outward.
            float distSqH_Mid = 10.0f * 10.0f;
            float distSqC_MidPlus15 = 11.5f * 11.5f;
            Assert.True(Sync.CoopSessionManager.ShouldClientDeferDefenseNudgeToFavorFar(
                hasCurDist: true, dist: 1.5f, distSqC: distSqC_MidPlus15, distSqH: distSqH_Mid));
            float hostMinMid = Sync.CoopSessionManager.ComputeHostFavorMinOutwardDist(
                isBoss: false, isEngagedOrDamaged: true, hostCurDistSq: distSqH_Mid);
            Assert.True(1.5f >= hostMinMid, $"Expected Host min outward ({hostMinMid}) <= 1.5f to prevent deadlock");

            // Small <1.25 cell same-side nudge away from wall contact converges directly on Client (not deferred)
            float distSqC_MidPlus08 = 10.8f * 10.8f;
            Assert.False(Sync.CoopSessionManager.ShouldClientDeferDefenseNudgeToFavorFar(
                hasCurDist: true, dist: 0.8f, distSqC: distSqC_MidPlus08, distSqH: distSqH_Mid));

            // Lateral drift along the wall (same radial distance) converges directly on Client
            Assert.False(Sync.CoopSessionManager.ShouldClientDeferDefenseNudgeToFavorFar(
                hasCurDist: true, dist: 2.0f, distSqC: distSqH_Mid, distSqH: distSqH_Mid));

            // Wall-contact zone (<3.5 cells from player structure): Client still protects at >=0.35 radAdv,
            // and Host lowers engaged minOutwardDist to 0.50 cells so wall-biting zombies pull back cleanly.
            float distSqH_Wall = 2.0f * 2.0f;
            float distSqC_WallPlus06 = 2.6f * 2.6f;
            Assert.True(Sync.CoopSessionManager.ShouldClientDeferDefenseNudgeToFavorFar(
                hasCurDist: true, dist: 0.6f, distSqC: distSqC_WallPlus06, distSqH: distSqH_Wall));
            float hostMinWall = Sync.CoopSessionManager.ComputeHostFavorMinOutwardDist(
                isBoss: false, isEngagedOrDamaged: true, hostCurDistSq: distSqH_Wall);
            Assert.True(0.6f >= hostMinWall, $"Expected wall-contact Host min outward ({hostMinWall}) <= 0.6f");

            // Outside defense zone (!hasCurDist) never pulls inward onto base
            Assert.True(Sync.CoopSessionManager.ShouldClientDeferDefenseNudgeToFavorFar(
                hasCurDist: false, dist: 0.8f, distSqC: float.MaxValue, distSqH: distSqH_Mid));

            // 2. L2 widePosDrift absorbs zero-combat-impact 0.5-cell micro-drift (like log Reload #1:
            //    NearD2=20, NearD5=1550, NearRms=0.50, LifeDiff=0, nonZMiss=0), while still catching real splits.
            Assert.False(Sync.CoopSessionManager.EvaluateWideNearPosDrift(
                nearPlayerCompared: 12000, nearPlayerDrifted5: 1550, nearPlayerDrifted2: 20,
                nearPlayerRms: 0.50f, lifeDiffCount: 0, missingNonZombieOnClient: 0));
            Assert.True(Sync.CoopSessionManager.EvaluateWideNearPosDrift(
                nearPlayerCompared: 1000, nearPlayerDrifted5: 120, nearPlayerDrifted2: 65,
                nearPlayerRms: 1.40f, lifeDiffCount: 20, missingNonZombieOnClient: 0));
            Assert.True(Sync.CoopSessionManager.EvaluateWideNearPosDrift(
                nearPlayerCompared: 1000, nearPlayerDrifted5: 250, nearPlayerDrifted2: 15,
                nearPlayerRms: 0.90f, lifeDiffCount: 20, missingNonZombieOnClient: 0));
            Assert.True(Sync.CoopSessionManager.EvaluateWideNearPosDrift(
                nearPlayerCompared: 2000, nearPlayerDrifted5: 40, nearPlayerDrifted2: 25,
                nearPlayerRms: 1.00f, lifeDiffCount: 0, missingNonZombieOnClient: 3));
        }

        private sealed class FakeHostSnapshotTransport : INetworkTransport, ITransportDiagnostics
        {
            public bool IsActive => true;
            public bool IsHost => true;
            public byte LocalPlayerId => 1;
            public IReadOnlyList<PeerInfo> ConnectedPeers { get; } = new List<PeerInfo>
            {
                new PeerInfo { PlayerId = 1, FactionSlot = 1, PlayerName = "Host" },
                new PeerInfo { PlayerId = 2, FactionSlot = 2, PlayerName = "P2Client" },
                new PeerInfo { PlayerId = 3, FactionSlot = 3, PlayerName = "P3Client" }
            };
            public long PendingBulkBytesForPeer2;
            public bool IsDirectConnected => false;
            public string ActivePathSummary => "Fake";
            public double ActiveDirectRttMs => 10.0;
            public string GetDebugStatsLine() => "Fake";
            public bool TryGetPeerDiagnostics(byte peerPlayerId, out PeerConnectionDiag diag)
            {
                diag = new PeerConnectionDiag { PlayerId = peerPlayerId, PathSummary = "Fake" };
                return true;
            }
            public bool TryGetPeerOutboundBulkPendingBytes(byte peerPlayerId, out long pendingBytes)
            {
                pendingBytes = peerPlayerId == 2 ? PendingBulkBytesForPeer2 : 0L;
                return true;
            }
            public bool IsSnapshotPeerOrderedStream(byte peerPlayerId) => true;
            public event Action<byte, PacketType, System.IO.BinaryReader> OnPacketReceived { add { } remove { } }
            public event Action<PeerInfo> OnPeerConnected { add { } remove { } }
            public event Action<byte> OnPeerDisconnected { add { } remove { } }
            public event Action<string, string, string> OnVersionMismatch { add { } remove { } }
            public void StartHost(int maxPlayers = 3) { }
            public void ConnectToHost(string targetAddressOrSteamId) { }
            public void DisconnectPeer(byte playerId) { }
            public void SendToPeer(byte targetPlayerId, SendChannel channel, PacketType type, Action<System.IO.BinaryWriter> writePayload) { }
            public void Broadcast(SendChannel channel, PacketType type, Action<System.IO.BinaryWriter> writePayload) { }
            public void PollEvents() { }
            public void SyncPeers(IEnumerable<PeerInfo> authoritativePeers) { }
            public void OnReturningToLobby() { }
            public void Dispose() { }
        }

        [Fact]
        public void CoopSessionManager_SnapshotChunk_MalformedLengthsAndSizeMismatchDoNotLockToken()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            const System.Reflection.BindingFlags StaticAll =
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            var mOnPacket = typeof(Sync.CoopSessionManager).GetMethod("OnPacketReceived", StaticAll);
            var fIncoming = typeof(Sync.CoopSessionManager).GetField("_incomingChunks", StaticAll);
            var fExpected = typeof(Sync.CoopSessionManager).GetField("_expectedChunks", StaticAll);
            var fLastAssemToken = typeof(Sync.CoopSessionManager).GetField("_lastAssembledSnapshotToken", StaticAll);
            var fIncomingToken = typeof(Sync.CoopSessionManager).GetField("_incomingSnapshotToken", StaticAll);

            Sync.CoopSessionManager.StopSession();
            try
            {
                void Deliver(PacketType pt, Action<System.IO.BinaryWriter> write)
                {
                    using (var ms = new System.IO.MemoryStream())
                    using (var bw = new System.IO.BinaryWriter(ms))
                    {
                        write(bw);
                        bw.Flush();
                        ms.Position = 0;
                        using (var br = new System.IO.BinaryReader(ms))
                        {
                            mOnPacket.Invoke(null, new object[] { (byte)1, pt, br });
                        }
                    }
                }

                // Malformed SnapshotChunk payloads (negative len, oversized len, truncated len) must be ignored cleanly.
                Deliver(PacketType.SnapshotChunk, w => { w.Write(0); w.Write(-5); });
                Deliver(PacketType.SnapshotChunk, w => { w.Write(0); w.Write(Sync.CoopSessionManager.ChunkSizeBytes + 1); });
                Deliver(PacketType.SnapshotChunk, w => { w.Write(0); w.Write(100); w.Write(new byte[4]); });
                Assert.Empty((System.Collections.IDictionary)fIncoming.GetValue(null));

                // Size mismatch during TryAssembleSnapshot clears buffers and leaves _lastAssembledSnapshotToken unlocked.
                Deliver(PacketType.SnapshotBegin, w =>
                {
                    w.Write(100); // expectedSaveBytes
                    w.Write(1);   // expectedChunks
                    w.Write("chk");
                    w.Write(42);
                    w.Write(1000L);
                    w.Write("stem_bad");
                    w.Write(11);
                });
                Deliver(PacketType.SnapshotChunk, w =>
                {
                    byte[] shortChunk = { 1, 2, 3, 4 };
                    w.Write(0);
                    w.Write(shortChunk.Length);
                    w.Write(shortChunk);
                    w.Write(11);
                });
                Assert.Empty((System.Collections.IDictionary)fIncoming.GetValue(null));
                Assert.Equal(0, (int)fExpected.GetValue(null));
                Assert.Equal(0, (int)fIncomingToken.GetValue(null));
                Assert.Equal(0, (int)fLastAssemToken.GetValue(null));
            }
            finally
            {
                Sync.CoopSessionManager.StopSession();
            }
        }

        [Fact]
        public void CoopSessionManager_HostProgressUi_NeverRegressesAfterDrainOrLoadingStatus()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            const System.Reflection.BindingFlags StaticAll =
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            var tMgr = typeof(Sync.CoopSessionManager);
            var pTransport = tMgr.GetProperty("Transport", StaticAll);
            var pInSyncedLevel = tMgr.GetProperty("IsInSyncedLevel", StaticAll);
            var fAwaitingAck = tMgr.GetField("_awaitingClientSnapshotAck", StaticAll);
            var fActiveToken = tMgr.GetField("_activeSnapshotToken", StaticAll);
            var fTotalBytes = tMgr.GetField("_snapshotTxTotalBytes", StaticAll);
            var fAckPeers = tMgr.GetField("_clientSnapshotAckPeers", StaticAll);
            var fInitialTxDone = tMgr.GetField("_hostPeerInitialTxDone", StaticAll);
            var mOnPacket = tMgr.GetMethod("OnPacketReceived", StaticAll);
            var roster = (System.Collections.IList)tMgr.GetField("_lobbyRoster", StaticAll).GetValue(null);

            Sync.CoopSessionManager.StopSession();
            var fake = new FakeHostSnapshotTransport { PendingBulkBytesForPeer2 = 0L };
            try
            {
                pTransport.SetValue(null, fake, null);
                pInSyncedLevel.SetValue(null, false, null);
                roster.Add(new PeerInfo { PlayerId = 1, FactionSlot = 1, PlayerName = "Host" });
                roster.Add(new PeerInfo { PlayerId = 2, FactionSlot = 2, PlayerName = "P2Client" });
                roster.Add(new PeerInfo { PlayerId = 3, FactionSlot = 3, PlayerName = "P3Client" });
                fAwaitingAck.SetValue(null, true);
                fActiveToken.SetValue(null, 7);
                fTotalBytes.SetValue(null, 5 * 1024 * 1024);
                ((ICollection<byte>)fAckPeers.GetValue(null)).Add(3);
                ((ICollection<byte>)fInitialTxDone.GetValue(null)).Add(2);

                // Even if outbound bulk bytes spike back up after initial drain, UI must stay in post-transfer state.
                fake.PendingBulkBytesForPeer2 = 256 * 1024;
                using (TABCoopMod.Localization.Loc.BeginLanguageScopeForTest(true))
                {
                    Assert.True(Sync.CoopSessionManager.TryGetSnapshotProgressUiState(out var afterDrain));
                    Assert.Contains("快照传输完成", afterDrain.Title);
                    Assert.DoesNotContain("发送 ", afterDrain.Detail);

                    void SendStatus(byte status, int rx, int exp)
                    {
                        using (var ms = new System.IO.MemoryStream())
                        using (var bw = new System.IO.BinaryWriter(ms))
                        {
                            bw.Write(7);
                            bw.Write(status);
                            bw.Write(rx);
                            bw.Write(exp);
                            bw.Write(string.Empty);
                            bw.Flush();
                            ms.Position = 0;
                            using (var br = new System.IO.BinaryReader(ms))
                                mOnPacket.Invoke(null, new object[] { (byte)2, PacketType.SnapshotStatusReport, br });
                        }
                    }

                    // Active retransmit status is shown clearly without reverting title back to "正在向队友传输".
                    SendStatus(1 /* Receiving */, 140, 160);
                    Assert.True(Sync.CoopSessionManager.TryGetSnapshotProgressUiState(out var retransUi));
                    Assert.Contains("快照传输完成", retransUi.Title);
                    Assert.Contains("等待补包 (140/160)", retransUi.Detail);

                    // TransferComplete -> LoadingLevel -> stale Receiving must NOT regress!
                    SendStatus(2 /* TransferComplete */, 160, 160);
                    Assert.True(Sync.CoopSessionManager.TryGetSnapshotProgressUiState(out var writingUi));
                    Assert.Contains("写入存档中", writingUi.Detail);

                    SendStatus(3 /* LoadingLevel */, 160, 160);
                    SendStatus(1 /* Receiving */, 120, 160);
                    Assert.True(Sync.CoopSessionManager.TryGetSnapshotProgressUiState(out var afterLoading));
                    Assert.Contains("快照传输完成", afterLoading.Title);
                    Assert.Contains("客机载入中", afterLoading.Detail);
                    Assert.DoesNotContain("等待补包", afterLoading.Detail);
                    Assert.Contains("P3", afterLoading.Detail);
                    Assert.Contains("已就绪", afterLoading.Detail);
                }
            }
            finally
            {
                Sync.CoopSessionManager.StopSession();
            }
        }

        [Fact]
        public void SteamSdrFragmentCodec_RoundTripsSmallBoundaryAndMultiChunkFramesAcrossInterleavedPeersAndChannels()
        {
            var codec = new SteamSdrFragmentCodec();
            const ulong peerA = 76561198000000001UL;
            const ulong peerB = 76561198000000002UL;

            // 1. Empty frame & small single-chunk frame (only 1-byte header overhead)
            var emptyChunks = SteamSdrFragmentCodec.Encode(Array.Empty<byte>());
            Assert.Single(emptyChunks);
            Assert.Equal(SteamSdrFragmentCodec.TagSingle, emptyChunks[0][0]);
            Assert.True(codec.TryDecode(peerA, 2, emptyChunks[0], emptyChunks[0].Length, out byte[] emptyOut, out string err));
            Assert.Null(err);
            Assert.Empty(emptyOut);

            byte[] small = new byte[128];
            for (int i = 0; i < small.Length; i++) small[i] = (byte)(i * 7 + 3);
            var smallChunks = SteamSdrFragmentCodec.Encode(small);
            Assert.Single(smallChunks);
            Assert.Equal(1 + small.Length, smallChunks[0].Length);
            Assert.True(codec.TryDecode(peerA, 2, smallChunks[0], smallChunks[0].Length, out byte[] smallOut, out err));
            Assert.Null(err);
            Assert.Equal(small, smallOut);

            // 2. Exact 256 KB boundary remains a single chunk
            byte[] exact = new byte[SteamSdrFragmentCodec.MaxChunkPayloadBytes];
            exact[0] = 0x54;
            exact[exact.Length - 1] = 0x42;
            var exactChunks = SteamSdrFragmentCodec.Encode(exact);
            Assert.Single(exactChunks);
            Assert.True(codec.TryDecode(peerA, 0, exactChunks[0], exactChunks[0].Length, out byte[] exactOut, out err));
            Assert.Null(err);
            Assert.Equal(exact, exactOut);

            // 3. Multi-chunk frame (700 KB -> 3 chunks) interleaved with another channel & another peer
            byte[] largeA = new byte[700 * 1024 + 17];
            for (int i = 0; i < largeA.Length; i++) largeA[i] = (byte)((i * 31 + 11) & 0xFF);
            var chunksA = SteamSdrFragmentCodec.Encode(largeA);
            Assert.Equal(3, chunksA.Count);
            Assert.Equal(SteamSdrFragmentCodec.TagMore, chunksA[0][0]);
            Assert.Equal(SteamSdrFragmentCodec.TagMore, chunksA[1][0]);
            Assert.Equal(SteamSdrFragmentCodec.TagFinal, chunksA[2][0]);

            byte[] largeB = new byte[300 * 1024 + 5];
            for (int i = 0; i < largeB.Length; i++) largeB[i] = (byte)((i * 13 + 97) & 0xFF);
            var chunksB = SteamSdrFragmentCodec.Encode(largeB);
            Assert.Equal(2, chunksB.Count);

            // Feed interleaved: A.ch0[0], B.ch0[0], A.ch2[single], A.ch0[1], B.ch0[1], A.ch0[2]
            Assert.False(codec.TryDecode(peerA, 0, chunksA[0], chunksA[0].Length, out _, out err));
            Assert.Null(err);
            Assert.False(codec.TryDecode(peerB, 0, chunksB[0], chunksB[0].Length, out _, out err));
            Assert.Null(err);

            Assert.True(codec.TryDecode(peerA, 2, smallChunks[0], smallChunks[0].Length, out byte[] interleavedCmd, out err));
            Assert.Equal(small, interleavedCmd);

            Assert.False(codec.TryDecode(peerA, 0, chunksA[1], chunksA[1].Length, out _, out err));
            Assert.Null(err);

            Assert.True(codec.TryDecode(peerB, 0, chunksB[1], chunksB[1].Length, out byte[] outB, out err));
            Assert.Null(err);
            Assert.Equal(largeB, outB);

            Assert.True(codec.TryDecode(peerA, 0, chunksA[2], chunksA[2].Length, out byte[] outA, out err));
            Assert.Null(err);
            Assert.Equal(largeA, outA);

            // 4. Reject unknown tag and clear stale partial state cleanly
            Assert.False(codec.TryDecode(peerA, 0, chunksA[0], chunksA[0].Length, out _, out err));
            codec.ClearPeer(peerA);
            Assert.False(codec.TryDecode(peerA, 0, new byte[] { 0xFF, 0x01 }, 2, out _, out err));
            Assert.NotNull(err);
        }

        [Fact]
        public void SteamNetworkingMessagesBackend_RichPresenceConnectString_AndIdentityLayout()
        {
            const ulong hostId = 76561198123456789UL;
            string connect = SteamNetworkingMessagesBackend.BuildRichPresenceConnectString(hostId);
            Assert.Equal("-tabcoop-join=steam:76561198123456789", connect);

            Assert.True(SteamNetworkingMessagesBackend.TryParseRichPresenceConnectTarget(connect, out string parsed));
            Assert.Equal("76561198123456789", parsed);

            // Quoted launch command line with extra flags & case variation
            string cli = $"\"TheyAreBillions.exe\" -fullscreen \"-TABCOOP-JOIN=STEAM:{hostId}\" -novid";
            Assert.True(SteamNetworkingMessagesBackend.TryParseRichPresenceConnectTarget(cli, out parsed));
            Assert.Equal("76561198123456789", parsed);

            // Reject invalid/empty/zero/legacy-lobby-only strings
            Assert.False(SteamNetworkingMessagesBackend.TryParseRichPresenceConnectTarget(null, out _));
            Assert.False(SteamNetworkingMessagesBackend.TryParseRichPresenceConnectTarget("+connect_lobby 109775241234567890", out _));
            Assert.False(SteamNetworkingMessagesBackend.TryParseRichPresenceConnectTarget("-tabcoop-join=steam:0", out _));
            Assert.False(SteamNetworkingMessagesBackend.TryParseRichPresenceConnectTarget("-tabcoop-join=steam:notanumber", out _));
            Assert.Equal(string.Empty, SteamNetworkingMessagesBackend.BuildRichPresenceConnectString(0));

            // Verify SteamNetworkingIdentity x64 ABI layout (136 bytes: type=16 @0, size=8 @4, steamId64 @8, rest zeroed)
            IntPtr buf = System.Runtime.InteropServices.Marshal.AllocHGlobal(200);
            try
            {
                for (int i = 0; i < 200; i++)
                    System.Runtime.InteropServices.Marshal.WriteByte(buf, i, 0xCC);

                SteamNetworkingMessagesBackend.WriteSteamIdIdentity(buf, hostId);
                Assert.Equal(SteamNetworkingMessagesBackend.IdentityTypeSteamId, System.Runtime.InteropServices.Marshal.ReadInt32(buf, 0));
                Assert.Equal(8, System.Runtime.InteropServices.Marshal.ReadInt32(buf, 4));
                Assert.Equal(hostId, unchecked((ulong)System.Runtime.InteropServices.Marshal.ReadInt64(buf, 8)));
                for (int off = 16; off < SteamNetworkingMessagesBackend.IdentityStructSize; off += 8)
                    Assert.Equal(0L, System.Runtime.InteropServices.Marshal.ReadInt64(buf, off));
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.FreeHGlobal(buf);
            }

            // Verify connection status backlog & state helpers
            var status = new SteamSdrConnectionStatus
            {
                State = 3,
                PendingReliableBytes = 12000,
                SentUnackedReliableBytes = 4000,
                IsRelayed = true
            };
            Assert.True(status.IsConnected);
            Assert.False(status.IsConnecting);
            Assert.False(status.IsClosedOrBroken);
            Assert.Equal(16000, status.TotalReliableBacklogBytes);
        }

        [Fact]
        public void DynamicPathArbitrator_PhysicalLanLocksImmediatelyWithZeroSecondaryOverhead()
        {
            var arb = new DynamicPathArbitrator();
            const byte peer = 2;

            var steam = new PathCandidateMetrics { Available = true, IsModernSteamSdr = true, SmoothedRttMs = 55.0, HasFreshSample = true };
            var direct = new PathCandidateMetrics { Available = true, SmoothedRttMs = 40.0, HasFreshSample = true };
            var lanOff = new PathCandidateMetrics { Available = false };

            // Initialize with DirectUdp winning over Steam SDR
            var d0 = arb.Evaluate(peer, 1000.0, in steam, in direct, in lanOff);
            Assert.Equal(ActiveRoutePath.DirectUdp, d0.Primary);
            Assert.False(d0.SwitchedThisEval);

            // Physical LAN comes online -> immediate upgrade with 2s overlap window
            var physLan = new PathCandidateMetrics { Available = true, IsPhysicalLan = true, SmoothedRttMs = 1.0, HasFreshSample = true };
            var d1 = arb.Evaluate(peer, 2000.0, in steam, in direct, in physLan);
            Assert.True(d1.SwitchedThisEval);
            Assert.False(d1.WasFailover);
            Assert.Equal(ActiveRoutePath.LanTcp, d1.Primary);
            Assert.True(d1.IsInOverlap);
            Assert.True(d1.HasSecondary);
            Assert.Equal(ActiveRoutePath.DirectUdp, d1.Secondary);

            // After 2000ms overlap finishes -> zero secondary overhead on pure physical LAN
            var d2 = arb.Evaluate(peer, 4100.0, in steam, in direct, in physLan);
            Assert.False(d2.SwitchedThisEval);
            Assert.Equal(ActiveRoutePath.LanTcp, d2.Primary);
            Assert.False(d2.IsInOverlap);
            Assert.False(d2.HasSecondary);
        }

        [Fact]
        public void DynamicPathArbitrator_HysteresisDwellCooldownAndOverlapPreventPingPong()
        {
            var arb = new DynamicPathArbitrator();
            const byte peer = 2;

            var steam = new PathCandidateMetrics { Available = true, IsModernSteamSdr = true, SmoothedRttMs = 90.0, HasFreshSample = true };
            var direct = new PathCandidateMetrics { Available = true, SmoothedRttMs = 60.0, HasFreshSample = true };
            var vlan = new PathCandidateMetrics { Available = true, IsVirtualLan = true, SmoothedRttMs = 45.0, HasFreshSample = true };

            // Initial pick: VirtualLan (45+6=51) beats DirectUdp (60) at init, so initialize with DirectUdp alone first.
            var init = arb.Evaluate(peer, 0.0, in steam, in direct, new PathCandidateMetrics { Available = false });
            Assert.Equal(ActiveRoutePath.DirectUdp, init.Primary);

            // VirtualLan arrives with 45ms (score 51ms vs DirectUdp 60ms -> delta 9ms < 25ms hysteresis) -> must NOT switch
            for (double t = 1000.0; t <= 12000.0; t += 1000.0)
            {
                var d = arb.Evaluate(peer, t, in steam, in direct, in vlan);
                Assert.Equal(ActiveRoutePath.DirectUdp, d.Primary);
                Assert.False(d.SwitchedThisEval);
            }

            // VirtualLan improves to 20ms (score 26ms vs DirectUdp 60ms -> delta 34ms >= 25ms and >= 20%)
            vlan.SmoothedRttMs = 20.0;
            Assert.False(arb.Evaluate(peer, 13000.0, in steam, in direct, in vlan).SwitchedThisEval); // challenger starts
            Assert.False(arb.Evaluate(peer, 16000.0, in steam, in direct, in vlan).SwitchedThisEval); // 3000ms < 4500ms dwell

            // Transient 1-tick spike resets challenger dwell timer
            vlan.SmoothedRttMs = 65.0;
            Assert.False(arb.Evaluate(peer, 16500.0, in steam, in direct, in vlan).SwitchedThisEval);

            // Sustained win resumes at t=17000ms -> should NOT switch at t=21000ms (4000ms), MUST switch at t=21500ms (4500ms)
            vlan.SmoothedRttMs = 20.0;
            Assert.False(arb.Evaluate(peer, 17000.0, in steam, in direct, in vlan).SwitchedThisEval);
            Assert.False(arb.Evaluate(peer, 21000.0, in steam, in direct, in vlan).SwitchedThisEval);
            var sw = arb.Evaluate(peer, 21500.0, in steam, in direct, in vlan);
            Assert.True(sw.SwitchedThisEval);
            Assert.False(sw.WasFailover);
            Assert.Equal(ActiveRoutePath.DirectUdp, sw.PreviousPrimary);
            Assert.Equal(ActiveRoutePath.LanTcp, sw.Primary);
            Assert.True(sw.IsInOverlap);
            Assert.True(sw.HasSecondary);
            Assert.Equal(ActiveRoutePath.DirectUdp, sw.Secondary);

            // Overlap window stays active for 2000ms, then expires cleanly
            Assert.True(arb.IsInOverlapWindow(peer, 23000.0, out var ovlPath));
            Assert.Equal(ActiveRoutePath.DirectUdp, ovlPath);
            Assert.False(arb.IsInOverlapWindow(peer, 23600.0, out _));

            // Cooldown (15000ms from 21500ms -> 36500ms): even if DirectUdp drops to 10ms vs VirtualLan 70ms, do not ping-pong yet
            direct.SmoothedRttMs = 10.0;
            vlan.SmoothedRttMs = 70.0;
            Assert.False(arb.Evaluate(peer, 30000.0, in steam, in direct, in vlan).SwitchedThisEval);
            Assert.False(arb.Evaluate(peer, 36000.0, in steam, in direct, in vlan).SwitchedThisEval);

            // After cooldown expires at 36500ms -> challenger begins at 37000ms and switches cleanly after 4500ms dwell at 41500ms
            Assert.False(arb.Evaluate(peer, 37000.0, in steam, in direct, in vlan).SwitchedThisEval);
            var swBack = arb.Evaluate(peer, 41500.0, in steam, in direct, in vlan);
            Assert.True(swBack.SwitchedThisEval);
            Assert.Equal(ActiveRoutePath.DirectUdp, swBack.Primary);
            Assert.Equal(ActiveRoutePath.LanTcp, swBack.Secondary);
            Assert.True(swBack.IsInOverlap);
        }

        [Fact]
        public void DynamicPathArbitrator_JitterAndLossPreferStableSdrOverJitteryDirectUdp()
        {
            var arb = new DynamicPathArbitrator();
            const byte peer = 2;

            var direct = new PathCandidateMetrics { Available = true, SmoothedRttMs = 28.0, HasFreshSample = true };
            var steam = new PathCandidateMetrics { Available = true, IsModernSteamSdr = true, SmoothedRttMs = 44.0, HasFreshSample = true };
            var lanOff = new PathCandidateMetrics { Available = false };

            // Start on DirectUdp (28ms < 44+4=48ms)
            Assert.Equal(ActiveRoutePath.DirectUdp, arb.Evaluate(peer, 0.0, in steam, in direct, in lanOff).Primary);

            // Feed severe jitter + 12% loss on DirectUdp while Steam SDR stays rock steady at 44ms
            double t = 1000.0;
            for (int i = 0; i < 12; i++)
            {
                arb.RecordRttSample(peer, ActiveRoutePath.DirectUdp, (i % 2 == 0) ? 25.0 : 145.0, t);
                arb.RecordRttSample(peer, ActiveRoutePath.Steam, 44.0, t);
                t += 500.0;
            }
            direct.QualityLossRatio = 0.12;
            direct.SmoothedRttMs = 0.0; // use tracked EWMA + Jitter
            steam.SmoothedRttMs = 0.0;

            Assert.False(arb.Evaluate(peer, t, in steam, in direct, in lanOff).SwitchedThisEval); // challenger starts
            var switched = arb.Evaluate(peer, t + DynamicPathArbitrator.SustainedWinDwellMs + 100.0, in steam, in direct, in lanOff);
            Assert.True(switched.SwitchedThisEval);
            Assert.False(switched.WasFailover);
            Assert.Equal(ActiveRoutePath.Steam, switched.Primary);
        }

        [Fact]
        public void DynamicPathArbitrator_InstantZeroMsFailoverOnDropStallOrMissedProbes()
        {
            var arb = new DynamicPathArbitrator();
            const byte peer = 2;

            var steam = new PathCandidateMetrics { Available = true, IsModernSteamSdr = true, SmoothedRttMs = 70.0, HasFreshSample = true };
            var direct = new PathCandidateMetrics { Available = true, SmoothedRttMs = 55.0, HasFreshSample = true };
            var vlan = new PathCandidateMetrics { Available = true, IsVirtualLan = true, SmoothedRttMs = 30.0, HasFreshSample = true };

            // Init on VirtualLan (best score 36ms)
            Assert.Equal(ActiveRoutePath.LanTcp, arb.Evaluate(peer, 0.0, in steam, in direct, in vlan).Primary);

            // 1. Severe stall (>= 600ms) on VirtualLan triggers instant 0ms failover to DirectUdp (bypasses dwell & cooldown)
            vlan.StallMs = 650.0;
            var fo1 = arb.Evaluate(peer, 500.0, in steam, in direct, in vlan);
            Assert.True(fo1.SwitchedThisEval);
            Assert.True(fo1.WasFailover);
            Assert.Equal(ActiveRoutePath.DirectUdp, fo1.Primary);

            // 2. DirectUdp becomes unavailable 200ms later (deep inside 15s cooldown!) -> instant 0ms failover to Steam
            direct.Available = false;
            vlan.Available = false;
            var fo2 = arb.Evaluate(peer, 700.0, in steam, in direct, in vlan);
            Assert.True(fo2.SwitchedThisEval);
            Assert.True(fo2.WasFailover);
            Assert.Equal(ActiveRoutePath.Steam, fo2.Primary);

            // 3. Steam stops answering probes (3 consecutive missed probes) while DirectUdp recovers -> instant 0ms failover
            direct.Available = true;
            arb.NoteProbeSent(peer, ActiveRoutePath.Steam, 1000.0, 1000L);
            arb.NoteProbeSent(peer, ActiveRoutePath.Steam, 2500.0, 2500L); // miss 1
            arb.NoteProbeSent(peer, ActiveRoutePath.Steam, 4000.0, 4000L); // miss 2
            arb.NoteProbeSent(peer, ActiveRoutePath.Steam, 5500.0, 5500L); // miss 3
            var fo3 = arb.Evaluate(peer, 5600.0, in steam, in direct, in vlan);
            Assert.True(fo3.SwitchedThisEval);
            Assert.True(fo3.WasFailover);
            Assert.Equal(ActiveRoutePath.DirectUdp, fo3.Primary);
        }

        [Fact]
        public void MultipathCmdSequencer_ExcludesPathProbes_AndSupportsBoundedTailReplay()
        {
            Assert.False(MultipathCmdSequencer.IsEligible(SendChannel.ReliableCommand, PacketType.PathProbePing));
            Assert.False(MultipathCmdSequencer.IsEligible(SendChannel.ReliableCommand, PacketType.PathProbePong));

            var seq = new MultipathCmdSequencer("Test");
            for (int i = 1; i <= 12; i++)
                seq.WrapOutbound(2, PacketType.ClientInputReport, new byte[] { (byte)i }, out _);

            var all = seq.GetRecentEnvelopesForFailover(2);
            Assert.Equal(12, all.Count);
            Assert.Equal((byte)1, all[0][6]);
            Assert.Equal((byte)12, all[11][6]);

            var tail6 = seq.GetRecentEnvelopesForFailover(2, maxCount: 6);
            Assert.Equal(6, tail6.Count);
            Assert.Equal((byte)7, tail6[0][6]);
            Assert.Equal((byte)12, tail6[5][6]);
        }
    }
}
