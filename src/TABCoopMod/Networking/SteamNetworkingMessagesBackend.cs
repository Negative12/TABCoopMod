using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Steamworks;
using TABCoopMod.Core;

namespace TABCoopMod.Networking
{
    /// <summary>
    /// Live connection telemetry from Valve's ISteamNetworkingMessages002::GetSessionConnectionInfo.
    /// </summary>
    internal struct SteamSdrConnectionStatus
    {
        public int State;                    // ESteamNetworkingConnectionState (0=None, 1=Connecting, 2=FindingRoute, 3=Connected, 4=ClosedByPeer, 5=ProblemDetectedLocally)
        public int PingMs;                   // Instantaneous SDR / ICE ping in ms (-1 if unknown)
        public float QualityLocal;           // [0..1] local connection quality
        public int SendRateBytesPerSec;      // Current congestion-controlled send rate
        public int PendingUnreliableBytes;
        public int PendingReliableBytes;
        public int SentUnackedReliableBytes;
        public bool IsRelayed;               // True when routed through Valve SDR relay
        public bool IsFast;                  // True when Steam marks connection as fast/LAN
        public int EndReason;
        public string EndDebug;

        public bool IsConnected => State == 3;
        public bool IsConnecting => State == 1 || State == 2;
        public bool IsClosedOrBroken => State == 4 || State == 5;
        public int TotalReliableBacklogBytes =>
            Math.Max(0, PendingReliableBytes) + Math.Max(0, SentUnackedReliableBytes);
    }

    /// <summary>
    /// Transparent fragmentation/reassembly codec over ISteamNetworkingMessages002 channels.
    /// Valve caps SendMessageToUser at 512 KB (k_cbMaxSteamNetworkingSocketsMessageSizeSend);
    /// this codec slices any frame > 256 KB into ordered chunks with a 1-byte header so
    /// arbitrary-size reliable frames (up to 16 MB) work losslessly while small frames pay only 1 byte.
    /// </summary>
    internal sealed class SteamSdrFragmentCodec
    {
        public const int MaxChunkPayloadBytes = 256 * 1024;
        public const int MaxReassembledFrameBytes = TcpRxFrameBuffer.MaxPayloadBytes; // 16 MB

        public const byte TagSingle = 0x00;
        public const byte TagMore = 0x01;
        public const byte TagFinal = 0x02;

        private struct StreamKey : IEquatable<StreamKey>
        {
            public readonly ulong SteamId64;
            public readonly int Channel;

            public StreamKey(ulong steamId64, int channel)
            {
                SteamId64 = steamId64;
                Channel = channel;
            }

            public bool Equals(StreamKey other) => SteamId64 == other.SteamId64 && Channel == other.Channel;
            public override bool Equals(object obj) => obj is StreamKey other && Equals(other);
            public override int GetHashCode() => unchecked((SteamId64.GetHashCode() * 397) ^ Channel);
        }

        private readonly Dictionary<StreamKey, MemoryStream> _partialStreams = new Dictionary<StreamKey, MemoryStream>();

        public static List<byte[]> Encode(byte[] frame, int maxChunkPayloadBytes = MaxChunkPayloadBytes)
        {
            if (frame == null) throw new ArgumentNullException(nameof(frame));
            int cap = Math.Max(1, maxChunkPayloadBytes);
            var chunks = new List<byte[]>(frame.Length <= cap ? 1 : (frame.Length + cap - 1) / cap);

            if (frame.Length <= cap)
            {
                byte[] single = new byte[1 + frame.Length];
                single[0] = TagSingle;
                if (frame.Length > 0)
                    Buffer.BlockCopy(frame, 0, single, 1, frame.Length);
                chunks.Add(single);
                return chunks;
            }

            int offset = 0;
            while (offset < frame.Length)
            {
                int slice = Math.Min(cap, frame.Length - offset);
                bool isLast = offset + slice >= frame.Length;
                byte[] chunk = new byte[1 + slice];
                chunk[0] = isLast ? TagFinal : TagMore;
                Buffer.BlockCopy(frame, offset, chunk, 1, slice);
                chunks.Add(chunk);
                offset += slice;
            }

            return chunks;
        }

