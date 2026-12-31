using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using TABCoopMod.Core;

namespace TABCoopMod.Determinism
{
    /// <summary>
    /// Detects hybrid CPU topologies (Intel Meteor Lake / Arrow Lake 3-tier OR Windows 11
    /// 2-EfficiencyClass split-LLC P+E+LPE, Intel 12-14th Gen 2-tier P+E, AMD Zen+Zen-c)
    /// using Windows GetSystemCpuSetInformation.
    ///
    /// Deliberately holds ZERO compile-time references to DXVision.dll so ModLogger.WriterLoop()
    /// can safely call ApplyLowPriorityBackgroundHint() during AppDomain bootstrap before
    /// TheyAreBillions.exe / DXVision.dll are loaded.
    ///
    /// Cross-device safety guarantees:
    /// - NEVER filters out dynamically Parked cores (Windows Core Parking is transient at idle launch;
    ///   filtering them would permanently ban the game from P/E-cores on Balanced laptops & X3D CPUs).
    /// - Homogeneous CPUs (single EfficiencyClass) receive NO CPU-set restrictions at all.
    /// - 2-tier non-LPE hybrid CPUs (Intel 12-14th Gen desktop, AMD Strix Point, Intel Lunar Lake)
    ///   NEVER exclude E-cores or Zen5c cores.
    /// - ONLY SoC-tile LP-E cores (lowest tier on 3+ tier hybrid CPUs, OR a small 1..4-LP off-primary-LLC
    ///   subset on a 2-tier hybrid CPU that ALSO has Compute-Tile E-cores sharing the P-core L3, with >=8
    ///   Compute-Tile logical CPUs remaining) are excluded from the process default CPU set.
    /// - TABCOOP_DISABLE_HYBRID_OPT=1 cleanly short-circuits BEFORE any P/Invoke or CPU-set mutation.
    /// </summary>
    internal static class HybridCpuTopology
    {
        internal struct CpuSetRecord
        {
            public uint Id;
            public ushort Group;
            public byte LogicalProcessorIndex;
            public byte CoreIndex;
            public byte LastLevelCacheIndex;
            public byte EfficiencyClass;
            public byte SchedulingClass;
            public bool Parked;
        }

        internal sealed class TopologyProfile
        {
            public bool Supported;
            public bool IsHybrid;
            public bool HasSocLpeCores;
            public int DistinctEfficiencyClasses;
            public int TotalLogicalCount;
            public int TotalPhysicalCount;
            public int ParkedDiagnosticCount;
            public int PCoreLogicalCount;
            public int PCorePhysicalCount;
            public int ComputeECoreLogicalCount;
            public int ComputeECorePhysicalCount;
            public int SocLpeLogicalCount;
            public int RecommendedRenderNCores;
            public uint[] PCoreCpuSetIds = Array.Empty<uint>();
            public uint[] ComputeTileCpuSetIds = Array.Empty<uint>();
            public uint[] SocLpeCpuSetIds = Array.Empty<uint>();
        }

        private const int CpuSetInformationType = 0;

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSystemCpuSetInformation(
            IntPtr Information,
            uint BufferLength,
            out uint ReturnedLength,
            IntPtr Process,
            uint Flags);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetProcessDefaultCpuSets(
            IntPtr Process,
            uint[] CpuSetIds,
            uint CpuSetIdCount);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetThreadSelectedCpuSets(
            IntPtr Thread,
            uint[] CpuSetIds,
            uint CpuSetIdCount);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentThread();

        private static readonly object _initLock = new object();
        private static volatile TopologyProfile _profile;
        private static volatile bool _processConfigured;
        private static volatile bool _disabledChecked;
        private static volatile bool _disabledByEnv;

        internal static bool IsDisabledByEnv
        {
            get
            {
                if (_disabledChecked) return _disabledByEnv;
                lock (_initLock)
                {
                    if (!_disabledChecked)
                    {
                        _disabledByEnv = string.Equals(
                            Environment.GetEnvironmentVariable("TABCOOP_DISABLE_HYBRID_OPT")?.Trim(),
                            "1",
                            StringComparison.Ordinal);
                        _disabledChecked = true;
                    }
                    return _disabledByEnv;
                }
            }
        }

