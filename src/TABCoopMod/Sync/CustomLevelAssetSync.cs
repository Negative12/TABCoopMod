using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using TABCoopMod.Core;
using TABCoopMod.Networking;

namespace TABCoopMod.Sync
{
    /// <summary>
    /// Synchronizes small custom-level assets (Strings.csv, header images, custom sound files)
    /// from Host to unsubscribed / missing-asset Clients when entering a Workshop or Custom Level.
    /// Clients fall back to the cached asset directory via ZXFileInfo.get_ContentPath Postfix
    /// when their local ContentPath is null.
    /// </summary>
    public static class CustomLevelAssetSync
    {
        private const int MaxSingleFileBytes = 2 * 1024 * 1024;   // 2 MB per file
        private const int MaxTotalBundleBytes = 6 * 1024 * 1024;  // 6 MB total

        private static readonly object _sync = new object();
        private static string _lastBroadcastBundleKey;
        private static byte[] _cachedHostPayload;
        private static readonly HashSet<byte> _sentToPeers = new HashSet<byte>();

        // Client-side resolved cache directory indexed by (steamId, folderName)
        private static string _clientActiveCacheDir;
        private static ulong _clientActiveSteamId;
        private static string _clientActiveFolderName;

        public static void Reset()
        {
            lock (_sync)
            {
                _lastBroadcastBundleKey = null;
                _cachedHostPayload = null;
                _sentToPeers.Clear();
                _clientActiveCacheDir = null;
                _clientActiveSteamId = 0UL;
                _clientActiveFolderName = null;
            }
            GameBridge.InvalidateCustomLevelStringsCache();
        }

        /// <summary>
        /// Called by Host before broadcasting a snapshot. Sends Strings.csv and small script-referenced
        /// assets to peers that have not yet received this custom level's bundle.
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

            string bundleKey = $"{steamId}|{folderName}|{contentPath}";
            byte[] payload;
            lock (_sync)
            {
                if (!string.Equals(_lastBroadcastBundleKey, bundleKey, StringComparison.Ordinal))
                {
                    _lastBroadcastBundleKey = bundleKey;
                    _cachedHostPayload = BuildBundlePayload(steamId, folderName ?? string.Empty, contentPath);
                    _sentToPeers.Clear();
                }
                payload = _cachedHostPayload;
            }

            if (payload == null || payload.Length == 0)
                return;

            var peers = transport.ConnectedPeers;
            if (peers == null) return;

            for (int i = 0; i < peers.Count; i++)
            {
                byte pid = peers[i].PlayerId;
                if (pid <= 1) continue;

                bool alreadySent;
                lock (_sync) alreadySent = _sentToPeers.Contains(pid);
                if (alreadySent) continue;

                transport.SendToPeer(pid, SendChannel.ReliableOrdered, PacketType.CustomLevelAssetBundle, w => w.Write(payload));
                lock (_sync) _sentToPeers.Add(pid);
                ModLogger.Info($"[CustomAssetSync] Sent CustomLevelAssetBundle ({payload.Length:N0} bytes, title='{title ?? folderName}') to Peer P{pid}.");
            }
        }

        internal static void HandleAssetBundlePacket(byte senderId, BinaryReader r)
        {
            if (CoopSessionManager.Transport != null && CoopSessionManager.Transport.IsHost)
                return;

            try
            {
                ulong steamId = r.ReadUInt64();
                string folderName = r.ReadString() ?? string.Empty;
                int fileCount = r.ReadInt32();
                if (fileCount < 0 || fileCount > 64)
                {
                    ModLogger.Warn($"[CustomAssetSync] Rejected bundle with invalid fileCount={fileCount}.");
                    return;
                }

                if (fileCount == 0)
                    return;

                string safeKey = ComputeSafeFolderKey(steamId, folderName);
                string targetDir = Path.Combine(Path.GetTempPath(), "TABCoopMod_CustomAssets", safeKey);
                Directory.CreateDirectory(targetDir);

                long totalWritten = 0;
                for (int i = 0; i < fileCount; i++)
                {
                    string relName = SanitizeRelativeFileName(r.ReadString());
                    int len = r.ReadInt32();
                    if (len < 0 || len > MaxSingleFileBytes)
                    {
                        ModLogger.Warn($"[CustomAssetSync] Skipped oversized or invalid asset entry '{relName}' (len={len}).");
                        return;
                    }
                    byte[] data = r.ReadBytes(len);
                    totalWritten += data.Length;
                    if (totalWritten > MaxTotalBundleBytes + 1024)
                    {
                        ModLogger.Warn("[CustomAssetSync] Bundle exceeded size budget; aborting write.");
                        return;
                    }

                    if (!string.IsNullOrEmpty(relName))
                    {
                        string destPath = Path.Combine(targetDir, relName);
                        string destParent = Path.GetDirectoryName(destPath);
                        if (!string.IsNullOrEmpty(destParent))
                            Directory.CreateDirectory(destParent);
                        File.WriteAllBytes(destPath, data);
                    }
                }

                lock (_sync)
                {
                    _clientActiveCacheDir = targetDir;
                    _clientActiveSteamId = steamId;
                    _clientActiveFolderName = folderName;
                }
                GameBridge.InvalidateCustomLevelStringsCache();
                ModLogger.Info($"[CustomAssetSync] Cached {fileCount} custom level asset(s) ({totalWritten:N0} bytes) to '{targetDir}'.");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[CustomAssetSync] Failed to handle asset bundle from Peer {senderId}: {ex.Message}");
            }
        }

