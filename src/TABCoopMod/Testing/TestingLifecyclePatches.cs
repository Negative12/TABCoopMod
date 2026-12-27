using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Reflection.Emit;
using DXVision;
using HarmonyLib;
using TABCoopMod.Commands;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Patches;
using TABCoopMod.Sync;

namespace TABCoopMod.Testing
{
    /// <summary>
    /// Wires the test harness into the game loop: optional auto-level-load, F8 single-player
    /// interception toggle, and per-tick hooks for the deterministic replay verifier.
    /// All behaviour is gated on TestHarnessConfig / explicit key press; normal play is unaffected.
    /// </summary>
    [HarmonyPatch]
    public static class TestingLifecyclePatches
    {
        private static bool _autoLoadIssued;
        private static bool _autoLoadKickFade;
        private static double _autoLoadStartTicks = -1.0;
        private static bool _f8Latch;
        private static bool _armIssued;
        private static bool _roleApplied;
        private static bool _menuReady;
        [ThreadStatic] private static Stopwatch _initLevelSw;
        [ThreadStatic] private static Stopwatch _readSaveSw;

        [HarmonyPatch(typeof(DXGame), "StartFrame")]
        [HarmonyPostfix]
        public static void StartFrame_Postfix()
        {
            try
            {
                TestHarnessConfig.Initialize();

                if (TestHarnessConfig.Enabled && !_armIssued)
                {
                    _armIssued = true;
                    DeterministicReplayVerifier.Begin();
                }

                DeterministicReplayVerifier.OnRenderFrame();
                ControlServer.Tick();
                PauseSyncController.Tick();
                HandleSinglePlayerToggle();
                TryApplyRole();
                TryAutoLoad();
                TickAutoLoadFade();
            }
            catch (Exception ex)
            {
                ModLogger.Error("[TestingLifecyclePatches] StartFrame hook failed", ex);
            }
        }

        [HarmonyPatch]
        public static class Patch_LevelSys_InitLevel_TestHooks
        {
            public static MethodBase TargetMethod()
            {
                return AccessTools.Method(GameBridge.TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_InitLevel);
            }

            [HarmonyPrefix]
            public static void Prefix()
            {
                ControlServer.SyntheticMousePosition = null;
                _initLevelSw = Stopwatch.StartNew();
                ModLogger.Info("[LoadTiming] InitLevel started...");
            }

            [HarmonyPostfix]
            public static void Postfix()
            {
                try
                {
                    if (_initLevelSw != null)
                    {
                        _initLevelSw.Stop();
                        ModLogger.Info($"[LoadTiming] InitLevel finished in {_initLevelSw.ElapsedMilliseconds} ms.");
                        _initLevelSw = null;
                    }

                    if (TestHarnessConfig.Intercept)
                    {
                        if (CommandInterceptor.OnLocalCommandCaptured == null)
                            CommandInterceptor.OnLocalCommandCaptured = cmd => CommandExecutor.Execute(cmd);
                        CommandInterceptor.IsInterceptionEnabled = true;
                        ModLogger.Info("[TestHarness] Interception auto-enabled at level init.");
                    }

                    if (TestHarnessConfig.Enabled)
                        DeterministicReplayVerifier.OnLevelInitialized();
                }
                catch (Exception ex)
                {
                    ModLogger.Error("[TestingLifecyclePatches] InitLevel hook failed", ex);
                }
            }
        }

        [HarmonyPatch]
        public static class Patch_ZXGame_ReadSaveFile_Timing
        {
            public static MethodBase TargetMethod()
            {
                return AccessTools.Method(GameBridge.TypeZXGame, ObfuscatedSymbols.Method_ZXGame_ReadSaveFile, new[] { typeof(string) });
            }

            [HarmonyPrefix]
            public static void Prefix(string __0)
            {
                _readSaveSw = Stopwatch.StartNew();
                ModLogger.Info($"[LoadTiming] ReadSaveFile started: {__0}");
            }

            [HarmonyPostfix]
            public static void Postfix()
            {
                if (_readSaveSw != null)
                {
                    _readSaveSw.Stop();
                    ModLogger.Info($"[LoadTiming] ReadSaveFile finished in {_readSaveSw.ElapsedMilliseconds} ms.");
                    _readSaveSw = null;
                }
            }
        }

