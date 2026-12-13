using System;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABCoopMod.Core;
using Xunit;

namespace TABCoopMod.Tests
{
    public class ModLoaderCompatibilityTests
    {
        [Fact]
        public void ResolveDXComponentSetEntityLambdas_ResolvesDistinctVoidZeroParamMethods()
        {
            GameBridge.ResolveDXComponentSetEntityLambdas(out MethodInfo detach, out MethodInfo attach);

            Assert.NotNull(detach);
            Assert.NotNull(attach);
            Assert.NotSame(detach, attach);
            Assert.Equal(typeof(DXComponent), detach.DeclaringType);
            Assert.Equal(typeof(DXComponent), attach.DeclaringType);
            Assert.Empty(detach.GetParameters());
            Assert.Empty(attach.GetParameters());
            Assert.Equal(typeof(void), detach.ReturnType);
            Assert.Equal(typeof(void), attach.ReturnType);
        }

        [Fact]
        public void GameBridge_VanillaInitialize_RecordsSummaryAndAlertCapability()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            Assert.True(GameBridge.IsInitialized);
            Assert.Equal(0, GameBridge.LastMissingBindingCount);
            Assert.True(GameBridge.LastVerifiedBindingCount >= 500,
                $"Expected >=500 verified bindings, got {GameBridge.LastVerifiedBindingCount}.");
            Assert.True(GameBridge.CanShowAlertMessageBox);
            Assert.False(ObfuscatedSymbols.IsModLoaderProfileApplied);
            Assert.False(string.IsNullOrEmpty(ObfuscatedSymbols.Type_ZXSystemMainMenu));
            Assert.False(string.IsNullOrEmpty(ObfuscatedSymbols.Field_MainMenu_CategoryButtonsDict));
            Assert.False(string.IsNullOrEmpty(ObfuscatedSymbols.Method_MainMenu_SwitchCategory));
            Assert.False(string.IsNullOrEmpty(ObfuscatedSymbols.Method_MsgBox_ShowAlert));
        }

        [Fact]
        public void MainMenuDiagnosticFallback_IsPresentInModAssembly()
        {
            Type fallbackType = typeof(GameBridge).Assembly.GetType("TABCoopMod.Patches.MainMenuDiagnosticFallback");
            Assert.NotNull(fallbackType);
            MethodInfo tryApply = AccessTools.Method(fallbackType, "TryApply", Type.EmptyTypes);
            Assert.NotNull(tryApply);
            Assert.True(tryApply.IsStatic);
        }
    }
}
