using System;
using System.Collections.Generic;
using System.Globalization;
using TABCoopMod.Core;

namespace TABCoopMod.Localization
{
    /// <summary>
    /// Bilingual (Simplified/Traditional Chinese &amp; English) localization hub for TABCoopMod.
    /// Language choice affects strictly local UI/notifications and never alters lockstep simulation state.
    /// </summary>
    public static partial class Loc
    {
        public readonly struct Entry
        {
            public readonly string Zh;
            public readonly string En;

            public Entry(string zh, string en)
            {
                Zh = zh;
                En = en;
            }
        }

        public const string WirePrefix = "\x01LOC:";

        private static readonly Dictionary<string, Entry> _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        private static readonly object _initLock = new object();
        private static volatile bool _initialized;

        private static readonly string _envLangOverride = ReadEnvLangOverride();

        [ThreadStatic]
        private static int _threadTestLanguageOverride; // 0 = unset, 1 = Zh, 2 = En

        private sealed class TestLanguageScope : IDisposable
        {
            private readonly int _prev;
            public TestLanguageScope(int overrideMode)
            {
                _prev = _threadTestLanguageOverride;
                _threadTestLanguageOverride = overrideMode;
            }
            public void Dispose() => _threadTestLanguageOverride = _prev;
        }

        /// <summary>Temporarily overrides <see cref="IsChinese"/> on the current thread for unit tests without touching disk prefs.</summary>
        public static IDisposable BeginLanguageScopeForTest(bool isChinese)
            => new TestLanguageScope(isChinese ? 1 : 2);

        private static string ReadEnvLangOverride()
        {
            try
            {
                string raw = Environment.GetEnvironmentVariable("TABCOOP_LANG");
                if (string.IsNullOrWhiteSpace(raw)) return null;
                raw = raw.Trim();
                if (raw.Equals("zh", StringComparison.OrdinalIgnoreCase)
                    || raw.Equals("chs", StringComparison.OrdinalIgnoreCase)
                    || raw.Equals("cht", StringComparison.OrdinalIgnoreCase)
                    || raw.Equals("cn", StringComparison.OrdinalIgnoreCase))
                    return "zh";
                if (raw.Equals("en", StringComparison.OrdinalIgnoreCase))
                    return "en";
                return null;
            }
            catch
            {
                return null;
            }
        }

        private static void EnsureInitialized()
        {
            if (_initialized) return;
            lock (_initLock)
            {
                if (_initialized) return;
                RegisterLobbyEntries();
                RegisterSessionAndNetEntries();
                RegisterGameplayAndUiEntries();
                _initialized = true;
            }
        }

        private static void Add(string key, string zh, string en)
        {
            _entries[key] = new Entry(zh, en);
        }

        /// <summary>
        /// True when the mod should display Chinese text, false for English.
        /// Priority: TABCOOP_LANG env -> TABCoopMod_Prefs.txt language -> game language (CHS/CHT) -> OS UI culture.
        /// </summary>
        public static bool IsChinese
        {
            get
            {
                int testOverride = _threadTestLanguageOverride;
                if (testOverride == 1) return true;
                if (testOverride == 2) return false;

                if (_envLangOverride == "zh") return true;
                if (_envLangOverride == "en") return false;

                var pref = LocalPreferencesStore.LanguagePreference;
                if (pref == LocalPreferencesStore.ModLanguagePref.Zh) return true;
                if (pref == LocalPreferencesStore.ModLanguagePref.En) return false;

                if (GameBridge.IsGameLanguageKnown)
                    return GameBridge.IsGameLanguageChinese();

                try
                {
                    return CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>Gets the localized string for <paramref name="key"/> in the explicitly specified language.</summary>
        public static string TForLang(bool chinese, string key)
        {
            if (string.IsNullOrEmpty(key)) return string.Empty;
            EnsureInitialized();
            if (_entries.TryGetValue(key, out var e))
                return chinese ? (e.Zh ?? e.En ?? key) : (e.En ?? e.Zh ?? key);
            return key;
        }

        /// <summary>Gets the localized string for <paramref name="key"/> in the active language.</summary>
        public static string T(string key) => TForLang(IsChinese, key);

        /// <summary>Formats a localized template in the explicitly specified language using InvariantCulture.</summary>
        public static string FForLang(bool chinese, string key, params object[] args)
        {
            string fmt = TForLang(chinese, key);
            if (args == null || args.Length == 0) return fmt;
            try
            {
                return string.Format(CultureInfo.InvariantCulture, fmt, args);
            }
            catch
            {
                return fmt;
            }
        }

        /// <summary>Formats a localized template using InvariantCulture.</summary>
        public static string F(string key, params object[] args) => FForLang(IsChinese, key, args);

        /// <summary>Returns <paramref name="zh"/> or <paramref name="en"/> directly based on the active language.</summary>
        public static string Pick(string zh, string en) => IsChinese ? zh : en;

        /// <summary>Encodes a localization key for cross-peer network packets so each peer renders in its own language.</summary>
        public static string Wire(string key) => string.IsNullOrEmpty(key) ? string.Empty : WirePrefix + key;

        /// <summary>Encodes a parameterized localization key for cross-peer network packets.</summary>
        public static string WireF(string key, params object[] args)
        {
            if (string.IsNullOrEmpty(key)) return string.Empty;
            if (args == null || args.Length == 0) return Wire(key);
            var parts = new string[args.Length];
            for (int i = 0; i < args.Length; i++)
                parts[i] = Convert.ToString(args[i], CultureInfo.InvariantCulture) ?? string.Empty;
            return WirePrefix + key + "\x02" + string.Join("\x02", parts);
        }

        /// <summary>Decodes a <see cref="Wire"/>-encoded string into the local player's language, passing plain text through.</summary>
        public static string FromWire(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            if (text.StartsWith(WirePrefix, StringComparison.Ordinal))
            {
                string rest = text.Substring(WirePrefix.Length);
                int sep = rest.IndexOf('\x02');
                if (sep < 0)
                    return T(rest);
                string key = rest.Substring(0, sep);
                string[] args = rest.Substring(sep + 1).Split('\x02');
                return F(key, args);
            }
            return text;
        }

        /// <summary>Checks whether <paramref name="wireText"/> matches a given wire localization key.</summary>
        public static bool IsWireKey(string wireText, string key)
        {
            if (string.IsNullOrEmpty(wireText) || string.IsNullOrEmpty(key)) return false;
            return string.Equals(wireText, WirePrefix + key, StringComparison.Ordinal);
        }

        /// <summary>Exposes a snapshot of all registered localization entries for contract testing.</summary>
        public static IReadOnlyDictionary<string, Entry> GetAllEntriesForTest()
        {
            EnsureInitialized();
            return _entries;
        }
    }
}
