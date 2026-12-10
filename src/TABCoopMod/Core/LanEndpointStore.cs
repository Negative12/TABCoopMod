using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;

namespace TABCoopMod.Core
{
    /// <summary>
    /// Persistent store for manually entered LAN / frp endpoints and host listen port.
    /// Stored under Documents\My Games\They Are Billions\TABCoopMod_LAN.txt so it survives
    /// restarts without registry edits, while supporting multi-endpoint auto-probe history.
    /// </summary>
    public static class LanEndpointStore
    {
        public const int DefaultLanPort = 27099;
        public const int MaxHistoryCount = 8;

        private static readonly object _sync = new object();
        private static bool _loaded;
        private static string _overrideFilePath;
        private static string _lastJoinAddress = string.Empty;
        private static int _lastHostPort;
        private static readonly List<string> _savedJoinAddresses = new List<string>();

        public static string LastJoinAddress
        {
            get
            {
                lock (_sync)
                {
                    EnsureLoadedLocked();
                    return _lastJoinAddress;
                }
            }
        }

        public static int LastHostPort
        {
            get
            {
                lock (_sync)
                {
                    EnsureLoadedLocked();
                    return _lastHostPort;
                }
            }
        }

        public static IReadOnlyList<string> SavedJoinAddresses
        {
            get
            {
                lock (_sync)
                {
                    EnsureLoadedLocked();
                    return _savedJoinAddresses.ToArray();
                }
            }
        }

        internal static void SetTestFilePath(string path)
        {
            lock (_sync)
            {
                _overrideFilePath = string.IsNullOrWhiteSpace(path) ? null : path;
                _loaded = false;
                _lastJoinAddress = string.Empty;
                _lastHostPort = 0;
                _savedJoinAddresses.Clear();
            }
        }

        public static void EnsureLoaded()
        {
            lock (_sync)
            {
                EnsureLoadedLocked();
            }
        }

        private static void EnsureLoadedLocked()
        {
            if (_loaded) return;
            _loaded = true;

            try
            {
                string path = GetFilePathLocked();
                if (!File.Exists(path)) return;

                var history = new List<string>();
                foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
                {
                    string line = (raw ?? string.Empty).Trim();
                    if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                        continue;

                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;

                    string key = line.Substring(0, eq).Trim();
                    string value = line.Substring(eq + 1).Trim();
                    if (key.Equals("last_join", StringComparison.OrdinalIgnoreCase))
                    {
                        _lastJoinAddress = value;
                        AddToHistoryUnique(history, value, appendAtEnd: true);
                    }
                    else if (key.Equals("saved_join", StringComparison.OrdinalIgnoreCase))
                    {
                        AddToHistoryUnique(history, value, appendAtEnd: true);
                    }
                    else if (key.Equals("last_host_port", StringComparison.OrdinalIgnoreCase))
                    {
                        if (int.TryParse(value, out int port) && port > 0 && port <= 65535)
                            _lastHostPort = port;
                    }
                }

                _savedJoinAddresses.Clear();
                int count = Math.Min(MaxHistoryCount, history.Count);
                for (int i = 0; i < count; i++)
                    _savedJoinAddresses.Add(history[i]);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LanEndpointStore] Load failed: {ex.Message}");
            }
        }

        public static void SaveLastJoin(string address)
        {
            lock (_sync)
            {
                EnsureLoadedLocked();
                string raw = (address ?? string.Empty).Trim();
                if (raw.Length == 0) return;

                string display = TryParseEndpoint(raw, out _, out _, out string normalized)
                    ? normalized
                    : raw;

                bool lastChanged = !string.Equals(_lastJoinAddress, display, StringComparison.Ordinal);
                _lastJoinAddress = display;

                bool historyChanged = AddToHistoryUnique(_savedJoinAddresses, display, appendAtEnd: false);
                if (lastChanged || historyChanged)
                    SaveLocked();
            }
        }

