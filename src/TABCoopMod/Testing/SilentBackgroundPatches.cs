using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using DXPlatform_Desktop;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using SlimDX.Direct3D9;
using TABCoopMod.Core;

namespace TABCoopMod.Testing
{
    /// <summary>
    /// Deterministic, zero-RNG null audio backend used when TABCOOP_BG_AUDIO=null (or as fallback
    /// on audio-less headless machines), avoiding DXSoundPlayer_Null's call to DXRandom.Global.NextUInt()
    /// which could shift non-scoped global RNG state.
    /// </summary>
    public sealed class SilentNullSoundPlayer : DXSoundPlayer, IDisposable
    {
        private int _nextHandle;

        public override void Clear() { }
        public void Dispose() { }
        public override void Finish() { }
        public override float GetSoundSpeed(object handle) => 1f;
        public override float GetSoundVolume(object handle) => 1f;
        public override void Init() { }
        public override bool IsSoundLoopped(object handle) => false;
        public override bool IsSoundPaused(object handle) => false;
        public override bool IsSoundStopped(object handle) => true;

        public override int LoadSound(string fileName, bool loop = false, bool is3D = false)
        {
            int id = Interlocked.Increment(ref _nextHandle);
            return id <= 0 ? 1 : id;
        }

        public override void PauseAll(bool pause) { }
        public override void PlaySound(object handle) { }
        public override void SetActorPosition(PointF value, float height = 0f) { }
        public override void SetSoundDistances(object handle, float minDistante, float maxDistance) { }
        public override void SetSoundPan(object handle, float pan) { }
        public override void SetSoundPaused(object handle, bool pause) { }
        public override void SetSoundPosition(object handle, PointF position, float height = 0f) { }
        public override void SetSoundSpeed(object handle, float speed) { }
        public override void SetSoundTime(object handle, double second) { }
        public override void SetSoundVolume(object handle, float volume) { }
        public override void StopSound(object handle) { }
        public override void UnLoadSound(object handle) { }
        public override void Update() { }
    }

    internal static class SilentBackgroundState
    {
        private static readonly FieldInfo FiPlatformRenderer =
            AccessTools.Field(typeof(DXPlatform_DirectX), "_Renderer");
        private static readonly FieldInfo FiPlatformSoundPlayer =
            AccessTools.Field(typeof(DXPlatform_DirectX), "_SoundPlayer");
        private static readonly FieldInfo FiRenderPresentParams =
            AccessTools.Field(typeof(DXRender_SlimDX), "_D3DPresentationParameters");

        private const uint PM_REMOVE = 0x0001;
        private const uint WM_QUIT = 0x0012;
        private const int GWL_EXSTYLE = -20;
        private const long WS_EX_TOOLWINDOW = 0x00000080L;
        private const long WS_EX_NOACTIVATE = 0x08000000L;

        private static int _hoverSweepFrame;

        [StructLayout(LayoutKind.Sequential)]
        internal struct NativeMsg
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int ptX;
            public int ptY;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool PeekMessage(out NativeMsg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool TranslateMessage(ref NativeMsg lpMsg);

        [DllImport("user32.dll")]
        internal static extern IntPtr DispatchMessage(ref NativeMsg lpMsg);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        internal static bool IsSilentBackgroundActive
        {
            get
            {
                TestHarnessConfig.Initialize();
                return TestHarnessConfig.SilentBackground;
            }
        }

        internal static bool IsBassMutedActive
        {
            get
            {
                TestHarnessConfig.Initialize();
                return TestHarnessConfig.SilentBackground
                    && string.Equals(TestHarnessConfig.BackgroundAudioMode, "bass_muted", StringComparison.OrdinalIgnoreCase);
            }
        }

        internal static bool IsNullAudioActive
        {
            get
            {
                TestHarnessConfig.Initialize();
                return TestHarnessConfig.SilentBackground
                    && string.Equals(TestHarnessConfig.BackgroundAudioMode, "null", StringComparison.OrdinalIgnoreCase);
            }
        }

        internal static bool HasWindowBoundsOverride
        {
            get
            {
                TestHarnessConfig.Initialize();
                return !TestHarnessConfig.SilentBackground && TestHarnessConfig.WindowBoundsOverride.HasValue;
            }
        }

        internal static bool ShouldSuppressWindowActivation()
        {
            TestHarnessConfig.Initialize();
            return TestHarnessConfig.SilentBackground || TestHarnessConfig.WindowNoActivate;
        }

        internal static void ApplyHiddenExStyles(IntPtr hwnd, bool includeToolWindow)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                long ex = GetWindowLongPtr64(hwnd, GWL_EXSTYLE).ToInt64();
                long desired = ex | WS_EX_NOACTIVATE;
                if (includeToolWindow)
                    desired |= WS_EX_TOOLWINDOW;
                if (desired != ex)
                    SetWindowLongPtr64(hwnd, GWL_EXSTYLE, new IntPtr(desired));
            }
            catch { }
        }