        [HarmonyPatch(typeof(DXGame), "UpdateGameLogic")]
        [HarmonyPrefix]
        public static void UpdateGameLogic_Prefix_Verifier(DXGame __instance)
        {
            if (!TestHarnessConfig.Enabled) return;
            DeterministicReplayVerifier.OnBeforeLogicTick(__instance?.IAIterationInt ?? 0);
        }

        [HarmonyPatch(typeof(DXGame), "UpdateGameLogic")]
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        public static void UpdateGameLogic_Postfix_Verifier(DXGame __instance)
        {
            if (!TestHarnessConfig.Enabled) return;
            DeterministicReplayVerifier.OnAfterLogicTick(__instance?.IAIterationInt ?? 0);
        }

        private static void HandleSinglePlayerToggle()
        {
            if (!TestHarnessConfig.Enabled) return; // avoid surprising normal players with a hotkey
            var input = DXInputState.Current;
            if (input == null) return;

            bool pressed = input.IsKeyPressed(DXKeys.F8, false);
            if (pressed && !_f8Latch)
            {
                // Never fight a live network session: only toggle the single-player loop.
                if (!CoopSessionManager.IsSessionActive)
                {
                    if (CommandInterceptor.OnLocalCommandCaptured == null)
                        CommandInterceptor.OnLocalCommandCaptured = cmd => CommandExecutor.Execute(cmd);

                    CommandInterceptor.IsInterceptionEnabled = !CommandInterceptor.IsInterceptionEnabled;
                    ModLogger.Info($"[TestHarness] F8 -> single-player interception = {CommandInterceptor.IsInterceptionEnabled}");
                }
            }
            _f8Latch = pressed;
        }

        private static void TryApplyRole()
        {
            if (_roleApplied) return;
            string role = TestHarnessConfig.Role;
            if (string.IsNullOrEmpty(role)) return;
            if (CoopSessionManager.IsSessionActive) return;

            if (string.Equals(role, "host", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    ModLogger.Info("[TestHarness] Auto-starting loopback HOST session.");
                    CoopSessionManager.StartHostSession(useLoopback: true);
                    _roleApplied = true;
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[TestHarness] Host start failed, will retry: {ex.Message}");
                }
            }
            else if (string.Equals(role, "client", StringComparison.OrdinalIgnoreCase))
            {
                // Host may not be listening yet; retry each frame until the blocking connect succeeds.
                try
                {
                    ModLogger.Info("[TestHarness] Auto-joining loopback session as CLIENT.");
                    CoopSessionManager.JoinSession(useLoopback: true, targetAddressOrSteamId: "127.0.0.1:27099");
                    _roleApplied = true;
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[TestHarness] Client join failed, will retry: {ex.Message}");
                }
            }
        }

        private static void TryAutoLoad()
        {
            if (_autoLoadIssued) return;
            // Auto-load is used both by the replay verifier (TABCOOP_TEST) and by the MCP control
            // server (TABCOOP_CONTROL_PORT). In control-only mode the verifier stays disabled.
            if (!TestHarnessConfig.Enabled && !TestHarnessConfig.ControlEnabled) return;
            if (string.IsNullOrEmpty(TestHarnessConfig.AutoLoadSave)) return;
            // The Host must be able to load the level after the session started: its load triggers
            // the snapshot broadcast to peers. Clients never auto-load (they receive the snapshot).
            if (CoopSessionManager.IsSessionActive &&
                CoopSessionManager.Transport != null && !CoopSessionManager.Transport.IsHost)
                return;
            if (!_menuReady) return; // wait until MainMenu.#=zwK_pUIeRBpbp (main-thread init) completes
            if (!GameBridge.IsMainMenuReadyForInput() || GameBridge.IsGameLoading() || GameBridge.IsStartupFadeActive())
                return;

            if (GameBridge.CurrentLevelState != null) return;
            if (DXGame.Current == null) return;

            _autoLoadIssued = true;
            _autoLoadKickFade = true;
            _autoLoadStartTicks = DXHelper_Environment.Ticks;
            string save = TestHarnessConfig.AutoLoadSave;
            ModLogger.Info($"[TestHarness] Auto-loading save: {save}");
            DXGame.Current.InvokeOnStartFrame(() =>
            {
                try
                {
                    DeterministicReplayVerifier.PrepareForLoad();
                    GameBridge.PrepareForProgrammaticLoad();
                    GameBridge.LoadSaveFileAndEnter(save);
                }
                catch (Exception ex)
                {
                    ModLogger.Error($"[TestHarness] Auto-load failed: {save}", ex);
                    _autoLoadIssued = false; // allow a retry next frame
                    _autoLoadKickFade = false;
                }
            });
        }

