using System;
using System.IO;
using TABCoopMod.Core;

namespace TABCoopMod.Testing
{
    /// <summary>
    /// Reads test-harness switches from environment variables (set by the PowerShell launchers).
    /// Everything is opt-in; when disabled the mod behaves exactly as before.
    /// </summary>
    public static class TestHarnessConfig
    {
        public static bool Enabled { get; private set; }
        public static bool Initialized { get; private set; }

        // Level entry / replay
        public static string AutoLoadSave { get; private set; }
        public static string ReplaySave { get; private set; }
        public static int ReplayTicks { get; private set; }
        public static string ReplayOut { get; private set; }
        public static int ReplayRun { get; private set; }       // 0 = both passes in-process, 1/2 = single pass
        public static string TickGate { get; private set; }     // "always" | "manual"
        public static bool Intercept { get; private set; }
        public static string Scenario { get; private set; }     // "default" or path to a script file
        public static string Role { get; private set; }         // "host" | "client" | ""
        public static string ChaosSpec { get; private set; }
        public static bool PosDump { get; private set; }

        /// <summary>When > 0, the in-process MCP control server listens on 127.0.0.1:ControlPort.</summary>
        public static int ControlPort { get; private set; }

        /// <summary>Auto-save a PNG after every mutating control tool (default on; TABCOOP_AUTO_SHOT=0 disables).</summary>
        public static bool AutoShot { get; private set; }

        /// <summary>Directory screenshots are written to (TABCOOP_SHOT_DIR). Set by the launcher to the workspace folder.</summary>
        public static string ShotDir { get; private set; }

        /// <summary>Camera override for replay screenshots: "cx,cy" or "cx,cy,w,h" (TABCOOP_SHOT_CAM).</summary>
        public static string ShotCamera { get; private set; }

        /// <summary>Reveal the whole map before replay screenshots (TABCOOP_REVEAL_MAP=1).</summary>
        public static bool RevealMap { get; private set; }

        /// <summary>Optional resync policy override: "strict" | "tolerant" | "async_align" (default: "async_align").</summary>
        public static string ResyncMode { get; private set; }

        /// <summary>Optional resync cooldown override in ms (-1 uses policy default).</summary>
        public static int ResyncCooldownMs { get; private set; }

        public const int DefaultPhysicsQuantScale = 1024;
        public const int DefaultPhysicsVelQuantScale = 0;

        /// <summary>When true (TABCOOP_DISABLE_ASYNC_TICK=1), forces synchronous single-thread simulation ticks even in co-op.</summary>
        public static bool DisableAsyncTick { get; private set; }

        /// <summary>Physics step-end position quantization grid inverse step (e.g. 1024 => 1/1024 cell). 0 disables.</summary>
        public static int PhysicsQuantScale { get; private set; } = DefaultPhysicsQuantScale;

        /// <summary>Physics step-end velocity quantization grid inverse step (0 disables coarse velocity quantization).</summary>
        public static int PhysicsVelQuantScale { get; private set; } = DefaultPhysicsVelQuantScale;

        /// <summary>Optional per-frame floor in ms (TABCOOP_SIM_MIN_FRAME_MS) to simulate lower FPS peers in tests.</summary>
        public static int SimMinFrameMs { get; private set; }

        /// <summary>Optional per-tick delay in ms (TABCOOP_SIM_EXTRA_TICK_MS) to simulate slower CPU tick rate in tests.</summary>
        public static int SimExtraTickMs { get; private set; }

        /// <summary>Worker count for Two-Phase deterministic parallel physics/pathfinding (TABCOOP_PARALLEL_WORKERS).</summary>
        public static int ParallelWorkers { get; private set; } = 1;

        public static void SetParallelWorkersFromNetwork(int workers)
        {
            workers = Math.Max(1, Math.Min(8, workers));
            if (workers == ParallelWorkers) return;
            int previous = ParallelWorkers;
            ParallelWorkers = workers;
            ModLogger.Info($"[TestHarness] ParallelWorkers {previous} -> {workers} (from Host SessionStart).");
        }

        /// <summary>Makes all CommandCenters immune to damage/infection for FinalSwarm stress tests (TABCOOP_CC_INVULN=1).</summary>
        public static bool InvulnerableCommandCenters { get; private set; }

