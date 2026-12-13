using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using TABCoopMod.Core;

namespace TABCoopMod.Patches
{
    /// <summary>
    /// Diagnostic fallback activated only when GameBridge validation fails (for example,
    /// outdated TABModLoader versions such as v1.1.4 or a stale DXVision.dll on disk).
    /// Keeps the user informed via a visible Main Menu entry instead of silently vanishing.
    /// </summary>
    internal static class MainMenuDiagnosticFallback
    {
        private static int _applied;

        internal static void TryApply()
        {
            if (Interlocked.Exchange(ref _applied, 1) != 0)
                return;

            try
            {
                if (GameBridge.TypeZXSystemMainMenu == null || GameBridge.GameAssembly == null)
                {
                    ModLogger.Warn("[MainMenuDiagnosticFallback] TypeZXSystemMainMenu missing; cannot inject fallback notice.");
                    return;
                }

                MethodInfo onLoad = AccessTools.Method(GameBridge.TypeZXSystemMainMenu, "OnLoad", Type.EmptyTypes);
                if (onLoad == null)
                {
                    ModLogger.Warn("[MainMenuDiagnosticFallback] ZXSystemMainMenu.OnLoad not found.");
                    return;
                }

                var harmony = new Harmony("com.tabcoop.mod.diagnostic");
                var postfix = new HarmonyMethod(typeof(MainMenuDiagnosticFallback), nameof(OnLoad_Postfix));
                harmony.Patch(onLoad, postfix: postfix);
                ModLogger.InfoImmediate("[MainMenuDiagnosticFallback] Diagnostic fallback patch applied to ZXSystemMainMenu.OnLoad.");
            }
            catch (Exception ex)
            {
                ModLogger.Error("[MainMenuDiagnosticFallback] Failed to apply diagnostic patch", ex);
            }
        }

        private static void OnLoad_Postfix(object __instance)
        {
            try
            {
                if (GameBridge.IsInitialized || __instance == null)
                    return;

                Type menuType = GameBridge.TypeZXSystemMainMenu;
                Type gameAsmButtonType = GameBridge.GameAssembly?.GetType("ZX.GUI.ZXButtonLink");
                if (menuType == null || gameAsmButtonType == null)
                    return;

                ConstructorInfo ctor = gameAsmButtonType.GetConstructor(new[] { typeof(string), typeof(DXKeys[]) });
                if (ctor == null)
                    return;

                bool chs = IsChineseUiPreferred();
                string label = chs ? "多人合作模式 (环境不兼容)" : "CO-OP (COMPAT ERROR)";
                var button = ctor.Invoke(new object[] { label, new[] { DXKeys.K } }) as DXButton;
                if (button == null)
                    return;

                button.Activated += _ => ShowDiagnosticDialog();

                var fDict = AccessTools.Field(menuType, ObfuscatedSymbols.Field_MainMenu_CategoryButtonsDict);
                var fGrid = AccessTools.Field(menuType, ObfuscatedSymbols.Field_MainMenu_GridLayout);
                var mSwitchCategory = AccessTools.Method(menuType, ObfuscatedSymbols.Method_MainMenu_SwitchCategory);
                var enumCategory = menuType.GetNestedType(ObfuscatedSymbols.NestedEnum_MainMenu_TMenuCategory, BindingFlags.Public | BindingFlags.NonPublic);

                var grid = fGrid?.GetValue(__instance) as DXGridLayout;
                var dict = fDict?.GetValue(__instance) as IDictionary;
                if (dict != null && enumCategory != null)
                {
                    object mainKey = Enum.Parse(enumCategory, "Main");
                    if (dict.Contains(mainKey) && dict[mainKey] is IList mainList)
                    {
                        var propRenderer = AccessTools.Property(gameAsmButtonType, "TextRenderer");
                        if (propRenderer != null)
                        {
                            foreach (object item in mainList)
                            {
                                if (item != null && gameAsmButtonType.IsInstanceOfType(item))
                                {
                                    object renderer = propRenderer.GetValue(item, null);
                                    if (renderer != null)
                                    {
                                        propRenderer.SetValue(button, renderer, null);
                                        break;
                                    }
                                }
                            }
                        }

                        int insertIndex = mainList.Count >= 2 ? 2 : mainList.Count;
                        mainList.Insert(insertIndex, button);

                        if (mSwitchCategory != null)
                            mSwitchCategory.Invoke(__instance, new[] { mainKey });
                        grid?.Update();
                        ModLogger.InfoImmediate("[MainMenuDiagnosticFallback] Injected diagnostic co-op menu entry cleanly.");
                        return;
                    }
                }

                if (grid != null)
                {
                    grid.AddRow(button);
                    grid.Update();
                    ModLogger.InfoImmediate("[MainMenuDiagnosticFallback] Injected diagnostic co-op button via grid fallback.");
                }
            }
            catch (Exception ex)
            {
                ModLogger.Error("[MainMenuDiagnosticFallback] Failed during MainMenu OnLoad postfix", ex);
            }
        }

