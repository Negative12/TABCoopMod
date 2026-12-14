using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using TABCoopMod.Core;
using TABCoopMod.Localization;

namespace TABCoopMod.Networking
{
    public enum DiscoveredRoomSource : byte
    {
        LocalLoopback = 1,
        LanBroadcast = 2,
        SavedEndpoint = 3
    }

    public sealed class DiscoveredRoomInfo
    {
        public DiscoveredRoomSource Source { get; set; }
        public string ConnectTarget { get; set; } = string.Empty;
        public string HostAddress { get; set; } = string.Empty;
        public int TcpPort { get; set; }
        public ulong RoomInstanceId { get; set; }
        public string HostName { get; set; } = string.Empty;
        public int PlayerCount { get; set; }
        public int MaxPlayers { get; set; }
        public byte RoomPhase { get; set; }
        public byte GameMode { get; set; }
        public string VersionTag { get; set; } = string.Empty;
        public double RttMs { get; set; } = -1.0;
        public bool IsLanMode { get; set; }

        public bool VersionMatched =>
            string.IsNullOrEmpty(VersionTag) ||
            string.Equals(VersionTag, ModInfo.HandshakeVersionTag, StringComparison.Ordinal);

        public bool IsJoinable => PlayerCount < MaxPlayers && VersionMatched;

        public string GetSourceLabel()
        {
            switch (Source)
            {
                case DiscoveredRoomSource.LocalLoopback:
                    return Loc.T("disc.src_local");
                case DiscoveredRoomSource.LanBroadcast:
                    return Loc.T("disc.src_lan");
                case DiscoveredRoomSource.SavedEndpoint:
                    return LocalTcpLoopbackTransport.IsLoopbackOrPrivateAddress(HostAddress)
                        ? Loc.T("disc.src_saved")
                        : Loc.T("disc.src_remote");
                default:
                    return Loc.T("disc.src_room");
            }
        }
    }

    public sealed class DiscoveryPassResult
    {
        public List<DiscoveredRoomInfo> Rooms { get; } = new List<DiscoveredRoomInfo>();
        public int SavedEndpointsProbed { get; set; }
        public double ElapsedMs { get; set; }
    }

    public struct LanDiscoveryHostSnapshot
    {
        public ulong RoomInstanceId;
        public int TcpPort;
        public byte PlayerCount;
        public byte MaxPlayers;
        public byte RoomPhase;
        public byte GameMode;
        public bool IsLanMode;
        public string HostName;
        public string VersionTag;
    }

    /// <summary>
    /// Host-side lightweight UDP discovery responder + Client-side hybrid discovery scanner
    /// (LocalLoopback TCP probe + Multi-NIC LAN UDP broadcast/multicast + parallel Saved/frp TCP probe).
    /// </summary>
    public static class LanRoomDiscovery
    {
        public const int DiscoveryUdpPort = LocalTcpLoopbackTransport.DefaultPort;

        private static readonly byte[] MagicQuery = { 0x54, 0x42, 0x44, 0x51 }; // 'TBDQ'
        private static readonly byte[] MagicReply = { 0x54, 0x42, 0x44, 0x52 }; // 'TBDR'
        private const byte DiscoveryProtoVersion = 1;
        private const int SIO_UDP_CONNRESET = -1744830452;

        private static int _nonceCounter = Environment.TickCount;

        public sealed class HostDiscoveryResponder : IDisposable
        {
            private readonly Func<LanDiscoveryHostSnapshot> _snapshotProvider;
            private readonly Socket _socket;
            private readonly bool _isDualMode;
            private readonly Thread _thread;
            private volatile bool _disposed;

            public int BoundPort { get; }

            public HostDiscoveryResponder(int udpPort, Func<LanDiscoveryHostSnapshot> snapshotProvider)
            {
                _snapshotProvider = snapshotProvider ?? throw new ArgumentNullException(nameof(snapshotProvider));

                try
                {
                    var sock = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
                    sock.DualMode = true;
                    sock.EnableBroadcast = true;
                    sock.Bind(new IPEndPoint(IPAddress.IPv6Any, udpPort));
                    _socket = sock;
                    _isDualMode = true;
                }
                catch
                {
                    var sock4 = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    sock4.EnableBroadcast = true;
                    sock4.Bind(new IPEndPoint(IPAddress.Any, udpPort));
                    _socket = sock4;
                    _isDualMode = false;
                }

                try { _socket.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0 }, null); } catch { }
                BoundPort = ((IPEndPoint)_socket.LocalEndPoint).Port;

