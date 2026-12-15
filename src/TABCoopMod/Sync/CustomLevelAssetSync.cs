using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using DXVision;
using Steamworks;
using TABCoopMod.Core;
using TABCoopMod.Localization;
using TABCoopMod.Networking;
using TABCoopMod.Testing;

namespace TABCoopMod.Sync
{
    public enum WorkshopPreflightClientStatus : byte
    {
        QueryPending = 0,
        ReadyLocalInstalled = 1,
        WaitingUserConfirm = 2,
        Subscribing = 3,
        Downloading = 4,
        ReadySkipUseFallback = 5,
        ReadyNoAssetsNeeded = 6
    }

    /// <summary>
    /// Synchronizes custom-level external assets (Strings.csv, portraits, scripts, custom sounds)
    /// between Host and Clients:
    /// 1. Pre-snapshot Workshop Preflight checks whether each Client already has the Host's Steam
    ///    Workshop pack locally installed; installed Clients skip all P2P asset transfer (0 bytes).
    /// 2. Missing Workshop packs (large/heavy asset packs or packs with audio/multiple portraits)
    ///    prompt the Client right inside the waiting room with one-click SteamUGC.SubscribeItem +
    ///    high-priority SteamUGC.DownloadItem and hot-resolve ContentPath with zero game restart.
    /// 3. Fallback asset sync (for SteamID==0 local maps, tiny text-only packs, or Clients who skip
    ///    Workshop download) streams in 32 KB chunks (PacketType.CustomLevelAssetChunk) so Steam
    ///    P2P's 1 MB reliable packet hard limit is never exceeded.
    /// </summary>
    public static class CustomLevelAssetSync
    {
        public const uint TabSteamAppId = 644930u;
        public const int AssetChunkSizeBytes = 32768;             // 32 KB per reliable packet (< 1 MB Steam P2P cap)
        public const int WorkshopPromptThresholdBytes = 512 * 1024; // 512 KB triggers Workshop subscribe prompt
        public const int WorkshopPromptThresholdFileCount = 4;    // >= 4 external files triggers prompt
        public const int MaxSingleFileBytes = 4 * 1024 * 1024;    // 4 MB per fallback file (covers large PNGs)
        public const int MaxTotalBundleBytes = 16 * 1024 * 1024;  // 16 MB total chunked fallback budget
        public const int MaxFallbackFileCount = 256;
        private const int MaxSmallFallbackSoundBytes = 512 * 1024; // Include tiny UI SFX in P2P fallback; leave large BGM to Workshop
        private const int MaxSmallPackDirectAudioBytes = 2 * 1024 * 1024;
        private const double HostQueryResendIntervalMs = 2500.0;
        private const double HostSilentPeerFallbackMs = 15000.0;
        private const double ClientDownloadProgressReportMs = 400.0;
        private const double ClientDownloadStallTimeoutMs = 20000.0;

        private const byte PreflightOp_HostQuery = 1;
        private const byte PreflightOp_ClientStatus = 2;

        private enum ClientPreflightPhase : byte
        {
            Idle = 0,
            WaitingUserConfirm = 1,
            Subscribing = 2,
            Downloading = 3,
            Stalled = 4,
            Error = 5,
            Installed = 6
        }

        public struct AssetBundleEntry
        {
            public string Rel;
            public byte[] Bytes;
        }

        public struct ClientWorkshopPromptSnapshot
        {
            public int PreflightToken;
            public ulong SteamId;
            public string Title;
            public long TotalAssetBytes;
            public int AssetFileCount;
            public bool HasAudioAssets;
            public string StatusText;
            public float Progress01;
            public bool IsBusy;
            public bool IsErrorOrStalled;
            public bool IsCompleted;
        }

        private sealed class HostPeerPreflightState
        {
            public WorkshopPreflightClientStatus Status;
            public long DownloadedBytes;
            public long TotalBytes;
            public double FirstQuerySentTicks;
            public double LastQuerySentTicks;
            public string Detail = string.Empty;
        }

        private sealed class IncomingChunkedBundle
        {
            public int BundleId;
            public int TotalPayloadBytes;
            public int TotalChunks;
            public readonly Dictionary<int, byte[]> Chunks = new Dictionary<int, byte[]>();
        }

        private static readonly object _sync = new object();

        // Fallback bundle cache (name preserved for SessionStateResetAuditTests)
        private static string _lastBroadcastBundleKey;
        private static byte[] _cachedHostPayload;
        private static int _hostBundleSeq;
        private static readonly HashSet<byte> _sentToPeers = new HashSet<byte>();

        // Host preflight state
        private static string _hostPreflightBundleKey;
        private static int _hostPreflightToken;
        private static ulong _hostPreflightSteamId;
        private static string _hostPreflightFolderName = string.Empty;
        private static string _hostPreflightTitle = string.Empty;
        private static long _hostPreflightTotalBytes;
        private static int _hostPreflightFileCount;
        private static bool _hostPreflightHasAudio;
        private static bool _hostPreflightHasFallback;
        private static bool _hostPreflightBlocking;
        private static readonly Dictionary<byte, HostPeerPreflightState> _hostPeerPreflight = new Dictionary<byte, HostPeerPreflightState>();

        // Client preflight & SteamUGC download state
        private static bool _clientPreflightActive;
        private static int _clientPreflightToken;
        private static ulong _clientPreflightSteamId;
        private static string _clientPreflightFolderName = string.Empty;
        private static string _clientPreflightTitle = string.Empty;
        private static long _clientPreflightTotalAssetBytes;
        private static int _clientPreflightFileCount;
        private static bool _clientPreflightHasAudio;
        private static bool _clientPreflightHasFallback;
        private static ClientPreflightPhase _clientPhase;
        private static ulong _clientDownloadedBytes;
        private static ulong _clientTotalDownloadBytes;
        private static ulong _clientLastObservedDlBytes;
        private static double _clientLastProgressTicks = -1.0;
        private static double _clientLastHostReportTicks = -10000.0;
        private static bool _clientWatchManualInstall;
        private static string _clientStatusMessage = string.Empty;
        private static CallResult<RemoteStorageSubscribePublishedFileResult_t> _steamSubscribeCallResult;
        private static Callback<DownloadItemResult_t> _steamDownloadCallback;

        // Client-side resolved directories (live Workshop install + chunked P2P fallback cache)
        private static string _clientActiveWorkshopDir;
        private static ulong _clientActiveWorkshopSteamId;
        private static string _clientActiveCacheDir;
        private static ulong _clientActiveSteamId;
        private static string _clientActiveFolderName;
        private static IncomingChunkedBundle _incomingBundle;

        public static bool IsHostPreflightBlocking
        {
            get
            {
                lock (_sync) return _hostPreflightBlocking;
            }
        }

        public static bool IsClientPreflightActive
        {
            get
            {
                lock (_sync) return _clientPreflightActive;
            }
        }

        public static void Reset()
        {
            DisposeSteamCallbacks();
            lock (_sync)
            {
                _lastBroadcastBundleKey = null;
                _cachedHostPayload = null;
                _hostBundleSeq = 0;
                _sentToPeers.Clear();

                _hostPreflightBundleKey = null;
                _hostPreflightToken = 0;
                _hostPreflightSteamId = 0UL;
                _hostPreflightFolderName = string.Empty;
                _hostPreflightTitle = string.Empty;
                _hostPreflightTotalBytes = 0L;
                _hostPreflightFileCount = 0;
                _hostPreflightHasAudio = false;
                _hostPreflightHasFallback = false;
                _hostPreflightBlocking = false;
                _hostPeerPreflight.Clear();

                _clientPreflightActive = false;
                _clientPreflightToken = 0;
                _clientPreflightSteamId = 0UL;
                _clientPreflightFolderName = string.Empty;
                _clientPreflightTitle = string.Empty;
                _clientPreflightTotalAssetBytes = 0L;
                _clientPreflightFileCount = 0;
                _clientPreflightHasAudio = false;
                _clientPreflightHasFallback = false;
                _clientPhase = ClientPreflightPhase.Idle;
                _clientDownloadedBytes = 0UL;
                _clientTotalDownloadBytes = 0UL;
                _clientLastObservedDlBytes = 0UL;
                _clientLastProgressTicks = -1.0;
                _clientLastHostReportTicks = -10000.0;
                _clientWatchManualInstall = false;
                _clientStatusMessage = string.Empty;

                _clientActiveWorkshopDir = null;
                _clientActiveWorkshopSteamId = 0UL;
                _clientActiveCacheDir = null;
                _clientActiveSteamId = 0UL;
                _clientActiveFolderName = null;
                _incomingBundle = null;
            }
            try { UI.WorkshopSubscribeDialog.Reset(); } catch { }
            GameBridge.InvalidateCustomLevelStringsCache();
        }

