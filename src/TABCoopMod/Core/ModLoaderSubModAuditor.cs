using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using TABCoopMod.Localization;

namespace TABCoopMod.Core
{
    public enum SubModSyncSafety : byte
    {
        ClientSafe = 0,
        SyncAffecting = 1,
        CertifiedSynced = 2
    }

    public enum SubModSyncRiskTier : byte
    {
        None = 0,
        TierA_PureData = 1,
        TierB_LogicDll = 2,
        TierC_HighRiskDll = 3
    }

    public sealed class SubModAuditRecord
    {
        public string Id;
        public string Name;
        public string Version;
        public string ModPath;
        public SubModSyncSafety Safety;
        public SubModSyncRiskTier RiskTier;
        public string Reason;
        public string ContentDigestHex;
    }

    /// <summary>
    /// Two-stage static sync-safety auditor for active TABModLoader (AX.ModLoader) sub-mods:
    ///   Stage 1: Inspects mod manifest &amp; directory files for simulation data tables (.dat/.dxprj/.zxlvl).
    ///   Stage 2: Inspects loaded sub-mod DLLs for custom entity/command subclasses, live Harmony patch
    ///            targets, and CIL bytecode method calls / field writes to distinguish pure client QoL
    ///            mods (camera/HUD/hotkeys/ZXCommand.Execute wrappers) from simulation-mutating mods.
    /// </summary>
    internal static class ModLoaderSubModAuditor
    {
        private static readonly OpCode[] SingleByteOpCodes = new OpCode[256];
        private static readonly OpCode[] MultiByteOpCodes = new OpCode[256];

        private static readonly HashSet<string> SafeGameLevelHookMethods = new HashSet<string>(StringComparer.Ordinal)
        {
            "VibrateCamera",
            "SetCamera",
            "UpdateCamera",
            "MoveCamera",
            "ZoomCamera",
            "get_MaxZoom",
            "get_MinZoom",
            "OnKeyDown",
            "OnKeyUp",
            "OnMouseMove",
            "OnMouseDown",
            "OnMouseUp",
            "OnMouseWheel",
            "OnSceneLeftClick",
            "OnSceneRightClick",
            "OnStartFrame",
            "OnFinishFrame",
            "OnRender",
            "ShowScene",
            "OnDispose",
            "ShowMessage",
            "ShowWarning",
            "UpdateInterface",
            "RefreshInterface"
        };

        private static readonly HashSet<string> SafeMenuSystemTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "ZX.Systems.ZXSystem_StartScreen",
            "ZX.Systems.ZXSystem_MainMenu",
            "ZX.Systems.ZXSystemMainMenu",
            "ZX.Systems.ZXSystem_Options",
            "ZX.Systems.ZXSystem_Credits"
        };

        private sealed class FastAuditCacheEntry
        {
            public int AssemblyEpoch;
            public long FastRootStamp;
            public string[] TrackedSimFiles;
            public long TrackedFilesStamp;
            public long DirLastWriteUtcTicks;
            public long CheckedWallMs;
            public SubModAuditRecord Record;
        }

        private const long FastCacheTtlMs = 5000L;
        private static readonly string[] FastKeyFiles = new[]
        {
            "ZXRules.dat",
            "ZXCampaign.dat",
            "ModInfo.xml",
            "manifest.json",
            "ModInfo.json"
        };
        private static readonly string[] SimFileExtensions = new[]
        {
            "*.dat",
            "*.dxprj",
            "*.zxlvl",
            "*.dxlevel",
            "*.dll"
        };

        private static readonly object _auditCacheLock = new object();
        private static readonly Dictionary<string, FastAuditCacheEntry> FastPreCache =
            new Dictionary<string, FastAuditCacheEntry>(StringComparer.Ordinal);
        private static int _assemblyLoadEpoch;

        /// <summary>
        /// Monotonically incremented whenever any assembly loads into the AppDomain.
        /// Used by hot-path ModLoader caches to invalidate negative probes with zero polling.
        /// </summary>
        internal static int AssemblyLoadEpoch => Volatile.Read(ref _assemblyLoadEpoch);

        /// <summary>
        /// Diagnostic counter tracking full recursive directory scans (only executed on FastPreCache misses).
        /// </summary>
        internal static long DiagFullDirScanCount;

        private static readonly Dictionary<string, SubModAuditRecord> Cache =
            new Dictionary<string, SubModAuditRecord>(StringComparer.Ordinal);
        private static readonly HashSet<string> LoggedAuditKeys =
            new HashSet<string>(StringComparer.Ordinal);

        static ModLoaderSubModAuditor()
        {
            try
            {
                AppDomain.CurrentDomain.AssemblyLoad += (_, __) => Interlocked.Increment(ref _assemblyLoadEpoch);
            }
            catch { }

            foreach (FieldInfo fi in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                if (fi.FieldType != typeof(OpCode))
                    continue;
                OpCode op = (OpCode)fi.GetValue(null);
                ushort val = unchecked((ushort)op.Value);
                if (val < 0x100)
                {
                    SingleByteOpCodes[val] = op;
                }
                else if ((val & 0xFF00) == 0xFE00)
                {
                    MultiByteOpCodes[val & 0xFF] = op;
                }
            }
        }

