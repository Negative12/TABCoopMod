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

        /// <summary>
        /// Deterministic fixed-point 2D collision backend replacing Chipmunk2D in synced/deterministic sessions
        /// (default on; set TABCOOP_DET_PHYSICS=0 for legacy Chipmunk2D fallback). Host setting propagates via SessionStart.
        /// </summary>
        public static bool DeterministicPhysics { get; private set; } = true;

        /// <summary>True when TABCOOP_DET_PHYSICS env var was explicitly set (takes precedence over lobby UI preference).</summary>
        public static bool HasDeterministicPhysicsEnv { get; private set; }

        /// <summary>Iteration count for the deterministic fixed-point solver (TABCOOP_DET_PHYSICS_ITERS, default 8).</summary>
        public static int DeterministicPhysicsIterations { get; private set; } = 8;

        /// <summary>Parallel worker cap for the deterministic fixed-point solver (TABCOOP_DET_PHYSICS_WORKERS, 0 = auto from ParallelWorkers).</summary>
        public static int DeterministicPhysicsWorkers { get; private set; }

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

        /// <summary>Global lossless engine fix: static zero-alloc cache for DXNode.NodesWithHigherPriority.Where(IsFixed) inside DXBehaviour&lt;BData&gt;.Run (TABCOOP_OPT_BEH_FIXED_CACHE, default true).</summary>
        public static bool OptBehFixedCache { get; private set; } = true;

        /// <summary>Two-phase parallel logic executor for non-Zone0 safe zombies &amp; Zone-0 4-color tiles (default on; TABCOOP_EXP_PAR_LOGIC=0 disables).</summary>
        public static bool ExperimentalParallelLogic { get; private set; } = true;

        /// <summary>Tier-2A: 4-Color 24x24 Super-Tile Zone-0 parallel execution inside ExperimentalParallelLogic (TABCOOP_EXP_ZONE0_4COLOR, default true).</summary>
        public static bool ExpZone0FourColor { get; private set; } = true;

        /// <summary>True when TABCOOP_EXP_PAR_LOGIC was explicitly supplied in the process environment, overriding the lobby UI toggle.</summary>
        public static bool HasExperimentalParallelLogicEnv { get; private set; }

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
        /// Optional heterogeneous CPU logic-input probe (TABCOOP_HETERO_LOGIC_ULP=1..16, default 0):
        /// perturbs incoming game-logic float forces/velocities/impulses fed into DeterministicPhysicsEngine
        /// by deterministic +-1..N ULPs before fixed-point conversion to test cross-CPU float immunity
        /// under DetPhys with async alignment disabled. Zero overhead when 0.
        /// </summary>
        public static int HeteroLogicUlp { get; private set; }

        /// <summary>
        /// Optional read-only empirical ULP quantization-boundary crossing profiler (TABCOOP_PROBE_ULP_CROSS=1, default false):
        /// measures exact non-zero call counts and empirical +-1 ULP rounding-boundary crossing rates across
        /// SetVelocity / SetForce / AddForce / ApplyImpulse / WriteForceDirect during real gameplay. Zero overhead when false.
        /// </summary>
        public static bool ProbeUlpCross { get; private set; }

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

        /// <summary>
        /// Opt-in truly silent background test mode (TABCOOP_SILENT_BG=1): runs the full D3D9 GPU render
        /// &amp; simulation loop on a never-shown hidden HWND without creating any virtual display, touching
        /// Windows display topology/DPI, flashing on the primary monitor, stealing focus, or writing Configuration.txt.
        /// </summary>
        public static bool SilentBackground { get; private set; }

        /// <summary>
        /// Opt-in zero-GPU headless simulation mode inside SilentBackground (TABCOOP_HEADLESS_NO_RENDER=1):
        /// keeps hidden D3D9 device for level initialization and offscreen capture_panorama, but bypasses
        /// in-level DXScene.RenderObject scene-graph traversal and DXScene.DrawScene GPU rendering/Present.
        /// </summary>
        public static bool HeadlessNoRender { get; private set; }

        /// <summary>Logical offscreen backbuffer width in SilentBackground mode (TABCOOP_BG_SIZE, default 1280 or per-slot hetero profile).</summary>
        public static int BackgroundWidth { get; private set; } = 1280;

        /// <summary>Logical offscreen backbuffer height in SilentBackground mode (TABCOOP_BG_SIZE, default 720 or per-slot hetero profile).</summary>
        public static int BackgroundHeight { get; private set; } = 720;

        /// <summary>
        /// Audio backend mode in SilentBackground mode (TABCOOP_BG_AUDIO):
        /// "bass_muted" (default: runs real SoundPlayer_Bass + DXSoundSystem with channel volume forced to 0f),
        /// "null" (zero-RNG SilentNullSoundPlayer without audio hardware init), or "on" (normal audible audio).
        /// </summary>
        public static string BackgroundAudioMode { get; private set; } = "on";

        /// <summary>Backward-compatible flag: true whenever SilentBackground suppresses audible output ("bass_muted" or "null").</summary>
        public static bool BackgroundMute => !string.Equals(BackgroundAudioMode, "on", StringComparison.OrdinalIgnoreCase);

        /// <summary>Target render FPS cap in SilentBackground mode (TABCOOP_BG_FPS, default 60 or per-slot hetero profile; 0 = uncapped).</summary>
        public static int BackgroundTargetFps { get; private set; } = 60;

        /// <summary>
        /// When true (TABCOOP_BG_HETERO=1), assigns intentionally asymmetric resolution, aspect ratio, render FPS,
        /// and simulated focus state across instances (Slot 0: 1600x900@120fps Focused, Slot 1: 1280x800@30fps Unfocused,
        /// Slot 2: 1440x900@48fps Focused) so multi-instance/replay tests actively catch FPS- and viewport-coupled desyncs.
        /// </summary>
        public static bool BackgroundHetero { get; private set; }

        /// <summary>Resolved instance slot (0..2) used to select heterogeneous SilentBackground profiles.</summary>
        public static int BackgroundSlot { get; private set; }

        /// <summary>Simulated DXGame.Focused value in SilentBackground mode (TABCOOP_BG_FOCUS=0|1|auto; never activates OS window).</summary>
        public static bool BackgroundSimulatedFocused { get; private set; }

        /// <summary>
        /// Opt-in synthetic cursor hover sweep inside the central viewport (TABCOOP_BG_HOVER_SWEEP=1) to exercise
        /// OCellAreaCursor / hover hit-testing / UpdateObjectCursor paths in SilentBackground sync stress tests
        /// without moving the user's real OS mouse.
        /// </summary>
        public static bool BackgroundHoverSweep { get; private set; }

        /// <summary>
        /// Optional explicit initial window bounds "X,Y,W,H" (TABCOOP_WINDOW_BOUNDS) for visible virtual-display
        /// sessions so the window is born directly on the target monitor without flashing on the primary screen.
        /// </summary>
        public static System.Drawing.Rectangle? WindowBoundsOverride { get; private set; }

        /// <summary>Suppresses initial Focus/Activate/BringToFront when spawning a visible test window (TABCOOP_NO_ACTIVATE=1).</summary>
        public static bool WindowNoActivate { get; private set; }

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
            int cpuCount = Math.Max(1, Environment.ProcessorCount);
            int defaultWorkers = cpuCount <= 4 ? cpuCount : Math.Min(8, Math.Max(4, cpuCount - 2));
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
            OptBehFixedCache = ParseOptBool(Env("TABCOOP_OPT_BEH_FIXED_CACHE"), true);
            string expParLogicEnv = Env("TABCOOP_EXP_PAR_LOGIC");
            HasExperimentalParallelLogicEnv = !string.IsNullOrWhiteSpace(expParLogicEnv);
            ExperimentalParallelLogic = ParseOptBool(expParLogicEnv, true);
            ExpZone0FourColor = ParseOptBool(Env("TABCOOP_EXP_ZONE0_4COLOR"), true);
            string detPhysEnv = Env("TABCOOP_DET_PHYSICS");
            HasDeterministicPhysicsEnv = !string.IsNullOrWhiteSpace(detPhysEnv);
            DeterministicPhysics = ParseOptBool(detPhysEnv, true);
            DeterministicPhysicsIterations = Math.Max(1, Math.Min(32, ParseInt(Env("TABCOOP_DET_PHYSICS_ITERS"), 8)));
            DeterministicPhysicsWorkers = Math.Max(0, Math.Min(8, ParseInt(Env("TABCOOP_DET_PHYSICS_WORKERS"), 0)));
            WaveActiveCap = Math.Max(4000, Math.Min(100000, ParseInt(Env("TABCOOP_WAVE_ACTIVE_CAP"), defWaveCap)));
            FarKinematicMinActive = Math.Max(0, Math.Min(100000, ParseInt(Env("TABCOOP_FAR_KIN_MIN_BODIES"), defFarKinMin)));
            HeteroPhysUlp = Math.Max(0, Math.Min(4096, ParseInt(Env("TABCOOP_HETERO_PHYS_ULP"), 0)));
            HeteroLogicUlp = Math.Max(0, Math.Min(16, ParseInt(Env("TABCOOP_HETERO_LOGIC_ULP"), 0)));
            ProbeUlpCross = ParseOptBool(Env("TABCOOP_PROBE_ULP_CROSS"), false);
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

            SilentBackground = ParseOptBool(Env("TABCOOP_SILENT_BG"), false);
            HeadlessNoRender = SilentBackground && ParseOptBool(Env("TABCOOP_HEADLESS_NO_RENDER"), false);
            BackgroundHetero = ParseOptBool(Env("TABCOOP_BG_HETERO"), false);
            BackgroundSlot = ResolveBackgroundSlot(Env("TABCOOP_BG_SLOT"), Role, ReplayRun, ControlPort);
            BackgroundHoverSweep = ParseOptBool(Env("TABCOOP_BG_HOVER_SWEEP"), false);
            ResolveBackgroundProfile(
                SilentBackground,
                BackgroundHetero,
                BackgroundSlot,
                Env("TABCOOP_BG_SIZE"),
                Env("TABCOOP_BG_FPS"),
                Env("TABCOOP_BG_FOCUS"),
                Env("TABCOOP_BG_AUDIO"),
                Env("TABCOOP_BG_MUTE"),
                out int bgW,
                out int bgH,
                out int bgFps,
                out bool bgSimFocus,
                out string bgAudioMode);
            BackgroundWidth = bgW;
            BackgroundHeight = bgH;
            BackgroundTargetFps = bgFps;
            BackgroundSimulatedFocused = bgSimFocus;
            BackgroundAudioMode = bgAudioMode;
            WindowBoundsOverride = TryParseBoundsSpec(Env("TABCOOP_WINDOW_BOUNDS"), out var wb) ? wb : (System.Drawing.Rectangle?)null;
            WindowNoActivate = ParseOptBool(Env("TABCOOP_NO_ACTIVATE"), SilentBackground || WindowBoundsOverride.HasValue);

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
                    m4Precomp = true;
                    m5WaveMetering = false;
                    m5RoamerStagger = false;
                    m6FarKinematic = false;
                    waveActiveCap = 25000;
                    farKinematicMinActive = 0;
                    break;
                case "metering":
                    normalizedPreset = "metering";
                    m1 = m2 = m3 = m4 = true;
                    m4Precomp = true;
                    m5WaveMetering = true;
                    m5RoamerStagger = true;
                    m6FarKinematic = false;
                    waveActiveCap = 22000;
                    farKinematicMinActive = 0;
                    break;
                case "kinematic":
                    normalizedPreset = "kinematic";
                    m1 = m2 = m3 = m4 = true;
                    m4Precomp = true;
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
                    m4Precomp = true;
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
                    m4Precomp = true;
                    m5WaveMetering = true;
                    m5RoamerStagger = true;
                    m6FarKinematic = true;
                    waveActiveCap = 18000;
                    farKinematicMinActive = 8000;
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

        public static int ResolveBackgroundSlot(string explicitSlotEnv, string role, int replayRun, int controlPort)
        {
            if (!string.IsNullOrWhiteSpace(explicitSlotEnv) && int.TryParse(explicitSlotEnv.Trim(), out int explicitSlot) && explicitSlot >= 0)
                return explicitSlot % 3;

            if (!string.IsNullOrWhiteSpace(role))
            {
                string r = role.Trim().ToLowerInvariant();
                if (r.Contains("p3") || r.Contains("client2") || r.Contains("client_2"))
                    return 2;
                if (r.Contains("client") || r.Contains("p2"))
                    return 1;
                if (r.Contains("host") || r.Contains("p1"))
                    return 0;
            }

            if (replayRun > 0)
                return (replayRun - 1) % 3;

            if (controlPort > 0)
            {
                int digit = controlPort % 10;
                if (digit >= 1 && digit <= 9)
                    return (digit - 1) % 3;
                return controlPort % 3;
            }

            try
            {
                int count = System.Diagnostics.Process.GetProcessesByName("TheyAreBillions").Length;
                return Math.Max(0, count - 1) % 3;
            }
            catch
            {
                return 0;
            }
        }

        public static void ResolveBackgroundProfile(
            bool silentBg,
            bool hetero,
            int slot,
            string sizeSpec,
            string fpsSpec,
            string focusSpec,
            string audioSpec,
            string legacyMuteSpec,
            out int width,
            out int height,
            out int targetFps,
            out bool simFocused,
            out string audioMode)
        {
            int normSlot = ((slot % 3) + 3) % 3;

            // Default baselines: uniform 1280x720@60 unfocused, or intentionally asymmetric hetero profiles:
            //   Slot 0 (Host / Pass 1): 1600x900 (16:9), 120 FPS, Focused=true
            //   Slot 1 (Client / Pass 2): 1280x800 (16:10), 30 FPS, Focused=false
            //   Slot 2 (P3): 1440x900 (16:10), 48 FPS, Focused=true
            int defW = 1280, defH = 720, defFps = 60;
            bool defFocus = false;
            if (hetero)
            {
                switch (normSlot)
                {
                    case 0: defW = 1600; defH = 900; defFps = 120; defFocus = true; break;
                    case 1: defW = 1280; defH = 800; defFps = 30; defFocus = false; break;
                    default: defW = 1440; defH = 900; defFps = 48; defFocus = true; break;
                }
            }

            width = defW;
            height = defH;
            string pickedSize = SelectPipeSlotToken(sizeSpec, normSlot);
            if (TryParseSizeSpec(pickedSize, out int parsedW, out int parsedH))
            {
                width = parsedW;
                height = parsedH;
            }

            targetFps = defFps;
            string pickedFps = SelectPipeSlotToken(fpsSpec, normSlot);
            if (!string.IsNullOrWhiteSpace(pickedFps) && int.TryParse(pickedFps.Trim(), out int parsedFps))
            {
                targetFps = Math.Max(0, Math.Min(240, parsedFps));
            }

            string pickedFocus = SelectPipeSlotToken(focusSpec, normSlot);
            if (string.IsNullOrWhiteSpace(pickedFocus) || string.Equals(pickedFocus.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
            {
                simFocused = defFocus;
            }
            else
            {
                simFocused = ParseOptBool(pickedFocus, defFocus);
            }

            // Audio mode: explicit TABCOOP_BG_AUDIO takes precedence; else legacy TABCOOP_BG_MUTE; else bass_muted in silentBg.
            if (!string.IsNullOrWhiteSpace(audioSpec))
            {
                string a = audioSpec.Trim().ToLowerInvariant();
                if (a == "null" || a == "none" || a == "silent_null")
                    audioMode = "null";
                else if (a == "on" || a == "audible" || a == "normal" || a == "0")
                    audioMode = "on";
                else
                    audioMode = "bass_muted";
            }
            else if (!string.IsNullOrWhiteSpace(legacyMuteSpec))
            {
                audioMode = ParseOptBool(legacyMuteSpec, silentBg) ? "bass_muted" : "on";
            }
            else
            {
                audioMode = silentBg ? "bass_muted" : "on";
            }
        }

        private static string SelectPipeSlotToken(string spec, int slot)
        {
            if (string.IsNullOrWhiteSpace(spec)) return null;
            if (spec.IndexOf('|') < 0) return spec.Trim();
            string[] tokens = spec.Split('|');
            if (tokens.Length == 0) return null;
            return tokens[slot % tokens.Length].Trim();
        }

        public static bool TryParseSizeSpec(string spec, out int width, out int height)
        {
            width = 1280;
            height = 720;
            if (string.IsNullOrWhiteSpace(spec)) return false;
            string[] parts = spec.Trim().Split(new[] { 'x', 'X', ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2) return false;
            if (!int.TryParse(parts[0].Trim(), out int w) || !int.TryParse(parts[1].Trim(), out int h))
                return false;
            if (w < 640 || w > 3840 || h < 360 || h > 2160)
                return false;
            width = w;
            height = h;
            return true;
        }

        public static bool TryParseBoundsSpec(string spec, out System.Drawing.Rectangle rect)
        {
            rect = System.Drawing.Rectangle.Empty;
            if (string.IsNullOrWhiteSpace(spec)) return false;
            string[] parts = spec.Trim().Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 4) return false;
            if (!int.TryParse(parts[0].Trim(), out int x)
                || !int.TryParse(parts[1].Trim(), out int y)
                || !int.TryParse(parts[2].Trim(), out int w)
                || !int.TryParse(parts[3].Trim(), out int h))
                return false;
            if (w < 320 || w > 7680 || h < 200 || h > 4320)
                return false;
            rect = new System.Drawing.Rectangle(x, y, w, h);
            return true;
        }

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