        /// <summary>Forces continuous [Perf] sampling every 60 ticks even when frame time &lt;= 45ms (TABCOOP_PERF_DIAG=1).</summary>
        public static bool ForcePerfDiag { get; private set; }

        /// <summary>Enables full deterministic multicore sandbox on standalone loads without Coop/ReplayVerifier (TABCOOP_DET_SOLO=1).</summary>
        public static bool SoloDeterministicMode { get; private set; }

        /// <summary>Enables deterministic adaptive Chipmunk2D solver iterations (default on; TABCOOP_ADAPTIVE_PHYS_ITER=0 disables).</summary>
        public static bool AdaptivePhysicsIterations { get; private set; } = true;

        /// <summary>Disables Stage 4D two-phase CEntityWatcher perception precomputation (TABCOOP_DISABLE_PERCEPTION=1).</summary>
        public static bool DisablePerceptionPrecompute { get; private set; }

        /// <summary>Keeps watcher/demand counters but skips precompute queries and cached-target application.</summary>
        public static bool PerceptionStatsOnly { get; private set; }

        /// <summary>Enables Stage 4D two-phase CEntityWatcher perception precompute (default OFF; TABCOOP_ENABLE_PERCEPTION_PRECOMPUTE=1 re-enables). Watcher/demand counters and logs still run while precompute is short-circuited.</summary>
        public static bool EnablePerceptionPrecompute { get; private set; }

        /// <summary>Enables player-favorable zombie alignment (favor-kill / keep-far) during async resync (default OFF; TABCOOP_ENABLE_ZOMBIE_FAVOR_ALIGN=1 re-enables).</summary>
        public static bool EnableZombieFavorAlign { get; private set; }

        /// <summary>Disables Stage 5A far-field silent zombie dormancy (TABCOOP_DISABLE_ZOMBIE_DORMANCY=1).</summary>
        public static bool DisableZombieDormancy { get; private set; }

        /// <summary>Disables Stage 5B three-zone phase-congruent zombie behaviour throttling (TABCOOP_DISABLE_BEHAVIOUR_LOD=1).</summary>
        public static bool DisableBehaviourLod { get; private set; }

        /// <summary>Disables Stage 5C physics Loop 1 resting dormant zombie bypass (TABCOOP_DISABLE_PHYS1_BYPASS=1).</summary>
        public static bool DisablePhys1Bypass { get; private set; }

        /// <summary>
        /// Optional heterogeneous CPU probe: perturbs moving dynamic bodies' post-Space_Step raw float
        /// positions and velocities by deterministic +-1..N ULPs before midpoint observation/quantization
        /// (TABCOOP_HETERO_PHYS_ULP=1..16, default 0). Simulates Intel vs AMD UCRT/rsqrtss mantissa variance.
        /// </summary>
        public static int HeteroPhysUlp { get; private set; }

        /// <summary>
        /// Optional heterogeneous FPU/SSE probe: enables Flush-To-Zero / Denormals-Are-Zero (_DN_FLUSH)
        /// on simulation and physics threads when set to "ftz" or "1" (TABCOOP_HETERO_MXCSR).
        /// </summary>
        public static bool HeteroMxcsrFtz { get; private set; }

        /// <summary>
        /// Optional render-thread jank spike duration in ms and interval in ms (TABCOOP_SIM_JANK_SPIKE="150:3000").
        /// </summary>
        public static int SimJankSpikeMs { get; private set; }
        public static int SimJankIntervalMs { get; private set; } = 3000;

        /// <summary>
        /// Optional in-memory GrassQuality override for heterogeneous graphics-config sync testing
        /// without modifying Configuration.txt on disk (TABCOOP_GRASS_QUALITY=VeryLow|Low|Medium|High).
        /// </summary>
        public static string OverrideGrassQuality { get; private set; }

        /// <summary>
        /// Optional multiplier for network/barrier timeouts when running under heavy CPU emulation such as
        /// Intel SDE (TABCOOP_TIMEOUT_SCALE=1..50, default 1.0).
        /// </summary>
        public static double TimeoutScale { get; private set; } = 1.0;