        public static void OnPeerDisconnected(byte peerId)
        {
            if (peerId <= 1) return;
            lock (_sync)
            {
                _sentToPeers.Remove(peerId);
                _hostPeerPreflight.Remove(peerId);
                bool anyPending = false;
                foreach (var kv in _hostPeerPreflight)
                {
                    if (!IsTerminalPreflightStatus(kv.Value.Status))
                    {
                        anyPending = true;
                        break;
                    }
                }
                if (!anyPending)
                    _hostPreflightBlocking = false;
            }
        }

        // ====================================================================
        // Pure Decision & Directory Inspection Helpers (Unit-Testable)
        // ====================================================================

        /// <summary>
        /// Decides whether a missing Steam Workshop pack should trigger the in-lobby
        /// subscribe/download confirmation prompt rather than silent chunked P2P fallback.
        /// </summary>
        public static bool ShouldPromptWorkshopSubscribe(
            ulong steamId,
            long totalExternalBytes,
            int externalFileCount,
            bool hasAudioAssets)
        {
            if (steamId == 0UL || externalFileCount <= 0)
                return false;
            if (hasAudioAssets)
                return true;
            if (totalExternalBytes >= WorkshopPromptThresholdBytes)
                return true;
            if (externalFileCount >= WorkshopPromptThresholdFileCount)
                return true;
            return false;
        }