                if (_isDualMode)
                    TryJoinIpv6AllNodesMulticast(_socket);

                _thread = new Thread(ReceiveLoop)
                {
                    IsBackground = true,
                    Name = "TABCoop.LanDiscoveryHost"
                };
                _thread.Start();
            }

            private static void TryJoinIpv6AllNodesMulticast(Socket sock)
            {
                try
                {
                    var ff02 = IPAddress.Parse("ff02::1");
                    foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                    {
                        if (ni.OperationalStatus != OperationalStatus.Up) continue;
                        if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                        try
                        {
                            var ip6Props = ni.GetIPProperties()?.GetIPv6Properties();
                            if (ip6Props != null)
                            {
                                sock.SetSocketOption(
                                    SocketOptionLevel.IPv6,
                                    SocketOptionName.AddMembership,
                                    new IPv6MulticastOption(ff02, ip6Props.Index));
                            }
                        }
                        catch { }
                    }
                }
                catch { }
            }

            private void ReceiveLoop()
            {
                byte[] buf = new byte[512];
                while (!_disposed)
                {
                    try
                    {
                        EndPoint remoteEp = new IPEndPoint(_isDualMode ? IPAddress.IPv6Any : IPAddress.Any, 0);
                        int n = _socket.ReceiveFrom(buf, 0, buf.Length, SocketFlags.None, ref remoteEp);
                        if (_disposed) break;
                        if (n < 9) continue;
                        if (buf[0] != MagicQuery[0] || buf[1] != MagicQuery[1] || buf[2] != MagicQuery[2] || buf[3] != MagicQuery[3])
                            continue;
                        if (buf[4] != DiscoveryProtoVersion) continue;

                        uint nonce = BitConverter.ToUInt32(buf, 5);
                        var snap = _snapshotProvider();
                        if (snap.TcpPort <= 0 || snap.TcpPort > 65535) continue;

                        byte[] reply = BuildDiscoveryReply(nonce, snap);
                        _socket.SendTo(reply, 0, reply.Length, SocketFlags.None, remoteEp);
                    }
                    catch (SocketException sex)
                    {
                        if (_disposed) break;
                        if (sex.SocketErrorCode == SocketError.ConnectionReset || sex.SocketErrorCode == SocketError.TimedOut)
                            continue;
                        if (sex.SocketErrorCode == SocketError.Interrupted || sex.SocketErrorCode == SocketError.Shutdown)
                            break;
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch
                    {
                        if (_disposed) break;
                    }
                }
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                try { _socket?.Close(); } catch { }
            }
        }

        internal static byte[] BuildDiscoveryQuery(uint nonce)
        {
            byte[] pkt = new byte[9];
            pkt[0] = MagicQuery[0];
            pkt[1] = MagicQuery[1];
            pkt[2] = MagicQuery[2];
            pkt[3] = MagicQuery[3];
            pkt[4] = DiscoveryProtoVersion;
            Buffer.BlockCopy(BitConverter.GetBytes(nonce), 0, pkt, 5, 4);
            return pkt;
        }

        internal static byte[] BuildDiscoveryReply(uint nonce, LanDiscoveryHostSnapshot snap)
        {
            using (var ms = new MemoryStream(128))
            using (var w = new BinaryWriter(ms))
            {
                w.Write(MagicReply);
                w.Write(DiscoveryProtoVersion);
                w.Write(nonce);
                w.Write(snap.RoomInstanceId);
                w.Write((ushort)snap.TcpPort);
                w.Write(snap.PlayerCount);
                w.Write(snap.MaxPlayers);
                w.Write(snap.RoomPhase);
                w.Write(snap.GameMode);
                w.Write(snap.IsLanMode);
                w.Write(snap.HostName ?? "HostPlayer");
                w.Write(snap.VersionTag ?? string.Empty);
                w.Flush();
                return ms.ToArray();
            }
        }

