using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using DXVision;
using TABCoopMod.Localization;
using TABCoopMod.Networking;

namespace TABCoopMod.Core
{
    public enum SyncPlatformKind : byte
    {
        WindowsX64 = 0,
        WineOrProton = 1,
        Arm64Emulated = 2
    }

    public enum RoomSyncRiskLevel : byte
    {
        Low = 0,
        Info = 1,
        Elevated = 2,
        High = 3
    }

    [Flags]
    public enum RuntimeEnvFlags : byte
    {
        None = 0,
        Fma3Enabled = 1 << 0,
        IsModLoader = 1 << 1,
        HasTierBMod = 1 << 2,
        HasTierCMod = 1 << 3,
        HasCertifiedRules = 1 << 4
    }

    public struct RuntimeEnvFingerprint : IEquatable<RuntimeEnvFingerprint>
    {
        public SyncPlatformKind PlatformKind;
        public RuntimeEnvFlags Flags;
        public ulong CoreMathHash;
        public ulong TransMathHash;

        public bool Fma3Enabled => (Flags & RuntimeEnvFlags.Fma3Enabled) != 0;
        public bool IsModLoader => (Flags & RuntimeEnvFlags.IsModLoader) != 0;
        public bool HasTierBMod => (Flags & RuntimeEnvFlags.HasTierBMod) != 0;
        public bool HasTierCMod => (Flags & RuntimeEnvFlags.HasTierCMod) != 0;
        public bool HasCertifiedRules => (Flags & RuntimeEnvFlags.HasCertifiedRules) != 0;

        public void Write(BinaryWriter w)
        {
            w.Write((byte)PlatformKind);
            w.Write((byte)Flags);
            w.Write(CoreMathHash);
            w.Write(TransMathHash);
        }

        public static RuntimeEnvFingerprint Read(BinaryReader r)
        {
            return new RuntimeEnvFingerprint
            {
                PlatformKind = (SyncPlatformKind)r.ReadByte(),
                Flags = (RuntimeEnvFlags)r.ReadByte(),
                CoreMathHash = r.ReadUInt64(),
                TransMathHash = r.ReadUInt64()
            };
        }

        public string FormatPlatformLabel()
        {
            switch (PlatformKind)
            {
                case SyncPlatformKind.WineOrProton:
                    return Loc.T("risk.plat_proton");
                case SyncPlatformKind.Arm64Emulated:
                    return Loc.T("risk.plat_arm64");
                default:
                    return Loc.T("risk.plat_win64");
            }
        }

        public string FormatShortTag()
        {
            string plat = FormatPlatformLabel();
            string fma = Fma3Enabled ? "FMA3" : "No-FMA3";
            string rt = IsModLoader ? "ModLoader" : Loc.T("risk.rt_vanilla");
            return $"{plat} · {rt} · {fma}";
        }

        public bool Equals(RuntimeEnvFingerprint other)
        {
            return PlatformKind == other.PlatformKind
                && Flags == other.Flags
                && CoreMathHash == other.CoreMathHash
                && TransMathHash == other.TransMathHash;
        }