        /// <summary>
        /// Scans a custom-level ContentPath on disk for external asset files (portraits, audio,
        /// Strings.csv), excluding the compiled map container (*.TABLevel) and save checksums.
        /// </summary>
        public static void InspectContentDirectoryExternalAssets(
            string contentPath,
            out int fileCount,
            out long totalBytes,
            out bool hasAudio)
        {
            fileCount = 0;
            totalBytes = 0L;
            hasAudio = false;
            if (string.IsNullOrWhiteSpace(contentPath) || !Directory.Exists(contentPath))
                return;

            try
            {
                foreach (string file in Directory.EnumerateFiles(contentPath, "*", SearchOption.AllDirectories))
                {
                    string ext = Path.GetExtension(file);
                    if (string.Equals(ext, ".TABLevel", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ext, ".zxsav", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ext, ".zxcheck", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ext, ".tmp", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    long len = 0L;
                    try { len = new FileInfo(file).Length; } catch { continue; }
                    if (len <= 0L) continue;

                    fileCount++;
                    totalBytes += len;
                    if (IsAudioExtension(ext))
                        hasAudio = true;
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[CustomAssetSync] InspectContentDirectoryExternalAssets failed for '{contentPath}': {ex.Message}");
            }
        }

        private static bool IsAudioExtension(string ext)
        {
            return string.Equals(ext, ".mp3", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext, ".wav", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext, ".ogg", StringComparison.OrdinalIgnoreCase);
        }

        public static List<byte[]> SplitPayloadIntoChunks(byte[] payload, int maxChunkBytes = AssetChunkSizeBytes)
        {
            var chunks = new List<byte[]>();
            if (payload == null || payload.Length == 0)
                return chunks;

            int step = Math.Max(1024, maxChunkBytes);
            for (int offset = 0; offset < payload.Length; offset += step)
            {
                int count = Math.Min(step, payload.Length - offset);
                byte[] chunk = new byte[count];
                Buffer.BlockCopy(payload, offset, chunk, 0, count);
                chunks.Add(chunk);
            }
            return chunks;
        }

        public static byte[] SerializeBundleEntries(ulong steamId, string folderName, IReadOnlyList<AssetBundleEntry> entries)
        {
            if (entries == null || entries.Count == 0)
                return null;

            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms, Encoding.UTF8))
            {
                w.Write(steamId);
                w.Write(folderName ?? string.Empty);
                w.Write(entries.Count);
                for (int i = 0; i < entries.Count; i++)
                {
                    w.Write(entries[i].Rel ?? string.Empty);
                    byte[] data = entries[i].Bytes ?? Array.Empty<byte>();
                    w.Write(data.Length);
                    w.Write(data);
                }
                w.Flush();
                return ms.ToArray();
            }
        }

        public static bool TryParseBundleEntries(
            byte[] payload,
            out ulong steamId,
            out string folderName,
            out List<AssetBundleEntry> entries)
        {
            steamId = 0UL;
            folderName = string.Empty;
            entries = new List<AssetBundleEntry>();
            if (payload == null || payload.Length < 12)
                return false;

            try
            {
                using (var ms = new MemoryStream(payload))
                using (var r = new BinaryReader(ms, Encoding.UTF8))
                {
                    steamId = r.ReadUInt64();
                    folderName = r.ReadString() ?? string.Empty;
                    int fileCount = r.ReadInt32();
                    if (fileCount < 0 || fileCount > MaxFallbackFileCount)
                        return false;

                    long totalRead = 0;
                    for (int i = 0; i < fileCount; i++)
                    {
                        string rel = SanitizeRelativeFileName(r.ReadString());
                        int len = r.ReadInt32();
                        if (len < 0 || len > MaxSingleFileBytes)
                            return false;
                        byte[] data = r.ReadBytes(len);
                        if (data.Length != len)
                            return false;
                        totalRead += len;
                        if (totalRead > MaxTotalBundleBytes + 1024)
                            return false;
                        if (!string.IsNullOrEmpty(rel))
                            entries.Add(new AssetBundleEntry { Rel = rel, Bytes = data });
                    }
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        // ====================================================================
        // Host Pre-Snapshot Preflight Gate
        // ====================================================================

        /// <summary>
        /// Called by Host before BroadcastCurrentLevelSnapshot(). Returns true when all connected
        /// remote peers have either confirmed local Workshop assets or finished/skipped subscription,
        /// false while waiting for peers to respond or download from Steam Workshop.
        /// </summary>
        public static bool EnsureHostPreflightReadyForSnapshot()
        {
            var transport = CoopSessionManager.Transport;
            if (transport == null || !transport.IsHost)
            {
                ClearHostPreflightBlockingOnly();
                return true;
            }

            var peers = transport.ConnectedPeers;
            if (peers == null || peers.Count <= 1)
            {
                ClearHostPreflightBlockingOnly();
                return true;
            }

            object fileInfo = GameBridge.GetCurrentCustomLevelFileInfo();
            if (fileInfo == null)
            {
                ClearHostPreflightBlockingOnly();
                return true;
            }

            GameBridge.ReadCustomLevelFileInfo(fileInfo, out string contentPath, out string folderName, out ulong steamId, out string title);
            if (string.IsNullOrWhiteSpace(contentPath) || !Directory.Exists(contentPath))
            {
                ClearHostPreflightBlockingOnly();
                return true;
            }

            string bundleKey = $"{steamId}|{folderName ?? string.Empty}|{contentPath}";
            double now = DXHelper_Environment.Ticks;
            var toQuery = new List<byte>(2);
            bool allReady = true;

            int token;
            ulong qSteamId;
            string qFolder;
            string qTitle;
            long qTotalBytes;
            int qFileCount;
            bool qHasAudio;
            bool qHasFallback;

            lock (_sync)
            {
                if (!string.Equals(_hostPreflightBundleKey, bundleKey, StringComparison.Ordinal))
                {
                    InspectContentDirectoryExternalAssets(contentPath, out int fCount, out long fBytes, out bool fAudio);
                    _hostPreflightBundleKey = bundleKey;
                    _hostPreflightToken++;
                    _hostPreflightSteamId = steamId;
                    _hostPreflightFolderName = folderName ?? string.Empty;
                    _hostPreflightTitle = !string.IsNullOrWhiteSpace(title) ? title : (folderName ?? string.Empty);
                    _hostPreflightTotalBytes = fBytes;
                    _hostPreflightFileCount = fCount;
                    _hostPreflightHasAudio = fAudio;
                    _hostPreflightHasFallback = fCount > 0;
                    _hostPeerPreflight.Clear();
                    ModLogger.Info($"[CustomAssetSync] Host preflight initialized: token={_hostPreflightToken}, steamId={steamId}, title='{_hostPreflightTitle}', files={fCount}, bytes={fBytes:N0}, audio={fAudio}.");
                }

                if (_hostPreflightFileCount <= 0)
                {
                    _hostPreflightBlocking = false;
                    return true;
                }

                var activeRemotePids = new HashSet<byte>();
                for (int i = 0; i < peers.Count; i++)
                {
                    byte pid = peers[i].PlayerId;
                    if (pid > 1) activeRemotePids.Add(pid);
                }

                var stalePids = new List<byte>();
                foreach (byte pid in _hostPeerPreflight.Keys)
                {
                    if (!activeRemotePids.Contains(pid))
                        stalePids.Add(pid);
                }
                for (int i = 0; i < stalePids.Count; i++)
                    _hostPeerPreflight.Remove(stalePids[i]);

                foreach (byte pid in activeRemotePids)
                {
                    if (!_hostPeerPreflight.TryGetValue(pid, out var st))
                    {
                        st = new HostPeerPreflightState
                        {
                            Status = WorkshopPreflightClientStatus.QueryPending,
                            TotalBytes = _hostPreflightTotalBytes,
                            FirstQuerySentTicks = now,
                            LastQuerySentTicks = now
                        };
                        _hostPeerPreflight[pid] = st;
                        toQuery.Add(pid);
                        allReady = false;
                        continue;
                    }

                    if (IsTerminalPreflightStatus(st.Status))
                        continue;

                    if (st.Status == WorkshopPreflightClientStatus.QueryPending)
                    {
                        if (now - st.FirstQuerySentTicks >= HostSilentPeerFallbackMs && now >= st.FirstQuerySentTicks)
                        {
                            ModLogger.Warn($"[CustomAssetSync] Peer P{pid} did not answer preflight within {HostSilentPeerFallbackMs / 1000.0:F0}s; proceeding with chunked fallback.");
                            st.Status = WorkshopPreflightClientStatus.ReadySkipUseFallback;
                            continue;
                        }
                        if (now - st.LastQuerySentTicks >= HostQueryResendIntervalMs || now < st.LastQuerySentTicks)
                        {
                            st.LastQuerySentTicks = now;
                            toQuery.Add(pid);
                        }
                    }

                    allReady = false;
                }

                _hostPreflightBlocking = !allReady;
                token = _hostPreflightToken;
                qSteamId = _hostPreflightSteamId;
                qFolder = _hostPreflightFolderName;
                qTitle = _hostPreflightTitle;
                qTotalBytes = _hostPreflightTotalBytes;
                qFileCount = _hostPreflightFileCount;
                qHasAudio = _hostPreflightHasAudio;
                qHasFallback = _hostPreflightHasFallback;
            }

            for (int i = 0; i < toQuery.Count; i++)
            {
                byte pid = toQuery[i];
                transport.SendToPeer(pid, SendChannel.ReliableCommand, PacketType.CustomLevelAssetPreflight, w =>
                {
                    w.Write(PreflightOp_HostQuery);
                    w.Write(token);
                    w.Write(qSteamId);
                    w.Write(qFolder);
                    w.Write(qTitle);
                    w.Write(qTotalBytes);
                    w.Write(qFileCount);
                    w.Write(qHasAudio);
                    w.Write(qHasFallback);
                });
                ModLogger.Info($"[CustomAssetSync] Sent WorkshopAssetPreflight query (token={token}, steamId={qSteamId}, bytes={qTotalBytes:N0}) to Peer P{pid}.");
            }

            return allReady;
        }

        private static bool IsTerminalPreflightStatus(WorkshopPreflightClientStatus status)
        {
            return status == WorkshopPreflightClientStatus.ReadyLocalInstalled
                || status == WorkshopPreflightClientStatus.ReadySkipUseFallback
                || status == WorkshopPreflightClientStatus.ReadyNoAssetsNeeded;
        }

        private static void ClearHostPreflightBlockingOnly()
        {
            lock (_sync)
            {
                _hostPreflightBlocking = false;
            }
        }

        // ====================================================================
        // Host Chunked Fallback Asset Broadcast (P0 1 MB Steam P2P Fix)
        // ====================================================================

        /// <summary>
        /// Called by Host right before broadcasting a snapshot. Skips peers that already have the
        /// Workshop map installed locally, and streams fallback assets to remaining peers in 32 KB
        /// chunks (PacketType.CustomLevelAssetChunk) so Steam P2P's 1 MB reliable cap is never hit.
        /// </summary>
        public static void HostBroadcastIfNeeded()
        {
            var transport = CoopSessionManager.Transport;
            if (transport == null || !transport.IsHost)
                return;

            object fileInfo = GameBridge.GetCurrentCustomLevelFileInfo();
            if (fileInfo == null)
                return;

            GameBridge.ReadCustomLevelFileInfo(fileInfo, out string contentPath, out string folderName, out ulong steamId, out string title);
            if (string.IsNullOrWhiteSpace(contentPath) || !Directory.Exists(contentPath))
                return;

            var peers = transport.ConnectedPeers;
            if (peers == null) return;

            var targetPeers = new List<byte>(2);
            string bundleKey = $"{steamId}|{folderName ?? string.Empty}|{contentPath}";

            lock (_sync)
            {
                if (!string.Equals(_lastBroadcastBundleKey, bundleKey, StringComparison.Ordinal))
                {
                    _lastBroadcastBundleKey = bundleKey;
                    _cachedHostPayload = null;
                    _sentToPeers.Clear();
                }

                for (int i = 0; i < peers.Count; i++)
                {
                    byte pid = peers[i].PlayerId;
                    if (pid <= 1) continue;
                    if (_sentToPeers.Contains(pid)) continue;

                    if (_hostPeerPreflight.TryGetValue(pid, out var st)
                        && (st.Status == WorkshopPreflightClientStatus.ReadyLocalInstalled
                            || st.Status == WorkshopPreflightClientStatus.ReadyNoAssetsNeeded))
                    {
                        _sentToPeers.Add(pid);
                        ModLogger.Info($"[CustomAssetSync] Peer P{pid} already has local assets (status={st.Status}); skipped P2P asset transfer.");
                        continue;
                    }

                    targetPeers.Add(pid);
                }
            }

            if (targetPeers.Count == 0)
                return;

            byte[] payload;
            int bundleId;
            lock (_sync)
            {
                if (_cachedHostPayload == null)
                {
                    _cachedHostPayload = BuildBundlePayload(steamId, folderName ?? string.Empty, contentPath);
                    _hostBundleSeq++;
                }
                payload = _cachedHostPayload;
                bundleId = _hostBundleSeq;
            }

            if (payload == null || payload.Length == 0)
            {
                lock (_sync)
                {
                    for (int i = 0; i < targetPeers.Count; i++)
                        _sentToPeers.Add(targetPeers[i]);
                }
                return;
            }

            var chunks = SplitPayloadIntoChunks(payload, AssetChunkSizeBytes);
            for (int pIdx = 0; pIdx < targetPeers.Count; pIdx++)
            {
                byte pid = targetPeers[pIdx];
                for (int c = 0; c < chunks.Count; c++)
                {
                    byte[] chunkBytes = chunks[c];
                    int chunkIndex = c;
                    int totalChunks = chunks.Count;
                    int totalLen = payload.Length;
                    int bId = bundleId;
                    transport.SendToPeer(pid, SendChannel.ReliableOrdered, PacketType.CustomLevelAssetChunk, w =>
                    {
                        w.Write(bId);
                        w.Write(totalLen);
                        w.Write(totalChunks);
                        w.Write(chunkIndex);
                        w.Write(chunkBytes.Length);
                        w.Write(chunkBytes);
                    });
                }

                lock (_sync) _sentToPeers.Add(pid);
                ModLogger.Info($"[CustomAssetSync] Streamed fallback assets ({payload.Length:N0} bytes in {chunks.Count} x 32KB chunk(s), title='{title ?? folderName}') to Peer P{pid}.");
            }
        }

        // ====================================================================
        // Packet Handlers (Preflight, Chunked, and Legacy Single-Frame)
        // ====================================================================

        internal static void HandlePreflightPacket(byte senderId, BinaryReader r)
        {
            var transport = CoopSessionManager.Transport;
            if (transport == null) return;

            try
            {
                byte op = r.ReadByte();
                if (op == PreflightOp_HostQuery)
                {
                    if (transport.IsHost) return;
                    int token = r.ReadInt32();
                    ulong steamId = r.ReadUInt64();
                    string folderName = r.ReadString() ?? string.Empty;
                    string title = r.ReadString() ?? string.Empty;
                    long totalBytes = r.ReadInt64();
                    int fileCount = r.ReadInt32();
                    bool hasAudio = r.ReadBoolean();
                    bool hasFallback = r.ReadBoolean();
                    HandleClientPreflightQuery(token, steamId, folderName, title, totalBytes, fileCount, hasAudio, hasFallback);
                }
                else if (op == PreflightOp_ClientStatus)
                {
                    if (!transport.IsHost) return;
                    int token = r.ReadInt32();
                    var status = (WorkshopPreflightClientStatus)r.ReadByte();
                    long dlBytes = r.ReadInt64();
                    long totBytes = r.ReadInt64();
                    string detail = r.BaseStream.Position < r.BaseStream.Length ? (r.ReadString() ?? string.Empty) : string.Empty;

                    lock (_sync)
                    {
                        if (token != _hostPreflightToken)
                            return;
                        if (!_hostPeerPreflight.TryGetValue(senderId, out var st))
                        {
                            st = new HostPeerPreflightState();
                            _hostPeerPreflight[senderId] = st;
                        }
                        st.Status = status;
                        st.DownloadedBytes = Math.Max(0L, dlBytes);
                        if (totBytes > 0L) st.TotalBytes = totBytes;
                        st.Detail = detail;
                    }
                    ModLogger.Info($"[CustomAssetSync] Host received preflight status from Peer P{senderId}: token={token}, status={status}, dl={dlBytes:N0}/{totBytes:N0}{(string.IsNullOrEmpty(detail) ? "" : $", detail='{detail}'")}.");
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[CustomAssetSync] Failed to handle preflight packet from Peer {senderId}: {ex.Message}");
            }
        }

        internal static void HandleAssetChunkPacket(byte senderId, BinaryReader r)
        {
            if (CoopSessionManager.Transport != null && CoopSessionManager.Transport.IsHost)
                return;

            try
            {
                int bundleId = r.ReadInt32();
                int totalPayloadBytes = r.ReadInt32();
                int totalChunks = r.ReadInt32();
                int chunkIndex = r.ReadInt32();
                int chunkLen = r.ReadInt32();

                if (totalPayloadBytes <= 0 || totalPayloadBytes > MaxTotalBundleBytes + 65536
                    || totalChunks <= 0 || totalChunks > 1024
                    || chunkIndex < 0 || chunkIndex >= totalChunks
                    || chunkLen <= 0 || chunkLen > AssetChunkSizeBytes)
                {
                    ModLogger.Warn($"[CustomAssetSync] Rejected invalid asset chunk (bundle={bundleId}, chunk={chunkIndex}/{totalChunks}, len={chunkLen}, total={totalPayloadBytes}).");
                    return;
                }

                byte[] chunkBytes = r.ReadBytes(chunkLen);
                if (chunkBytes.Length != chunkLen)
                    return;

                byte[] completedPayload = null;
                lock (_sync)
                {
                    if (_incomingBundle == null || _incomingBundle.BundleId != bundleId)
                    {
                        _incomingBundle = new IncomingChunkedBundle
                        {
                            BundleId = bundleId,
                            TotalPayloadBytes = totalPayloadBytes,
                            TotalChunks = totalChunks
                        };
                    }

                    _incomingBundle.Chunks[chunkIndex] = chunkBytes;
                    if (_incomingBundle.Chunks.Count >= _incomingBundle.TotalChunks)
                    {
                        byte[] assembled = new byte[_incomingBundle.TotalPayloadBytes];
                        int pos = 0;
                        bool ok = true;
                        for (int i = 0; i < _incomingBundle.TotalChunks; i++)
                        {
                            if (!_incomingBundle.Chunks.TryGetValue(i, out byte[] part) || pos + part.Length > assembled.Length)
                            {
                                ok = false;
                                break;
                            }
                            Buffer.BlockCopy(part, 0, assembled, pos, part.Length);
                            pos += part.Length;
                        }
                        _incomingBundle = null;
                        if (ok && pos == assembled.Length)
                            completedPayload = assembled;
                    }
                }

                if (completedPayload != null)
                    ApplyAssembledBundlePayload(senderId, completedPayload);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[CustomAssetSync] Failed to handle asset chunk from Peer {senderId}: {ex.Message}");
            }
        }

        internal static void HandleAssetBundlePacket(byte senderId, BinaryReader r)
        {
            if (CoopSessionManager.Transport != null && CoopSessionManager.Transport.IsHost)
                return;

            try
            {
                long remaining = r.BaseStream.Length - r.BaseStream.Position;
                if (remaining <= 0 || remaining > MaxTotalBundleBytes + 65536)
                    return;
                byte[] raw = r.ReadBytes((int)remaining);
                ApplyAssembledBundlePayload(senderId, raw);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[CustomAssetSync] Failed to handle legacy asset bundle from Peer {senderId}: {ex.Message}");
            }
        }

        private static void ApplyAssembledBundlePayload(byte senderId, byte[] payload)
        {
            if (!TryParseBundleEntries(payload, out ulong steamId, out string folderName, out var entries))
            {
                ModLogger.Warn($"[CustomAssetSync] Rejected malformed asset bundle payload ({payload?.Length ?? 0} bytes) from Peer {senderId}.");
                return;
            }

            if (entries.Count == 0)
                return;

            try
            {
                string safeKey = ComputeSafeFolderKey(steamId, folderName);
                string targetDir = Path.Combine(Path.GetTempPath(), "TABCoopMod_CustomAssets", safeKey);
                Directory.CreateDirectory(targetDir);

                long totalWritten = 0;
                for (int i = 0; i < entries.Count; i++)
                {
                    string relName = entries[i].Rel;
                    byte[] data = entries[i].Bytes;
                    string destPath = Path.Combine(targetDir, relName);
                    string destParent = Path.GetDirectoryName(destPath);
                    if (!string.IsNullOrEmpty(destParent))
                        Directory.CreateDirectory(destParent);
                    File.WriteAllBytes(destPath, data);
                    totalWritten += data.Length;
                }

                lock (_sync)
                {
                    _clientActiveCacheDir = targetDir;
                    _clientActiveSteamId = steamId;
                    _clientActiveFolderName = folderName;
                }
                GameBridge.InvalidateCustomLevelStringsCache();
                ModLogger.Info($"[CustomAssetSync] Cached {entries.Count} custom level fallback asset(s) ({totalWritten:N0} bytes) to '{targetDir}'.");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[CustomAssetSync] Failed writing fallback assets from Peer {senderId}: {ex.Message}");
            }
        }

        // ====================================================================
        // Client Preflight & One-Click SteamUGC Auto-Subscribe / Download
        // ====================================================================

        private static void HandleClientPreflightQuery(
            int token,
            ulong steamId,
            string folderName,
            string title,
            long totalBytes,
            int fileCount,
            bool hasAudio,
            bool hasFallback)
        {
            // Ignore duplicate query for an already-active prompt of the same token.
            lock (_sync)
            {
                if (_clientPreflightActive && _clientPreflightToken == token)
                {
                    SendClientPreflightStatusLocked();
                    return;
                }
            }

            // 1. Check if this Steam Workshop item is already installed & up-to-date locally.
            if (steamId != 0UL && TryResolveLocalWorkshopInstallDir(steamId, out string installedDir, out bool needsUpdate) && !needsUpdate)
            {
                lock (_sync)
                {
                    _clientActiveWorkshopDir = installedDir;
                    _clientActiveWorkshopSteamId = steamId;
                    _clientPreflightActive = false;
                    _clientPhase = ClientPreflightPhase.Idle;
                }
                GameBridge.InvalidateCustomLevelStringsCache();
                ModLogger.Info($"[CustomAssetSync] Workshop item {steamId} already installed locally at '{installedDir}'; replying ReadyLocalInstalled.");
                SendClientPreflightStatus(token, WorkshopPreflightClientStatus.ReadyLocalInstalled, totalBytes, totalBytes, string.Empty);
                return;
            }

            // 2. Non-interactive automated tests or small/local packs bypass the interactive subscribe modal.
            bool promptNeeded = ShouldPromptWorkshopSubscribe(steamId, totalBytes, fileCount, hasAudio);
            if (!promptNeeded || TestHarnessConfig.Enabled || TestHarnessConfig.ControlEnabled)
            {
                var status = hasFallback
                    ? WorkshopPreflightClientStatus.ReadySkipUseFallback
                    : WorkshopPreflightClientStatus.ReadyNoAssetsNeeded;
                ModLogger.Info($"[CustomAssetSync] Bypassing Workshop prompt (steamId={steamId}, promptNeeded={promptNeeded}, test={TestHarnessConfig.Enabled || TestHarnessConfig.ControlEnabled}) -> replying {status}.");
                SendClientPreflightStatus(token, status, 0L, totalBytes, string.Empty);
                return;
            }

            // 3. Enter interactive Workshop Subscribe confirmation inside the waiting room.
            DisposeSteamCallbacks();
            lock (_sync)
            {
                _clientPreflightActive = true;
                _clientPreflightToken = token;
                _clientPreflightSteamId = steamId;
                _clientPreflightFolderName = folderName;
                _clientPreflightTitle = !string.IsNullOrWhiteSpace(title) ? title : folderName;
                _clientPreflightTotalAssetBytes = totalBytes;
                _clientPreflightFileCount = fileCount;
                _clientPreflightHasAudio = hasAudio;
                _clientPreflightHasFallback = hasFallback;
                _clientPhase = ClientPreflightPhase.WaitingUserConfirm;
                _clientDownloadedBytes = 0UL;
                _clientTotalDownloadBytes = totalBytes > 0L ? (ulong)totalBytes : 0UL;
                _clientLastObservedDlBytes = 0UL;
                _clientLastProgressTicks = -1.0;
                _clientLastHostReportTicks = DXHelper_Environment.Ticks;
                _clientWatchManualInstall = false;
                _clientStatusMessage = Loc.T("ws.dlg_status_confirm");
            }

            SendClientPreflightStatus(token, WorkshopPreflightClientStatus.WaitingUserConfirm, 0L, totalBytes, string.Empty);
            ModLogger.Info($"[CustomAssetSync] Prompting Client to subscribe to Workshop SteamID={steamId} ('{title}', {totalBytes:N0} bytes, {fileCount} files, audio={hasAudio}).");
        }

        public static void StartClientWorkshopSubscribeAndDownload()
        {
            ulong steamId;
            int token;
            long totalBytes;
            lock (_sync)
            {
                if (!_clientPreflightActive || _clientPreflightSteamId == 0UL)
                    return;
                if (_clientPhase == ClientPreflightPhase.Subscribing || _clientPhase == ClientPreflightPhase.Downloading || _clientPhase == ClientPreflightPhase.Installed)
                    return;
                steamId = _clientPreflightSteamId;
                token = _clientPreflightToken;
                totalBytes = _clientPreflightTotalAssetBytes;
            }

            if (!IsSteamLoggedOnSafe())
            {
                lock (_sync)
                {
                    _clientPhase = ClientPreflightPhase.Error;
                    _clientStatusMessage = Loc.T("ws.dlg_status_offline");
                }
                SendClientPreflightStatus(token, WorkshopPreflightClientStatus.WaitingUserConfirm, 0L, totalBytes, "steam_offline");
                return;
            }

            if (TryResolveLocalWorkshopInstallDir(steamId, out string alreadyDir, out bool needsUpdate) && !needsUpdate)
            {
                CompleteClientWorkshopInstall(alreadyDir);
                return;
            }

            DisposeSteamCallbacks();
            try
            {
                var itemId = new PublishedFileId_t(steamId);
                _steamDownloadCallback = Callback<DownloadItemResult_t>.Create(OnSteamDownloadItemResult);

                EItemState state = (EItemState)SteamUGC.GetItemState(itemId);
                bool alreadySubscribed = (state & EItemState.k_EItemStateSubscribed) != 0;

                if (alreadySubscribed)
                {
                    ModLogger.Info($"[CustomAssetSync] Workshop item {steamId} already subscribed (state={state}); starting high-priority DownloadItem immediately.");
                    StartHighPrioritySteamDownload(itemId);
                    return;
                }

                lock (_sync)
                {
                    _clientPhase = ClientPreflightPhase.Subscribing;
                    _clientLastProgressTicks = DXHelper_Environment.Ticks;
                    _clientStatusMessage = Loc.F("ws.dlg_status_subscribing", steamId);
                }
                SendClientPreflightStatus(token, WorkshopPreflightClientStatus.Subscribing, 0L, totalBytes, string.Empty);

                SteamAPICall_t call = SteamUGC.SubscribeItem(itemId);
                if (call == SteamAPICall_t.Invalid)
                {
                    SetClientWorkshopError("InvalidCall");
                    return;
                }
                _steamSubscribeCallResult = CallResult<RemoteStorageSubscribePublishedFileResult_t>.Create(OnSteamSubscribeResult);
                _steamSubscribeCallResult.Set(call);
                ModLogger.Info($"[CustomAssetSync] Submitted SteamUGC.SubscribeItem({steamId}).");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[CustomAssetSync] StartClientWorkshopSubscribeAndDownload threw: {ex.Message}");
                SetClientWorkshopError(ex.GetType().Name);
            }
        }

        private static void OnSteamSubscribeResult(RemoteStorageSubscribePublishedFileResult_t res, bool ioFailure)
        {
            ulong expectedSteamId;
            lock (_sync)
            {
                if (!_clientPreflightActive) return;
                expectedSteamId = _clientPreflightSteamId;
            }

            if (res.m_nPublishedFileId.m_PublishedFileId != expectedSteamId)
                return;

            if (ioFailure || res.m_eResult != EResult.k_EResultOK)
            {
                string err = ioFailure ? "IOFailure" : res.m_eResult.ToString();
                ModLogger.Warn($"[CustomAssetSync] SteamUGC.SubscribeItem({expectedSteamId}) failed: {err}.");
                SetClientWorkshopError(err);
                return;
            }

            ModLogger.Info($"[CustomAssetSync] SteamUGC.SubscribeItem({expectedSteamId}) succeeded -> triggering high-priority DownloadItem.");
            StartHighPrioritySteamDownload(res.m_nPublishedFileId);
        }

        private static void StartHighPrioritySteamDownload(PublishedFileId_t itemId)
        {
            int token;
            long totalBytes;
            lock (_sync)
            {
                if (!_clientPreflightActive) return;
                _clientPhase = ClientPreflightPhase.Downloading;
                _clientDownloadedBytes = 0UL;
                _clientLastObservedDlBytes = 0UL;
                _clientLastProgressTicks = DXHelper_Environment.Ticks;
                _clientLastHostReportTicks = DXHelper_Environment.Ticks;
                _clientStatusMessage = Loc.T("ws.dlg_status_downloading_indet");
                token = _clientPreflightToken;
                totalBytes = _clientPreflightTotalAssetBytes;
            }
            SendClientPreflightStatus(token, WorkshopPreflightClientStatus.Downloading, 0L, totalBytes, string.Empty);

            bool ok = false;
            try { ok = SteamUGC.DownloadItem(itemId, true); } catch (Exception ex) { ModLogger.Warn($"[CustomAssetSync] DownloadItem threw: {ex.Message}"); }

            if (!ok)
            {
                if (TryResolveLocalWorkshopInstallDir(itemId.m_PublishedFileId, out string dir, out bool needsUpdate) && !needsUpdate)
                {
                    CompleteClientWorkshopInstall(dir);
                    return;
                }
                SetClientWorkshopError("DownloadItemFailed");
            }
        }

        private static void OnSteamDownloadItemResult(DownloadItemResult_t res)
        {
            ulong expectedSteamId;
            lock (_sync)
            {
                if (!_clientPreflightActive) return;
                expectedSteamId = _clientPreflightSteamId;
            }

            if (res.m_unAppID.m_AppId != TabSteamAppId || res.m_nPublishedFileId.m_PublishedFileId != expectedSteamId)
                return;

            if (res.m_eResult != EResult.k_EResultOK)
            {
                ModLogger.Warn($"[CustomAssetSync] SteamUGC.DownloadItem({expectedSteamId}) result failed: {res.m_eResult}.");
                SetClientWorkshopError(res.m_eResult.ToString());
                return;
            }

            if (TryResolveLocalWorkshopInstallDir(expectedSteamId, out string dir, out _))
            {
                CompleteClientWorkshopInstall(dir);
            }
            else
            {
                ModLogger.Warn($"[CustomAssetSync] DownloadItemResult OK for {expectedSteamId}, waiting for folder visibility.");
            }
        }

        public static void OpenClientWorkshopPage()
        {
            ulong steamId;
            lock (_sync)
            {
                if (!_clientPreflightActive || _clientPreflightSteamId == 0UL)
                    return;
                steamId = _clientPreflightSteamId;
                _clientWatchManualInstall = true;
                if (_clientPhase != ClientPreflightPhase.Downloading && _clientPhase != ClientPreflightPhase.Subscribing)
                    _clientStatusMessage = Loc.T("ws.dlg_status_overlay");
            }

            string url = $"https://steamcommunity.com/sharedfiles/filedetails/?id={steamId}";
            try
            {
                if (IsSteamLoggedOnSafe() && SteamUtils.IsOverlayEnabled())
                {
                    SteamFriends.ActivateGameOverlayToWebPage(url);
                    ModLogger.Info($"[CustomAssetSync] Opened Steam Overlay Workshop page: {url}");
                    return;
                }
            }
            catch { }

            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                ModLogger.Info($"[CustomAssetSync] Opened system browser Workshop page: {url}");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[CustomAssetSync] Failed to open Workshop URL '{url}': {ex.Message}");
            }
        }

        public static void SkipClientWorkshopAndProceed()
        {
            int token;
            long totalBytes;
            bool hasFallback;
            lock (_sync)
            {
                if (!_clientPreflightActive) return;
                token = _clientPreflightToken;
                totalBytes = _clientPreflightTotalAssetBytes;
                hasFallback = _clientPreflightHasFallback;
                _clientPreflightActive = false;
                _clientPhase = ClientPreflightPhase.Idle;
                _clientWatchManualInstall = false;
            }

            DisposeSteamCallbacks();
            try { UI.WorkshopSubscribeDialog.CloseImmediate(); } catch { }

            var status = hasFallback
                ? WorkshopPreflightClientStatus.ReadySkipUseFallback
                : WorkshopPreflightClientStatus.ReadyNoAssetsNeeded;
            ModLogger.Info($"[CustomAssetSync] Client chose to skip Workshop download -> replying {status}.");
            SendClientPreflightStatus(token, status, 0L, totalBytes, "user_skipped");
        }

        private static void CompleteClientWorkshopInstall(string installDir)
        {
            int token;
            long totalBytes;
            ulong steamId;
            lock (_sync)
            {
                if (!_clientPreflightActive) return;
                token = _clientPreflightToken;
                steamId = _clientPreflightSteamId;
                totalBytes = _clientPreflightTotalAssetBytes;
                _clientActiveWorkshopDir = installDir;
                _clientActiveWorkshopSteamId = steamId;
                _clientPhase = ClientPreflightPhase.Installed;
                _clientStatusMessage = Loc.T("ws.dlg_status_installed");
                _clientPreflightActive = false;
                _clientWatchManualInstall = false;
            }

            DisposeSteamCallbacks();
            GameBridge.InvalidateCustomLevelStringsCache();
            try { UI.WorkshopSubscribeDialog.CloseImmediate(); } catch { }

            ModLogger.Info($"[CustomAssetSync] Workshop item {steamId} installed cleanly at '{installDir}' -> replying ReadyLocalInstalled (hot-loaded without restart).");
            SendClientPreflightStatus(token, WorkshopPreflightClientStatus.ReadyLocalInstalled, totalBytes, totalBytes, string.Empty);
        }

        private static void SetClientWorkshopError(string errCode)
        {
            int token;
            long totalBytes;
            lock (_sync)
            {
                if (!_clientPreflightActive) return;
                _clientPhase = ClientPreflightPhase.Error;
                _clientStatusMessage = Loc.F("ws.dlg_status_err", errCode ?? "Error");
                token = _clientPreflightToken;
                totalBytes = _clientPreflightTotalAssetBytes;
            }
            SendClientPreflightStatus(token, WorkshopPreflightClientStatus.WaitingUserConfirm, 0L, totalBytes, errCode ?? "Error");
        }

        /// <summary>
        /// Frame tick called from CoopSessionManager.OnFrameTick(). Drives Steam callback polling,
        /// download progress monitoring, stall detection, and the native WorkshopSubscribeDialog UI.
        /// </summary>
        public static void Tick()
        {
            bool clientActive;
            ClientPreflightPhase phase;
            ulong steamId;
            bool watchManual;
            lock (_sync)
            {
                clientActive = _clientPreflightActive;
                phase = _clientPhase;
                steamId = _clientPreflightSteamId;
                watchManual = _clientWatchManualInstall;
            }

            if (clientActive)
            {
                if (!CoopSessionManager.IsSessionActive)
                {
                    Reset();
                    return;
                }

                // Ensure Steam callbacks run even in LAN/Loopback rooms while downloading from Workshop.
                try
                {
                    if (IsSteamRunningSafe())
                        SteamAPI.RunCallbacks();
                }
                catch { }

                if (steamId != 0UL && (phase == ClientPreflightPhase.Downloading || phase == ClientPreflightPhase.Stalled || watchManual))
                {
                    if (TryResolveLocalWorkshopInstallDir(steamId, out string dir, out bool needsUpdate) && !needsUpdate)
                    {
                        CompleteClientWorkshopInstall(dir);
                        return;
                    }
                }

                if (steamId != 0UL && (phase == ClientPreflightPhase.Downloading || phase == ClientPreflightPhase.Stalled || phase == ClientPreflightPhase.Subscribing))
                {
                    PollClientSteamDownloadProgress(steamId);
                }
            }

            try { UI.WorkshopSubscribeDialog.Tick(); } catch { }
        }

        private static void PollClientSteamDownloadProgress(ulong steamId)
        {
            double now = DXHelper_Environment.Ticks;
            var itemId = new PublishedFileId_t(steamId);
            ulong dl = 0UL;
            ulong tot = 0UL;
            bool hasDlInfo = false;
            try
            {
                hasDlInfo = SteamUGC.GetItemDownloadInfo(itemId, out dl, out tot);
            }
            catch { }

            bool shouldSendReport = false;
            int token = 0;
            long repDl = 0L;
            long repTot = 0L;
            WorkshopPreflightClientStatus repStatus = WorkshopPreflightClientStatus.Downloading;

            lock (_sync)
            {
                if (!_clientPreflightActive || _clientPreflightSteamId != steamId)
                    return;

                if (hasDlInfo && (dl > 0UL || tot > 0UL))
                {
                    _clientDownloadedBytes = dl;
                    if (tot > 0UL) _clientTotalDownloadBytes = tot;

                    if (dl > _clientLastObservedDlBytes)
                    {
                        _clientLastObservedDlBytes = dl;
                        _clientLastProgressTicks = now;
                        if (_clientPhase == ClientPreflightPhase.Stalled)
                            _clientPhase = ClientPreflightPhase.Downloading;
                    }

                    ulong denom = _clientTotalDownloadBytes > 0UL ? _clientTotalDownloadBytes : (ulong)Math.Max(1L, _clientPreflightTotalAssetBytes);
                    int pct = (int)Math.Max(0.0, Math.Min(99.0, dl * 100.0 / denom));
                    _clientStatusMessage = Loc.F("ws.dlg_status_downloading", pct, dl / (1024.0 * 1024.0), denom / (1024.0 * 1024.0));
                }

                if ((_clientPhase == ClientPreflightPhase.Downloading || _clientPhase == ClientPreflightPhase.Subscribing)
                    && _clientLastProgressTicks > 0.0
                    && now - _clientLastProgressTicks >= ClientDownloadStallTimeoutMs)
                {
                    _clientPhase = ClientPreflightPhase.Stalled;
                    _clientStatusMessage = Loc.T("ws.dlg_status_stalled");
                    shouldSendReport = true;
                    repStatus = WorkshopPreflightClientStatus.WaitingUserConfirm;
                }
                else if (_clientPhase == ClientPreflightPhase.Downloading
                    && (now - _clientLastHostReportTicks >= ClientDownloadProgressReportMs || now < _clientLastHostReportTicks))
                {
                    _clientLastHostReportTicks = now;
                    shouldSendReport = true;
                    repStatus = WorkshopPreflightClientStatus.Downloading;
                }

                token = _clientPreflightToken;
                repDl = (long)_clientDownloadedBytes;
                repTot = (long)(_clientTotalDownloadBytes > 0UL ? _clientTotalDownloadBytes : (ulong)Math.Max(0L, _clientPreflightTotalAssetBytes));
            }

            if (shouldSendReport)
                SendClientPreflightStatus(token, repStatus, repDl, repTot, string.Empty);
        }

        private static void SendClientPreflightStatusLocked()
        {
            WorkshopPreflightClientStatus st;
            switch (_clientPhase)
            {
                case ClientPreflightPhase.Subscribing: st = WorkshopPreflightClientStatus.Subscribing; break;
                case ClientPreflightPhase.Downloading: st = WorkshopPreflightClientStatus.Downloading; break;
                case ClientPreflightPhase.Installed: st = WorkshopPreflightClientStatus.ReadyLocalInstalled; break;
                default: st = WorkshopPreflightClientStatus.WaitingUserConfirm; break;
            }
            int token = _clientPreflightToken;
            long dl = (long)_clientDownloadedBytes;
            long tot = (long)(_clientTotalDownloadBytes > 0UL ? _clientTotalDownloadBytes : (ulong)Math.Max(0L, _clientPreflightTotalAssetBytes));
            SendClientPreflightStatus(token, st, dl, tot, string.Empty);
        }

        private static void SendClientPreflightStatus(int token, WorkshopPreflightClientStatus status, long dlBytes, long totalBytes, string detail)
        {
            var transport = CoopSessionManager.Transport;
            if (transport == null || transport.IsHost) return;
            try
            {
                transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.CustomLevelAssetPreflight, w =>
                {
                    w.Write(PreflightOp_ClientStatus);
                    w.Write(token);
                    w.Write((byte)status);
                    w.Write(dlBytes);
                    w.Write(totalBytes);
                    w.Write(detail ?? string.Empty);
                });
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[CustomAssetSync] SendClientPreflightStatus failed: {ex.Message}");
            }
        }

        // ====================================================================
        // UI State Snapshots (Host Overlay + Client Dialog & Lobby Banner)
        // ====================================================================

        public static bool TryGetClientPromptSnapshot(out ClientWorkshopPromptSnapshot snap)
        {
            snap = default;
            lock (_sync)
            {
                if (!_clientPreflightActive) return false;
                ulong denom = _clientTotalDownloadBytes > 0UL
                    ? _clientTotalDownloadBytes
                    : (ulong)Math.Max(1L, _clientPreflightTotalAssetBytes);
                float p01 = _clientPhase == ClientPreflightPhase.Installed
                    ? 1f
                    : (_clientDownloadedBytes > 0UL ? (float)Math.Max(0.0, Math.Min(0.99, (double)_clientDownloadedBytes / denom)) : 0f);
                snap = new ClientWorkshopPromptSnapshot
                {
                    PreflightToken = _clientPreflightToken,
                    SteamId = _clientPreflightSteamId,
                    Title = _clientPreflightTitle,
                    TotalAssetBytes = _clientPreflightTotalAssetBytes,
                    AssetFileCount = _clientPreflightFileCount,
                    HasAudioAssets = _clientPreflightHasAudio,
                    StatusText = _clientStatusMessage,
                    Progress01 = p01,
                    IsBusy = _clientPhase == ClientPreflightPhase.Subscribing || _clientPhase == ClientPreflightPhase.Downloading,
                    IsErrorOrStalled = _clientPhase == ClientPreflightPhase.Error || _clientPhase == ClientPreflightPhase.Stalled,
                    IsCompleted = _clientPhase == ClientPreflightPhase.Installed
                };
                return true;
            }
        }

        public static bool TryGetProgressUiState(out SnapshotProgressUiState state)
        {
            state = default;
            var transport = CoopSessionManager.Transport;
            if (transport == null || !CoopSessionManager.IsSessionActive)
                return false;

            if (transport.IsHost)
            {
                lock (_sync)
                {
                    if (!_hostPreflightBlocking || _hostPeerPreflight.Count == 0)
                        return false;

                    var peers = CoopSessionManager.GetEffectivePeers();
                    var parts = new List<string>(2);
                    double sumFrac = 0.0;
                    int count = 0;

                    for (int i = 0; i < peers.Count; i++)
                    {
                        var p = peers[i];
                        if (p == null || p.PlayerId <= 1) continue;
                        if (!_hostPeerPreflight.TryGetValue(p.PlayerId, out var st)) continue;

                        count++;
                        byte slot = p.EffectiveFactionSlot;
                        string shortName = p.PlayerName ?? $"P{slot}";
                        int hashIdx = shortName.IndexOf('#');
                        if (hashIdx > 0) shortName = shortName.Substring(0, hashIdx);
                        if (shortName.Length > 10) shortName = shortName.Substring(0, 10);

                        if (IsTerminalPreflightStatus(st.Status))
                        {
                            sumFrac += 1.0;
                            parts.Add(Loc.F("ws.host_peer_ready", slot, shortName));
                        }
                        else if (st.Status == WorkshopPreflightClientStatus.Downloading)
                        {
                            long tot = st.TotalBytes > 0L ? st.TotalBytes : Math.Max(1L, _hostPreflightTotalBytes);
                            double frac = Math.Max(0.0, Math.Min(0.99, (double)st.DownloadedBytes / tot));
                            sumFrac += frac;
                            parts.Add(Loc.F("ws.host_peer_dl", slot, shortName, (int)(frac * 100.0), st.DownloadedBytes / (1024.0 * 1024.0), tot / (1024.0 * 1024.0)));
                        }
                        else if (st.Status == WorkshopPreflightClientStatus.Subscribing)
                        {
                            sumFrac += 0.05;
                            parts.Add(Loc.F("ws.host_peer_subscribing", slot, shortName));
                        }
                        else if (st.Status == WorkshopPreflightClientStatus.WaitingUserConfirm)
                        {
                            parts.Add(Loc.F("ws.host_peer_confirm", slot, shortName));
                        }
                        else
                        {
                            parts.Add(Loc.F("ws.host_peer_query", slot, shortName));
                        }
                    }

                    if (count == 0) return false;
                    state.Active = true;
                    state.Progress01 = (float)Math.Max(0.0, Math.Min(1.0, sumFrac / count));
                    state.Title = Loc.F("ws.host_title", !string.IsNullOrWhiteSpace(_hostPreflightTitle) ? _hostPreflightTitle : $"#{_hostPreflightSteamId}");
                    state.Detail = string.Join("   |   ", parts);
                    return true;
                }
            }

            // Client waiting-room banner state during Workshop subscription/download
            if (TryGetClientPromptSnapshot(out var cSnap))
            {
                state.Active = true;
                state.Progress01 = cSnap.Progress01;
                string title = !string.IsNullOrWhiteSpace(cSnap.Title) ? cSnap.Title : $"#{cSnap.SteamId}";
                if (cSnap.IsBusy && cSnap.Progress01 > 0.001f)
                {
                    long denom = Math.Max(1L, cSnap.TotalAssetBytes);
                    state.Title = Loc.F("ws.client_banner_dl", title, (int)(cSnap.Progress01 * 100f), (cSnap.Progress01 * denom) / (1024.0 * 1024.0), denom / (1024.0 * 1024.0));
                }
                else if (cSnap.IsBusy)
                {
                    state.Title = Loc.F("ws.client_banner_sub", title);
                }
                else
                {
                    state.Title = Loc.F("ws.client_banner_wait", title, cSnap.TotalAssetBytes / (1024.0 * 1024.0));
                }
                state.Detail = cSnap.StatusText;
                return true;
            }

            return false;
        }

        // ====================================================================
        // Hot-Resolution of Client ContentPath (No Game Restart Needed!)
        // ====================================================================

        public static string ResolveClientFallbackContentPath(object fileInfoInstance)
        {
            if (fileInfoInstance == null) return null;

            GameBridge.ReadCustomLevelFileInfo(fileInfoInstance, out _, out string folderName, out ulong steamId, out _, readContentPath: false);

            string workshopDir;
            ulong workshopSid;
            string cachedDir;
            ulong cachedSid;
            string cachedFolder;
            lock (_sync)
            {
                workshopDir = _clientActiveWorkshopDir;
                workshopSid = _clientActiveWorkshopSteamId;
                cachedDir = _clientActiveCacheDir;
                cachedSid = _clientActiveSteamId;
                cachedFolder = _clientActiveFolderName;
            }

            // 1. Hot-installed Steam Workshop directory (downloaded during this session without restarting game)
            if (steamId != 0UL && workshopSid == steamId && !string.IsNullOrEmpty(workshopDir) && Directory.Exists(workshopDir))
                return workshopDir;

            // 2. Live SteamUGC install-dir lookup (covers newly subscribed items even if TAB's startup cache missed them)
            if (steamId != 0UL && TryResolveLocalWorkshopInstallDir(steamId, out string liveDir, out _))
            {
                lock (_sync)
                {
                    _clientActiveWorkshopDir = liveDir;
                    _clientActiveWorkshopSteamId = steamId;
                }
                return liveDir;
            }

            // 3. P2P chunked fallback cache directory
            if (!string.IsNullOrEmpty(cachedDir) && Directory.Exists(cachedDir))
            {
                if ((cachedSid != 0UL && steamId == cachedSid)
                    || (!string.IsNullOrEmpty(cachedFolder) && string.Equals(cachedFolder, folderName, StringComparison.OrdinalIgnoreCase))
                    || (steamId == 0UL && string.IsNullOrEmpty(folderName)))
                {
                    return cachedDir;
                }
            }
            return null;
        }

        /// <summary>
        /// Checks whether a Steam Workshop item is locally installed via SteamUGC (authoritative
        /// when Steam is running) or standard Steam workshop folder fallback when offline/testing.
        /// </summary>
        public static bool TryResolveLocalWorkshopInstallDir(ulong steamId, out string installDir, out bool needsUpdate)
        {
            installDir = null;
            needsUpdate = false;
            if (steamId == 0UL) return false;

            if (IsSteamRunningSafe())
            {
                try
                {
                    var itemId = new PublishedFileId_t(steamId);
                    EItemState state = (EItemState)SteamUGC.GetItemState(itemId);
                    bool installed = (state & EItemState.k_EItemStateInstalled) != 0;
                    bool downloading = (state & (EItemState.k_EItemStateDownloading | EItemState.k_EItemStateDownloadPending)) != 0;
                    needsUpdate = (state & EItemState.k_EItemStateNeedsUpdate) != 0;

                    if (installed && !downloading
                        && SteamUGC.GetItemInstallInfo(itemId, out _, out string folder, 1024, out _)
                        && !string.IsNullOrWhiteSpace(folder)
                        && Directory.Exists(folder)
                        && DirectoryHasAnyFile(folder))
                    {
                        installDir = folder;
                        return true;
                    }
                    return false;
                }
                catch { }
            }

            // Offline/headless fallback: probe steamapps\workshop\content\644930\<steamId> relative to game install
            try
            {
                string asmDir = Path.GetDirectoryName(typeof(CustomLevelAssetSync).Assembly.Location);
                if (!string.IsNullOrEmpty(asmDir))
                {
                    var dir = new DirectoryInfo(asmDir);
                    for (int up = 0; up < 4 && dir != null; up++, dir = dir.Parent)
                    {
                        string candidate = Path.Combine(dir.FullName, "workshop", "content", TabSteamAppId.ToString(), steamId.ToString());
                        if (Directory.Exists(candidate) && DirectoryHasAnyFile(candidate))
                        {
                            installDir = candidate;
                            needsUpdate = false;
                            return true;
                        }
                    }
                }
            }
            catch { }

            return false;
        }

        private static bool DirectoryHasAnyFile(string dir)
        {
            try
            {
                using (var en = Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly).GetEnumerator())
                    return en.MoveNext();
            }
            catch { return false; }
        }

        private static bool IsSteamRunningSafe()
        {
            try { return SteamAPI.IsSteamRunning(); }
            catch { return false; }
        }

        private static bool IsSteamLoggedOnSafe()
        {
            try { return SteamAPI.IsSteamRunning() && SteamUser.BLoggedOn(); }
            catch { return false; }
        }

        private static void DisposeSteamCallbacks()
        {
            try { _steamSubscribeCallResult?.Dispose(); } catch { }
            _steamSubscribeCallResult = null;
            try { _steamDownloadCallback?.Dispose(); } catch { }
            _steamDownloadCallback = null;
        }

        // ====================================================================
        // Expanded Fallback Bundle Builder (Scans All Script Containers)
        // ====================================================================

        private static byte[] BuildBundlePayload(ulong steamId, string folderName, string contentPath)
        {
            var imageRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var soundRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool hasStringsCsv = File.Exists(Path.Combine(contentPath, "Strings.csv"));

            object ext = GameBridge.GetCurrentLevelExtension();
            TryAddReferencedFile(contentPath, GameBridge.GetExtensionImageFile(ext), imageRefs);

            CollectScriptAssets(contentPath, GameBridge.GetExtensionScript(ext, "Start"), imageRefs, soundRefs);
            CollectScriptAssets(contentPath, GameBridge.GetExtensionScript(ext, "Won"), imageRefs, soundRefs);
            CollectScriptAssets(contentPath, GameBridge.GetExtensionScript(ext, "Lost"), imageRefs, soundRefs);
            CollectScriptAssets(contentPath, GameBridge.GetExtensionCustomCommandScript(ext), imageRefs, soundRefs);

            IList events = GameBridge.GetCurrentLevelStateEvents() ?? GameBridge.GetExtensionLevelEvents(ext);
            if (events != null)
            {
                for (int i = 0; i < events.Count; i++)
                {
                    object ev = events[i];
                    if (ev == null) continue;
                    object s1 = ev.GetType().GetProperty("Script")?.GetValue(ev, null);
                    object s2 = ev.GetType().GetProperty("ScriptOnFinished")?.GetValue(ev, null);
                    CollectScriptAssets(contentPath, s1, imageRefs, soundRefs);
                    CollectScriptAssets(contentPath, s2, imageRefs, soundRefs);
                }
            }

            // Also scan entity-attached scripts (CNeutralJoinable.ScriptOnJoin & CScriptOnEnter.Configuration.Script)
            foreach (object entScript in GameBridge.EnumerateLevelEntityCustomScripts())
            {
                CollectScriptAssets(contentPath, entScript, imageRefs, soundRefs);
            }

            if (!hasStringsCsv && imageRefs.Count == 0 && soundRefs.Count == 0)
                return null;

            // Prioritize Strings.csv -> smallest portraits first -> small SFX (avoid multi-MB BGM in P2P fallback)
            var orderedCandidates = new List<(string Rel, long Size, int Priority)>();
            if (hasStringsCsv)
            {
                long sz = SafeFileLength(Path.Combine(contentPath, "Strings.csv"));
                if (sz > 0 && sz <= MaxSingleFileBytes)
                    orderedCandidates.Add(("Strings.csv", sz, 0));
            }

            foreach (string rel in imageRefs)
            {
                long sz = SafeFileLength(Path.Combine(contentPath, rel));
                if (sz > 0 && sz <= MaxSingleFileBytes)
                    orderedCandidates.Add((rel, sz, 1));
                else if (sz > MaxSingleFileBytes)
                    ModLogger.Info($"[CustomAssetSync] Skipping oversized fallback image '{rel}' ({sz:N0}B > {MaxSingleFileBytes:N0}B).");
            }

            long totalAudioBudgetCap = MaxSmallFallbackSoundBytes;
            if (steamId == 0UL || _hostPreflightTotalBytes <= MaxSmallPackDirectAudioBytes)
                totalAudioBudgetCap = MaxSingleFileBytes;

            foreach (string rel in soundRefs)
            {
                if (imageRefs.Contains(rel)) continue;
                long sz = SafeFileLength(Path.Combine(contentPath, rel));
                if (sz > 0 && sz <= totalAudioBudgetCap)
                    orderedCandidates.Add((rel, sz, 2));
            }

            orderedCandidates.Sort((a, b) =>
            {
                int cmp = a.Priority.CompareTo(b.Priority);
                if (cmp != 0) return cmp;
                cmp = a.Size.CompareTo(b.Size);
                return cmp != 0 ? cmp : string.Compare(a.Rel, b.Rel, StringComparison.OrdinalIgnoreCase);
            });

            var entries = new List<AssetBundleEntry>();
            long totalBytes = 0;
            for (int i = 0; i < orderedCandidates.Count && entries.Count < MaxFallbackFileCount; i++)
            {
                var item = orderedCandidates[i];
                if (totalBytes + item.Size > MaxTotalBundleBytes)
                {
                    ModLogger.Info($"[CustomAssetSync] Reached fallback bundle cap ({MaxTotalBundleBytes:N0}B); skipping '{item.Rel}'.");
                    continue;
                }
                try
                {
                    byte[] bytes = File.ReadAllBytes(Path.Combine(contentPath, item.Rel));
                    entries.Add(new AssetBundleEntry { Rel = item.Rel, Bytes = bytes });
                    totalBytes += bytes.Length;
                }
                catch { }
            }

            return SerializeBundleEntries(steamId, folderName, entries);
        }

        private static long SafeFileLength(string path)
        {
            try
            {
                if (!File.Exists(path)) return 0L;
                return new FileInfo(path).Length;
            }
            catch { return 0L; }
        }

        private static void CollectScriptAssets(string contentPath, object scriptObj, HashSet<string> imageRefs, HashSet<string> soundRefs)
        {
            if (scriptObj == null) return;
            foreach (object act in GameBridge.GetScriptAllActions(scriptObj))
            {
                GameBridge.ReadActionWindowMessage(act, out object winMsg, out _);
                if (winMsg != null)
                {
                    TryAddReferencedFile(contentPath, GameBridge.GetWindowMessageImageFile(winMsg), imageRefs);
                    TryAddReferencedFile(contentPath, GameBridge.GetWindowMessageSoundFile(winMsg), soundRefs);
                }

                string playSoundFile = GameBridge.GetPlaySoundActionCustomFile(act);
                if (!string.IsNullOrWhiteSpace(playSoundFile))
                    TryAddReferencedFile(contentPath, playSoundFile, soundRefs);
            }
        }

        private static void TryAddReferencedFile(string contentPath, string rawRef, HashSet<string> relFiles)
        {
            if (string.IsNullOrWhiteSpace(rawRef)) return;
            if (ulong.TryParse(rawRef.Trim(), out _)) return; // Built-in gallery ID
            string rel = SanitizeRelativeFileName(rawRef);
            if (string.IsNullOrEmpty(rel)) return;
            if (File.Exists(Path.Combine(contentPath, rel)))
                relFiles.Add(rel);
        }

        private static string SanitizeRelativeFileName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string clean = raw.Trim().Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(clean)) return string.Empty;
            if (clean.Contains("..")) return string.Empty;
            return clean.TrimStart(Path.DirectorySeparatorChar);
        }

        private static string ComputeSafeFolderKey(ulong steamId, string folderName)
        {
            string raw = $"{steamId}_{folderName ?? "custom"}";
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(raw));
                var sb = new StringBuilder(16);
                for (int i = 0; i < 8; i++)
                    sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }
    }
}