        /// <summary>True when the MCP control server is enabled (TABCOOP_CONTROL_PORT set).</summary>
        public static bool ControlEnabled => ControlPort > 0;

        public static string OutputDirectory { get; private set; }

        public static void Initialize()
        {
            if (Initialized) return;
            Initialized = true;

            Enabled = Env("TABCOOP_TEST") == "1";

            AutoLoadSave = Env("TABCOOP_AUTO_LOAD_SAVE");
            ReplaySave = Env("TABCOOP_REPLAY_SAVE");
            if (string.IsNullOrEmpty(ReplaySave)) ReplaySave = AutoLoadSave;

            ReplayTicks = ParseInt(Env("TABCOOP_REPLAY_TICKS"), 600);
            ReplayRun = ParseInt(Env("TABCOOP_REPLAY_RUN"), 0);
            TickGate = Env("TABCOOP_TICK_GATE") ?? "always";
            Intercept = Env("TABCOOP_INTERCEPT") == "1";
            Scenario = Env("TABCOOP_SCENARIO") ?? "default";
            Role = Env("TABCOOP_ROLE") ?? string.Empty;
            ChaosSpec = Env("TABCOOP_CHAOS");
            PosDump = Env("TABCOOP_POS_DUMP") == "1";
            ControlPort = ParseInt(Env("TABCOOP_CONTROL_PORT"), 0);
            AutoShot = Env("TABCOOP_AUTO_SHOT") != "0";
            ShotDir = Env("TABCOOP_SHOT_DIR");
            ShotCamera = Env("TABCOOP_SHOT_CAM");
            RevealMap = Env("TABCOOP_REVEAL_MAP") == "1";
            ResyncMode = Env("TABCOOP_RESYNC_MODE") ?? "async_align";
            ResyncCooldownMs = ParseInt(Env("TABCOOP_RESYNC_COOLDOWN_MS"), -1);
            DisableAsyncTick = Env("TABCOOP_DISABLE_ASYNC_TICK") == "1";
            PhysicsQuantScale = Math.Max(0, Math.Min(32768, ParseInt(Env("TABCOOP_PHYSICS_QUANT"), DefaultPhysicsQuantScale)));
            PhysicsVelQuantScale = Math.Max(0, Math.Min(32768, ParseInt(Env("TABCOOP_PHYSICS_VEL_QUANT"), DefaultPhysicsVelQuantScale)));
            SimMinFrameMs = Math.Max(0, ParseInt(Env("TABCOOP_SIM_MIN_FRAME_MS"), 0));
            SimExtraTickMs = Math.Max(0, ParseInt(Env("TABCOOP_SIM_EXTRA_TICK_MS"), 0));
            int defaultWorkers = Math.Min(4, Math.Max(1, Environment.ProcessorCount));
            ParallelWorkers = Math.Max(1, Math.Min(8, ParseInt(Env("TABCOOP_PARALLEL_WORKERS"), defaultWorkers)));
            InvulnerableCommandCenters = Env("TABCOOP_CC_INVULN") == "1";
            ForcePerfDiag = EnvBool("TABCOOP_PERF_DIAG", true);
            SoloDeterministicMode = Env("TABCOOP_DET_SOLO") == "1";
            AdaptivePhysicsIterations = Env("TABCOOP_ADAPTIVE_PHYS_ITER") != "0";
            DisablePerceptionPrecompute = Env("TABCOOP_DISABLE_PERCEPTION") == "1";
            PerceptionStatsOnly = EnvBool("TABCOOP_PERCEPTION_STATS_ONLY", false);
            EnablePerceptionPrecompute = Env("TABCOOP_ENABLE_PERCEPTION_PRECOMPUTE") == "1";
            EnableZombieFavorAlign = Env("TABCOOP_ENABLE_ZOMBIE_FAVOR_ALIGN") == "1";
            DisableZombieDormancy = Env("TABCOOP_DISABLE_ZOMBIE_DORMANCY") == "1";
            DisableBehaviourLod = Env("TABCOOP_DISABLE_BEHAVIOUR_LOD") == "1";
            DisablePhys1Bypass = Env("TABCOOP_DISABLE_PHYS1_BYPASS") == "1";
            HeteroPhysUlp = Math.Max(0, Math.Min(16, ParseInt(Env("TABCOOP_HETERO_PHYS_ULP"), 0)));
            string mxcsrSpec = Env("TABCOOP_HETERO_MXCSR");
            HeteroMxcsrFtz = !string.IsNullOrEmpty(mxcsrSpec)
                && (string.Equals(mxcsrSpec, "1", StringComparison.OrdinalIgnoreCase)
                    || mxcsrSpec.IndexOf("ftz", StringComparison.OrdinalIgnoreCase) >= 0);
            OverrideGrassQuality = Env("TABCOOP_GRASS_QUALITY");

            string jankSpec = Env("TABCOOP_SIM_JANK_SPIKE");
            if (!string.IsNullOrEmpty(jankSpec))
            {
                string[] parts = jankSpec.Split(':');
                SimJankSpikeMs = Math.Max(0, Math.Min(500, ParseInt(parts[0], 0)));
                if (parts.Length > 1)
                    SimJankIntervalMs = Math.Max(200, ParseInt(parts[1], 3000));
            }

            string scaleStr = Env("TABCOOP_TIMEOUT_SCALE");
            if (!string.IsNullOrEmpty(scaleStr)
                && double.TryParse(scaleStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double ts)
                && ts >= 1.0 && ts <= 50.0)
            {
                TimeoutScale = ts;
            }

            ModLogger.Info($"[PerfDiag] ForcePerfDiag={ForcePerfDiag} (default on; set TABCOOP_PERF_DIAG=0 to disable).");
            ModLogger.Info($"[Perception] StatsOnly={PerceptionStatsOnly} Disabled={DisablePerceptionPrecompute} PrecomputeEnabled={EnablePerceptionPrecompute} (default off: precompute short-circuited, watcher/demand logs kept; set TABCOOP_ENABLE_PERCEPTION_PRECOMPUTE=1 to re-enable).");
            ModLogger.Info($"[FavorAlign] EnableZombieFavorAlign={EnableZombieFavorAlign} (default off: favor-kill/keep-far disabled; set TABCOOP_ENABLE_ZOMBIE_FAVOR_ALIGN=1 to re-enable).");

            string logDir = null;
            try { logDir = Path.GetDirectoryName(ModLogger.LogFilePath); } catch { }
            OutputDirectory = !string.IsNullOrEmpty(logDir) ? logDir : AppDomain.CurrentDomain.BaseDirectory;

            ReplayOut = Env("TABCOOP_REPLAY_OUT");
            if (string.IsNullOrEmpty(ReplayOut))
                ReplayOut = Path.Combine(OutputDirectory, "coop_replay_run" + (ReplayRun > 0 ? ReplayRun.ToString() : "0") + ".timeline");

            if (Enabled || HeteroPhysUlp > 0 || HeteroMxcsrFtz || SimJankSpikeMs > 0 || TimeoutScale > 1.0)
            {
                ModLogger.Info($"[TestHarness] enabled={Enabled}: replaySave={ReplaySave ?? "(none)"}, ticks={ReplayTicks}, run={ReplayRun}, gate={TickGate}, intercept={Intercept}, scenario={Scenario}, role={Role}, chaos={ChaosSpec ?? "(none)"}, physQuant={PhysicsQuantScale}/{PhysicsVelQuantScale}, workers={ParallelWorkers}, heteroUlp={HeteroPhysUlp}, heteroFtz={HeteroMxcsrFtz}, jank={SimJankSpikeMs}:{SimJankIntervalMs}, timeoutScale={TimeoutScale:F1}");
            }
        }

        public static bool HasChaos => !string.IsNullOrEmpty(ChaosSpec);

        private static string Env(string name)
        {
            string v = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        }

        private static bool EnvBool(string name, bool fallback)
        {
            string v = Env(name);
            if (v == null) return fallback;
            return v == "1"
                || v.Equals("true", StringComparison.OrdinalIgnoreCase)
                || v.Equals("on", StringComparison.OrdinalIgnoreCase)
                || v.Equals("yes", StringComparison.OrdinalIgnoreCase);
        }

        private static int ParseInt(string s, int fallback)
        {
            return int.TryParse(s, out int v) ? v : fallback;
        }
    }
}