        public static bool RemoveSavedJoin(string address)
        {
            lock (_sync)
            {
                EnsureLoadedLocked();
                string target = NormalizeForComparison(address);
                if (target.Length == 0) return false;

                bool changed = false;
                for (int i = _savedJoinAddresses.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(NormalizeForComparison(_savedJoinAddresses[i]), target, StringComparison.OrdinalIgnoreCase))
                    {
                        _savedJoinAddresses.RemoveAt(i);
                        changed = true;
                    }
                }

                if (string.Equals(NormalizeForComparison(_lastJoinAddress), target, StringComparison.OrdinalIgnoreCase))
                {
                    _lastJoinAddress = _savedJoinAddresses.Count > 0 ? _savedJoinAddresses[0] : string.Empty;
                    changed = true;
                }

                if (changed)
                    SaveLocked();
                return changed;
            }
        }

        public static void ClearSavedJoins()
        {
            lock (_sync)
            {
                EnsureLoadedLocked();
                if (_savedJoinAddresses.Count == 0 && string.IsNullOrEmpty(_lastJoinAddress))
                    return;

                _savedJoinAddresses.Clear();
                _lastJoinAddress = string.Empty;
                SaveLocked();
            }
        }

        public static void SaveLastHostPort(int port)
        {
            lock (_sync)
            {
                EnsureLoadedLocked();
                if (port <= 0 || port > 65535 || _lastHostPort == port)
                    return;
                _lastHostPort = port;
                SaveLocked();
            }
        }

        public static bool TryParseEndpoint(string raw, out string host, out int port, out string normalized)
        {
            host = string.Empty;
            port = DefaultLanPort;
            normalized = string.Empty;

            if (string.IsNullOrWhiteSpace(raw)) return false;
            string s = raw.Trim();
            if (s.Length > 128) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (char.IsWhiteSpace(ch) || char.IsControl(ch) || ch == '/' || ch == '\\' || ch == '?' || ch == '@')
                    return false;
            }

            if (s.StartsWith("[", StringComparison.Ordinal))
            {
                int close = s.IndexOf(']');
                if (close <= 1) return false;
                string inner = s.Substring(1, close - 1).Trim();
                if (!IPAddress.TryParse(inner, out IPAddress ip6) || ip6.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
                    return false;

                if (close + 1 < s.Length)
                {
                    if (s[close + 1] != ':') return false;
                    if (!int.TryParse(s.Substring(close + 2), out port) || port <= 0 || port > 65535)
                        return false;
                }
                host = ip6.ToString();
                normalized = $"[{host}]:{port}";
                return true;
            }

            int firstColon = s.IndexOf(':');
            int lastColon = s.LastIndexOf(':');
            if (firstColon >= 0)
            {
                if (firstColon == lastColon)
                {
                    string h = s.Substring(0, lastColon).Trim();
                    string pStr = s.Substring(lastColon + 1).Trim();
                    if (h.Length == 0 || !int.TryParse(pStr, out port) || port <= 0 || port > 65535)
                        return false;
                    host = h;
                }
                else
                {
                    // Bare IPv6 address without brackets or explicit port
                    if (!IPAddress.TryParse(s, out IPAddress bareIp6) || bareIp6.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
                        return false;
                    host = bareIp6.ToString();
                    normalized = $"[{host}]:{port}";
                    return true;
                }
            }
            else
            {
                host = s;
            }

            if (!IsValidHostToken(host))
            {
                host = string.Empty;
                return false;
            }

            normalized = $"{host}:{port}";
            return true;
        }

        internal static bool IsDefaultLoopbackEndpoint(string host, int port)
        {
            if (port != DefaultLanPort || string.IsNullOrWhiteSpace(host)) return false;
            string h = host.Trim();
            return string.Equals(h, "127.0.0.1", StringComparison.Ordinal)
                || string.Equals(h, "localhost", StringComparison.OrdinalIgnoreCase)
                || string.Equals(h, "::1", StringComparison.Ordinal);
        }

        private static bool IsValidHostToken(string host)
        {
            if (string.IsNullOrWhiteSpace(host) || host.Length > 100) return false;
            if (IPAddress.TryParse(host, out _)) return true;
            if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;

            // Hostname / frp domain must contain a dot (or valid DNS labels) and no leading/trailing dot.
            if (!host.Contains(".")) return false;
            if (host.StartsWith(".", StringComparison.Ordinal) || host.EndsWith(".", StringComparison.Ordinal))
                return false;

            string[] labels = host.Split('.');
            for (int i = 0; i < labels.Length; i++)
            {
                string label = labels[i];
                if (label.Length == 0 || label.Length > 63) return false;
                if (label[0] == '-' || label[label.Length - 1] == '-') return false;
                for (int j = 0; j < label.Length; j++)
                {
                    char c = label[j];
                    bool ok = (c >= 'a' && c <= 'z')
                        || (c >= 'A' && c <= 'Z')
                        || (c >= '0' && c <= '9')
                        || c == '-' || c == '_';
                    if (!ok) return false;
                }
            }
            return true;
        }

        private static string NormalizeForComparison(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            return TryParseEndpoint(raw, out _, out _, out string normalized)
                ? normalized
                : raw.Trim();
        }

        private static bool AddToHistoryUnique(List<string> list, string raw, bool appendAtEnd)
        {
            if (string.IsNullOrWhiteSpace(raw)) return false;
            if (!TryParseEndpoint(raw, out string host, out int port, out string normalized))
                return false;
            if (IsDefaultLoopbackEndpoint(host, port))
                return false;

            int existingIdx = -1;
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(NormalizeForComparison(list[i]), normalized, StringComparison.OrdinalIgnoreCase))
                {
                    existingIdx = i;
                    break;
                }
            }

            if (appendAtEnd)
            {
                if (existingIdx >= 0 || list.Count >= MaxHistoryCount)
                    return false;
                list.Add(normalized);
                return true;
            }

            if (existingIdx == 0 && string.Equals(list[0], normalized, StringComparison.Ordinal))
                return false;

            if (existingIdx >= 0)
                list.RemoveAt(existingIdx);

            list.Insert(0, normalized);
            while (list.Count > MaxHistoryCount)
                list.RemoveAt(list.Count - 1);
            return true;
        }

        private static void SaveLocked()
        {
            try
            {
                string path = GetFilePathLocked();
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                var sb = new StringBuilder();
                sb.AppendLine("# TABCoopMod LAN / frp endpoint cache");
                sb.AppendLine("last_join=" + (_lastJoinAddress ?? string.Empty));
                sb.AppendLine("last_host_port=" + (_lastHostPort > 0 ? _lastHostPort.ToString() : string.Empty));
                for (int i = 0; i < _savedJoinAddresses.Count; i++)
                    sb.AppendLine("saved_join=" + _savedJoinAddresses[i]);
                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LanEndpointStore] Save failed: {ex.Message}");
            }
        }

        private static string GetFilePathLocked()
        {
            if (!string.IsNullOrEmpty(_overrideFilePath))
                return _overrideFilePath;

            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "My Games",
                "They Are Billions",
                "TABCoopMod_LAN.txt");
        }
    }
}