        public override bool Equals(object obj) => obj is RuntimeEnvFingerprint other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int h = (int)PlatformKind * 397 ^ (int)Flags;
                h = (h * 397) ^ CoreMathHash.GetHashCode();
                h = (h * 397) ^ TransMathHash.GetHashCode();
                return h;
            }
        }
    }

    public sealed class RoomSyncRiskReport
    {
        public RoomSyncRiskLevel Level { get; set; }
        public string LevelBadge { get; set; } = string.Empty;
        public string Headline { get; set; } = string.Empty;
        public string CompactSummary { get; set; } = string.Empty;
        public string BannerNotice { get; set; } = string.Empty;
        public string FullDetailText { get; set; } = string.Empty;
        public bool HasCrossPlatform { get; set; }
        public bool HasCoreMathMismatch { get; set; }
        public bool HasTransMathMismatch { get; set; }
        public bool HasTierCMod { get; set; }
        public bool HasTierBMod { get; set; }
    }

    /// <summary>
    /// Lightweight (< 1ms) once-per-process runtime environment & math-CRT fingerprint probe
    /// plus deterministic room-wide sync risk evaluator shown in the co-op waiting room.
    /// </summary>
    public static class RuntimeSyncEnvProbe
    {
        private const ushort ImageFileMachineArm64 = 0xAA64;

        private static readonly object _initLock = new object();
        private static bool _initialized;
        private static SyncPlatformKind _cachedPlatform;
        private static bool _cachedFma3Enabled;
        private static ulong _cachedCoreMathHash;
        private static ulong _cachedTransMathHash;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool IsWow64Process2(IntPtr hProcess, out ushort pProcessMachine, out ushort pNativeMachine);

        [DllImport("ucrtbase_clr0400.dll", EntryPoint = "_get_FMA3_enable", CallingConvention = CallingConvention.Cdecl)]
        private static extern int ClrGetFma3Enable();

        private static void EnsureInitialized()
        {
            if (_initialized) return;
            lock (_initLock)
            {
                if (_initialized) return;
                _cachedPlatform = DetectPlatformKind();
                _cachedFma3Enabled = DetectFma3Enabled();
                _cachedCoreMathHash = ComputeCoreMathHash();
                _cachedTransMathHash = ComputeTransMathHash();
                ApplyOptionalTestOverride();
                _initialized = true;
            }
        }

        private static SyncPlatformKind DetectPlatformKind()
        {
            try
            {
                IntPtr ntdll = GetModuleHandle("ntdll.dll");
                if (ntdll != IntPtr.Zero && GetProcAddress(ntdll, "wine_get_version") != IntPtr.Zero)
                    return SyncPlatformKind.WineOrProton;
            }
            catch { }

            try
            {
                if (IsWow64Process2(GetCurrentProcess(), out _, out ushort nativeMachine)
                    && nativeMachine == ImageFileMachineArm64)
                {
                    return SyncPlatformKind.Arm64Emulated;
                }
            }
            catch { }

            try
            {
                string arch = Environment.GetEnvironmentVariable("PROCESSOR_ARCHITEW6432")
                    ?? Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE")
                    ?? string.Empty;
                if (arch.IndexOf("ARM64", StringComparison.OrdinalIgnoreCase) >= 0)
                    return SyncPlatformKind.Arm64Emulated;
            }
            catch { }

            return SyncPlatformKind.WindowsX64;
        }

        private static bool DetectFma3Enabled()
        {
            try
            {
                return ClrGetFma3Enable() != 0;
            }
            catch
            {
                return false;
            }
        }

        private static ulong Mix64(ulong h, ulong v)
        {
            h ^= v;
            h *= 1099511628211UL;
            return h;
        }

        private static unsafe uint FloatBits(float f) => *(uint*)&f;
        private static ulong DoubleBits(double d) => (ulong)BitConverter.DoubleToInt64Bits(d);

        /// <summary>
        /// Computes a 64-bit FNV-1a fingerprint over DXMath lookup tables (Sin/Cos/Atan2) plus
        /// representative hardware Sqrt/Sin/Cos/Atan2 evaluations used by combat & movement code.
        /// </summary>
        internal static ulong ComputeCoreMathHash()
        {
            ulong h = 14695981039346656037UL;

            // Sample DXMath float LUTs (including angles closest to float tie points: 90, 161, 180, 270, 289)
            try
            {
                int[] sampleAngles = { 0, 15, 30, 45, 60, 90, 120, 135, 161, 180, 210, 225, 270, 289, 315, 359 };
                for (int i = 0; i < sampleAngles.Length; i++)
                {
                    int a = sampleAngles[i];
                    h = Mix64(h, FloatBits(DXMath.Sin(a)));
                    h = Mix64(h, FloatBits(DXMath.Cos(a)));
                }
                float[] atanPairs = { 0f, 1f, 1f, 1f, 0.37f, 0.89f, -0.73f, 0.41f, 0.19f, -0.97f };
                for (int i = 0; i < atanPairs.Length; i += 2)
                {
                    h = Mix64(h, FloatBits(DXMath.Atan2(atanPairs[i], atanPairs[i + 1])));
                }
            }
            catch { }

            // Representative IEEE-754 Sqrt + .NET Math.Sin/Cos/Atan2 probes
            double[] vals = { 0.13, 0.7853981633974483, 1.23456789, 2.718281828, 3.141592653589793, 7.5, 42.125, 1024.375 };
            for (int i = 0; i < vals.Length; i++)
            {
                double x = vals[i];
                h = Mix64(h, DoubleBits(Math.Sqrt(x)));
                h = Mix64(h, DoubleBits(Math.Sin(x)));
                h = Mix64(h, DoubleBits(Math.Cos(x)));
                h = Mix64(h, DoubleBits(Math.Atan2(x - 2.0, x + 0.5)));
            }
            return h;
        }

        /// <summary>
        /// Computes a 64-bit FNV-1a fingerprint over Math.Pow / Math.Exp / Math.Log (the CRT functions
        /// that empirically vary by 1 double ULP across FMA3=1 vs FMA3=0 or alternative libm builds).
        /// </summary>
        internal static ulong ComputeTransMathHash()
        {
            ulong h = 14695981039346656037UL;
            double[] xs = { 0.001, 0.13, 0.37, 0.83, 1.47, 2.91, 5.19, 11.73 };
            double[] ys = { 1.0 / 12.0, -0.43, 0.37, 1.29, -0.71, 0.63, -0.19, 0.85 };
            for (int i = 0; i < xs.Length; i++)
            {
                h = Mix64(h, DoubleBits(Math.Pow(xs[i], ys[i])));
                h = Mix64(h, DoubleBits(Math.Exp(-xs[i] * 0.25)));
                h = Mix64(h, DoubleBits(Math.Log(xs[i] + 0.001)));
            }
            return h;
        }

        private static void ApplyOptionalTestOverride()
        {
            string spec = Environment.GetEnvironmentVariable("TABCOOP_TEST_ENV_PROFILE");
            if (string.IsNullOrWhiteSpace(spec)) return;
            string low = spec.Trim().ToLowerInvariant();
            if (low.Contains("proton") || low.Contains("wine"))
                _cachedPlatform = SyncPlatformKind.WineOrProton;
            else if (low.Contains("arm64"))
                _cachedPlatform = SyncPlatformKind.Arm64Emulated;
            if (low.Contains("fma0"))
            {
                _cachedFma3Enabled = false;
                _cachedTransMathHash ^= 0x5A5A5A5A5A5A5A5AUL;
            }
            if (low.Contains("core_diff"))
            {
                _cachedCoreMathHash ^= 0xA5A5A5A5A5A5A5A5UL;
            }
        }

        public static RuntimeEnvFingerprint CaptureLocalFingerprint(
            bool isModLoader,
            bool hasTierB,
            bool hasTierC,
            bool hasCertifiedRules)
        {
            EnsureInitialized();
            RuntimeEnvFlags flags = RuntimeEnvFlags.None;
            if (_cachedFma3Enabled) flags |= RuntimeEnvFlags.Fma3Enabled;
            if (isModLoader) flags |= RuntimeEnvFlags.IsModLoader;
            if (hasTierB) flags |= RuntimeEnvFlags.HasTierBMod;
            if (hasTierC) flags |= RuntimeEnvFlags.HasTierCMod;
            if (hasCertifiedRules) flags |= RuntimeEnvFlags.HasCertifiedRules;
            return new RuntimeEnvFingerprint
            {
                PlatformKind = _cachedPlatform,
                Flags = flags,
                CoreMathHash = _cachedCoreMathHash,
                TransMathHash = _cachedTransMathHash
            };
        }

        /// <summary>
        /// Pure, unit-testable room-wide sync risk evaluator combining version mismatch,
        /// peer OS/translation layers, CRT math probe hashes, physics lockstep mode, and
        /// audited ModLoader sub-mod risk tiers.
        /// </summary>
        public static RoomSyncRiskReport EvaluateRoomRisk(
            IReadOnlyList<PeerInfo> peers,
            IReadOnlyDictionary<byte, RuntimeEnvFingerprint> peerEnvs,
            bool experimentalPhysicsOverride,
            bool experimentalParallelLogic,
            bool hasVersionMismatch,
            string versionMismatchSummary,
            bool hasUnconfirmedMods,
            bool hasConfirmedMods,
            IReadOnlyList<SubModAuditRecord> localAudits)
        {
            var report = new RoomSyncRiskReport();

            // Inspect all known peer environments (ordered by PlayerId for stable display)
            var envList = new List<(byte PlayerId, string Name, RuntimeEnvFingerprint Env)>();
            if (peers != null && peers.Count > 0)
            {
                for (int i = 0; i < peers.Count; i++)
                {
                    var p = peers[i];
                    if (p == null) continue;
                    if (peerEnvs != null && peerEnvs.TryGetValue(p.PlayerId, out var env))
                        envList.Add((p.PlayerId, string.IsNullOrEmpty(p.PlayerName) ? $"P{p.PlayerId}" : p.PlayerName, env));
                }
            }
            if (envList.Count == 0 && peerEnvs != null && peerEnvs.Count > 0)
            {
                foreach (var kv in peerEnvs)
                    envList.Add((kv.Key, $"P{kv.Key}", kv.Value));
            }
            envList.Sort((a, b) => a.PlayerId.CompareTo(b.PlayerId));

            var nonWinPeers = new List<string>();
            bool anyTierB = false;
            bool anyTierC = false;
            bool anyCertified = false;
            bool coreDiff = false;
            bool transDiff = false;
            bool fmaMixed = false;

            ulong firstCore = 0UL, firstTrans = 0UL;
            bool firstFma = false;
            bool hasBaseline = false;

            for (int i = 0; i < envList.Count; i++)
            {
                var item = envList[i];
                var e = item.Env;
                if (e.PlatformKind != SyncPlatformKind.WindowsX64)
                    nonWinPeers.Add($"P{item.PlayerId} {item.Name} ({e.FormatPlatformLabel()})");
                if (e.HasTierBMod) anyTierB = true;
                if (e.HasTierCMod) anyTierC = true;
                if (e.HasCertifiedRules) anyCertified = true;

                if (!hasBaseline)
                {
                    hasBaseline = true;
                    firstCore = e.CoreMathHash;
                    firstTrans = e.TransMathHash;
                    firstFma = e.Fma3Enabled;
                }
                else
                {
                    if (e.CoreMathHash != 0UL && firstCore != 0UL && e.CoreMathHash != firstCore)
                        coreDiff = true;
                    if (e.TransMathHash != 0UL && firstTrans != 0UL && e.TransMathHash != firstTrans)
                        transDiff = true;
                    if (e.Fma3Enabled != firstFma)
                        fmaMixed = true;
                }
            }

            // Also incorporate local audited sub-mods so local Tier B/C mods are reflected even before peers join
            var tierCMods = new List<SubModAuditRecord>();
            var tierBMods = new List<SubModAuditRecord>();
            var certMods = new List<SubModAuditRecord>();
            var safeMods = new List<SubModAuditRecord>();
            if (localAudits != null)
            {
                for (int i = 0; i < localAudits.Count; i++)
                {
                    var a = localAudits[i];
                    if (a == null) continue;
                    if (a.Safety == SubModSyncSafety.SyncAffecting)
                    {
                        if (a.RiskTier == SubModSyncRiskTier.TierB_LogicDll)
                        {
                            anyTierB = true;
                            tierBMods.Add(a);
                        }
                        else
                        {
                            anyTierC = true;
                            tierCMods.Add(a);
                        }
                    }
                    else if (a.Safety == SubModSyncSafety.CertifiedSynced)
                    {
                        anyCertified = true;
                        certMods.Add(a);
                    }
                    else
                    {
                        safeMods.Add(a);
                    }
                }
            }

            report.HasCrossPlatform = nonWinPeers.Count > 0;
            report.HasCoreMathMismatch = coreDiff;
            report.HasTransMathMismatch = transDiff;
            report.HasTierCMod = anyTierC;
            report.HasTierBMod = anyTierB;

            // Determine overall risk level & concise actionable reasons
            var summaryBullets = new List<string>();
            var bannerTags = new List<string>();

            if (hasVersionMismatch)
            {
                report.Level = RoomSyncRiskLevel.High;
                report.LevelBadge = Loc.T("risk.lvl_high");
                report.Headline = Loc.T("risk.head_ver_mismatch");
                summaryBullets.Add(string.IsNullOrEmpty(versionMismatchSummary)
                    ? Loc.T("risk.sum_ver_mismatch")
                    : versionMismatchSummary);
            }
            else if (anyTierC || coreDiff)
            {
                report.Level = RoomSyncRiskLevel.High;
                report.LevelBadge = Loc.T("risk.lvl_high");
                if (coreDiff && anyTierC)
                    report.Headline = Loc.T("risk.head_high_both");
                else if (coreDiff)
                    report.Headline = Loc.T("risk.head_core_math");
                else
                    report.Headline = hasConfirmedMods && !hasUnconfirmedMods
                        ? Loc.T("risk.head_tier_c_confirmed")
                        : Loc.T("risk.head_tier_c");

                if (coreDiff)
                {
                    summaryBullets.Add(Loc.T("risk.sum_core_math"));
                    bannerTags.Add(Loc.T("risk.tag_core_math"));
                }
                if (anyTierC)
                {
                    summaryBullets.Add(Loc.T("risk.sum_tier_c"));
                    bannerTags.Add(Loc.T("risk.tag_tier_c"));
                }
                if (report.HasCrossPlatform)
                {
                    summaryBullets.Add(Loc.F("risk.sum_cross_plat", string.Join(", ", nonWinPeers)));
                    bannerTags.Add(Loc.T("risk.tag_cross_plat"));
                }
            }
            else if (report.HasCrossPlatform || anyTierB)
            {
                report.Level = RoomSyncRiskLevel.Elevated;
                report.LevelBadge = Loc.T("risk.lvl_elevated");
                if (report.HasCrossPlatform && anyTierB)
                    report.Headline = Loc.T("risk.head_elev_both");
                else if (report.HasCrossPlatform)
                    report.Headline = Loc.T("risk.head_cross_plat");
                else
                    report.Headline = hasConfirmedMods && !hasUnconfirmedMods
                        ? Loc.T("risk.head_tier_b_confirmed")
                        : Loc.T("risk.head_tier_b");

                if (report.HasCrossPlatform)
                {
                    summaryBullets.Add(Loc.F("risk.sum_cross_plat", string.Join(", ", nonWinPeers)));
                    bannerTags.Add(Loc.F("risk.tag_cross_plat_peers", string.Join(", ", nonWinPeers)));
                }
                if (anyTierB)
                {
                    summaryBullets.Add(transDiff
                        ? Loc.T("risk.sum_tier_b_fma")
                        : Loc.T("risk.sum_tier_b"));
                    bannerTags.Add(Loc.T("risk.tag_tier_b"));
                }
            }
            else if (!experimentalPhysicsOverride)
            {
                report.Level = RoomSyncRiskLevel.Info;
                report.LevelBadge = Loc.T("risk.lvl_info");
                report.Headline = Loc.T("risk.head_vanilla_phys");
                summaryBullets.Add(Loc.T("risk.sum_vanilla_phys"));
                if (anyCertified)
                    summaryBullets.Add(Loc.T("risk.sum_cert_rules"));
            }
            else
            {
                report.Level = RoomSyncRiskLevel.Low;
                report.LevelBadge = Loc.T("risk.lvl_low");
                report.Headline = Loc.T("risk.head_optimal");
                summaryBullets.Add(experimentalParallelLogic
                    ? Loc.T("risk.sum_optimal_full")
                    : Loc.T("risk.sum_optimal_phys"));
                if (fmaMixed || transDiff)
                    summaryBullets.Add(Loc.T("risk.sum_fma_benign"));
                else if (anyCertified)
                    summaryBullets.Add(Loc.T("risk.sum_cert_rules"));
            }

            // Cap primary diagnostic lines to 2, then append compact peer-env & math/recovery strip
            if (summaryBullets.Count > 2)
                summaryBullets.RemoveRange(2, summaryBullets.Count - 2);
            if (envList.Count > 0)
            {
                var pTags = new List<string>(envList.Count);
                for (int i = 0; i < envList.Count; i++)
                {
                    var item = envList[i];
                    string fma = item.Env.Fma3Enabled ? "FMA3" : "No-FMA3";
                    pTags.Add($"P{item.PlayerId} {item.Env.FormatPlatformLabel()}({fma})");
                }
                summaryBullets.Add(Loc.F("risk.card_peers", string.Join(" | ", pTags)));
                string recLabel = experimentalPhysicsOverride ? Loc.T("risk.card_rec_det") : Loc.T("risk.card_rec_van");
                string mathLine = envList.Count < 2
                    ? Loc.F("risk.card_math_wait", recLabel)
                    : (coreDiff ? Loc.F("risk.card_math_diff", recLabel) : Loc.F("risk.card_math_ok", recLabel));
                summaryBullets.Add(mathLine);
            }
            report.CompactSummary = string.Join("\n", summaryBullets);

            if (bannerTags.Count > 0 && !hasVersionMismatch)
                report.BannerNotice = Loc.F("risk.banner_prefix", string.Join(" · ", bannerTags));

            // Build structured full detail dialog text
            var sb = new StringBuilder(512);
            sb.Append(Loc.F("risk.dlg_overall", report.LevelBadge, report.Headline)).Append("\n\n");

            sb.Append(Loc.T("risk.dlg_sec_engine")).Append('\n');
            sb.Append("• ").Append(experimentalPhysicsOverride
                ? Loc.T("risk.dlg_phys_det")
                : Loc.T("risk.dlg_phys_vanilla")).Append('\n');
            sb.Append("• ").Append(experimentalParallelLogic
                ? Loc.T("risk.dlg_par_on")
                : Loc.T("risk.dlg_par_off")).Append('\n');

            if (envList.Count > 0)
            {
                sb.Append('\n').Append(Loc.T("risk.dlg_sec_peers")).Append('\n');
                for (int i = 0; i < envList.Count; i++)
                {
                    var item = envList[i];
                    sb.Append("• P").Append(item.PlayerId).Append(' ').Append(item.Name)
                      .Append(": ").Append(item.Env.FormatShortTag()).Append('\n');
                }
                if (envList.Count >= 2)
                {
                    sb.Append("• ").Append(coreDiff ? Loc.T("risk.dlg_core_diff") : Loc.T("risk.dlg_core_ok")).Append('\n');
                    if (transDiff || fmaMixed)
                        sb.Append("• ").Append(anyTierB || anyTierC ? Loc.T("risk.dlg_trans_diff_mods") : Loc.T("risk.dlg_trans_diff_benign")).Append('\n');
                    else
                        sb.Append("• ").Append(Loc.T("risk.dlg_trans_ok")).Append('\n');
                }
                else
                {
                    sb.Append("• ").Append(Loc.T("risk.dlg_waiting_peer")).Append('\n');
                }
            }

            if (tierCMods.Count > 0 || tierBMods.Count > 0 || certMods.Count > 0 || safeMods.Count > 0)
            {
                sb.Append('\n').Append(Loc.T("risk.dlg_sec_mods")).Append('\n');
                AppendModGroup(sb, tierCMods, Loc.T("audit.tier_c_tag"));
                AppendModGroup(sb, tierBMods, Loc.T("audit.tier_b_tag"));
                AppendModGroup(sb, certMods, Loc.T("risk.mod_cert_tag"));
                AppendModGroup(sb, safeMods, Loc.T("risk.mod_safe_tag"));
            }

            sb.Append('\n').Append(Loc.T("risk.dlg_footer"));
            report.FullDetailText = sb.ToString().TrimEnd();
            return report;
        }

        private static void AppendModGroup(StringBuilder sb, List<SubModAuditRecord> mods, string tag)
        {
            for (int i = 0; i < mods.Count; i++)
            {
                var m = mods[i];
                sb.Append("• [").Append(tag).Append("] ").Append(m.Name).Append(" v").Append(m.Version);
                if (!string.IsNullOrEmpty(m.Reason))
                    sb.Append(" — ").Append(m.Reason);
                sb.Append('\n');
            }
        }
    }
}