        internal static bool TryParseDiscoveryReply(
            byte[] data,
            int length,
            uint expectedNonce,
            IPAddress senderAddress,
            double rttMs,
            out DiscoveredRoomInfo room)
        {
            room = null;
            if (data == null || length < 24 || senderAddress == null) return false;
            if (data[0] != MagicReply[0] || data[1] != MagicReply[1] || data[2] != MagicReply[2] || data[3] != MagicReply[3])
                return false;
            if (data[4] != DiscoveryProtoVersion) return false;

            try
            {
                using (var ms = new MemoryStream(data, 5, length - 5, false))
                using (var r = new BinaryReader(ms))
                {
                    uint nonce = r.ReadUInt32();
                    if (nonce != expectedNonce) return false;

                    ulong roomId = r.ReadUInt64();
                    ushort tcpPort = r.ReadUInt16();
                    byte playerCount = r.ReadByte();
                    byte maxPlayers = r.ReadByte();
                    byte phase = r.ReadByte();
                    byte gameMode = r.ReadByte();
                    bool isLanMode = r.ReadBoolean();
                    string hostName = r.ReadString();
                    string verTag = ms.Position < ms.Length ? r.ReadString() : string.Empty;

                    if (tcpPort == 0 || maxPlayers == 0) return false;

                    IPAddress cleanAddr = senderAddress.IsIPv4MappedToIPv6
                        ? senderAddress.MapToIPv4()
                        : senderAddress;
                    string ipStr = cleanAddr.ToString();
                    string connectTarget = cleanAddr.AddressFamily == AddressFamily.InterNetworkV6
                        ? $"[{ipStr}]:{tcpPort}"
                        : $"{ipStr}:{tcpPort}";

                    room = new DiscoveredRoomInfo
                    {
                        Source = IPAddress.IsLoopback(cleanAddr)
                            ? DiscoveredRoomSource.LocalLoopback
                            : DiscoveredRoomSource.LanBroadcast,
                        ConnectTarget = connectTarget,
                        HostAddress = ipStr,
                        TcpPort = tcpPort,
                        RoomInstanceId = roomId,
                        HostName = string.IsNullOrEmpty(hostName) ? "HostPlayer" : hostName,
                        PlayerCount = playerCount,
                        MaxPlayers = maxPlayers,
                        RoomPhase = phase,
                        GameMode = gameMode,
                        VersionTag = verTag ?? string.Empty,
                        RttMs = rttMs,
                        IsLanMode = isLanMode
                    };
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        public static DiscoveryPassResult DiscoverRooms(
            IReadOnlyList<string> savedEndpoints = null,
            bool probeLoopback = true,
            bool probeLanUdp = true,
            bool probeSavedTcp = true,
            int loopbackPort = LocalTcpLoopbackTransport.DefaultPort,
            int udpDiscoveryPort = DiscoveryUdpPort,
            int loopbackTimeoutMs = 220,
            int udpListenWindowMs = 450,
            int savedTcpTimeoutMs = 900)
        {
            var totalSw = Stopwatch.StartNew();
            var result = new DiscoveryPassResult();
            var rawFindings = new List<DiscoveredRoomInfo>();
            var rawLock = new object();

            var tasks = new List<Task>();

            if (probeLoopback && loopbackPort > 0 && loopbackPort <= 65535)
            {
                tasks.Add(Task.Run(() =>
                {
                    var probe = ProbeTcpEndpoint("127.0.0.1", loopbackPort, loopbackTimeoutMs);
                    if (probe.IsOnline)
                    {
                        lock (rawLock)
                        {
                            rawFindings.Add(new DiscoveredRoomInfo
                            {
                                Source = DiscoveredRoomSource.LocalLoopback,
                                ConnectTarget = $"127.0.0.1:{loopbackPort}",
                                HostAddress = "127.0.0.1",
                                TcpPort = loopbackPort,
                                RoomInstanceId = probe.RoomInstanceId,
                                HostName = string.IsNullOrEmpty(probe.HostName) ? "HostPlayer" : probe.HostName,
                                PlayerCount = probe.PlayerCount,
                                MaxPlayers = probe.MaxPlayers,
                                RoomPhase = probe.RoomPhase,
                                GameMode = probe.GameMode,
                                VersionTag = probe.VersionTag ?? string.Empty,
                                RttMs = probe.RttMs,
                                IsLanMode = probe.IsLanMode
                            });
                        }
                    }
                }));
            }

            if (probeLanUdp && udpDiscoveryPort > 0 && udpDiscoveryPort <= 65535)
            {
                tasks.Add(Task.Run(() =>
                {
                    var lanRooms = DiscoverLanRoomsViaUdp(udpDiscoveryPort, udpListenWindowMs);
                    if (lanRooms.Count > 0)
                    {
                        lock (rawLock)
                            rawFindings.AddRange(lanRooms);
                    }
                }));
            }

            if (probeSavedTcp)
            {
                IReadOnlyList<string> endpoints = savedEndpoints ?? LanEndpointStore.SavedJoinAddresses;
                if (endpoints != null && endpoints.Count > 0)
                {
                    var seenParsed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < endpoints.Count; i++)
                    {
                        if (!LanEndpointStore.TryParseEndpoint(endpoints[i], out string host, out int port, out string normalized))
                            continue;
                        if (probeLoopback && port == loopbackPort && LanEndpointStore.IsDefaultLoopbackEndpoint(host, port))
                            continue;
                        if (!seenParsed.Add(normalized))
                            continue;

                        result.SavedEndpointsProbed++;
                        string targetHost = host;
                        int targetPort = port;
                        string targetDisplay = normalized;
                        tasks.Add(Task.Run(() =>
                        {
                            var probe = ProbeTcpEndpoint(targetHost, targetPort, savedTcpTimeoutMs);
                            if (probe.IsOnline)
                            {
                                lock (rawLock)
                                {
                                    rawFindings.Add(new DiscoveredRoomInfo
                                    {
                                        Source = DiscoveredRoomSource.SavedEndpoint,
                                        ConnectTarget = targetDisplay,
                                        HostAddress = string.IsNullOrEmpty(probe.ConnectedAddress) ? targetHost : probe.ConnectedAddress,
                                        TcpPort = targetPort,
                                        RoomInstanceId = probe.RoomInstanceId,
                                        HostName = string.IsNullOrEmpty(probe.HostName) ? "HostPlayer" : probe.HostName,
                                        PlayerCount = probe.PlayerCount,
                                        MaxPlayers = probe.MaxPlayers,
                                        RoomPhase = probe.RoomPhase,
                                        GameMode = probe.GameMode,
                                        VersionTag = probe.VersionTag ?? string.Empty,
                                        RttMs = probe.RttMs,
                                        IsLanMode = true
                                    });
                                }
                            }
                        }));
                    }
                }
            }

            if (tasks.Count > 0)
            {
                try { Task.WaitAll(tasks.ToArray()); } catch { }
            }

            MergeAndSortRooms(rawFindings, result.Rooms);
            totalSw.Stop();
            result.ElapsedMs = totalSw.Elapsed.TotalMilliseconds;
            return result;
        }

        public static LocalProbeResult ProbeTcpEndpoint(string host, int port, int timeoutMs = 250)
        {
            var result = new LocalProbeResult { IsOnline = false };
            if (string.IsNullOrWhiteSpace(host) || port <= 0 || port > 65535)
                return result;

            TcpClient tcp = null;
            try
            {
                var sw = Stopwatch.StartNew();
                tcp = LocalTcpLoopbackTransport.ConnectTcpFastest(host.Trim(), port, timeoutMs, out string connectedAddress);
                tcp.ReceiveTimeout = timeoutMs;
                tcp.SendTimeout = timeoutMs;

                using (var stream = tcp.GetStream())
                {
                    stream.ReadTimeout = timeoutMs;
                    stream.WriteTimeout = timeoutMs;
                    byte[] probe = LocalTcpLoopbackTransport.BuildFrame(0, PacketType.LobbyProbe, null);
                    long tSend = Stopwatch.GetTimestamp();
                    stream.Write(probe, 0, probe.Length);
                    stream.Flush();

                    if (LocalTcpLoopbackTransport.TryReadSingleFrame(stream, out var pktType, out _, out byte[] payload)
                        && pktType == PacketType.LobbyProbeAck)
                    {
                        double rttMs = Math.Max(0.1, (Stopwatch.GetTimestamp() - tSend) * 1000.0 / Stopwatch.Frequency);
                        using (var ms = new MemoryStream(payload, false))
                        using (var reader = new BinaryReader(ms))
                        {
                            result.IsOnline = true;
                            result.PlayerCount = reader.ReadByte();
                            result.MaxPlayers = reader.ReadByte();
                            result.RoomPhase = reader.ReadByte();
                            result.HostName = reader.ReadString();
                            result.ConnectedAddress = connectedAddress ?? string.Empty;
                            result.RttMs = rttMs;
                            if (ms.Position < ms.Length)
                                result.VersionTag = reader.ReadString();
                            if (ms.Position + 8 <= ms.Length)
                                result.RoomInstanceId = reader.ReadUInt64();
                            if (ms.Position < ms.Length)
                                result.IsLanMode = reader.ReadByte() != 0;
                            if (ms.Position < ms.Length)
                                result.GameMode = reader.ReadByte();
                        }
                    }
                }
                sw.Stop();
            }
            catch
            {
                // Host not listening, DNS failed, or timed out; keep IsOnline = false quietly.
            }
            finally
            {
                try { tcp?.Close(); } catch { }
            }
            return result;
        }

        public static List<DiscoveredRoomInfo> DiscoverLanRoomsViaUdp(int udpDiscoveryPort = DiscoveryUdpPort, int listenWindowMs = 450)
        {
            var found = new List<DiscoveredRoomInfo>();
            uint nonce = unchecked((uint)Interlocked.Increment(ref _nonceCounter));
            byte[] query = BuildDiscoveryQuery(nonce);

            Socket sock4 = null;
            Socket sock6 = null;
            try
            {
                try
                {
                    sock4 = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
                    {
                        EnableBroadcast = true
                    };
                    sock4.Bind(new IPEndPoint(IPAddress.Any, 0));
                    try { sock4.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0 }, null); } catch { }
                }
                catch
                {
                    try { sock4?.Close(); } catch { }
                    sock4 = null;
                }

                try
                {
                    sock6 = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
                    sock6.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.IPv6Only, true);
                    sock6.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
                    try { sock6.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0 }, null); } catch { }
                }
                catch
                {
                    try { sock6?.Close(); } catch { }
                    sock6 = null;
                }

                if (sock4 == null && sock6 == null)
                    return found;

                EnumerateBroadcastTargets(udpDiscoveryPort, out var targets4, out var targets6);

                void SendBurst()
                {
                    if (sock4 != null)
                    {
                        for (int i = 0; i < targets4.Count; i++)
                        {
                            try { sock4.SendTo(query, 0, query.Length, SocketFlags.None, targets4[i]); } catch { }
                        }
                    }
                    if (sock6 != null)
                    {
                        for (int i = 0; i < targets6.Count; i++)
                        {
                            try { sock6.SendTo(query, 0, query.Length, SocketFlags.None, targets6[i]); } catch { }
                        }
                    }
                }

                var sw = Stopwatch.StartNew();
                long firstSendTs = Stopwatch.GetTimestamp();
                SendBurst();
                bool secondBurstSent = false;
                byte[] rxBuf = new byte[512];

                while (true)
                {
                    double elapsedMs = sw.Elapsed.TotalMilliseconds;
                    if (!secondBurstSent && elapsedMs >= 120.0)
                    {
                        secondBurstSent = true;
                        SendBurst();
                    }

                    int remainingMs = listenWindowMs - (int)elapsedMs;
                    if (remainingMs <= 0) break;

                    var readList = new List<Socket>(2);
                    if (sock4 != null) readList.Add(sock4);
                    if (sock6 != null) readList.Add(sock6);
                    int waitUs = Math.Min(remainingMs, 45) * 1000;

                    try
                    {
                        Socket.Select(readList, null, null, waitUs);
                    }
                    catch
                    {
                        break;
                    }

                    for (int s = 0; s < readList.Count; s++)
                    {
                        Socket rs = readList[s];
                        while (rs.Available > 0)
                        {
                            try
                            {
                                EndPoint remoteEp = new IPEndPoint(rs.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
                                int n = rs.ReceiveFrom(rxBuf, 0, rxBuf.Length, SocketFlags.None, ref remoteEp);
                                if (n <= 0 || !(remoteEp is IPEndPoint ipEp)) continue;
                                double rttMs = Math.Max(0.1, (Stopwatch.GetTimestamp() - firstSendTs) * 1000.0 / Stopwatch.Frequency);
                                if (TryParseDiscoveryReply(rxBuf, n, nonce, ipEp.Address, rttMs, out var room))
                                    found.Add(room);
                            }
                            catch (SocketException sex)
                            {
                                if (sex.SocketErrorCode == SocketError.ConnectionReset)
                                    continue;
                                break;
                            }
                            catch
                            {
                                break;
                            }
                        }
                    }
                }
            }
            finally
            {
                try { sock4?.Close(); } catch { }
                try { sock6?.Close(); } catch { }
            }

            return found;
        }

        internal static void EnumerateBroadcastTargets(int port, out List<IPEndPoint> ipv4Targets, out List<IPEndPoint> ipv6Targets)
        {
            var v4 = new List<IPEndPoint>();
            var v6 = new List<IPEndPoint>();
            var seen4 = new HashSet<string>(StringComparer.Ordinal);
            var seen6 = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void Add4(IPAddress ip)
            {
                if (ip == null || ip.AddressFamily != AddressFamily.InterNetwork) return;
                if (seen4.Add(ip.ToString()))
                    v4.Add(new IPEndPoint(ip, port));
            }

            void Add6(IPAddress ip)
            {
                if (ip == null || ip.AddressFamily != AddressFamily.InterNetworkV6) return;
                if (seen6.Add(ip.ToString()))
                    v6.Add(new IPEndPoint(ip, port));
            }

            Add4(IPAddress.Loopback);
            Add4(IPAddress.Broadcast);
            Add6(IPAddress.IPv6Loopback);
            Add6(IPAddress.Parse("ff02::1"));

            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                    string nameDesc = ((ni.Name ?? string.Empty) + " " + (ni.Description ?? string.Empty)).ToLowerInvariant();
                    if (DirectFastPathManager.IsProxyTunAdapter(nameDesc))
                        continue;

                    IPInterfaceProperties props;
                    try { props = ni.GetIPProperties(); }
                    catch { continue; }
                    if (props == null) continue;

                    foreach (var ua in props.UnicastAddresses)
                    {
                        IPAddress addr = ua?.Address;
                        if (addr == null || IPAddress.IsLoopback(addr)) continue;

                        if (addr.AddressFamily == AddressFamily.InterNetwork)
                        {
                            byte[] ipBytes = addr.GetAddressBytes();
                            if (ipBytes[0] == 169 && ipBytes[1] == 254) continue;

                            try
                            {
                                byte[] maskBytes = ua.IPv4Mask?.GetAddressBytes();
                                if (maskBytes != null && maskBytes.Length == 4)
                                {
                                    bool allOnes = maskBytes[0] == 255 && maskBytes[1] == 255 && maskBytes[2] == 255 && maskBytes[3] == 255;
                                    bool allZero = maskBytes[0] == 0 && maskBytes[1] == 0 && maskBytes[2] == 0 && maskBytes[3] == 0;
                                    if (!allOnes && !allZero)
                                    {
                                        byte[] bcast = new byte[4];
                                        for (int k = 0; k < 4; k++)
                                            bcast[k] = (byte)(ipBytes[k] | (byte)~maskBytes[k]);
                                        Add4(new IPAddress(bcast));
                                    }
                                }
                            }
                            catch { }
                        }
                    }

                    try
                    {
                        var ip6Props = props.GetIPv6Properties();
                        if (ip6Props != null && ip6Props.Index > 0)
                        {
                            var scopedFf02 = new IPAddress(IPAddress.Parse("ff02::1").GetAddressBytes(), ip6Props.Index);
                            Add6(scopedFf02);
                        }
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LanRoomDiscovery] Interface enumeration warning: {ex.Message}");
            }

            ipv4Targets = v4;
            ipv6Targets = v6;
        }

        public static List<string> EnumerateHostShareableEndpoints(int tcpPort)
        {
            var result = new List<string>();
            if (tcpPort <= 0 || tcpPort > 65535) return result;

            var cands = DirectFastPathManager.EnumerateLocalNetworkCandidates(
                tcpPort,
                includeDualStackIpv6: false,
                lanAndVirtualLanOnly: true);

            for (int i = 0; i < cands.Count; i++)
            {
                var c = cands[i];
                if (c?.Address == null || IPAddress.IsLoopback(c.Address)) continue;
                string label = $"{c.Address}:{c.Port}";
                if (!result.Contains(label))
                    result.Add(label);
            }
            return result;
        }

        internal static void MergeAndSortRooms(IReadOnlyList<DiscoveredRoomInfo> raw, List<DiscoveredRoomInfo> output)
        {
            output.Clear();
            if (raw == null || raw.Count == 0) return;

            var byRoomId = new Dictionary<ulong, DiscoveredRoomInfo>();
            var legacyNoId = new Dictionary<string, DiscoveredRoomInfo>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < raw.Count; i++)
            {
                var item = raw[i];
                if (item == null || string.IsNullOrEmpty(item.ConnectTarget)) continue;

                if (item.RoomInstanceId != 0)
                {
                    if (!byRoomId.TryGetValue(item.RoomInstanceId, out var existing))
                    {
                        byRoomId[item.RoomInstanceId] = item;
                    }
                    else if (ComparePreference(item, existing) < 0)
                    {
                        byRoomId[item.RoomInstanceId] = item;
                    }
                }
                else
                {
                    string key = $"{item.ConnectTarget}|{item.IsLanMode}";
                    if (!legacyNoId.TryGetValue(key, out var existing))
                    {
                        legacyNoId[key] = item;
                    }
                    else if (ComparePreference(item, existing) < 0)
                    {
                        legacyNoId[key] = item;
                    }
                }
            }

            output.AddRange(byRoomId.Values);
            output.AddRange(legacyNoId.Values);
            output.Sort(CompareDisplayOrder);
        }

        private static int GetRouteTier(DiscoveredRoomInfo room)
        {
            if (room == null) return 99;
            if (room.Source == DiscoveredRoomSource.LocalLoopback)
                return 0;
            if (room.Source == DiscoveredRoomSource.LanBroadcast)
            {
                if (IPAddress.TryParse(room.HostAddress, out IPAddress ip) && ip.AddressFamily == AddressFamily.InterNetwork)
                {
                    byte[] b = ip.GetAddressBytes();
                    bool isRfc1918 = b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
                    return isRfc1918 ? 1 : 2;
                }
                return 2;
            }
            return 3;
        }

        private static int ComparePreference(DiscoveredRoomInfo a, DiscoveredRoomInfo b)
        {
            // When deduplicating the SAME room seen over multiple paths, keep non-LAN loopback flag consistent
            // and pick the most direct/lowest-latency path.
            int tierCmp = GetRouteTier(a).CompareTo(GetRouteTier(b));
            if (tierCmp != 0) return tierCmp;
            return a.RttMs.CompareTo(b.RttMs);
        }

        private static int CompareDisplayOrder(DiscoveredRoomInfo a, DiscoveredRoomInfo b)
        {
            int joinCmp = b.IsJoinable.CompareTo(a.IsJoinable);
            if (joinCmp != 0) return joinCmp;

            int verCmp = b.VersionMatched.CompareTo(a.VersionMatched);
            if (verCmp != 0) return verCmp;

            int tierCmp = GetRouteTier(a).CompareTo(GetRouteTier(b));
            if (tierCmp != 0) return tierCmp;

            int rttCmp = a.RttMs.CompareTo(b.RttMs);
            if (rttCmp != 0) return rttCmp;

            return string.Compare(a.HostName, b.HostName, StringComparison.OrdinalIgnoreCase);
        }
    }
}