        internal static void SetPlatformRenderer(DXPlatform_DirectX platform, DXRender_SlimDX renderer)
        {
            FiPlatformRenderer?.SetValue(platform, renderer);
        }

        internal static void SetPlatformSoundPlayer(DXPlatform_DirectX platform, DXSoundPlayer player)
        {
            FiPlatformSoundPlayer?.SetValue(platform, player);
        }

        internal static PresentParameters GetRenderPresentParams(DXRender_SlimDX renderer)
        {
            return FiRenderPresentParams?.GetValue(renderer) as PresentParameters;
        }

        internal static Point ComputeSyntheticSilentMousePosition()
        {
            Point? explicitSynth = ControlServer.SyntheticMousePosition;
            if (explicitSynth.HasValue)
                return explicitSynth.Value;

            if (TestHarnessConfig.BackgroundHoverSweep
                && GameBridge.CurrentLevelState != null
                && !DXModalScreen.IsInModal)
            {
                // Orbit gently inside the central map viewport (30%..70% W, 25%..65% H), safely away from
                // HUD panels, minimap, and viewport borders, to exercise hover/OCellAreaCursor paths without
                // moving the user's real OS cursor.
                int f = ++_hoverSweepFrame;
                double angle = (f * 0.09) + (TestHarnessConfig.BackgroundSlot * 2.1);
                int w = TestHarnessConfig.BackgroundWidth;
                int h = TestHarnessConfig.BackgroundHeight;
                int x = (int)(w * (0.50 + 0.18 * Math.Cos(angle)));
                int y = (int)(h * (0.42 + 0.16 * Math.Sin(angle * 0.73)));
                return new Point(x, y);
            }

            return new Point(-9999, -9999);
        }

        internal static void RunSilentMessageAndRenderLoop(DXPlatform_DirectX platform)
        {
            DXGame game = platform.GameWindow;
            Form win = platform.Window;
            int targetFps = TestHarnessConfig.BackgroundTargetFps;
            double targetFrameMs = targetFps > 0 ? (1000.0 / targetFps) : 0.0;
            bool simFocused = TestHarnessConfig.BackgroundSimulatedFocused;
            double swTickToMs = 1000.0 / Stopwatch.Frequency;

            ModLogger.InfoImmediate(
                $"[SilentBg] Entering hidden render loop (slot={TestHarnessConfig.BackgroundSlot}, hetero={TestHarnessConfig.BackgroundHetero}, " +
                $"size={TestHarnessConfig.BackgroundWidth}x{TestHarnessConfig.BackgroundHeight}, targetFps={targetFps}, " +
                $"simFocused={simFocused}, audio={TestHarnessConfig.BackgroundAudioMode}, hoverSweep={TestHarnessConfig.BackgroundHoverSweep}).");

            while (game != null && !game.Disposing && win != null && !win.IsDisposed)
            {
                while (PeekMessage(out NativeMsg msg, IntPtr.Zero, 0, 0, PM_REMOVE))
                {
                    if (msg.message == WM_QUIT)
                        return;
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }

                if (game.Disposing || win.IsDisposed)
                    break;

                game.Visible = true;
                if (game.Focused != simFocused)
                    game.Focused = simFocused;

                int simTickBeforeRender = game.IAIterationInt;
                long frameStartTs = Stopwatch.GetTimestamp();
                try
                {
                    if (game.Scene != null)
                    {
                        game.OnRender();
                    }
                }
                catch (Exception ex)
                {
                    ModLogger.Error("[SilentBg] Unhandled exception in game.OnRender()", ex);
                    throw;
                }

                if (targetFrameMs > 0.0)
                {
                    double elapsedMs = (Stopwatch.GetTimestamp() - frameStartTs) * swTickToMs;
                    int remainMs = (int)(targetFrameMs - elapsedMs);
                    if (remainMs >= 1)
                    {
                        Thread.Sleep(remainMs);
                    }
                }
                else
                {
                    int idleSleepMs = ComputeHeadlessIdleSleepMs(
                        TestHarnessConfig.HeadlessNoRender,
                        targetFrameMs,
                        game.Paused,
                        Determinism.LockstepClock.PausedBySession,
                        GameBridge.CurrentLevelState != null,
                        GameBridge.IsGameLoading(),
                        Sync.CoopSessionManager.IsSessionActive,
                        game.IAIterationInt != simTickBeforeRender);
                    if (idleSleepMs > 0)
                    {
                        Thread.Sleep(idleSleepMs);
                    }
                }
            }
        }