        /// <summary>Test-only reset hook so unit tests can toggle TABCOOP_DISABLE_HYBRID_OPT cleanly.</summary>
        internal static void ResetCachedStateForTests()
        {
            lock (_initLock)
            {
                _profile = null;
                _processConfigured = false;
                _disabledChecked = false;
                _disabledByEnv = false;
            }
        }

        public static TopologyProfile Current
        {
            get
            {
                var p = _profile;
                if (p != null) return p;
                lock (_initLock)
                {
                    if (_profile != null) return _profile;
                    if (IsDisabledByEnv)
                    {
                        _profile = AnalyzeCpuSets(null);
                        return _profile;
                    }
                    _profile = ProbeCurrentSystem();
                    return _profile;
                }
            }
        }

        /// <summary>
        /// Pure topology classifier separated from P/Invoke so unit tests can exhaustively verify
        /// Ryzen 9600X / 7800X3D / 9950X, Intel 13600K / 14900K, Intel Meteor Lake 155H (both 3-tier
        /// and Windows 11 2-EfficiencyClass split-LLC), Intel Lunar Lake 4P+4LPE, AMD Strix Point,
        /// multi-group >64-core servers, dynamically parked cores, and null/Proton fallbacks.
        /// </summary>
        internal static TopologyProfile AnalyzeCpuSets(CpuSetRecord[] records)
        {
            var prof = new TopologyProfile();
            if (records == null || records.Length == 0)
            {
                int fallbackLogical = Math.Max(1, Environment.ProcessorCount);
                prof.Supported = false;
                prof.TotalLogicalCount = fallbackLogical;
                prof.TotalPhysicalCount = fallbackLogical;
                prof.RecommendedRenderNCores = fallbackLogical > 12 ? 12 : fallbackLogical;
                return prof;
            }

            // CRITICAL: NEVER exclude dynamically Parked cores! Windows Core Parking is transient
            // during idle process launch (Balanced/Battery laptops & X3D CPUs); dropping parked cores
            // would permanently ban the game from P/E-cores even after Windows unparks them under load.
            int total = records.Length;
            int parkedCount = 0;
            var effSet = new SortedSet<byte>();
            var allPhysCores = new HashSet<int>();
            for (int i = 0; i < total; i++)
            {
                if (records[i].Parked) parkedCount++;
                effSet.Add(records[i].EfficiencyClass);
                allPhysCores.Add((records[i].Group << 16) | records[i].CoreIndex);
            }

            byte minEff = effSet.Min;
            byte maxEff = effSet.Max;
            int distinctEff = effSet.Count;

            prof.Supported = true;
            prof.TotalLogicalCount = total;
            prof.TotalPhysicalCount = Math.Max(1, allPhysCores.Count);
            prof.ParkedDiagnosticCount = parkedCount;
            prof.DistinctEfficiencyClasses = distinctEff;
            prof.IsHybrid = distinctEff >= 2;

            if (!prof.IsHybrid)
            {
                var allIds = new uint[total];
                for (int i = 0; i < total; i++) allIds[i] = records[i].Id;
                prof.PCoreLogicalCount = total;
                prof.PCorePhysicalCount = prof.TotalPhysicalCount;
                prof.PCoreCpuSetIds = allIds;
                prof.ComputeTileCpuSetIds = allIds;
                // Monotonic cap: <=12T homogeneous CPUs (e.g. 6C/12T Ryzen 9600X) stay 100% untouched;
                // 8C/16T and 16C/32T+ cap monotonically at 12 to avoid excessive per-frame Task allocations.
                prof.RecommendedRenderNCores = total > 12 ? 12 : total;
                return prof;
            }

            // Determine the primary LLC (Compute Tile shared L3) used by the fastest (P-core) tier.
            var pCoreLlcSet = new HashSet<int>();
            var pCorePhysSet = new HashSet<int>();
            var pCoreIds = new List<uint>(total);
            for (int i = 0; i < total; i++)
            {
                var r = records[i];
                if (r.EfficiencyClass == maxEff)
                {
                    pCoreIds.Add(r.Id);
                    pCorePhysSet.Add((r.Group << 16) | r.CoreIndex);
                    pCoreLlcSet.Add((r.Group << 16) | r.LastLevelCacheIndex);
                }
            }

            // Detect SoC-tile LP-E cores across BOTH Windows 11 Meteor Lake / Arrow Lake reporting modes:
            //  Mode A (3+ distinct EfficiencyClasses: P > E > LP-E):
            //      Exclude lowest tier when off-primary-LLC or <=4 LPs with >=8 Compute-Tile LPs remaining.
            //  Mode B (2 distinct EfficiencyClasses: P=1, both Compute-E and SoC-LPE report Eff=0):
            //      Exclude ONLY the small off-primary-LLC subset (1..4 LPs) of minEff when minEff ALSO
            //      has on-primary-LLC Compute E-cores (>0) and >=8 Compute-Tile LPs remain.
            //      This catches real Windows 11 Meteor Lake 155H (6P/12T LLC=0 + 8E/8T LLC=0 + 2LPE/2T LLC=1)
            //      while guaranteeing ZERO false positives on:
            //        - Intel 12-14th Gen desktop (0 off-LLC minEff cores)
            //        - AMD Strix Point 4P+8c (0 on-primary-LLC minEff cores AND 16 off-LLC > 4)
            //        - Intel Lunar Lake 4P+4LPE (0 on-primary-LLC minEff cores AND only 4 Compute-Tile LPs < 8)
            var socLpeIds = new List<uint>(4);
            var computeTileIds = new List<uint>(total);
            var computeEPhysSet = new HashSet<int>();
            int computeELogical = 0;

            if (distinctEff >= 3)
            {
                int candidateLpe = 0;
                bool candidateOffPrimaryLlc = false;
                for (int i = 0; i < total; i++)
                {
                    var r = records[i];
                    if (r.EfficiencyClass == minEff)
                    {
                        candidateLpe++;
                        int llcKey = (r.Group << 16) | r.LastLevelCacheIndex;
                        if (!pCoreLlcSet.Contains(llcKey))
                            candidateOffPrimaryLlc = true;
                    }
                }

                bool excludeLowestTier = candidateLpe > 0
                    && (total - candidateLpe) >= 8
                    && (candidateOffPrimaryLlc || candidateLpe <= 4);

                for (int i = 0; i < total; i++)
                {
                    var r = records[i];
                    if (excludeLowestTier && r.EfficiencyClass == minEff)
                    {
                        socLpeIds.Add(r.Id);
                    }
                    else
                    {
                        computeTileIds.Add(r.Id);
                        if (r.EfficiencyClass != maxEff)
                        {
                            computeELogical++;
                            computeEPhysSet.Add((r.Group << 16) | r.CoreIndex);
                        }
                    }
                }
            }
            else
            {
                int minEffOnPrimaryLlc = 0;
                int minEffOffPrimaryLlc = 0;
                for (int i = 0; i < total; i++)
                {
                    var r = records[i];
                    if (r.EfficiencyClass == minEff)
                    {
                        int llcKey = (r.Group << 16) | r.LastLevelCacheIndex;
                        if (pCoreLlcSet.Contains(llcKey))
                            minEffOnPrimaryLlc++;
                        else
                            minEffOffPrimaryLlc++;
                    }
                }

                bool excludeSplitLlcLpe = minEffOnPrimaryLlc > 0
                    && minEffOffPrimaryLlc >= 1
                    && minEffOffPrimaryLlc <= 4
                    && (total - minEffOffPrimaryLlc) >= 8;

                for (int i = 0; i < total; i++)
                {
                    var r = records[i];
                    int llcKey = (r.Group << 16) | r.LastLevelCacheIndex;
                    if (excludeSplitLlcLpe && r.EfficiencyClass == minEff && !pCoreLlcSet.Contains(llcKey))
                    {
                        socLpeIds.Add(r.Id);
                    }
                    else
                    {
                        computeTileIds.Add(r.Id);
                        if (r.EfficiencyClass != maxEff)
                        {
                            computeELogical++;
                            computeEPhysSet.Add((r.Group << 16) | r.CoreIndex);
                        }
                    }
                }
            }

            prof.PCoreLogicalCount = pCoreIds.Count;
            prof.PCorePhysicalCount = Math.Max(1, pCorePhysSet.Count);
            prof.ComputeECoreLogicalCount = computeELogical;
            prof.ComputeECorePhysicalCount = computeEPhysSet.Count;
            prof.SocLpeLogicalCount = socLpeIds.Count;
            prof.HasSocLpeCores = socLpeIds.Count > 0;
            prof.PCoreCpuSetIds = pCoreIds.ToArray();
            prof.ComputeTileCpuSetIds = computeTileIds.ToArray();
            prof.SocLpeCpuSetIds = socLpeIds.ToArray();

            int targetRenderCores = Math.Min(
                8,
                Math.Max(4, prof.PCorePhysicalCount + Math.Min(2, prof.ComputeECorePhysicalCount)));
            prof.RecommendedRenderNCores = Math.Min(computeTileIds.Count, targetRenderCores);
            return prof;
        }