        private static bool IsChineseUiPreferred()
        {
            if (GameBridge.IsGameLanguageChinese())
                return true;
            try
            {
                return CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static void ShowDiagnosticDialog()
        {
            bool chs = IsChineseUiPreferred();
            string runtimeLabel = ModLoaderCompat.IsModLoaderRuntime
                ? $"TABModLoader {ModLoaderCompat.ModLoaderVersion ?? "(unknown)"}"
                : "Vanilla / 原版";
            int missingCount = GameBridge.LastMissingBindingCount;
            List<string> sampleMissing = ReadRecentMissingBindings(5);

            var sb = new StringBuilder();
            if (chs)
            {
                sb.AppendLine($"检测到当前运行环境与 TABCoopMod ({ModInfo.Version}) 不兼容，已中止完整注入以保护游戏稳定。");
                sb.AppendLine();
                sb.AppendLine($"当前环境: {runtimeLabel}");
                sb.AppendLine($"缺失游戏符号数: {missingCount}");
                if (sampleMissing.Count > 0)
                {
                    sb.AppendLine("示例缺失项:");
                    foreach (string item in sampleMissing)
                        sb.AppendLine("  - " + item);
                }
                sb.AppendLine();
                sb.AppendLine("建议排查步骤:");
                sb.AppendLine("1. 若使用 ModLoader，请升级至 TABModLoader v1.1.9 或更高版本（部分旧整合包内置 v1.1.4 等旧版）。");
                sb.AppendLine("2. 检查游戏根目录是否残留旧版 DXVision.dll，如有请删除或恢复原版。");
                if (!string.IsNullOrEmpty(ModLogger.LogFilePath))
                    sb.AppendLine($"3. 完整缺失明细请查看日志: {ModLogger.LogFilePath}");
            }
            else
            {
                sb.AppendLine($"TABCoopMod ({ModInfo.Version}) detected missing game bindings and disabled full patching to protect stability.");
                sb.AppendLine();
                sb.AppendLine($"Runtime: {runtimeLabel}");
                sb.AppendLine($"Missing bindings: {missingCount}");
                if (sampleMissing.Count > 0)
                {
                    sb.AppendLine("Sample missing symbols:");
                    foreach (string item in sampleMissing)
                        sb.AppendLine("  - " + item);
                }
                sb.AppendLine();
                sb.AppendLine("How to fix:");
                sb.AppendLine("1. If using ModLoader, update to TABModLoader v1.1.9+.");
                sb.AppendLine("2. Remove any outdated DXVision.dll left in the game root directory.");
                if (!string.IsNullOrEmpty(ModLogger.LogFilePath))
                    sb.AppendLine($"3. See full details in: {ModLogger.LogFilePath}");
            }

            string title = chs ? "TABCoopMod 环境兼容异常" : "TABCoopMod Compatibility Warning";
            string message = sb.ToString().TrimEnd();

            try
            {
                if (GameBridge.CanShowAlertMessageBox)
                {
                    GameBridge.ShowAlertMessageBox(title, message, null);
                    return;
                }
            }
            catch (Exception ex)
            {
                ModLogger.Error("[MainMenuDiagnosticFallback] GameBridge.ShowAlertMessageBox failed", ex);
            }

            ModLogger.Warn($"[MainMenuDiagnosticFallback] {title}: {message}");
        }

        private static List<string> ReadRecentMissingBindings(int maxItems)
        {
            var result = new List<string>();
            try
            {
                string logPath = ModLogger.LogFilePath;
                if (string.IsNullOrEmpty(logPath) || !File.Exists(logPath))
                    return result;

                using (var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var sr = new StreamReader(fs, Encoding.UTF8))
                {
                    string line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        const string marker = "[GameBridge] MISSING BINDING: ";
                        int idx = line.IndexOf(marker, StringComparison.Ordinal);
                        if (idx < 0)
                            continue;
                        string detail = line.Substring(idx + marker.Length).Trim();
                        if (!string.IsNullOrEmpty(detail) && result.Count < maxItems)
                            result.Add(detail);
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Verbose($"[MainMenuDiagnosticFallback] Unable to read missing bindings from log: {ex.Message}");
            }
            return result;
        }
    }
}