        /// <summary>
        /// Cheap non-recursive directory stamp (root mtime + top-level key files only) used to validate
        /// FastPreCache hits without triggering expensive SearchOption.AllDirectories filesystem walks.
        /// </summary>
        private static long GetFastDirectoryStampSafe(string path, out bool dirExists)
        {
            dirExists = false;
            if (string.IsNullOrEmpty(path))
                return 0L;
            try
            {
                if (!Directory.Exists(path))
                    return -1L;
                dirExists = true;
                long stamp = Directory.GetLastWriteTimeUtc(path).Ticks;
                for (int i = 0; i < FastKeyFiles.Length; i++)
                {
                    string fp = Path.Combine(path, FastKeyFiles[i]);
                    if (File.Exists(fp))
                        stamp = unchecked(stamp ^ (File.GetLastWriteTimeUtc(fp).Ticks * 397L));
                }
                return stamp;
            }
            catch
            {
                return -2L;
            }
        }

        /// <summary>
        /// Non-recursive mtime stamp over the exact simulation/DLL files discovered on the last full scan.
        /// Detects in-place edits to known .zxlvl/.dxprj/.dat/.dll files without walking subdirectories.
        /// </summary>
        private static long ComputeTrackedFilesStampSafe(string[] trackedFiles)
        {
            if (trackedFiles == null || trackedFiles.Length == 0)
                return 0L;
            long stamp = unchecked((long)trackedFiles.Length * 1000003L);
            for (int i = 0; i < trackedFiles.Length; i++)
            {
                try
                {
                    string fp = trackedFiles[i];
                    long t = File.Exists(fp) ? File.GetLastWriteTimeUtc(fp).Ticks : -1L;
                    stamp = unchecked(stamp ^ (t * (31L + i)));
                }
                catch
                {
                    stamp = unchecked(stamp ^ (-2L * (31L + i)));
                }
            }
            return stamp;
        }

        /// <summary>
        /// Full recursive directory stamp across all simulation/DLL extensions. Invoked only on FastPreCache miss.
        /// </summary>
        private static long GetFullDirectoryWriteTicksSafe(
            string path,
            bool dirExists,
            long fastRootStamp,
            out string[] trackedFiles,
            out long trackedFilesStamp)
        {
            trackedFiles = Array.Empty<string>();
            trackedFilesStamp = 0L;
            if (string.IsNullOrEmpty(path) || !dirExists)
                return fastRootStamp;

            Interlocked.Increment(ref DiagFullDirScanCount);
            try
            {
                var found = new List<string>(8);
                long stamp = fastRootStamp;
                try
                {
                    int simFileCount = 0;
                    for (int e = 0; e < SimFileExtensions.Length; e++)
                    {
                        string[] matches = Directory.GetFiles(path, SimFileExtensions[e], SearchOption.AllDirectories);
                        simFileCount += matches.Length;
                        for (int i = 0; i < matches.Length; i++)
                        {
                            found.Add(matches[i]);
                            stamp = unchecked(stamp ^ (File.GetLastWriteTimeUtc(matches[i]).Ticks * (31L + i)));
                        }
                    }
                    stamp = unchecked(stamp ^ ((long)simFileCount * 1000003L));
                }
                catch { }
                trackedFiles = found.Count > 0 ? found.ToArray() : Array.Empty<string>();
                trackedFilesStamp = ComputeTrackedFilesStampSafe(trackedFiles);
                return stamp;
            }
            catch
            {
                return -2L;
            }
        }

        public static SubModAuditRecord AuditMod(
            string id,
            string displayName,
            string version,
            bool isCampaign,
            string modPath,
            Assembly primaryModAssembly)
        {
            string safeId = id ?? string.Empty;
            string safeName = string.IsNullOrWhiteSpace(displayName) ? (string.IsNullOrWhiteSpace(safeId) ? "UnknownMod" : safeId) : displayName.Trim();
            string safeVer = version ?? string.Empty;
            string safePath = modPath ?? string.Empty;

            int primaryAsmHash = primaryModAssembly != null ? RuntimeHelpers.GetHashCode(primaryModAssembly) : 0;
            int asmEpoch = Volatile.Read(ref _assemblyLoadEpoch);
            long fastRootStamp = GetFastDirectoryStampSafe(safePath, out bool dirExists);
            long nowMs = Stopwatch.GetTimestamp() * 1000L / Stopwatch.Frequency;
            string langKey = Loc.IsChinese ? "zh" : "en";
            string fastKey = $"{safeId}|{safeVer}|{safePath}|{isCampaign}|{primaryAsmHash}|{langKey}";

            FastAuditCacheEntry candidateFast = null;
            lock (_auditCacheLock)
            {
                if (FastPreCache.TryGetValue(fastKey, out var fast)
                    && fast.AssemblyEpoch == asmEpoch
                    && fast.FastRootStamp == fastRootStamp
                    && (nowMs - fast.CheckedWallMs) < FastCacheTtlMs)
                {
                    candidateFast = fast;
                }
            }

            if (candidateFast != null)
            {
                long curTrackedStamp = ComputeTrackedFilesStampSafe(candidateFast.TrackedSimFiles);
                if (curTrackedStamp == candidateFast.TrackedFilesStamp)
                    return candidateFast.Record;
            }

            long dirWriteTicks = GetFullDirectoryWriteTicksSafe(
                safePath,
                dirExists,
                fastRootStamp,
                out string[] trackedFiles,
                out long trackedFilesStamp);
            var modAssemblies = CollectLoadedModAssemblies(safePath, primaryModAssembly, out int diskDllCount);
            var ownedPatchedTargets = CollectOwnedHarmonyTargets(modAssemblies);

            int asmHash = 0;
            for (int i = 0; i < modAssemblies.Count; i++)
                asmHash = unchecked((asmHash * 397) ^ RuntimeHelpers.GetHashCode(modAssemblies[i]));

            string cacheKey = $"{safeId}|{safeVer}|{safePath}|{isCampaign}|{dirWriteTicks}|{diskDllCount}|{asmHash}|{ownedPatchedTargets.Count}|{langKey}";
            SubModAuditRecord record;
            lock (_auditCacheLock)
            {
                if (Cache.TryGetValue(cacheKey, out var cached))
                {
                    FastPreCache[fastKey] = new FastAuditCacheEntry
                    {
                        AssemblyEpoch = asmEpoch,
                        FastRootStamp = fastRootStamp,
                        TrackedSimFiles = trackedFiles,
                        TrackedFilesStamp = trackedFilesStamp,
                        DirLastWriteUtcTicks = dirWriteTicks,
                        CheckedWallMs = nowMs,
                        Record = cached
                    };
                    return cached;
                }
            }

            record = PerformAudit(safeId, safeName, safeVer, isCampaign, safePath, diskDllCount, modAssemblies, ownedPatchedTargets);
            bool shouldLog;
            string logKey = $"{safeId}|{safeVer}|{record.Safety}|{record.Reason}";
            lock (_auditCacheLock)
            {
                Cache[cacheKey] = record;
                FastPreCache[fastKey] = new FastAuditCacheEntry
                {
                    AssemblyEpoch = asmEpoch,
                    FastRootStamp = fastRootStamp,
                    TrackedSimFiles = trackedFiles,
                    TrackedFilesStamp = trackedFilesStamp,
                    DirLastWriteUtcTicks = dirWriteTicks,
                    CheckedWallMs = nowMs,
                    Record = record
                };
                shouldLog = LoggedAuditKeys.Add(logKey);
            }

            if (shouldLog)
            {
                string tag = record.Safety == SubModSyncSafety.ClientSafe
                    ? "ClientSafe (ALLOWED)"
                    : (record.Safety == SubModSyncSafety.CertifiedSynced
                        ? $"CertifiedSynced ({record.RiskTier}, AUTO-MATCHED #{record.ContentDigestHex})"
                        : $"SyncAffecting ({record.RiskTier}, CONFIRM-MATCHED #{record.ContentDigestHex})");
                ModLogger.Info($"[SubModAuditor] '{record.Name}' ({record.Id} v{record.Version}) -> {tag}: {record.Reason}");
            }

            return record;
        }