        private static void TickAutoLoadFade()
        {
            if (!_autoLoadKickFade) return;
            if (GameBridge.CurrentLevelState != null)
            {
                _autoLoadKickFade = false;
                return;
            }
            GameBridge.KickLoadingFade(700.0);
            if (_autoLoadStartTicks > 0 && DXHelper_Environment.Ticks - _autoLoadStartTicks > 60000.0)
                _autoLoadKickFade = false;
        }

        [HarmonyPatch]
        public static class Patch_MainMenu_OnLoad_TestHook
        {
            public static MethodBase TargetMethod()
            {
                return AccessTools.Method(GameBridge.TypeZXSystemMainMenu, ObfuscatedSymbols.Method_MainMenu_OnLoadComplete, Type.EmptyTypes);
            }

            [HarmonyPostfix]
            public static void Postfix()
            {
                _menuReady = true;
                ModLogger.Info("[TestHarness] MainMenu main-thread setup completed (ready for auto-load).");
            }
        }
    }

    /// <summary>
    /// Allows the game to initialize and run cleanly on virtual display adapters (e.g., GameViewer IDDCx / Parsec)
    /// when no physical monitor is attached to the primary GPU, by falling back from legacy Direct3D9 to Direct3DEx
    /// and mapping Pool.Managed textures to Pool.Default + Usage.Dynamic when the fallback is active.
    /// </summary>
    [HarmonyPatch]
    internal static class Patch_DXRender_VirtualDisplayFallback
    {
        public static bool IsDirect3DExFallback;

        private static readonly ConstructorInfo Direct3DCtor =
            AccessTools.Constructor(typeof(SlimDX.Direct3D9.Direct3D), Type.EmptyTypes);

        private static readonly ConstructorInfo TextureCtor7 =
            AccessTools.Constructor(typeof(SlimDX.Direct3D9.Texture), new[]
            {
                typeof(SlimDX.Direct3D9.Device),
                typeof(int),
                typeof(int),
                typeof(int),
                typeof(SlimDX.Direct3D9.Usage),
                typeof(SlimDX.Direct3D9.Format),
                typeof(SlimDX.Direct3D9.Pool)
            });

        private static readonly MethodInfo TextureFromFile2 =
            AccessTools.Method(typeof(SlimDX.Direct3D9.Texture), nameof(SlimDX.Direct3D9.Texture.FromFile), new[]
            {
                typeof(SlimDX.Direct3D9.Device),
                typeof(string)
            });

        private static readonly MethodInfo HelperCreateDirect3D =
            AccessTools.Method(typeof(Patch_DXRender_VirtualDisplayFallback), nameof(CreateDirect3DWithFallback));

        private static readonly MethodInfo HelperCreateTextureCompat =
            AccessTools.Method(typeof(Patch_DXRender_VirtualDisplayFallback), nameof(CreateTextureCompat));

        private static readonly MethodInfo HelperTextureFromFileCompat =
            AccessTools.Method(typeof(Patch_DXRender_VirtualDisplayFallback), nameof(TextureFromFileCompat));

