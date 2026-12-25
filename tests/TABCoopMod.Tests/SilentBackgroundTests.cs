using System.Drawing;
using DXVision;
using TABCoopMod.Testing;
using Xunit;

namespace TABCoopMod.Tests
{
    public sealed class SilentBackgroundTests
    {
        [Theory]
        [InlineData("1280x720", true, 1280, 720)]
        [InlineData("1920X1080", true, 1920, 1080)]
        [InlineData("2560,1440", true, 2560, 1440)]
        [InlineData("640;360", true, 640, 360)]
        [InlineData("100x100", false, 1280, 720)]
        [InlineData("9999x9999", false, 1280, 720)]
        [InlineData("invalid", false, 1280, 720)]
        [InlineData("", false, 1280, 720)]
        public void TryParseSizeSpec_ParsesValidBoundsOnly(string spec, bool expectedOk, int expectedW, int expectedH)
        {
            bool ok = TestHarnessConfig.TryParseSizeSpec(spec, out int w, out int h);
            Assert.Equal(expectedOk, ok);
            Assert.Equal(expectedW, w);
            Assert.Equal(expectedH, h);
        }

        [Theory]
        [InlineData("2560,0,1920,1080", true, 2560, 0, 1920, 1080)]
        [InlineData("-1920,0,1920,1080", true, -1920, 0, 1920, 1080)]
        [InlineData("100;200;1280;720", true, 100, 200, 1280, 720)]
        [InlineData("0,0,100,100", false, 0, 0, 0, 0)]
        [InlineData("0,0,1280", false, 0, 0, 0, 0)]
        [InlineData("", false, 0, 0, 0, 0)]
        public void TryParseBoundsSpec_ParsesValidRectanglesOnly(string spec, bool expectedOk, int ex, int ey, int ew, int eh)
        {
            bool ok = TestHarnessConfig.TryParseBoundsSpec(spec, out Rectangle rect);
            Assert.Equal(expectedOk, ok);
            if (expectedOk)
                Assert.Equal(new Rectangle(ex, ey, ew, eh), rect);
            else
                Assert.Equal(Rectangle.Empty, rect);
        }

        [Theory]
        [InlineData("2", "host", 1, 27901, 2)]
        [InlineData(null, "host", 0, 0, 0)]
        [InlineData(null, "client", 0, 0, 1)]
        [InlineData(null, "tier2_ops_client", 0, 27902, 1)]
        [InlineData(null, "p3_peer", 0, 27903, 2)]
        [InlineData(null, "", 1, 0, 0)]
        [InlineData(null, "", 2, 0, 1)]
        [InlineData(null, "", 0, 27901, 0)]
        [InlineData(null, "", 0, 27902, 1)]
        [InlineData(null, "", 0, 27903, 2)]
        [InlineData(null, "", 0, 27921, 0)]
        [InlineData(null, "", 0, 27922, 1)]
        public void ResolveBackgroundSlot_MapsPeersDeterministically(string explicitSlot, string role, int replayRun, int port, int expectedSlot)
        {
            int actual = TestHarnessConfig.ResolveBackgroundSlot(explicitSlot, role, replayRun, port);
            Assert.Equal(expectedSlot, actual);
        }

        [Fact]
        public void ResolveBackgroundProfile_HeteroSlotsDifferInResolutionAspectRatioFpsAndFocus()
        {
            TestHarnessConfig.ResolveBackgroundProfile(true, true, 0, null, null, null, null, null,
                out int w0, out int h0, out int fps0, out bool f0, out string audio0);
            TestHarnessConfig.ResolveBackgroundProfile(true, true, 1, null, null, null, null, null,
                out int w1, out int h1, out int fps1, out bool f1, out string audio1);
            TestHarnessConfig.ResolveBackgroundProfile(true, true, 2, null, null, null, null, null,
                out int w2, out int h2, out int fps2, out bool f2, out string audio2);

            Assert.Equal((1600, 900, 120, true, "bass_muted"), (w0, h0, fps0, f0, audio0));
            Assert.Equal((1280, 800, 30, false, "bass_muted"), (w1, h1, fps1, f1, audio1));
            Assert.Equal((1440, 900, 48, true, "bass_muted"), (w2, h2, fps2, f2, audio2));

            // Aspect ratio differs between slot 0 (16:9) and slot 1 (16:10), and FPS differs by 4x.
            Assert.NotEqual((double)w0 / h0, (double)w1 / h1, 2);
            Assert.True(fps0 >= fps1 * 3);
        }