        /// <summary>
        /// Computes idle sleep duration (ms) for unlocked HeadlessNoRender loops so main menu, lobby,
        /// loading, engine/co-op session pauses, and co-op inter-tick / TickGate waits do not busy-spin CPU cores,
        /// while keeping active singleplayer HeadlessNoRender turbo simulation at 0ms sleep.
        /// </summary>
        internal static int ComputeHeadlessIdleSleepMs(
            bool headlessNoRender,
            double targetFrameMs,
            bool enginePaused,
            bool sessionPaused,
            bool hasLevelState,
            bool isLoading,
            bool isCoopSessionActive,
            bool simTickAdvanced)
        {
            if (!headlessNoRender || targetFrameMs > 0.0)
                return 0;
            if (enginePaused || sessionPaused || !hasLevelState || isLoading)
                return 4;
            if (ControlServer.SyncStepMode && ControlServer.PendingStepTicks <= 0)
                return 1;
            if (isCoopSessionActive && !simTickAdvanced)
                return 1;
            return 0;
        }

        private static Action<DXScene, DXObject> _fastSceneRenderObject;
        private static Func<DXScene, bool> _fastSceneDrawScene;
        private static Action<DXScene> _fastSceneUpdateCameraArea;
        private static Action<DXGame> _fastGameWaitForLogic;
        private static Action<DXGame> _fastGameOnStartFrame;
        private static Action<DXGame> _fastGameUpdateLogic;
        private static Action<DXSystem> _fastSystemOnStartFrame;
        private static volatile bool _headlessRenderLogged;

        private static Action<T> CompileVoidInstanceCall<T>(MethodInfo target, string name)
        {
            if (target == null) return null;
            var dm = new DynamicMethod(name, typeof(void), new[] { typeof(T) }, typeof(T), true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit( target.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, target);
            il.Emit(OpCodes.Ret);
            return (Action<T>)dm.CreateDelegate(typeof(Action<T>));
        }

        private static void EnsureSceneRenderDelegates()
        {
            if (_fastSceneRenderObject != null && _fastSceneDrawScene != null && _fastGameUpdateLogic != null)
                return;

            MethodInfo mRenderObj = AccessTools.Method(typeof(DXScene), "RenderObject", new[] { typeof(DXObject) });
            if (mRenderObj != null && _fastSceneRenderObject == null)
            {
                var dm = new DynamicMethod("TABCoop_DXScene_RenderObject", typeof(void), new[] { typeof(DXScene), typeof(DXObject) }, typeof(DXScene), true);
                ILGenerator il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Call, mRenderObj);
                il.Emit(OpCodes.Ret);
                _fastSceneRenderObject = (Action<DXScene, DXObject>)dm.CreateDelegate(typeof(Action<DXScene, DXObject>));
            }

            MethodInfo mDrawScene = AccessTools.Method(typeof(DXScene), "DrawScene", Type.EmptyTypes);
            if (mDrawScene != null && _fastSceneDrawScene == null)
            {
                var dm = new DynamicMethod("TABCoop_DXScene_DrawScene", typeof(bool), new[] { typeof(DXScene) }, typeof(DXScene), true);
                ILGenerator il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, mDrawScene);
                il.Emit(OpCodes.Ret);
                _fastSceneDrawScene = (Func<DXScene, bool>)dm.CreateDelegate(typeof(Func<DXScene, bool>));
            }