        public bool TryDecode(
            ulong remoteSteamId64,
            int channel,
            byte[] wireBytes,
            int wireLength,
            out byte[] completeFrame,
            out string error)
        {
            completeFrame = null;
            error = null;

            if (wireBytes == null || wireLength < 1)
            {
                error = "Empty SDR chunk.";
                return false;
            }

            byte tag = wireBytes[0];
            int payloadLen = wireLength - 1;
            var key = new StreamKey(remoteSteamId64, channel);

            if (tag == TagSingle)
            {
                if (_partialStreams.TryGetValue(key, out var stale))
                {
                    stale.Dispose();
                    _partialStreams.Remove(key);
                }

                if (payloadLen > MaxReassembledFrameBytes)
                {
                    error = $"Single SDR frame exceeds max size ({payloadLen}).";
                    return false;
                }

                completeFrame = payloadLen == 0 ? Array.Empty<byte>() : new byte[payloadLen];
                if (payloadLen > 0)
                    Buffer.BlockCopy(wireBytes, 1, completeFrame, 0, payloadLen);
                return true;
            }

            if (tag != TagMore && tag != TagFinal)
            {
                if (_partialStreams.TryGetValue(key, out var broken))
                {
                    broken.Dispose();
                    _partialStreams.Remove(key);
                }
                error = $"Unknown SDR fragment tag 0x{tag:X2}.";
                return false;
            }

            if (!_partialStreams.TryGetValue(key, out var ms))
            {
                ms = new MemoryStream(Math.Max(4096, payloadLen * 2));
                _partialStreams[key] = ms;
            }

            if (ms.Length + payloadLen > MaxReassembledFrameBytes)
            {
                ms.Dispose();
                _partialStreams.Remove(key);
                error = $"Reassembled SDR frame exceeds max size ({MaxReassembledFrameBytes}).";
                return false;
            }

            if (payloadLen > 0)
                ms.Write(wireBytes, 1, payloadLen);

            if (tag == TagFinal)
            {
                completeFrame = ms.ToArray();
                ms.Dispose();
                _partialStreams.Remove(key);
                return true;
            }

            return false;
        }

        public void ClearPeer(ulong remoteSteamId64)
        {
            if (_partialStreams.Count == 0) return;
            List<StreamKey> toRemove = null;
            foreach (var kv in _partialStreams)
            {
                if (kv.Key.SteamId64 == remoteSteamId64)
                {
                    kv.Value.Dispose();
                    if (toRemove == null) toRemove = new List<StreamKey>(3);
                    toRemove.Add(kv.Key);
                }
            }
            if (toRemove != null)
            {
                for (int i = 0; i < toRemove.Count; i++)
                    _partialStreams.Remove(toRemove[i]);
            }
        }

        public void ClearAll()
        {
            foreach (var ms in _partialStreams.Values)
            {
                try { ms.Dispose(); } catch { }
            }
            _partialStreams.Clear();
        }
    }

    /// <summary>
    /// Native x64 vtable bridge into Valve's modern Steam client interfaces exposed through steam_api64.dll:
    /// - ISteamNetworkingMessages002 (Valve SDR + ICE P2P with virtual channels, NoNagle, AutoRestartBrokenSession)
    /// - ISteamNetworkingUtils004 (16 MB send/recv buffers, fast ramp-up send rate, relay status)
    /// - ISteamFriends017 (slot 75: ActivateGameOverlayInviteDialogConnectString for lobby-less direct invites)
    /// - ISteamApps008 (slot 26: GetLaunchCommandLine for cold-start Rich Presence invite joins)
    ///
    /// Why: They Are Billions bundles a 2017 Steamworks.NET.dll (v10) that only wraps deprecated ISteamNetworking.
    /// SteamAPI_ISteamClient_GetISteamGenericInterface queries the live up-to-date steamclient64.dll directly,
    /// unlocking modern Valve SDR without replacing or patching any game binary on disk.
    /// All calls degrade gracefully to legacy ISteamNetworking whenever unavailable.
    /// </summary>
    internal static class SteamNetworkingMessagesBackend
    {
        public const string RichPresenceConnectPrefix = "-tabcoop-join=";
        public const string RichPresenceSteamAddressPrefix = "steam:";

        // ESteamNetworkingSend flags (steamnetworkingtypes.h)
        public const int SendFlagUnreliable = 0;
        public const int SendFlagNoNagle = 1;
        public const int SendFlagNoDelay = 4;
        public const int SendFlagReliable = 8;
        public const int SendFlagAutoRestartBrokenSession = 32;

        // EResult codes
        public const int EResultOK = 1;
        public const int EResultNoConnection = 3;
        public const int EResultLimitExceeded = 25;

        // ESteamNetworkingIdentityType
        internal const int IdentityTypeSteamId = 16;
        internal const int IdentityStructSize = 136;

        // ESteamNetworkingConfigValue
        private const int ConfigSendBufferSize = 9;
        private const int ConfigSendRateMin = 10;
        private const int ConfigSendRateMax = 11;
        private const int ConfigRecvBufferSize = 47;
        private const int ConfigScopeGlobal = 1;
        private const int ConfigDataTypeInt32 = 1;

        // Tuned for TABCoopMod lockstep + multi-MB snapshot streaming (do NOT cap at 1 MB/s and do NOT disable ICE)
        private const int TargetSendBufferBytes = 16 * 1024 * 1024;
        private const int TargetRecvBufferBytes = 16 * 1024 * 1024;
        private const int TargetSendRateMinBps = 512 * 1024;
        private const int TargetSendRateMaxBps = 16 * 1024 * 1024;