        [HarmonyTargetMethods]
        public static IEnumerable<MethodBase> TargetMethods()
        {
            var renderType = typeof(DXPlatform_Desktop.DXRender_SlimDX);
            string[] methodNames =
            {
                "D3DCreateDevice",
                "TexturaFromImage",
                "TexturaDeBitmapARGB4",
                "TexturaDeBitmapARGB4Old",
                "TexturaDeBitmap8BitsAlpha",
                "TexturaDeBitmap8BitsAlphaOld",
                "TexturaDeBitmapA1RGB5",
                "TexturaDeBitmapA4L4",
                "TexturaDeBitmapA4L4Old"
            };

            foreach (string name in methodNames)
            {
                var m = AccessTools.Method(renderType, name);
                if (m != null)
                    yield return m;
                else
                    ModLogger.Warn($"[D3D9Fallback] Could not find method DXRender_SlimDX.{name}");
            }
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var inst in instructions)
            {
                if (inst.opcode == OpCodes.Newobj && Direct3DCtor != null && Equals(inst.operand, Direct3DCtor))
                {
                    yield return new CodeInstruction(OpCodes.Call, HelperCreateDirect3D)
                    {
                        labels = inst.labels,
                        blocks = inst.blocks
                    };
                }
                else if (inst.opcode == OpCodes.Newobj && TextureCtor7 != null && Equals(inst.operand, TextureCtor7))
                {
                    yield return new CodeInstruction(OpCodes.Call, HelperCreateTextureCompat)
                    {
                        labels = inst.labels,
                        blocks = inst.blocks
                    };
                }
                else if ((inst.opcode == OpCodes.Call || inst.opcode == OpCodes.Callvirt) && TextureFromFile2 != null && Equals(inst.operand, TextureFromFile2))
                {
                    yield return new CodeInstruction(OpCodes.Call, HelperTextureFromFileCompat)
                    {
                        labels = inst.labels,
                        blocks = inst.blocks
                    };
                }
                else
                {
                    yield return inst;
                }
            }
        }

        public static SlimDX.Direct3D9.Direct3D CreateDirect3DWithFallback()
        {
            var d3d = new SlimDX.Direct3D9.Direct3D();
            try
            {
                d3d.GetDeviceCaps(0, SlimDX.Direct3D9.DeviceType.Hardware);
                IsDirect3DExFallback = false;
                return d3d;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[D3D9Fallback] Legacy Direct3D.GetDeviceCaps(0, Hardware) failed ({ex.Message}); falling back to Direct3DEx for virtual display adapter.");
                try { d3d.Dispose(); } catch { }
                IsDirect3DExFallback = true;
                return new SlimDX.Direct3D9.Direct3DEx();
            }
        }

        public static SlimDX.Direct3D9.Texture CreateTextureCompat(
            SlimDX.Direct3D9.Device device, int width, int height, int levelCount,
            SlimDX.Direct3D9.Usage usage, SlimDX.Direct3D9.Format format, SlimDX.Direct3D9.Pool pool)
        {
            if (IsDirect3DExFallback && pool == SlimDX.Direct3D9.Pool.Managed)
            {
                pool = SlimDX.Direct3D9.Pool.Default;
                usage |= SlimDX.Direct3D9.Usage.Dynamic;
            }
            return new SlimDX.Direct3D9.Texture(device, width, height, levelCount, usage, format, pool);
        }

