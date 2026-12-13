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

        /// <summary>Optional test-only wall-clock deadline (DXHelper_Environment.Ticks) until which Host stalls turns to simulate peer lag.</summary>
        public static double StallTurnsUntilMs { get; set; }

        /// <summary>Directory screenshots are written to (TABCOOP_SHOT_DIR). Set by the launcher to the workspace folder.</summary>
        public static string ShotDir { get; private set; }

        /// <summary>Camera override for replay screenshots: "cx,cy" or "cx,cy,w,h" (TABCOOP_SHOT_CAM).</summary>
        public static string ShotCamera { get; private set; }

        /// <summary>Reveal the whole map before replay screenshots (TABCOOP_REVEAL_MAP=1).</summary>
        public static bool RevealMap { get; private set; }

        /// <summary>Replay-only: dump entity positions every N ticks after the baseline (TABCOOP_POS_DUMP_EVERY, 0 = off).</summary>
        public static int PosDumpEvery { get; private set; }

        /// <summary>Test-only bisection knob: run M6 AdvanceKinematicCrowdPostPhysicsStep with a single worker (TABCOOP_TEST_M6_SERIAL_ADVANCE=1).</summary>
        public static bool TestM6SerialAdvance { get; private set; }

        /// <summary>Replay-only: audit dynamic entities every 30 ticks for combat targets in the local 0x8000 ID range (TABCOOP_TARGET_AUDIT=1).</summary>
        public static bool TargetAudit { get; private set; }

        /// <summary>Optional resync policy override: "strict" | "tolerant" | "async_align" (default: "async_align").</summary>
        public static string ResyncMode { get; private set; }

        /// <summary>Optional resync cooldown override in ms (-1 uses policy default).</summary>
        public static int ResyncCooldownMs { get; private set; }

        public const int DefaultPhysicsQuantScale = 1024;
        public const int DefaultPhysicsVelQuantScale = 0;

        /// <summary>Stage C test harness: run N warmup ticks then save checkpoint cleanly before continuous tail.</summary>
        public static int ReplayCheckpointTicks { get; private set; }
        public static string ReplayCheckpointSave { get; private set; }
        public static bool ReplayPreserveSavedState { get; private set; }

        /// <summary>Opt-out switch for Stage C (#70) exact multiplication timestamps (TABCOOP_DISABLE_EXACT_MUL_TIME=1).</summary>
        public static bool DisableExactMulTime { get; private set; }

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

        /// <summary>Disables Stage 5A far-field silent zombie dormancy (TABCOOP_DISABLE_ZOMBIE_DORMANCY=1).</summary>
        public static bool DisableZombieDormancy { get; private set; }

        /// <summary>Disables Stage 5B three-zone phase-congruent zombie behaviour throttling (TABCOOP_DISABLE_BEHAVIOUR_LOD=1).</summary>
        public static bool DisableBehaviourLod { get; private set; }

        /// <summary>Disables Stage 5C physics Loop 1 resting dormant zombie bypass (TABCOOP_DISABLE_PHYS1_BYPASS=1).</summary>
        public static bool DisablePhys1Bypass { get; private set; }

        /// <summary>Master preset for late-game swarm optimization modules: "default" ("adaptive") | "baseline" | "lossless" | "metering" | "kinematic" | "all".</summary>
        public static string SwarmOptPreset { get; private set; } = "default";

        /// <summary>Module M1 (Lossless): Physics1uGrid eroded solid-core Fast-Reject bitmap for blocked IsFreePhysicPath(1u) rays (TABCOOP_OPT_PHYS1U_REJECT).</summary>
        public static bool OptPhys1uReject { get; private set; } = true;

        /// <summary>Module M2 (Lossless): Two-Phase parallel physFor1 steering + awake-arbiter lock-free physFor2 direct write (TABCOOP_OPT_PHYS_BRIDGE_PAR).</summary>
        public static bool OptPhysBridgePar { get; private set; } = true;

        /// <summary>Module M3 (Lossless): Flat compiled CMovable header update bypassing multicast delegates on non-%3 zombie ticks (TABCOOP_OPT_FLAT_MARCH).</summary>
        public static bool OptFlatMarch { get; private set; } = true;

        /// <summary>Module M4-Sort (Lossless): O(K) exact Top-2 target selection for player units/towers (TABCOOP_OPT_HUMAN_WATCH_PAR).</summary>
        public static bool OptHumanWatchPar { get; private set; } = true;

        /// <summary>Module M4-Precomp (Lossless, default off): Phase-0 parallel perception precompute for non-overkill player watchers (TABCOOP_OPT_HUMAN_WATCH_PRECOMP).</summary>
        public static bool OptHumanWatchPrecomp { get; private set; }

        /// <summary>Module M5-A (Gameplay-Equivalent): Active wave spawner reservoir safety cap (TABCOOP_OPT_WAVE_METERING, default on at 25,000).</summary>
        public static bool OptWaveMetering { get; private set; } = true;

        /// <summary>Module M5-B (Gameplay-Equivalent): Radial staggered FinalSwarm outer-ring (>52 cells) roamer wakeup (TABCOOP_OPT_ROAMER_STAGGER, default on).</summary>
        public static bool OptRoamerStagger { get; private set; } = true;

        /// <summary>Module M6 (Gameplay-Equivalent): Far-field (>40 cells) cellular soft-density (<=3/cell) kinematic march (TABCOOP_OPT_FAR_KINEMATIC, default on with >=10k watermark).</summary>
        public static bool OptFarKinematic { get; private set; } = true;

        /// <summary>Active awake zombie soft cap for Module M5-A reservoir metering (TABCOOP_WAVE_ACTIVE_CAP, default 25000).</summary>
        public static int WaveActiveCap { get; private set; } = 25000;

        /// <summary>Minimum active awake zombies required to engage Module M6 far-field kinematic march (TABCOOP_FAR_KIN_MIN_BODIES, default 10000; 0 = unconditional).</summary>
        public static int FarKinematicMinActive { get; private set; } = 10000;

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

        public static bool TraceTickEnabled => TraceTickEnd >= TraceTickStart && TraceTickEnd > 0;
        public static int TraceTickStart { get; private set; }
        public static int TraceTickEnd { get; private set; }
        public static int TraceDetailStart { get; private set; }
        public static int TraceDetailEnd { get; private set; }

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
            PosDumpEvery = Math.Max(0, ParseInt(Env("TABCOOP_POS_DUMP_EVERY"), 0));
            TargetAudit = Env("TABCOOP_TARGET_AUDIT") == "1";
            TestM6SerialAdvance = Env("TABCOOP_TEST_M6_SERIAL_ADVANCE") == "1";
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
            AdaptivePhysicsIterations = Env("TABCOOP_ADAPTIVE_PHYS_ITER") != "0";
            DisablePerceptionPrecompute = Env("TABCOOP_DISABLE_PERCEPTION") == "1";
            DisableZombieDormancy = Env("TABCOOP_DISABLE_ZOMBIE_DORMANCY") == "1";
            DisableBehaviourLod = Env("TABCOOP_DISABLE_BEHAVIOUR_LOD") == "1";
            DisablePhys1Bypass = Env("TABCOOP_DISABLE_PHYS1_BYPASS") == "1";
            ReplayCheckpointTicks = Math.Max(0, ParseInt(Env("TABCOOP_REPLAY_CHECKPOINT_TICKS"), 0));
            ReplayCheckpointSave = Env("TABCOOP_REPLAY_CHECKPOINT_SAVE");
            ReplayPreserveSavedState = Env("TABCOOP_REPLAY_PRESERVE_SAVED_STATE") == "1";
            DisableExactMulTime = Env("TABCOOP_DISABLE_EXACT_MUL_TIME") == "1";

            string traceSpec = Env("TABCOOP_TRACE_TICK_WINDOW");
            if (!string.IsNullOrWhiteSpace(traceSpec))
            {
                string[] parts = traceSpec.Split(':');
                if (parts.Length >= 2)
                {
                    TraceTickStart = Math.Max(0, ParseInt(parts[0], 0));
                    TraceTickEnd = Math.Max(0, ParseInt(parts[1], 0));
                    if (parts.Length >= 4)
                    {
                        TraceDetailStart = Math.Max(0, ParseInt(parts[2], 0));
                        TraceDetailEnd = Math.Max(0, ParseInt(parts[3], 0));
                    }
                }
            }

            string rawOptPreset = Env("TABCOOP_SWARM_OPT_PRESET");
            ResolveSwarmOptPresetDefaults(
                rawOptPreset,
                out string normalizedPreset,
                out bool defM1,
                out bool defM2,
                out bool defM3,
                out bool defM4,
                out bool defM4Precomp,
                out bool defM5Wave,
                out bool defM5Stagger,
                out bool defM6Kin,
                out int defWaveCap,
                out int defFarKinMin);
            SwarmOptPreset = normalizedPreset;

            OptPhys1uReject = ParseOptBool(Env("TABCOOP_OPT_PHYS1U_REJECT"), defM1);
            OptPhysBridgePar = ParseOptBool(Env("TABCOOP_OPT_PHYS_BRIDGE_PAR"), defM2);
            OptFlatMarch = ParseOptBool(Env("TABCOOP_OPT_FLAT_MARCH"), defM3);
            OptHumanWatchPar = ParseOptBool(Env("TABCOOP_OPT_HUMAN_WATCH_PAR"), defM4);
            OptHumanWatchPrecomp = ParseOptBool(Env("TABCOOP_OPT_HUMAN_WATCH_PRECOMP"), defM4Precomp);
            OptWaveMetering = ParseOptBool(Env("TABCOOP_OPT_WAVE_METERING"), defM5Wave);
            OptRoamerStagger = ParseOptBool(Env("TABCOOP_OPT_ROAMER_STAGGER"), defM5Stagger);
            OptFarKinematic = ParseOptBool(Env("TABCOOP_OPT_FAR_KINEMATIC"), defM6Kin);
            WaveActiveCap = Math.Max(4000, Math.Min(100000, ParseInt(Env("TABCOOP_WAVE_ACTIVE_CAP"), defWaveCap)));
            FarKinematicMinActive = Math.Max(0, Math.Min(100000, ParseInt(Env("TABCOOP_FAR_KIN_MIN_BODIES"), defFarKinMin)));
            HeteroPhysUlp = Math.Max(0, Math.Min(4096, ParseInt(Env("TABCOOP_HETERO_PHYS_ULP"), 0)));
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

            string logDir = null;
            try { logDir = Path.GetDirectoryName(ModLogger.LogFilePath); } catch { }
            OutputDirectory = !string.IsNullOrEmpty(logDir) ? logDir : AppDomain.CurrentDomain.BaseDirectory;

            ReplayOut = Env("TABCOOP_REPLAY_OUT");
            if (string.IsNullOrEmpty(ReplayOut))
                ReplayOut = Path.Combine(OutputDirectory, "coop_replay_run" + (ReplayRun > 0 ? ReplayRun.ToString() : "0") + ".timeline");

            if (Enabled || HeteroPhysUlp > 0 || HeteroMxcsrFtz || SimJankSpikeMs > 0 || TimeoutScale > 1.0
                || SwarmOptPreset != "default" || !OptPhys1uReject || !OptPhysBridgePar || !OptFlatMarch || !OptHumanWatchPar
                || OptHumanWatchPrecomp || !OptWaveMetering || !OptRoamerStagger || !OptFarKinematic
                || WaveActiveCap != 25000 || FarKinematicMinActive != 10000)
            {
                ModLogger.Info($"[TestHarness] enabled={Enabled}: replaySave={ReplaySave ?? "(none)"}, ticks={ReplayTicks}, run={ReplayRun}, gate={TickGate}, intercept={Intercept}, scenario={Scenario}, role={Role}, chaos={ChaosSpec ?? "(none)"}, physQuant={PhysicsQuantScale}/{PhysicsVelQuantScale}, workers={ParallelWorkers}, heteroUlp={HeteroPhysUlp}, heteroFtz={HeteroMxcsrFtz}, jank={SimJankSpikeMs}:{SimJankIntervalMs}, timeoutScale={TimeoutScale:F1}, swarmOpt={SwarmOptPreset}(M1={OptPhys1uReject},M2={OptPhysBridgePar},M3={OptFlatMarch},M4={OptHumanWatchPar}/pre={OptHumanWatchPrecomp},M5A={OptWaveMetering}@{WaveActiveCap},M5B={OptRoamerStagger},M6={OptFarKinematic}>={FarKinematicMinActive})");
            }
        }

        public static void ResolveSwarmOptPresetDefaults(
            string rawPreset,
            out string normalizedPreset,
            out bool m1,
            out bool m2,
            out bool m3,
            out bool m4,
            out bool m4Precomp,
            out bool m5WaveMetering,
            out bool m5RoamerStagger,
            out bool m6FarKinematic,
            out int waveActiveCap,
            out int farKinematicMinActive)
        {
            string p = string.IsNullOrWhiteSpace(rawPreset) ? "default" : rawPreset.Trim().ToLowerInvariant();
            switch (p)
            {
                case "baseline":
                case "off":
                case "none":
                case "0":
                    normalizedPreset = "baseline";
                    m1 = m2 = m3 = m4 = false;
                    m4Precomp = false;
                    m5WaveMetering = false;
                    m5RoamerStagger = false;
                    m6FarKinematic = false;
                    waveActiveCap = 25000;
                    farKinematicMinActive = 0;
                    break;
                case "lossless":
                    normalizedPreset = "lossless";
                    m1 = m2 = m3 = m4 = true;
                    m4Precomp = false;
                    m5WaveMetering = false;
                    m5RoamerStagger = false;
                    m6FarKinematic = false;
                    waveActiveCap = 25000;
                    farKinematicMinActive = 0;
                    break;
                case "metering":
                    normalizedPreset = "metering";
                    m1 = m2 = m3 = m4 = true;
                    m4Precomp = false;
                    m5WaveMetering = true;
                    m5RoamerStagger = true;
                    m6FarKinematic = false;
                    waveActiveCap = 22000;
                    farKinematicMinActive = 0;
                    break;
                case "kinematic":
                    normalizedPreset = "kinematic";
                    m1 = m2 = m3 = m4 = true;
                    m4Precomp = false;
                    m5WaveMetering = false;
                    m5RoamerStagger = false;
                    m6FarKinematic = true;
                    waveActiveCap = 25000;
                    farKinematicMinActive = 0;
                    break;
                case "all":
                case "full":
                    normalizedPreset = "all";
                    m1 = m2 = m3 = m4 = true;
                    m4Precomp = false;
                    m5WaveMetering = true;
                    m5RoamerStagger = true;
                    m6FarKinematic = true;
                    waveActiveCap = 22000;
                    farKinematicMinActive = 0;
                    break;
                case "default":
                case "adaptive":
                case "prod":
                default:
                    normalizedPreset = "default";
                    m1 = m2 = m3 = m4 = true;
                    m4Precomp = false;
                    m5WaveMetering = true;
                    m5RoamerStagger = true;
                    m6FarKinematic = true;
                    waveActiveCap = 25000;
                    farKinematicMinActive = 10000;
                    break;
            }
        }

        public static void ApplyRuntimeSwarmOptPreset(string rawPreset)
        {
            ResolveSwarmOptPresetDefaults(
                rawPreset,
                out string norm,
                out bool m1,
                out bool m2,
                out bool m3,
                out bool m4,
                out bool m4Pre,
                out bool m5Wave,
                out bool m5Stag,
                out bool m6Kin,
                out int waveCap,
                out int farKinMin);
            SwarmOptPreset = norm;
            ApplyRuntimeSwarmOptOverrides(m1, m2, m3, m4, m5Wave, m6Kin, waveCap, m4Pre, m5Stag, farKinMin);
        }

        public static void ApplyRuntimeSwarmOptOverrides(
            bool? m1Phys1uReject = null,
            bool? m2PhysBridgePar = null,
            bool? m3FlatMarch = null,
            bool? m4HumanWatchPar = null,
            bool? m5WaveMetering = null,
            bool? m6FarKinematic = null,
            int? waveActiveCap = null,
            bool? m4HumanWatchPrecomp = null,
            bool? m5RoamerStagger = null,
            int? farKinematicMinActive = null)
        {
            if (m1Phys1uReject.HasValue) OptPhys1uReject = m1Phys1uReject.Value;
            if (m2PhysBridgePar.HasValue) OptPhysBridgePar = m2PhysBridgePar.Value;
            if (m3FlatMarch.HasValue) OptFlatMarch = m3FlatMarch.Value;
            if (m4HumanWatchPar.HasValue) OptHumanWatchPar = m4HumanWatchPar.Value;
            if (m4HumanWatchPrecomp.HasValue) OptHumanWatchPrecomp = m4HumanWatchPrecomp.Value;
            if (m5WaveMetering.HasValue) OptWaveMetering = m5WaveMetering.Value;
            if (m5RoamerStagger.HasValue) OptRoamerStagger = m5RoamerStagger.Value;
            if (m6FarKinematic.HasValue) OptFarKinematic = m6FarKinematic.Value;
            if (waveActiveCap.HasValue) WaveActiveCap = Math.Max(4000, Math.Min(100000, waveActiveCap.Value));
            if (farKinematicMinActive.HasValue) FarKinematicMinActive = Math.Max(0, Math.Min(100000, farKinematicMinActive.Value));
        }

        private static bool ParseOptBool(string s, bool fallback)
        {
            if (string.IsNullOrEmpty(s)) return fallback;
            if (s == "1" || string.Equals(s, "true", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "on", StringComparison.OrdinalIgnoreCase))
                return true;
            if (s == "0" || string.Equals(s, "false", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "off", StringComparison.OrdinalIgnoreCase))
                return false;
            return fallback;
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