        // SteamNetConnectionInfo_t x64 offsets
        private const int InfoOffsetEndReason = 180;
        private const int InfoOffsetEndDebug = 184;
        private const int InfoOffsetFlags = 440;
        private const int ConnectionInfoFlagFast = 0x08;
        private const int ConnectionInfoFlagRelayed = 0x10;

        // SteamNetConnectionRealTimeStatus_t x64 offsets
        private const int StatusOffsetState = 0;
        private const int StatusOffsetPing = 4;
        private const int StatusOffsetQualityLocal = 8;
        private const int StatusOffsetSendRate = 32;
        private const int StatusOffsetPendingUnreliable = 36;
        private const int StatusOffsetPendingReliable = 40;
        private const int StatusOffsetSentUnackedReliable = 44;

        // SteamNetworkingMessage_t x64 offsets
        private const int MsgOffsetDataPtr = 0;
        private const int MsgOffsetSize = 8;
        private const int MsgOffsetIdentityType = 16;
        private const int MsgOffsetIdentitySteamId = 24;
        private const int MsgOffsetReleaseFn = 184;

        // SteamNetworkingRelayNetworkStatus_t x64 offsets
        private const int RelayStatusOffsetDebugMsg = 16;
        private const int RelayAvailabilityCurrent = 100;

        private const int MaxReceiveBatch = 64;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int SendMessageToUserFn(IntPtr self, IntPtr identityRemote, IntPtr pubData, uint cubData, int nSendFlags, int nRemoteChannel);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int ReceiveMessagesOnChannelFn(IntPtr self, int nLocalChannel, IntPtr ppOutMessages, int nMaxMessages);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool AcceptSessionWithUserFn(IntPtr self, IntPtr identityRemote);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool CloseSessionWithUserFn(IntPtr self, IntPtr identityRemote);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int GetSessionConnectionInfoFn(IntPtr self, IntPtr identityRemote, IntPtr pConnectionInfo, IntPtr pQuickStatus);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int GetRelayNetworkStatusFn(IntPtr self, IntPtr pDetails);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool CheckPingDataUpToDateFn(IntPtr self, float flMaxAgeSeconds);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool SetConfigValueFn(IntPtr self, int eValue, int eScopeType, IntPtr scopeObj, int eDataType, IntPtr pArg);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void ReleaseMessageFn(IntPtr pMessage);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void ActivateInviteDialogConnectStringFn(IntPtr self, IntPtr pchConnectString);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int GetLaunchCommandLineFn(IntPtr self, IntPtr pszCommandLine, int cubCommandLine);

