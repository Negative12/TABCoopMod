using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using TABCoopMod.Localization;

namespace TABCoopMod.Core
{
    /// <summary>
    /// Runtime detection, version inspection, and active external mod querying for JKstring's
    /// TABModLoader (AX.ModLoader) deobfuscated TheyAreBillions.exe runtime.
    /// Zero compile-time dependency on AX.ModLoader types.
    /// </summary>
    public static class ModLoaderCompat
    {
        public const string SelfModId = "com.tabcoopmod.archon";
        public const string HandshakeMarkerPrefix = "+ModLoader-";
        public const string HandshakeCertifiedSyncPrefix = "+Sync[";
        public const string HandshakeModsDigestPrefix = "+Mods[";
        public const string HandshakeModsPrefix = "+Mods(";
        public const string HandshakeVanillaRulesPrefix = "+Rules#";

        // Official Steam v1.0.14.29 vanilla root file digests (FNV-1a 64-bit).
        // When unmodified, vanilla handshake stays pure baseModVersion for 100% wire compatibility.
        private const long VanillaZxRulesLength = 29943L;
        private const ulong VanillaZxRulesFnv1a = 0xE72917D89BF63647UL;
        private const long VanillaZxCampaignLength = 15107L;
        private const ulong VanillaZxCampaignFnv1a = 0x67351E2234CC014EUL;

        private static bool _vanillaRulesChecked;
        private static string _cachedCustomVanillaRulesDigest;

        public static bool Initialized { get; private set; }
        public static bool IsModLoaderRuntime { get; private set; }
        public static bool UsesRewrittenEnergySystem { get; private set; }
        public static string ModLoaderVersion { get; private set; } = string.Empty;

        private static Type _typeModManager;
        private static PropertyInfo _propModManagerInstance;
        private static FieldInfo _fieldModManagerInstance;
        private static FieldInfo _fieldLoadedMods;
        private static PropertyInfo _propLoadedMods;
        private static FieldInfo _fieldConfig;
        private static MethodInfo _methodIsGloballyDisabled;

        public static void Initialize(Assembly gameAssembly)
        {
            if (Initialized)
                return;
            Initialized = true;

            try
            {
                if (gameAssembly == null)
                    return;

                _typeModManager = gameAssembly.GetType("AX.ModLoader.ModManager", throwOnError: false);
                if (_typeModManager == null)
                {
                    IsModLoaderRuntime = false;
                    ModLoaderVersion = string.Empty;
                    return;
                }

                IsModLoaderRuntime = true;
                ModLoaderVersion = ResolveModLoaderVersion(_typeModManager);
                Type tMapLayers = gameAssembly.GetType("ZX.Systems.SysMiniMapUpdater", throwOnError: false);
                UsesRewrittenEnergySystem = tMapLayers != null
                    && tMapLayers.GetMethod("RebuildReachability", new[] { typeof(System.Collections.Generic.List<System.Drawing.Point>) }) != null;

                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
                _propModManagerInstance = _typeModManager.GetProperty("Instance", F);
                _fieldModManagerInstance = _typeModManager.GetField("_instance", F) ?? _typeModManager.GetField("Instance", F);
                _propLoadedMods = _typeModManager.GetProperty("LoadedMods", F);
                _fieldLoadedMods = _typeModManager.GetField("_loadedMods", F);
                _fieldConfig = _typeModManager.GetField("_config", F);

                ModLogger.InfoImmediate($"[ModLoaderCompat] Detected TABModLoader (AX.ModLoader) runtime v{ModLoaderVersion} (rewrittenEnergy={UsesRewrittenEnergySystem}). Switching to deobfuscated symbol profile.");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[ModLoaderCompat] Exception while probing AX.ModLoader: {ex.Message}");
            }
        }

        private static string ResolveModLoaderVersion(Type modManagerType)
        {
            try
            {
                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                var fVer = modManagerType.GetField("CURRENT_VERSION", F);
                if (fVer != null)
                {
                    object val = fVer.GetValue(null);
                    if (val != null)
                        return val.ToString();
                }

                var pVer = modManagerType.GetProperty("CURRENT_VERSION", F);
                if (pVer != null)
                {
                    object val = pVer.GetValue(null, null);
                    if (val != null)
                        return val.ToString();
                }
            }
            catch { }
            return "unknown";
        }

