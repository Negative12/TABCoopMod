using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Emit;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using TABCoopMod.Localization;
using ZX;
using ZX.Commands;
using ZX.Components;
using ZX.Entities;
using ZX.GUI;

namespace TABCoopMod.Core
{
    public static partial class GameBridge
    {
        // ====================================================================
        // Mayor selection (ZX.ZXMayor). Identify the chosen mayor by its string ID and apply that
        // exact mayor on every peer — avoids re-running the male/female random pick per machine.
        // ====================================================================
        private static Type _typeZXMayor;
        private static FieldInfo _mayorRegistryField;
        private static PropertyInfo _mayorIdProp, _mayorNameProp, _mayorLevelProp, _mayorBonusEntitiesProp;
        private static MethodInfo _mayorApplyMethod;
        private static MethodInfo _levelStateIsChoosingMayorMethod;
        private static MethodInfo _levelStateSetChoosingMayorMethod;
        private static Type _typeZXWindow;
        private static MethodInfo _windowCloseMethod;

        private static void EnsureMayorMeta()
        {
            if (_typeZXMayor != null) return;
            _typeZXMayor = GameAssembly?.GetType("ZX.ZXMayor");
            if (_typeZXMayor != null)
            {
                const BindingFlags SF = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                const BindingFlags IF = BindingFlags.Public | BindingFlags.Instance;
                _mayorRegistryField = _typeZXMayor.GetField(ObfuscatedSymbols.Field_ZXMayor_Registry, SF);
                _mayorIdProp = _typeZXMayor.GetProperty("ID", IF);
                _mayorNameProp = _typeZXMayor.GetProperty("Name", IF);
                _mayorLevelProp = _typeZXMayor.GetProperty("Level", IF);
                _mayorBonusEntitiesProp = _typeZXMayor.GetProperty("IDBonusEntities", IF);
                if (_pMayorNameProp == null) _pMayorNameProp = _mayorNameProp;
                if (_pMayorIdProp == null) _pMayorIdProp = _mayorIdProp;
                if (_pMayorLevelProp == null) _pMayorLevelProp = _mayorLevelProp;
                if (_pMayorQuoteProp == null) _pMayorQuoteProp = _typeZXMayor.GetProperty("Quote", IF);
                if (_pMayorActiveProp == null) _pMayorActiveProp = _typeZXMayor.GetProperty("Active", IF);
                if (_pMayorCustomProp == null) _pMayorCustomProp = _typeZXMayor.GetProperty("Custom", IF);
                if (_pMayorGenderProp == null) _pMayorGenderProp = _typeZXMayor.GetProperty("Gender", IF);
                if (_pMayorFeaturesProp == null) _pMayorFeaturesProp = _typeZXMayor.GetProperty("Features", IF);
                _mayorApplyMethod = AccessTools.Method(_typeZXMayor, ObfuscatedSymbols.Method_ZXMayor_Apply, new[] { LevelStateType });
                if (_mayorApplyMethod == null)
                {
                    foreach (var m in AccessTools.GetDeclaredMethods(_typeZXMayor))
                    {
                        if (m.Name == ObfuscatedSymbols.Method_ZXMayor_Apply && m.GetParameters().Length == 1)
                        { _mayorApplyMethod = m; break; }
                    }
                }
            }

            if (LevelStateType != null)
            {
                _levelStateIsChoosingMayorMethod = AccessTools.Method(LevelStateType, ObfuscatedSymbols.Method_ZXLevelState_IsChoosingMayor, Type.EmptyTypes);
                _levelStateSetChoosingMayorMethod = AccessTools.Method(LevelStateType, ObfuscatedSymbols.Method_ZXLevelState_SetChoosingMayor, new[] { typeof(bool) });
            }

            _typeZXWindow = GameAssembly?.GetType("ZX.GUI.ZXWindow");
            if (_typeZXWindow != null)
            {
                _windowCloseMethod = AccessTools.Method(_typeZXWindow, ObfuscatedSymbols.Method_ZXWindow_CloseWindow, new[] { typeof(Action) });
            }
        }

        public static List<Dictionary<string, object>> GetMayorList(int levelFilter)
        {
            EnsureMayorMeta();
            var result = new List<Dictionary<string, object>>();
            var dict = _mayorRegistryField?.GetValue(null) as IDictionary;
            if (dict == null) return result;
            foreach (DictionaryEntry kv in dict)
            {
                object mayor = kv.Value;
                if (mayor == null) continue;
                int lvl = _mayorLevelProp != null ? Convert.ToInt32(_mayorLevelProp.GetValue(mayor)) : 0;
                if (levelFilter > 0 && lvl != levelFilter) continue;
                var techNames = new List<string>();
                if (_pMayorBonusTechs?.GetValue(mayor) is IEnumerable bTechs)
                {
                    foreach (object tc in bTechs)
                    {
                        if (tc != null) techNames.Add(tc.GetType().FullName);
                    }
                }
                result.Add(new Dictionary<string, object>
                {
                    ["id"] = _mayorIdProp != null ? Convert.ToString(_mayorIdProp.GetValue(mayor)) : Convert.ToString(kv.Key),
                    ["name"] = _mayorNameProp != null ? Convert.ToString(_mayorNameProp.GetValue(mayor)) : "?",
                    ["quote"] = _pMayorQuoteProp != null ? (Convert.ToString(_pMayorQuoteProp.GetValue(mayor)) ?? string.Empty) : string.Empty,
                    ["features"] = _pMayorFeaturesProp != null ? (Convert.ToString(_pMayorFeaturesProp.GetValue(mayor)) ?? string.Empty) : string.Empty,
                    ["active"] = _pMayorActiveProp != null && Convert.ToBoolean(_pMayorActiveProp.GetValue(mayor)),
                    ["level"] = lvl,
                    ["bonusEntities"] = _mayorBonusEntitiesProp != null ? (Convert.ToString(_mayorBonusEntitiesProp.GetValue(mayor)) ?? string.Empty) : string.Empty,
                    ["bonusTechs"] = techNames,
                    ["extraGold"] = _pMayorExtraGold != null ? (int)_pMayorExtraGold.GetValue(mayor) : 0,
                    ["extraWood"] = _pMayorExtraWood != null ? (int)_pMayorExtraWood.GetValue(mayor) : 0,
                    ["extraStone"] = _pMayorExtraStone != null ? (int)_pMayorExtraStone.GetValue(mayor) : 0,
                    ["extraIron"] = _pMayorExtraIron != null ? (int)_pMayorExtraIron.GetValue(mayor) : 0,
                    ["extraOil"] = _pMayorExtraOil != null ? (int)_pMayorExtraOil.GetValue(mayor) : 0
                });
            }
            return result;
        }

        public static int GetMayorLevel(object mayorObj)
        {
            EnsureMayorMeta();
            if (mayorObj == null || _mayorLevelProp == null) return 0;
            try { return Convert.ToInt32(_mayorLevelProp.GetValue(mayorObj)); }
            catch { return 0; }
        }

        public static string GetMayorNameById(string mayorId)
        {
            EnsureMayorMeta();
            if (string.IsNullOrEmpty(mayorId) || _mayorNameProp == null) return null;
            var dict = _mayorRegistryField?.GetValue(null) as IDictionary;
            if (dict == null || !dict.Contains(mayorId)) return null;
            try { return _mayorNameProp.GetValue(dict[mayorId]) as string; }
            catch { return null; }
        }

        public static bool IsChoosingMayor()
        {
            EnsureMayorMeta();
            object ls = CurrentLevelState;
            if (ls == null || _levelStateIsChoosingMayorMethod == null) return false;
            try { return (bool)_levelStateIsChoosingMayorMethod.Invoke(ls, null); }
            catch { return false; }
        }

        public static void SetChoosingMayor(bool choosing)
        {
            EnsureMayorMeta();
            object ls = CurrentLevelState;
            if (ls == null || _levelStateSetChoosingMayorMethod == null) return;
            try { _levelStateSetChoosingMayorMethod.Invoke(ls, new object[] { choosing }); }
            catch (Exception ex) { ModLogger.Warn($"[GameBridge] SetChoosingMayor({choosing}) failed: {ex.Message}"); }
        }

        public static bool IsZXWindow(object obj)
        {
            EnsureMayorMeta();
            return obj != null && _typeZXWindow != null && _typeZXWindow.IsInstanceOfType(obj);
        }

        public static bool CloseZXWindow(object window, Action onClosed = null)
        {
            EnsureMayorMeta();
            if (window == null || _windowCloseMethod == null) return false;
            try
            {
                _windowCloseMethod.Invoke(window, new object[] { onClosed });
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] CloseZXWindow failed: {ex.Message}");
                return false;
            }
        }

        // ====================================================================
        // Lobby Window & MainMenu Reuse Reflection Bridges (Iron Law #3 Safe)
        // ====================================================================
        private static Type _typeZXButtonSteam;
        private static Type _typeZXComboBox;
        private static Type _typeZXWindowTypeEnum;
        private static Type _typeZXWindowBtnPosEnum;
        private static Type _typeZXWindowAnimEnum;
        private static Type _typeZXFontCatalogFonts;
        private static FieldInfo _fieldMapLayersEnergyInitDone;
        private static FieldInfo _fieldMapLayersEnergyLock;
        private static PropertyInfo _propMapLayersNEnergyChanges;
        private static PropertyInfo _propMapLayersLayerEnergyUpdated;
        private static MethodInfo _methodMapLayersHasPathToAnyCC;
        private static MethodInfo _methodMapLayersHasPathBetween;
        private static MethodInfo _methodEnergyTransfererUpdateGrid;
        private static FieldInfo _fieldEnergyTransfererLastCell;
        private static FieldInfo _fieldEnergyTransfererIsActive;
        private static FieldInfo _fieldBuildingHasEnergyConn;
        private static MethodInfo _methodBuildingRefreshEnergy;
        private static MethodInfo _methodLevelSysIsCellPlayableForEnergy;
        private static PropertyInfo _windowContentProp;
        private static PropertyInfo _windowTitleProp;
        private static MethodInfo _windowShowMethod;
        private static MethodInfo _windowAddBottomBtnMethod;
        private static PropertyInfo _btnSteamTextProp;
        private static PropertyInfo _btnSteamOBarProp;
        private static PropertyInfo _btnSteamKeysProp;
        private static PropertyInfo _btnSteamSmallFontProp;
        private static PropertyInfo _btnSteamSupportsVisibleProp;
        private static FieldInfo _btnSteamLabelField;
        private static ConstructorInfo _btnSteamTextCtor;
        private static MethodInfo _methodReturnToMainMenu;
        private static MethodInfo _methodMainMenuLoadSave;
        private static MethodInfo _methodMainMenuNewSurvival;
        private static MethodInfo _methodMainMenuCustomMap;
        private static FieldInfo _fieldMainMenuContinueBtn;
        private static FieldInfo _fieldMainMenuReadyForInput;