        private static TopologyProfile ProbeCurrentSystem()
        {
            try
            {
                uint reqLen = 0;
                GetSystemCpuSetInformation(IntPtr.Zero, 0, out reqLen, IntPtr.Zero, 0);
                if (reqLen == 0 || reqLen > 1024 * 1024)
                    return AnalyzeCpuSets(null);

                IntPtr buf = Marshal.AllocHGlobal((int)reqLen);
                try
                {
                    uint returned = 0;
                    if (!GetSystemCpuSetInformation(buf, reqLen, out returned, IntPtr.Zero, 0) || returned == 0)
                        return AnalyzeCpuSets(null);

                    var list = new List<CpuSetRecord>(64);
                    int offset = 0;
                    int limit = (int)returned;
                    while (offset + 8 <= limit)
                    {
                        int size = Marshal.ReadInt32(buf, offset);
                        int type = Marshal.ReadInt32(buf, offset + 4);
                        if (size < 8 || offset + size > limit)
                            break;

                        if (type == CpuSetInformationType && size >= 20)
                        {
                            byte flags = Marshal.ReadByte(buf, offset + 19);
                            byte schedClass = size >= 24 ? Marshal.ReadByte(buf, offset + 20) : (byte)0;
                            list.Add(new CpuSetRecord
                            {
                                Id = unchecked((uint)Marshal.ReadInt32(buf, offset + 8)),
                                Group = unchecked((ushort)Marshal.ReadInt16(buf, offset + 12)),
                                LogicalProcessorIndex = Marshal.ReadByte(buf, offset + 14),
                                CoreIndex = Marshal.ReadByte(buf, offset + 15),
                                LastLevelCacheIndex = Marshal.ReadByte(buf, offset + 16),
                                EfficiencyClass = Marshal.ReadByte(buf, offset + 18),
                                SchedulingClass = schedClass,
                                Parked = (flags & 0x01) != 0
                            });
                        }
                        offset += size;
                    }

                    return AnalyzeCpuSets(list.ToArray());
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
            catch
            {
                return AnalyzeCpuSets(null);
            }
        }

        /// <summary>
        /// Configures process-level LP-E exclusion (ONLY on SoC-LPE CPUs) and computes the target
        /// render core count (returned to ModEntry so HybridCpuTopology keeps zero DXVision references).
        /// </summary>
        public static bool ConfigureProcessAndResolveRenderCores(int currentNCores, out int targetNCores, out bool appliedProcCpuSet)
        {
            targetNCores = currentNCores;
            appliedProcCpuSet = false;
            if (_processConfigured) return false;
            _processConfigured = true;

            if (IsDisabledByEnv)
            {
                ModLogger.Info("[CpuTopology] Hybrid CPU scheduling optimization disabled by TABCOOP_DISABLE_HYBRID_OPT=1.");
                return false;
            }

            var prof = Current;
            if (prof.HasSocLpeCores && prof.ComputeTileCpuSetIds.Length >= 4)
            {
                try
                {
                    appliedProcCpuSet = SetProcessDefaultCpuSets(
                        GetCurrentProcess(),
                        prof.ComputeTileCpuSetIds,
                        (uint)prof.ComputeTileCpuSetIds.Length);
                }
                catch
                {
                    appliedProcCpuSet = false;
                }
            }

            string envRenderCores = Environment.GetEnvironmentVariable("TABCOOP_RENDER_CORES");
            if (!string.IsNullOrWhiteSpace(envRenderCores)
                && int.TryParse(envRenderCores.Trim(), out int parsedCores)
                && parsedCores >= 1 && parsedCores <= 32)
            {
                targetNCores = Math.Min(Math.Max(1, Environment.ProcessorCount), parsedCores);
            }
            else if (prof.RecommendedRenderNCores > 0 && prof.RecommendedRenderNCores < currentNCores)
            {
                targetNCores = prof.RecommendedRenderNCores;
            }

            return true;
        }

        public static string FormatStartupSummary(bool appliedProcCpuSet, int prevNCores, int appliedNCores)
        {
            var prof = Current;
            return
                $"[CpuTopology] supported={prof.Supported}, hybrid={prof.IsHybrid} (tiers={prof.DistinctEfficiencyClasses}), " +
                $"logical={prof.TotalLogicalCount}, phys={prof.TotalPhysicalCount} (parkedDiag={prof.ParkedDiagnosticCount}), " +
                $"P={prof.PCorePhysicalCount}C/{prof.PCoreLogicalCount}T, E={prof.ComputeECorePhysicalCount}C/{prof.ComputeECoreLogicalCount}T, " +
                $"socLPE={prof.SocLpeLogicalCount}T, procComputeTileSet={appliedProcCpuSet}, " +
                $"DXHelper_Task.NCores={prevNCores}->{appliedNCores}";
        }

        /// <summary>
        /// Soft-guides simulation threads on hybrid CPUs so DedicatedSimWorker (slot 0) and primary
        /// P-core workers stay on P-cores (shared L3, highest IPC/boost), while overflow workers stay
        /// on Compute-Tile cores (P+E, never SoC LP-E). Complete no-op on non-hybrid CPUs or when disabled.
        /// </summary>
        public static void ApplySimWorkerThreadHint(int workerSlot)
        {
            if (IsDisabledByEnv) return;
            var prof = Current;
            if (!prof.IsHybrid || !prof.Supported) return;

            try
            {
                uint[] targetSet = null;
                int pCoreSlots = Math.Max(1, prof.PCorePhysicalCount);
                if (workerSlot < pCoreSlots && prof.PCoreCpuSetIds.Length > 0)
                {
                    targetSet = prof.PCoreCpuSetIds;
                }
                else if (prof.HasSocLpeCores && prof.ComputeTileCpuSetIds.Length > 0)
                {
                    targetSet = prof.ComputeTileCpuSetIds;
                }

                if (targetSet != null && targetSet.Length > 0)
                {
                    SetThreadSelectedCpuSets(GetCurrentThread(), targetSet, (uint)targetSet.Length);
                }
            }
            catch
            {
            }
        }

        /// <summary>
        /// Routes pure background I/O threads (e.g., ModLogger disk flusher) onto SoC LP-E cores when present,
        /// keeping P-cores and Compute-Tile L3 completely free for gameplay simulation and rendering.
        /// Complete no-op on non-hybrid/2-tier non-LPE CPUs or when disabled.
        /// </summary>
        public static void ApplyLowPriorityBackgroundHint()
        {
            if (IsDisabledByEnv) return;
            var prof = Current;
            if (!prof.HasSocLpeCores || prof.SocLpeCpuSetIds.Length == 0) return;

            try
            {
                SetThreadSelectedCpuSets(GetCurrentThread(), prof.SocLpeCpuSetIds, (uint)prof.SocLpeCpuSetIds.Length);
            }
            catch
            {
            }
        }
    }
}