            if (_fastSceneUpdateCameraArea == null)
                _fastSceneUpdateCameraArea = CompileVoidInstanceCall<DXScene>(AccessTools.Method(typeof(DXScene), "UpdateCameraArea", Type.EmptyTypes), "TABCoop_DXScene_UpdateCameraArea");
            if (_fastGameWaitForLogic == null)
                _fastGameWaitForLogic = CompileVoidInstanceCall<DXGame>(AccessTools.Method(typeof(DXGame), "WaitForGameLogic", Type.EmptyTypes), "TABCoop_DXGame_WaitForGameLogic");
            if (_fastGameOnStartFrame == null)
                _fastGameOnStartFrame = CompileVoidInstanceCall<DXGame>(AccessTools.Method(typeof(DXGame), "OnStartFrame", Type.EmptyTypes), "TABCoop_DXGame_OnStartFrame");
            if (_fastGameUpdateLogic == null)
                _fastGameUpdateLogic = CompileVoidInstanceCall<DXGame>(AccessTools.Method(typeof(DXGame), "UpdateGameLogic", Type.EmptyTypes), "TABCoop_DXGame_UpdateGameLogic");
            if (_fastSystemOnStartFrame == null)
                _fastSystemOnStartFrame = CompileVoidInstanceCall<DXSystem>(AccessTools.Method(typeof(DXSystem), "OnStartFrame", Type.EmptyTypes), "TABCoop_DXSystem_OnStartFrame");
        }

        public static bool ShouldSkipHeadlessSceneDraw(DXScene scene)
        {
            if (!TestHarnessConfig.HeadlessNoRender || scene == null)
                return false;
            if (scene.DrawingToImage || scene.RenderToTexture)
                return false;
            if (!ReferenceEquals(scene, DXScene.Current))
                return false;
            if (ScreenshotService.HasPendingWork)
                return false;
            // While any DXModalScreen is active (e.g. Mayor selection fade-out DXAnimation),
            // allow normal RenderObject traversal so ZXWindow.Close()'s 150ms opacity animation
            // completes and calls DXModalScreen.RemoveModal(this). Skipping RenderObject while
            // a modal is closing left DXModalScreen.IsInModal == true forever, causing
            // ZXSystemGameLevel.OnStartUpdate() to early-return on every tick (disabling
            // LayerActivity >>= 1 noise decay and all 200/600/1200-pop Mayor triggers!).
            if (DXVision.GUI.DXModalScreen.IsInModal)
                return false;
            if (GameBridge.CurrentLevelState == null || GameBridge.IsGameLoading() || GameBridge.IsLoadingFadeInScene())
                return false;
            if (!(scene.RootObject is DXIsometricGridObject))
                return false;

            if (!_headlessRenderLogged)
            {
                _headlessRenderLogged = true;
                ModLogger.InfoImmediate("[SilentBg] HeadlessNoRender active in-level: bypassing 58k-entity UpdateSceneObject, DXScene.RenderObject & DrawScene (0 GPU 3D load).");
            }
            return true;
        }

        private static void RunHeadlessSetCameraAndLogic(DXScene scene)
        {
            EnsureSceneRenderDelegates();
            DXGame game = DXGame.Current;
            if (game == null || game.Disposing)
                return;

            // In vanilla DXVision, RootObject.OnRender() inside RenderObject(RootObject) calls DXGame.SetCamera(),
            // which drains PostMethods_OnSafeLogicAndDrawing, fires DXSystem.OnStartFrame(), updates 58k sprite
            // SceneObjects, and finally calls UpdateGameLogic(). Execute ONLY the non-visual lifecycle + logic steps!
            _fastSceneUpdateCameraArea?.Invoke(scene);
            _fastGameWaitForLogic?.Invoke(game);
            game.PostMethods_OnSafeLogicAndDrawing?.ExecuteAll();
            _fastGameOnStartFrame?.Invoke(game);

            DXGame.LockSystems.EnterReadLock();
            try
            {
                foreach (DXSystem sys in game.Systems)
                {
                    if (sys != null && sys.Enabled)
                        _fastSystemOnStartFrame?.Invoke(sys);
                }
            }
            finally
            {
                DXGame.LockSystems.ExitReadLock();
            }

            if (!DXGame.IsInDesigner)
            {
                _fastGameUpdateLogic?.Invoke(game);
            }
        }

        public static void RenderObjectIfNeeded(DXScene scene, DXObject root)
        {
            if (ShouldSkipHeadlessSceneDraw(scene))
            {
                RunHeadlessSetCameraAndLogic(scene);
                return;
            }
            EnsureSceneRenderDelegates();
            _fastSceneRenderObject?.Invoke(scene, root);
        }

        public static bool DrawSceneIfNeeded(DXScene scene)
        {
            if (ShouldSkipHeadlessSceneDraw(scene))
                return true;
            EnsureSceneRenderDelegates();
            return _fastSceneDrawScene != null && _fastSceneDrawScene(scene);
        }
    }

    [HarmonyPatch(typeof(DXGame), nameof(DXGame.Run), new[] { typeof(DXPlatform), typeof(DXScreenParameters) })]
    internal static class Patch_DXGame_Run_SilentBackground
    {
        [HarmonyPrefix]
        public static void Prefix(ref DXScreenParameters screenParametes)
        {
            TestHarnessConfig.Initialize();

            if (TestHarnessConfig.SilentBackground)
            {
                int w = TestHarnessConfig.BackgroundWidth;
                int h = TestHarnessConfig.BackgroundHeight;
                screenParametes = new DXScreenParameters_Window(new Rectangle(0, 0, w, h))
                {
                    FullBorderless = false,
                    NScreen = 0
                };
                ModLogger.InfoImmediate(
                    $"[SilentBg] Overriding startup screen params to hidden windowed {w}x{h} " +
                    $"(slot={TestHarnessConfig.BackgroundSlot}, hetero={TestHarnessConfig.BackgroundHetero}, fps={TestHarnessConfig.BackgroundTargetFps}, " +
                    $"simFocused={TestHarnessConfig.BackgroundSimulatedFocused}, audio={TestHarnessConfig.BackgroundAudioMode}; Configuration.txt write-protected).");
                return;
            }

            if (TestHarnessConfig.WindowBoundsOverride.HasValue)
            {
                Rectangle r = TestHarnessConfig.WindowBoundsOverride.Value;
                screenParametes = new DXScreenParameters_Window(r)
                {
                    FullBorderless = false,
                    NScreen = 0
                };
                ModLogger.InfoImmediate($"[WindowBounds] Overriding startup window bounds to ({r.X},{r.Y},{r.Width}x{r.Height}), noActivate={TestHarnessConfig.WindowNoActivate}.");
            }
        }
    }

    /// <summary>
    /// Prevents DXPlatform_DirectX.Init from mutating in-memory DXGameConfiguration screen parameters
    /// (Resolution/WindowMode/Monitor) during SilentBackground or WindowBoundsOverride sessions, so
    /// even if DXGame.SaveConfiguration() is later triggered (which contains a C# catch-when filter
    /// that MonoMod cannot patch), Configuration.txt retains the user's original settings.
    /// </summary>
    [HarmonyPatch(typeof(DXGameConfiguration), nameof(DXGameConfiguration.UpdateScreenParameters), new[] { typeof(DXScreenParameters) })]
    internal static class Patch_DXGameConfiguration_UpdateScreenParameters_SilentBackground
    {
        [HarmonyPrefix]
        public static bool Prefix()
        {
            if (SilentBackgroundState.IsSilentBackgroundActive || SilentBackgroundState.HasWindowBoundsOverride)
                return false;
            return true;
        }
    }

    [HarmonyPatch(typeof(DXPlatform_DirectX), nameof(DXPlatform_DirectX.Init), new[] { typeof(DXScreenParameters) })]
    internal static class Patch_DXPlatform_Init_SilentBackground
    {
        [HarmonyPostfix]
        public static void Postfix(DXPlatform_DirectX __instance)
        {
            if (__instance == null) return;

            if (SilentBackgroundState.IsSilentBackgroundActive)
            {
                if (__instance.Window != null)
                {
                    __instance.Window.ShowInTaskbar = false;
                    __instance.Window.TopMost = false;
                }
                if (SilentBackgroundState.IsNullAudioActive)
                {
                    SilentBackgroundState.SetPlatformSoundPlayer(__instance, new SilentNullSoundPlayer());
                    ModLogger.Info("[SilentBg] Installed SilentNullSoundPlayer (audio=null, zero audio hardware, zero RNG side-effects).");
                }
                else if (SilentBackgroundState.IsBassMutedActive)
                {
                    ModLogger.Info("[SilentBg] Keeping real SoundPlayer_Bass with channel volume forced to 0 (audio=bass_muted).");
                }
                return;
            }

            if (SilentBackgroundState.HasWindowBoundsOverride && __instance.Window != null)
            {
                __instance.Window.TopMost = false;
                if (TestHarnessConfig.WindowNoActivate)
                {
                    SilentBackgroundState.ApplyHiddenExStyles(__instance.Window.Handle, includeToolWindow: false);
                }
            }
        }
    }

    /// <summary>
    /// Mutes real SoundPlayer_Bass channels at 0f in bass_muted mode so automated tests execute the
    /// exact same BASS + DXSoundSystem pipeline as live players without producing audible sound or
    /// touching Windows system volume.
    /// </summary>
    [HarmonyPatch]
    internal static class Patch_SoundPlayerBass_SetVolume_SilentBackground
    {
        public static MethodBase TargetMethod()
        {
            Type t = AccessTools.TypeByName("DXVision.SoundPlayer_Bass");
            return t != null
                ? AccessTools.Method(t, "SetSoundVolume", new[] { typeof(object), typeof(float) })
                : null;
        }

        [HarmonyPrefix]
        public static void Prefix(ref float volume)
        {
            if (SilentBackgroundState.IsBassMutedActive)
                volume = 0f;
        }
    }

    [HarmonyPatch]
    internal static class Patch_SoundPlayerBass_PlaySound_SilentBackground
    {
        public static MethodBase TargetMethod()
        {
            Type t = AccessTools.TypeByName("DXVision.SoundPlayer_Bass");
            return t != null
                ? AccessTools.Method(t, "PlaySound", new[] { typeof(object) })
                : null;
        }

        [HarmonyPrefix]
        public static void Prefix(object __instance, object sound)
        {
            if (!SilentBackgroundState.IsBassMutedActive)
                return;
            if (__instance is DXSoundPlayer player && sound != null)
            {
                try { player.SetSoundVolume(sound, 0f); } catch { }
            }
        }
    }

    [HarmonyPatch]
    internal static class Patch_DXPlatform_VideoVolume_SilentBackground
    {
        public static MethodBase TargetMethod()
        {
            return AccessTools.Method(
                typeof(DXPlatform_DirectX),
                nameof(DXPlatform_DirectX.PlayFullScreenVideo),
                new[] { typeof(string), typeof(Size), typeof(Action), typeof(float) });
        }

        [HarmonyPrefix]
        public static void Prefix(ref float volume)
        {
            if (SilentBackgroundState.IsSilentBackgroundActive && TestHarnessConfig.BackgroundMute)
                volume = 0f;
        }
    }

    [HarmonyPatch(typeof(DXPlatform_DirectX), nameof(DXPlatform_DirectX.InitWindow), new[] { typeof(DXScreenParameters) })]
    internal static class Patch_DXPlatform_InitWindow_SilentBackground
    {
        [HarmonyPrefix]
        public static bool Prefix(DXPlatform_DirectX __instance, DXScreenParameters newParameters)
        {
            if (__instance?.Window == null) return true;

            if (SilentBackgroundState.IsSilentBackgroundActive)
            {
                int w = TestHarnessConfig.BackgroundWidth;
                int h = TestHarnessConfig.BackgroundHeight;
                Form win = __instance.Window;
                win.ControlBox = false;
                win.MaximizeBox = false;
                win.MinimizeBox = false;
                win.ShowInTaskbar = false;
                win.TopMost = false;
                win.WindowState = FormWindowState.Normal;
                win.FormBorderStyle = FormBorderStyle.None;
                win.StartPosition = FormStartPosition.Manual;
                win.Location = new Point(-32000, -32000);
                win.ClientSize = new Size(w, h);
                win.Size = new Size(w, h);
                win.TopLevel = true;

                if (DXScreenParameters_Window.Current != null)
                {
                    DXScreenParameters_Window.Current.FullBorderless = false;
                    DXScreenParameters_Window.Current.WindowArea = new Rectangle(0, 0, w, h);
                }
                return false;
            }

            if (SilentBackgroundState.HasWindowBoundsOverride)
            {
                Rectangle r = TestHarnessConfig.WindowBoundsOverride.Value;
                Form win = __instance.Window;
                win.ControlBox = false;
                win.MaximizeBox = false;
                win.MinimizeBox = false;
                win.TopMost = false;
                win.WindowState = FormWindowState.Normal;
                win.FormBorderStyle = FormBorderStyle.None;
                win.StartPosition = FormStartPosition.Manual;
                win.Bounds = r;
                win.TopLevel = true;

                if (DXScreenParameters_Window.Current != null)
                {
                    DXScreenParameters_Window.Current.FullBorderless = false;
                    DXScreenParameters_Window.Current.WindowArea = r;
                }
                if (!TestHarnessConfig.WindowNoActivate)
                {
                    win.Focus();
                }
                return false;
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(DXPlatform_DirectX), nameof(DXPlatform_DirectX.Run), new[] { typeof(DXScreenParameters) })]
    internal static class Patch_DXPlatform_Run_SilentBackground
    {
        [HarmonyPrefix]
        public static bool Prefix(DXPlatform_DirectX __instance, DXScreenParameters screenParameters)
        {
            if (!SilentBackgroundState.IsSilentBackgroundActive)
                return true;

            __instance.Init(screenParameters);
            DXLog.Write("Platform Init: OK (TABCoop SilentBackground)");
            __instance.Window.Text = __instance.GameWindow.Name;
            __instance.Window.BackColor = Color.Black;
            __instance.Window.ShowInTaskbar = false;

            // Force native HWND creation WITHOUT WS_VISIBLE so no window ever appears or activates.
            IntPtr hwnd = __instance.Window.Handle;
            SilentBackgroundState.ApplyHiddenExStyles(hwnd, includeToolWindow: true);
            bool visible = SilentBackgroundState.IsWindowVisible(hwnd);
            Rectangle client = __instance.Window.ClientRectangle;
            ModLogger.InfoImmediate($"[SilentBg] Hidden HWND=0x{hwnd.ToInt64():X} visible={visible} client={client.Width}x{client.Height}.");

            var renderer = new DXRender_SlimDX();
            SilentBackgroundState.SetPlatformRenderer(__instance, renderer);
            ((IDXRenderer)renderer).InitRenderer(__instance.Window);

            if (DXGame.Current != null)
            {
                DXGame.Current.Visible = true;
                DXGame.Current.Focused = TestHarnessConfig.BackgroundSimulatedFocused;
            }

            __instance.GameWindow.Show();
            DXLog.Write("Window - SilentBackground Loop");

            SilentBackgroundState.RunSilentMessageAndRenderLoop(__instance);
            return false;
        }
    }

    [HarmonyPatch(typeof(DXPlatform_DirectX), nameof(DXPlatform_DirectX.GetWindowClientArea))]
    internal static class Patch_DXPlatform_GetWindowClientArea_SilentBackground
    {
        [HarmonyPrefix]
        public static bool Prefix(ref Rectangle __result)
        {
            if (!SilentBackgroundState.IsSilentBackgroundActive)
                return true;

            __result = new Rectangle(0, 0, TestHarnessConfig.BackgroundWidth, TestHarnessConfig.BackgroundHeight);
            return false;
        }
    }

    [HarmonyPatch]
    internal static class Patch_DXPlatform_ApplicationIdle_SilentBackground
    {
        public static MethodBase TargetMethod()
        {
            return AccessTools.Method(typeof(DXPlatform_DirectX), "Application_Idle", new[] { typeof(object), typeof(EventArgs) });
        }

        [HarmonyPrefix]
        public static bool Prefix()
        {
            return !SilentBackgroundState.IsSilentBackgroundActive;
        }
    }

    [HarmonyPatch(typeof(DXPlatform_DirectX), nameof(DXPlatform_DirectX.ReadInputState), new[] { typeof(DXInputState) })]
    internal static class Patch_DXPlatform_ReadInputState_SilentBackground
    {
        [HarmonyPrefix]
        public static bool Prefix(DXInputState state)
        {
            if (!SilentBackgroundState.IsSilentBackgroundActive)
                return true;

            if (state != null)
            {
                state.Reset();
                // Populate synthetic MCP cursor or optional hover-sweep coordinates right inside ReadInputState
                // so in-frame hover hit-testing and OCellAreaCursor logic run identically to live mouse hover
                // without ever reading or moving the user's real OS cursor.
                state.Mouse.Position = SilentBackgroundState.ComputeSyntheticSilentMousePosition();
            }
            return false;
        }
    }

    [HarmonyPatch(typeof(DXPlatform_DirectX), nameof(DXPlatform_DirectX.SetMousePosition), new[] { typeof(Point) })]
    internal static class Patch_DXPlatform_SetMousePosition_SilentBackground
    {
        [HarmonyPrefix]
        public static bool Prefix()
        {
            return !SilentBackgroundState.IsSilentBackgroundActive;
        }
    }

    [HarmonyPatch]
    internal static class Patch_DXPlatform_NativeCursor_SilentBackground
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            InterfaceMapping map = typeof(DXPlatform_DirectX).GetInterfaceMap(typeof(IDXNativeCursorManager));
            for (int i = 0; i < map.InterfaceMethods.Length; i++)
            {
                string name = map.InterfaceMethods[i].Name;
                if (name == "set_Visible" || name == "SetNativeCursor")
                {
                    yield return map.TargetMethods[i];
                }
            }
        }

        [HarmonyPrefix]
        public static bool Prefix()
        {
            return !SilentBackgroundState.IsSilentBackgroundActive;
        }
    }

    [HarmonyPatch]
    internal static class Patch_DXPlatform_MessageBox_SilentBackground
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            MethodInfo m1 = AccessTools.Method(typeof(DXPlatform_DirectX), nameof(DXPlatform_DirectX.MessageBoxShowOK));
            if (m1 != null) yield return m1;
            MethodInfo m2 = AccessTools.Method(typeof(DXPlatform_DirectX), nameof(DXPlatform_DirectX.MessageBoxStartTask));
            if (m2 != null) yield return m2;
            MethodInfo m3 = AccessTools.Method(typeof(DXPlatform_DirectX), nameof(DXPlatform_DirectX.MessageBoxFinishTask));
            if (m3 != null) yield return m3;

            if (ModLoaderCompat.IsModLoaderRuntime && GameBridge.GameAssembly != null)
            {
                Type tModMgr = GameBridge.GameAssembly.GetType("AX.ModLoader.ModManager");
                MethodInfo mAbn = tModMgr != null
                    ? AccessTools.Method(tModMgr, "HandlePreviousAbnormalExit")
                    : null;
                if (mAbn != null)
                    yield return mAbn;
            }
        }

        [HarmonyPrefix]
        public static bool Prefix(MethodBase __originalMethod, object[] __args)
        {
            if (!SilentBackgroundState.IsSilentBackgroundActive)
                return true;

            string details = __args != null && __args.Length > 0 ? string.Join(" | ", __args) : string.Empty;
            ModLogger.WarnImmediate($"[SilentBg] Suppressed modal dialog {__originalMethod?.Name}: {details}");
            return false;
        }
    }

    [HarmonyPatch]
    internal static class Patch_DXRender_PresentParams_SilentBackground
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            MethodInfo m1 = AccessTools.Method(typeof(DXRender_SlimDX), "D3DUpdatePresentationParameters", Type.EmptyTypes);
            if (m1 != null) yield return m1;
            MethodInfo m2 = AccessTools.Method(typeof(DXRender_SlimDX), "BuildParams");
            if (m2 != null) yield return m2;
        }

        [HarmonyPostfix]
        public static void Postfix(DXRender_SlimDX __instance)
        {
            if (!SilentBackgroundState.IsSilentBackgroundActive || __instance == null)
                return;

            PresentParameters pp = SilentBackgroundState.GetRenderPresentParams(__instance);
            if (pp != null)
            {
                pp.Windowed = true;
                pp.BackBufferWidth = TestHarnessConfig.BackgroundWidth;
                pp.BackBufferHeight = TestHarnessConfig.BackgroundHeight;
                // Avoid VSync waits on hidden/occluded windows; our silent loop handles pacing cleanly.
                pp.PresentationInterval = PresentInterval.Immediate;
            }
        }
    }

    [HarmonyPatch]
    internal static class Patch_DXForm_OnShown_NoActivate
    {
        private static readonly MethodInfo MFormFocus =
            AccessTools.Method(typeof(Control), nameof(Control.Focus), Type.EmptyTypes);
        private static readonly MethodInfo MFormActivate =
            AccessTools.Method(typeof(Form), nameof(Form.Activate), Type.EmptyTypes);
        private static readonly MethodInfo MFormBringToFront =
            AccessTools.Method(typeof(Control), nameof(Control.BringToFront), Type.EmptyTypes);
        private static readonly MethodInfo MHelperFocus =
            AccessTools.Method(typeof(Patch_DXForm_OnShown_NoActivate), nameof(FocusIfAllowed));
        private static readonly MethodInfo MHelperActivate =
            AccessTools.Method(typeof(Patch_DXForm_OnShown_NoActivate), nameof(ActivateIfAllowed));
        private static readonly MethodInfo MHelperBringToFront =
            AccessTools.Method(typeof(Patch_DXForm_OnShown_NoActivate), nameof(BringToFrontIfAllowed));

        public static MethodBase TargetMethod()
        {
            Type dxFormType = AccessTools.TypeByName("DXPlatform_Desktop.DXForm");
            return dxFormType != null
                ? AccessTools.Method(dxFormType, "OnShown", new[] { typeof(EventArgs) })
                : null;
        }

        public static bool FocusIfAllowed(Control control)
        {
            if (SilentBackgroundState.ShouldSuppressWindowActivation())
                return false;
            return control != null && control.Focus();
        }

        public static void ActivateIfAllowed(Form form)
        {
            if (SilentBackgroundState.ShouldSuppressWindowActivation())
                return;
            form?.Activate();
        }

        public static void BringToFrontIfAllowed(Control control)
        {
            if (SilentBackgroundState.ShouldSuppressWindowActivation())
                return;
            control?.BringToFront();
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var inst in instructions)
            {
                if ((inst.opcode == OpCodes.Call || inst.opcode == OpCodes.Callvirt) && inst.operand is MethodInfo mi)
                {
                    if (Equals(mi, MFormFocus))
                    {
                        yield return new CodeInstruction(OpCodes.Call, MHelperFocus) { labels = inst.labels, blocks = inst.blocks };
                        continue;
                    }
                    if (Equals(mi, MFormActivate))
                    {
                        yield return new CodeInstruction(OpCodes.Call, MHelperActivate) { labels = inst.labels, blocks = inst.blocks };
                        continue;
                    }
                    if (Equals(mi, MFormBringToFront))
                    {
                        yield return new CodeInstruction(OpCodes.Call, MHelperBringToFront) { labels = inst.labels, blocks = inst.blocks };
                        continue;
                    }
                }
                yield return inst;
            }
        }
    }

    /// <summary>
    /// Redirects DXScene.RenderObject(RootObject) and DXScene.DrawScene() inside flat DXScene.RenderScene()
    /// (avoiding DrawScene's own C# catch-when filter) so HeadlessNoRender sessions skip 100% of CPU sprite
    /// traversal, minimap bitmap locks, and D3D9 GPU rendering/Present while keeping Render_Iteration,
    /// DXScript fade-ins, EventPreRender/UpdateGameLogic, and post-frame object queues completely intact.
    /// </summary>
    [HarmonyPatch(typeof(DXScene), nameof(DXScene.RenderScene), new Type[0])]
    internal static class Patch_DXScene_RenderScene_HeadlessNoRender
    {
        private static readonly MethodInfo MRenderObject =
            AccessTools.Method(typeof(DXScene), "RenderObject", new[] { typeof(DXObject) });
        private static readonly MethodInfo MDrawScene =
            AccessTools.Method(typeof(DXScene), "DrawScene", Type.EmptyTypes);
        private static readonly MethodInfo MRenderObjectHook =
            AccessTools.Method(typeof(SilentBackgroundState), nameof(SilentBackgroundState.RenderObjectIfNeeded), new[] { typeof(DXScene), typeof(DXObject) });
        private static readonly MethodInfo MDrawSceneHook =
            AccessTools.Method(typeof(SilentBackgroundState), nameof(SilentBackgroundState.DrawSceneIfNeeded), new[] { typeof(DXScene) });

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var inst in instructions)
            {
                if ((inst.opcode == OpCodes.Call || inst.opcode == OpCodes.Callvirt) && inst.operand is MethodInfo mi)
                {
                    if (MRenderObject != null && MRenderObjectHook != null && Equals(mi, MRenderObject))
                    {
                        yield return new CodeInstruction(OpCodes.Call, MRenderObjectHook) { labels = inst.labels, blocks = inst.blocks };
                        continue;
                    }
                    if (MDrawScene != null && MDrawSceneHook != null && Equals(mi, MDrawScene))
                    {
                        yield return new CodeInstruction(OpCodes.Call, MDrawSceneHook) { labels = inst.labels, blocks = inst.blocks };
                        continue;
                    }
                }
                yield return inst;
            }
        }
    }
}