        private static List<Assembly> CollectLoadedModAssemblies(string modPath, Assembly primaryModAssembly, out int diskDllCount)
        {
            var list = new List<Assembly>(2);
            diskDllCount = 0;
            if (primaryModAssembly != null)
                list.Add(primaryModAssembly);

            if (string.IsNullOrEmpty(modPath) || !Directory.Exists(modPath))
                return list;

            string fullModDir;
            try { fullModDir = Path.GetFullPath(modPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar; }
            catch { return list; }

            try
            {
                string[] dlls = Directory.GetFiles(modPath, "*.dll", SearchOption.AllDirectories);
                diskDllCount = dlls.Length;
                if (dlls.Length == 0)
                    return list;

                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm == null || asm.IsDynamic || list.Contains(asm))
                        continue;
                    string loc = null;
                    try { loc = asm.Location; } catch { }
                    if (string.IsNullOrEmpty(loc))
                        continue;
                    string fullLoc = Path.GetFullPath(loc);
                    if (fullLoc.StartsWith(fullModDir, StringComparison.OrdinalIgnoreCase))
                        list.Add(asm);
                }
            }
            catch { }

            return list;
        }

        private struct OwnedPatchTarget
        {
            public MethodBase Target;
            public bool HasTranspiler;
        }

        private static List<OwnedPatchTarget> CollectOwnedHarmonyTargets(List<Assembly> modAssemblies)
        {
            var results = new List<OwnedPatchTarget>();
            if (modAssemblies == null || modAssemblies.Count == 0)
                return results;

            var asmSet = new HashSet<Assembly>(modAssemblies);
            try
            {
                foreach (var target in Harmony.GetAllPatchedMethods())
                {
                    if (target == null)
                        continue;
                    var info = Harmony.GetPatchInfo(target);
                    if (info == null)
                        continue;

                    bool owned = HasPatchFromAssemblies(info.Prefixes, asmSet)
                        || HasPatchFromAssemblies(info.Postfixes, asmSet)
                        || HasPatchFromAssemblies(info.Finalizers, asmSet);
                    bool ownedTranspiler = HasPatchFromAssemblies(info.Transpilers, asmSet);

                    if (owned || ownedTranspiler)
                    {
                        results.Add(new OwnedPatchTarget
                        {
                            Target = target,
                            HasTranspiler = ownedTranspiler
                        });
                    }
                }
            }
            catch { }

            return results;
        }

        private static bool HasPatchFromAssemblies(System.Collections.ObjectModel.ReadOnlyCollection<Patch> patches, HashSet<Assembly> asmSet)
        {
            if (patches == null || patches.Count == 0)
                return false;
            for (int i = 0; i < patches.Count; i++)
            {
                var pm = patches[i]?.PatchMethod;
                var asm = pm?.DeclaringType?.Assembly;
                if (asm != null && asmSet.Contains(asm))
                    return true;
            }
            return false;
        }

        private static SubModAuditRecord PerformAudit(
            string id,
            string name,
            string version,
            bool isCampaign,
            string modPath,
            int diskDllCount,
            List<Assembly> modAssemblies,
            List<OwnedPatchTarget> ownedTargets)
        {
            // Built-in explicitly certified mods
            if (string.Equals(id, "16200ZXRules", StringComparison.OrdinalIgnoreCase))
            {
                string digest = ComputeSubModDigestHex(id, version, modPath, modAssemblies);
                return Certified(id, name, version, modPath, digest, Loc.T("audit.cert_16200"), SubModSyncRiskTier.None);
            }

            if (string.Equals(id, "AdvancedMapSettings", StringComparison.OrdinalIgnoreCase))
            {
                string digest = ComputeSubModDigestHex(id, version, modPath, modAssemblies);
                return Allow(id, name, version, modPath, Loc.T("audit.cert_adv_map"), digest);
            }

            // Stage 1: Scan directory for simulation data tables / project / campaign / level files
            bool hasRulesDat = false;
            bool hasCampaignDat = false;
            bool hasDxPrj = false;
            bool hasLevelFiles = false;
            bool hasOtherDat = false;
            string dataScanError = null;

            if (!string.IsNullOrEmpty(modPath) && Directory.Exists(modPath))
            {
                hasRulesDat = File.Exists(Path.Combine(modPath, "ZXRules.dat"));
                hasCampaignDat = File.Exists(Path.Combine(modPath, "ZXCampaign.dat"));
                try
                {
                    hasDxPrj = Directory.GetFiles(modPath, "*.dxprj", SearchOption.AllDirectories).Length > 0;
                    hasLevelFiles = Directory.GetFiles(modPath, "*.zxlvl", SearchOption.AllDirectories).Length > 0
                        || Directory.GetFiles(modPath, "*.dxlevel", SearchOption.AllDirectories).Length > 0;
                    if (!hasRulesDat && !hasCampaignDat)
                        hasOtherDat = Directory.GetFiles(modPath, "*.dat", SearchOption.AllDirectories).Length > 0;
                }
                catch (Exception ex)
                {
                    dataScanError = Loc.F("audit.scan_err", ex.GetType().Name);
                }
            }

            bool hasSimData = isCampaign || hasRulesDat || hasCampaignDat || hasDxPrj || hasLevelFiles || hasOtherDat;
            string dataReason = isCampaign
                ? Loc.T("audit.tier_a_campaign")
                : (hasRulesDat
                    ? Loc.T("audit.tier_a_rules")
                    : (hasCampaignDat
                        ? Loc.T("audit.tier_a_campaign_dat")
                        : (hasDxPrj
                            ? Loc.T("audit.tier_a_dxprj")
                            : (hasLevelFiles ? Loc.T("audit.tier_a_zxlvl") : Loc.T("audit.tier_a_data")))));

            // Tier A: Pure data / campaign / rules pack with ZERO C# DLLs -> auto-allowed when both peers match digest!
            if (diskDllCount == 0 && modAssemblies.Count == 0)
            {
                if (!string.IsNullOrEmpty(dataScanError))
                {
                    string errDigest = ComputeSubModDigestHex(id, version, modPath, modAssemblies);
                    return WarnConfirm(id, name, version, modPath, errDigest, SubModSyncRiskTier.TierC_HighRiskDll, dataScanError);
                }
                if (!hasSimData)
                    return Allow(id, name, version, modPath, Loc.T("audit.client_assets"));

                string dataDigest = ComputeSubModDigestHex(id, version, modPath, modAssemblies);
                return Certified(id, name, version, modPath, dataDigest, dataReason, SubModSyncRiskTier.TierA_PureData);
            }

            // Mod contains C# DLL(s): always compute full digest (data + DLL bytes) so handshake enforces strict alignment.
            string fullDigest = ComputeSubModDigestHex(id, version, modPath, modAssemblies);
            if (!string.IsNullOrEmpty(dataScanError))
                return WarnConfirm(id, name, version, modPath, fullDigest, SubModSyncRiskTier.TierC_HighRiskDll, dataScanError);

            if (modAssemblies.Count < diskDllCount || modAssemblies.Count == 0)
            {
                string unloadReason = hasSimData
                    ? $"{dataReason}; {Loc.T("audit.unloaded_dll")}"
                    : Loc.T("audit.unloaded_dll");
                return WarnConfirm(id, name, version, modPath, fullDigest, SubModSyncRiskTier.TierC_HighRiskDll, unloadReason);
            }

            // Stage 2A: Custom Simulation Subclasses Check -> Tier C (High Risk)
            Type tEntity = typeof(DXVision.DXEntity);
            Type tComp = typeof(DXVision.DXComponent);
            Type tCmd = GameBridge.TypeZXCommand;
            Type tMayor = GameBridge.GameAssembly?.GetType("ZX.ZXMayor");

            var allModTypes = new List<Type>(32);
            string firstHighRiskReason = null;
            string firstLogicReason = null;

            for (int a = 0; a < modAssemblies.Count; a++)
            {
                Type[] types;
                try
                {
                    types = modAssemblies[a].GetTypes();
                }
                catch (ReflectionTypeLoadException rtle)
                {
                    types = rtle.Types;
                }
                catch (Exception ex)
                {
                    return WarnConfirm(id, name, version, modPath, fullDigest, SubModSyncRiskTier.TierC_HighRiskDll, Loc.F("audit.meta_err", ex.GetType().Name));
                }

                if (types == null)
                    continue;

                for (int i = 0; i < types.Length; i++)
                {
                    Type t = types[i];
                    if (t == null)
                        continue;
                    allModTypes.Add(t);

                    if (firstHighRiskReason == null
                        && ((tEntity != null && t.IsSubclassOf(tEntity))
                            || (tComp != null && t.IsSubclassOf(tComp))
                            || (tCmd != null && t.IsSubclassOf(tCmd))
                            || (tMayor != null && t.IsSubclassOf(tMayor))))
                    {
                        firstHighRiskReason = Loc.F("audit.custom_types", t.Name);
                    }
                }
            }

            // Stage 2B: Live Harmony Patch Target Surface Check
            for (int i = 0; i < ownedTargets.Count; i++)
            {
                var item = ownedTargets[i];
                if (!IsClientSafeHarmonyTarget(item.Target, item.HasTranspiler, out string hookReason, out bool hookHighRisk))
                {
                    if (hookHighRisk && firstHighRiskReason == null)
                        firstHighRiskReason = hookReason;
                    else if (firstLogicReason == null)
                        firstLogicReason = hookReason;
                }
            }

            // Stage 2C: CIL Bytecode Call & Field-Write Audit across all sub-mod methods
            const BindingFlags MethodFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            string firstNonDetReason = null;
            for (int i = 0; i < allModTypes.Count; i++)
            {
                Type modType = allModTypes[i];
                if (modType.IsInterface)
                    continue;

                foreach (MethodInfo mi in modType.GetMethods(MethodFlags))
                {
                    if (!AuditMethodCil(mi, modAssemblies, out string cilReason, out bool cilHighRisk, ref firstNonDetReason))
                    {
                        if (cilHighRisk && firstHighRiskReason == null)
                            firstHighRiskReason = cilReason;
                        else if (firstLogicReason == null)
                            firstLogicReason = cilReason;
                    }
                }
                foreach (ConstructorInfo ci in modType.GetConstructors(MethodFlags))
                {
                    if (!AuditMethodCil(ci, modAssemblies, out string cilReason, out bool cilHighRisk, ref firstNonDetReason))
                    {
                        if (cilHighRisk && firstHighRiskReason == null)
                            firstHighRiskReason = cilReason;
                        else if (firstLogicReason == null)
                            firstLogicReason = cilReason;
                    }
                }
            }

            if (firstHighRiskReason != null)
            {
                string combined = isCampaign ? $"{Loc.T("audit.campaign_mod")} · {firstHighRiskReason}" : firstHighRiskReason;
                return WarnConfirm(id, name, version, modPath, fullDigest, SubModSyncRiskTier.TierC_HighRiskDll, combined);
            }

            // Escalate simulation-affecting mods to Tier C if they also call unseeded System.Random / Parallel;
            // pure client UI/audio mods (e.g. randomizing victory audio lines) stay ClientSafe.
            if ((firstLogicReason != null || hasSimData) && firstNonDetReason != null)
            {
                string combined = isCampaign ? $"{Loc.T("audit.campaign_mod")} · {firstNonDetReason}" : firstNonDetReason;
                return WarnConfirm(id, name, version, modPath, fullDigest, SubModSyncRiskTier.TierC_HighRiskDll, combined);
            }

            if (firstLogicReason != null)
            {
                string combined = isCampaign ? $"{Loc.T("audit.campaign_mod")} · {firstLogicReason}" : firstLogicReason;
                return WarnConfirm(id, name, version, modPath, fullDigest, SubModSyncRiskTier.TierB_LogicDll, combined);
            }

            // DLL passed pure client-UI audit, yet mod also ships campaign/rules data tables -> Tier B (confirm + digest match)
            if (hasSimData)
            {
                return WarnConfirm(id, name, version, modPath, fullDigest, SubModSyncRiskTier.TierB_LogicDll, dataReason);
            }

            return Allow(id, name, version, modPath, Loc.T("audit.client_ui_mod"));
        }

        private static bool IsClientSafeHarmonyTarget(MethodBase target, bool hasTranspiler, out string reason, out bool isHighRisk)
        {
            reason = null;
            isHighRisk = false;
            Type decl = target?.DeclaringType;
            if (decl == null)
            {
                reason = Loc.T("audit.hook_unknown");
                isHighRisk = true;
                return false;
            }

            string ns = decl.Namespace ?? string.Empty;
            string fullName = decl.FullName ?? decl.Name;

            // Pure GUI / HUD / Camera / Sound / Local Selection namespaces & classes
            if (ns == "ZX.GUI" || ns.StartsWith("ZX.GUI.", StringComparison.Ordinal)
                || ns == "DXVision.GUI" || ns.StartsWith("DXVision.GUI.", StringComparison.Ordinal))
            {
                return true;
            }

            if (fullName == "DXVision.DXCamera"
                || fullName == "DXVision.DXSoundSystem"
                || fullName == "ZX.Systems.SysSoundSystem"
                || fullName == "ZX.Components.CSelectable")
            {
                return true;
            }

            if (SafeMenuSystemTypes.Contains(fullName))
                return true;

            if (fullName == "ZX.ZXGame")
            {
                if (!hasTranspiler && (target.Name == "W" || target.Name == "PlayMusic" || target.Name == "PlaySound"))
                    return true;
                reason = Loc.F("audit.hook_core", decl.Name, target.Name);
                isHighRisk = true;
                return false;
            }

            if (fullName == "ZX.Systems.ZXSystem_GameLevel" || decl == GameBridge.TypeZXSystemGameLevel)
            {
                if (!hasTranspiler && SafeGameLevelHookMethods.Contains(target.Name))
                    return true;
                reason = Loc.F("audit.hook_level", decl.Name, target.Name);
                isHighRisk = hasTranspiler;
                return false;
            }

            reason = Loc.F("audit.hook_sim", decl.Name, target.Name);
            isHighRisk = hasTranspiler;
            return false;
        }

        private static bool AuditMethodCil(MethodBase method, List<Assembly> selfAssemblies, out string reason, out bool isHighRisk, ref string firstNonDetReason)
        {
            reason = null;
            isHighRisk = false;
            if (method == null || method.IsAbstract)
                return true;

            MethodBody body;
            try
            {
                body = method.GetMethodBody();
            }
            catch
            {
                return true;
            }

            byte[] il = body?.GetILAsByteArray();
            if (il == null || il.Length == 0)
                return true;

            Module module = method.Module;
            Type[] typeGenArgs = null;
            Type[] methodGenArgs = null;
            try
            {
                if (method.DeclaringType != null && method.DeclaringType.IsGenericType)
                    typeGenArgs = method.DeclaringType.GetGenericArguments();
                if (method.IsGenericMethod)
                    methodGenArgs = method.GetGenericArguments();
            }
            catch { }

            string firstMediumReason = null;
            int pos = 0;
            while (pos < il.Length)
            {
                OpCode op;
                byte b = il[pos++];
                if (b == 0xFE)
                {
                    if (pos >= il.Length)
                        break;
                    op = MultiByteOpCodes[il[pos++]];
                }
                else
                {
                    op = SingleByteOpCodes[b];
                }

                switch (op.OperandType)
                {
                    case OperandType.InlineNone:
                        break;

                    case OperandType.ShortInlineBrTarget:
                    case OperandType.ShortInlineI:
                    case OperandType.ShortInlineVar:
                        pos += 1;
                        break;

                    case OperandType.InlineVar:
                        pos += 2;
                        break;

                    case OperandType.InlineI8:
                    case OperandType.InlineR:
                        pos += 8;
                        break;

                    case OperandType.InlineSwitch:
                        if (pos + 4 > il.Length) goto FinishMethod;
                        int count = BitConverter.ToInt32(il, pos);
                        pos += 4 + (count * 4);
                        break;

                    case OperandType.InlineField:
                        if (pos + 4 > il.Length) goto FinishMethod;
                        int fieldToken = BitConverter.ToInt32(il, pos);
                        pos += 4;
                        if (op == OpCodes.Stfld || op == OpCodes.Stsfld || op == OpCodes.Ldflda || op == OpCodes.Ldsflda)
                        {
                            FieldInfo fi = null;
                            try { fi = module.ResolveField(fieldToken, typeGenArgs, methodGenArgs); } catch { }
                            if (fi != null && !IsSafeFieldStoreOrAddr(fi, op, selfAssemblies, out string fieldReason))
                            {
                                if (firstMediumReason == null)
                                    firstMediumReason = fieldReason;
                            }
                        }
                        break;

                    case OperandType.InlineMethod:
                        if (pos + 4 > il.Length) goto FinishMethod;
                        int methodToken = BitConverter.ToInt32(il, pos);
                        pos += 4;
                        MethodBase callee = null;
                        try { callee = module.ResolveMethod(methodToken, typeGenArgs, methodGenArgs); } catch { }
                        if (callee != null && !IsSafeMethodCall(callee, selfAssemblies, out string callReason, out bool callHighRisk, out bool isNonDetOnly))
                        {
                            if (isNonDetOnly)
                            {
                                if (firstNonDetReason == null)
                                    firstNonDetReason = callReason;
                            }
                            else if (callHighRisk)
                            {
                                reason = callReason;
                                isHighRisk = true;
                                return false;
                            }
                            else if (firstMediumReason == null)
                            {
                                firstMediumReason = callReason;
                            }
                        }
                        break;

                    default:
                        // All remaining OperandTypes (InlineBrTarget, InlineI, InlineSig, InlineString, InlineTok, InlineType, ShortInlineR) are 4 bytes.
                        pos += 4;
                        break;
                }
            }

        FinishMethod:
            if (firstMediumReason != null)
            {
                reason = firstMediumReason;
                isHighRisk = false;
                return false;
            }
            return true;
        }

        private static bool IsGameOrEngineAssembly(Assembly asm)
        {
            if (asm == null) return false;
            if (ReferenceEquals(asm, GameBridge.GameAssembly) || ReferenceEquals(asm, typeof(DXVision.DXGame).Assembly))
                return true;
            string an = asm.GetName().Name;
            return string.Equals(an, "TheyAreBillions", StringComparison.OrdinalIgnoreCase)
                || string.Equals(an, "DXVision", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSafeFieldStoreOrAddr(FieldInfo fi, OpCode op, List<Assembly> selfAssemblies, out string reason)
        {
            reason = null;
            Type decl = fi.DeclaringType;
            if (decl == null)
                return true;

            Assembly asm = decl.Assembly;
            if (selfAssemblies.Contains(asm) || !IsGameOrEngineAssembly(asm))
                return true;

            string ns = decl.Namespace ?? string.Empty;
            if (ns == "AX.ModLoader" || ns.StartsWith("AX.ModLoader.", StringComparison.Ordinal))
                return true;

            // Local struct mutation (e.g. setting ZXCommandTarget.CellArea before ZXCommand.Execute) is strictly local stack/value data.
            if (decl.IsValueType)
                return true;

            // GUI controls & scene visual objects are client-local UI.
            if (ns == "ZX.GUI" || ns.StartsWith("ZX.GUI.", StringComparison.Ordinal)
                || ns == "DXVision.GUI" || ns.StartsWith("DXVision.GUI.", StringComparison.Ordinal))
                return true;

            reason = Loc.F("audit.write_field", decl.Name, fi.Name);
            return false;
        }

        private static bool IsSafeMethodCall(MethodBase callee, List<Assembly> selfAssemblies, out string reason, out bool isHighRisk, out bool isNonDetOnly)
        {
            reason = null;
            isHighRisk = false;
            isNonDetOnly = false;
            Type decl = callee.DeclaringType;
            if (decl == null)
                return true;

            // Dynamic reflection invocation / field mutation can bypass static analysis.
            if (typeof(MethodBase).IsAssignableFrom(decl) && callee.Name == "Invoke")
            {
                reason = Loc.T("audit.dyn_invoke");
                isHighRisk = true;
                return false;
            }
            if (typeof(FieldInfo).IsAssignableFrom(decl) && callee.Name.StartsWith("SetValue", StringComparison.Ordinal))
            {
                reason = Loc.T("audit.dyn_field");
                isHighRisk = true;
                return false;
            }
            if (typeof(PropertyInfo).IsAssignableFrom(decl) && callee.Name.StartsWith("SetValue", StringComparison.Ordinal))
            {
                reason = Loc.T("audit.dyn_prop");
                isHighRisk = true;
                return false;
            }

            // Unseeded System.Random / Parallel calls inside simulation mods are high-risk desync vectors
            // (pure client UI/audio mods without sim hooks/writes are exempt in PerformAudit).
            string declFull = decl.FullName ?? decl.Name;
            if ((declFull == "System.Random" && callee.IsConstructor && callee.GetParameters().Length == 0)
                || declFull == "System.Threading.Tasks.Parallel")
            {
                reason = Loc.F("audit.nondet_runtime", decl.Name, callee.Name);
                isHighRisk = true;
                isNonDetOnly = true;
                return false;
            }

            Assembly asm = decl.Assembly;
            if (selfAssemblies.Contains(asm) || !IsGameOrEngineAssembly(asm))
                return true;

            string ns = decl.Namespace ?? string.Empty;
            string fullName = decl.FullName ?? decl.Name;
            string mName = callee.Name;

            // AX.ModLoader config / translation / mod lifecycle APIs
            if (ns == "AX.ModLoader" || ns.StartsWith("AX.ModLoader.", StringComparison.Ordinal))
                return true;

            // Value types (Point, Rectangle, ZXCommandTarget, ZXResourcesCost structs)
            if (decl.IsValueType)
                return true;

            // Simulation RNG & Entity ID counters MUST NEVER be touched by asymmetric client mods
            if (fullName == "DXVision.DXRandom" || fullName == "DXVision.DXGuid" || fullName == "DXVision.DXEntityPool")
            {
                reason = Loc.F("audit.det_api", decl.Name, mName);
                isHighRisk = true;
                return false;
            }

            if (fullName == "DXVision.DXEntityTemplate" && mName == "CreateInstance")
            {
                reason = Loc.T("audit.entity_create");
                isHighRisk = true;
                return false;
            }

            if (fullName == "DXVision.DXGame" && (mName == "set_Paused" || mName == "set_GameSpeed"))
            {
                reason = Loc.F("audit.clock_mutate", mName);
                isHighRisk = true;
                return false;
            }

            // Pure GUI, Camera, Input, Audio, Logging, Math/Extension helpers, Local Selection, and 2D Scene visual overlays
            if (ns == "ZX.GUI" || ns.StartsWith("ZX.GUI.", StringComparison.Ordinal)
                || ns == "DXVision.GUI" || ns.StartsWith("DXVision.GUI.", StringComparison.Ordinal)
                || fullName == "DXVision.DXLog"
                || fullName == "DXVision.DXCamera"
                || fullName == "DXVision.DXSoundSystem"
                || fullName == "ZX.Systems.SysSoundSystem"
                || fullName == "DXVision.DXInputState"
                || fullName == "DXVision.DXMouseState"
                || fullName == "DXVision.DXScreenParameters"
                || fullName == "ZX.Components.CSelectable"
                || fullName == "DXVision.DXObject"
                || fullName == "DXVision.DXTextObject"
                || fullName == "DXVision.DXImage"
                || fullName == "DXVision.DXScene"
                || decl.Name.StartsWith("DXHelper_", StringComparison.Ordinal)
                || decl.Name.StartsWith("DXExtensions_", StringComparison.Ordinal))
            {
                return true;
            }

            // Standard intercepted command execution entry: TABCoopMod intercepts ZXCommand.Execute and broadcasts NetCommand!
            if (GameBridge.TypeZXCommand != null && (decl == GameBridge.TypeZXCommand || decl.IsSubclassOf(GameBridge.TypeZXCommand)))
            {
                if (mName == "Execute" || mName == "Get" || mName == "For")
                    return true;
                if (IsReadOnlyQueryMethodName(mName))
                    return true;

                reason = Loc.F("audit.bypass_cmd", decl.Name, mName);
                isHighRisk = true;
                return false;
            }

            // Allowed helper methods on ZXGame / DXGame / ZXSystem_GameLevel
            if (fullName == "ZX.ZXGame" || fullName == "DXVision.DXGame" || decl == GameBridge.TypeZXGame)
            {
                if (mName == "W"
                    || mName == "InvokeOnStartFrame"
                    || mName == "PlayMusic"
                    || mName == "PlaySound"
                    || mName.StartsWith("EntitiesOfType", StringComparison.Ordinal)
                    || mName.StartsWith("ComponentsOfType", StringComparison.Ordinal)
                    || IsReadOnlyQueryMethodName(mName))
                {
                    return true;
                }
                reason = Loc.F("audit.game_ctrl", decl.Name, mName);
                return false;
            }

            if (fullName == "ZX.Systems.ZXSystem_GameLevel" || decl == GameBridge.TypeZXSystemGameLevel)
            {
                if (mName == "ShowMessage"
                    || mName == "ShowWarning"
                    || mName == "VibrateCamera"
                    || mName == "SetCamera"
                    || mName == "SelectEntity"
                    || mName == "UnselectAll"
                    || IsReadOnlyQueryMethodName(mName))
                {
                    return true;
                }
                reason = Loc.F("audit.level_ctrl", decl.Name, mName);
                return false;
            }

            // For all other game/engine types (ZXLevelState, Entities, Components, Systems, DefaultParams):
            // allow strictly read-only getters and query methods; block any mutating call or constructor.
            if (!callee.IsConstructor && IsReadOnlyQueryMethodName(mName))
                return true;

            reason = Loc.F("audit.world_mutate", decl.Name, mName);
            return false;
        }

        private static bool IsReadOnlyQueryMethodName(string methodName)
        {
            if (string.IsNullOrEmpty(methodName))
                return false;
            if (methodName.IndexOf("Random", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;

            return methodName.StartsWith("get_", StringComparison.Ordinal)
                || methodName.StartsWith("Get", StringComparison.Ordinal)
                || methodName.StartsWith("TryGet", StringComparison.Ordinal)
                || methodName.StartsWith("Is", StringComparison.Ordinal)
                || methodName.StartsWith("Can", StringComparison.Ordinal)
                || methodName.StartsWith("Has", StringComparison.Ordinal)
                || methodName.StartsWith("Find", StringComparison.Ordinal)
                || methodName.StartsWith("Count", StringComparison.Ordinal)
                || methodName == "ToString";
        }

        private static SubModAuditRecord Allow(string id, string name, string version, string path, string reason, string contentDigestHex = null)
        {
            return new SubModAuditRecord
            {
                Id = id,
                Name = name,
                Version = version,
                ModPath = path,
                Safety = SubModSyncSafety.ClientSafe,
                RiskTier = SubModSyncRiskTier.None,
                Reason = reason,
                ContentDigestHex = contentDigestHex ?? string.Empty
            };
        }

        private static SubModAuditRecord Certified(string id, string name, string version, string path, string contentDigestHex, string reason, SubModSyncRiskTier tier = SubModSyncRiskTier.None)
        {
            return new SubModAuditRecord
            {
                Id = id,
                Name = name,
                Version = version,
                ModPath = path,
                Safety = SubModSyncSafety.CertifiedSynced,
                RiskTier = tier,
                Reason = reason,
                ContentDigestHex = contentDigestHex ?? string.Empty
            };
        }

        private static SubModAuditRecord WarnConfirm(string id, string name, string version, string path, string contentDigestHex, SubModSyncRiskTier tier, string reason)
        {
            return new SubModAuditRecord
            {
                Id = id,
                Name = name,
                Version = version,
                ModPath = path,
                Safety = SubModSyncSafety.SyncAffecting,
                RiskTier = tier,
                Reason = reason,
                ContentDigestHex = contentDigestHex ?? string.Empty
            };
        }

        private static string ComputeSubModDigestHex(string id, string version, string modPath, List<Assembly> modAssemblies)
        {
            ulong h = 14695981039346656037UL;
            h = MixDigestString(h, id ?? string.Empty);
            h = MixDigestString(h, version ?? string.Empty);

            bool hashedAnyFile = false;
            if (!string.IsNullOrEmpty(modPath) && Directory.Exists(modPath))
            {
                try
                {
                    var uniqueFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string name in new[] { "ModInfo.xml", "manifest.json", "ModInfo.json" })
                    {
                        string p = Path.Combine(modPath, name);
                        if (File.Exists(p))
                            uniqueFiles.Add(Path.GetFullPath(p));
                    }
                    foreach (string pattern in new[] { "*.dat", "*.dxprj", "*.zxlvl", "*.dxlevel", "*.dll" })
                    {
                        string[] matches = Directory.GetFiles(modPath, pattern, SearchOption.AllDirectories);
                        for (int i = 0; i < matches.Length; i++)
                            uniqueFiles.Add(Path.GetFullPath(matches[i]));
                    }
                    var files = new List<string>(uniqueFiles);
                    files.Sort(StringComparer.OrdinalIgnoreCase);

                    string rootPrefix = Path.GetFullPath(modPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    byte[] buf = new byte[8192];
                    for (int i = 0; i < files.Count; i++)
                    {
                        string full = Path.GetFullPath(files[i]);
                        string rel = full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)
                            ? full.Substring(rootPrefix.Length).Replace('\\', '/')
                            : Path.GetFileName(full);
                        h = MixDigestString(h, rel);
                        using (var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        {
                            int n;
                            while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                            {
                                for (int k = 0; k < n; k++)
                                {
                                    h ^= buf[k];
                                    h *= 1099511628211UL;
                                }
                            }
                        }
                        hashedAnyFile = true;
                    }
                }
                catch { }
            }

            if (!hashedAnyFile && modAssemblies != null)
            {
                for (int i = 0; i < modAssemblies.Count; i++)
                {
                    Assembly a = modAssemblies[i];
                    if (a == null) continue;
                    h = MixDigestString(h, a.FullName ?? string.Empty);
                    try
                    {
                        string loc = a.Location;
                        if (!string.IsNullOrEmpty(loc) && File.Exists(loc))
                        {
                            byte[] buf = new byte[8192];
                            using (var fs = new FileStream(loc, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                            {
                                int n;
                                while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                                {
                                    for (int k = 0; k < n; k++)
                                    {
                                        h ^= buf[k];
                                        h *= 1099511628211UL;
                                    }
                                }
                            }
                        }
                    }
                    catch { }
                }
            }

            return h.ToString("X16");
        }

        private static ulong MixDigestString(ulong h, string text)
        {
            if (!string.IsNullOrEmpty(text))
            {
                for (int i = 0; i < text.Length; i++)
                {
                    char c = text[i];
                    h ^= (byte)(c & 0xFF);
                    h *= 1099511628211UL;
                    h ^= (byte)(c >> 8);
                    h *= 1099511628211UL;
                }
            }
            h ^= 0xFF;
            h *= 1099511628211UL;
            return h;
        }
    }
}