        private static void EnsureLobbyUiMeta()
        {
            if (_typeZXButtonSteam != null) return;
            EnsureMayorMeta();

            _typeZXButtonSteam = GameAssembly?.GetType("ZX.GUI.ZXButtonSteam");
            _typeZXComboBox = GameAssembly?.GetType("ZX.GUI.ZXComboBox");
            if (_typeZXButtonSteam != null)
            {
                _btnSteamTextProp = AccessTools.Property(_typeZXButtonSteam, "Text");
                _btnSteamOBarProp = AccessTools.Property(_typeZXButtonSteam, "OBar");
                _btnSteamKeysProp = AccessTools.Property(_typeZXButtonSteam, "Keys");
                _btnSteamSmallFontProp = AccessTools.Property(_typeZXButtonSteam, "UseSmallFontStyle");
                _btnSteamSupportsVisibleProp = AccessTools.Property(_typeZXButtonSteam, "SupportsVisible");
                _btnSteamLabelField = AccessTools.Field(_typeZXButtonSteam, ObfuscatedSymbols.Field_ZXButtonSteam_Label);
                foreach (var c in _typeZXButtonSteam.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    var ps = c.GetParameters();
                    if (ps.Length == 2 && ps[0].ParameterType == typeof(string))
                    {
                        _btnSteamTextCtor = c;
                        break;
                    }
                }
            }

            if (_typeZXWindow != null)
            {
                _windowContentProp = AccessTools.Property(_typeZXWindow, "OContent");
                _windowTitleProp = AccessTools.Property(_typeZXWindow, "Title");
                _windowShowMethod = AccessTools.Method(_typeZXWindow, ObfuscatedSymbols.Method_ZXWindow_ShowWindow);
                _windowAddBottomBtnMethod = AccessTools.Method(_typeZXWindow, ObfuscatedSymbols.Method_ZXWindow_AddBottomButton);
                _typeZXWindowTypeEnum = _typeZXWindow.GetNestedType("TWindowType", BindingFlags.Public | BindingFlags.NonPublic);
                _typeZXWindowBtnPosEnum = _typeZXWindow.GetNestedType("TButtonPosition", BindingFlags.Public | BindingFlags.NonPublic);
                if (_windowShowMethod != null)
                {
                    var ps = _windowShowMethod.GetParameters();
                    if (ps.Length >= 2) _typeZXWindowAnimEnum = ps[1].ParameterType;
                }
            }

            if (TypeZXGame != null)
            {
                _methodReturnToMainMenu = AccessTools.Method(TypeZXGame, ObfuscatedSymbols.Method_ZXGame_ReturnToMainMenu, new[] { typeof(Action), typeof(bool) });
            }

            if (TypeZXSystemMainMenu != null)
            {
                _methodMainMenuLoadSave = AccessTools.Method(TypeZXSystemMainMenu, ObfuscatedSymbols.Method_MainMenu_OnContinueLoad, new[] { typeof(DXButton) });
                _methodMainMenuNewCampaign = AccessTools.Method(TypeZXSystemMainMenu, ObfuscatedSymbols.Method_MainMenu_OnNewCampaign, new[] { typeof(DXButton) });
                _methodMainMenuNewSurvival = AccessTools.Method(TypeZXSystemMainMenu, ObfuscatedSymbols.Method_MainMenu_OnNewSurvival, new[] { typeof(DXButton) });
                _methodMainMenuCustomMap = AccessTools.Method(TypeZXSystemMainMenu, ObfuscatedSymbols.Method_MainMenu_OnCustomMap, new[] { typeof(DXButton) });
                _fieldMainMenuContinueBtn = AccessTools.Field(TypeZXSystemMainMenu, ObfuscatedSymbols.Field_MainMenu_ContinueButton);
                _fieldMainMenuReadyForInput = AccessTools.Field(TypeZXSystemMainMenu, ObfuscatedSymbols.Field_MainMenu_ReadyForInput);
            }

            _typeZXFontCatalogFonts = GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXFontCatalogFonts);
        }

        public static bool IsOnMainMenu()
        {
            return MainMenuInstance != null;
        }

        public static bool IsAnyModalOpen()
        {
            try { return DXModalScreen.IsInModal; }
            catch { return false; }
        }

        public static bool HasAnySaveGames()
        {
            EnsureLobbyUiMeta();
            try
            {
                var menu = MainMenuInstance;
                if (menu != null && _fieldMainMenuContinueBtn != null)
                {
                    var btn = _fieldMainMenuContinueBtn.GetValue(menu) as DXButton;
                    if (btn != null) return btn.Enabled;
                }
                string savesDir = GetSavesDirectory();
                return !string.IsNullOrEmpty(savesDir) && System.IO.Directory.Exists(savesDir) && System.IO.Directory.GetFiles(savesDir, "*.zxsav").Length > 0;
            }
            catch { return false; }
        }

        public static bool OpenMainMenuLoadSave()
        {
            return InvokeMainMenuAction(_methodMainMenuLoadSave, "OpenMainMenuLoadSave");
        }

        private static MethodInfo _methodMainMenuNewCampaign;

        public static bool OpenMainMenuNewCampaign()
        {
            if (InvokeMainMenuAction(_methodMainMenuNewCampaign, "OpenMainMenuNewCampaign"))
                return true;

            // Structural fallback (e.g. TABModLoader if handler name differs): invoke New -> item 0 button.
            EnsureLobbyUiMeta();
            try
            {
                var menu = MainMenuInstance;
                if (menu == null || TypeZXSystemMainMenu == null) return false;
                if (_fieldMainMenuReadyForInput != null)
                    _fieldMainMenuReadyForInput.SetValue(menu, true);
                var fCat = AccessTools.Field(TypeZXSystemMainMenu, ObfuscatedSymbols.Field_MainMenu_CategoryButtonsDict);
                var enumType = TypeZXSystemMainMenu.GetNestedType(ObfuscatedSymbols.NestedEnum_MainMenu_TMenuCategory, BindingFlags.Public | BindingFlags.NonPublic);
                if (fCat?.GetValue(menu) is IDictionary dict && enumType != null)
                {
                    object newCatKey = Enum.Parse(enumType, "New");
                    if (dict.Contains(newCatKey) && dict[newCatKey] is IList list && list.Count > 0 && list[0] is DXButton campaignBtn)
                    {
                        campaignBtn.Activate();
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Error("[GameBridge] OpenMainMenuNewCampaign fallback failed", ex);
            }
            return false;
        }

        public static bool OpenMainMenuNewSurvival()
        {
            return InvokeMainMenuAction(_methodMainMenuNewSurvival, "OpenMainMenuNewSurvival");
        }

        public static bool OpenMainMenuCustomMap()
        {
            return InvokeMainMenuAction(_methodMainMenuCustomMap, "OpenMainMenuCustomMap");
        }

        private static bool InvokeMainMenuAction(MethodInfo method, string label)
        {
            EnsureLobbyUiMeta();
            try
            {
                var menu = MainMenuInstance;
                if (menu == null || method == null)
                {
                    ModLogger.Warn($"[GameBridge] {label}: menu or method unavailable.");
                    return false;
                }
                if (_fieldMainMenuReadyForInput != null)
                    _fieldMainMenuReadyForInput.SetValue(menu, true);
                method.Invoke(menu, new object[] { null });
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Error($"[GameBridge] {label} failed", ex);
                return false;
            }
        }

        public static bool ReturnToMainMenu()
        {
            EnsureLobbyUiMeta();
            try
            {
                var game = _mZXGameCurrent?.Invoke(null, null);
                if (game == null || _methodReturnToMainMenu == null) return false;
                _methodReturnToMainMenu.Invoke(game, new object[] { null, true });
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Error("[GameBridge] ReturnToMainMenu failed", ex);
                return false;
            }
        }

        /// <summary>Returns ZXLevelState.EndStatus as integer (0=Playing, 1=Won, 2=Lost).</summary>
        public static int GetLevelEndStatus()
        {
            try
            {
                object ls = CurrentLevelState;
                if (ls == null || _propLevelStateEndStatus == null) return 0;
                object val = _propLevelStateEndStatus.GetValue(ls);
                return val != null ? Convert.ToInt32(val) : 0;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>True when either ZXLevelState.EndStatus != Playing or ZXSystemGameLevel.GameEndedFlag is set.</summary>
        public static bool IsLevelEnded()
        {
            if (CurrentLevelState == null) return false;
            if (GetLevelEndStatus() != 0) return true;
            return IsGameEndScreenAlreadyShown();
        }

        /// <summary>
        /// True only once ZXSystemGameLevel's internal end-screen guard flag is set.
        /// Distinct from IsLevelEnded() because custom ZXLevelEvents set ZXLevelState.EndStatus
        /// before TriggerGameEnd runs; Client must still show ScriptOnGameWon/Lost and SurvivalEnd.
        /// </summary>
        public static bool IsGameEndScreenAlreadyShown()
        {
            try
            {
                object lvlSys = LevelSystemInstance;
                if (lvlSys != null && _fieldLevelSysGameEnded != null)
                {
                    object f = _fieldLevelSysGameEnded.GetValue(lvlSys);
                    if (f is bool b && b) return true;
                }
            }
            catch { }
            return false;
        }

        public static bool IsCurrentLevelSystemEnabled()
        {
            try
            {
                var sys = CurrentGameSystem as DXSystem;
                return sys != null && sys.Enabled;
            }
            catch
            {
                return false;
            }
        }

        public static void ClearScreenTransitionEffect()
        {
            try
            {
                _fieldLevelSysScreenAnim?.SetValue(null, null);
            }
            catch { }
        }

        public static bool TriggerGameEnd(bool won)
        {
            try
            {
                object lvlSys = LevelSystemInstance;
                if (lvlSys == null || _methodLevelSysTriggerGameEnd == null) return false;
                _methodLevelSysTriggerGameEnd.Invoke(lvlSys, new object[] { won });
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Error("[GameBridge] TriggerGameEnd failed", ex);
                return false;
            }
        }

        public static bool ShowSyncedGameEnd(bool won)
        {
            try
            {
                object ls = CurrentLevelState;
                object lvlSys = LevelSystemInstance;
                if (ls == null || lvlSys == null) return false;
                if (IsGameEndScreenAlreadyShown()) return false;

                if (_propLevelStateEndStatus != null)
                {
                    object endVal = Enum.ToObject(_propLevelStateEndStatus.PropertyType, won ? 1 : 2);
                    _propLevelStateEndStatus.SetValue(ls, endVal);
                }
                _fieldLevelSysGameEnded?.SetValue(lvlSys, true);

                bool isCampaign = false;
                try
                {
                    var campaignCur = AccessTools.Method(typeof(ZXCampaign), ObfuscatedSymbols.Method_GetCurrentSingleton, Type.EmptyTypes)?.Invoke(null, null);
                    isCampaign = campaignCur != null;
                }
                catch { }

                MethodInfo showMethod = isCampaign ? _methodLevelSysShowCampaignEnd : _methodLevelSysShowSurvivalEnd;
                if (showMethod == null) return false;
                showMethod.Invoke(lvlSys, new object[] { won, true });
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Error("[GameBridge] ShowSyncedGameEnd failed", ex);
                return false;
            }
        }

        /// <summary>
        /// Fallback end-of-game screen trigger when campaign end presentation throws
        /// (e.g. incomplete client campaign metadata), falling back to ShowSurvivalEnd.
        /// </summary>
        public static bool ShowFallbackGameEnd(bool won)
        {
            try
            {
                object ls = CurrentLevelState;
                object lvlSys = LevelSystemInstance;
                if (ls == null || lvlSys == null || _methodLevelSysShowSurvivalEnd == null)
                    return false;

                if (_propLevelStateEndStatus != null)
                {
                    object endVal = Enum.ToObject(_propLevelStateEndStatus.PropertyType, won ? 1 : 2);
                    _propLevelStateEndStatus.SetValue(ls, endVal);
                }
                _fieldLevelSysGameEnded?.SetValue(lvlSys, true);
                _methodLevelSysShowSurvivalEnd.Invoke(lvlSys, new object[] { won, true });
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Error("[GameBridge] ShowFallbackGameEnd failed", ex);
                return false;
            }
        }

        public static bool TriggerMayorPopup()
        {
            try
            {
                object game = _mZXGameCurrent?.Invoke(null, null);
                if (game == null || CurrentLevelState == null || _methodGameShowMayorSelection == null) return false;
                SetChoosingMayor(true);
                _methodGameShowMayorSelection.Invoke(game, null);
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Error("[GameBridge] TriggerMayorPopup failed", ex);
                return false;
            }
        }

        public static bool InvokeShowMayorSelectionRaw()
        {
            try
            {
                object game = _mZXGameCurrent?.Invoke(null, null);
                if (game == null || CurrentLevelState == null || _methodGameShowMayorSelection == null) return false;
                _methodGameShowMayorSelection.Invoke(game, null);
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] InvokeShowMayorSelectionRaw failed: {ex.Message}");
                return false;
            }
        }

        public static bool GetMayorDisplaySummary(
            string mayorId,
            out string mayorName,
            out string features,
            out DXProjectImage image,
            out bool hasBonusEntities)
        {
            mayorName = null;
            features = null;
            image = null;
            hasBonusEntities = false;
            EnsureMayorMeta();
            if (string.IsNullOrEmpty(mayorId)) return false;

            var dict = _mayorRegistryField?.GetValue(null) as IDictionary;
            if (dict == null || !dict.Contains(mayorId)) return false;
            object mayor = dict[mayorId];
            if (mayor == null) return false;

            try { mayorName = _mayorNameProp?.GetValue(mayor) as string; } catch { }
            try { features = _pMayorFeaturesProp?.GetValue(mayor) as string; } catch { }
            try { image = _pMayorImageProp?.GetValue(mayor) as DXProjectImage; } catch { }
            try
            {
                if (_pMayorBonusEntities?.GetValue(mayor) is IDictionary bDict && bDict.Count > 0)
                {
                    foreach (DictionaryEntry kv in bDict)
                    {
                        if (Convert.ToInt32(kv.Value) > 0)
                        {
                            hasBonusEntities = true;
                            break;
                        }
                    }
                }
            }
            catch { }
            return true;
        }

        public static bool EnqueueMayorSelectedNotification(string mayorId, byte playerId)
        {
            if (string.IsNullOrEmpty(mayorId) || _mLevelSysEnqueueNotifWithAction == null)
                return false;
            object sys = LevelSystemInstance;
            if (sys == null)
                return false;
            if (!GetMayorDisplaySummary(mayorId, out string mayorName, out string features, out DXProjectImage image, out _))
                return false;

            string displayName = string.IsNullOrEmpty(mayorName) ? mayorId : mayorName;
            string cleanFeatures = string.IsNullOrWhiteSpace(features) ? string.Empty : features.Trim();
            string msg = string.IsNullOrEmpty(cleanFeatures)
                ? Loc.F("mayor.elected_simple", playerId, displayName)
                : Loc.F("mayor.elected_detail", playerId, displayName, cleanFeatures);

            try
            {
                Action onClick = () => TriggerSelectedMayorsWindow();
                _mLevelSysEnqueueNotifWithAction.Invoke(sys, new object[] { msg, Color.YellowGreen, image, onClick });
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] EnqueueMayorSelectedNotification('{mayorId}') failed: {ex.Message}");
                return false;
            }
        }

        public static bool TriggerSelectedMayorsWindow()
        {
            try
            {
                object game = _mZXGameCurrent?.Invoke(null, null);
                if (game == null || CurrentLevelState == null) return false;
                var m = AccessTools.Method(TypeZXGame, ObfuscatedSymbols.Method_ZXGame_ShowSelectedMayors, Type.EmptyTypes);
                if (m == null) return false;
                m.Invoke(game, null);
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Error("[GameBridge] TriggerSelectedMayorsWindow failed", ex);
                return false;
            }
        }

        public static DXGUIObject CreateZXWindow(string title, bool bigWindow = true)
        {
            EnsureLobbyUiMeta();
            if (_typeZXWindow == null || _typeZXWindowTypeEnum == null) return null;
            object wtype = Enum.ToObject(_typeZXWindowTypeEnum, bigWindow ? 0 : 1);
            return Activator.CreateInstance(
                _typeZXWindow,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                null,
                new object[] { title ?? string.Empty, wtype },
                null) as DXGUIObject;
        }

        public static DXObject GetZXWindowContent(DXGUIObject window)
        {
            EnsureLobbyUiMeta();
            return window != null ? _windowContentProp?.GetValue(window) as DXObject : null;
        }

        public static void SetZXWindowTitle(DXGUIObject window, string title)
        {
            EnsureLobbyUiMeta();
            if (window != null) _windowTitleProp?.SetValue(window, title ?? string.Empty);
        }

        public static DXButton AddZXWindowBottomButton(DXGUIObject window, int position, string text, DXKeys key = DXKeys.None, int hueRotation = 0)
        {
            EnsureLobbyUiMeta();
            if (window == null || _windowAddBottomBtnMethod == null || _typeZXWindowBtnPosEnum == null) return null;
            object posEnum = Enum.ToObject(_typeZXWindowBtnPosEnum, position);
            return _windowAddBottomBtnMethod.Invoke(window, new object[] { posEnum, text ?? string.Empty, null, key, hueRotation }) as DXButton;
        }

        public static void ShowZXWindow(DXGUIObject window, Action onShown = null, int animType = 2)
        {
            EnsureLobbyUiMeta();
            if (window == null || _windowShowMethod == null || _typeZXWindowAnimEnum == null) return;
            object anim = Enum.ToObject(_typeZXWindowAnimEnum, animType);
            _windowShowMethod.Invoke(window, new object[] { onShown, anim });
        }

        public static DXTextComboBox CreateZXComboBox(List<string> items, int selectedIndex = 0)
        {
            EnsureLobbyUiMeta();
            DXTextComboBox cb = null;
            if (_typeZXComboBox != null)
            {
                try
                {
                    cb = Activator.CreateInstance(
                        _typeZXComboBox,
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        null,
                        null,
                        null) as DXTextComboBox;
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[GameBridge] CreateZXComboBox reflection failed: {ex.Message}");
                }
            }
            if (cb == null)
                cb = new DXTextComboBox();
            cb.Items = items ?? new List<string>();
            if (cb.Items.Count > 0)
                cb.SelectedIndex = Math.Max(0, Math.Min(selectedIndex, cb.Items.Count - 1));
            return cb;
        }

        public static DXButton CreateZXButtonSteam(string text, DXKeys key = DXKeys.None, int hueRotation = 0, bool smallFont = false)
        {
            EnsureLobbyUiMeta();
            if (_typeZXButtonSteam == null || _btnSteamTextCtor == null) return null;
            var btn = _btnSteamTextCtor.Invoke(new object[] { text ?? string.Empty, null }) as DXButton;
            if (btn == null) return null;
            if (smallFont && _btnSteamSmallFontProp != null)
                _btnSteamSmallFontProp.SetValue(btn, true);
            if (key != DXKeys.None && _btnSteamKeysProp?.GetValue(btn) is IList<DXKeys> keys)
                keys.Add(key);
            if (hueRotation != 0)
                SetZXButtonSteamHue(btn, hueRotation);
            return btn;
        }

        public static void SetZXButtonSteamText(DXButton btn, string text)
        {
            EnsureLobbyUiMeta();
            if (btn == null || _btnSteamTextProp == null) return;
            string desired = text ?? string.Empty;
            string current = _btnSteamTextProp.GetValue(btn) as string;
            if (string.Equals(current, desired, StringComparison.Ordinal)) return;

            // Dispose and clear cached DXTextObject GPU texture before text mutation
            // so DXVision creates a fresh texture instead of ReLoadInGPU() (which skews on Direct3DEx).
            if (_btnSteamLabelField?.GetValue(btn) is DXObject labelObj && labelObj.Image != null)
            {
                try { labelObj.Image.Dispose(); } catch { }
                labelObj.Image = null;
            }
            _btnSteamTextProp.SetValue(btn, desired);
        }

        public static void SetZXButtonSteamHue(DXButton btn, int hueRotation)
        {
            EnsureLobbyUiMeta();
            if (btn == null || _btnSteamOBarProp == null) return;
            if (_btnSteamOBarProp.GetValue(btn) is DXObject obar)
                obar.HueRotation = hueRotation;
        }

        /// <summary>
        /// Hides the horizontal wall-pipe bracket stubs on a ZXButtonSteam and trims its outer
        /// hit-box width to the visible octagonal button bar (OBar) so two buttons fit cleanly
        /// side-by-side inside a window column without overflowing the window border.
        /// </summary>
        public static void TrimZXButtonSteamSupports(DXButton btn)
        {
            EnsureLobbyUiMeta();
            if (btn == null) return;
            try
            {
                _btnSteamSupportsVisibleProp?.SetValue(btn, false);
                if (_btnSteamOBarProp?.GetValue(btn) is DXObject obar && obar.Width > 10f)
                {
                    float barX = obar.X;
                    float barW = obar.Width;
                    if (barX > 0.5f && btn.Children != null)
                    {
                        foreach (var child in btn.Children)
                        {
                            if (child != null)
                                child.X -= barX;
                        }
                    }
                    btn.Width = barW;
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] TrimZXButtonSteamSupports failed: {ex.Message}");
            }
        }

        public static DXTextRenderer GetFontRenderer(string fontMethodName)
        {
            EnsureLobbyUiMeta();
            try
            {
                if (_typeZXFontCatalogFonts != null && !string.IsNullOrEmpty(fontMethodName))
                {
                    var m = AccessTools.Method(_typeZXFontCatalogFonts, fontMethodName, Type.EmptyTypes);
                    if (m?.Invoke(null, null) is DXTextRenderer tr) return tr;
                }
            }
            catch { }
            return GetPlainTextRenderer();
        }

        public static bool ApplyMayor(string mayorId)
        {
            EnsureMayorMeta();
            if (string.IsNullOrEmpty(mayorId) || _mayorApplyMethod == null) return false;
            var dict = _mayorRegistryField?.GetValue(null) as IDictionary;
            if (dict == null || !dict.Contains(mayorId)) return false;
            object mayor = dict[mayorId];
            object ls = CurrentLevelState;
            if (mayor == null || ls == null) return false;

            int mayorLevel = GetMayorLevel(mayor);
            int currentCount = GetLevelCollectionCount("MayorStates");
            if (mayorLevel > 0 && currentCount >= mayorLevel)
            {
                ModLogger.Info($"[GameBridge] Ignored duplicate mayor selection '{mayorId}' (level={mayorLevel}, alreadySelected={currentCount}).");
                SetChoosingMayor(false);
                Patches.MayorSyncPatch.CloseActiveMayorWindow();
                return false;
            }

            try
            {
                _mayorApplyMethod.Invoke(mayor, new[] { ls });
                SetChoosingMayor(false);
                Patches.MayorSyncPatch.CancelPendingMayorPopup(resetRecoveryCounter: true);
                Patches.MayorSyncPatch.CloseActiveMayorWindow();
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] ApplyMayor failed: {ex.Message}");
                return false;
            }
        }

        public static int GetLevelCollectionCount(string name)
        {
            var prop = GetLevelProperty(name);
            var ls = CurrentLevelState;
            if (prop == null || ls == null) return 0;
            try
            {
                object v = prop.GetValue(ls);
                if (v is ICollection col) return col.Count;
                if (v is IEnumerable en) { int n = 0; foreach (var _ in en) n++; return n; }
            }
            catch { }
            return 0;
        }

        private static PropertyInfo _pMayorStateId, _pMayorStateDay;

        /// <summary>
        /// Deterministic FNV-1a 64-bit hash over committed MayorStates and (in Archon mode)
        /// BonusEntityTemplates counts. Uses explicit UTF-16 code-unit mixing instead of
        /// string.GetHashCode() so digests remain identical across 64-bit processes.
        /// </summary>
        internal static ulong ComputeMayorAndBonusStateHashCore(
            IEnumerable<KeyValuePair<string, int>> mayorStates,
            IReadOnlyDictionary<ulong, int> bonusTemplates)
        {
            ulong h = 14695981039346656037UL;
            if (mayorStates != null)
            {
                int mayorIdx = 0;
                foreach (var entry in mayorStates)
                {
                    mayorIdx++;
                    h ^= (ulong)(uint)mayorIdx;
                    h *= 1099511628211UL;
                    string id = entry.Key ?? string.Empty;
                    h ^= (ulong)(uint)id.Length;
                    h *= 1099511628211UL;
                    for (int i = 0; i < id.Length; i++)
                    {
                        h ^= id[i];
                        h *= 1099511628211UL;
                    }
                    h ^= (ulong)(uint)entry.Value;
                    h *= 1099511628211UL;
                }
            }

            if (bonusTemplates != null && bonusTemplates.Count > 0)
            {
                var sortedKeys = new List<ulong>(bonusTemplates.Count);
                foreach (var kv in bonusTemplates)
                {
                    if (kv.Value > 0)
                        sortedKeys.Add(kv.Key);
                }
                sortedKeys.Sort();
                h ^= (ulong)(uint)sortedKeys.Count ^ 0x424F4E55534D4159UL;
                h *= 1099511628211UL;
                for (int i = 0; i < sortedKeys.Count; i++)
                {
                    ulong tplId = sortedKeys[i];
                    int count = bonusTemplates[tplId];
                    h ^= tplId;
                    h *= 1099511628211UL;
                    h ^= (ulong)(uint)count;
                    h *= 1099511628211UL;
                }
            }
            return h;
        }

        public static ulong ComputeMayorAndBonusStateHash(bool includeBonusTemplates)
        {
            object ls = CurrentLevelState;
            if (ls == null) return 0UL;

            List<KeyValuePair<string, int>> mayorList = null;
            try
            {
                if (_pLsMayorStates?.GetValue(ls) is IEnumerable rawMayors)
                {
                    mayorList = new List<KeyValuePair<string, int>>(4);
                    foreach (object item in rawMayors)
                    {
                        if (item == null) continue;
                        if (_pMayorStateId == null || _pMayorStateDay == null)
                        {
                            Type itemType = item.GetType();
                            _pMayorStateId = itemType.GetProperty("ID", BindingFlags.Public | BindingFlags.Instance);
                            _pMayorStateDay = itemType.GetProperty("Day", BindingFlags.Public | BindingFlags.Instance);
                        }
                        string id = _pMayorStateId?.GetValue(item) as string ?? string.Empty;
                        int day = _pMayorStateDay != null ? Convert.ToInt32(_pMayorStateDay.GetValue(item)) : 0;
                        mayorList.Add(new KeyValuePair<string, int>(id, day));
                    }
                }
            }
            catch { }

            Dictionary<ulong, int> bonusDict = includeBonusTemplates ? GetLevelBonusTemplatesDict() : null;
            return ComputeMayorAndBonusStateHashCore(mayorList, bonusDict);
        }

        // ====================================================================
        // Right-click interaction, CCommandable snapshot & unit wake-up helpers
        // ====================================================================

        public struct CommandableSnapshot
        {
            public ulong EntityId;
            public object Commandable;
            public object Cmd;
            public object Target;
            public object ShouldUpdate;
        }

        private static bool _interactionMetaInit;
        private static FieldInfo _fLevelPendingCmd;
        private static FieldInfo _fLevelMouseEntity;
        private static MethodInfo _mIsOppositeNature;
        private static PropertyInfo _pCapsuleBroken;
        private static FieldInfo _fCmdableCurCmd;
        private static FieldInfo _fCmdableCurTarget;
        private static MethodInfo _mBehavSetResetState;
        private static MethodInfo _mBehavSetResetMem;
        private static MethodInfo _mBehavTick;
        private static MethodInfo _mMovableTick;

        private static void EnsureInteractionMeta()
        {
            if (_interactionMetaInit) return;
            _interactionMetaInit = true;
            try
            {
                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                _fLevelPendingCmd = TypeZXSystemGameLevel?.GetField(ObfuscatedSymbols.Field_LevelSys_PendingCommand, F);
                _fLevelMouseEntity = TypeZXSystemGameLevel?.GetField(ObfuscatedSymbols.Field_LevelSys_MouseEntity, F);

                Type zxEntity = TypeZXEntity;
                if (zxEntity != null)
                    _mIsOppositeNature = AccessTools.Method(zxEntity, ObfuscatedSymbols.Method_ZXEntity_IsOppositeNature, new[] { zxEntity });

                Type tCapsule = GameAssembly?.GetType("ZX.Entities.InfectedCapsule");
                if (tCapsule != null)
                    _pCapsuleBroken = tCapsule.GetProperty("Broken", BindingFlags.Public | BindingFlags.Instance);

                Type tCmdable = TypeCCommandable;
                if (tCmdable != null)
                {
                    _fCmdableCurCmd = tCmdable.GetField(ObfuscatedSymbols.Field_CCommandable_Command, F);
                    _fCmdableCurTarget = tCmdable.GetField(ObfuscatedSymbols.Field_CCommandable_Target, F);
                }

                Type tCBehav = _mGetEntityBehaviour?.ReturnType ?? GameAssembly?.GetType("ZX.Components.CBehaviour");
                if (tCBehav != null)
                {
                    _mBehavSetResetState = AccessTools.Method(tCBehav, ObfuscatedSymbols.Method_CBehaviour_SetPerformFullReset, new[] { typeof(bool) });
                    _mBehavSetResetMem = AccessTools.Method(tCBehav, ObfuscatedSymbols.Method_CBehaviour_SetPerformResetMem, new[] { typeof(bool) });
                    _mBehavTick = AccessTools.Method(tCBehav, ObfuscatedSymbols.Method_CBehaviour_OnUpdate, Type.EmptyTypes);
                }

                Type tCMov = TypeCMovable;
                if (tCMov != null)
                    _mMovableTick = AccessTools.Method(tCMov, ObfuscatedSymbols.Method_CMovable_OnUpdate, Type.EmptyTypes);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] EnsureInteractionMeta failed: {ex.Message}");
            }
        }

        public static object GetPendingCommandOnLevelSys()
        {
            EnsureInteractionMeta();
            object levelSys = LevelSystemInstance;
            if (levelSys == null || _fLevelPendingCmd == null) return null;
            try { return _fLevelPendingCmd.GetValue(levelSys); } catch { return null; }
        }

        public static DXEntity GetMouseEntityOnLevelSys()
        {
            EnsureInteractionMeta();
            object levelSys = LevelSystemInstance;
            if (levelSys == null || _fLevelMouseEntity == null) return null;
            try { return _fLevelMouseEntity.GetValue(levelSys) as DXEntity; } catch { return null; }
        }

        public static DXIsometricGridObject GetOWorldOnLevelSys()
        {
            object levelSys = LevelSystemInstance;
            if (levelSys == null || FieldLevelSysOWorld == null) return null;
            try { return FieldLevelSysOWorld.GetValue(levelSys) as DXIsometricGridObject; } catch { return null; }
        }

        public static bool IsPixelOverLevelHud(Point viewerPixel)
        {
            EnsureCameraIntroFields();
            object levelSys = LevelSystemInstance;
            if (levelSys == null || _fLevelSysHudRoot == null) return false;
            try
            {
                var hudRoot = _fLevelSysHudRoot.GetValue(levelSys) as DXObject;
                return hudRoot != null && hudRoot.ContainsPixel(viewerPixel);
            }
            catch { return false; }
        }

        public static bool IsSafeWorldViewerPixel(Point viewerPixel, int margin = 28)
        {
            var sp = DXGame.Current?.ScreenParameters;
            if (sp == null) return false;
            Rectangle view = sp.ViewArea;
            if (!view.Contains(viewerPixel)) return false;
            if (margin > 0 && view.Width > margin * 4 && view.Height > margin * 4)
            {
                if (viewerPixel.X < view.X + margin || viewerPixel.X >= view.Right - margin
                    || viewerPixel.Y < view.Y + margin || viewerPixel.Y >= view.Bottom - margin)
                    return false;
            }
            return !IsPixelOverLevelHud(viewerPixel);
        }

        public static bool TryWorldToViewerPixel(PointF worldPos, out Point viewerPixel)
        {
            viewerPixel = Point.Empty;
            var isoBottom = GetOWorldOnLevelSys()?.IsometricBottom;
            if (isoBottom == null) return false;
            try
            {
                PointF pf = isoBottom.ObjectPointToPixelPoint(worldPos);
                if (float.IsNaN(pf.X) || float.IsNaN(pf.Y) || float.IsInfinity(pf.X) || float.IsInfinity(pf.Y))
                    return false;
                viewerPixel = Point.Round(pf);
                return true;
            }
            catch { return false; }
        }

        private static DXEntity ResolvePickedEntityAtPixel(Point viewerPixel)
        {
            var scene = DXScene.Current;
            if (scene == null) return null;
            List<DXObject> hits;
            try { hits = scene.VisibleObjectsFromPixel(viewerPixel, force: true); }
            catch { return null; }
            if (hits == null || hits.Count == 0) return null;

            bool IgnoreObj(DXObject o)
            {
                if (o == null || o is DXObject_ProjectClip) return true;
                return false;
            }

            // Mirror ZXSystemGameLevel hover priority: PickableItem/alive Unit first, then any entity.
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 0; i < hits.Count; i++)
                {
                    DXObject o = hits[i];
                    if (IgnoreObj(o)) continue;
                    DXEntity resolved = o.Entity ?? (o.Tag as DXEntity);
                    if (resolved == null && o.Parent != null && o.Parent.Entity != null && o.Parent.Opacity > 0.3f)
                        resolved = o.Parent.Entity;
                    if (resolved == null || TypeZXEntity == null || !TypeZXEntity.IsInstanceOfType(resolved)) continue;
                    if (pass == 0)
                    {
                        bool isPickable = IsPickableItemEntity(resolved);
                        bool isTagUnit = o.Tag is DXEntity && TypeUnit != null && TypeUnit.IsInstanceOfType(o.Tag);
                        bool isPickParent = o.Parent != null && IsPickableItemEntity(o.Parent.Entity) && o.Parent.Opacity > 0.3f;
                        if (!isPickable && !isTagUnit && !isPickParent) continue;
                    }
                    if (TypeUnit != null && TypeUnit.IsInstanceOfType(resolved) && !IsEntityAlive(resolved))
                        continue;
                    return resolved;
                }
            }
            return null;
        }

        public static bool TryFindEntityHoverPixel(DXEntity targetEntity, out Point viewerPixel, out string strategy, int skipMatches = 0)
        {
            viewerPixel = Point.Empty;
            strategy = "none";
            if (targetEntity == null || targetEntity.Disposed) return false;

            var sp = DXGame.Current?.ScreenParameters;
            Rectangle view = sp?.ViewArea ?? Rectangle.Empty;
            var scene = DXScene.Current;

            bool hasWorldPx = TryWorldToViewerPixel(targetEntity.Position, out Point worldPx);
            var candidates = new List<KeyValuePair<Point, string>>(18);
            if (hasWorldPx)
                candidates.Add(new KeyValuePair<Point, string>(worldPx, "world_pos"));

            if (targetEntity.SceneObject != null
                && targetEntity.SceneObject.IsPixelAreaVisible
                && targetEntity.SceneObject.PreComputedVisible)
            {
                Rectangle r = Rectangle.Round(targetEntity.SceneObject.PixelArea);
                if (r.Width > 0 && r.Height > 0)
                {
                    float[] fx = { 0.5f, 0.5f, 0.5f, 0.35f, 0.65f, 0.35f, 0.65f, 0.5f, 0.5f };
                    float[] fy = { 0.5f, 0.65f, 0.35f, 0.5f, 0.5f, 0.65f, 0.65f, 0.78f, 0.22f };
                    for (int i = 0; i < fx.Length; i++)
                    {
                        var pt = new Point(
                            r.X + (int)Math.Round(r.Width * fx[i]),
                            r.Y + (int)Math.Round(r.Height * fy[i]));
                        candidates.Add(new KeyValuePair<Point, string>(pt, i == 0 ? "sprite_center" : "sprite_sample"));
                    }
                }
            }

            if (hasWorldPx)
            {
                int[] dx = { -12, 12, 0, -16, 16 };
                int[] dy = { 10, 10, 14, 16, 16 };
                for (int i = 0; i < dx.Length; i++)
                    candidates.Add(new KeyValuePair<Point, string>(new Point(worldPx.X + dx[i], worldPx.Y + dy[i]), "world_offset"));
            }

            // Pass 1: pixel that resolves cleanly to targetEntity AND is clickable (not covered by OEntityMeter / overlay).
            int skipped = 0;
            for (int i = 0; i < candidates.Count; i++)
            {
                Point p = candidates[i].Key;
                if (!view.IsEmpty && !view.Contains(p)) continue;
                if (IsPixelOverLevelHud(p)) continue;
                if (ReferenceEquals(ResolvePickedEntityAtPixel(p), targetEntity)
                    && (scene == null || scene.VisibleObjectFromMouse(p, force: true) != null))
                {
                    if (skipped < skipMatches) { skipped++; continue; }
                    viewerPixel = p;
                    strategy = candidates[i].Value + "_pixel_hit";
                    return true;
                }
            }

            // Pass 2: unoccluded world projection (relies on ZXSystemGameLevel 3x3 cell fallback).
            int[] p2Dx = { 0, -10, 10, 0 };
            int[] p2Dy = { 0, 10, 10, 14 };
            if (hasWorldPx)
            {
                for (int i = 0; i < p2Dx.Length; i++)
                {
                    Point p = new Point(worldPx.X + p2Dx[i], worldPx.Y + p2Dy[i]);
                    if ((!view.IsEmpty && !view.Contains(p)) || IsPixelOverLevelHud(p)) continue;
                    DXEntity blocker = ResolvePickedEntityAtPixel(p);
                    if ((blocker == null || ReferenceEquals(blocker, targetEntity))
                        && (scene == null || scene.VisibleObjectFromMouse(p, force: true) != null))
                    {
                        if (skipped < skipMatches) { skipped++; continue; }
                        viewerPixel = p;
                        strategy = i == 0 ? "world_fallback" : "world_offset_fallback";
                        return true;
                    }
                }
            }

            // Pass 3: any valid in-view non-HUD candidate.
            for (int i = 0; i < candidates.Count; i++)
            {
                Point p = candidates[i].Key;
                if ((!view.IsEmpty && !view.Contains(p)) || IsPixelOverLevelHud(p)) continue;
                if (skipped < skipMatches) { skipped++; continue; }
                viewerPixel = p;
                strategy = candidates[i].Value + "_best_effort";
                return true;
            }

            if (hasWorldPx)
            {
                viewerPixel = worldPx;
                strategy = "world_unclamped";
                return true;
            }
            return false;
        }

        public static Dictionary<string, object> GetMouseHoverDiagnostics(Point? overridePixel = null)
        {
            object levelSys = LevelSystemInstance;
            DXEntity mouseEnt = GetMouseEntityOnLevelSys();
            PointF mouseWorld = PointF.Empty;
            Point mouseCell = Point.Empty;
            try
            {
                if (levelSys != null && _fieldLevelSysMouseWorldPos != null)
                    mouseWorld = (PointF)_fieldLevelSysMouseWorldPos.GetValue(levelSys);
                if (levelSys != null && _fieldLevelSysMouseCell != null)
                    mouseCell = (Point)_fieldLevelSysMouseCell.GetValue(levelSys);
            }
            catch { }

            Point viewerPx = overridePixel ?? DXHelper_Mouse.ViewerPosition;
            DXObject visObj = null;
            DXObject forceVisObj = null;
            int lastCount = 0;
            int forceCount = -1;
            int renderIter = -1;
            Point curMouse = Point.Empty;
            string lastObjectsDump = string.Empty;
            try
            {
                var scene = DXScene.Current;
                if (scene != null)
                {
                    renderIter = scene.Render_Iteration;
                    var lastList = scene.LastObjectsAtMousePixel;
                    lastCount = lastList?.Count ?? 0;
                    if (lastList != null && lastList.Count > 0)
                    {
                        var sb = new System.Text.StringBuilder();
                        var fDrawPos = typeof(DXObject).GetField("_DrawPosition", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                        for (int li = 0; li < lastList.Count; li++)
                        {
                            var o = lastList[li];
                            if (o == null) continue;
                            if (sb.Length > 0) sb.Append(" | ");
                            int dp = fDrawPos != null ? (int)fDrawPos.GetValue(o) : -1;
                            string par = o.Parent != null ? (!string.IsNullOrEmpty(o.Parent.ID) ? o.Parent.ID : o.Parent.GetType().Name) : "null";
                            sb.Append($"{(string.IsNullOrEmpty(o.ID) ? o.GetType().Name : o.ID)}(dp={dp},clk={o.MouseClickInteractionEnabled},pm={o.PixelVisibilityMode},par={par},ent={o.Entity?.ID})");
                        }
                        lastObjectsDump = sb.ToString();
                    }
                    var fCurMouse = typeof(DXScene).GetField("_CurrentMouse", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    if (fCurMouse != null) curMouse = (Point)fCurMouse.GetValue(scene);
                    DXScene.UsePreviousFrameForComputing = true;
                    visObj = scene.VisibleObjectFromMouse(viewerPx);
                    forceVisObj = scene.VisibleObjectFromMouse(viewerPx, force: true);
                    forceCount = scene.VisibleObjectsFromPixel(viewerPx, force: true)?.Count ?? 0;
                    DXScene.UsePreviousFrameForComputing = false;
                }
            }
            catch { DXScene.UsePreviousFrameForComputing = false; }

            var game = DXGame.Current;
            return new Dictionary<string, object>
            {
                ["mouseEntityId"] = mouseEnt != null && !mouseEnt.Disposed ? mouseEnt.ID : 0UL,
                ["mouseEntityType"] = mouseEnt?.GetType().Name ?? string.Empty,
                ["mouseWorldX"] = Math.Round(mouseWorld.X, 3),
                ["mouseWorldY"] = Math.Round(mouseWorld.Y, 3),
                ["mouseCellX"] = mouseCell.X,
                ["mouseCellY"] = mouseCell.Y,
                ["viewerX"] = viewerPx.X,
                ["viewerY"] = viewerPx.Y,
                ["dxMouseX"] = DXMouseState.Current.Position.X,
                ["dxMouseY"] = DXMouseState.Current.Position.Y,
                ["sceneCurMouseX"] = curMouse.X,
                ["sceneCurMouseY"] = curMouse.Y,
                ["renderIter"] = renderIter,
                ["hudBlocked"] = IsPixelOverLevelHud(viewerPx),
                ["visibleObjectHit"] = visObj != null ? (!string.IsNullOrEmpty(visObj.ID) ? visObj.ID : visObj.GetType().Name) : "null",
                ["forceVisibleHit"] = forceVisObj != null ? (!string.IsNullOrEmpty(forceVisObj.ID) ? forceVisObj.ID : forceVisObj.GetType().Name) : "null",
                ["lastObjectsAtMouseCount"] = lastCount,
                ["lastObjectsDump"] = lastObjectsDump,
                ["forceObjectsCount"] = forceCount,
                ["dxFocused"] = game?.Focused ?? false,
                ["dxVisible"] = game?.Visible ?? false,
                ["dxInputEnabled"] = game?.InputEnabled ?? false,
                ["dxEnableMouse"] = game?.EnableMouseEvents ?? false
            };
        }

        public static bool SimulateSceneRightClick(Point viewerPixel, bool useDirectMethod, out string invokedVia, out string error)
        {
            invokedVia = "none";
            error = null;
            object levelSys = LevelSystemInstance;
            if (levelSys == null)
            {
                error = "no active level system";
                return false;
            }

            if (useDirectMethod)
            {
                if (MethodLevelSysOnSceneRightClick == null)
                {
                    error = "MethodLevelSysOnSceneRightClick missing";
                    return false;
                }
                DXObject oWorld = GetOWorldOnLevelSys();
                ParameterInfo[] ps = MethodLevelSysOnSceneRightClick.GetParameters();
                object[] invokeArgs = ps.Length == 1 ? new object[] { oWorld } : Array.Empty<object>();
                MethodLevelSysOnSceneRightClick.Invoke(levelSys, invokeArgs);
                invokedVia = "MethodLevelSysOnSceneRightClick";
                return true;
            }

            var game = DXGame.Current;
            if (game == null || game.Scene?.RootObject == null)
            {
                error = "no active DXGame scene";
                return false;
            }
            var buttons = DXInputState.Current?.Mouse?.Buttons;
            Point prevPos = DXInputState.Current.Mouse.Position;
            bool addedRight = buttons != null && !buttons.Contains(DXMouseState.TButton.Right);
            try
            {
                DXInputState.Current.Mouse.Position = viewerPixel;
                if (addedRight) buttons.Add(DXMouseState.TButton.Right);
                game.ProcessMouseDown(DXMouseState.TButton.Right, viewerPixel);
                invokedVia = "DXGame.ProcessMouseDown";
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (addedRight) buttons.Remove(DXMouseState.TButton.Right);
                DXInputState.Current.Mouse.Position = prevPos;
            }
        }

        public static object GetAttackCommandObject() => GetCommandByName("Attack");

        public static bool IsEnemyOrAttackableCapsule(DXEntity targetEntity, DXEntity referencePlayerUnit)
        {
            if (targetEntity == null || targetEntity.Disposed || referencePlayerUnit == null)
                return false;
            EnsureInteractionMeta();
            try
            {
                if (_mIsOppositeNature != null && (bool)_mIsOppositeNature.Invoke(targetEntity, new object[] { referencePlayerUnit }))
                    return true;
                if (string.Equals(targetEntity.GetType().Name, "InfectedCapsule", StringComparison.Ordinal))
                    return _pCapsuleBroken == null || !(bool)_pCapsuleBroken.GetValue(targetEntity);
            }
            catch { }
            return false;
        }

        public static List<CommandableSnapshot> SnapshotSelectedCommandables()
        {
            EnsureInteractionMeta();
            if (_fCmdableCurCmd == null || _fCmdableCurTarget == null) return null;

            List<CommandableSnapshot> snaps = null;
            foreach (object item in EnumerateSelectedComponents())
            {
                var ent = (item as DXComponent)?.Entity;
                if (ent == null || ent.Disposed || !IsPlayerEntity(ent)) continue;
                object cmdable = GetCommandableObject(ent);
                if (cmdable == null) continue;
                if (snaps == null) snaps = new List<CommandableSnapshot>();
                snaps.Add(new CommandableSnapshot
                {
                    EntityId = ent.ID,
                    Commandable = cmdable,
                    Cmd = _fCmdableCurCmd.GetValue(cmdable),
                    Target = _fCmdableCurTarget.GetValue(cmdable),
                    ShouldUpdate = _fieldCmdShouldUpdate?.GetValue(cmdable)
                });
            }
            return snaps;
        }

        public static void RestoreSelectedCommandables(List<CommandableSnapshot> snaps)
        {
            if (snaps == null || _fCmdableCurCmd == null || _fCmdableCurTarget == null) return;
            for (int i = 0; i < snaps.Count; i++)
            {
                var s = snaps[i];
                if (s.Commandable == null) continue;
                try
                {
                    _fCmdableCurCmd.SetValue(s.Commandable, s.Cmd);
                    _fCmdableCurTarget.SetValue(s.Commandable, s.Target);
                    if (_fieldCmdShouldUpdate != null && s.ShouldUpdate != null)
                        _fieldCmdShouldUpdate.SetValue(s.Commandable, s.ShouldUpdate);
                }
                catch { }
            }
        }

        public static bool IsPickableItemEntity(DXEntity entity) =>
            entity != null && !entity.Disposed && TypePickableItem != null && TypePickableItem.IsInstanceOfType(entity);

        public static ulong GetCommandableTargetEntityId(object cmdable)
        {
            if (cmdable == null || _fCmdableCurTarget == null)
                return 0UL;
            try
            {
                object target = _fCmdableCurTarget.GetValue(cmdable);
                if (target == null)
                    return 0UL;
                UnpackCommandTarget(target, out ulong tgtId, out _, out _, out _);
                return tgtId;
            }
            catch
            {
                return 0UL;
            }
        }

        public static int GetTravelCommandId()
        {
            object travelCmd = GetCommandByName("Travel");
            return travelCmd != null ? GetCommandId(travelCmd) : 0;
        }

        public static bool IsWeaponSubCommand(object cmdObj)
        {
            if (cmdObj == null) return false;
            string name = cmdObj.GetType().Name;
            if (string.Equals(name, "Attack", StringComparison.Ordinal))
                return false;
            return name.EndsWith("Attack", StringComparison.Ordinal)
                || string.Equals(name, "ArtilleryManExplosive", StringComparison.Ordinal);
        }

        public struct PendingResourceCost
        {
            public int Gold;
            public int Wood;
            public int Stone;
            public int Iron;
            public int Oil;
            public int Energy;
            public int Food;
            public int Workers;
            public int EmpirePoints;

            public bool IsZero =>
                Gold == 0 && Wood == 0 && Stone == 0 && Iron == 0
                && Oil == 0 && Energy == 0 && Food == 0 && Workers == 0
                && EmpirePoints == 0;

            public static PendingResourceCost operator +(PendingResourceCost a, PendingResourceCost b)
            {
                return new PendingResourceCost
                {
                    Gold = a.Gold + b.Gold,
                    Wood = a.Wood + b.Wood,
                    Stone = a.Stone + b.Stone,
                    Iron = a.Iron + b.Iron,
                    Oil = a.Oil + b.Oil,
                    Energy = a.Energy + b.Energy,
                    Food = a.Food + b.Food,
                    Workers = a.Workers + b.Workers,
                    EmpirePoints = a.EmpirePoints + b.EmpirePoints
                };
            }
        }

        private static bool _costPropsInit;
        private static PropertyInfo _propCostGold, _propCostWood, _propCostStone, _propCostIron, _propCostOil, _propCostEnergy, _propCostFood, _propCostWorkers;

        public static bool TryGetCommandResourceCost(object command, object executor, out PendingResourceCost cost)
        {
            cost = default;
            if (command == null || executor == null || _methodGetResourcesCost == null)
                return false;

            try
            {
                object boxedCost = _methodGetResourcesCost.Invoke(command, new[] { executor });
                if (boxedCost == null)
                    return false;

                if (!_costPropsInit)
                {
                    Type tCost = boxedCost.GetType();
                    _propCostGold = tCost.GetProperty("Gold", BindingFlags.Public | BindingFlags.Instance);
                    _propCostWood = tCost.GetProperty("Wood", BindingFlags.Public | BindingFlags.Instance);
                    _propCostStone = tCost.GetProperty("Stone", BindingFlags.Public | BindingFlags.Instance);
                    _propCostIron = tCost.GetProperty("Iron", BindingFlags.Public | BindingFlags.Instance);
                    _propCostOil = tCost.GetProperty("Oil", BindingFlags.Public | BindingFlags.Instance);
                    _propCostEnergy = tCost.GetProperty("Energy", BindingFlags.Public | BindingFlags.Instance);
                    _propCostFood = tCost.GetProperty("Food", BindingFlags.Public | BindingFlags.Instance);
                    _propCostWorkers = tCost.GetProperty("Workers", BindingFlags.Public | BindingFlags.Instance);
                    _costPropsInit = true;
                }

                int ReadPosInt(PropertyInfo p) => p != null ? Math.Max(0, Convert.ToInt32(p.GetValue(boxedCost, null))) : 0;
                cost = new PendingResourceCost
                {
                    Gold = ReadPosInt(_propCostGold),
                    Wood = ReadPosInt(_propCostWood),
                    Stone = ReadPosInt(_propCostStone),
                    Iron = ReadPosInt(_propCostIron),
                    Oil = ReadPosInt(_propCostOil),
                    Energy = ReadPosInt(_propCostEnergy),
                    Food = ReadPosInt(_propCostFood),
                    Workers = ReadPosInt(_propCostWorkers)
                };
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Evaluates whether the provided stockpile and fixed supplies cover <paramref name="candidate"/>
        /// on top of <paramref name="pendingTotal"/>. Only dimensions where <paramref name="candidate"/>
        /// has a positive cost are checked (matching vanilla ZXLevelState.CanAfford).
        /// </summary>
        public static bool CanAffordWithPendingAmounts(
            in PendingResourceCost candidate,
            in PendingResourceCost pendingTotal,
            int curGold,
            int curWood,
            int curStone,
            int curIron,
            int curOil,
            int availEnergy,
            int availFood,
            int availWorkers,
            int availEmpirePoints = int.MaxValue)
        {
            PendingResourceCost total = candidate + pendingTotal;
            if (candidate.Gold > 0 && curGold < total.Gold) return false;
            if (candidate.Wood > 0 && curWood < total.Wood) return false;
            if (candidate.Stone > 0 && curStone < total.Stone) return false;
            if (candidate.Iron > 0 && curIron < total.Iron) return false;
            if (candidate.Oil > 0 && curOil < total.Oil) return false;
            if (candidate.Energy > 0 && availEnergy < total.Energy) return false;
            if (candidate.Food > 0 && availFood < total.Food) return false;
            if (candidate.Workers > 0 && availWorkers < total.Workers) return false;
            if (candidate.EmpirePoints > 0 && availEmpirePoints < total.EmpirePoints) return false;
            return true;
        }

        public static bool CanAffordWithPending(PendingResourceCost candidate, PendingResourceCost pendingTotal)
        {
            if (candidate.IsZero) return true;
            if (Sync.CoopSessionManager.IsMultiFactionActive && Sync.FactionContextManager.IsInitialized)
                Sync.FactionContextManager.SyncRestingOwnerIfIdle();

            object ls = CurrentLevelState;
            if (ls == null) return true;

            try
            {
                int curGold = candidate.Gold > 0 ? GetLevelInt("Gold") : 0;
                int curWood = candidate.Wood > 0 ? GetLevelInt("Wood") : 0;
                int curStone = candidate.Stone > 0 ? GetLevelInt("Stone") : 0;
                int curIron = candidate.Iron > 0 ? GetLevelInt("Iron") : 0;
                int curOil = candidate.Oil > 0 ? GetLevelInt("Oil") : 0;
                int availEnergy = candidate.Energy > 0 && _methodLevelStateAvailEnergy != null
                    ? Convert.ToInt32(_methodLevelStateAvailEnergy.Invoke(ls, null))
                    : int.MaxValue;
                int availFood = candidate.Food > 0 && _methodLevelStateAvailFood != null
                    ? Convert.ToInt32(_methodLevelStateAvailFood.Invoke(ls, null))
                    : int.MaxValue;
                int availWorkers = candidate.Workers > 0 && _methodLevelStateAvailWorkers != null
                    ? Convert.ToInt32(_methodLevelStateAvailWorkers.Invoke(ls, null))
                    : int.MaxValue;
                int availEmpire = candidate.EmpirePoints > 0
                    ? GetCampaignEmpirePointsRemaining()
                    : int.MaxValue;

                return CanAffordWithPendingAmounts(
                    in candidate,
                    in pendingTotal,
                    curGold,
                    curWood,
                    curStone,
                    curIron,
                    curOil,
                    availEnergy,
                    availFood,
                    availWorkers,
                    availEmpire);
            }
            catch
            {
                return true;
            }
        }

        public static bool IsAttackCommand(object cmdObj)
        {
            if (cmdObj == null) return false;
            string name = cmdObj.GetType().Name;
            return name.IndexOf("Attack", StringComparison.OrdinalIgnoreCase) >= 0
                || string.Equals(name, "UseItem_Grenade", StringComparison.Ordinal);
        }

        public static void PlayUnitCommandVoice(DXEntity entity, bool isAttack)
        {
            if (entity == null || entity.Disposed || DXScene.Current == null || _methodEntityGetDefaultParams == null)
                return;
            if (TypeZXEntity != null && !TypeZXEntity.IsInstanceOfType(entity))
                return;

            Determinism.LockstepClock.EnterAudioContext();
            try
            {
                object audio = _fieldAudioCurrent?.GetValue(null);
                if (audio == null) return;

                object defParams = _methodEntityGetDefaultParams.Invoke(entity, null);
                if (defParams == null) return;

                if (_propDefParamsSoundsGeneric == null || _propDefParamsSoundsAttack == null)
                {
                    Type dpType = defParams.GetType();
                    _propDefParamsSoundsGeneric = dpType.GetProperty("SoundsOnCommandGeneric", BindingFlags.Public | BindingFlags.Instance);
                    _propDefParamsSoundsAttack = dpType.GetProperty("SoundsOnCommandAttack", BindingFlags.Public | BindingFlags.Instance);
                }

                var list = (isAttack
                    ? _propDefParamsSoundsAttack?.GetValue(defParams, null) as List<string>
                    : _propDefParamsSoundsGeneric?.GetValue(defParams, null) as List<string>);

                if ((list == null || list.Count == 0) && isAttack)
                    list = _propDefParamsSoundsGeneric?.GetValue(defParams, null) as List<string>;

                if (list == null || list.Count == 0) return;

                if (!isAttack && _typeUnit != null && _typeUnit.IsInstanceOfType(entity) && _methodAudioPickWeightedVoice != null)
                {
                    _methodAudioPickWeightedVoice.Invoke(audio, new object[] { list });
                }
                else if (_methodAudioPlayUniqueList != null)
                {
                    _methodAudioPlayUniqueList.Invoke(audio, new object[] { ZXSoundCategory.UnitVoices, ZXUniqueSoundType.EntityVoice, list });
                }
            }
            catch { }
            finally
            {
                Determinism.LockstepClock.ExitAudioContext();
            }
        }

        public static void PlayLocalBuildOrOrderFeedback(Type targetEntityType, bool preferCreationSound, DXEntity fallbackExecutor = null)
        {
            if (DXScene.Current == null || _methodAudioPlay2DSoundList == null || _methodEntityGetDefaultParams == null)
                return;

            Determinism.LockstepClock.EnterAudioContext();
            try
            {
                object audio = _fieldAudioCurrent?.GetValue(null);
                if (audio == null) return;

                DXEntity sampleEntity = targetEntityType != null ? GetEntityTemplateByType(targetEntityType)?.Entity : null;
                if (sampleEntity == null) sampleEntity = fallbackExecutor;
                if (sampleEntity == null) return;

                object defParams = _methodEntityGetDefaultParams.Invoke(sampleEntity, null);
                if (defParams == null) return;

                if (_propDefParamsSoundsCreation == null || _propDefParamsSoundsSelected == null)
                {
                    Type dpType = defParams.GetType();
                    _propDefParamsSoundsCreation = dpType.GetProperty("SoundsOnCreation", BindingFlags.Public | BindingFlags.Instance);
                    _propDefParamsSoundsSelected = dpType.GetProperty("SoundsOnSelected", BindingFlags.Public | BindingFlags.Instance);
                }

                var list = (preferCreationSound
                    ? _propDefParamsSoundsCreation?.GetValue(defParams, null) as List<string>
                    : _propDefParamsSoundsSelected?.GetValue(defParams, null) as List<string>);
                if ((list == null || list.Count == 0))
                    list = _propDefParamsSoundsSelected?.GetValue(defParams, null) as List<string>;

                if (list != null && list.Count > 0)
                {
                    _methodAudioPlay2DSoundList.Invoke(audio, new object[] { ZXSoundCategory.Effects, list });
                }
            }
            catch { }
            finally
            {
                Determinism.LockstepClock.ExitAudioContext();
            }
        }

        private static PropertyInfo _pCmdResetMemModes;

        public static void NotifyUnitCommandExecuted(object executorObj, object cmdObj)
        {
            if (IsWeaponSubCommand(cmdObj)) return;
            var ent = executorObj as DXEntity;
            if (ent == null || ent.Disposed) return;
            EnsureInteractionMeta();

            object cbehav = null;
            if (_mGetEntityBehaviour != null && _mGetEntityBehaviour.DeclaringType.IsInstanceOfType(ent))
            {
                try { cbehav = _mGetEntityBehaviour.Invoke(ent, null); } catch { cbehav = null; }
            }

            string cmdName = cmdObj?.GetType().Name;
            bool isTargetPriorityCmd = cmdName != null && cmdName.StartsWith("SetTargetPriority", StringComparison.Ordinal);
            bool shouldResetMem = true;
            if (cmdObj != null)
            {
                try
                {
                    if (_pCmdResetMemModes == null)
                    {
                        Type baseCmdType = GameAssembly?.GetType("ZX.Commands.ZXCommand") ?? cmdObj.GetType();
                        _pCmdResetMemModes = baseCmdType.GetProperty("ResetMemModesAfterSelectingTarget", BindingFlags.Public | BindingFlags.Instance);
                    }
                    if (_pCmdResetMemModes != null && _pCmdResetMemModes.GetValue(cmdObj, null) is bool rm)
                        shouldResetMem = rm;
                }
                catch { }
            }

            if (cbehav != null)
            {
                try
                {
                    if (shouldResetMem)
                        _mBehavSetResetMem?.Invoke(cbehav, new object[] { true });
                    if (string.Equals(cmdName, "Interact", StringComparison.Ordinal)
                        || string.Equals(cmdName, "Travel", StringComparison.Ordinal))
                    {
                        _mBehavSetResetState?.Invoke(cbehav, new object[] { true });
                    }
                }
                catch { }
            }

            // Wake odd-parity units on the exact command tick so an entire squad reacts together
            // without waiting up to 33-100ms staggered across IsIAFrameModule(4) parity boundaries.
            // Skip for SetTargetPriority* commands which only toggle a targeting enum and should not advance unit AI ticks.
            if (!isTargetPriorityCmd
                && Determinism.LockstepClock.IsDeterministicModeActive
                && !Determinism.LockstepClock.PausedBySession
                && !ent.IsIAFrameModule(4))
            {
                int origHash = ent.HashCode;
                ent.HashCode = origHash ^ 1;
                try
                {
                    if (cbehav != null) _mBehavTick?.Invoke(cbehav, null);
                    if (_mGetEntityMovable != null && _mGetEntityMovable.DeclaringType.IsInstanceOfType(ent))
                    {
                        object cmov = _mGetEntityMovable.Invoke(ent, null);
                        if (cmov != null) _mMovableTick?.Invoke(cmov, null);
                    }
                }
                catch { }
                finally
                {
                    ent.HashCode = origHash;
                }
            }
        }

        // ====================================================================
        // Random Survival Map Generator & Balance Scaling Helpers
        // ====================================================================

        public static MethodInfo GetMapGeneratorMethod() => _methodMapGeneratorGenerate;

        public static int GetRandomParamsNCells(object randomParams)
        {
            if (randomParams == null || _propRandomParamsNCells == null) return 256;
            return (int)_propRandomParamsNCells.GetValue(randomParams);
        }

        public static void SetRandomParamsNCells(object randomParams, int nCells)
        {
            if (randomParams != null && _propRandomParamsNCells != null)
                _propRandomParamsNCells.SetValue(randomParams, nCells);
        }

        public static float GetRandomParamsFactorGameDuration(object randomParams)
        {
            if (randomParams == null || _propRandomParamsFactorDuration == null) return 1f;
            return (float)_propRandomParamsFactorDuration.GetValue(randomParams);
        }

        public static IDictionary GetMapThemesDictionary()
        {
            if (_methodZXMapThemeGetThemes == null) return null;
            return _methodZXMapThemeGetThemes.Invoke(null, null) as IDictionary;
        }

        public struct MapThemeBalanceSnapshot
        {
            public object ThemeObj;
            public DXRange<int> NumDoomVillages;
            public DXRange<int> DoomVillagesSize;
            public DXRange<int> NumTreasures;
            public DXRange<int> NumSuppyFood;
            public DXRange<int> NumSuppyEnergy;
            public int NumInfectedGiants;
            public int NumInfectedMutants;
            public double InfectedFactor;
        }

        public static MapThemeBalanceSnapshot CaptureMapThemeSnapshot(object themeObj)
        {
            return new MapThemeBalanceSnapshot
            {
                ThemeObj = themeObj,
                NumDoomVillages = _propMapThemeNumDoomVillages != null ? (DXRange<int>)_propMapThemeNumDoomVillages.GetValue(themeObj) : default(DXRange<int>),
                DoomVillagesSize = (DXRange<int>)_propMapThemeDoomVillagesSize.GetValue(themeObj),
                NumTreasures = (DXRange<int>)_propMapThemeNumTreasures.GetValue(themeObj),
                NumSuppyFood = (DXRange<int>)_propMapThemeNumSuppyFood.GetValue(themeObj),
                NumSuppyEnergy = (DXRange<int>)_propMapThemeNumSuppyEnergy.GetValue(themeObj),
                NumInfectedGiants = (int)_propMapThemeNumInfectedGiants.GetValue(themeObj),
                NumInfectedMutants = (int)_propMapThemeNumInfectedMutants.GetValue(themeObj),
                InfectedFactor = (double)_propMapThemeInfectedFactor.GetValue(themeObj)
            };
        }

        public static void ApplyMapThemeValues(
            object themeObj,
            DXRange<int> doomVillagesSize,
            DXRange<int> numTreasures,
            DXRange<int> numSuppyFood,
            DXRange<int> numSuppyEnergy,
            int numInfectedGiants,
            int numInfectedMutants,
            double infectedFactor)
        {
            if (themeObj == null) return;
            _propMapThemeDoomVillagesSize.SetValue(themeObj, doomVillagesSize);
            _propMapThemeNumTreasures.SetValue(themeObj, numTreasures);
            _propMapThemeNumSuppyFood.SetValue(themeObj, numSuppyFood);
            _propMapThemeNumSuppyEnergy.SetValue(themeObj, numSuppyEnergy);
            _propMapThemeNumInfectedGiants.SetValue(themeObj, numInfectedGiants);
            _propMapThemeNumInfectedMutants.SetValue(themeObj, numInfectedMutants);
            _propMapThemeInfectedFactor.SetValue(themeObj, infectedFactor);
        }

        public static void RestoreMapThemeSnapshot(MapThemeBalanceSnapshot snap)
        {
            if (snap.ThemeObj != null && _propMapThemeNumDoomVillages != null)
                _propMapThemeNumDoomVillages.SetValue(snap.ThemeObj, snap.NumDoomVillages);
            ApplyMapThemeValues(
                snap.ThemeObj,
                snap.DoomVillagesSize,
                snap.NumTreasures,
                snap.NumSuppyFood,
                snap.NumSuppyEnergy,
                snap.NumInfectedGiants,
                snap.NumInfectedMutants,
                snap.InfectedFactor);
        }

        public static bool GetMapThemeZombieProfile(
            object randomParams,
            out double infectedFactor,
            out double infectedDispersion,
            out int minWeak,
            out int minMed,
            out int minStrong,
            out int minPowerful)
        {
            infectedFactor = 0.45;
            infectedDispersion = 0.04;
            minWeak = 28;
            minMed = 44;
            minStrong = 62;
            minPowerful = 75;
            try
            {
                if (randomParams == null || _propRandomParamsThemeType == null) return false;
                object themeKey = _propRandomParamsThemeType.GetValue(randomParams);
                IDictionary themes = GetMapThemesDictionary();
                if (themeKey == null || themes == null || !themes.Contains(themeKey)) return false;
                object themeObj = themes[themeKey];
                if (themeObj == null) return false;

                if (_propMapThemeInfectedFactor != null)
                    infectedFactor = (double)_propMapThemeInfectedFactor.GetValue(themeObj);
                if (_propMapThemeInfectedDispersion != null)
                    infectedDispersion = Convert.ToDouble(_propMapThemeInfectedDispersion.GetValue(themeObj));
                if (_propMapThemeMinDistWeak != null)
                    minWeak = (int)_propMapThemeMinDistWeak.GetValue(themeObj);
                if (_propMapThemeMinDistMed != null)
                    minMed = (int)_propMapThemeMinDistMed.GetValue(themeObj);
                if (_propMapThemeMinDistStrong != null)
                    minStrong = (int)_propMapThemeMinDistStrong.GetValue(themeObj);
                if (_propMapThemeMinDistPowerful != null)
                    minPowerful = (int)_propMapThemeMinDistPowerful.GetValue(themeObj);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool TryGetGeneratedLevelContext(
            DXLevel level,
            out object mapDrawer,
            out List<DXEntity> extraEntities,
            out DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            out DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
            out int gridNCells,
            out IList levelEvents)
        {
            mapDrawer = null;
            extraEntities = null;
            layerTerrain = null;
            layerObjects = null;
            gridNCells = 0;
            levelEvents = null;

            object ext = level?.Extension;
            if (ext == null || (_typeZXLevelExtension != null && !_typeZXLevelExtension.IsInstanceOfType(ext)))
                return false;

            mapDrawer = _propLevelExtMapDrawer?.GetValue(ext);
            levelEvents = _propLevelExtLevelEvents?.GetValue(ext) as IList;
            if (mapDrawer == null) return false;

            extraEntities = _propMapDrawerExtraEntities?.GetValue(mapDrawer) as List<DXEntity>;
            layerTerrain = _propMapDrawerLayerTerrain?.GetValue(mapDrawer) as DXGridLayerEnum<ZXMapLayerTerrainType>;
            layerObjects = _propMapDrawerLayerObjects?.GetValue(mapDrawer) as DXGridLayerEnum<ZXMapLayerObjectType>;
            gridNCells = _propMapDrawerNCells != null ? (int)_propMapDrawerNCells.GetValue(mapDrawer) : level.NCells;
            return extraEntities != null;
        }

        public static void ScaleLevelEventPopulation(object levelEvent, float factor, int maxPower)
        {
            if (levelEvent == null || _methodLevelEventScalePop == null) return;
            _methodLevelEventScalePop.Invoke(levelEvent, new object[] { factor, maxPower });
        }

        public static void GetLevelEventTiming(object levelEvent, out int startTimeH, out int gameTimeH, out bool isFinalSwarm)
        {
            startTimeH = _propLevelEventStartTimeH != null ? (int)_propLevelEventStartTimeH.GetValue(levelEvent) : 0;
            gameTimeH = _propLevelEventGameTimeH != null ? (int)_propLevelEventGameTimeH.GetValue(levelEvent) : 0;
            isFinalSwarm = _propLevelEventFinalSwarm != null && (bool)_propLevelEventFinalSwarm.GetValue(levelEvent);
        }

        public static DXEntityTemplate GetEntityTemplateByType(Type entityType)
        {
            if (entityType == null || _methodGetTemplateFromEntityType == null) return null;
            DXGame zxGame = ZXGameInstance;
            if (zxGame == null) return null;
            return _methodGetTemplateFromEntityType.Invoke(zxGame, new object[] { entityType }) as DXEntityTemplate;
        }

        public static bool AddLevelStateCommandCenterExtras(int addWorkers, int addFood, int addEnergy = 0)
        {
            object ls = CurrentLevelState;
            if (ls == null || _propLevelStateExtraWorkers == null || _propLevelStateExtraFood == null) return false;

            if (addWorkers != 0)
            {
                int curW = (int)_propLevelStateExtraWorkers.GetValue(ls);
                _propLevelStateExtraWorkers.SetValue(ls, curW + addWorkers);
            }
            if (addFood != 0)
            {
                int curF = (int)_propLevelStateExtraFood.GetValue(ls);
                _propLevelStateExtraFood.SetValue(ls, curF + addFood);
            }
            if (addEnergy != 0 && _pLsExtraEnergy != null)
            {
                int curE = (int)_pLsExtraEnergy.GetValue(ls);
                _pLsExtraEnergy.SetValue(ls, curE + addEnergy);
            }
            return true;
        }

        public static void RecalcLevelStateResources()
        {
            object ls = CurrentLevelState;
            if (ls == null || _methodLevelStateRecalcResources == null) return;
            try { _methodLevelStateRecalcResources.Invoke(ls, null); } catch { }
        }

        public static void GetLevelStateCommandCenterExtras(out int extraWorkers, out int extraFood)
        {
            extraWorkers = 0;
            extraFood = 0;
            object ls = CurrentLevelState;
            if (ls == null) return;
            if (_propLevelStateExtraWorkers != null) extraWorkers = (int)_propLevelStateExtraWorkers.GetValue(ls);
            if (_propLevelStateExtraFood != null) extraFood = (int)_propLevelStateExtraFood.GetValue(ls);
        }

        public static bool CaptureMapPanorama(string outputPath, int resolution = 2048, bool revealFog = true)
        {
            var lvlSys = LevelSystemInstance;
            if (lvlSys == null || _methodLevelSysCapturePanorama == null || DXLevel.Current == null)
                return false;

            FieldInfo progressWinField = null;
            object prevProgressWin = null;
            object tempProgressWin = null;
            bool capturedPrevFogState = false;
            bool prevShowFullMap = false;
            bool prevFogEnabled = true;
            bool prevShadowEnabled = true;
            int[] prevVisibleCells = null;
            int[] prevVisibleBackBuf = null;
            int[] prevExploredCells = null;
            var dxScene = DXScene.Current;
            var prevGlobalLight = dxScene != null ? dxScene.GlobalLightColor : default;
            List<(DXObject So, bool Visible, float Opacity)> savedEntityVis = null;
            try
            {
                string dir = System.IO.Path.GetDirectoryName(outputPath);
                if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);

                ClearLoadingFadeOverlay();
                ClearWaitCursor();

                // Cancel the 6-second New Game intro blur/cinematic so Paused frames are crisp.
                AccessTools.Field(TypeZXSystemGameLevel, ObfuscatedSymbols.Field_LevelSys_IntroCinematic)?.SetValue(null, false);
                AccessTools.Field(TypeZXSystemGameLevel, ObfuscatedSymbols.Field_LevelSys_ScreenAnim)?.SetValue(null, null);
                var rootObj = DXScene.Current?.RootObject;
                if (rootObj != null)
                {
                    rootObj.Blur = 0f;
                    if (rootObj.State != null) rootObj.State.Blur = 0f;
                }

                if (revealFog)
                {
                    object mlPrev = GetMapLayersInstance();
                    prevShowFullMap = GetLevelStateShowFullMap();
                    prevFogEnabled = GetInstanceBool(mlPrev, "FogEnabled", fallback: true);
                    prevShadowEnabled = GetInstanceBool(mlPrev, "ShadowEnabled", fallback: true);
                    prevVisibleCells = CloneMapLayerIntArray(mlPrev, ObfuscatedSymbols.Field_MapLayers_VisibleCells);
                    prevVisibleBackBuf = CloneMapLayerIntArray(mlPrev, ObfuscatedSymbols.Field_MapLayers_VisibleBackBuf);
                    prevExploredCells = CloneMapLayerIntArray(mlPrev, ObfuscatedSymbols.Field_MapLayers_ExploredCells);
                    var game = DXGame.Current;
                    if (game?.Entities != null)
                    {
                        savedEntityVis = new List<(DXObject, bool, float)>(1024);
                        foreach (var e in game.Entities)
                        {
                            var so = e?.SceneObject;
                            if (so == null) continue;
                            savedEntityVis.Add((so, so.Visible, so.Opacity));
                        }
                    }
                    capturedPrevFogState = true;

                    RevealAll(true);
                    object ml = GetMapLayersInstance();
                    if (ml != null)
                    {
                        SetInstanceBool(ml, "ShadowEnabled", false);
                        AccessTools.Method(ml.GetType(), "OnFinishUpdate")?.Invoke(ml, null);
                    }
                    if (DXScene.Current != null && DXLevel.Current != null)
                    {
                        DXScene.Current.GlobalLightColor = DXLevel.Current.GlobalLightColor;
                    }
                }

                var helperType = GameAssembly?.GetType(ObfuscatedSymbols.Type_ProgressWindowHelper);
                progressWinField = helperType != null
                    ? AccessTools.Field(helperType, ObfuscatedSymbols.Field_ProgressWindow_Current)
                    : null;
                if (progressWinField != null)
                {
                    prevProgressWin = progressWinField.GetValue(null);
                    if (prevProgressWin == null)
                    {
                        var winType = GameAssembly?.GetType("ZX.GUI.ZXWindow");
                        var ctors = winType?.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        if (ctors != null && ctors.Length > 0)
                        {
                            var ctor = ctors[0];
                            var ps = ctor.GetParameters();
                            var cArgs = new object[ps.Length];
                            for (int i = 0; i < ps.Length; i++)
                            {
                                var pt = ps[i].ParameterType;
                                if (pt == typeof(string)) cArgs[i] = "";
                                else if (pt.IsEnum) cArgs[i] = Enum.ToObject(pt, 0);
                                else if (ps[i].HasDefaultValue) cArgs[i] = ps[i].DefaultValue;
                                else if (pt.IsValueType) cArgs[i] = Activator.CreateInstance(pt);
                            }
                            tempProgressWin = ctor.Invoke(cArgs);
                            if (tempProgressWin is DXObject dxObj) dxObj.Visible = false;
                            progressWinField.SetValue(null, tempProgressWin);
                        }
                    }
                }

                _methodLevelSysCapturePanorama.Invoke(lvlSys, new object[] { outputPath, resolution });
                return System.IO.File.Exists(outputPath) || System.IO.File.Exists(System.IO.Path.ChangeExtension(outputPath, ".png"));
            }
            catch (Exception ex)
            {
                ModLogger.Error($"[GameBridge] CaptureMapPanorama({outputPath}) failed", ex);
                return false;
            }
            finally
            {
                if (capturedPrevFogState)
                {
                    try
                    {
                        if (savedEntityVis != null)
                        {
                            for (int i = 0; i < savedEntityVis.Count; i++)
                            {
                                var item = savedEntityVis[i];
                                if (item.So == null) continue;
                                item.So.Visible = item.Visible;
                                item.So.Opacity = item.Opacity;
                            }
                        }
                        SetShowFullMap(prevShowFullMap);
                        SetFogEnabled(prevFogEnabled);
                        SetShadowEnabled(prevShadowEnabled);
                        object mlRestore = GetMapLayersInstance();
                        if (mlRestore != null)
                        {
                            RestoreMapLayerIntArray(mlRestore, ObfuscatedSymbols.Field_MapLayers_VisibleCells, prevVisibleCells);
                            RestoreMapLayerIntArray(mlRestore, ObfuscatedSymbols.Field_MapLayers_VisibleBackBuf, prevVisibleBackBuf);
                            RestoreMapLayerIntArray(mlRestore, ObfuscatedSymbols.Field_MapLayers_ExploredCells, prevExploredCells);
                            SetInstanceBool(mlRestore, "LayerFogUpdated", true);
                            SetInstanceBool(mlRestore, "LayerShadowUpdated", true);
                            AccessTools.Method(mlRestore.GetType(), "OnFinishUpdate")?.Invoke(mlRestore, null);
                        }
                        if (dxScene != null)
                            dxScene.GlobalLightColor = prevGlobalLight;
                    }
                    catch { }
                }
                if (progressWinField != null && tempProgressWin != null)
                {
                    try { progressWinField.SetValue(null, prevProgressWin); } catch { }
                    try { (tempProgressWin as IDisposable)?.Dispose(); } catch { }
                }
            }
        }

        public static volatile bool SurvivalGenInProgress;
        public static volatile bool SurvivalGenLastOk;
        public static volatile string SurvivalGenLastError;

        public static bool StartSurvivalAsync(
            int seed,
            string themeName,
            float factorZombiePop = 1f,
            float factorDuration = 1f,
            Sync.CoopBalancePreset? overridePreset = null,
            int? overridePlayerCount = null,
            bool? overrideMultiFaction = null,
            Sync.MultiFactionSpawnMode? overrideSpawnMode = null)
        {
            if (SurvivalGenInProgress)
            {
                ModLogger.Warn("[GameBridge] StartSurvivalAsync: generation already in progress.");
                return false;
            }

            try
            {
                if (TypeZXGame == null || TypeZXSystemGameLevel == null || _typeZXGameState == null ||
                    _typeZXRandomLevelParams == null || _methodMapGeneratorGenerate == null || _mInitLevel == null)
                {
                    SurvivalGenLastError = "missing required bindings";
                    ModLogger.Warn("[GameBridge] StartSurvivalAsync: missing required bindings.");
                    return false;
                }

                SurvivalGenInProgress = true;
                SurvivalGenLastOk = false;
                SurvivalGenLastError = null;

                if (DXModalScreen.IsInModal && DXModalScreen.CurrentModalObject != null)
                {
                    DXModalScreen.RemoveModal(DXModalScreen.CurrentModalObject);
                }
                PrepareForProgrammaticLoad();

                if (Sync.CoopSessionManager.IsSessionActive && Sync.CoopSessionManager.Transport != null && Sync.CoopSessionManager.Transport.IsHost)
                {
                    bool wantModSurvival = (overrideMultiFaction ?? Sync.CoopSessionManager.IsMultiFactionActive)
                        || (overridePlayerCount ?? Sync.CoopSessionManager.GetEffectivePeers().Count) >= 2;
                    Sync.CoopSessionManager.SetHostLaunchIntent(wantModSurvival
                        ? Sync.HostLaunchKind.NewSurvival
                        : Sync.HostLaunchKind.None);
                }

                var game = ZXGameInstance;
                var asyncTransitionMethod = AccessTools.Method(
                    TypeZXGame,
                    ObfuscatedSymbols.Method_ZXGame_AsyncTransition,
                    new[] { typeof(int), typeof(Action), typeof(Action), typeof(List<string>), typeof(bool) });
                if (asyncTransitionMethod == null)
                {
                    SurvivalGenLastError = "missing ZXGame.AsyncTransition method";
                    SurvivalGenInProgress = false;
                    return false;
                }

                if (!Enum.TryParse<ZXMapThemeType>(themeName ?? "BR", true, out var themeType))
                    themeType = ZXMapThemeType.BR;

                var resetMethod = AccessTools.Method(TypeZXGame, ObfuscatedSymbols.Method_ZXGame_ResetWorldState, Type.EmptyTypes);
                var lsType = LevelStateType ?? GameAssembly.GetType("ZX.ZXLevelState");

                MethodInfo loadGeneric = null;
                foreach (var m in typeof(DXSystem).GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (m.Name == "Load" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1)
                    {
                        loadGeneric = m.MakeGenericMethod(TypeZXSystemGameLevel);
                        break;
                    }
                }

                object newSys = null;
                DXLevel generated = null;
                string workerErr = null;

                Action workerAction = () =>
                {
                    try
                    {
                        ModLogger.Info($"[GameBridge] StartSurvivalAsync worker begin: theme={themeType}, seed={seed}, preset={overridePreset}, players={overridePlayerCount}");
                        resetMethod?.Invoke(game, null);

                        object gameState = Activator.CreateInstance(_typeZXGameState, $"Panorama_{themeType}_{seed}");
                        AccessTools.Property(_typeZXGameState, "GameMode")?.SetValue(gameState, ZXGameModeType.Survival);
                        AccessTools.Property(_typeZXGameState, "ChallengeType")?.SetValue(gameState, ZXGameChallengeType.Default);

                        object randParams = Activator.CreateInstance(_typeZXRandomLevelParams);
                        AccessTools.Property(_typeZXRandomLevelParams, "Seed")?.SetValue(randParams, seed);
                        AccessTools.Property(_typeZXRandomLevelParams, "NCells")?.SetValue(randParams, 256);
                        AccessTools.Property(_typeZXRandomLevelParams, "ThemeType")?.SetValue(randParams, themeType);
                        AccessTools.Property(_typeZXRandomLevelParams, "FactorZombiePopulation")?.SetValue(randParams, factorZombiePop);
                        AccessTools.Property(_typeZXRandomLevelParams, "FactorGameDuration")?.SetValue(randParams, factorDuration);
                        AccessTools.Property(_typeZXRandomLevelParams, "Name")?.SetValue(randParams, $"Panorama_{themeType}_{seed}");
                        AccessTools.Property(_typeZXGameState, "SurvivalModeParams")?.SetValue(gameState, randParams);

                        AccessTools.Method(_typeZXGameState, ObfuscatedSymbols.Method_ZXGameState_SetCurrent, new[] { _typeZXGameState })
                            ?.Invoke(null, new[] { gameState });

                        object levelState = Activator.CreateInstance(lsType);
                        AccessTools.Method(lsType, ObfuscatedSymbols.Method_ZXLevelState_SetCurrent, new[] { lsType })
                            ?.Invoke(null, new[] { levelState });
                        AccessTools.Method(lsType, ObfuscatedSymbols.Method_ZXLevelState_PreInit, Type.EmptyTypes)
                            ?.Invoke(levelState, null);

                        newSys = loadGeneric?.Invoke(null, new object[] { false });
                        AccessTools.Property(TypeZXGame, "CurrentGameSystem")?.SetValue(game, newSys);

                        Sync.CoopBalanceManager.TestOverridePreset = overridePreset;
                        Sync.CoopBalanceManager.TestOverridePlayerCount = overridePlayerCount;
                        Sync.CoopBalanceManager.TestOverrideMultiFaction = overrideMultiFaction;
                        Sync.CoopBalanceManager.TestOverrideSpawnMode = overrideSpawnMode;
                        if (overrideMultiFaction != true)
                        {
                            Sync.FactionOwnershipTracker.SetGeneratedMapMetadata(
                                Sync.MultiFactionSpawnMode.Separated,
                                Sync.MutationTendency.Balanced,
                                seed);
                        }

                        ModLogger.Info("[GameBridge] StartSurvivalAsync worker calling MapGenerator.Generate...");
                        generated = _methodMapGeneratorGenerate.Invoke(null, new[] { randParams }) as DXLevel;
                        if (generated == null)
                        {
                            workerErr = "MapGenerator returned null";
                        }
                        else
                        {
                            ModLogger.Info($"[GameBridge] StartSurvivalAsync worker generated NCells={generated.NCells}, calling InitLevel...");
                            _mInitLevel.Invoke(newSys, new object[] { generated });
                            ModLogger.Info("[GameBridge] StartSurvivalAsync worker InitLevel completed.");
                        }
                    }
                    catch (Exception ex)
                    {
                        workerErr = ex.InnerException?.Message ?? ex.Message;
                        ModLogger.Error("[GameBridge] StartSurvivalAsync worker failed", ex);
                    }
                    finally
                    {
                        Sync.CoopBalanceManager.TestOverridePreset = null;
                        Sync.CoopBalanceManager.TestOverridePlayerCount = null;
                        Sync.CoopBalanceManager.TestOverrideMultiFaction = null;
                        Sync.CoopBalanceManager.TestOverrideSpawnMode = null;
                    }
                };

                Action finishAction = () =>
                {
                    try
                    {
                        ModLogger.Info($"[GameBridge] StartSurvivalAsync finishAction: err={workerErr ?? "none"}, hasLevel={generated != null}");
                        if (workerErr == null && generated != null && newSys != null)
                        {
                            _methodLevelSysEnterGameView?.Invoke(newSys, Type.EmptyTypes);
                            ClearLoadingFadeOverlay();
                            ClearWaitCursor();
                            if (game != null) game.Paused = true;
                            SurvivalGenLastOk = DXLevel.Current != null && CurrentLevelState != null;
                            if (!SurvivalGenLastOk)
                            {
                                SurvivalGenLastError = "DXLevel or LevelState null after EnterGameView";
                            }
                            else if (overrideMultiFaction == true && !Sync.CoopSessionManager.IsSessionActive)
                            {
                                int pCount = Math.Max(2, Math.Min(3, overridePlayerCount ?? 2));
                                var effPreset = overridePreset ?? Sync.CoopBalancePreset.Balanced;
                                Sync.CoopSessionManager.ApplySyncedMultiFactionSettings(
                                    Sync.CoopGameMode.MultiFaction,
                                    Sync.CoopSessionManager.DefeatRule);
                                Sync.CoopSessionManager.ApplySyncedBalancePreset(effPreset);
                                Sync.FactionOwnershipTracker.MarkPendingModCreatedGeneration(
                                    Sync.CoopGameMode.MultiFaction,
                                    effPreset);
                                Sync.FactionOwnershipTracker.ConsumePendingModCreatedGeneration(out _, out _);
                                Sync.FactionOwnershipTracker.AssignInitialOwnershipFromLevel(pCount);
                                Sync.FactionOwnershipTracker.SaveToLevelScriptVariables();
                                Patches.MultiWaveSwarmContext.Reset();
                                Sync.CoopTechManager.RefreshSceneStateAfterLoad();
                            }
                            else if (!Sync.CoopSessionManager.IsSessionActive)
                            {
                                var effPreset = overridePreset ?? Sync.CoopBalancePreset.Vanilla;
                                bool isModArchon = (overridePlayerCount ?? 1) >= 2;
                                Sync.CoopSessionManager.ApplySyncedMultiFactionSettings(
                                    Sync.CoopGameMode.Archon,
                                    Sync.CoopSessionManager.DefeatRule);
                                Sync.CoopSessionManager.ApplySyncedBalancePreset(effPreset);
                                Sync.FactionOwnershipTracker.Reset(preservePendingGeneration: isModArchon);
                                if (isModArchon)
                                {
                                    Sync.FactionOwnershipTracker.ConsumePendingModCreatedGeneration(out _, out _);
                                    Sync.FactionOwnershipTracker.SaveOriginMetaToLevelScriptVariables();
                                }
                                // FactionOwnershipTracker.Reset() calls CoopTechManager.Reset(), which clears
                                // _realEnergyGrid AFTER EnterGameView/InitEnergyConnectivity already ran.
                                // Re-snapshot immediately so the first EnergyWoodTower delta never sees a null mirror.
                                Sync.CoopTechManager.RefreshSceneStateAfterLoad();
                            }
                        }
                        else
                        {
                            SurvivalGenLastOk = false;
                            SurvivalGenLastError = workerErr ?? "unknown worker failure";
                        }
                    }
                    catch (Exception ex2)
                    {
                        SurvivalGenLastOk = false;
                        SurvivalGenLastError = ex2.Message;
                        ModLogger.Error("[GameBridge] StartSurvivalAsync completion failed", ex2);
                    }
                    finally
                    {
                        SurvivalGenInProgress = false;
                    }
                };

                if (_propZXGameIsLoading == null)
                    _propZXGameIsLoading = AccessTools.Property(TypeZXGame, "IsLoading");

                asyncTransitionMethod.Invoke(game, new object[]
                {
                    20,
                    workerAction,
                    finishAction,
                    new List<string> { "Generating panorama comparison map..." },
                    true
                });

                return true;
            }
            catch (Exception ex)
            {
                SurvivalGenLastOk = false;
                SurvivalGenLastError = ex.Message;
                SurvivalGenInProgress = false;
                ModLogger.Error("[GameBridge] StartSurvivalAsync failed", ex);
                return false;
            }
        }

        public static bool StartCustomLevelAsync(
            string filePath,
            int seed = 12345,
            string themeName = "BR")
        {
            if (string.IsNullOrWhiteSpace(filePath) || !System.IO.File.Exists(filePath))
            {
                SurvivalGenLastError = "CustomLevel file not found";
                return false;
            }
            if (SurvivalGenInProgress)
            {
                ModLogger.Warn("[GameBridge] StartCustomLevelAsync: generation already in progress.");
                return false;
            }

            try
            {
                if (TypeZXGame == null || TypeZXSystemGameLevel == null || _typeZXGameState == null
                    || _typeZXRandomLevelParams == null || _methodMapGeneratorGenerate == null || _mInitLevel == null
                    || _methodZXFileInfoRead == null || _methodZXFileRead == null || TypeZXModFileCustomLevel == null)
                {
                    SurvivalGenLastError = "missing required CustomLevel bindings";
                    return false;
                }

                SurvivalGenInProgress = true;
                SurvivalGenLastOk = false;
                SurvivalGenLastError = null;

                if (DXModalScreen.IsInModal && DXModalScreen.CurrentModalObject != null)
                {
                    DXModalScreen.RemoveModal(DXModalScreen.CurrentModalObject);
                }
                PrepareForProgrammaticLoad();

                if (Sync.CoopSessionManager.IsSessionActive && Sync.CoopSessionManager.Transport != null && Sync.CoopSessionManager.Transport.IsHost)
                {
                    Sync.CoopSessionManager.SetHostLaunchIntent(Sync.HostLaunchKind.CustomMap);
                    Sync.CoopSessionManager.SetHostRoomPhase(Sync.LobbyRoomPhase.HostLoadingLevel, Loc.Wire("hint.host_loading_custom"));
                }

                var game = ZXGameInstance;
                var asyncTransitionMethod = AccessTools.Method(
                    TypeZXGame,
                    ObfuscatedSymbols.Method_ZXGame_AsyncTransition,
                    new[] { typeof(int), typeof(Action), typeof(Action), typeof(List<string>), typeof(bool) });
                if (asyncTransitionMethod == null)
                {
                    SurvivalGenLastError = "missing ZXGame.AsyncTransition method";
                    SurvivalGenInProgress = false;
                    return false;
                }

                if (!Enum.TryParse<ZXMapThemeType>(themeName ?? "BR", true, out var themeType))
                    themeType = ZXMapThemeType.BR;

                object fileInfo = _methodZXFileInfoRead.Invoke(null, new object[] { filePath });
                if (fileInfo != null)
                    AccessTools.Property(TypeZXFileInfo, "FileName")?.SetValue(fileInfo, filePath, null);
                object modFile = _methodZXFileRead.Invoke(null, new object[] { filePath });
                if (fileInfo == null || modFile == null || !TypeZXModFileCustomLevel.IsInstanceOfType(modFile))
                {
                    SurvivalGenLastError = "failed reading ZXModFileCustomLevel";
                    SurvivalGenInProgress = false;
                    return false;
                }

                Sync.CustomMapAnalyzer.AnalyzeLoadedCustomLevel(modFile);

                DXLevel loadedLevel = AccessTools.Property(TypeZXModFileCustomLevel, "Level")?.GetValue(modFile, null) as DXLevel;
                if (loadedLevel == null || loadedLevel.Extension == null)
                {
                    SurvivalGenLastError = "custom level has null Level/Extension";
                    SurvivalGenInProgress = false;
                    return false;
                }

                var resetMethod = AccessTools.Method(TypeZXGame, ObfuscatedSymbols.Method_ZXGame_ResetWorldState, Type.EmptyTypes);
                var lsType = LevelStateType ?? GameAssembly.GetType("ZX.ZXLevelState");
                MethodInfo loadGeneric = null;
                foreach (var m in typeof(DXSystem).GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (m.Name == "Load" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1)
                    {
                        loadGeneric = m.MakeGenericMethod(TypeZXSystemGameLevel);
                        break;
                    }
                }

                object newSys = null;
                DXLevel finalLevel = loadedLevel;
                string workerErr = null;
                string title = AccessTools.Property(TypeZXFileInfo, "Title")?.GetValue(fileInfo, null) as string ?? "CustomLevel";
                int infectedPop = 100;
                try { infectedPop = Convert.ToInt32(AccessTools.Property(TypeZXModFileCustomLevel, "InfectedPopulation")?.GetValue(modFile, null) ?? 100); } catch { }

                Action workerAction = () =>
                {
                    try
                    {
                        resetMethod?.Invoke(game, null);

                        object gameState = Activator.CreateInstance(_typeZXGameState, title);
                        AccessTools.Property(_typeZXGameState, "GameMode")?.SetValue(gameState, ZXGameModeType.CustomLevel);
                        AccessTools.Property(_typeZXGameState, "ChallengeType")?.SetValue(gameState, ZXGameChallengeType.Default);

                        object randParams = Activator.CreateInstance(_typeZXRandomLevelParams);
                        AccessTools.Property(_typeZXRandomLevelParams, "Seed")?.SetValue(randParams, seed);
                        AccessTools.Property(_typeZXRandomLevelParams, "NCells")?.SetValue(randParams, 256);
                        AccessTools.Property(_typeZXRandomLevelParams, "ThemeType")?.SetValue(randParams, themeType);
                        AccessTools.Property(_typeZXRandomLevelParams, "Name")?.SetValue(randParams, title);
                        AccessTools.Property(_typeZXGameState, "SurvivalModeParams")?.SetValue(gameState, randParams);

                        AccessTools.Method(_typeZXGameState, ObfuscatedSymbols.Method_ZXGameState_SetCurrent, new[] { _typeZXGameState })
                            ?.Invoke(null, new object[] { gameState });

                        object levelState = Activator.CreateInstance(lsType);
                        AccessTools.Property(lsType, "CustomLevelFileInfo")?.SetValue(levelState, fileInfo, null);
                        AccessTools.Method(lsType, ObfuscatedSymbols.Method_ZXLevelState_SetCurrent, new[] { lsType })
                            ?.Invoke(null, new object[] { levelState });
                        AccessTools.Method(lsType, ObfuscatedSymbols.Method_ZXLevelState_PreInit, Type.EmptyTypes)
                            ?.Invoke(levelState, null);

                        newSys = loadGeneric?.Invoke(null, new object[] { false });
                        AccessTools.Property(TypeZXGame, "CurrentGameSystem")?.SetValue(game, newSys);

                        object origExt = finalLevel.Extension;
                        bool forceRand = IsForceRandomGeneration(origExt);
                        if (forceRand)
                        {
                            AccessTools.Property(_typeZXRandomLevelParams, "FactorZombiePopulation")?.SetValue(randParams, infectedPop / 100f);
                            DXLevel genLevel = _methodMapGeneratorGenerate.Invoke(null, new[] { randParams }) as DXLevel;
                            if (genLevel == null)
                            {
                                workerErr = "MapGenerator returned null for CustomLevel";
                                return;
                            }
                            object origExtObj = origExt;
                            object genExt = genLevel.Extension;
                            object genDrawer = genExt != null ? _propLevelExtMapDrawer?.GetValue(genExt, null) : null;
                            genLevel.Extension = origExtObj as DXLevelExtension;
                            AccessTools.Property(_typeZXLevelExtension, "Level")?.SetValue(origExtObj, genLevel, null);
                            if (genDrawer != null)
                                _propLevelExtMapDrawer?.SetValue(origExtObj, genDrawer, null);
                            finalLevel = genLevel;
                        }
                        else
                        {
                            object drawer = _propLevelExtMapDrawer?.GetValue(origExt, null);
                            if (drawer != null)
                                AccessTools.Property(_typeZXMapDrawer, "ThemeType")?.SetValue(drawer, themeType, null);
                        }

                        _mInitLevel.Invoke(newSys, new object[] { finalLevel });
                    }
                    catch (Exception ex)
                    {
                        workerErr = ex.InnerException?.Message ?? ex.Message;
                        ModLogger.Error("[GameBridge] StartCustomLevelAsync worker failed", ex);
                    }
                };

                Action finishAction = () =>
                {
                    try
                    {
                        if (workerErr == null && finalLevel != null && newSys != null)
                        {
                            _methodLevelSysEnterGameView?.Invoke(newSys, Type.EmptyTypes);
                            ClearLoadingFadeOverlay();
                            ClearWaitCursor();
                            if (game != null) game.Paused = true;
                            SurvivalGenLastOk = DXLevel.Current != null && CurrentLevelState != null;
                            if (!SurvivalGenLastOk)
                                SurvivalGenLastError = "DXLevel or LevelState null after EnterGameView";
                        }
                        else
                        {
                            SurvivalGenLastOk = false;
                            SurvivalGenLastError = workerErr ?? "unknown worker failure";
                        }
                    }
                    catch (Exception ex2)
                    {
                        SurvivalGenLastOk = false;
                        SurvivalGenLastError = ex2.Message;
                        ModLogger.Error("[GameBridge] StartCustomLevelAsync completion failed", ex2);
                    }
                    finally
                    {
                        SurvivalGenInProgress = false;
                    }
                };

                asyncTransitionMethod.Invoke(game, new object[]
                {
                    20,
                    workerAction,
                    finishAction,
                    new List<string> { "Loading custom level..." },
                    true
                });

                return true;
            }
            catch (Exception ex)
            {
                SurvivalGenLastOk = false;
                SurvivalGenLastError = ex.Message;
                SurvivalGenInProgress = false;
                ModLogger.Error("[GameBridge] StartCustomLevelAsync failed", ex);
                return false;
            }
        }

        public static volatile bool CampaignStartInProgress;
        public static volatile bool CampaignStartLastOk;
        public static volatile string CampaignStartLastError;
        public static volatile string CampaignStartMissionId;
        public static volatile string CampaignStartMissionName;

        internal static bool TryGetLoadedCampaigns(
            out Assembly gameAsm,
            out IList campaigns,
            out Type typeCampaign,
            out Type typeCampaignState,
            out Type typeMission)
        {
            campaigns = null;
            typeCampaign = null;
            typeCampaignState = null;
            typeMission = null;
            gameAsm = GameAssembly;
            if (gameAsm == null)
            {
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (string.Equals(asm.GetName().Name, "TheyAreBillions", StringComparison.OrdinalIgnoreCase))
                    {
                        gameAsm = asm;
                        break;
                    }
                }
            }
            if (gameAsm == null)
                return false;

            typeCampaign = gameAsm.GetType("ZX.ZXCampaign");
            typeCampaignState = gameAsm.GetType("ZX.ZXCampaignState");
            typeMission = gameAsm.GetType("ZX.ZXMission");
            if (typeCampaign == null || typeCampaignState == null || typeMission == null)
                return false;

            // ZXCampaign declares one 0-arg static List<ZXCampaign> getter and one 0-arg void loader.
            Type expectedListType = typeof(List<>).MakeGenericType(typeCampaign);
            MethodInfo getCampaigns = AccessTools.DeclaredMethod(typeCampaign, ObfuscatedSymbols.Method_ZXCampaign_GetAll, Type.EmptyTypes);
            if (getCampaigns != null && (!getCampaigns.IsStatic || getCampaigns.ReturnType != expectedListType))
                getCampaigns = null;
            MethodInfo loadCampaigns = AccessTools.DeclaredMethod(typeCampaign, ObfuscatedSymbols.Method_ZXCampaign_LoadAll, Type.EmptyTypes);
            if (loadCampaigns != null && (!loadCampaigns.IsStatic || loadCampaigns.ReturnType != typeof(void)))
                loadCampaigns = null;
            if (getCampaigns == null || loadCampaigns == null)
            {
                foreach (MethodInfo m in typeCampaign.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly))
                {
                    if (m.IsSpecialName || m.GetParameters().Length != 0)
                        continue;
                    if (m.ReturnType == expectedListType && getCampaigns == null)
                        getCampaigns = m;
                    else if (m.ReturnType == typeof(void) && loadCampaigns == null)
                        loadCampaigns = m;
                }
            }

            campaigns = getCampaigns?.Invoke(null, null) as IList;
            if (campaigns == null || campaigns.Count == 0)
            {
                loadCampaigns?.Invoke(null, null);
                campaigns = getCampaigns?.Invoke(null, null) as IList;
            }
            return campaigns != null && campaigns.Count > 0;
        }

        private static bool TryFindCampaignMission(
            IList campaigns,
            Type typeCampaign,
            Type typeMission,
            string missionQuery,
            bool requireColonyWhenEmpty,
            out string campaignId,
            out object chosenMission,
            out string missionId,
            out string missionName,
            out string missionTypeName)
        {
            campaignId = null;
            chosenMission = null;
            missionId = null;
            missionName = null;
            missionTypeName = null;

            PropertyInfo propCampaignId = AccessTools.Property(typeCampaign, "ID");
            PropertyInfo propMissions = AccessTools.Property(typeCampaign, "Missions");
            PropertyInfo propMissionId = AccessTools.Property(typeMission, "ID");
            PropertyInfo propMissionName = AccessTools.Property(typeMission, "Name");
            PropertyInfo propMissionType = AccessTools.Property(typeMission, "MissionType");
            if (propCampaignId == null || propMissions == null || propMissionId == null || propMissionType == null)
                return false;

            string q = (missionQuery ?? string.Empty).Trim();
            int bestRank = int.MaxValue;

            foreach (object campaign in campaigns)
            {
                if (campaign == null) continue;
                string cid = propCampaignId.GetValue(campaign) as string;
                var missions = propMissions.GetValue(campaign) as IEnumerable;
                if (string.IsNullOrEmpty(cid) || missions == null) continue;

                foreach (object m in missions)
                {
                    if (m == null) continue;
                    string id = propMissionId.GetValue(m) as string ?? string.Empty;
                    string name = string.Empty;
                    try { name = propMissionName?.GetValue(m) as string ?? string.Empty; } catch { }
                    string mt = propMissionType.GetValue(m)?.ToString() ?? string.Empty;

                    int rank = int.MaxValue;
                    if (string.IsNullOrEmpty(q))
                    {
                        if (!requireColonyWhenEmpty || string.Equals(mt, "Colony", StringComparison.Ordinal))
                            rank = 1;
                    }
                    else if (string.Equals(id, q, StringComparison.OrdinalIgnoreCase))
                    {
                        rank = 0;
                    }
                    else if (!string.IsNullOrEmpty(name) && string.Equals(name, q, StringComparison.OrdinalIgnoreCase))
                    {
                        rank = 1;
                    }
                    else if (id.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        rank = 2;
                    }
                    else if (!string.IsNullOrEmpty(name) && name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        rank = 3;
                    }

                    if (rank < bestRank)
                    {
                        bestRank = rank;
                        campaignId = cid;
                        chosenMission = m;
                        missionId = id;
                        missionName = name;
                        missionTypeName = mt;
                        if (rank == 0)
                            return true;
                    }
                }
            }

            return chosenMission != null;
        }

        internal static bool TryAttachTestCampaignState(
            Assembly gameAsm,
            object gameState,
            Type typeCampaignState,
            string campaignId,
            string missionId,
            object missionObj,
            bool unlockAllResearch,
            string saveIdPrefix)
        {
            if (gameAsm == null || gameState == null || typeCampaignState == null ||
                string.IsNullOrEmpty(campaignId) || string.IsNullOrEmpty(missionId))
                return false;

            Type typeGameState = _typeZXGameState ?? gameAsm.GetType("ZX.ZXGameState");
            PropertyInfo propCampaignState = AccessTools.Property(typeGameState, "CampaignState");
            if (propCampaignState == null)
                return false;

            object campaignState = Activator.CreateInstance(typeCampaignState, nonPublic: true);
            if (campaignState == null)
                return false;

            string safeId = $"{saveIdPrefix}_{missionId}";
            AccessTools.Property(typeCampaignState, "ID")?.SetValue(campaignState, safeId);
            AccessTools.Property(typeCampaignState, "UserName")?.SetValue(campaignState, "CoopTest");
            // Set IDCampaign before IDCurrentMission because IDCurrentMission resolves ZXCampaign from IDCampaign.
            AccessTools.Property(typeCampaignState, "IDCampaign")?.SetValue(campaignState, campaignId);
            propCampaignState.SetValue(gameState, campaignState);
            AccessTools.Property(typeCampaignState, "IDCurrentMission")?.SetValue(campaignState, missionId);
            AccessTools.Property(typeCampaignState, "IDLastMissionPlayed")?.SetValue(campaignState, missionId);

            if (unlockAllResearch)
            {
                Type typeResearch = gameAsm.GetType("ZX.ZXResearch");
                var unlockedList = AccessTools.Property(typeCampaignState, "IDResearchUnlocked")?.GetValue(campaignState) as IList;
                if (typeResearch != null && unlockedList != null)
                {
                    Type dictType = typeof(Dictionary<,>).MakeGenericType(typeof(string), typeResearch);
                    foreach (FieldInfo f in typeResearch.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                    {
                        if (f.FieldType != dictType) continue;
                        if (f.GetValue(null) is IDictionary dict)
                        {
                            foreach (object key in dict.Keys)
                            {
                                if (key is string ks && !unlockedList.Contains(ks))
                                    unlockedList.Add(ks);
                            }
                        }
                        break;
                    }
                }
            }

            if (missionObj != null)
            {
                try
                {
                    object ms = AccessTools.Property(missionObj.GetType(), "CurrentState")?.GetValue(missionObj);
                    if (ms != null)
                        AccessTools.Property(ms.GetType(), "MissionInfoDisplayed")?.SetValue(ms, true);
                }
                catch { }
            }

            return true;
        }

        public static List<Dictionary<string, object>> ListCampaignMissions()
        {
            var result = new List<Dictionary<string, object>>();
            if (!TryGetLoadedCampaigns(out _, out IList campaigns, out Type typeCampaign, out _, out Type typeMission))
                return result;

            PropertyInfo propCampaignId = AccessTools.Property(typeCampaign, "ID");
            PropertyInfo propMissions = AccessTools.Property(typeCampaign, "Missions");
            PropertyInfo propMissionId = AccessTools.Property(typeMission, "ID");
            PropertyInfo propMissionName = AccessTools.Property(typeMission, "Name");
            PropertyInfo propMissionType = AccessTools.Property(typeMission, "MissionType");
            PropertyInfo propMissionMap = AccessTools.Property(typeMission, "Map");
            PropertyInfo propIsLast = AccessTools.Property(typeMission, "IsLastMission");
            if (propCampaignId == null || propMissions == null || propMissionId == null || propMissionType == null)
                return result;

            object cs = CurrentCampaignStateObject;
            bool hasCampaignState = cs != null;
            HashSet<string> playableIds = hasCampaignState ? BuildPlayableMissionIdSet(cs) : null;

            foreach (object campaign in campaigns)
            {
                if (campaign == null) continue;
                string cid = propCampaignId.GetValue(campaign) as string ?? string.Empty;
                var missions = propMissions.GetValue(campaign) as IEnumerable;
                if (missions == null) continue;

                foreach (object m in missions)
                {
                    if (m == null) continue;
                    string id = propMissionId.GetValue(m) as string ?? string.Empty;
                    string name = string.Empty;
                    try { name = propMissionName?.GetValue(m) as string ?? string.Empty; } catch { }
                    string mt = propMissionType.GetValue(m)?.ToString() ?? string.Empty;
                    bool hasMap = false;
                    try { hasMap = propMissionMap?.GetValue(m) != null; } catch { }
                    bool isLast = false;
                    try { isLast = propIsLast != null && (bool)propIsLast.GetValue(m); } catch { }

                    var entry = new Dictionary<string, object>
                    {
                        ["campaignId"] = cid,
                        ["id"] = id,
                        ["name"] = name,
                        ["missionType"] = mt,
                        ["colonistsFromTrain"] = string.Equals(mt, "Colony", StringComparison.Ordinal),
                        ["hasMap"] = hasMap,
                        ["isLastMission"] = isLast
                    };
                    PopulateCampaignMissionSummaryFields(m, playableIds, hasCampaignState, entry);
                    result.Add(entry);
                }
            }

            return result;
        }

        public static bool StartCampaignMissionAsync(string missionQuery, bool unlockAllResearch = false)
        {
            if (CampaignStartInProgress || SurvivalGenInProgress)
            {
                ModLogger.Warn("[GameBridge] StartCampaignMissionAsync: load already in progress.");
                return false;
            }

            try
            {
                if (TypeZXGame == null || TypeZXSystemGameLevel == null || _typeZXGameState == null || _mInitLevel == null)
                {
                    CampaignStartLastError = "missing required GameBridge bindings";
                    ModLogger.Warn("[GameBridge] StartCampaignMissionAsync: missing required bindings.");
                    return false;
                }

                if (!TryGetLoadedCampaigns(out Assembly gameAsm, out IList campaigns, out Type typeCampaign, out Type typeCampaignState, out Type typeMission))
                {
                    CampaignStartLastError = "campaign definitions not available";
                    return false;
                }

                if (!TryFindCampaignMission(
                    campaigns,
                    typeCampaign,
                    typeMission,
                    missionQuery,
                    requireColonyWhenEmpty: true,
                    out string campaignId,
                    out object chosenMission,
                    out string missionId,
                    out string missionName,
                    out string missionType))
                {
                    CampaignStartLastError = $"campaign mission not found for query '{missionQuery}'";
                    return false;
                }

                DXLevel missionMap = AccessTools.Property(typeMission, "Map")?.GetValue(chosenMission) as DXLevel;
                if (missionMap == null)
                {
                    CampaignStartLastError = $"mission '{missionId}' has null DXLevel Map";
                    return false;
                }

                CampaignStartInProgress = true;
                CampaignStartLastOk = false;
                CampaignStartLastError = null;
                CampaignStartMissionId = missionId;
                CampaignStartMissionName = missionName;

                if (DXModalScreen.IsInModal && DXModalScreen.CurrentModalObject != null)
                {
                    DXModalScreen.RemoveModal(DXModalScreen.CurrentModalObject);
                }
                PrepareForProgrammaticLoad();

                if (Sync.CoopSessionManager.IsSessionActive && Sync.CoopSessionManager.Transport != null && Sync.CoopSessionManager.Transport.IsHost)
                {
                    Sync.CoopSessionManager.SetHostLaunchIntent(Sync.HostLaunchKind.CustomMap);
                    Sync.CoopSessionManager.SetHostRoomPhase(Sync.LobbyRoomPhase.HostLoadingLevel, Loc.Wire("hint.host_loading_campaign"));
                }

                var game = ZXGameInstance;
                var asyncTransitionMethod = AccessTools.Method(
                    TypeZXGame,
                    ObfuscatedSymbols.Method_ZXGame_AsyncTransition,
                    new[] { typeof(int), typeof(Action), typeof(Action), typeof(List<string>), typeof(bool) });
                if (asyncTransitionMethod == null)
                {
                    CampaignStartLastError = "missing ZXGame.AsyncTransition method";
                    CampaignStartInProgress = false;
                    return false;
                }

                var resetMethod = AccessTools.Method(TypeZXGame, ObfuscatedSymbols.Method_ZXGame_ResetWorldState, Type.EmptyTypes);
                MethodInfo loadGeneric = null;
                foreach (var m in typeof(DXSystem).GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (m.Name == "Load" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1)
                    {
                        loadGeneric = m.MakeGenericMethod(TypeZXSystemGameLevel);
                        break;
                    }
                }

                object newSys = null;
                string workerErr = null;

                Action workerAction = () =>
                {
                    try
                    {
                        ModLogger.Info($"[GameBridge] StartCampaignMissionAsync worker begin: id={missionId}, name={missionName}, type={missionType}, unlockTech={unlockAllResearch}");
                        resetMethod?.Invoke(game, null);

                        object gameState = Activator.CreateInstance(_typeZXGameState, $"CoopCampaign_{missionId}");
                        AccessTools.Property(_typeZXGameState, "GameMode")?.SetValue(gameState, ZXGameModeType.Campaign);
                        AccessTools.Property(_typeZXGameState, "ChallengeType")?.SetValue(gameState, ZXGameChallengeType.Default);

                        AccessTools.Method(_typeZXGameState, ObfuscatedSymbols.Method_ZXGameState_SetCurrent, new[] { _typeZXGameState })
                            ?.Invoke(null, new object[] { gameState });

                        if (!TryAttachTestCampaignState(
                            gameAsm,
                            gameState,
                            typeCampaignState,
                            campaignId,
                            missionId,
                            chosenMission,
                            unlockAllResearch,
                            "CoopCampaign"))
                        {
                            workerErr = "TryAttachTestCampaignState failed";
                            return;
                        }

                        newSys = loadGeneric?.Invoke(null, new object[] { false });
                        AccessTools.Property(TypeZXGame, "CurrentGameSystem")?.SetValue(game, newSys);

                        _mInitLevel.Invoke(newSys, new object[] { missionMap });
                        ModLogger.Info($"[GameBridge] StartCampaignMissionAsync worker InitLevel completed for '{missionId}'.");
                    }
                    catch (Exception ex)
                    {
                        workerErr = ex.Message;
                        ModLogger.Error("[GameBridge] StartCampaignMissionAsync worker failed", ex);
                    }
                };

                Action finishAction = () =>
                {
                    try
                    {
                        ModLogger.Info($"[GameBridge] StartCampaignMissionAsync finishAction: err={workerErr ?? "none"}, mission={missionId}");
                        if (workerErr == null && newSys != null)
                        {
                            _methodLevelSysEnterGameView?.Invoke(newSys, Type.EmptyTypes);
                            ClearLoadingFadeOverlay();
                            ClearWaitCursor();
                            if (game != null) game.Paused = true;
                            CampaignStartLastOk = DXLevel.Current != null && CurrentLevelState != null;
                            if (!CampaignStartLastOk)
                            {
                                CampaignStartLastError = "DXLevel or LevelState null after EnterGameView";
                            }
                            else if (!Sync.CoopSessionManager.IsSessionActive)
                            {
                                Sync.CoopSessionManager.ApplySyncedMultiFactionSettings(
                                    Sync.CoopGameMode.Archon,
                                    Sync.CoopSessionManager.DefeatRule);
                                Sync.CoopSessionManager.ApplySyncedBalancePreset(Sync.CoopBalancePreset.Vanilla);
                                Sync.FactionOwnershipTracker.Reset(preservePendingGeneration: false);
                                // Re-snapshot deterministic energy grid cleared by FactionOwnershipTracker.Reset() after EnterGameView.
                                Sync.CoopTechManager.RefreshSceneStateAfterLoad();
                            }
                        }
                        else
                        {
                            CampaignStartLastOk = false;
                            CampaignStartLastError = workerErr ?? "unknown campaign worker failure";
                        }
                    }
                    catch (Exception ex2)
                    {
                        CampaignStartLastOk = false;
                        CampaignStartLastError = ex2.Message;
                        ModLogger.Error("[GameBridge] StartCampaignMissionAsync completion failed", ex2);
                    }
                    finally
                    {
                        CampaignStartInProgress = false;
                    }
                };

                asyncTransitionMethod.Invoke(game, new object[]
                {
                    8,
                    workerAction,
                    finishAction,
                    null,
                    true
                });

                return true;
            }
            catch (Exception ex)
            {
                CampaignStartLastOk = false;
                CampaignStartLastError = ex.Message;
                CampaignStartInProgress = false;
                ModLogger.Error("[GameBridge] StartCampaignMissionAsync failed", ex);
                return false;
            }
        }

        public static Dictionary<string, object> CollectCurrentMapMetrics()
        {
            var res = new Dictionary<string, object>();
            object survivalParams = GetGameStateProperty("SurvivalModeParams");
            int survivalNCells = survivalParams != null ? GetRandomParamsNCells(survivalParams) : (DXLevel.Current?.NCells ?? 0);
            res["survivalNCells"] = survivalNCells;
            res["gridNCells"] = DXLevel.Current?.NCells ?? 0;
            res["playableAreaWidth"] = DXLevel.Current?.PlayableArea.Width ?? 0f;
            res["theme"] = survivalParams != null ? AccessTools.Property(survivalParams.GetType(), "ThemeType")?.GetValue(survivalParams)?.ToString() : "";
            res["seed"] = survivalParams != null ? AccessTools.Property(survivalParams.GetType(), "Seed")?.GetValue(survivalParams) : 0;

            GetLevelStateCommandCenterExtras(out int ccW, out int ccF);
            res["ccExtraWorkers"] = ccW;
            res["ccExtraFood"] = ccF;

            int rangers = 0, soldiers = 0, zombies = 0, giants = 0, mutants = 0;
            int zombiesPlayable = 0, t3Playable = 0, zombiesOutside = 0, t3Outside = 0;
            int weakZombies = 0, mediumZombies = 0, strongZombies = 0;
            int chubbyZombies = 0, venomZombies = 0, harpyZombies = 0;
            int doomVillages = 0, oilSources = 0, pickables = 0, trees = 0, minerals = 0;
            var nestType = GameAssembly?.GetType("ZX.Components.CInfectionNest");
            var ccEntities = new List<DXEntity>();
            var oilCells = new List<Point>();
            var zombieCells = new List<Point>();
            var doomCells = new List<Point>();

            if (DXGame.Current?.Entities != null)
            {
                foreach (var e in DXGame.Current.Entities)
                {
                    if (e == null || e.Disposed) continue;
                    string tn = e.GetType().Name;
                    if (IsCommandCenter(e)) ccEntities.Add(e);
                    if (tn == "Ranger") rangers++;
                    else if (tn == "SoldierRegular") soldiers++;
                    else if (tn == "OilSource") { oilSources++; oilCells.Add(e.Cell); }
                    else if (tn.Contains("Giant") && _typeZombie != null && _typeZombie.IsInstanceOfType(e)) { giants++; zombies++; zombieCells.Add(e.Cell); }
                    else if (tn.Contains("Mutant") && _typeZombie != null && _typeZombie.IsInstanceOfType(e)) { mutants++; zombies++; zombieCells.Add(e.Cell); }
                    else if (_typeZombie != null && _typeZombie.IsInstanceOfType(e))
                    {
                        zombies++;
                        zombieCells.Add(e.Cell);
                        bool isInPlay = DXLevel.Current == null || DXLevel.Current.IsCellInPlayableArea(e.Cell);
                        bool isT3Mob = false;
                        if (tn.StartsWith("ZombieWeak", StringComparison.Ordinal)) weakZombies++;
                        else if (tn.StartsWith("ZombieMedium", StringComparison.Ordinal) || tn.StartsWith("ZombieWorker", StringComparison.Ordinal)) mediumZombies++;
                        else if (tn.StartsWith("ZombieDressed", StringComparison.Ordinal)) strongZombies++;
                        else if (tn.StartsWith("ZombieStrong", StringComparison.Ordinal)) { chubbyZombies++; isT3Mob = true; }
                        else if (tn == "ZombieVenom") { venomZombies++; isT3Mob = true; }
                        else if (tn == "ZombieHarpy") { harpyZombies++; isT3Mob = true; }
                        if (isInPlay) { zombiesPlayable++; if (isT3Mob) t3Playable++; }
                        else { zombiesOutside++; if (isT3Mob) t3Outside++; }
                    }
                    else if (tn.Contains("Pickable") || tn.Contains("Item") || tn.Contains("Gold") && !tn.Contains("Mineral")) pickables++;
                    else if (tn.Contains("Forest") || tn.Contains("Tree")) trees++;
                    else if (tn.Contains("Mineral")) minerals++;

                    if (nestType != null && e.Components != null && e.Components.Exists(c => c != null && nestType.IsInstanceOfType(c)))
                    {
                        doomVillages++;
                        doomCells.Add(e.Cell);
                    }
                }
            }

            // Also count static map-layer mineral/forest cells from MapDrawer
            int terrainTrees = 0, terrainGold = 0, terrainStone = 0, terrainIron = 0;
            var ccDetails = new List<Dictionary<string, object>>();
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain = null;
            DXGridLayerEnum<ZXMapLayerObjectType> layerObj = null;
            int gN = 0;
            if (DXLevel.Current != null && TryGetGeneratedLevelContext(DXLevel.Current, out _, out _, out layerTerrain, out layerObj, out gN, out _))
            {
                if (layerObj != null && gN > 0)
                {
                    for (int x = 0; x < gN; x++)
                    {
                        for (int y = 0; y < gN; y++)
                        {
                            var o = layerObj[x, y];
                            if (o == ZXMapLayerObjectType.Tree) terrainTrees++;
                            else if (o == ZXMapLayerObjectType.MineralGold) terrainGold++;
                            else if (o == ZXMapLayerObjectType.MineralStone) terrainStone++;
                            else if (o == ZXMapLayerObjectType.MineralIron) terrainIron++;
                        }
                    }
                }
            }

            for (int ci = 0; ci < ccEntities.Count; ci++)
            {
                var cc = ccEntities[ci];
                int cx = cc.CellX, cy = cc.CellY;
                double minOtherDist = ccEntities.Count > 1 ? double.MaxValue : 0.0;
                for (int oi = 0; oi < ccEntities.Count; oi++)
                {
                    if (oi == ci) continue;
                    double dx = ccEntities[oi].CellX - cx;
                    double dy = ccEntities[oi].CellY - cy;
                    double d = Math.Sqrt(dx * dx + dy * dy);
                    if (d < minOtherDist) minOtherDist = d;
                }
                double distToFirst = ci == 0 ? 0.0 : Math.Sqrt((cx - ccEntities[0].CellX) * (double)(cx - ccEntities[0].CellX) + (cy - ccEntities[0].CellY) * (double)(cy - ccEntities[0].CellY));

                double minZombieDist = -1.0;
                for (int zi = 0; zi < zombieCells.Count; zi++)
                {
                    double dx = zombieCells[zi].X - cx;
                    double dy = zombieCells[zi].Y - cy;
                    double d = Math.Sqrt(dx * dx + dy * dy);
                    if (minZombieDist < 0.0 || d < minZombieDist) minZombieDist = d;
                }

                double minDoomDist = -1.0;
                for (int di = 0; di < doomCells.Count; di++)
                {
                    double dx = doomCells[di].X - cx;
                    double dy = doomCells[di].Y - cy;
                    double d = Math.Sqrt(dx * dx + dy * dy);
                    if (minDoomDist < 0.0 || d < minDoomDist) minDoomDist = d;
                }

                int oil48 = 0;
                for (int oi = 0; oi < oilCells.Count; oi++)
                {
                    long dx = oilCells[oi].X - cx;
                    long dy = oilCells[oi].Y - cy;
                    if (dx * dx + dy * dy <= 48L * 48L) oil48++;
                }

                int trees16 = 0, grass16 = 0, water16 = 0, stone24 = 0, iron48 = 0, gold30 = 0;
                double minMountainDist = 999.0;
                int minMountainCheb = 999;
                int landR14 = 0, walkOpen45 = 0, landReach45 = 0;
                if (layerObj != null && layerTerrain != null && gN > 0)
                {
                    int xMin = Math.Max(0, cx - 48), xMax = Math.Min(gN - 1, cx + 48);
                    int yMin = Math.Max(0, cy - 48), yMax = Math.Min(gN - 1, cy + 48);
                    for (int x = xMin; x <= xMax; x++)
                    {
                        int dx = x - cx;
                        for (int y = yMin; y <= yMax; y++)
                        {
                            int dy = y - cy;
                            int d2 = dx * dx + dy * dy;
                            if (d2 > 48 * 48) continue;
                            var o = layerObj[x, y];
                            var tr = layerTerrain[x, y];
                            if (o == ZXMapLayerObjectType.Mountain)
                            {
                                double dm = Math.Sqrt(d2);
                                if (dm < minMountainDist) minMountainDist = dm;
                                int cheb = Math.Max(Math.Abs(dx), Math.Abs(dy));
                                if (cheb < minMountainCheb) minMountainCheb = cheb;
                            }
                            if (d2 <= 16 * 16)
                            {
                                if (o == ZXMapLayerObjectType.Tree) trees16++;
                                if (tr == ZXMapLayerTerrainType.Grass) grass16++;
                                else if (tr == ZXMapLayerTerrainType.Water) water16++;
                            }
                            if (d2 <= 24 * 24 && o == ZXMapLayerObjectType.MineralStone) stone24++;
                            if (d2 <= 30 * 30 && o == ZXMapLayerObjectType.MineralGold) gold30++;
                            if (o == ZXMapLayerObjectType.MineralIron) iron48++;
                        }
                    }

                    Sync.MultiBaseMapGenerator.MeasureBaseFunnelDiagnostics(
                        cx, cy, layerTerrain, layerObj, DXLevel.Current?.PlayableArea ?? RectangleF.Empty, gN,
                        out landR14, out walkOpen45, out landReach45);
                }

                ccDetails.Add(new Dictionary<string, object>
                {
                    ["index"] = ci + 1,
                    ["x"] = cx,
                    ["y"] = cy,
                    ["normX"] = gN > 0 ? Math.Round((double)cx / gN, 4) : 0.0,
                    ["normY"] = gN > 0 ? Math.Round((double)cy / gN, 4) : 0.0,
                    ["distToCc1"] = Math.Round(distToFirst, 1),
                    ["minOtherCcDist"] = Math.Round(minOtherDist, 1),
                    ["trees16"] = trees16,
                    ["grass16"] = grass16,
                    ["water16"] = water16,
                    ["stone24"] = stone24,
                    ["iron48"] = iron48,
                    ["gold30"] = gold30,
                    ["oil48"] = oil48,
                    ["minMountainDist"] = minMountainDist < 900.0 ? Math.Round(minMountainDist, 1) : -1.0,
                    ["minMountainCheb"] = minMountainCheb < 900 ? minMountainCheb : -1,
                    ["landR14"] = landR14,
                    ["walkOpen45"] = walkOpen45,
                    ["landReach45"] = landReach45,
                    ["nearestZombieDist"] = minZombieDist >= 0.0 ? Math.Round(minZombieDist, 1) : -1.0,
                    ["nearestDoomDist"] = minDoomDist >= 0.0 ? Math.Round(minDoomDist, 1) : -1.0
                });
            }

            int levelEventsCount = GetLevelCollectionCount("LevelEvents");
            bool allCcsConnected = CheckAllCcsWalkableConnected(ccEntities, layerTerrain, layerObj, gN);
            double cc1CenterDist = 0.0;
            if (ccEntities.Count > 0 && gN > 0)
            {
                double dx = ccEntities[0].CellX - gN * 0.5;
                double dy = ccEntities[0].CellY - gN * 0.5;
                cc1CenterDist = Math.Round(Math.Sqrt(dx * dx + dy * dy), 1);
            }
            res["commandCenterCount"] = ccEntities.Count;
            res["commandCenters"] = ccDetails;
            res["rangers"] = rangers;
            res["soldiers"] = soldiers;
            res["zombiesTotal"] = zombies;
            res["zombiesPlayable"] = zombiesPlayable;
            res["t3Playable"] = t3Playable;
            res["zombiesOutsidePlayable"] = zombiesOutside;
            res["t3OutsidePlayable"] = t3Outside;
            res["weakZombies"] = weakZombies;
            res["mediumZombies"] = mediumZombies;
            res["strongZombies"] = strongZombies;
            res["chubbyZombies"] = chubbyZombies;
            res["venomZombies"] = venomZombies;
            res["harpyZombies"] = harpyZombies;
            res["giants"] = giants;
            res["mutants"] = mutants;
            res["doomVillages"] = doomVillages;
            res["oilSources"] = oilSources;
            res["pickables"] = pickables;
            res["terrainTreeCells"] = terrainTrees;
            res["terrainGoldCells"] = terrainGold;
            res["terrainStoneCells"] = terrainStone;
            res["terrainIronCells"] = terrainIron;
            res["levelEventsCount"] = levelEventsCount;
            res["spawnMode"] = Sync.FactionOwnershipTracker.ActiveSpawnMode.ToString();
            res["mutationTendency"] = Sync.FactionOwnershipTracker.ActiveMutationTendency.ToString();
            res["allCcsConnected"] = allCcsConnected;
            res["cc1DistFromCenter"] = cc1CenterDist;
            res["corridorsCarved"] = Sync.FactionOwnershipTracker.LastGenCorridorsCarved;
            res["closeDoomQuotaRolled"] = Sync.FactionOwnershipTracker.LastGenCloseDoomQuotaRolled;
            res["closeDoomExempted"] = Sync.FactionOwnershipTracker.LastGenCloseDoomExempted;
            res["exemptedDoomEdgeDist"] = Sync.FactionOwnershipTracker.LastGenExemptedDoomEdgeDist >= 0.0
                ? Math.Round(Sync.FactionOwnershipTracker.LastGenExemptedDoomEdgeDist, 1)
                : -1.0;
            res["rerollCount"] = Sync.FactionOwnershipTracker.LastGenRerollCount;
            return res;
        }

        private static bool CheckAllCcsWalkableConnected(
            List<DXEntity> ccs,
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObj,
            int gN)
        {
            if (ccs == null || ccs.Count <= 1 || layerTerrain == null || layerObj == null || gN <= 0)
                return true;

            var visited = new bool[gN, gN];
            var q = new Queue<Point>(4096);
            // Seed around CC1's 5x5 footprint
            for (int dx = -3; dx <= 3; dx++)
            {
                for (int dy = -3; dy <= 3; dy++)
                {
                    int sx = ccs[0].CellX + dx;
                    int sy = ccs[0].CellY + dy;
                    if (sx > 1 && sy > 1 && sx < gN - 1 && sy < gN - 1 && !visited[sx, sy])
                    {
                        var tr = layerTerrain[sx, sy];
                        var ob = layerObj[sx, sy];
                        if ((tr == ZXMapLayerTerrainType.Earth || tr == ZXMapLayerTerrainType.Grass) &&
                            (ob == ZXMapLayerObjectType.None || ob == ZXMapLayerObjectType.MineralGold ||
                             ob == ZXMapLayerObjectType.MineralStone || ob == ZXMapLayerObjectType.MineralIron))
                        {
                            visited[sx, sy] = true;
                            q.Enqueue(new Point(sx, sy));
                        }
                    }
                }
            }

            while (q.Count > 0)
            {
                Point p = q.Dequeue();
                for (int dir = 0; dir < 4; dir++)
                {
                    int nx = p.X + (dir == 0 ? 1 : (dir == 1 ? -1 : 0));
                    int ny = p.Y + (dir == 2 ? 1 : (dir == 3 ? -1 : 0));
                    if (nx <= 1 || ny <= 1 || nx >= gN - 1 || ny >= gN - 1 || visited[nx, ny]) continue;
                    var tr = layerTerrain[nx, ny];
                    var ob = layerObj[nx, ny];
                    if ((tr != ZXMapLayerTerrainType.Earth && tr != ZXMapLayerTerrainType.Grass) ||
                        ob == ZXMapLayerObjectType.Mountain || ob == ZXMapLayerObjectType.Tree)
                        continue;
                    visited[nx, ny] = true;
                    q.Enqueue(new Point(nx, ny));
                }
            }

            for (int i = 1; i < ccs.Count; i++)
            {
                bool reached = false;
                for (int dx = -3; dx <= 3 && !reached; dx++)
                {
                    for (int dy = -3; dy <= 3 && !reached; dy++)
                    {
                        int tx = ccs[i].CellX + dx;
                        int ty = ccs[i].CellY + dy;
                        if (tx > 0 && ty > 0 && tx < gN && ty < gN && visited[tx, ty])
                            reached = true;
                    }
                }
                if (!reached) return false;
            }
            return true;
        }

        /// <summary>
        /// Exports the currently loaded generated survival/multi-faction map into a GZip-compressed
        /// .tabmap.bin v1 binary snapshot for offline AI teammate topology & surrogate training.
        /// Read-only inspection; does not mutate any simulation state.
        /// </summary>
        public static Dictionary<string, object> ExportAiMapBinarySnapshot(string outputPath)
        {
            var res = new Dictionary<string, object>();
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                res["ok"] = false;
                res["error"] = "outputPath is required";
                return res;
            }

            DXLevel curLevel = DXLevel.Current;
            if (curLevel == null || !TryGetGeneratedLevelContext(curLevel, out _, out _, out var layerTerrain, out var layerObj, out int gN, out _)
                || layerTerrain == null || layerObj == null || gN <= 0)
            {
                res["ok"] = false;
                res["error"] = "no active generated level layers available";
                return res;
            }

            object survivalParams = GetGameStateProperty("SurvivalModeParams");
            int survivalNCells = survivalParams != null ? GetRandomParamsNCells(survivalParams) : curLevel.NCells;
            string themeStr = survivalParams != null
                ? (AccessTools.Property(survivalParams.GetType(), "ThemeType")?.GetValue(survivalParams)?.ToString() ?? "BR")
                : "BR";
            byte themeId = 1;
            if (Enum.TryParse<ZXMapThemeType>(themeStr, true, out var parsedTheme) && parsedTheme != ZXMapThemeType.None)
                themeId = (byte)parsedTheme;

            int seed = 0;
            float factorPop = 1.0f;
            float factorDuration = 1.0f;
            int daysToWin = 0;
            if (survivalParams != null)
            {
                Type spType = survivalParams.GetType();
                object rawSeed = AccessTools.Property(spType, "Seed")?.GetValue(survivalParams);
                if (rawSeed is int si) seed = si;
                object rawPop = AccessTools.Property(spType, "FactorZombiePopulation")?.GetValue(survivalParams);
                if (rawPop is float fp) factorPop = fp;
                else if (rawPop is double dp) factorPop = (float)dp;
                object rawDur = AccessTools.Property(spType, "FactorGameDuration")?.GetValue(survivalParams);
                if (rawDur is float fd) factorDuration = fd;
                else if (rawDur is double dd) factorDuration = (float)dd;
                object rawDays = AccessTools.Property(spType, "NDaysToWin")?.GetValue(survivalParams);
                if (rawDays != null)
                {
                    try { daysToWin = Convert.ToInt32(rawDays); } catch { }
                }
            }

            if (daysToWin <= 0)
                daysToWin = Math.Max(50, (int)Math.Round(100.0 * factorDuration));

            var ccs = new List<(ushort x, ushort y, byte slot)>();
            var oils = new List<(ushort x, ushort y)>();
            var dooms = new List<(ushort x, ushort y, byte tier, ushort maxUnits)>();
            var bosses = new List<(ushort x, ushort y, byte kind)>();
            var zombies = new List<(ushort x, ushort y, byte tier)>();

            Type nestType = GameAssembly?.GetType(ObfuscatedSymbols.Type_CInfectionNest);
            if (DXGame.Current?.Entities != null)
            {
                foreach (var e in DXGame.Current.Entities)
                {
                    if (e == null || e.Disposed) continue;
                    int ex = Math.Max(0, Math.Min(gN - 1, e.CellX));
                    int ey = Math.Max(0, Math.Min(gN - 1, e.CellY));
                    string tn = e.GetType().Name;

                    if (IsCommandCenter(e))
                    {
                        byte owner = Sync.FactionOwnershipTracker.GetOwner(e);
                        if (owner == 0) owner = (byte)(ccs.Count + 1);
                        ccs.Add(((ushort)ex, (ushort)ey, owner));
                        continue;
                    }
                    if (tn == "OilSource")
                    {
                        oils.Add(((ushort)ex, (ushort)ey));
                        continue;
                    }
                    if (_typeZombie != null && _typeZombie.IsInstanceOfType(e))
                    {
                        if (tn.Contains("Mutant"))
                            bosses.Add(((ushort)ex, (ushort)ey, (byte)1));
                        else if (tn.Contains("Giant"))
                            bosses.Add(((ushort)ex, (ushort)ey, (byte)2));
                        else
                        {
                            byte zt = 0;
                            if (tn.StartsWith("ZombieWeak", StringComparison.Ordinal)) zt = 0;
                            else if (tn.StartsWith("ZombieMedium", StringComparison.Ordinal) || tn.StartsWith("ZombieWorker", StringComparison.Ordinal)) zt = 1;
                            else if (tn.StartsWith("ZombieDressed", StringComparison.Ordinal)) zt = 2;
                            else if (tn.StartsWith("ZombieStrong", StringComparison.Ordinal)) zt = 3;
                            else if (tn == "ZombieVenom") zt = 4;
                            else if (tn == "ZombieHarpy") zt = 5;
                            zombies.Add(((ushort)ex, (ushort)ey, zt));
                        }
                        continue;
                    }
                    if (nestType != null && e.Components != null && e.Components.Exists(c => c != null && nestType.IsInstanceOfType(c)))
                    {
                        byte dtier = 1;
                        ushort dmax = 40;
                        if (tn.IndexOf("Large", StringComparison.OrdinalIgnoreCase) >= 0 || tn.IndexOf("Big", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            dtier = 3;
                            dmax = 500;
                        }
                        else if (tn.IndexOf("Medium", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            dtier = 2;
                            dmax = 150;
                        }
                        dooms.Add(((ushort)ex, (ushort)ey, dtier, dmax));
                    }
                }
            }

            ccs.Sort((a, b) => a.slot != b.slot ? a.slot.CompareTo(b.slot) : (a.x != b.x ? a.x.CompareTo(b.x) : a.y.CompareTo(b.y)));

            int fallbackPCount = Sync.CoopBalanceManager.TestOverridePlayerCount
                ?? (Sync.CoopSessionManager.IsSessionActive ? (Sync.CoopSessionManager.Transport?.ConnectedPeers?.Count ?? 0) + 1 : 1);
            byte playerCount = (byte)Math.Max(1, Math.Min(3, ccs.Count > 1 ? ccs.Count : fallbackPCount));
            byte gameMode = (byte)(Sync.FactionOwnershipTracker.IsInitialized || ccs.Count > 1 ? 1 : 0);
            byte spawnMode = (byte)(Sync.FactionOwnershipTracker.ActiveSpawnMode == Sync.MultiFactionSpawnMode.Clustered ? 1 : 0);
            var activePreset = Sync.CoopBalanceManager.TestOverridePreset ?? Sync.CoopSessionManager.BalancePreset;
            byte balancePreset = activePreset == Sync.CoopBalancePreset.Vanilla
                ? (byte)0
                : (activePreset == Sync.CoopBalancePreset.BalancedPlus ? (byte)2 : (byte)1);

            string dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            int totalCells = gN * gN;
            byte[] terrainBuf = new byte[totalCells];
            byte[] objBuf = new byte[totalCells];
            byte[] playBuf = new byte[totalCells];

            for (int y = 0; y < gN; y++)
            {
                int rowOff = y * gN;
                for (int x = 0; x < gN; x++)
                {
                    int idx = rowOff + x;
                    int tv = (int)layerTerrain[x, y];
                    terrainBuf[idx] = tv < 0 ? (byte)255 : (byte)tv;
                    objBuf[idx] = (byte)(int)layerObj[x, y];
                    playBuf[idx] = curLevel.IsCellInPlayableArea(new Point(x, y)) ? (byte)1 : (byte)0;
                }
            }

            using (var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.Read))
            using (var gz = new GZipStream(fs, CompressionMode.Compress))
            using (var bw = new BinaryWriter(gz))
            {
                bw.Write(new byte[] { 0x54, 0x41, 0x42, 0x4D }); // "TABM"
                bw.Write((ushort)1); // Version 1
                bw.Write((ushort)gN);
                bw.Write((ushort)Math.Max(0, survivalNCells));
                bw.Write(themeId);
                bw.Write(playerCount);
                bw.Write(gameMode);
                bw.Write(spawnMode);
                bw.Write(balancePreset);
                bw.Write((byte)0);
                bw.Write(seed);
                bw.Write(factorPop);
                bw.Write(factorDuration);
                bw.Write((ushort)Math.Max(1, daysToWin));

                bw.Write(terrainBuf);
                bw.Write(objBuf);
                bw.Write(playBuf);

                bw.Write((ushort)Math.Min(ushort.MaxValue, ccs.Count));
                for (int i = 0; i < Math.Min(ushort.MaxValue, ccs.Count); i++)
                {
                    bw.Write(ccs[i].x);
                    bw.Write(ccs[i].y);
                    bw.Write(ccs[i].slot);
                }

                bw.Write((ushort)Math.Min(ushort.MaxValue, oils.Count));
                for (int i = 0; i < Math.Min(ushort.MaxValue, oils.Count); i++)
                {
                    bw.Write(oils[i].x);
                    bw.Write(oils[i].y);
                }

                bw.Write((ushort)Math.Min(ushort.MaxValue, dooms.Count));
                for (int i = 0; i < Math.Min(ushort.MaxValue, dooms.Count); i++)
                {
                    bw.Write(dooms[i].x);
                    bw.Write(dooms[i].y);
                    bw.Write(dooms[i].tier);
                    bw.Write(dooms[i].maxUnits);
                }

                bw.Write((ushort)Math.Min(ushort.MaxValue, bosses.Count));
                for (int i = 0; i < Math.Min(ushort.MaxValue, bosses.Count); i++)
                {
                    bw.Write(bosses[i].x);
                    bw.Write(bosses[i].y);
                    bw.Write(bosses[i].kind);
                }

                bw.Write((uint)zombies.Count);
                for (int i = 0; i < zombies.Count; i++)
                {
                    bw.Write(zombies[i].x);
                    bw.Write(zombies[i].y);
                    bw.Write(zombies[i].tier);
                }
            }

            long bytesWritten = new FileInfo(outputPath).Length;
            res["ok"] = true;
            res["path"] = Path.GetFullPath(outputPath);
            res["bytes"] = bytesWritten;
            res["gridN"] = gN;
            res["survivalNCells"] = survivalNCells;
            res["theme"] = themeStr;
            res["themeId"] = (int)themeId;
            res["ccs"] = ccs.Count;
            res["oils"] = oils.Count;
            res["dooms"] = dooms.Count;
            res["bosses"] = bosses.Count;
            res["zombies"] = zombies.Count;
            return res;
        }

        // ====================================================================
        // 31. Campaign Hub (Out-of-Match Co-op Sync) Bindings & Helpers
        // ====================================================================

        private static Type _typeCampaignSectionEnum;
        private static MethodInfo _methodCampaignSetSection;
        private static MethodInfo _methodCampaignOpenGameMenu;
        private static MethodInfo _methodCampaignShowDifficultyDlg;
        private static MethodInfo _methodCampaignShowHeroChooseDlg;
        private static MethodInfo _methodCampaignShowNewsDlg;
        private static MethodInfo _methodCampaignShowMissionEndStats;
        private static MethodInfo _methodCampaignShowMissionInLevelDlg;
        private static MethodInfo _methodCampaignShowCampaignScoreDlg;
        private static MethodInfo _methodCampaignRefreshResearchTree;
        private static MethodInfo _methodCampaignRefreshHeroPanel;
        private static MethodInfo _methodCampaignRefreshHeroPerks;
        private static MethodInfo _methodCampaignOpenMissionWindow;
        private static MethodInfo _methodCampaignOnMissionClicked;
        private static MethodInfo _methodCampaignPanToWorldPoint;
        private static FieldInfo _fieldCampaignSection;
        private static FieldInfo _fieldCampaignInputEnabled;
        private static FieldInfo _fieldCampaignWorldMapObj;
        private static FieldInfo _fieldCampaignWorldMapZoom;
        private static FieldInfo _fieldCampaignTechTreeCtrl;
        private static FieldInfo _fieldCampaignHeroPanelObj;
        private static FieldInfo _fieldCampaignRootHudObj;
        private static FieldInfo _fieldCampaignMissionObjList;
        private static FieldInfo _fieldCampaignHudStripObj;

        private static MethodInfo _methodCampaignStateUnlockRefresh;
        private static MethodInfo _methodCampaignStateEntitiesRefresh;
        private static MethodInfo _methodCampaignStateBuyResearch;
        private static MethodInfo _methodCampaignStateRefundResearch;
        private static MethodInfo _methodCampaignStateBuyHeroPerk;
        private static MethodInfo _methodCampaignStateRefundHeroPerk;
        private static MethodInfo _methodCampaignStateSetLastMission;
        private static PropertyInfo _propZXLevelStateInSwarmDeploy;

        public sealed class CampaignConfigState
        {
            public string CampaignId = string.Empty;
            public string UserName = string.Empty;
            public int DefaultDifficultyType;
            public string IDHero = string.Empty;
            public bool IsHeroChosen;
            public int EmpirePoints;
            public int ResearchPoints;
            public int HeroPerksAvailable;
            public string IDLastMissionPlayed = string.Empty;
            public List<string> IDResearchUnlocked = new List<string>();
            public List<string> IDResearchsRecentUnlocked = new List<string>();
            public List<string> HeroPerksTaken = new List<string>();
            public List<string> HeroPerksTakenNow = new List<string>();
            public List<int> NewsWatched = new List<int>();
        }

        private static MethodInfo ResolveMethodWithSigFallback(Type type, string primaryName, BindingFlags flags, Type returnType, params Type[] paramTypes)
        {
            if (type == null) return null;
            if (!string.IsNullOrEmpty(primaryName))
            {
                var direct = AccessTools.Method(type, primaryName, paramTypes);
                if (direct != null && ((flags & BindingFlags.Static) != 0 ? direct.IsStatic : !direct.IsStatic))
                    return direct;
            }
            MethodInfo unique = null;
            foreach (var m in type.GetMethods(flags | BindingFlags.DeclaredOnly))
            {
                if (m.IsSpecialName) continue;
                if (returnType != null && m.ReturnType != returnType) continue;
                var ps = m.GetParameters();
                if (ps.Length != paramTypes.Length) continue;
                bool match = true;
                for (int i = 0; i < ps.Length; i++)
                {
                    if (ps[i].ParameterType != paramTypes[i]) { match = false; break; }
                }
                if (match)
                {
                    if (unique != null)
                        return null;
                    unique = m;
                }
            }
            return unique;
        }

        private static FieldInfo ResolveUniqueFieldByType(Type type, string primaryName, BindingFlags flags, Type fieldType)
        {
            if (type == null) return null;
            if (!string.IsNullOrEmpty(primaryName))
            {
                var direct = type.GetField(primaryName, flags);
                if (direct != null) return direct;
            }
            if (fieldType == null) return null;
            FieldInfo found = null;
            foreach (var f in type.GetFields(flags | BindingFlags.DeclaredOnly))
            {
                if (f.FieldType == fieldType)
                {
                    if (found != null) return null;
                    found = f;
                }
            }
            return found;
        }

        internal static void ResolveAndCheckCampaignHubBindings(Action<object, string> check)
        {
            const BindingFlags Inst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            const BindingFlags Stat = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

            _methodZXGameExitToCampaign = ResolveMethodWithSigFallback(TypeZXGame, ObfuscatedSymbols.Method_ZXGame_ExitLevelToCampaign, Inst, typeof(void), typeof(bool), typeof(Action));
            _methodZXGamePlayTextClip = ResolveMethodWithSigFallback(TypeZXGame, ObfuscatedSymbols.Method_ZXGame_PlayTextClip, Inst, typeof(void), typeof(string), typeof(Action));
            _methodZXGamePlayVideo = ResolveMethodWithSigFallback(TypeZXGame, ObfuscatedSymbols.Method_ZXGame_PlayVideo, Inst, typeof(void), typeof(string), typeof(Action), typeof(int));
            _methodZXGameShowCampaignCompleted = ResolveMethodWithSigFallback(TypeZXGame, ObfuscatedSymbols.Method_ZXGame_ShowCampaignCompleted, Inst, typeof(void), typeof(Action));

            if (TypeZXSystemCampaign != null)
            {
                _typeCampaignSectionEnum = TypeZXSystemCampaign.GetNestedType("SectionType", BindingFlags.Public | BindingFlags.NonPublic);
                if (_typeCampaignSectionEnum != null)
                    _methodCampaignSetSection = ResolveMethodWithSigFallback(TypeZXSystemCampaign, ObfuscatedSymbols.Method_CampaignSys_SetSection, Inst, typeof(void), _typeCampaignSectionEnum);

                _methodCampaignOpenGameMenu = ResolveMethodWithSigFallback(TypeZXSystemCampaign, ObfuscatedSymbols.Method_CampaignSys_OpenGameMenu, Inst, typeof(void));
                _methodCampaignShowDifficultyDlg = ResolveMethodWithSigFallback(TypeZXSystemCampaign, ObfuscatedSymbols.Method_CampaignSys_ShowDifficultyDlg, Inst, typeof(void), typeof(Action));
                _methodCampaignShowHeroChooseDlg = AccessTools.Method(TypeZXSystemCampaign, ObfuscatedSymbols.Method_CampaignSys_ShowHeroChooseDlg, Type.EmptyTypes);
                _methodCampaignShowNewsDlg = AccessTools.Method(TypeZXSystemCampaign, ObfuscatedSymbols.Method_CampaignSys_ShowNewsDlg, Type.EmptyTypes);
                _methodCampaignShowMissionEndStats = ResolveMethodWithSigFallback(TypeZXSystemCampaign, ObfuscatedSymbols.Method_CampaignSys_ShowMissionEndStats, Stat, typeof(void), typeof(bool), typeof(Action));
                _methodCampaignShowMissionInLevelDlg = AccessTools.Method(TypeZXSystemCampaign, ObfuscatedSymbols.Method_CampaignSys_ShowMissionInLevelDlg, Type.EmptyTypes);
                _methodCampaignShowCampaignScoreDlg = ResolveMethodWithSigFallback(TypeZXSystemCampaign, ObfuscatedSymbols.Method_CampaignSys_ShowCampaignScoreDlg, Stat, typeof(void), typeof(Action));
                _methodCampaignRefreshResearchTree = AccessTools.Method(TypeZXSystemCampaign, ObfuscatedSymbols.Method_CampaignSys_RefreshResearchTree, Type.EmptyTypes);
                _methodCampaignRefreshHeroPanel = AccessTools.Method(TypeZXSystemCampaign, ObfuscatedSymbols.Method_CampaignSys_RefreshHeroPanel, Type.EmptyTypes);
                _methodCampaignRefreshHeroPerks = AccessTools.Method(TypeZXSystemCampaign, ObfuscatedSymbols.Method_CampaignSys_RefreshHeroPerks, Type.EmptyTypes);
                Type oMissionNested = TypeZXSystemCampaign.GetNestedType("OMission", BindingFlags.Public | BindingFlags.NonPublic);
                Type listOMission = oMissionNested != null ? typeof(List<>).MakeGenericType(oMissionNested) : null;
                Type tOTechTree = GameAssembly?.GetType("ZX.GUI.OTechTree");
                Type tZXMission = GameAssembly?.GetType("ZX.ZXMission");

                _methodCampaignOpenMissionWindow = tZXMission != null
                    ? ResolveMethodWithSigFallback(TypeZXSystemCampaign, ObfuscatedSymbols.Method_CampaignSys_OpenMissionWindow, Stat, _typeZXWindow, tZXMission)
                    : AccessTools.Method(TypeZXSystemCampaign, ObfuscatedSymbols.Method_CampaignSys_OpenMissionWindow);
                _methodCampaignOnMissionClicked = ResolveMethodWithSigFallback(TypeZXSystemCampaign, ObfuscatedSymbols.Method_CampaignSys_OnMissionClicked, Inst, typeof(void), typeof(DXObject));
                _methodCampaignPanToWorldPoint = ResolveMethodWithSigFallback(TypeZXSystemCampaign, ObfuscatedSymbols.Method_CampaignSys_PanToWorldPoint, Inst, typeof(void), typeof(PointF), typeof(float), typeof(Action), typeof(int?));

                _fieldCampaignSection = ResolveUniqueFieldByType(TypeZXSystemCampaign, ObfuscatedSymbols.Field_CampaignSys_CurrentSection, Inst, _typeCampaignSectionEnum);
                _fieldCampaignInputEnabled = ResolveUniqueFieldByType(TypeZXSystemCampaign, ObfuscatedSymbols.Field_CampaignSys_InputEnabled, Inst, typeof(bool));
                _fieldCampaignWorldMapObj = TypeZXSystemCampaign.GetField(ObfuscatedSymbols.Field_CampaignSys_WorldMapObj, Inst);
                _fieldCampaignWorldMapZoom = TypeZXSystemCampaign.GetField(ObfuscatedSymbols.Field_CampaignSys_WorldMapZoom, Inst);
                _fieldCampaignTechTreeCtrl = ResolveUniqueFieldByType(TypeZXSystemCampaign, ObfuscatedSymbols.Field_CampaignSys_TechTreeCtrl, Inst, tOTechTree);
                _fieldCampaignHeroPanelObj = TypeZXSystemCampaign.GetField(ObfuscatedSymbols.Field_CampaignSys_HeroPanelObj, Inst);
                _fieldCampaignRootHudObj = TypeZXSystemCampaign.GetField(ObfuscatedSymbols.Field_CampaignSys_RootHudObj, Inst);
                _fieldCampaignHudStripObj = TypeZXSystemCampaign.GetField(ObfuscatedSymbols.Field_CampaignSys_HudStripObj, Inst);
                _fieldCampaignMissionObjList = ResolveUniqueFieldByType(TypeZXSystemCampaign, ObfuscatedSymbols.Field_CampaignSys_MissionObjList, Inst, listOMission);
            }

            if (TypeZXCampaignState != null)
            {
                Type tZXMission = GameAssembly?.GetType("ZX.ZXMission");
                _methodCampaignStateUnlockRefresh = ResolveMethodWithSigFallback(TypeZXCampaignState, ObfuscatedSymbols.Method_CampaignState_UnlockRefresh, Inst, typeof(void));
                _methodCampaignStateEntitiesRefresh = ResolveMethodWithSigFallback(TypeZXCampaignState, ObfuscatedSymbols.Method_CampaignState_EntitiesRefresh, Inst, typeof(void));
                _methodCampaignStateBuyResearch = AccessTools.Method(TypeZXCampaignState, ObfuscatedSymbols.Method_CampaignState_BuyResearch, new[] { typeof(string) });
                _methodCampaignStateRefundResearch = AccessTools.Method(TypeZXCampaignState, ObfuscatedSymbols.Method_CampaignState_RefundResearch, new[] { typeof(string) });
                if (TypeZXHeroPerk != null)
                {
                    _methodCampaignStateBuyHeroPerk = AccessTools.Method(TypeZXCampaignState, ObfuscatedSymbols.Method_CampaignState_BuyHeroPerk, new[] { TypeZXHeroPerk });
                    _methodCampaignStateRefundHeroPerk = AccessTools.Method(TypeZXCampaignState, ObfuscatedSymbols.Method_CampaignState_RefundHeroPerk, new[] { TypeZXHeroPerk });
                }
                _methodCampaignStateSetLastMission = tZXMission != null
                    ? ResolveMethodWithSigFallback(TypeZXCampaignState, ObfuscatedSymbols.Method_CampaignState_SetLastMission, Inst, typeof(void), tZXMission)
                    : AccessTools.Method(TypeZXCampaignState, ObfuscatedSymbols.Method_CampaignState_SetLastMission);
            }

            Type tZXLevelState = GameAssembly?.GetType("ZX.ZXLevelState");
            _propZXLevelStateInSwarmDeploy = tZXLevelState != null ? AccessTools.Property(tZXLevelState, "InCampaignSwarmMissionDeploymentMode") : null;

            check(_methodZXGameExitToCampaign, "ZXGame.ExitLevelToCampaign");
            check(_methodZXGamePlayTextClip, "ZXGame.PlayTextClip");
            check(_methodZXGamePlayVideo, "ZXGame.PlayVideo");
            check(_methodZXGameShowCampaignCompleted, "ZXGame.ShowCampaignCompleted");
            check(_typeCampaignSectionEnum, "ZXSystemCampaign.SectionType");
            check(_methodCampaignSetSection, "ZXSystemCampaign.SetSection");
            check(_methodCampaignOpenGameMenu, "ZXSystemCampaign.OpenGameMenu");
            check(_methodCampaignShowDifficultyDlg, "ZXSystemCampaign.ShowDifficultyDlg");
            check(_methodCampaignShowHeroChooseDlg, "ZXSystemCampaign.ShowHeroChooseDlg");
            check(_methodCampaignShowNewsDlg, "ZXSystemCampaign.ShowNewsDlg");
            check(_methodCampaignShowMissionEndStats, "ZXSystemCampaign.ShowMissionEndStats");
            check(_methodCampaignShowMissionInLevelDlg, "ZXSystemCampaign.ShowMissionInLevelDlg");
            check(_methodCampaignShowCampaignScoreDlg, "ZXSystemCampaign.ShowCampaignScoreDlg");
            check(_methodCampaignRefreshResearchTree, "ZXSystemCampaign.RefreshResearchTree");
            check(_methodCampaignRefreshHeroPanel, "ZXSystemCampaign.RefreshHeroPanel");
            check(_methodCampaignRefreshHeroPerks, "ZXSystemCampaign.RefreshHeroPerks");
            check(_methodCampaignOpenMissionWindow, "ZXSystemCampaign.OpenMissionWindow");
            check(_methodCampaignOnMissionClicked, "ZXSystemCampaign.OnMissionClicked");
            check(_methodCampaignPanToWorldPoint, "ZXSystemCampaign.PanToWorldPoint");
            check(_fieldCampaignSection, "ZXSystemCampaign.CurrentSection");
            check(_fieldCampaignInputEnabled, "ZXSystemCampaign.InputEnabled");
            check(_fieldCampaignWorldMapObj, "ZXSystemCampaign.WorldMapObj");
            check(_fieldCampaignWorldMapZoom, "ZXSystemCampaign.WorldMapZoom");
            check(_fieldCampaignTechTreeCtrl, "ZXSystemCampaign.TechTreeCtrl");
            check(_fieldCampaignHeroPanelObj, "ZXSystemCampaign.HeroPanelObj");
            check(_fieldCampaignRootHudObj, "ZXSystemCampaign.RootHudObj");
            check(_fieldCampaignHudStripObj, "ZXSystemCampaign.HudStripObj");
            check(_fieldCampaignMissionObjList, "ZXSystemCampaign.MissionObjList");
            check(_methodCampaignStateUnlockRefresh, "ZXCampaignState.UnlockRefresh");
            check(_methodCampaignStateEntitiesRefresh, "ZXCampaignState.EntitiesRefresh");
            check(_methodCampaignStateBuyResearch, "ZXCampaignState.BuyResearch");
            check(_methodCampaignStateRefundResearch, "ZXCampaignState.RefundResearch");
            check(_methodCampaignStateBuyHeroPerk, "ZXCampaignState.BuyHeroPerk");
            check(_methodCampaignStateRefundHeroPerk, "ZXCampaignState.RefundHeroPerk");
            check(_methodCampaignStateSetLastMission, "ZXCampaignState.SetLastMission");
            check(_propZXLevelStateInSwarmDeploy, "ZXLevelState.InCampaignSwarmMissionDeploymentMode");
            ResolveAndCheckCampaignSkipBindings(check);
        }

        internal static MethodInfo MethodZXGameExitToCampaign => _methodZXGameExitToCampaign;
        internal static MethodInfo MethodZXGamePlayTextClip => _methodZXGamePlayTextClip;
        internal static MethodInfo MethodZXGamePlayVideo => _methodZXGamePlayVideo;
        internal static MethodInfo MethodZXGameShowCampaignCompleted => _methodZXGameShowCampaignCompleted;
        internal static MethodInfo MethodCampaignSetSection => _methodCampaignSetSection;
        internal static MethodInfo MethodCampaignOpenGameMenu => _methodCampaignOpenGameMenu;
        internal static MethodInfo MethodCampaignShowDifficultyDlg => _methodCampaignShowDifficultyDlg;
        internal static MethodInfo MethodCampaignShowHeroChooseDlg => _methodCampaignShowHeroChooseDlg;
        internal static MethodInfo MethodCampaignShowNewsDlg => _methodCampaignShowNewsDlg;
        internal static MethodInfo MethodCampaignShowCampaignScoreDlg => _methodCampaignShowCampaignScoreDlg;
        internal static MethodInfo MethodCampaignOpenMissionWindow => _methodCampaignOpenMissionWindow;
        internal static MethodInfo MethodCampaignOnMissionClicked => _methodCampaignOnMissionClicked;
        internal static MethodInfo MethodCampaignStateBuyResearch => _methodCampaignStateBuyResearch;
        internal static MethodInfo MethodCampaignStateRefundResearch => _methodCampaignStateRefundResearch;
        internal static MethodInfo MethodCampaignStateBuyHeroPerk => _methodCampaignStateBuyHeroPerk;
        internal static MethodInfo MethodCampaignStateRefundHeroPerk => _methodCampaignStateRefundHeroPerk;
        internal static MethodInfo MethodSetInCampaignSwarmDeploy => _propZXLevelStateInSwarmDeploy?.GetSetMethod(true);

        public static DXSystem CampaignHubInstance => _mCampaignSysCurrent?.Invoke(null, null) as DXSystem;

        public static bool IsInCampaignHub
        {
            get
            {
                try
                {
                    var hub = CampaignHubInstance;
                    var cur = CurrentGameSystem;
                    return hub != null && cur != null && TypeZXSystemCampaign != null && TypeZXSystemCampaign.IsInstanceOfType(cur);
                }
                catch { return false; }
            }
        }

        public static object CurrentCampaignStateObject
        {
            get
            {
                try { return _mCampaignStateCurrent?.Invoke(null, null); }
                catch { return null; }
            }
        }

        public static int GetCampaignHubSection()
        {
            try
            {
                var hub = CampaignHubInstance;
                if (hub == null || _fieldCampaignSection == null) return -1;
                return Convert.ToInt32(_fieldCampaignSection.GetValue(hub));
            }
            catch { return -1; }
        }

        public static bool IsCampaignHubInputEnabled()
        {
            try
            {
                var hub = CampaignHubInstance;
                if (hub == null || _fieldCampaignInputEnabled == null) return false;
                return (bool)_fieldCampaignInputEnabled.GetValue(hub);
            }
            catch { return false; }
        }

        public static bool SetCampaignHubSection(int sectionValue)
        {
            try
            {
                var hub = CampaignHubInstance;
                if (hub == null || _methodCampaignSetSection == null || _typeCampaignSectionEnum == null) return false;
                object enumVal = Enum.ToObject(_typeCampaignSectionEnum, sectionValue);
                _methodCampaignSetSection.Invoke(hub, new[] { enumVal });
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] SetCampaignHubSection({sectionValue}) failed: {ex.Message}");
                return false;
            }
        }

        public static bool TryGetCampaignHubCamera(
            out byte section,
            out float mapCenterNormX,
            out float mapCenterNormY,
            out float mapZoom,
            out float techScrollNormX,
            out float techScrollNormY)
        {
            section = 0;
            mapCenterNormX = 0.5f;
            mapCenterNormY = 0.5f;
            mapZoom = 2f;
            techScrollNormX = 0f;
            techScrollNormY = 0f;

            try
            {
                var hub = CampaignHubInstance;
                if (hub == null) return false;

                int sec = GetCampaignHubSection();
                section = sec >= 0 ? (byte)Math.Min(255, sec) : (byte)0;

                if (_fieldCampaignWorldMapObj?.GetValue(hub) is DXObject worldMap && worldMap.Parent != null && worldMap.Width > 1f && worldMap.Height > 1f)
                {
                    PointF parentCenter = DXScene.ScreenArea.GetCenter();
                    try
                    {
                        parentCenter = worldMap.Parent.ObjectPointToPixelPoint(worldMap.Parent.InnerCenter);
                    }
                    catch { }
                    PointF centerLocal = worldMap.PixelPointToObjectPoint(parentCenter);
                    mapCenterNormX = Math.Max(0f, Math.Min(1f, centerLocal.X / worldMap.Width));
                    mapCenterNormY = Math.Max(0f, Math.Min(1f, centerLocal.Y / worldMap.Height));
                    if (_fieldCampaignWorldMapZoom != null)
                        mapZoom = Convert.ToSingle(_fieldCampaignWorldMapZoom.GetValue(hub));
                    else
                        mapZoom = worldMap.ScalingXY;
                    if (mapZoom < 1f || float.IsNaN(mapZoom)) mapZoom = 1f;
                    if (mapZoom > 3f) mapZoom = 3f;
                }

                if (_fieldCampaignTechTreeCtrl?.GetValue(hub) is DXObject tech && tech.Parent != null)
                {
                    float minX = Math.Min(0f, tech.Parent.Width - tech.Width);
                    float minY = Math.Min(0f, tech.Parent.Height - tech.Height);
                    techScrollNormX = minX < -0.5f ? Math.Max(0f, Math.Min(1f, tech.X / minX)) : 0f;
                    techScrollNormY = minY < -0.5f ? Math.Max(0f, Math.Min(1f, tech.Y / minY)) : 0f;
                }
                return true;
            }
            catch { return false; }
        }

        public static void ApplyCampaignHubCamera(float mapCenterNormX, float mapCenterNormY, float mapZoom, float techScrollNormX, float techScrollNormY)
        {
            try
            {
                var hub = CampaignHubInstance;
                if (hub == null) return;

                if (_fieldCampaignWorldMapObj?.GetValue(hub) is DXObject worldMap && worldMap.Parent != null && worldMap.Width > 1f && worldMap.Height > 1f && !worldMap.IsAnimating)
                {
                    float clampedZoom = Math.Max(1f, Math.Min(3f, mapZoom));
                    if (_fieldCampaignWorldMapZoom != null)
                        _fieldCampaignWorldMapZoom.SetValue(hub, clampedZoom);
                    worldMap.ScalingXY = clampedZoom;

                    PointF desiredLocal = new PointF(
                        Math.Max(0f, Math.Min(1f, mapCenterNormX)) * worldMap.Width,
                        Math.Max(0f, Math.Min(1f, mapCenterNormY)) * worldMap.Height);
                    PointF currentInParent = worldMap.Parent.ObjectPointToObjectPoint(worldMap, desiredLocal);
                    PointF parentCenter = worldMap.Parent.InnerCenter;
                    worldMap.X += parentCenter.X - currentInParent.X;
                    worldMap.Y += parentCenter.Y - currentInParent.Y;

                    // Clamp cleanly within viewport bounds (identical to CampaignWorldMap bounds check).
                    PointF topLeft = worldMap.Parent.ObjectPointToObjectPoint(worldMap, worldMap.InnerTopLeft);
                    PointF botRight = worldMap.Parent.ObjectPointToObjectPoint(worldMap, worldMap.InnerBottomRight);
                    float pw = worldMap.Parent.Width;
                    float ph = worldMap.Parent.Height;
                    if (topLeft.X > 0f) worldMap.X -= topLeft.X;
                    if (topLeft.Y > 0f) worldMap.Y -= topLeft.Y;
                    if (botRight.X < pw) worldMap.X += pw - botRight.X;
                    if (botRight.Y < ph) worldMap.Y += ph - botRight.Y;
                }

                if (_fieldCampaignTechTreeCtrl?.GetValue(hub) is DXObject tech && tech.Parent != null)
                {
                    float minX = Math.Min(0f, tech.Parent.Width - tech.Width);
                    float minY = Math.Min(0f, tech.Parent.Height - tech.Height);
                    tech.X = minX * Math.Max(0f, Math.Min(1f, techScrollNormX));
                    tech.Y = minY * Math.Max(0f, Math.Min(1f, techScrollNormY));
                }
            }
            catch { }
        }

        public static bool TryCaptureCampaignConfig(out CampaignConfigState cfg)
        {
            cfg = null;
            try
            {
                object cs = CurrentCampaignStateObject;
                if (cs == null) return false;
                Type t = cs.GetType();
                cfg = new CampaignConfigState
                {
                    CampaignId = t.GetProperty("IDCampaign")?.GetValue(cs) as string ?? string.Empty,
                    UserName = t.GetProperty("UserName")?.GetValue(cs) as string ?? string.Empty,
                    DefaultDifficultyType = Convert.ToInt32(t.GetProperty("DefaultDifficultyType")?.GetValue(cs) ?? 0),
                    IDHero = t.GetProperty("IDHero")?.GetValue(cs) as string ?? string.Empty,
                    IsHeroChosen = Convert.ToBoolean(t.GetProperty("IsHeroChosen")?.GetValue(cs) ?? false),
                    EmpirePoints = Convert.ToInt32(t.GetProperty("EmpirePoints")?.GetValue(cs) ?? 0),
                    ResearchPoints = Convert.ToInt32(t.GetProperty("ResearchPoints")?.GetValue(cs) ?? 0),
                    HeroPerksAvailable = Convert.ToInt32(t.GetProperty("HeroPerksAvailable")?.GetValue(cs) ?? 0),
                    IDLastMissionPlayed = t.GetProperty("IDLastMissionPlayed")?.GetValue(cs) as string ?? string.Empty
                };

                CopyStringList(t.GetProperty("IDResearchUnlocked")?.GetValue(cs), cfg.IDResearchUnlocked);
                CopyStringList(t.GetProperty("IDResearchsRecentUnlocked")?.GetValue(cs), cfg.IDResearchsRecentUnlocked);
                CopyStringList(t.GetProperty("HeroPerksTaken")?.GetValue(cs), cfg.HeroPerksTaken);
                CopyStringList(t.GetProperty("HeroPerksTakenNow")?.GetValue(cs), cfg.HeroPerksTakenNow);

                if (t.GetProperty("NewsWatched")?.GetValue(cs) is IEnumerable newsList)
                {
                    foreach (object n in newsList)
                        cfg.NewsWatched.Add(Convert.ToInt32(n));
                }
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] TryCaptureCampaignConfig failed: {ex.Message}");
                cfg = null;
                return false;
            }
        }

        private static void CopyStringList(object srcObj, List<string> dest)
        {
            if (srcObj is IEnumerable src)
            {
                foreach (object item in src)
                {
                    if (item is string s) dest.Add(s);
                }
            }
        }

        private static void ReplaceListContents(object targetListObj, IEnumerable<string> values)
        {
            if (targetListObj is IList list)
            {
                list.Clear();
                if (values != null)
                {
                    foreach (string s in values)
                        list.Add(s);
                }
            }
        }

        public static void ApplyCampaignConfig(CampaignConfigState cfg)
        {
            if (cfg == null) return;
            try
            {
                object cs = CurrentCampaignStateObject;
                if (cs == null) return;
                Type t = cs.GetType();

                string prevHero = t.GetProperty("IDHero")?.GetValue(cs) as string ?? string.Empty;

                var pDiff = t.GetProperty("DefaultDifficultyType");
                if (pDiff != null)
                    pDiff.SetValue(cs, Enum.ToObject(pDiff.PropertyType, cfg.DefaultDifficultyType));

                t.GetProperty("IDHero")?.SetValue(cs, cfg.IDHero ?? string.Empty);
                t.GetProperty("IsHeroChosen")?.SetValue(cs, cfg.IsHeroChosen);
                t.GetProperty("EmpirePoints")?.SetValue(cs, cfg.EmpirePoints);
                t.GetProperty("ResearchPoints")?.SetValue(cs, cfg.ResearchPoints);
                t.GetProperty("HeroPerksAvailable")?.SetValue(cs, cfg.HeroPerksAvailable);
                t.GetProperty("IDLastMissionPlayed")?.SetValue(cs, string.IsNullOrEmpty(cfg.IDLastMissionPlayed) ? null : cfg.IDLastMissionPlayed);

                ReplaceListContents(t.GetProperty("IDResearchUnlocked")?.GetValue(cs), cfg.IDResearchUnlocked);
                ReplaceListContents(t.GetProperty("IDResearchsRecentUnlocked")?.GetValue(cs), cfg.IDResearchsRecentUnlocked);
                ReplaceListContents(t.GetProperty("HeroPerksTaken")?.GetValue(cs), cfg.HeroPerksTaken);
                ReplaceListContents(t.GetProperty("HeroPerksTakenNow")?.GetValue(cs), cfg.HeroPerksTakenNow);

                if (t.GetProperty("NewsWatched")?.GetValue(cs) is IList nwList)
                {
                    nwList.Clear();
                    foreach (int id in cfg.NewsWatched)
                        nwList.Add(id);
                }

                _methodCampaignStateUnlockRefresh?.Invoke(cs, null);
                _methodCampaignStateEntitiesRefresh?.Invoke(cs, null);

                var hub = CampaignHubInstance;
                if (hub != null)
                {
                    _methodCampaignRefreshResearchTree?.Invoke(hub, null);
                    if (!string.Equals(prevHero, cfg.IDHero ?? string.Empty, StringComparison.Ordinal))
                        _methodCampaignRefreshHeroPanel?.Invoke(hub, null);
                    else
                        _methodCampaignRefreshHeroPerks?.Invoke(hub, null);
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] ApplyCampaignConfig failed: {ex.Message}");
            }
        }

        public static void RefreshCampaignHubVisuals()
        {
            try
            {
                var hub = CampaignHubInstance;
                if (hub == null) return;
                _methodCampaignRefreshResearchTree?.Invoke(hub, null);
                _methodCampaignRefreshHeroPerks?.Invoke(hub, null);
            }
            catch { }
        }

        public static DXObject OpenMirroredMissionBriefingWindow(string missionId)
        {
            try
            {
                EnsureLobbyUiMeta();
                if (string.IsNullOrEmpty(missionId) || _methodCampaignOpenMissionWindow == null)
                    return null;

                Type tZXCampaign = GameAssembly?.GetType("ZX.ZXCampaign");
                object campaign = tZXCampaign != null
                    ? AccessTools.Method(tZXCampaign, ObfuscatedSymbols.Method_GetCurrentSingleton, Type.EmptyTypes)?.Invoke(null, null)
                    : null;
                var missions = tZXCampaign?.GetProperty("Missions", BindingFlags.Public | BindingFlags.Instance)?.GetValue(campaign) as IEnumerable;
                if (missions == null) return null;

                object mission = null;
                PropertyInfo pMissionId = null;
                foreach (object m in missions)
                {
                    if (m == null) continue;
                    if (pMissionId == null) pMissionId = m.GetType().GetProperty("ID", BindingFlags.Public | BindingFlags.Instance);
                    if (string.Equals(pMissionId?.GetValue(m) as string, missionId, StringComparison.Ordinal))
                    {
                        mission = m;
                        break;
                    }
                }
                if (mission == null) return null;

                if (DXModalScreen.IsInModal)
                    DXModalScreen.CloseAll();

                object wndObj = _methodCampaignOpenMissionWindow.Invoke(null, new object[] { mission });
                if (wndObj is DXObject wnd)
                {
                    // Disable interactive buttons so read-only Client mirrors Host's view without clicking Play.
                    foreach (DXObject child in wnd.DescendantsZAscending)
                    {
                        if (child is DXButton btn)
                            btn.Enabled = false;
                    }
                    if (_windowShowMethod != null && _typeZXWindowAnimEnum != null)
                        _windowShowMethod.Invoke(wnd, new object[] { null, Enum.Parse(_typeZXWindowAnimEnum, "Blend") });
                    return wnd;
                }
                return null;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] OpenMirroredMissionBriefingWindow({missionId}) failed: {ex.Message}");
                return null;
            }
        }

        public static void DisableCampaignHubInteractiveInputsForClient()
        {
            try
            {
                var hub = CampaignHubInstance;
                if (hub == null) return;

                if (_fieldCampaignWorldMapObj?.GetValue(hub) is DXObject worldMap)
                {
                    worldMap.MouseDragEnabled = false;
                    worldMap.MouseWheelInteractionEnabled = false;
                }
                if (_fieldCampaignTechTreeCtrl?.GetValue(hub) is DXObject techTree)
                {
                    techTree.MouseDragEnabled = false;
                    techTree.MouseWheelInteractionEnabled = false;
                }
                // Keep hover tooltips working on Missions/Tech/Hero items; clicks are guarded in patches.
            }
            catch { }
        }

        public static PointF GetCampaignMissionWorldCenterNorm(string missionId)
        {
            try
            {
                var hub = CampaignHubInstance;
                if (hub == null || string.IsNullOrEmpty(missionId)) return new PointF(-1f, -1f);
                if (!(_fieldCampaignWorldMapObj?.GetValue(hub) is DXObject worldMap) || worldMap.Width <= 1f || worldMap.Height <= 1f)
                    return new PointF(-1f, -1f);
                if (!(_fieldCampaignMissionObjList?.GetValue(hub) is IList missions))
                    return new PointF(-1f, -1f);

                for (int i = 0; i < missions.Count; i++)
                {
                    if (!(missions[i] is DXObject oMission)) continue;
                    var missionProp = oMission.GetType().GetProperty("Mission", BindingFlags.Public | BindingFlags.Instance);
                    object zm = missionProp?.GetValue(oMission);
                    string zmId = zm?.GetType().GetProperty("ID", BindingFlags.Public | BindingFlags.Instance)?.GetValue(zm) as string;
                    if (string.Equals(zmId, missionId, StringComparison.Ordinal))
                    {
                        return new PointF(oMission.Center.X / worldMap.Width, oMission.Center.Y / worldMap.Height);
                    }
                }
            }
            catch { }
            return new PointF(-1f, -1f);
        }

        public static object CurrentMissionStateObject
        {
            get
            {
                try { return _mMissionStateCurrent?.Invoke(null, null); }
                catch { return null; }
            }
        }

        public static bool IsInCampaignLevel()
        {
            try
            {
                object inCamp = GetGameStateProperty("InCampaign");
                return inCamp is bool b && b && CurrentLevelState != null;
            }
            catch { return false; }
        }

        public static bool GetCampaignEmpirePointsInfo(out int totalPoints, out int usedPoints, out int remainingPoints)
        {
            totalPoints = 0;
            usedPoints = 0;
            remainingPoints = 0;
            try
            {
                object cs = CurrentCampaignStateObject;
                object ms = CurrentMissionStateObject;
                if (cs == null || ms == null || _propCampaignStateEmpirePoints == null || _propMissionStateEmpirePointsUsed == null)
                    return false;

                totalPoints = Convert.ToInt32(_propCampaignStateEmpirePoints.GetValue(cs, null));
                usedPoints = Convert.ToInt32(_propMissionStateEmpirePointsUsed.GetValue(ms, null));
                remainingPoints = Math.Max(0, totalPoints - usedPoints);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static int GetCampaignEmpirePointsRemaining()
        {
            return GetCampaignEmpirePointsInfo(out _, out _, out int remaining) ? remaining : 0;
        }

        public static bool IsCampaignSwarmDeploymentMode()
        {
            try
            {
                object ls = CurrentLevelState;
                if (ls == null || _propZXLevelStateInSwarmDeploy == null) return false;
                return (bool)_propZXLevelStateInSwarmDeploy.GetValue(ls);
            }
            catch { return false; }
        }

        private static void SetStartSwarmWaveButtonVisible(bool visible)
        {
            try
            {
                var lvlSys = LevelSystemInstance;
                if (lvlSys == null || TypeZXSystemGameLevel == null) return;
                var fHud = AccessTools.Field(TypeZXSystemGameLevel, ObfuscatedSymbols.Field_LevelSys_HudRoot);
                if (fHud?.GetValue(lvlSys) is DXObject hud)
                {
                    foreach (DXObject obj in hud.Children)
                    {
                        if (obj is DXObject_ProjectClip clip)
                        {
                            foreach (DXObject sub in clip.Children)
                            {
                                // Only the Swarm Start Wave button uses ZXButtonSteam; ZXButtonScreen is used for cancel buttons.
                                if (_typeZXButtonSteam != null ? _typeZXButtonSteam.IsInstanceOfType(sub) : sub is DXButton)
                                    sub.Visible = visible;
                            }
                        }
                    }
                }
            }
            catch { }
        }

        private static void SetLevelPauseButtonEnabled(bool enabled)
        {
            try
            {
                var lvlSys = LevelSystemInstance;
                if (lvlSys == null || TypeZXSystemGameLevel == null) return;
                var fPlay = AccessTools.Field(TypeZXSystemGameLevel, ObfuscatedSymbols.Field_LevelSys_PauseButton);
                if (fPlay?.GetValue(lvlSys) is DXButton btn)
                    btn.Enabled = enabled;
            }
            catch { }
        }

        /// <summary>
        /// Counteracts local post-setter mutations inside vanilla's Start Wave confirmation delegate
        /// (DXGame.Paused = false and PauseButton.Enabled = true) until StartSwarmWave replays in lockstep.
        /// </summary>
        internal static void MaintainSwarmDeploymentLockBeforeWaveStart()
        {
            if (!IsCampaignSwarmDeploymentMode())
                return;
            if (Determinism.LockstepClock.PausedBySession && DXGame.Current != null)
                DXGame.Current.Paused = true;
            SetLevelPauseButtonEnabled(false);
            SetStartSwarmWaveButtonVisible(false);
        }

        public static bool TryInvokeStartSwarmWaveButton()
        {
            try
            {
                if (!IsCampaignSwarmDeploymentMode())
                    return false;
                var lvlSys = LevelSystemInstance;
                if (lvlSys == null || TypeZXSystemGameLevel == null) return false;
                var fHud = AccessTools.Field(TypeZXSystemGameLevel, ObfuscatedSymbols.Field_LevelSys_HudRoot);
                if (!(fHud?.GetValue(lvlSys) is DXObject hud)) return false;

                foreach (DXObject obj in hud.Children)
                {
                    if (!(obj is DXObject_ProjectClip clip)) continue;
                    foreach (DXObject sub in clip.Children)
                    {
                        if (_typeZXButtonSteam != null && _typeZXButtonSteam.IsInstanceOfType(sub) && sub is DXButton btn)
                        {
                            btn.Activate();
                            return true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] TryInvokeStartSwarmWaveButton failed: {ex.Message}");
            }
            return false;
        }

        public static void SetCampaignSwarmDeploymentCompleted()
        {
            try
            {
                object ls = CurrentLevelState;
                if (ls != null && _propZXLevelStateInSwarmDeploy != null)
                    _propZXLevelStateInSwarmDeploy.SetValue(ls, false);

                SetLevelPauseButtonEnabled(true);
                SetStartSwarmWaveButtonVisible(false);
                ClearCustomCommandCategory();
                RefreshCommandPanel();

                if (DXGame.Current != null)
                    DXGame.Current.Paused = false;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] SetCampaignSwarmDeploymentCompleted failed: {ex.Message}");
            }
        }

        public static bool ExitLevelToCampaignHub(bool save = true)
        {
            try
            {
                var game = _mZXGameCurrent?.Invoke(null, null);
                if (game == null || _methodZXGameExitToCampaign == null) return false;
                _methodZXGameExitToCampaign.Invoke(game, new object[] { save, null });
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Error("[GameBridge] ExitLevelToCampaignHub failed", ex);
                return false;
            }
        }

        // Avoid mutating persistent user tutorial flags cleanly by returning early;
        // client-side tutorials inside CampaignHub are suppressed in CampaignHubPatches instead.
        public static bool IsCampaignModalCurrentlyOpen(out string modalKind, out string detailId)
        {
            modalKind = string.Empty;
            detailId = string.Empty;
            if (!DXModalScreen.IsInModal) return false;
            return true;
        }

        public static bool OpenMirroredDifficultyModal()
        {
            try
            {
                var hub = CampaignHubInstance;
                if (hub == null || _methodCampaignShowDifficultyDlg == null) return false;
                if (DXModalScreen.IsInModal) DXModalScreen.CloseAll();
                _methodCampaignShowDifficultyDlg.Invoke(hub, new object[] { null });
                return DXModalScreen.IsInModal;
            }
            catch { return false; }
        }

        public static bool OpenMirroredHeroChooseModal()
        {
            try
            {
                var hub = CampaignHubInstance;
                object cs = CurrentCampaignStateObject;
                if (hub == null || cs == null || _methodCampaignShowHeroChooseDlg == null) return false;
                if (DXModalScreen.IsInModal) DXModalScreen.CloseAll();
                var pChosen = cs.GetType().GetProperty("IsHeroChosen", BindingFlags.Public | BindingFlags.Instance);
                bool prevChosen = pChosen != null && Convert.ToBoolean(pChosen.GetValue(cs));
                try
                {
                    pChosen?.SetValue(cs, false);
                    _methodCampaignShowHeroChooseDlg.Invoke(hub, null);
                }
                finally
                {
                    if (prevChosen)
                        pChosen?.SetValue(cs, true);
                }
                return DXModalScreen.IsInModal;
            }
            catch { return false; }
        }

        public static bool OpenMirroredNewsModal()
        {
            try
            {
                var hub = CampaignHubInstance;
                if (hub == null || _methodCampaignShowNewsDlg == null) return false;
                if (DXModalScreen.IsInModal) DXModalScreen.CloseAll();
                _methodCampaignShowNewsDlg.Invoke(hub, null);
                return DXModalScreen.IsInModal;
            }
            catch { return false; }
        }

        public static bool OpenMirroredCampaignScoreModal()
        {
            try
            {
                if (_methodCampaignShowCampaignScoreDlg == null) return false;
                if (DXModalScreen.IsInModal) DXModalScreen.CloseAll();
                _methodCampaignShowCampaignScoreDlg.Invoke(null, new object[] { null });
                return DXModalScreen.IsInModal;
            }
            catch { return false; }
        }

        public static void CloseAllModalsSafe()
        {
            try
            {
                if (DXModalScreen.IsInModal)
                    DXModalScreen.CloseAll();
            }
            catch { }
        }

        public static int GetActiveModalListSelectedIndex()
        {
            try
            {
                DXObject modal = DXModalScreen.CurrentModalObject;
                if (modal == null) return -1;
                foreach (DXObject child in modal.DescendantsZAscending)
                {
                    if (child is DXListView lv)
                        return lv.SelectedIndex;
                }
            }
            catch { }
            return -1;
        }

        public static void SetActiveModalListSelectedIndex(int idx)
        {
            if (idx < 0) return;
            try
            {
                DXObject modal = DXModalScreen.CurrentModalObject;
                if (modal == null) return;
                foreach (DXObject child in modal.DescendantsZAscending)
                {
                    if (child is DXListView lv)
                    {
                        if (lv.SelectedIndex != idx && idx < lv.Rows.Count)
                            lv.SelectedIndex = idx;
                        break;
                    }
                }
            }
            catch { }
        }

        public static void MakeModalReadOnlyForClient(DXObject modalObj)
        {
            if (modalObj == null) return;
            try
            {
                modalObj.KeyboardInteractionEnabled = false;
                foreach (DXObject child in modalObj.DescendantsZAscending)
                {
                    child.KeyboardInteractionEnabled = false;
                    if (child is DXButton btn)
                        btn.Enabled = false;
                    else
                        child.MouseClickInteractionEnabled = false;
                }
            }
            catch { }
        }

        public const string TempSnapshotStemPrefix = "__tabcoop_tmp_";

        private static readonly object _tempSnapLock = new object();
        private static int _tempSnapSeq;
        private static bool _staleSavesTempSwept;
        private static string _unitTestFallbackSnapshotDir;

        /// <summary>
        /// Returns true if <paramref name="nameOrPath"/> matches our internal transient snapshot
        /// stem prefix (`__tabcoop_tmp_`) so it is never mistaken for a player save name.
        /// </summary>
        public static bool IsTempSnapshotStem(string nameOrPath)
        {
            if (string.IsNullOrWhiteSpace(nameOrPath)) return false;
            try
            {
                string stem = System.IO.Path.GetFileNameWithoutExtension(nameOrPath.Trim());
                return !string.IsNullOrEmpty(stem)
                    && stem.StartsWith(TempSnapshotStemPrefix, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static string GetSnapshotDirectory()
        {
            // TAB's native save integrity gate (ZXGame.#=zGQN$8GM48urIpvI5bA== / CheckSaveGame)
            // requires loadable saves to reside inside ZXGame.GetSavesDirectory() and binds both
            // .zxcheck and ZipSerializer password keys to the .zxsav filename.
            string savesDir = null;
            try { savesDir = GetSavesDirectory(); } catch { }
            if (!string.IsNullOrWhiteSpace(savesDir))
            {
                try
                {
                    if (!System.IO.Directory.Exists(savesDir))
                        System.IO.Directory.CreateDirectory(savesDir);
                }
                catch { }
                return savesDir;
            }

            lock (_tempSnapLock)
            {
                if (string.IsNullOrEmpty(_unitTestFallbackSnapshotDir))
                {
                    int pid = 0;
                    try { pid = System.Diagnostics.Process.GetCurrentProcess().Id; } catch { }
                    _unitTestFallbackSnapshotDir = System.IO.Path.Combine(
                        System.IO.Path.GetTempPath(),
                        "TABCoopMod_SnapshotTests",
                        $"p{pid}");
                }
                if (!System.IO.Directory.Exists(_unitTestFallbackSnapshotDir))
                    System.IO.Directory.CreateDirectory(_unitTestFallbackSnapshotDir);
                return _unitTestFallbackSnapshotDir;
            }
        }

        private static string SanitizeTag(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return "snap";
            var sb = new System.Text.StringBuilder(tag.Length);
            foreach (char c in tag.Trim())
            {
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))
                    sb.Append(char.ToLowerInvariant(c));
                if (sb.Length >= 10) break;
            }
            return sb.Length > 0 ? sb.ToString() : "snap";
        }

        public static string SanitizeTempSnapshotStem(string incomingStem, string fallbackTag = "snap")
        {
            if (!string.IsNullOrWhiteSpace(incomingStem))
            {
                string nameOnly = System.IO.Path.GetFileNameWithoutExtension(incomingStem.Trim());
                if (!string.IsNullOrEmpty(nameOnly)
                    && nameOnly.StartsWith(TempSnapshotStemPrefix, StringComparison.OrdinalIgnoreCase)
                    && nameOnly.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) < 0)
                {
                    return nameOnly;
                }
            }

            int pid = 0;
            try { pid = System.Diagnostics.Process.GetCurrentProcess().Id; } catch { }
            int seq = System.Threading.Interlocked.Increment(ref _tempSnapSeq);
            string tok = Guid.NewGuid().ToString("N").Substring(0, 8);
            return $"{TempSnapshotStemPrefix}{SanitizeTag(fallbackTag)}_p{pid}_{seq}_{tok}";
        }

        public static string GetSnapshotSavPathInSaves(string stemOrFileName)
        {
            SweepOrphanedTempSnapshotsOnce();
            string dir = GetSnapshotDirectory();
            string safeStem = SanitizeTempSnapshotStem(stemOrFileName, "snap");
            return System.IO.Path.Combine(dir, safeStem + ".zxsav");
        }

        /// <summary>
        /// Allocates a collision-proof transient snapshot `.zxsav` path in TAB's Saves directory
        /// so no existing save (even `coop_host_snapshot` or `coop_host_campaign_hub`) can ever
        /// be overwritten, while satisfying native `CheckSaveGame` path validation.
        /// </summary>
        public static string CreateUniqueTempSnapshotSavPath(string tag = "snap")
        {
            SweepOrphanedTempSnapshotsOnce();
            string dir = GetSnapshotDirectory();
            string cleanTag = SanitizeTag(tag);
            int pid = 0;
            try { pid = System.Diagnostics.Process.GetCurrentProcess().Id; } catch { }

            for (int attempt = 0; attempt < 64; attempt++)
            {
                int seq = System.Threading.Interlocked.Increment(ref _tempSnapSeq);
                string tok = Guid.NewGuid().ToString("N").Substring(0, 8);
                string stem = $"{TempSnapshotStemPrefix}{cleanTag}_p{pid}_{seq}_{tok}";
                string savPath = System.IO.Path.Combine(dir, stem + ".zxsav");
                string chkPath = System.IO.Path.Combine(dir, stem + ".zxcheck");
                string backupPath = System.IO.Path.Combine(dir, stem + "_Backup.zxsav");
                string crashPath = System.IO.Path.Combine(dir, stem + "_Crash.zxsav");
                if (!System.IO.File.Exists(savPath)
                    && !System.IO.File.Exists(chkPath)
                    && !System.IO.File.Exists(backupPath)
                    && !System.IO.File.Exists(crashPath))
                {
                    return savPath;
                }
            }

            string fallback = $"{TempSnapshotStemPrefix}{cleanTag}_p{pid}_{Guid.NewGuid():N}";
            return System.IO.Path.Combine(dir, fallback + ".zxsav");
        }

        public static string AcquireTempSnapshotUseMarker(string savPath)
        {
            if (string.IsNullOrWhiteSpace(savPath)) return null;
            try
            {
                int pid = 0;
                try { pid = System.Diagnostics.Process.GetCurrentProcess().Id; } catch { }
                string marker = $"{savPath}.p{pid}.use";
                System.IO.File.WriteAllText(marker, string.Empty);
                return marker;
            }
            catch
            {
                return null;
            }
        }

        public static void TryDeleteSnapshotPair(string savPath)
        {
            if (string.IsNullOrWhiteSpace(savPath)) return;
            try
            {
                int pid = 0;
                try { pid = System.Diagnostics.Process.GetCurrentProcess().Id; } catch { }
                string marker = $"{savPath}.p{pid}.use";
                if (System.IO.File.Exists(marker))
                    System.IO.File.Delete(marker);
            }
            catch { }
            try
            {
                if (System.IO.File.Exists(savPath))
                    System.IO.File.Delete(savPath);
            }
            catch { }
            try
            {
                string chkPath = System.IO.Path.ChangeExtension(savPath, ".zxcheck");
                if (!string.IsNullOrEmpty(chkPath) && System.IO.File.Exists(chkPath))
                    System.IO.File.Delete(chkPath);
            }
            catch { }
        }

        /// <summary>
        /// Releases this process's `.use` lease on a transient snapshot path and immediately deletes
        /// the `.zxsav` + `.zxcheck` pair once no other live local process holds an active lease
        /// (protects same-PC multi-client loopback sessions while keeping immediate zero-leftover cleanup).
        /// </summary>
        public static void ReleaseAndDeleteTempSnapshot(string savPath)
        {
            if (string.IsNullOrWhiteSpace(savPath)) return;
            int selfPid = 0;
            try { selfPid = System.Diagnostics.Process.GetCurrentProcess().Id; } catch { }

            try
            {
                string ownMarker = $"{savPath}.p{selfPid}.use";
                if (System.IO.File.Exists(ownMarker))
                    System.IO.File.Delete(ownMarker);
            }
            catch { }

            bool otherLiveLease = false;
            try
            {
                string dir = System.IO.Path.GetDirectoryName(savPath);
                string file = System.IO.Path.GetFileName(savPath);
                if (!string.IsNullOrEmpty(dir) && System.IO.Directory.Exists(dir) && !string.IsNullOrEmpty(file))
                {
                    foreach (string markerPath in System.IO.Directory.GetFiles(dir, file + ".p*.use"))
                    {
                        string markerName = System.IO.Path.GetFileName(markerPath);
                        int pIdx = markerName.LastIndexOf(".p", StringComparison.OrdinalIgnoreCase);
                        int useIdx = markerName.EndsWith(".use", StringComparison.OrdinalIgnoreCase)
                            ? markerName.Length - 4
                            : -1;
                        if (pIdx >= 0 && useIdx > pIdx + 2
                            && int.TryParse(markerName.Substring(pIdx + 2, useIdx - (pIdx + 2)), out int ownerPid))
                        {
                            if (ownerPid != selfPid && IsProcessAlive(ownerPid))
                            {
                                otherLiveLease = true;
                                continue;
                            }
                        }
                        try { System.IO.File.Delete(markerPath); } catch { }
                    }
                }
            }
            catch { }

            if (!otherLiveLease)
                TryDeleteSnapshotPair(savPath);
        }

        private static bool IsProcessAlive(int pid)
        {
            if (pid <= 0) return false;
            try
            {
                var proc = System.Diagnostics.Process.GetProcessById(pid);
                return proc != null && !proc.HasExited;
            }
            catch
            {
                return false;
            }
        }

        private static void SweepOrphanedTempSnapshotsOnce()
        {
            lock (_tempSnapLock)
            {
                if (_staleSavesTempSwept) return;
                _staleSavesTempSwept = true;
            }
            SweepOrphanedTempSnapshotsInDirectory(GetSnapshotDirectory());
        }

        public static void SweepOrphanedTempSnapshotsInDirectory(string dir)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(dir) || !System.IO.Directory.Exists(dir)) return;
                int selfPid = 0;
                try { selfPid = System.Diagnostics.Process.GetCurrentProcess().Id; } catch { }
                DateTime staleCutoffUtc = DateTime.UtcNow.AddSeconds(-30);

                // First clean dead-PID .use markers.
                foreach (string markerPath in System.IO.Directory.GetFiles(dir, TempSnapshotStemPrefix + "*.zxsav.p*.use"))
                {
                    string markerName = System.IO.Path.GetFileName(markerPath);
                    int pIdx = markerName.LastIndexOf(".p", StringComparison.OrdinalIgnoreCase);
                    int useIdx = markerName.EndsWith(".use", StringComparison.OrdinalIgnoreCase) ? markerName.Length - 4 : -1;
                    if (pIdx >= 0 && useIdx > pIdx + 2
                        && int.TryParse(markerName.Substring(pIdx + 2, useIdx - (pIdx + 2)), out int ownerPid))
                    {
                        if (ownerPid == selfPid || IsProcessAlive(ownerPid))
                            continue;
                    }
                    try { System.IO.File.Delete(markerPath); } catch { }
                }

                // Then remove orphaned transient .zxsav / .zxcheck files from dead PIDs (never touch any non-temp file).
                foreach (string file in System.IO.Directory.GetFiles(dir, TempSnapshotStemPrefix + "*"))
                {
                    string ext = System.IO.Path.GetExtension(file);
                    if (!string.Equals(ext, ".zxsav", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(ext, ".zxcheck", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string savFile = System.IO.Path.ChangeExtension(file, ".zxsav");
                    string savName = System.IO.Path.GetFileName(savFile);
                    bool hasLiveLease = System.IO.Directory.GetFiles(dir, savName + ".p*.use").Length > 0;
                    if (hasLiveLease) continue;

                    string stem = System.IO.Path.GetFileNameWithoutExtension(file);
                    bool ownerAlive = false;
                    int pMarker = stem.IndexOf("_p", StringComparison.OrdinalIgnoreCase);
                    if (pMarker >= 0)
                    {
                        int nextUnderscore = stem.IndexOf('_', pMarker + 2);
                        string pidSlice = nextUnderscore > pMarker + 2
                            ? stem.Substring(pMarker + 2, nextUnderscore - (pMarker + 2))
                            : stem.Substring(pMarker + 2);
                        if (int.TryParse(pidSlice, out int pid))
                            ownerAlive = (pid == selfPid) || IsProcessAlive(pid);
                    }

                    if (!ownerAlive)
                    {
                        try
                        {
                            var lastWrite = System.IO.File.GetLastWriteTimeUtc(file);
                            if (lastWrite <= staleCutoffUtc || pMarker >= 0)
                                System.IO.File.Delete(file);
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        public static bool EnterTestCampaignHubAsync(int researchPoints = 200, bool unlockAllResearch = false, string completedMissionIdsCsv = null)
        {
            string savPath = null;
            try
            {
                if (TypeZXGame == null || _typeZXGameState == null)
                    return false;
                if (!TryGetLoadedCampaigns(out Assembly gameAsm, out IList campaigns, out Type typeCampaign, out Type typeCampaignState, out Type typeMission))
                    return false;
                if (!TryFindCampaignMission(campaigns, typeCampaign, typeMission, string.Empty, requireColonyWhenEmpty: true,
                    out string campaignId, out object chosenMission, out string missionId, out _, out _))
                    return false;

                UI.CoopLobbyWindow.ForceHideWithoutStopping();
                CloseAllModalsSafe();
                PrepareForProgrammaticLoad();

                if (Sync.CoopSessionManager.IsSessionActive && Sync.CoopSessionManager.Transport != null && Sync.CoopSessionManager.Transport.IsHost)
                {
                    Sync.CoopSessionManager.SetHostLaunchIntent(Sync.HostLaunchKind.NewCampaign);
                    Sync.CoopSessionManager.SetHostRoomPhase(Sync.LobbyRoomPhase.HostSelectingMenu, Loc.Wire("hint.host_campaign_hub"));
                }

                object gameState = Activator.CreateInstance(_typeZXGameState, "coop_test_campaign_hub");
                AccessTools.Property(_typeZXGameState, "GameMode")?.SetValue(gameState, ZXGameModeType.Campaign);
                AccessTools.Property(_typeZXGameState, "ChallengeType")?.SetValue(gameState, ZXGameChallengeType.Default);
                AccessTools.Method(_typeZXGameState, ObfuscatedSymbols.Method_ZXGameState_SetCurrent, new[] { _typeZXGameState })
                    ?.Invoke(null, new object[] { gameState });

                if (!TryAttachTestCampaignState(gameAsm, gameState, typeCampaignState, campaignId, missionId, chosenMission, unlockAllResearch, "coop_test_campaign"))
                    return false;

                object cs = CurrentCampaignStateObject;
                if (cs != null)
                {
                    cs.GetType().GetProperty("ID", BindingFlags.Public | BindingFlags.Instance)?.SetValue(cs, "coop_test_campaign_hub");
                    cs.GetType().GetProperty("UserName", BindingFlags.Public | BindingFlags.Instance)?.SetValue(cs, "CoopTestCampaign");
                    cs.GetType().GetProperty("IDCurrentMission", BindingFlags.Public | BindingFlags.Instance)?.SetValue(cs, null);
                    cs.GetType().GetProperty("IDHero", BindingFlags.Public | BindingFlags.Instance)?.SetValue(cs, "HA");
                    cs.GetType().GetProperty("IsHeroChosen", BindingFlags.Public | BindingFlags.Instance)?.SetValue(cs, true);
                    cs.GetType().GetProperty("DifficultyWindowDisplayed", BindingFlags.Public | BindingFlags.Instance)?.SetValue(cs, true);
                    cs.GetType().GetProperty("ResearchPoints", BindingFlags.Public | BindingFlags.Instance)?.SetValue(cs, researchPoints);
                    cs.GetType().GetProperty("EmpirePoints", BindingFlags.Public | BindingFlags.Instance)?.SetValue(cs, 300);
                    SeedTestCompletedMissionsForTestHub(cs, completedMissionIdsCsv);
                    _methodCampaignStateUnlockRefresh?.Invoke(cs, null);
                    _methodCampaignStateEntitiesRefresh?.Invoke(cs, null);
                }
                AccessTools.Property(_typeZXGameState, "LevelState")?.SetValue(gameState, null);

                savPath = CreateUniqueTempSnapshotSavPath("testhub");
                AcquireTempSnapshotUseMarker(savPath);
                Sync.CampaignHubSyncManager.TrackPendingTestHubTempPath(savPath);
                WriteSaveFile(savPath);
                LoadSaveFileAndEnter(savPath);
                Sync.CoopSessionManager.NotifyExternalLoadStarted();
                KickLoadingFade(700.0);
                return true;
            }
            catch (Exception ex)
            {
                ReleaseAndDeleteTempSnapshot(savPath);
                Sync.CampaignHubSyncManager.TrackPendingTestHubTempPath(null);
                ModLogger.Error("[GameBridge] EnterTestCampaignHubAsync failed", ex);
                return false;
            }
        }

        public static bool LaunchMissionFromCampaignHub(string missionQuery)
        {
            try
            {
                object cs = CurrentCampaignStateObject;
                if (cs == null || !IsInCampaignHub || TypeZXGame == null || TypeZXSystemGameLevel == null || _mInitLevel == null)
                    return false;

                if (!TryGetLoadedCampaigns(out _, out IList campaigns, out Type typeCampaign, out _, out Type typeMission))
                    return false;
                if (!TryFindCampaignMission(campaigns, typeCampaign, typeMission, missionQuery ?? string.Empty, requireColonyWhenEmpty: true,
                    out _, out object chosenMission, out string missionId, out string missionName, out _))
                    return false;

                DXLevel missionMap = AccessTools.Property(typeMission, "Map")?.GetValue(chosenMission) as DXLevel;
                if (missionMap == null) return false;

                CloseAllModalsSafe();
                PrepareForProgrammaticLoad();

                var game = ZXGameInstance;
                var asyncTransitionMethod = AccessTools.Method(
                    TypeZXGame,
                    ObfuscatedSymbols.Method_ZXGame_AsyncTransition,
                    new[] { typeof(int), typeof(Action), typeof(Action), typeof(List<string>), typeof(bool) });
                if (asyncTransitionMethod == null) return false;

                MethodInfo loadGeneric = null;
                foreach (var m in typeof(DXSystem).GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (m.Name == "Load" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1)
                    {
                        loadGeneric = m.MakeGenericMethod(TypeZXSystemGameLevel);
                        break;
                    }
                }

                object newSys = null;
                Action workerAction = () =>
                {
                    try
                    {
                        newSys = loadGeneric?.Invoke(null, new object[] { false });
                        AccessTools.Property(TypeZXGame, "CurrentGameSystem")?.SetValue(game, newSys);
                        cs.GetType().GetProperty("IDCurrentMission", BindingFlags.Public | BindingFlags.Instance)?.SetValue(cs, missionId);
                        _methodCampaignStateSetLastMission?.Invoke(cs, new object[] { chosenMission });
                        _mInitLevel.Invoke(newSys, new object[] { missionMap });
                    }
                    catch (Exception ex)
                    {
                        ModLogger.Error("[GameBridge] LaunchMissionFromCampaignHub worker failed", ex);
                    }
                };

                Action finishAction = () =>
                {
                    try
                    {
                        if (newSys != null)
                        {
                            _methodLevelSysEnterGameView?.Invoke(newSys, Type.EmptyTypes);
                            ClearLoadingFadeOverlay();
                            ClearWaitCursor();
                            if (game != null) game.Paused = true;
                        }
                    }
                    catch (Exception ex)
                    {
                        ModLogger.Error("[GameBridge] LaunchMissionFromCampaignHub finish failed", ex);
                    }
                };

                ModLogger.Info($"[GameBridge] LaunchMissionFromCampaignHub: starting mission {missionId} ({missionName})...");
                asyncTransitionMethod.Invoke(game, new object[] { 8, workerAction, finishAction, null, true });
                Sync.CoopSessionManager.NotifyExternalLoadStarted();
                KickLoadingFade(700.0);
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Error("[GameBridge] LaunchMissionFromCampaignHub failed", ex);
                return false;
            }
        }

        public static bool TryBuyOrRefundResearch(string researchId, bool refund)
        {
            try
            {
                object cs = CurrentCampaignStateObject;
                if (cs == null || string.IsNullOrEmpty(researchId)) return false;

                if (!refund && string.Equals(researchId, "auto", StringComparison.OrdinalIgnoreCase) && TypeZXResearch != null)
                {
                    int rp = Convert.ToInt32(cs.GetType().GetProperty("ResearchPoints", BindingFlags.Public | BindingFlags.Instance)?.GetValue(cs) ?? 0);
                    var unlocked = cs.GetType().GetProperty("IDResearchUnlocked", BindingFlags.Public | BindingFlags.Instance)?.GetValue(cs) as IList;
                    Type dictType = typeof(Dictionary<,>).MakeGenericType(typeof(string), TypeZXResearch);
                    foreach (FieldInfo f in TypeZXResearch.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                    {
                        if (f.FieldType != dictType) continue;
                        if (f.GetValue(null) is IDictionary dict)
                        {
                            PropertyInfo pCost = TypeZXResearch.GetProperty("Cost", BindingFlags.Public | BindingFlags.Instance);
                            foreach (DictionaryEntry de in dict)
                            {
                                string k = de.Key as string;
                                if (string.IsNullOrEmpty(k) || (unlocked != null && unlocked.Contains(k))) continue;
                                int cost = Convert.ToInt32(pCost?.GetValue(de.Value) ?? 999999);
                                if (cost > 0 && cost <= rp)
                                {
                                    researchId = k;
                                    break;
                                }
                            }
                        }
                        break;
                    }
                    if (string.Equals(researchId, "auto", StringComparison.OrdinalIgnoreCase))
                        return false;
                }

                MethodInfo m = refund ? _methodCampaignStateRefundResearch : _methodCampaignStateBuyResearch;
                if (m == null) return false;
                m.Invoke(cs, new object[] { researchId });
                var recent = cs.GetType().GetProperty("IDResearchsRecentUnlocked", BindingFlags.Public | BindingFlags.Instance)?.GetValue(cs) as IList;
                if (recent != null && !refund && !recent.Contains(researchId))
                    recent.Add(researchId);
                RefreshCampaignHubVisuals();
                return true;
            }
            catch { return false; }
        }

        public static bool TrySetCampaignDifficulty(int difficultyValue)
        {
            try
            {
                object cs = CurrentCampaignStateObject;
                if (cs == null) return false;
                var p = cs.GetType().GetProperty("DefaultDifficultyType", BindingFlags.Public | BindingFlags.Instance);
                if (p == null) return false;
                p.SetValue(cs, Enum.ToObject(p.PropertyType, difficultyValue));
                Sync.CampaignHubSyncManager.MarkHostConfigDirty();
                return true;
            }
            catch { return false; }
        }
    }
}