        [DllImport("steam_api64", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr SteamClient();

        [DllImport("steam_api64", CallingConvention = CallingConvention.Cdecl)]
        private static extern int SteamAPI_GetHSteamUser();

        [DllImport("steam_api64", CallingConvention = CallingConvention.Cdecl)]
        private static extern int SteamAPI_GetHSteamPipe();

        [DllImport("steam_api64", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr SteamAPI_ISteamClient_GetISteamGenericInterface(
            IntPtr self, int hSteamUser, int hSteamPipe, [MarshalAs(UnmanagedType.LPStr)] string pchVersion);

        private static readonly object InitLock = new object();
        private static readonly object ScratchLock = new object();
        private static readonly ReaderWriterLockSlim NativeGate = new ReaderWriterLockSlim(LockRecursionPolicy.SupportsRecursion);

        private static volatile bool _initialized;
        private static volatile bool _available;
        private static volatile bool _shutdown;
        private static bool _processExitHooked;
        private static bool _richPresenceOffered;
        private static ulong _richPresenceHostSteamId;
        private static int _lastRelayAvail = int.MinValue;

        private static IntPtr _msgsPtr;
        private static IntPtr _utilsPtr;
        private static SendMessageToUserFn _sendFn;
        private static ReceiveMessagesOnChannelFn _recvFn;
        private static AcceptSessionWithUserFn _acceptFn;
        private static CloseSessionWithUserFn _closeFn;
        private static GetSessionConnectionInfoFn _infoFn;
        private static GetRelayNetworkStatusFn _relayStatusFn;
        private static CheckPingDataUpToDateFn _checkPingFn;
        private static SetConfigValueFn _setConfigFn;

        private static IntPtr _cachedReleaseFnPtr;
        private static ReleaseMessageFn _cachedReleaseFn;

        // Reusable unmanaged scratch buffers (freed only on process exit)
        private static IntPtr _identityBuf;
        private static IntPtr _recvListBuf;
        private static IntPtr _connInfoBuf;
        private static IntPtr _quickStatusBuf;
        private static IntPtr _relayStatusBuf;

        public static bool IsAvailable => _available && !_shutdown;

        public static string UnavailableReason { get; private set; } = string.Empty;

        public static int LastRelayAvailability => Volatile.Read(ref _lastRelayAvail);

        private static bool IsDisabledByEnv()
        {
            string v = Environment.GetEnvironmentVariable("TABCOOP_DISABLE_STEAM_SDR");
            return string.Equals(v, "1", StringComparison.Ordinal)
                || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
        }

        private static bool EnterNative()
        {
            NativeGate.EnterReadLock();
            if (!_shutdown) return true;
            NativeGate.ExitReadLock();
            return false;
        }

        private static void LeaveNative()
        {
            NativeGate.ExitReadLock();
        }

        private static T BindVtableMethod<T>(IntPtr ifacePtr, int slotIndex) where T : class
        {
            IntPtr vtable = Marshal.ReadIntPtr(ifacePtr);
            IntPtr fnPtr = Marshal.ReadIntPtr(vtable, slotIndex * IntPtr.Size);
            if (fnPtr == IntPtr.Zero)
                throw new InvalidOperationException($"Null vtable slot {slotIndex} on native Steam interface.");
            return Marshal.GetDelegateForFunctionPointer<T>(fnPtr);
        }

        internal static void WriteSteamIdIdentity(IntPtr buffer, ulong steamId64)
        {
            for (int off = 0; off < IdentityStructSize; off += 8)
                Marshal.WriteInt64(buffer, off, 0L);
            Marshal.WriteInt32(buffer, 0, IdentityTypeSteamId);
            Marshal.WriteInt32(buffer, 4, 8);
            Marshal.WriteInt64(buffer, 8, unchecked((long)steamId64));
        }

        public static bool TryEnsureInitialized()
        {
            if (_shutdown) return false;
            if (_initialized) return _available;

            lock (InitLock)
            {
                if (_initialized) return _available;

                if (IsDisabledByEnv())
                {
                    _initialized = true;
                    _available = false;
                    UnavailableReason = "disabled by TABCOOP_DISABLE_STEAM_SDR";
                    ModLogger.Info("[SteamSDR] Modern ISteamNetworkingMessages002 disabled by TABCOOP_DISABLE_STEAM_SDR; using legacy ISteamNetworking.");
                    return false;
                }

                try
                {
                    if (!SteamAPI.IsSteamRunning())
                    {
                        UnavailableReason = "Steam not running";
                        return false; // Retryable once Steam is up
                    }

                    IntPtr client = SteamClient();
                    int hUser = SteamAPI_GetHSteamUser();
                    int hPipe = SteamAPI_GetHSteamPipe();
                    if (client == IntPtr.Zero || hUser == 0 || hPipe == 0)
                    {
                        UnavailableReason = "SteamClient/HSteamUser/HSteamPipe unavailable";
                        return false;
                    }

                    IntPtr utils = SteamAPI_ISteamClient_GetISteamGenericInterface(client, 0, hPipe, "SteamNetworkingUtils004");
                    if (utils == IntPtr.Zero)
                        utils = SteamAPI_ISteamClient_GetISteamGenericInterface(client, hUser, hPipe, "SteamNetworkingUtils004");

                    IntPtr msgs = SteamAPI_ISteamClient_GetISteamGenericInterface(client, hUser, hPipe, "SteamNetworkingMessages002");
                    if (utils == IntPtr.Zero || msgs == IntPtr.Zero)
                    {
                        _initialized = true;
                        _available = false;
                        UnavailableReason = "Steam client does not expose SteamNetworkingMessages002/Utils004";
                        ModLogger.Warn($"[SteamSDR] {UnavailableReason}; falling back to legacy ISteamNetworking.");
                        return false;
                    }

                    _utilsPtr = utils;
                    _msgsPtr = msgs;
                    _sendFn = BindVtableMethod<SendMessageToUserFn>(msgs, 0);
                    _recvFn = BindVtableMethod<ReceiveMessagesOnChannelFn>(msgs, 1);
                    _acceptFn = BindVtableMethod<AcceptSessionWithUserFn>(msgs, 2);
                    _closeFn = BindVtableMethod<CloseSessionWithUserFn>(msgs, 3);
                    _infoFn = BindVtableMethod<GetSessionConnectionInfoFn>(msgs, 5);

                    _relayStatusFn = BindVtableMethod<GetRelayNetworkStatusFn>(utils, 1);
                    _checkPingFn = BindVtableMethod<CheckPingDataUpToDateFn>(utils, 7);
                    _setConfigFn = BindVtableMethod<SetConfigValueFn>(utils, 16);

                    _identityBuf = Marshal.AllocHGlobal(200);
                    _recvListBuf = Marshal.AllocHGlobal(MaxReceiveBatch * IntPtr.Size);
                    _connInfoBuf = Marshal.AllocHGlobal(2048);
                    _quickStatusBuf = Marshal.AllocHGlobal(1024);
                    _relayStatusBuf = Marshal.AllocHGlobal(1024);

                    bool okSendBuf = TrySetGlobalInt32Config(ConfigSendBufferSize, TargetSendBufferBytes);
                    bool okRecvBuf = TrySetGlobalInt32Config(ConfigRecvBufferSize, TargetRecvBufferBytes);
                    bool okMinRate = TrySetGlobalInt32Config(ConfigSendRateMin, TargetSendRateMinBps);
                    bool okMaxRate = TrySetGlobalInt32Config(ConfigSendRateMax, TargetSendRateMaxBps);

                    // Wake up Valve's SDR relay config & ping matrix early (non-blocking)
                    _checkPingFn(_utilsPtr, 1e10f);

                    if (!_processExitHooked)
                    {
                        _processExitHooked = true;
                        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
                    }

                    _initialized = true;
                    _available = true;
                    UnavailableReason = string.Empty;

                    string relaySummary = PollRelayNetworkStatus(logOnChange: false);
                    ModLogger.Info($"[SteamSDR] Bound ISteamNetworkingMessages002 + ISteamNetworkingUtils004 (sendBuf16MB={okSendBuf}, recvBuf16MB={okRecvBuf}, rateMin={okMinRate}, rateMax={okMaxRate}, ICE=default, relay={relaySummary}).");
                    return true;
                }
                catch (Exception ex)
                {
                    _initialized = true;
                    _available = false;
                    UnavailableReason = $"{ex.GetType().Name}: {ex.Message}";
                    ModLogger.Warn($"[SteamSDR] Init failed ({UnavailableReason}); falling back to legacy ISteamNetworking.");
                    return false;
                }
            }
        }

        private static bool TrySetGlobalInt32Config(int configKey, int value)
        {
            if (_setConfigFn == null || _utilsPtr == IntPtr.Zero) return false;
            IntPtr arg = Marshal.AllocHGlobal(8);
            try
            {
                Marshal.WriteInt32(arg, value);
                return _setConfigFn(_utilsPtr, configKey, ConfigScopeGlobal, IntPtr.Zero, ConfigDataTypeInt32, arg);
            }
            catch
            {
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(arg);
            }
        }

        public static string PollRelayNetworkStatus(bool logOnChange = true)
        {
            if (!IsAvailable || _relayStatusFn == null) return "unavailable";
            if (!EnterNative()) return "shutdown";
            try
            {
                lock (ScratchLock)
                {
                    int avail = _relayStatusFn(_utilsPtr, _relayStatusBuf);
                    int prev = Interlocked.Exchange(ref _lastRelayAvail, avail);
                    string summary;
                    if (avail == RelayAvailabilityCurrent)
                        summary = "Ready";
                    else if (avail > 0)
                        summary = $"Initializing({avail})";
                    else
                        summary = $"Unavailable({avail}:{ReadAnsiCString(_relayStatusBuf + RelayStatusOffsetDebugMsg, 96)})";

                    if (logOnChange && avail != prev)
                        ModLogger.Info($"[SteamSDR] Valve SDR relay status: {summary}");
                    return summary;
                }
            }
            catch (Exception ex)
            {
                return $"err:{ex.Message}";
            }
            finally
            {
                LeaveNative();
            }
        }

        public static int SendRawChunk(ulong remoteSteamId64, SendChannel channel, byte[] chunk, int length)
        {
            if (!IsAvailable || remoteSteamId64 == 0 || chunk == null || length <= 0)
                return EResultNoConnection;

            int flags = channel == SendChannel.UnreliableSequenced
                ? (SendFlagUnreliable | SendFlagNoNagle | SendFlagNoDelay)
                : (SendFlagReliable | SendFlagNoNagle | SendFlagAutoRestartBrokenSession);

            if (!EnterNative()) return EResultNoConnection;
            GCHandle pin = GCHandle.Alloc(chunk, GCHandleType.Pinned);
            try
            {
                lock (ScratchLock)
                {
                    WriteSteamIdIdentity(_identityBuf, remoteSteamId64);
                    return _sendFn(_msgsPtr, _identityBuf, pin.AddrOfPinnedObject(), (uint)length, flags, (int)channel);
                }
            }
            catch
            {
                return EResultNoConnection;
            }
            finally
            {
                pin.Free();
                LeaveNative();
            }
        }

        public static int SendFrame(ulong remoteSteamId64, SendChannel channel, byte[] frame)
        {
            if (!IsAvailable || remoteSteamId64 == 0 || frame == null || frame.Length == 0)
                return EResultNoConnection;

            var chunks = SteamSdrFragmentCodec.Encode(frame);
            for (int i = 0; i < chunks.Count; i++)
            {
                int res = SendRawChunk(remoteSteamId64, channel, chunks[i], chunks[i].Length);
                if (res != EResultOK)
                    return res;
            }
            return EResultOK;
        }

        public static int ReceiveFrames(
            int channel,
            SteamSdrFragmentCodec codec,
            Action<ulong, byte[]> onFrame,
            int maxBatches = 16)
        {
            if (!IsAvailable || codec == null || onFrame == null) return 0;

            int delivered = 0;
            List<KeyValuePair<ulong, byte[]>> batch = null;

            for (int b = 0; b < maxBatches; b++)
            {
                batch?.Clear();
                int count;
                if (!EnterNative()) break;
                try
                {
                    lock (ScratchLock)
                    {
                        count = _recvFn(_msgsPtr, channel, _recvListBuf, MaxReceiveBatch);
                        if (count <= 0) break;
                        if (batch == null) batch = new List<KeyValuePair<ulong, byte[]>>(count);
                        for (int i = 0; i < count; i++)
                        {
                            IntPtr msgPtr = Marshal.ReadIntPtr(_recvListBuf, i * IntPtr.Size);
                            if (msgPtr == IntPtr.Zero) continue;
                            try
                            {
                                IntPtr dataPtr = Marshal.ReadIntPtr(msgPtr, MsgOffsetDataPtr);
                                int size = Marshal.ReadInt32(msgPtr, MsgOffsetSize);
                                int idType = Marshal.ReadInt32(msgPtr, MsgOffsetIdentityType);
                                if (idType == IdentityTypeSteamId && dataPtr != IntPtr.Zero && size > 0 && size <= SteamSdrFragmentCodec.MaxChunkPayloadBytes + 16)
                                {
                                    ulong senderSteamId = unchecked((ulong)Marshal.ReadInt64(msgPtr, MsgOffsetIdentitySteamId));
                                    byte[] copy = new byte[size];
                                    Marshal.Copy(dataPtr, copy, 0, size);
                                    batch.Add(new KeyValuePair<ulong, byte[]>(senderSteamId, copy));
                                }
                            }
                            finally
                            {
                                ReleaseNativeMessage(msgPtr);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[SteamSDR] ReceiveMessagesOnChannel(ch={channel}) failed: {ex.Message}");
                    break;
                }
                finally
                {
                    LeaveNative();
                }

                if (batch != null)
                {
                    for (int i = 0; i < batch.Count; i++)
                    {
                        ulong sid = batch[i].Key;
                        byte[] raw = batch[i].Value;
                        if (codec.TryDecode(sid, channel, raw, raw.Length, out byte[] frame, out string err))
                        {
                            delivered++;
                            onFrame(sid, frame);
                        }
                        else if (!string.IsNullOrEmpty(err))
                        {
                            ModLogger.Warn($"[SteamSDR] Dropped malformed chunk from {sid} on ch={channel}: {err}");
                        }
                    }
                }

                if (count < MaxReceiveBatch) break;
            }

            return delivered;
        }

        private static void ReleaseNativeMessage(IntPtr msgPtr)
        {
            IntPtr releasePtr = Marshal.ReadIntPtr(msgPtr, MsgOffsetReleaseFn);
            if (releasePtr == IntPtr.Zero) return;
            if (releasePtr != _cachedReleaseFnPtr)
            {
                _cachedReleaseFn = Marshal.GetDelegateForFunctionPointer<ReleaseMessageFn>(releasePtr);
                _cachedReleaseFnPtr = releasePtr;
            }
            _cachedReleaseFn(msgPtr);
        }

        public static bool AcceptSession(ulong remoteSteamId64)
        {
            if (!IsAvailable || remoteSteamId64 == 0) return false;
            if (!EnterNative()) return false;
            try
            {
                lock (ScratchLock)
                {
                    WriteSteamIdIdentity(_identityBuf, remoteSteamId64);
                    return _acceptFn(_msgsPtr, _identityBuf);
                }
            }
            catch
            {
                return false;
            }
            finally
            {
                LeaveNative();
            }
        }

        public static bool CloseSession(ulong remoteSteamId64)
        {
            if (!IsAvailable || remoteSteamId64 == 0) return false;
            if (!EnterNative()) return false;
            try
            {
                lock (ScratchLock)
                {
                    WriteSteamIdIdentity(_identityBuf, remoteSteamId64);
                    return _closeFn(_msgsPtr, _identityBuf);
                }
            }
            catch
            {
                return false;
            }
            finally
            {
                LeaveNative();
            }
        }

        public static int AcceptSteamFriendsSessions(ulong excludeSteamId64)
        {
            if (!IsAvailable) return 0;
            int accepted = 0;
            try
            {
                int friendCount = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate);
                if (friendCount <= 0) return 0;
                for (int i = 0; i < friendCount; i++)
                {
                    CSteamID fid = SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate);
                    if (!fid.IsValid() || fid.m_SteamID == 0 || fid.m_SteamID == excludeSteamId64)
                        continue;
                    if (AcceptSession(fid.m_SteamID))
                        accepted++;
                }
            }
            catch { }
            return accepted;
        }

        public static bool TryGetSessionStatus(ulong remoteSteamId64, out SteamSdrConnectionStatus status)
        {
            status = default;
            if (!IsAvailable || remoteSteamId64 == 0) return false;
            if (!EnterNative()) return false;
            try
            {
                lock (ScratchLock)
                {
                    WriteSteamIdIdentity(_identityBuf, remoteSteamId64);
                    int state = _infoFn(_msgsPtr, _identityBuf, _connInfoBuf, _quickStatusBuf);
                    status.State = state;
                    if (state <= 0)
                        return true;

                    status.PingMs = Marshal.ReadInt32(_quickStatusBuf, StatusOffsetPing);
                    status.QualityLocal = BitConverter.ToSingle(BitConverter.GetBytes(Marshal.ReadInt32(_quickStatusBuf, StatusOffsetQualityLocal)), 0);
                    status.SendRateBytesPerSec = Marshal.ReadInt32(_quickStatusBuf, StatusOffsetSendRate);
                    int pendUnrel = Marshal.ReadInt32(_quickStatusBuf, StatusOffsetPendingUnreliable);
                    int pendRel = Marshal.ReadInt32(_quickStatusBuf, StatusOffsetPendingReliable);
                    int unackRel = Marshal.ReadInt32(_quickStatusBuf, StatusOffsetSentUnackedReliable);
                    status.PendingUnreliableBytes = (pendUnrel >= 0 && pendUnrel <= 268435456) ? pendUnrel : 0;
                    status.PendingReliableBytes = (pendRel >= 0 && pendRel <= 268435456) ? pendRel : 0;
                    status.SentUnackedReliableBytes = (unackRel >= 0 && unackRel <= 268435456) ? unackRel : 0;

                    int infoFlags = Marshal.ReadInt32(_connInfoBuf, InfoOffsetFlags);
                    status.IsRelayed = (infoFlags & ConnectionInfoFlagRelayed) != 0;
                    status.IsFast = (infoFlags & ConnectionInfoFlagFast) != 0;
                    if (state >= 4)
                    {
                        status.EndReason = Marshal.ReadInt32(_connInfoBuf, InfoOffsetEndReason);
                        status.EndDebug = ReadAnsiCString(_connInfoBuf + InfoOffsetEndDebug, 100);
                    }
                    return true;
                }
            }
            catch
            {
                return false;
            }
            finally
            {
                LeaveNative();
            }
        }

        // ---- Rich Presence Direct Invite (Lobby-less fallback & Steam Friends "Join Game") ----

        public static string BuildRichPresenceConnectString(ulong hostSteamId64)
        {
            if (hostSteamId64 == 0) return string.Empty;
            return $"{RichPresenceConnectPrefix}{RichPresenceSteamAddressPrefix}{hostSteamId64.ToString(CultureInfo.InvariantCulture)}";
        }

        public static bool TryParseRichPresenceConnectTarget(string commandOrConnectString, out string hostSteamIdString)
        {
            hostSteamIdString = null;
            if (string.IsNullOrWhiteSpace(commandOrConnectString)) return false;

            string[] tokens = commandOrConnectString.Split(new[] { ' ', '\t', '"', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < tokens.Length; i++)
            {
                string tok = tokens[i];
                if (!tok.StartsWith(RichPresenceConnectPrefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                string value = tok.Substring(RichPresenceConnectPrefix.Length);
                if (!value.StartsWith(RichPresenceSteamAddressPrefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                string idPart = value.Substring(RichPresenceSteamAddressPrefix.Length);
                if (ulong.TryParse(idPart, NumberStyles.None, CultureInfo.InvariantCulture, out ulong parsedId) && parsedId != 0)
                {
                    hostSteamIdString = parsedId.ToString(CultureInfo.InvariantCulture);
                    return true;
                }
            }

            return false;
        }

        public static bool OfferRichPresenceJoin(ulong hostSteamId64)
        {
            if (_shutdown || hostSteamId64 == 0) return false;
            if (_richPresenceOffered && _richPresenceHostSteamId == hostSteamId64) return true;
            try
            {
                if (!SteamAPI.IsSteamRunning()) return false;
                string connectStr = BuildRichPresenceConnectString(hostSteamId64);
                bool ok = SteamFriends.SetRichPresence("connect", connectStr);
                if (ok)
                {
                    _richPresenceOffered = true;
                    _richPresenceHostSteamId = hostSteamId64;
                    if (!_processExitHooked)
                    {
                        _processExitHooked = true;
                        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
                    }
                    ModLogger.Info($"[SteamSDR] RichPresence connect advertised ({connectStr}); Steam friends can join directly.");
                }
                return ok;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[SteamSDR] OfferRichPresenceJoin failed: {ex.Message}");
                return false;
            }
        }

        public static void ClearRichPresenceJoin()
        {
            if (!_richPresenceOffered) return;
            _richPresenceOffered = false;
            _richPresenceHostSteamId = 0;
            if (_shutdown) return;
            try
            {
                if (SteamAPI.IsSteamRunning())
                    SteamFriends.SetRichPresence("connect", string.Empty);
            }
            catch { }
        }

        public static bool OpenDirectInviteOverlay(ulong hostSteamId64)
        {
            if (_shutdown || hostSteamId64 == 0) return false;
            string connectStr = BuildRichPresenceConnectString(hostSteamId64);
            OfferRichPresenceJoin(hostSteamId64);

            try
            {
                if (SteamAPI.IsSteamRunning() && SteamUtils.IsOverlayEnabled())
                {
                    if (EnterNative())
                    {
                        try
                        {
                            IntPtr client = SteamClient();
                            int hUser = SteamAPI_GetHSteamUser();
                            int hPipe = SteamAPI_GetHSteamPipe();
                            IntPtr friends017 = (client != IntPtr.Zero && hUser != 0 && hPipe != 0)
                                ? SteamAPI_ISteamClient_GetISteamGenericInterface(client, hUser, hPipe, "SteamFriends017")
                                : IntPtr.Zero;

                            if (friends017 != IntPtr.Zero)
                            {
                                var fn = BindVtableMethod<ActivateInviteDialogConnectStringFn>(friends017, 75);
                                byte[] utf8 = Encoding.UTF8.GetBytes(connectStr + "\0");
                                GCHandle pin = GCHandle.Alloc(utf8, GCHandleType.Pinned);
                                try
                                {
                                    fn(friends017, pin.AddrOfPinnedObject());
                                    ModLogger.Info("[SteamSDR] Opened SteamFriends017 direct invite dialog.");
                                    return true;
                                }
                                finally
                                {
                                    pin.Free();
                                }
                            }
                        }
                        finally
                        {
                            LeaveNative();
                        }
                    }

                    SteamFriends.ActivateGameOverlay("Friends");
                    ModLogger.Info("[SteamSDR] Opened Steam Overlay Friends panel (fallback from SteamFriends017).");
                    return true;
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[SteamSDR] Overlay direct invite failed: {ex.Message}");
            }

            try
            {
                Process.Start(new ProcessStartInfo("steam://open/friends") { UseShellExecute = true })?.Dispose();
                ModLogger.Info("[SteamSDR] Opened Steam client Friends window via steam://open/friends.");
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[SteamSDR] Failed to open Steam Friends window: {ex.Message}");
                return false;
            }
        }

        public static string TryGetSteamLaunchCommandLine()
        {
            if (_shutdown) return string.Empty;
            if (!EnterNative()) return string.Empty;
            IntPtr buf = IntPtr.Zero;
            try
            {
                if (!SteamAPI.IsSteamRunning()) return string.Empty;
                IntPtr client = SteamClient();
                int hUser = SteamAPI_GetHSteamUser();
                int hPipe = SteamAPI_GetHSteamPipe();
                if (client == IntPtr.Zero || hUser == 0 || hPipe == 0) return string.Empty;

                IntPtr apps008 = SteamAPI_ISteamClient_GetISteamGenericInterface(client, hUser, hPipe, "STEAMAPPS_INTERFACE_VERSION008");
                if (apps008 == IntPtr.Zero) return string.Empty;

                var fn = BindVtableMethod<GetLaunchCommandLineFn>(apps008, 26);
                buf = Marshal.AllocHGlobal(1024);
                Marshal.WriteByte(buf, 0);
                int len = fn(apps008, buf, 1024);
                return len > 0 ? ReadAnsiCString(buf, 1023) : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
            finally
            {
                if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
                LeaveNative();
            }
        }

        private static string ReadAnsiCString(IntPtr ptr, int maxLen)
        {
            if (ptr == IntPtr.Zero || maxLen <= 0) return string.Empty;
            int len = 0;
            while (len < maxLen && Marshal.ReadByte(ptr, len) != 0) len++;
            if (len == 0) return string.Empty;
            byte[] bytes = new byte[len];
            Marshal.Copy(ptr, bytes, 0, len);
            return Encoding.UTF8.GetString(bytes);
        }

        private static void OnProcessExit(object sender, EventArgs e)
        {
            try { ClearRichPresenceJoin(); } catch { }
            NativeGate.EnterWriteLock();
            _shutdown = true;
            NativeGate.ExitWriteLock();
        }
    }
}