        public static string ResolveClientFallbackContentPath(object fileInfoInstance)
        {
            if (fileInfoInstance == null) return null;
            string cachedDir;
            ulong cachedSid;
            string cachedFolder;
            lock (_sync)
            {
                cachedDir = _clientActiveCacheDir;
                cachedSid = _clientActiveSteamId;
                cachedFolder = _clientActiveFolderName;
            }
            if (string.IsNullOrEmpty(cachedDir) || !Directory.Exists(cachedDir))
                return null;

            GameBridge.ReadCustomLevelFileInfo(fileInfoInstance, out _, out string folderName, out ulong steamId, out _, readContentPath: false);
            if ((cachedSid != 0UL && steamId == cachedSid)
                || (!string.IsNullOrEmpty(cachedFolder) && string.Equals(cachedFolder, folderName, StringComparison.OrdinalIgnoreCase))
                || (steamId == 0UL && string.IsNullOrEmpty(folderName)))
            {
                return cachedDir;
            }
            return null;
        }

        private static byte[] BuildBundlePayload(ulong steamId, string folderName, string contentPath)
        {
            var relFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Always include Strings.csv when present
            if (File.Exists(Path.Combine(contentPath, "Strings.csv")))
                relFiles.Add("Strings.csv");

            // Collect image/sound filenames referenced in ZXLevelExtension and script ZXWindowMessages
            object ext = GameBridge.GetCurrentLevelExtension();
            TryAddReferencedFile(contentPath, GameBridge.GetExtensionImageFile(ext), relFiles);

            CollectScriptAssets(contentPath, GameBridge.GetExtensionScript(ext, "Start"), relFiles);
            CollectScriptAssets(contentPath, GameBridge.GetExtensionScript(ext, "Won"), relFiles);
            CollectScriptAssets(contentPath, GameBridge.GetExtensionScript(ext, "Lost"), relFiles);

            IList events = GameBridge.GetCurrentLevelStateEvents() ?? GameBridge.GetExtensionLevelEvents(ext);
            if (events != null)
            {
                for (int i = 0; i < events.Count; i++)
                {
                    object ev = events[i];
                    if (ev == null) continue;
                    object s1 = ev.GetType().GetProperty("Script")?.GetValue(ev, null);
                    object s2 = ev.GetType().GetProperty("ScriptOnFinished")?.GetValue(ev, null);
                    CollectScriptAssets(contentPath, s1, relFiles);
                    CollectScriptAssets(contentPath, s2, relFiles);
                }
            }

            if (relFiles.Count == 0)
                return null;

            var entries = new List<(string Rel, byte[] Bytes)>();
            long totalBytes = 0;
            foreach (string rel in relFiles)
            {
                string fullPath = Path.Combine(contentPath, rel);
                if (!File.Exists(fullPath)) continue;
                try
                {
                    var fi = new FileInfo(fullPath);
                    if (fi.Length <= 0 || fi.Length > MaxSingleFileBytes)
                    {
                        ModLogger.Info($"[CustomAssetSync] Skipping '{rel}' (size={fi.Length:N0}B exceeds {MaxSingleFileBytes:N0}B cap).");
                        continue;
                    }
                    if (totalBytes + fi.Length > MaxTotalBundleBytes)
                    {
                        ModLogger.Info($"[CustomAssetSync] Reached bundle cap ({MaxTotalBundleBytes:N0}B); skipping '{rel}'.");
                        continue;
                    }
                    byte[] bytes = File.ReadAllBytes(fullPath);
                    entries.Add((rel, bytes));
                    totalBytes += bytes.Length;
                }
                catch { }
            }

            if (entries.Count == 0)
                return null;

            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms, Encoding.UTF8))
            {
                w.Write(steamId);
                w.Write(folderName);
                w.Write(entries.Count);
                for (int i = 0; i < entries.Count; i++)
                {
                    w.Write(entries[i].Rel);
                    w.Write(entries[i].Bytes.Length);
                    w.Write(entries[i].Bytes);
                }
                w.Flush();
                return ms.ToArray();
            }
        }

        private static void CollectScriptAssets(string contentPath, object scriptObj, HashSet<string> relFiles)
        {
            if (scriptObj == null) return;
            foreach (object act in GameBridge.GetScriptAllActions(scriptObj))
            {
                GameBridge.ReadActionWindowMessage(act, out object winMsg, out _);
                if (winMsg != null)
                {
                    TryAddReferencedFile(contentPath, GameBridge.GetWindowMessageImageFile(winMsg), relFiles);
                    TryAddReferencedFile(contentPath, GameBridge.GetWindowMessageSoundFile(winMsg), relFiles);
                }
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