        /// <summary>
        /// Queries AX.ModLoader.ModManager.Instance at runtime for all currently loaded &amp; enabled
        /// third-party sub-mods (excluding TABCoopMod itself) and runs static sync-safety auditing.
        /// Results are cached per (ModId, Version, Assembly, PatchCount) so UI polling is O(1).
        /// </summary>
        public static List<SubModAuditRecord> GetActiveExternalModAudits()
        {
            var result = new List<SubModAuditRecord>();
            if (!IsModLoaderRuntime || _typeModManager == null)
                return result;

            try
            {
                object mgr = _propModManagerInstance != null
                    ? _propModManagerInstance.GetValue(null, null)
                    : _fieldModManagerInstance?.GetValue(null);
                if (mgr == null)
                    return result;

                object configObj = _fieldConfig?.GetValue(mgr);
                if (configObj != null && _methodIsGloballyDisabled == null)
                {
                    _methodIsGloballyDisabled = AccessTools.Method(configObj.GetType(), "IsGloballyDisabled", new[] { typeof(string) });
                }

                IEnumerable valuesEnum = null;
                object dictObj = _fieldLoadedMods != null
                    ? _fieldLoadedMods.GetValue(mgr)
                    : _propLoadedMods?.GetValue(mgr, null);

                if (dictObj is IDictionary nonGenericDict)
                {
                    valuesEnum = nonGenericDict.Values;
                }
                else if (dictObj != null)
                {
                    var propValues = dictObj.GetType().GetProperty("Values", BindingFlags.Public | BindingFlags.Instance);
                    valuesEnum = propValues?.GetValue(dictObj, null) as IEnumerable;
                }

                if (valuesEnum == null)
                    return result;

                const BindingFlags FI = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                foreach (object modObj in valuesEnum)
                {
                    if (modObj == null)
                        continue;

                    Type modType = modObj.GetType();
                    bool isLoaded = true;
                    var pIsLoaded = modType.GetProperty("IsLoaded", FI);
                    if (pIsLoaded != null && pIsLoaded.PropertyType == typeof(bool))
                        isLoaded = (bool)pIsLoaded.GetValue(modObj, null);

                    object infoObj = modType.GetProperty("Info", FI)?.GetValue(modObj, null)
                        ?? modType.GetField("Info", FI)?.GetValue(modObj);
                    if (infoObj == null)
                        continue;

                    Type infoType = infoObj.GetType();
                    string id = (infoType.GetProperty("Id", FI)?.GetValue(infoObj, null)
                        ?? infoType.GetField("Id", FI)?.GetValue(infoObj)) as string ?? string.Empty;
                    if (string.Equals(id, SelfModId, StringComparison.OrdinalIgnoreCase)
                        || id.IndexOf("tabcoopmod", StringComparison.OrdinalIgnoreCase) >= 0)
                        continue;

                    bool enabled = true;
                    var pEnabled = infoType.GetProperty("Enabled", FI);
                    if (pEnabled != null && pEnabled.PropertyType == typeof(bool))
                        enabled = (bool)pEnabled.GetValue(infoObj, null);

                    if (!isLoaded || !enabled)
                        continue;

                    if (configObj != null && _methodIsGloballyDisabled != null && !string.IsNullOrEmpty(id))
                    {
                        try
                        {
                            if ((bool)_methodIsGloballyDisabled.Invoke(configObj, new object[] { id }))
                                continue;
                        }
                        catch { }
                    }

                    string displayName = (infoType.GetProperty("Name", FI)?.GetValue(infoObj, null)
                        ?? infoType.GetField("Name", FI)?.GetValue(infoObj)) as string;
                    string version = (infoType.GetProperty("Version", FI)?.GetValue(infoObj, null)
                        ?? infoType.GetField("Version", FI)?.GetValue(infoObj)) as string ?? string.Empty;
                    bool isCampaign = false;
                    var pCampaign = infoType.GetProperty("IsCampaign", FI);
                    if (pCampaign != null && pCampaign.PropertyType == typeof(bool))
                        isCampaign = (bool)pCampaign.GetValue(infoObj, null);

                    string modPath = (modType.GetProperty("ModPath", FI)?.GetValue(modObj, null)
                        ?? modType.GetField("ModPath", FI)?.GetValue(modObj)) as string ?? string.Empty;
                    Assembly modAsm = (modType.GetProperty("ModAssembly", FI)?.GetValue(modObj, null)
                        ?? modType.GetField("ModAssembly", FI)?.GetValue(modObj)) as Assembly;

                    var audit = ModLoaderSubModAuditor.AuditMod(id, displayName, version, isCampaign, modPath, modAsm);
                    result.Add(audit);
                }

                if (result.Count > 1)
                    result.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex)
            {
                ModLogger.Verbose($"[ModLoaderCompat] Failed auditing active external mods: {ex.Message}");
            }

            return result;
        }

