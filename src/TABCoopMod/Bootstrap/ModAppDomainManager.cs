using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using TABCoopMod.Core;

namespace TABCoopMod.Bootstrap
{
    /// <summary>
    /// Non-invasive .NET AppDomainManager bootstrap.
    /// Loaded automatically by the CLR via TheyAreBillions.exe.config without touching TheyAreBillions.exe bytes!
    /// </summary>
    public sealed class ModAppDomainManager : AppDomainManager
    {
        private static bool _bootstrapped;

        public override void InitializeNewDomain(AppDomainSetup appDomainInfo)
        {
            base.InitializeNewDomain(appDomainInfo);

            if (_bootstrapped) return;
            _bootstrapped = true;

            try
            {
                ModLogger.Initialize();
                ModLogger.Info("ModAppDomainManager.InitializeNewDomain triggered.");
                MigrateLegacyConfigBackupIfPresent();

                AppDomain.CurrentDomain.UnhandledException += (sender, args) =>
                {
                    ModLogger.Error($"[AppDomain.UnhandledException] IsTerminating={args.IsTerminating}", args.ExceptionObject as Exception);
                };

                // Subscribe to AssemblyLoad so we initialize ModEntry AFTER the CLR loads TheyAreBillions.exe as the EntryAssembly!
                AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoaded;
            }
            catch (Exception ex)
            {
                ModLogger.Error("Fatal error in ModAppDomainManager.InitializeNewDomain", ex);
            }
        }

        /// <summary>
        /// Migrates legacy TheyAreBillions.exe.config.bak created by older TABCoopMod installers/guides
        /// out of the top-level game directory into TABCoopMod_Logs/ConfigBackup/ before EntryAssembly
        /// Main() runs, preventing top-level ".bak" filenames from polluting game root directory scans.
        /// </summary>
        private static void MigrateLegacyConfigBackupIfPresent()
        {
            try
            {
                string asmLoc = typeof(ModAppDomainManager).Assembly.Location;
                string gameDir = !string.IsNullOrEmpty(asmLoc)
                    ? Path.GetDirectoryName(asmLoc)
                    : AppDomain.CurrentDomain.BaseDirectory;
                if (string.IsNullOrEmpty(gameDir))
                    return;

                string legacyBak = Path.Combine(gameDir, "TheyAreBillions.exe.config.bak");
                if (!File.Exists(legacyBak))
                    return;

                string safeDir = Path.Combine(gameDir, "TABCoopMod_Logs", "ConfigBackup");
                Directory.CreateDirectory(safeDir);
                string safePath = Path.Combine(safeDir, "TheyAreBillions.exe.config.vanilla");
                if (!File.Exists(safePath))
                {
                    File.Copy(legacyBak, safePath, overwrite: true);
                }
                File.Delete(legacyBak);
                ModLogger.Info("[Bootstrap] Migrated legacy TheyAreBillions.exe.config.bak to TABCoopMod_Logs/ConfigBackup/TheyAreBillions.exe.config.vanilla.");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[Bootstrap] Legacy config backup migration skipped: {ex.Message}");
            }
        }

        private static void OnAssemblyLoaded(object sender, AssemblyLoadEventArgs args)
        {
            try
            {
                var loaded = args.LoadedAssembly;
                if (loaded != null && loaded.GetName().Name == "TheyAreBillions")
                {
                    AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoaded;
                    ModLogger.Info($"[AssemblyLoad] TheyAreBillions loaded: {loaded.FullName}");
                    ModLogger.LogGameVersionInfo(loaded);

                    // Ensure <Module>..cctor runs first so embedded DXVision / Steamworks.NET / Costura resolvers are active
                    RuntimeHelpers.RunModuleConstructor(loaded.ManifestModule.ModuleHandle);
                    ModLogger.Info("Executed <Module>..cctor on TheyAreBillions.exe.");

                    ModLoaderCompat.Initialize(loaded);
                    ObfuscatedSymbols.ApplyRuntimeProfile(ModLoaderCompat.IsModLoaderRuntime, ModLoaderCompat.UsesRewrittenEnergySystem);

                    ModEntry.Initialize();
                }
            }
            catch (Exception ex)
            {
                ModLogger.Error("Exception in OnAssemblyLoaded", ex);
            }
        }
    }

    public static class ModEntry
    {
        private static bool _initialized;
        public static Harmony HarmonyInstance { get; private set; }