        public static SlimDX.Direct3D9.Texture TextureFromFileCompat(SlimDX.Direct3D9.Device device, string fileName)
        {
            if (IsDirect3DExFallback)
            {
                return SlimDX.Direct3D9.Texture.FromFile(
                    device, fileName, -1, -1, -1,
                    SlimDX.Direct3D9.Usage.None, SlimDX.Direct3D9.Format.Unknown,
                    SlimDX.Direct3D9.Pool.Default, SlimDX.Direct3D9.Filter.Default,
                    SlimDX.Direct3D9.Filter.Default, 0);
            }
            return SlimDX.Direct3D9.Texture.FromFile(device, fileName);
        }
    }

    /// <summary>
    /// Opt-in test/benchmark helper that grants invulnerability to all CommandCenters when enabled
    /// via TABCOOP_CC_INVULN=1, ControlServer ("set_cc_invuln"), or persisted save ScriptVariables
    /// ("TABCOOP_CC_INVULN" = "1"). Normal gameplay levels are completely unaffected.
    /// </summary>
    public static class CommandCenterInvulnerability
    {
        private static volatile bool _runtimeOverride;
        private static volatile bool _scriptVarFlag;

        public static bool IsActive =>
            TestHarnessConfig.InvulnerableCommandCenters || _runtimeOverride || _scriptVarFlag;

        public static void SetRuntimeOverride(bool enabled)
        {
            _runtimeOverride = enabled;
        }

        public static void ResetLevelFlag()
        {
            _runtimeOverride = false;
            _scriptVarFlag = false;
        }

        public static void OnNewLevelLoaded()
        {
            _runtimeOverride = false;
            RefreshFromCurrentLevel();
        }

        public static void RefreshFromCurrentLevel()
        {
            _scriptVarFlag = GameBridge.ReadCommandCenterInvulnerableFlagFromScriptVars();
            if (IsActive)
                ModLogger.Info($"[TestHarness] CommandCenter invulnerability active (env={TestHarnessConfig.InvulnerableCommandCenters}, runtime={_runtimeOverride}, saveVar={_scriptVarFlag}).");
        }
    }

    [HarmonyPatch]
    internal static class CommandCenterLifeDamagePatch
    {
        private static Type _typeZombieDmgEnum;
        private static FieldInfo _fCurLife;
        private static FieldInfo _fPendingDelta;

        private static IEnumerable<MethodBase> TargetMethods()
        {
            var asm = GameBridge.GameAssembly;
            var tLife = asm?.GetType("ZX.Components.CLife");
            if (tLife == null) yield break;
            _typeZombieDmgEnum = asm.GetType("ZX.ZXDamageType");
            _fCurLife = AccessTools.Field(tLife, ObfuscatedSymbols.Field_CLife_CurrentLife);
            _fPendingDelta = AccessTools.Field(tLife, ObfuscatedSymbols.Field_CLife_PendingDelta);

            if (_typeZombieDmgEnum != null)
            {
                var m1 = AccessTools.Method(tLife, ObfuscatedSymbols.Method_CLife_ApplyDamage, new[] { typeof(int), typeof(bool), _typeZombieDmgEnum });
                if (m1 != null) yield return m1;
            }
            var m2 = AccessTools.Method(tLife, ObfuscatedSymbols.Method_CLife_ApplyDamage2Arg, new[] { typeof(int), typeof(bool) });
            if (m2 != null) yield return m2;
        }

        [HarmonyPrefix]
        public static bool Prefix(DXComponent __instance, ref int __0, ref bool __result)
        {
            if (__instance == null)
                return true;
            var ent = __instance.Entity;
            if (ent == null)
                return true;
            if (RingBench.IsActive && RingBench.ProtectBenchUnits && RingBench.IsProtectedBenchEntity(ent.ID))
            {
                __result = false;
                return false;
            }
            if (GameBridge.TypeCommandCenter == null || !GameBridge.TypeCommandCenter.IsInstanceOfType(ent))
                return true;

            if (CommandCenterInvulnerability.IsActive)
            {
                __result = false;
                return false;
            }

            // On multiplayer Clients (and on Host while a lockstep SyncCommandCenterState infection
            // command is in flight), clamp non-authoritative combat hits on CommandCenters so
            // Life + PendingDelta stays >= 1 until Host's lockstep SyncCommandCenterState or LevelEnd executes.
            if (__0 > 0
                && Sync.CoopSessionManager.IsSessionActive
                && Sync.CoopSessionManager.IsInSyncedLevel
                && Sync.CoopSessionManager.Transport != null
                && (!Sync.CoopSessionManager.Transport.IsHost
                    || Sync.FactionOwnershipTracker.IsPendingCcInfectionSync(ent.ID, DXGame.Current?.IAIterationInt ?? -1))
                && !Sync.FactionOwnershipTracker.IsApplyingSyncedCcState
                && !Commands.CommandExecutor.IsReplayingCommand
                && _fCurLife != null
                && _fPendingDelta != null)
            {
                try
                {
                    int curLife = (int)_fCurLife.GetValue(__instance);
                    int pendingDelta = (int)_fPendingDelta.GetValue(__instance);
                    int maxNonLethal = (curLife + pendingDelta) - 1;
                    if (maxNonLethal <= 0)
                    {
                        __result = false;
                        return false;
                    }
                    if (__0 > maxNonLethal)
                        __0 = maxNonLethal;
                }
                catch { }
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(DXGame), "ProcessInputEvents")]
    public static class Patch_DXGame_ProcessInputEvents_SyntheticCursor
    {
        [HarmonyPostfix]
        public static void Postfix()
        {
            Point? synth = ControlServer.SyntheticMousePosition;
            if (synth.HasValue && TestHarnessConfig.ControlPort > 0 && DXInputState.Current?.Mouse != null)
                DXInputState.Current.Mouse.Position = synth.Value;
        }
    }
}