        [Fact]
        public void ResolveBackgroundProfile_PipeSlotOverridesAndAudioModesWork()
        {
            TestHarnessConfig.ResolveBackgroundProfile(
                true, true, 1, "1920x1080|1280x800", "144|25", "1|0", "null", null,
                out int w, out int h, out int fps, out bool focus, out string audio);
            Assert.Equal((1280, 800, 25, false, "null"), (w, h, fps, focus, audio));

            // Legacy TABCOOP_BG_MUTE=0 resolves to "on" when TABCOOP_BG_AUDIO is unset.
            TestHarnessConfig.ResolveBackgroundProfile(
                true, false, 0, null, null, null, null, "0",
                out int uw, out int uh, out int ufps, out bool ufocus, out string uaudio);
            Assert.Equal((1280, 720, 60, false, "on"), (uw, uh, ufps, ufocus, uaudio));
        }

        [Fact]
        public void SilentNullSoundPlayer_DoesNotConsumeDXRandomGlobal()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            Assert.True(TABCoopMod.Determinism.DXRandomCtorPatch.CaptureState(DXRandom.Global, out uint[] mtBefore, out int mtiBefore));

            using (var player = new SilentNullSoundPlayer())
            {
                player.Init();
                int h1 = player.LoadSound("test_a.wav", loop: false, is3D: false);
                int h2 = player.LoadSound("test_b.wav", loop: true, is3D: true);
                Assert.True(h1 > 0);
                Assert.Equal(h1 + 1, h2);
                Assert.True(player.IsSoundStopped(h1));
                Assert.False(player.IsSoundPaused(h1));
                Assert.False(player.IsSoundLoopped(h2));
            }

            Assert.True(TABCoopMod.Determinism.DXRandomCtorPatch.CaptureState(DXRandom.Global, out uint[] mtAfter, out int mtiAfter));
            Assert.Equal(mtiBefore, mtiAfter);
            Assert.Equal(mtBefore, mtAfter);
        }

        [Fact]
        public void HeadlessNoRender_ShouldSkipSceneDraw_NeverSkipsWhenDisabledOrOffscreen()
        {
            Assert.False(SilentBackgroundState.ShouldSkipHeadlessSceneDraw(null));
            var tmpScene = new DXScene { DrawingToImage = true };
            Assert.False(SilentBackgroundState.ShouldSkipHeadlessSceneDraw(tmpScene));
        }

        [Fact]
        public void ComputeHeadlessIdleSleepMs_ThrottlesCoopSessionPauseAndInterTickWaitWithoutSlowingSoloTurbo()
        {
            // Disabled or FPS-capped loops never use headless idle sleep.
            Assert.Equal(0, SilentBackgroundState.ComputeHeadlessIdleSleepMs(
                headlessNoRender: false, targetFrameMs: 0.0, enginePaused: true, sessionPaused: true,
                hasLevelState: false, isLoading: true, isCoopSessionActive: true, simTickAdvanced: false));
            Assert.Equal(0, SilentBackgroundState.ComputeHeadlessIdleSleepMs(
                headlessNoRender: true, targetFrameMs: 16.6, enginePaused: false, sessionPaused: true,
                hasLevelState: true, isLoading: false, isCoopSessionActive: true, simTickAdvanced: false));

            // Engine pause, Co-op PausedBySession, main menu/lobby (!hasLevelState), or loading -> 4ms sleep.
            Assert.Equal(4, SilentBackgroundState.ComputeHeadlessIdleSleepMs(
                headlessNoRender: true, targetFrameMs: 0.0, enginePaused: false, sessionPaused: true,
                hasLevelState: true, isLoading: false, isCoopSessionActive: true, simTickAdvanced: false));
            Assert.Equal(4, SilentBackgroundState.ComputeHeadlessIdleSleepMs(
                headlessNoRender: true, targetFrameMs: 0.0, enginePaused: false, sessionPaused: false,
                hasLevelState: false, isLoading: false, isCoopSessionActive: true, simTickAdvanced: false));

            // Co-op active in-level waiting on next tick or TickGate (!simTickAdvanced) -> 1ms sleep; advancing tick -> 0ms.
            Assert.Equal(1, SilentBackgroundState.ComputeHeadlessIdleSleepMs(
                headlessNoRender: true, targetFrameMs: 0.0, enginePaused: false, sessionPaused: false,
                hasLevelState: true, isLoading: false, isCoopSessionActive: true, simTickAdvanced: false));
            Assert.Equal(0, SilentBackgroundState.ComputeHeadlessIdleSleepMs(
                headlessNoRender: true, targetFrameMs: 0.0, enginePaused: false, sessionPaused: false,
                hasLevelState: true, isLoading: false, isCoopSessionActive: true, simTickAdvanced: true));

            // Singleplayer HeadlessNoRender turbo stays at 0ms sleep in-level when unpaused.
            Assert.Equal(0, SilentBackgroundState.ComputeHeadlessIdleSleepMs(
                headlessNoRender: true, targetFrameMs: 0.0, enginePaused: false, sessionPaused: false,
                hasLevelState: true, isLoading: false, isCoopSessionActive: false, simTickAdvanced: false));
        }
    }
}