        public static List<SubModAuditRecord> GetActiveSyncAffectingMods()
        {
            var audits = GetActiveExternalModAudits();
            var list = new List<SubModAuditRecord>();
            for (int i = 0; i < audits.Count; i++)
            {
                if (audits[i].Safety == SubModSyncSafety.SyncAffecting)
                    list.Add(audits[i]);
            }
            return list;
        }

        public static List<SubModAuditRecord> GetActiveClientSafeMods()
        {
            var audits = GetActiveExternalModAudits();
            var list = new List<SubModAuditRecord>();
            for (int i = 0; i < audits.Count; i++)
            {
                if (audits[i].Safety == SubModSyncSafety.ClientSafe)
                    list.Add(audits[i]);
            }
            return list;
        }

        public static List<SubModAuditRecord> GetActiveCertifiedSyncedMods()
        {
            var audits = GetActiveExternalModAudits();
            var list = new List<SubModAuditRecord>();
            for (int i = 0; i < audits.Count; i++)
            {
                if (audits[i].Safety == SubModSyncSafety.CertifiedSynced)
                    list.Add(audits[i]);
            }
            return list;
        }

        public static bool HasActiveMod(string modId)
        {
            if (string.IsNullOrEmpty(modId))
                return false;
            var audits = GetActiveExternalModAudits();
            for (int i = 0; i < audits.Count; i++)
            {
                if (string.Equals(audits[i].Id, modId, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Computes a compact 8-hex digest when a Steam Vanilla install has modified root
        /// ZXRules.dat or ZXCampaign.dat (e.g. direct-overwrite campaign overhauls like MaoYu Campaign).
        /// Returns null when both files match official Steam v1.0.14.29 vanilla bytes or are absent.
        /// </summary>
        public static string ComputeCustomVanillaRulesDigestHex(string overrideGameDir = null)
        {
            if (string.IsNullOrEmpty(overrideGameDir) && _vanillaRulesChecked)
                return _cachedCustomVanillaRulesDigest;

            string result = null;
            try
            {
                string dir = overrideGameDir;
                if (string.IsNullOrEmpty(dir))
                {
                    string asmLoc = typeof(ModLoaderCompat).Assembly.Location;
                    dir = !string.IsNullOrEmpty(asmLoc) ? System.IO.Path.GetDirectoryName(asmLoc) : null;
                }

                if (!string.IsNullOrEmpty(dir) && System.IO.Directory.Exists(dir))
                {
                    string rulesPath = System.IO.Path.Combine(dir, "ZXRules.dat");
                    string campPath = System.IO.Path.Combine(dir, "ZXCampaign.dat");
                    bool hasRules = System.IO.File.Exists(rulesPath);
                    bool hasCamp = System.IO.File.Exists(campPath);

                    if (hasRules || hasCamp)
                    {
                        long rLen = VanillaZxRulesLength;
                        long cLen = VanillaZxCampaignLength;
                        ulong rHash = hasRules ? ComputeFileFnv1a64(rulesPath, out rLen) : VanillaZxRulesFnv1a;
                        ulong cHash = hasCamp ? ComputeFileFnv1a64(campPath, out cLen) : VanillaZxCampaignFnv1a;

                        bool rulesModified = hasRules && (rLen != VanillaZxRulesLength || rHash != VanillaZxRulesFnv1a);
                        bool campModified = hasCamp && (cLen != VanillaZxCampaignLength || cHash != VanillaZxCampaignFnv1a);

                        if (rulesModified || campModified)
                        {
                            ulong combined = 14695981039346656037UL;
                            combined ^= rHash;
                            combined *= 1099511628211UL;
                            combined ^= cHash;
                            combined *= 1099511628211UL;
                            combined ^= combined >> 32;
                            result = ((uint)(combined & 0xFFFFFFFFUL)).ToString("X8");
                        }
                    }
                }
            }
            catch { }

            if (string.IsNullOrEmpty(overrideGameDir))
            {
                _cachedCustomVanillaRulesDigest = result;
                _vanillaRulesChecked = true;
            }
            return result;
        }

        private static ulong ComputeFileFnv1a64(string path, out long length)
        {
            ulong h = 14695981039346656037UL;
            length = 0L;
            byte[] buf = new byte[8192];
            using (var fs = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite))
            {
                int n;
                while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                {
                    length += n;
                    for (int i = 0; i < n; i++)
                    {
                        h ^= buf[i];
                        h *= 1099511628211UL;
                    }
                }
            }
            return h;
        }

        internal static string ComputeSyncModsSignature(IReadOnlyList<SubModAuditRecord> syncMods)
        {
            if (syncMods == null || syncMods.Count == 0)
                return string.Empty;

            var ordered = new List<SubModAuditRecord>(syncMods);
            ordered.Sort((a, b) => string.Compare(a?.Id, b?.Id, StringComparison.OrdinalIgnoreCase));
            var parts = new string[ordered.Count];
            for (int i = 0; i < ordered.Count; i++)
            {
                var m = ordered[i];
                string dig = string.IsNullOrEmpty(m.ContentDigestHex) ? "0" : m.ContentDigestHex;
                parts[i] = $"{m.Id}@{m.Version}#{dig}";
            }
            return string.Join(",", parts);
        }

        /// <summary>
        /// Builds the compact handshake version tag exchanged via Steam Lobby metadata and TCP/P2P handshakes.
        /// Pure ClientSafe QoL sub-mods are intentionally omitted from the conflict suffix so asymmetric
        /// client-side QoL helpers (e.g. NoShake, CustomCommandKeys) can connect freely without mismatch blocks.
        /// Tier A pure-data/campaign packs &amp; certified mods (+Sync[...]) and Tier B/C DLL mods (+Mods[...])
        /// include their deterministic content digest so all peers must run an identical revision.
        /// Steam Vanilla installs with modified root ZXRules.dat / ZXCampaign.dat append +Rules#XXXXXXXX.
        /// </summary>
        public static string BuildHandshakeVersionTag(string baseModVersion)
        {
            if (!IsModLoaderRuntime)
            {
                string customRules = ComputeCustomVanillaRulesDigestHex();
                return string.IsNullOrEmpty(customRules)
                    ? baseModVersion
                    : $"{baseModVersion}{HandshakeVanillaRulesPrefix}{customRules}";
            }

            string loaderVer = string.IsNullOrEmpty(ModLoaderVersion) ? "unknown" : ModLoaderVersion;
            var certifiedMods = GetActiveCertifiedSyncedMods();
            var syncMods = GetActiveSyncAffectingMods();

            string certifiedSuffix = string.Empty;
            if (certifiedMods.Count > 0)
            {
                string sig = ComputeSyncModsSignature(certifiedMods);
                certifiedSuffix = $"{HandshakeCertifiedSyncPrefix}{sig}]";
            }

            string modsSuffix = string.Empty;
            if (syncMods.Count > 0)
            {
                string sig = ComputeSyncModsSignature(syncMods);
                modsSuffix = $"{HandshakeModsDigestPrefix}{sig}]";
            }
            return $"{baseModVersion}{HandshakeMarkerPrefix}{loaderVer}{certifiedSuffix}{modsSuffix}";
        }

        /// <summary>
        /// Formats a raw network version/environment tag into clear human-readable text for UI banners &amp; alerts.
        /// </summary>
        public static string FormatVersionTagDisplay(string rawTag)
        {
            if (string.IsNullOrWhiteSpace(rawTag))
                return Loc.T("mod.ver_unknown");

            int idxLoader = rawTag.IndexOf(HandshakeMarkerPrefix, StringComparison.Ordinal);
            if (idxLoader < 0)
            {
                int idxRules = rawTag.IndexOf(HandshakeVanillaRulesPrefix, StringComparison.Ordinal);
                if (idxRules >= 0)
                {
                    string vBase = rawTag.Substring(0, idxRules);
                    string rDig = rawTag.Substring(idxRules + HandshakeVanillaRulesPrefix.Length);
                    return Loc.F("mod.ver_vanilla_rules", vBase, rDig);
                }
                return Loc.F("mod.ver_vanilla", rawTag);
            }

            string modVer = rawTag.Substring(0, idxLoader);
            string rest = rawTag.Substring(idxLoader + HandshakeMarkerPrefix.Length);

            string syncPart = null;
            int idxSync = rest.IndexOf(HandshakeCertifiedSyncPrefix, StringComparison.Ordinal);
            int idxModsBracket = rest.IndexOf(HandshakeModsDigestPrefix, StringComparison.Ordinal);
            int idxModsLegacy = rest.IndexOf(HandshakeModsPrefix, StringComparison.Ordinal);
            int idxMods = idxModsBracket >= 0 ? idxModsBracket : idxModsLegacy;

            int loaderEnd = rest.Length;
            if (idxSync >= 0 && idxSync < loaderEnd) loaderEnd = idxSync;
            if (idxMods >= 0 && idxMods < loaderEnd) loaderEnd = idxMods;
            string loaderVer = rest.Substring(0, loaderEnd);

            if (idxSync >= 0)
            {
                int syncStart = idxSync + HandshakeCertifiedSyncPrefix.Length;
                int syncClose = rest.IndexOf(']', syncStart);
                if (syncClose >= syncStart)
                    syncPart = rest.Substring(syncStart, syncClose - syncStart);
            }

            string modsPart = null;
            if (idxModsBracket >= 0)
            {
                int mStart = idxModsBracket + HandshakeModsDigestPrefix.Length;
                int mClose = rest.IndexOf(']', mStart);
                if (mClose >= mStart)
                    modsPart = rest.Substring(mStart, mClose - mStart);
            }
            else if (idxModsLegacy >= 0)
            {
                modsPart = rest.Substring(idxModsLegacy + HandshakeModsPrefix.Length).TrimEnd(')');
            }

            if (string.IsNullOrEmpty(syncPart) && string.IsNullOrEmpty(modsPart))
                return $"v{modVer} [ModLoader v{loaderVer}]";
            if (!string.IsNullOrEmpty(syncPart) && string.IsNullOrEmpty(modsPart))
                return Loc.F("mod.ver_ml_sync", modVer, loaderVer, syncPart);
            if (string.IsNullOrEmpty(syncPart))
                return Loc.F("mod.ver_ml_mods", modVer, loaderVer, modsPart);
            return Loc.F("mod.ver_ml_both", modVer, loaderVer, syncPart, modsPart);
        }

        /// <summary>
        /// Checks whether two handshake tags represent different runtime environments (e.g. Vanilla vs ModLoader)
        /// despite having the same base TABCoopMod version.
        /// </summary>
        public static bool IsEnvironmentOnlyMismatch(string localTag, string remoteTag)
        {
            if (string.IsNullOrEmpty(localTag) || string.IsNullOrEmpty(remoteTag))
                return false;
            string localBase = ExtractBaseModVersion(localTag);
            string remoteBase = ExtractBaseModVersion(remoteTag);
            return string.Equals(localBase, remoteBase, StringComparison.Ordinal)
                && !string.Equals(localTag, remoteTag, StringComparison.Ordinal);
        }

        public static string ExtractBaseModVersion(string rawTag)
        {
            if (string.IsNullOrEmpty(rawTag))
                return string.Empty;
            int idx = rawTag.IndexOf('+');
            return idx >= 0 ? rawTag.Substring(0, idx) : rawTag;
        }
    }
}
