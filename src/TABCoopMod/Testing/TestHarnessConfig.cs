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

        /// <summary>
        /// Host-authoritative worker count received in SessionStart. Keeps peers from deriving
        /// different worker counts from their local CPU core count, which is a determinism risk.
        /// </summary>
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

        /// <summary>Enables deterministic adaptive Chipmunk2D solver iterations (TABCOOP_ADAPTIVE_PHYS_ITER=1).</summary>
        public static bool AdaptivePhysicsIterations { get; private set; }

        /// <summary>Disables Stage 4D two-phase CEntityWatcher perception precomputation (TABCOOP_DISABLE_PERCEPTION=1).</summary>
        public static bool DisablePerceptionPrecompute { get; private set; }

        /// <summary>Enables sampled DXEntity.OnUpdate profiling (TABCOOP_UPDATE_PROFILE=1).</summary>
        public static bool UpdateProfile { get; private set; }

        /// <summary>Enables conservative zombie roam target reuse (TABCOOP_ROAM_OPT=1).</summary>
        public static bool RoamOptimization { get; private set; }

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
            ForcePerfDiag = Env("TABCOOP_PERF_DIAG") == "1";
            SoloDeterministicMode = Env("TABCOOP_DET_SOLO") == "1";
            AdaptivePhysicsIterations = Env("TABCOOP_ADAPTIVE_PHYS_ITER") == "1";
            DisablePerceptionPrecompute = Env("TABCOOP_DISABLE_PERCEPTION") == "1";
            UpdateProfile = Env("TABCOOP_UPDATE_PROFILE") == "1";
            RoamOptimization = Env("TABCOOP_ROAM_OPT") == "1";

            string logDir = null;
            try { logDir = Path.GetDirectoryName(ModLogger.LogFilePath); } catch { }
            OutputDirectory = !string.IsNullOrEmpty(logDir) ? logDir : AppDomain.CurrentDomain.BaseDirectory;

            ReplayOut = Env("TABCOOP_REPLAY_OUT");
            if (string.IsNullOrEmpty(ReplayOut))
                ReplayOut = Path.Combine(OutputDirectory, "coop_replay_run" + (ReplayRun > 0 ? ReplayRun.ToString() : "0") + ".timeline");

            if (Enabled)
            {
                ModLogger.Info($"[TestHarness] enabled: replaySave={ReplaySave ?? "(none)"}, ticks={ReplayTicks}, run={ReplayRun}, gate={TickGate}, intercept={Intercept}, scenario={Scenario}, role={Role}, chaos={ChaosSpec ?? "(none)"}, physQuant={PhysicsQuantScale}/{PhysicsVelQuantScale}, workers={ParallelWorkers}");
            }
        }

        public static bool HasChaos => !string.IsNullOrEmpty(ChaosSpec);

        private static string Env(string name)
        {
            string v = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        }

        private static int ParseInt(string s, int fallback)
        {
            return int.TryParse(s, out int v) ? v : fallback;
        }
    }
}