        public static void Initialize()
        {
            if (_initialized) return;
            _initialized = true;

            try
            {
                // Pre-seed DXProject.GameTypes before Harmony 2.4.2 JIT-compiles DXEntity..ctor patches.
                // Otherwise eager cctor execution of DXEntityTemplate.Default hits ArgumentNullException
                // in DXProject.get_EntityTypes() while GameTypes is still null (DXProject.LoadFromFile
                // later overwrites GameTypes with the full assembly scan).
                var fGameTypes = AccessTools.Field(typeof(DXVision.DXProject), "GameTypes");
                if (fGameTypes != null && fGameTypes.GetValue(null) == null)
                {
                    fGameTypes.SetValue(null, new List<Type> { typeof(DXVision.DXEntity) });
                }

                ModLogger.Info("Initializing GameBridge bindings...");
                if (!GameBridge.InitializeAndValidate())
                {
                    ModLogger.Error("GameBridge validation failed! Aborting Harmony patching.");
                    TABCoopMod.Patches.MainMenuDiagnosticFallback.TryApply();
                    return;
                }

                ApplyCpuTopologyAndRenderCores();

                ModLogger.Info("Applying Harmony patches...");
                HarmonyInstance = new Harmony("com.tabcoopmod.archon");

                // Per-class patching: a single unpatcheable method (e.g. Eazfuscator-generated
                // exception blocks that break MonoMod's IL rewriter) must NOT abort the whole mod.
                // Apply DeterministicPhysics patches FIRST so MonoMod disables JIT inlining on tiny
                // DXPhysicBody/DXPhysicWorld wrappers BEFORE any other Harmony patch compiles
                // DynamicMethod wrappers (e.g. CMovable.#=zi4HgedM=_Patch1) that call them.
                var patchTypes = new List<Type>();
                foreach (var type in typeof(ModEntry).Assembly.GetTypes())
                {
                    if (type.GetCustomAttributes(typeof(HarmonyLib.HarmonyPatch), true).Length > 0)
                        patchTypes.Add(type);
                }
                patchTypes.Sort((a, b) =>
                {
                    bool aDet = string.Equals(a.Namespace, "TABCoopMod.Determinism.DeterministicPhysics", StringComparison.Ordinal);
                    bool bDet = string.Equals(b.Namespace, "TABCoopMod.Determinism.DeterministicPhysics", StringComparison.Ordinal);
                    if (aDet != bDet) return aDet ? -1 : 1;
                    return string.CompareOrdinal(a.FullName, b.FullName);
                });

                int applied = 0, failed = 0;
                foreach (var type in patchTypes)
                {
                    try
                    {
                        var processor = new HarmonyLib.PatchClassProcessor(HarmonyInstance, type);
                        var patchedMethods = processor.Patch();
                        applied++;
                        ModLogger.Verbose($"[Harmony] {type.Name}: patched {patchedMethods?.Count ?? 0} method(s).");
                    }
                    catch (Exception patchEx)
                    {
                        failed++;
                        string detail = FormatExceptionChain(patchEx);
                        ModLogger.WarnImmediate($"[Harmony] Skipped patch class {type.Name}: {detail}");
                    }
                }

                if (ModLoaderCompat.IsModLoaderRuntime)
                {
                    Patches.ModLoaderMultiBaseEnergyPatch.ApplyIfModLoader(HarmonyInstance);
                }

                TABCoopMod.Sync.OneSixTwoZeroZeroCoreInterop.InitializeHook();

                ModLogger.InfoImmediate($"All Harmony patches applied. Classes OK={applied}, failed-tolerant={failed}.");
            }
            catch (Exception ex)
            {
                ModLogger.Error("Exception in ModEntry.Initialize", ex);
            }
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ApplyCpuTopologyAndRenderCores()
        {
            try
            {
                int prevNCores = DXVision.DXHelper_Task.NCores;
                if (!Determinism.HybridCpuTopology.ConfigureProcessAndResolveRenderCores(prevNCores, out int targetNCores, out bool appliedProcSet))
                    return;

                // Only lower DXHelper_Task.NCores before DXGame/DXScene construct per-core arrays, and clear
                // this thread's cached [ThreadStatic] _TaskList so Task.WaitAll(_TaskList) can never see null tails.
                if (targetNCores != prevNCores && targetNCores >= 1
                    && DXVision.DXGame.Current == null && DXVision.DXScene.Current == null)
                {
                    try
                    {
                        var fTaskList = AccessTools.Field(typeof(DXVision.DXHelper_Task), "_TaskList");
                        fTaskList?.SetValue(null, null);
                    }
                    catch { }
                    DXVision.DXHelper_Task.NCores = targetNCores;
                }

                ModLogger.Info(Determinism.HybridCpuTopology.FormatStartupSummary(appliedProcSet, prevNCores, DXVision.DXHelper_Task.NCores));
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[CpuTopology] ApplyCpuTopologyAndRenderCores skipped: {ex.Message}");
            }
        }

        private static string FormatExceptionChain(Exception ex)
        {
            var sb = new System.Text.StringBuilder(256);
            Exception cur = ex;
            int depth = 0;
            while (cur != null && depth < 6)
            {
                if (depth > 0) sb.Append(" ---> ");
                sb.Append(cur.GetType().Name).Append(": ").Append(cur.Message);
                if (cur.InnerException == null && !string.IsNullOrEmpty(cur.StackTrace))
                {
                    sb.Append(" | Stack: ").Append(cur.StackTrace.Replace("\r\n", " ").Replace("\n", " "));
                }
                cur = cur.InnerException;
                depth++;
            }
            return sb.ToString();
        }
    }
}
