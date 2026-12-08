using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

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
        public const string HandshakeModsPrefix = "+Mods(";

        public static bool Initialized { get; private set; }
        public static bool IsModLoaderRuntime { get; private set; }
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

                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
                _propModManagerInstance = _typeModManager.GetProperty("Instance", F);
                _fieldModManagerInstance = _typeModManager.GetField("_instance", F) ?? _typeModManager.GetField("Instance", F);
                _propLoadedMods = _typeModManager.GetProperty("LoadedMods", F);
                _fieldLoadedMods = _typeModManager.GetField("_loadedMods", F);
                _fieldConfig = _typeModManager.GetField("_config", F);

                ModLogger.InfoImmediate($"[ModLoaderCompat] Detected TABModLoader (AX.ModLoader) runtime v{ModLoaderVersion}. Switching to deobfuscated symbol profile.");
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

        /// <summary>
        /// Builds the compact handshake version tag exchanged via Steam Lobby metadata and TCP/P2P handshakes.
        /// Pure ClientSafe QoL sub-mods are intentionally omitted from the conflict suffix so asymmetric
        /// client-side QoL helpers (e.g. NoShake, CustomCommandKeys) can connect freely without mismatch blocks.
        /// </summary>
        public static string BuildHandshakeVersionTag(string baseModVersion)
        {
            if (!IsModLoaderRuntime)
                return baseModVersion;

            string loaderVer = string.IsNullOrEmpty(ModLoaderVersion) ? "unknown" : ModLoaderVersion;
            var syncMods = GetActiveSyncAffectingMods();
            if (syncMods.Count == 0)
                return $"{baseModVersion}{HandshakeMarkerPrefix}{loaderVer}";

            return $"{baseModVersion}{HandshakeMarkerPrefix}{loaderVer}{HandshakeModsPrefix}{syncMods.Count})";
        }

        /// <summary>
        /// Formats a raw network version/environment tag into clear human-readable Chinese text for UI banners &amp; alerts.
        /// </summary>
        public static string FormatVersionTagDisplay(string rawTag)
        {
            if (string.IsNullOrWhiteSpace(rawTag))
                return "未知版本";

            int idxLoader = rawTag.IndexOf(HandshakeMarkerPrefix, StringComparison.Ordinal);
            if (idxLoader < 0)
            {
                return $"v{rawTag} (Steam 原版)";
            }

            string modVer = rawTag.Substring(0, idxLoader);
            string rest = rawTag.Substring(idxLoader + HandshakeMarkerPrefix.Length);
            int idxMods = rest.IndexOf(HandshakeModsPrefix, StringComparison.Ordinal);
            if (idxMods < 0)
            {
                return $"v{modVer} [ModLoader v{rest}]";
            }

            string loaderVer = rest.Substring(0, idxMods);
            string modsPart = rest.Substring(idxMods + HandshakeModsPrefix.Length).TrimEnd(')');
            return $"v{modVer} [ModLoader v{loaderVer}, 已启用 {modsPart} 个影响同步的子Mod]";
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
