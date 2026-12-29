using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using ZX;

namespace TABCoopMod.Core
{
    public static partial class GameBridge
    {
        // ====================================================================
        // 32. Universal Custom Level Scripts, Popups & Author SDK Bindings
        // ====================================================================
        // TypeZXMessageBoxHelper, TypeZXWindow, TypeZXWindowMessage, TypeZXSystemMainMenu
        // are declared & populated in GameBridge.01_BindingsAndInit.cs.
        public static Type TypeZXScript { get; private set; }
        public static Type TypeZXAction { get; private set; }
        public static Type TypeZXActionBlock { get; private set; }
        public static Type TypeZXActionChooseOption { get; private set; }
        public static Type TypeZXActionRandom { get; private set; }
        public static Type TypeZXActionShowWindow { get; private set; }
        public static Type TypeZXActionGiveResources { get; private set; }
        public static Type TypeZXActionGiveEntitiesAsBonus { get; private set; }
        public static Type TypeZXActionGrantTechnology { get; private set; }
        public static Type TypeZXActionGenerateUnits { get; private set; }
        public static Type TypeZXActionInfectRandomHouses { get; private set; }
        public static Type TypeZXActionGenericCode { get; private set; }
        public static Type TypeZXActionLoop { get; private set; }
        public static Type TypeZXCompiler { get; private set; }
        public static Type TypeZXCodeVariablesAndFunctions { get; private set; }
        public static Type TypeZXUserVariable { get; private set; }
        public static Type TypeZXResourcesPack { get; private set; }
        public static Type TypeZXEntityBonusPack { get; private set; }
        public static Type TypeZXCustomCommand { get; private set; }
        public static Type TypeZXCustomCommandInfo { get; private set; }
        public static Type TypeCNameID { get; private set; }
        public static Type TypeCScriptOnEnter { get; private set; }
        public static Type TypeZXActionPlaySound { get; private set; }

        private static MethodInfo _mZxGameGetCustomLevelString;
        private static FieldInfo _fZxGameLastCustomStringsFile;
        private static MethodInfo _mLevelSysProcessLevelEvents;
        private static MethodInfo _mMsgBoxAskForOption;
        private static MethodInfo _mMsgBoxShowWindowMsg;
        private static MethodInfo _mMsgBoxGiveResources;
        private static MethodInfo _mMsgBoxGiveBonusEntities;
        private static MethodInfo _mMsgBoxGiveBonusTechs;
        private static MethodInfo _mZxWindowHide;
        private static MethodInfo _mZxWindowShow;
        private static MethodInfo _mZxScriptExecute;
        private static FieldInfo _fZxScriptCurrent;
        private static MethodInfo _mZxActionExecute;
        private static MethodInfo _mZxActionToOptionString;
        private static MethodInfo _mZxActionGetParentData;
        private static MethodInfo _mZxCompilerExecuteCode;
        private static MethodInfo _mZxCompilerEvaluateCondition;
        private static MethodInfo _mZxCompilerProcessText;
        private static MethodInfo _mResourcesPackAddToColony;
        private static MethodInfo _mEntityBonusPackAddToColony;
        private static MethodInfo _mCodeVarsLog;
        private static MethodInfo _mCodeVarsGiveGold;
        private static MethodInfo _mCodeVarsGiveWood;
        private static MethodInfo _mCodeVarsGiveStone;
        private static MethodInfo _mCodeVarsGiveIron;
        private static MethodInfo _mCodeVarsGiveOil;
        private static MethodInfo _mCodeVarsGiveEntities;
        private static Type _typeZxSystemBuilder;
        private static MethodInfo _mZxSystemBuilderCurrent;
        private static MethodInfo _mZxSystemBuilderNotifyResearch;

        private static PropertyInfo _pFileInfoContentPath;
        private static PropertyInfo _pFileInfoFileName;
        private static PropertyInfo _pFileInfoSteamId;
        private static PropertyInfo _pFileInfoTitle;
        private static PropertyInfo _pExtForceRandomGen;
        private static PropertyInfo _pExtAllowMayors;
        private static PropertyInfo _pExtGoalColonists;
        private static PropertyInfo _pExtGoalSurviveLastSwarm;
        private static PropertyInfo _pExtScriptOnGameStart;
        private static PropertyInfo _pExtScriptOnGameWon;
        private static PropertyInfo _pExtScriptOnGameLost;
        private static PropertyInfo _pExtUserVariables;
        private static PropertyInfo _pExtLevelEvents;
        private static PropertyInfo _pExtCustomCcCmd;
        private static PropertyInfo _pExtImageFile;
        private static PropertyInfo _pScriptActions;
        private static PropertyInfo _pScriptAllActions;
        private static PropertyInfo _pScriptIsEmpty;
        private static PropertyInfo _pActionActions;
        private static PropertyInfo _pActionExecutableActions;
        private static PropertyInfo _pActionConditionCode;
        private static PropertyInfo _pActionSourceCode;
        private static PropertyInfo _pChooseOptionMsg;
        private static PropertyInfo _pShowWindowMsg;
        private static PropertyInfo _pGiveResourcesShowWin;
        private static PropertyInfo _pGiveResourcesMsg;
        private static PropertyInfo _pGiveResourcesPack;
        private static PropertyInfo _pGiveResourcesExceedPickable;
        private static PropertyInfo _pGiveBonusShowWin;
        private static PropertyInfo _pGiveBonusMsg;
        private static PropertyInfo _pGiveBonusPack;
        private static PropertyInfo _pGrantTechShowWin;
        private static PropertyInfo _pGrantTechMsg;
        private static PropertyInfo _pGrantTechList;
        private static PropertyInfo _pGenUnitsGenerators;
        private static PropertyInfo _pGenUnitsPack;
        private static PropertyInfo _pInfectHousesCount;
        private static PropertyInfo _pWinMsgImageFile;
        private static PropertyInfo _pWinMsgCustomSoundFile;
        private static PropertyInfo _pWinMsgTitle;
        private static PropertyInfo _pWinMsgText;
        private static PropertyInfo _pUserVarName;
        private static PropertyInfo _pUserVarInitialValue;
        private static PropertyInfo _pUserVarCommentsText;
        private static PropertyInfo _pCustomCmdInfo;
        private static PropertyInfo _pCustomCmdInfoId;
        private static PropertyInfo _pCustomCmdInfoScript;
        private static PropertyInfo _pActionCanExecute;
        private static PropertyInfo _pCNameIdNameId;
        private static PropertyInfo _pNeutralJoinableScriptOnJoin;
        private static PropertyInfo _pScriptOnEnterConfig;
        private static PropertyInfo _pScriptOnEnterConfigScript;
        private static PropertyInfo _pPlaySoundCustomFile;
        private static PropertyInfo _pLevelStateCustomLevelFileInfo;
        private static PropertyInfo _pLevelStateScriptVariables;
        private static PropertyInfo _pLevelStateLevelEvents;
        private static PropertyInfo _pLevelStateBonusTemplates;
        private static PropertyInfo _pLevelStateColonyDays;
        private static PropertyInfo _pLevelStateGameTimeInt;
        private static PropertyInfo _pModFileCustomDifficulty;
        private static PropertyInfo _pModFileCustomInfectedPop;
        private static PropertyInfo _pModFileId;

        internal static void ResolveAndCheckCustomLevelBindings(Action<object, string> check)
        {
            TypeZXScript = GameAssembly.GetType("ZX.Editor.ZXScript");
            TypeZXAction = GameAssembly.GetType("ZX.Editor.ZXAction");
            TypeZXActionBlock = GameAssembly.GetType("ZX.Editor.ZXAction_Block");
            TypeZXActionChooseOption = GameAssembly.GetType("ZX.Editor.ZXAction_ChooseOption");
            TypeZXActionRandom = GameAssembly.GetType("ZX.Editor.ZXAction_Random");
            TypeZXActionShowWindow = GameAssembly.GetType("ZX.Editor.ZXAction_ShowWindow");
            TypeZXActionGiveResources = GameAssembly.GetType("ZX.Editor.ZXAction_GiveResources");
            TypeZXActionGiveEntitiesAsBonus = GameAssembly.GetType("ZX.Editor.ZXAction_GiveEnitiesAsBonus");
            TypeZXActionGrantTechnology = GameAssembly.GetType("ZX.Editor.ZXAction_GrantTechnology");
            TypeZXActionGenerateUnits = GameAssembly.GetType("ZX.Editor.ZXAction_GenerateUnits");
            TypeZXActionInfectRandomHouses = GameAssembly.GetType("ZX.Editor.ZXAction_InfectRandomHouses");
            TypeZXActionGenericCode = GameAssembly.GetType("ZX.Editor.ZXAction_GenericCode");
            TypeZXActionLoop = GameAssembly.GetType("ZX.Editor.ZXAction_Loop");
            TypeZXCompiler = GameAssembly.GetType("ZX.Editor.ZXCompiler");
            TypeZXCodeVariablesAndFunctions = GameAssembly.GetType("ZX.Editor.ZXCodeVariablesAndFunctions");
            TypeZXUserVariable = GameAssembly.GetType("ZX.Editor.ZXUserVariable");
            TypeZXResourcesPack = GameAssembly.GetType("ZX.Editor.ZXResourcesPack");
            TypeZXEntityBonusPack = GameAssembly.GetType("ZX.Editor.ZXEntityBonusPack");
            TypeZXCustomCommand = GameAssembly.GetType("ZX.Commands.ZXCustomCommand");
            TypeZXCustomCommandInfo = GameAssembly.GetType("ZX.Commands.ZXCustomCommandInfo");
            TypeCNameID = GameAssembly.GetType("ZX.Components.CNameID");
            TypeCScriptOnEnter = GameAssembly.GetType("ZX.Components.CScriptOnEnter");
            TypeZXActionPlaySound = GameAssembly.GetType("ZX.Editor.ZXAction_PlaySound");

            _mZxGameGetCustomLevelString = TypeZXGame != null
                ? AccessTools.Method(TypeZXGame, ObfuscatedSymbols.Method_ZXGame_GetCustomLevelString, new[] { typeof(string) })
                : null;
            _fZxGameLastCustomStringsFile = TypeZXGame != null
                ? AccessTools.Field(TypeZXGame, ObfuscatedSymbols.Field_ZXGame_LastCustomStringsFile)
                : null;
            _mLevelSysProcessLevelEvents = TypeZXSystemGameLevel != null
                ? AccessTools.Method(TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_ProcessLevelEvents, Type.EmptyTypes)
                : null;

            if (TypeZXMessageBoxHelper != null && TypeZXWindowMessage != null)
            {
                _mMsgBoxAskForOption = AccessTools.Method(
                    TypeZXMessageBoxHelper,
                    ObfuscatedSymbols.Method_MsgBox_AskForOption,
                    new[] { typeof(bool), TypeZXWindowMessage, typeof(Action<int>), typeof(Action), typeof(string[]) });
                _mMsgBoxShowWindowMsg = AccessTools.Method(
                    TypeZXMessageBoxHelper,
                    ObfuscatedSymbols.Method_MsgBox_ShowWindowMsg,
                    new[] { TypeZXWindowMessage, typeof(Action) });
                if (TypeZXResourcesPack != null)
                {
                    _mMsgBoxGiveResources = AccessTools.Method(
                        TypeZXMessageBoxHelper,
                        ObfuscatedSymbols.Method_MsgBox_GiveResources,
                        new[] { TypeZXResourcesPack, TypeZXWindowMessage, typeof(Action), typeof(bool) });
                }
                if (TypeZXEntityBonusPack != null)
                {
                    _mMsgBoxGiveBonusEntities = AccessTools.Method(
                        TypeZXMessageBoxHelper,
                        ObfuscatedSymbols.Method_MsgBox_GiveBonusEntities,
                        new[] { TypeZXWindowMessage, TypeZXEntityBonusPack, typeof(Action) });
                }
                if (TypeZXCommand != null)
                {
                    Type listCmdType = typeof(List<>).MakeGenericType(TypeZXCommand);
                    _mMsgBoxGiveBonusTechs = AccessTools.Method(
                        TypeZXMessageBoxHelper,
                        ObfuscatedSymbols.Method_MsgBox_GiveBonusTechs,
                        new[] { TypeZXWindowMessage, listCmdType, typeof(Action) });
                }
            }

            _mZxWindowHide = TypeZXWindow != null
                ? AccessTools.Method(TypeZXWindow, ObfuscatedSymbols.Method_ZXWindow_Hide, new[] { typeof(Action) })
                : null;
            Type tWinAnim = GameAssembly.GetType("ZX.ZXWindowAnimationType");
            _mZxWindowShow = TypeZXWindow != null
                ? (tWinAnim != null
                    ? AccessTools.Method(TypeZXWindow, ObfuscatedSymbols.Method_ZXWindow_Show, new[] { typeof(Action), tWinAnim })
                    : AccessTools.Method(TypeZXWindow, ObfuscatedSymbols.Method_ZXWindow_Show))
                : null;

            if (TypeZXScript != null)
            {
                _mZxScriptExecute = AccessTools.Method(TypeZXScript, ObfuscatedSymbols.Method_ZXScript_Execute, new[] { typeof(Action) });
                _fZxScriptCurrent = AccessTools.Field(TypeZXScript, ObfuscatedSymbols.Field_ZXScript_Current);
                _pScriptActions = AccessTools.Property(TypeZXScript, "Actions");
                _pScriptAllActions = AccessTools.Property(TypeZXScript, "AllActions");
                _pScriptIsEmpty = AccessTools.Property(TypeZXScript, "IsEmpty");
            }

            if (TypeZXAction != null)
            {
                _mZxActionExecute = AccessTools.Method(TypeZXAction, ObfuscatedSymbols.Method_ZXAction_Execute, new[] { typeof(Action) });
                _mZxActionToOptionString = AccessTools.Method(TypeZXAction, ObfuscatedSymbols.Method_ZXAction_ToOptionString, Type.EmptyTypes);
                _mZxActionGetParentData = AccessTools.Method(TypeZXAction, ObfuscatedSymbols.Method_ZXAction_GetParentData);
                _pActionActions = AccessTools.Property(TypeZXAction, "Actions");
                _pActionExecutableActions = AccessTools.Property(TypeZXAction, "ExecutableActions");
                _pActionConditionCode = AccessTools.Property(TypeZXAction, "Condition_ZXCode");
                _pActionSourceCode = AccessTools.Property(TypeZXAction, "Source_ZXCode");
                _pActionCanExecute = AccessTools.Property(TypeZXAction, "CanExecute");
            }

            if (TypeZXCompiler != null)
            {
                _mZxCompilerExecuteCode = AccessTools.Method(TypeZXCompiler, ObfuscatedSymbols.Method_ZXCompiler_ExecuteCode, new[] { typeof(string) });
                _mZxCompilerEvaluateCondition = AccessTools.Method(TypeZXCompiler, ObfuscatedSymbols.Method_ZXCompiler_EvaluateCondition, new[] { typeof(string) });
                _mZxCompilerProcessText = AccessTools.Method(TypeZXCompiler, ObfuscatedSymbols.Method_ZXCompiler_ProcessText, new[] { typeof(string) });
            }

            _mResourcesPackAddToColony = TypeZXResourcesPack != null
                ? AccessTools.Method(TypeZXResourcesPack, ObfuscatedSymbols.Method_ResourcesPack_AddToColony, new[] { typeof(bool) })
                : null;
            _mEntityBonusPackAddToColony = TypeZXEntityBonusPack != null
                ? AccessTools.Method(TypeZXEntityBonusPack, ObfuscatedSymbols.Method_EntityBonusPack_AddToColony, Type.EmptyTypes)
                : null;

            if (TypeZXCodeVariablesAndFunctions != null)
            {
                _mCodeVarsLog = AccessTools.Method(TypeZXCodeVariablesAndFunctions, "Log", new[] { typeof(string) });
                _mCodeVarsGiveGold = AccessTools.Method(TypeZXCodeVariablesAndFunctions, "GiveGold", new[] { typeof(int) });
                _mCodeVarsGiveWood = AccessTools.Method(TypeZXCodeVariablesAndFunctions, "GiveWood", new[] { typeof(int) });
                _mCodeVarsGiveStone = AccessTools.Method(TypeZXCodeVariablesAndFunctions, "GiveStone", new[] { typeof(int) });
                _mCodeVarsGiveIron = AccessTools.Method(TypeZXCodeVariablesAndFunctions, "GiveIron", new[] { typeof(int) });
                _mCodeVarsGiveOil = AccessTools.Method(TypeZXCodeVariablesAndFunctions, "GiveOil", new[] { typeof(int) });
                _mCodeVarsGiveEntities = AccessTools.Method(TypeZXCodeVariablesAndFunctions, "GiveEntities", new[] { typeof(string), typeof(int) });
            }

            _pFileInfoContentPath = TypeZXFileInfo?.GetProperty("ContentPath", BindingFlags.Public | BindingFlags.Instance);
            _pFileInfoFileName = TypeZXFileInfo?.GetProperty("FileName", BindingFlags.Public | BindingFlags.Instance);
            _pFileInfoSteamId = TypeZXFileInfo?.GetProperty("SteamID", BindingFlags.Public | BindingFlags.Instance);
            _pFileInfoTitle = TypeZXFileInfo?.GetProperty("Title", BindingFlags.Public | BindingFlags.Instance);

            if (_typeZXLevelExtension != null)
            {
                _pExtForceRandomGen = _typeZXLevelExtension.GetProperty("ForceRandomGeneration", BindingFlags.Public | BindingFlags.Instance);
                _pExtAllowMayors = _typeZXLevelExtension.GetProperty("AllowMayors", BindingFlags.Public | BindingFlags.Instance);
                _pExtGoalColonists = _typeZXLevelExtension.GetProperty("GoalColonists", BindingFlags.Public | BindingFlags.Instance);
                _pExtGoalSurviveLastSwarm = _typeZXLevelExtension.GetProperty("GoalSurviveLastSwarm", BindingFlags.Public | BindingFlags.Instance);
                _pExtScriptOnGameStart = _typeZXLevelExtension.GetProperty("ScriptOnGameStart", BindingFlags.Public | BindingFlags.Instance);
                _pExtScriptOnGameWon = _typeZXLevelExtension.GetProperty("ScriptOnGameWon", BindingFlags.Public | BindingFlags.Instance);
                _pExtScriptOnGameLost = _typeZXLevelExtension.GetProperty("ScriptOnGameLost", BindingFlags.Public | BindingFlags.Instance);
                _pExtUserVariables = _typeZXLevelExtension.GetProperty("UserVariables", BindingFlags.Public | BindingFlags.Instance);
                _pExtLevelEvents = _typeZXLevelExtension.GetProperty("LevelEvents", BindingFlags.Public | BindingFlags.Instance);
                _pExtCustomCcCmd = _typeZXLevelExtension.GetProperty("CustomCommandCenterCommand", BindingFlags.Public | BindingFlags.Instance);
                _pExtImageFile = _typeZXLevelExtension.GetProperty("ImageFile", BindingFlags.Public | BindingFlags.Instance);
            }

            _pChooseOptionMsg = TypeZXActionChooseOption?.GetProperty("WindowMessage", BindingFlags.Public | BindingFlags.Instance);
            _pShowWindowMsg = TypeZXActionShowWindow?.GetProperty("WindowMessage", BindingFlags.Public | BindingFlags.Instance);
            _pGiveResourcesShowWin = TypeZXActionGiveResources?.GetProperty("ShowWindow", BindingFlags.Public | BindingFlags.Instance);
            _pGiveResourcesMsg = TypeZXActionGiveResources?.GetProperty("WindowMessage", BindingFlags.Public | BindingFlags.Instance);
            _pGiveResourcesPack = TypeZXActionGiveResources?.GetProperty("ResourcesPack", BindingFlags.Public | BindingFlags.Instance);
            _pGiveResourcesExceedPickable = TypeZXActionGiveResources?.GetProperty("AddExcedingAsPickableResources", BindingFlags.Public | BindingFlags.Instance);
            _pGiveBonusShowWin = TypeZXActionGiveEntitiesAsBonus?.GetProperty("ShowWindow", BindingFlags.Public | BindingFlags.Instance);
            _pGiveBonusMsg = TypeZXActionGiveEntitiesAsBonus?.GetProperty("WindowMessage", BindingFlags.Public | BindingFlags.Instance);
            _pGiveBonusPack = TypeZXActionGiveEntitiesAsBonus?.GetProperty("EntityBonusPack", BindingFlags.Public | BindingFlags.Instance);
            _pGrantTechShowWin = TypeZXActionGrantTechnology?.GetProperty("ShowWindow", BindingFlags.Public | BindingFlags.Instance);
            _pGrantTechMsg = TypeZXActionGrantTechnology?.GetProperty("WindowMessage", BindingFlags.Public | BindingFlags.Instance);
            _pGrantTechList = TypeZXActionGrantTechnology?.GetProperty("Technologies", BindingFlags.Public | BindingFlags.Instance);
            _pGenUnitsGenerators = TypeZXActionGenerateUnits?.GetProperty("Generators", BindingFlags.Public | BindingFlags.Instance);
            _pGenUnitsPack = TypeZXActionGenerateUnits?.GetProperty("UnitsGenerationPack", BindingFlags.Public | BindingFlags.Instance);
            _pInfectHousesCount = TypeZXActionInfectRandomHouses?.GetProperty("NDwellings", BindingFlags.Public | BindingFlags.Instance);

            if (TypeZXWindowMessage != null)
            {
                _pWinMsgImageFile = TypeZXWindowMessage.GetProperty("ImageFile", BindingFlags.Public | BindingFlags.Instance);
                _pWinMsgCustomSoundFile = TypeZXWindowMessage.GetProperty("CustomSoundFile", BindingFlags.Public | BindingFlags.Instance);
                _pWinMsgTitle = TypeZXWindowMessage.GetProperty("Title", BindingFlags.Public | BindingFlags.Instance);
                _pWinMsgText = TypeZXWindowMessage.GetProperty("Text", BindingFlags.Public | BindingFlags.Instance);
            }

            if (TypeZXUserVariable != null)
            {
                _pUserVarName = TypeZXUserVariable.GetProperty("Name", BindingFlags.Public | BindingFlags.Instance);
                _pUserVarInitialValue = TypeZXUserVariable.GetProperty("InitialValue", BindingFlags.Public | BindingFlags.Instance);
                _pUserVarCommentsText = TypeZXUserVariable.GetProperty("CommentsText", BindingFlags.Public | BindingFlags.Instance);
            }

            _pCustomCmdInfo = TypeZXCustomCommand?.GetProperty("Info", BindingFlags.Public | BindingFlags.Instance);
            _pCustomCmdInfoId = TypeZXCustomCommandInfo?.GetProperty("ID", BindingFlags.Public | BindingFlags.Instance);
            _pCustomCmdInfoScript = TypeZXCustomCommandInfo?.GetProperty("Script", BindingFlags.Public | BindingFlags.Instance);
            _pCNameIdNameId = TypeCNameID?.GetProperty("NameID", BindingFlags.Public | BindingFlags.Instance);
            _pNeutralJoinableScriptOnJoin = TypeCNeutralJoinable?.GetProperty("ScriptOnJoin", BindingFlags.Public | BindingFlags.Instance);
            _pScriptOnEnterConfig = TypeCScriptOnEnter?.GetProperty("Configuration", BindingFlags.Public | BindingFlags.Instance);
            _pScriptOnEnterConfigScript = _pScriptOnEnterConfig?.PropertyType?.GetProperty("Script", BindingFlags.Public | BindingFlags.Instance);
            _pPlaySoundCustomFile = TypeZXActionPlaySound?.GetProperty("CustomSoundFile", BindingFlags.Public | BindingFlags.Instance);

            _pLevelStateCustomLevelFileInfo = typeof(ZXLevelState).GetProperty("CustomLevelFileInfo", BindingFlags.Public | BindingFlags.Instance);
            _pLevelStateScriptVariables = typeof(ZXLevelState).GetProperty("ScriptVariables", BindingFlags.Public | BindingFlags.Instance);
            _pLevelStateLevelEvents = typeof(ZXLevelState).GetProperty("LevelEvents", BindingFlags.Public | BindingFlags.Instance);
            _pLevelStateBonusTemplates = typeof(ZXLevelState).GetProperty("BonusEntityTemplates", BindingFlags.Public | BindingFlags.Instance);
            _pLevelStateColonyDays = typeof(ZXLevelState).GetProperty("ColonyDays", BindingFlags.Public | BindingFlags.Instance);
            _pLevelStateGameTimeInt = typeof(ZXLevelState).GetProperty("GameTimeInt", BindingFlags.Public | BindingFlags.Instance);
            _pModFileCustomDifficulty = TypeZXModFileCustomLevel?.GetProperty("Difficulty", BindingFlags.Public | BindingFlags.Instance);
            _pModFileCustomInfectedPop = TypeZXModFileCustomLevel?.GetProperty("InfectedPopulation", BindingFlags.Public | BindingFlags.Instance);
            _pModFileId = TypeZXModFile?.GetProperty("ID", BindingFlags.Public | BindingFlags.Instance);
            _typeZxSystemBuilder = GameAssembly.GetType(ObfuscatedSymbols.Type_ZXSystemBuilder);
            _mZxSystemBuilderCurrent = _typeZxSystemBuilder != null
                ? AccessTools.Method(_typeZxSystemBuilder, ObfuscatedSymbols.Method_GetCurrentSingleton, Type.EmptyTypes)
                : null;
            _mZxSystemBuilderNotifyResearch = _typeZxSystemBuilder != null && TypeZXEntity != null && TypeZXCommand != null
                ? AccessTools.Method(_typeZxSystemBuilder, ObfuscatedSymbols.Method_SystemBuilder_NotifyResearchComplete, new[] { TypeZXEntity, TypeZXCommand })
                : null;

            check(TypeZXMessageBoxHelper, "Type ZXMessageBoxHelper");
            check(TypeZXWindow, "Type ZX.GUI.ZXWindow");
            check(TypeZXScript, "Type ZX.Editor.ZXScript");
            check(TypeZXAction, "Type ZX.Editor.ZXAction");
            check(TypeZXCustomCommand, "Type ZX.Commands.ZXCustomCommand");
            check(TypeCNameID, "Type ZX.Components.CNameID");
            check(_mZxGameGetCustomLevelString, "ZXGame.GetCustomLevelString");
            check(_fZxGameLastCustomStringsFile, "ZXGame._LastCustomLevelStringsFile");
            check(_mLevelSysProcessLevelEvents, "ZXSystemGameLevel.ProcessLevelEvents");
            check(_mMsgBoxAskForOption, "ZXMessageBox.AskForOption");
            check(_mMsgBoxShowWindowMsg, "ZXMessageBox.ShowMessage");
            check(_mMsgBoxGiveResources, "ZXMessageBox.GiveResources");
            check(_mMsgBoxGiveBonusEntities, "ZXMessageBox.GiveBonusEntities");
            check(_mMsgBoxGiveBonusTechs, "ZXMessageBox.GiveBonusTechnologies");
            check(_mZxWindowHide, "ZXWindow.Hide");
            check(_mZxWindowShow, "ZXWindow.Show");
            check(_mZxScriptExecute, "ZXScript.Execute");
            check(_fZxScriptCurrent, "ZXScript.Current");
            check(_mZxActionExecute, "ZXAction.Execute");
            check(_mZxActionToOptionString, "ZXAction.ToOptionString");
            check(_mZxActionGetParentData, "ZXAction.GetParentData");
            check(_mZxCompilerExecuteCode, "ZXCompiler.ExecuteCode");
            check(_mZxCompilerEvaluateCondition, "ZXCompiler.EvaluateCondition");
            check(_mZxCompilerProcessText, "ZXCompiler.ProcessText");
            check(_mResourcesPackAddToColony, "ZXResourcesPack.AddToColony");
            check(_mEntityBonusPackAddToColony, "ZXEntityBonusPack.AddToColony");
            check(_mCodeVarsLog, "ZXCodeVariablesAndFunctions.Log");
            check(_mZxSystemBuilderCurrent, "ZXSystemBuilder.Current");
            check(_mZxSystemBuilderNotifyResearch, "ZXSystemBuilder.NotifyResearchComplete");
        }

        // ====================================================================
        // Custom Command & Level Extension Helpers
        // ====================================================================

        public static bool IsCustomCommand(object command)
        {
            return command != null && TypeZXCustomCommand != null && TypeZXCustomCommand.IsInstanceOfType(command);
        }

        public static object GetCurrentLevelExtension()
        {
            return DXLevel.Current?.Extension;
        }

        public static object GetLevelExtension(DXLevel level)
        {
            return level?.Extension;
        }

        public static bool IsForceRandomGeneration(object levelExtension)
        {
            if (levelExtension == null || _pExtForceRandomGen == null) return false;
            try { return _pExtForceRandomGen.GetValue(levelExtension, null) is bool b && b; }
            catch { return false; }
        }

        public static int? GetExtensionGoalColonists(object levelExtension)
        {
            if (levelExtension == null || _pExtGoalColonists == null) return null;
            try { return _pExtGoalColonists.GetValue(levelExtension, null) as int?; }
            catch { return null; }
        }

        public static string GetExtensionImageFile(object levelExtension)
        {
            if (levelExtension == null || _pExtImageFile == null) return null;
            try { return _pExtImageFile.GetValue(levelExtension, null) as string; }
            catch { return null; }
        }

        public static string GetExtensionCustomCommandId(object levelExtension)
        {
            if (levelExtension == null || _pExtCustomCcCmd == null || _pCustomCmdInfoId == null) return null;
            try
            {
                object info = _pExtCustomCcCmd.GetValue(levelExtension, null);
                return info != null ? _pCustomCmdInfoId.GetValue(info, null) as string : null;
            }
            catch { return null; }
        }

        public static object GetExtensionCustomCommandScript(object levelExtension)
        {
            if (levelExtension == null || _pExtCustomCcCmd == null || _pCustomCmdInfoScript == null) return null;
            try
            {
                object info = _pExtCustomCcCmd.GetValue(levelExtension, null);
                return info != null ? _pCustomCmdInfoScript.GetValue(info, null) : null;
            }
            catch { return null; }
        }

        public static string GetPlaySoundActionCustomFile(object actionObj)
        {
            if (actionObj == null || _pPlaySoundCustomFile == null || TypeZXActionPlaySound == null)
                return null;
            if (!TypeZXActionPlaySound.IsInstanceOfType(actionObj))
                return null;
            try { return _pPlaySoundCustomFile.GetValue(actionObj, null) as string; }
            catch { return null; }
        }

        public static IEnumerable<object> EnumerateLevelEntityCustomScripts()
        {
            var game = DXGame.Current;
            if (game == null) yield break;
            if (TypeCNeutralJoinable == null && TypeCScriptOnEnter == null) yield break;

            IEnumerable<DXEntity> entities = GetEntitiesList(game) as IEnumerable<DXEntity> ?? game.Entities;
            if (entities == null) yield break;

            foreach (DXEntity ent in entities)
            {
                if (ent == null || ent.Disposed) continue;
                if (TypeCNeutralJoinable != null && _pNeutralJoinableScriptOnJoin != null)
                {
                    object comp = FindComponent(ent, TypeCNeutralJoinable);
                    if (comp != null)
                    {
                        object sc = null;
                        try { sc = _pNeutralJoinableScriptOnJoin.GetValue(comp, null); } catch { }
                        if (sc != null) yield return sc;
                    }
                }
                if (TypeCScriptOnEnter != null && _pScriptOnEnterConfig != null && _pScriptOnEnterConfigScript != null)
                {
                    object comp = FindComponent(ent, TypeCScriptOnEnter);
                    if (comp != null)
                    {
                        object sc = null;
                        try
                        {
                            object cfg = _pScriptOnEnterConfig.GetValue(comp, null);
                            if (cfg != null) sc = _pScriptOnEnterConfigScript.GetValue(cfg, null);
                        }
                        catch { }
                        if (sc != null) yield return sc;
                    }
                }
            }
        }

        public static object GetExtensionScript(object levelExtension, string kind)
        {
            if (levelExtension == null) return null;
            PropertyInfo p = kind == "Start"
                ? _pExtScriptOnGameStart
                : (kind == "Won" ? _pExtScriptOnGameWon : _pExtScriptOnGameLost);
            try { return p?.GetValue(levelExtension, null); }
            catch { return null; }
        }

        public static bool IsScriptEmpty(object scriptObj)
        {
            if (scriptObj == null || _pScriptIsEmpty == null) return true;
            try { return _pScriptIsEmpty.GetValue(scriptObj, null) is bool b ? b : true; }
            catch { return true; }
        }

        public static bool ExecuteZxScript(object scriptObj, Action onFinish = null)
        {
            if (scriptObj == null || _mZxScriptExecute == null || IsScriptEmpty(scriptObj))
                return false;
            _mZxScriptExecute.Invoke(scriptObj, new object[] { onFinish });
            return true;
        }

        public static void ExecuteZxAction(object actionObj, Action onFinish)
        {
            if (actionObj == null || _mZxActionExecute == null)
            {
                onFinish?.Invoke();
                return;
            }
            _mZxActionExecute.Invoke(actionObj, new object[] { onFinish });
        }

        public static object GetCurrentExecutingZxScript()
        {
            try { return _fZxScriptCurrent?.GetValue(null); }
            catch { return null; }
        }

        public static int ComputeDeterministicScriptId(object script)
        {
            if (script == null) return 0;

            object ext = GetCurrentLevelExtension();
            if (ext != null)
            {
                if (ReferenceEquals(script, GetExtensionScript(ext, "Start"))) return 1;
                if (ReferenceEquals(script, GetExtensionScript(ext, "Won"))) return 2;
                if (ReferenceEquals(script, GetExtensionScript(ext, "Lost"))) return 3;
            }

            IList events = GetCurrentLevelStateEvents();
            if (events != null)
            {
                for (int i = 0; i < events.Count; i++)
                {
                    object ev = events[i];
                    if (ev == null) continue;
                    try
                    {
                        object evScript = ev.GetType().GetProperty("Script", BindingFlags.Public | BindingFlags.Instance)?.GetValue(ev, null);
                        if (ReferenceEquals(evScript, script))
                            return 100 + i;
                    }
                    catch { }
                }
            }

            unchecked
            {
                uint hash = 2166136261U;
                int count = 0;
                foreach (object act in GetScriptAllActions(script))
                {
                    count++;
                    string name = act?.GetType().Name ?? string.Empty;
                    for (int i = 0; i < name.Length; i++)
                    {
                        hash ^= name[i];
                        hash *= 16777619U;
                    }
                }
                hash ^= (uint)count;
                hash *= 16777619U;
                return (int)hash;
            }
        }

        public static IList GetExtensionUserVariables(object levelExtension)
        {
            if (levelExtension == null || _pExtUserVariables == null) return null;
            try { return _pExtUserVariables.GetValue(levelExtension, null) as IList; }
            catch { return null; }
        }

        public static IList GetExtensionLevelEvents(object levelExtension)
        {
            if (levelExtension == null || _pExtLevelEvents == null) return null;
            try { return _pExtLevelEvents.GetValue(levelExtension, null) as IList; }
            catch { return null; }
        }

        public static IList GetCurrentLevelStateEvents()
        {
            var ls = CurrentLevelState;
            if (ls == null || _pLevelStateLevelEvents == null) return null;
            try { return _pLevelStateLevelEvents.GetValue(ls, null) as IList; }
            catch { return null; }
        }

        public static object GetCurrentCustomLevelFileInfo()
        {
            var ls = CurrentLevelState;
            if (ls == null || _pLevelStateCustomLevelFileInfo == null) return null;
            try { return _pLevelStateCustomLevelFileInfo.GetValue(ls, null); }
            catch { return null; }
        }

        public static void ReadCustomLevelFileInfo(object fileInfo, out string contentPath, out string folderName, out ulong steamId, out string title, bool readContentPath = true)
        {
            contentPath = null;
            folderName = null;
            steamId = 0UL;
            title = null;
            if (fileInfo == null) return;
            try
            {
                if (readContentPath)
                    contentPath = _pFileInfoContentPath?.GetValue(fileInfo, null) as string;
                string fn = _pFileInfoFileName?.GetValue(fileInfo, null) as string;
                if (!string.IsNullOrEmpty(fn))
                    folderName = DXHelper_Path.GetLastDirectoryName(fn);
                object sid = _pFileInfoSteamId?.GetValue(fileInfo, null);
                if (sid != null) steamId = Convert.ToUInt64(sid);
                if (steamId == 0UL)
                    steamId = TryExtractWorkshopSteamIdFromPath(fn) ?? TryExtractWorkshopSteamIdFromPath(contentPath) ?? 0UL;
                title = _pFileInfoTitle?.GetValue(fileInfo, null) as string;
            }
            catch { }
        }

        internal static ulong? TryExtractWorkshopSteamIdFromPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            string norm = path.Replace('/', '\\');
            const string marker = "\\workshop\\content\\644930\\";
            int idx = norm.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return null;
            int start = idx + marker.Length;
            int end = start;
            while (end < norm.Length && norm[end] >= '0' && norm[end] <= '9')
                end++;
            if (end > start && ulong.TryParse(norm.Substring(start, end - start), out ulong parsed) && parsed > 0UL)
                return parsed;
            return null;
        }

        public static void InvalidateCustomLevelStringsCache()
        {
            try { _fZxGameLastCustomStringsFile?.SetValue(null, null); }
            catch { }
        }

        public static Dictionary<string, object> GetCurrentLevelScriptVariables()
        {
            var ls = CurrentLevelState;
            if (ls == null || _pLevelStateScriptVariables == null) return null;
            try { return _pLevelStateScriptVariables.GetValue(ls, null) as Dictionary<string, object>; }
            catch { return null; }
        }

        public static bool HasLevelScriptVariable(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            var vars = GetCurrentLevelScriptVariables();
            if (vars != null && vars.ContainsKey(name))
                return true;
            IList userVars = GetExtensionUserVariables(GetCurrentLevelExtension());
            if (userVars != null)
            {
                foreach (object uv in userVars)
                {
                    ReadUserVariable(uv, out string uvName, out _, out _);
                    if (string.Equals(uvName, name, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }

        public static double GetLevelColonyDays()
        {
            var ls = CurrentLevelState;
            if (ls == null || _pLevelStateColonyDays == null) return 0.0;
            try { return Convert.ToDouble(_pLevelStateColonyDays.GetValue(ls, null)); }
            catch { return 0.0; }
        }

        public static int GetLevelGameTimeInt()
        {
            var ls = CurrentLevelState;
            if (ls == null || _pLevelStateGameTimeInt == null) return 0;
            try { return Convert.ToInt32(_pLevelStateGameTimeInt.GetValue(ls, null)); }
            catch { return 0; }
        }

        public static bool IsHeroEntity(object entity)
        {
            return entity != null && TypeHero != null && TypeHero.IsInstanceOfType(entity);
        }

        public static int GetHumanExperience(object human)
        {
            if (human == null || _pHumanExperience == null || TypeHuman == null || !TypeHuman.IsInstanceOfType(human))
                return 0;
            try { return Math.Max(0, Convert.ToInt32(_pHumanExperience.GetValue(human, null))); }
            catch { return 0; }
        }

        public static bool SetHumanExperienceDirect(object human, int experience)
        {
            if (human == null || _pHumanExperience == null || TypeHuman == null || !TypeHuman.IsInstanceOfType(human))
                return false;
            try
            {
                _pHumanExperience.SetValue(human, Math.Max(0, experience), null);
                return true;
            }
            catch { return false; }
        }

        public static bool GetHumanIsVeteran(object human)
        {
            if (human == null || _pHumanIsVeteran == null || TypeHuman == null || !TypeHuman.IsInstanceOfType(human))
                return false;
            try { return _pHumanIsVeteran.GetValue(human, null) is bool b && b; }
            catch { return false; }
        }

        public static bool SetHumanIsVeteranDirect(object human, bool isVeteran)
        {
            if (human == null || _pHumanIsVeteran == null || TypeHuman == null || !TypeHuman.IsInstanceOfType(human))
                return false;
            try
            {
                _pHumanIsVeteran.SetValue(human, isVeteran, null);
                return true;
            }
            catch { return false; }
        }

        public static bool AddHumanExperienceDirect(object human, int deltaExp)
        {
            if (human == null || deltaExp == 0 || _pHumanExperience == null)
                return false;
            try
            {
                int cur = Convert.ToInt32(_pHumanExperience.GetValue(human, null));
                _pHumanExperience.SetValue(human, Math.Max(0, cur + deltaExp), null);
                return true;
            }
            catch { return false; }
        }

        public static bool TryGetEntitySplitParams(object entity, out bool infectable, out int extraUnitsWhenInfected)
        {
            infectable = false;
            extraUnitsWhenInfected = 0;
            if (entity == null || _methodEntityGetDefaultParams == null)
                return false;
            try
            {
                object dp = _methodEntityGetDefaultParams.Invoke(entity, null);
                if (dp == null) return false;
                if (_pDefInfectable != null)
                    infectable = _pDefInfectable.GetValue(dp, null) is bool b && b;
                if (_pDefExtraUnitsWhenInfected != null)
                    extraUnitsWhenInfected = Convert.ToInt32(_pDefExtraUnitsWhenInfected.GetValue(dp, null));
                return true;
            }
            catch { return false; }
        }

        public static bool TryGetCommandAttackAreaInfo(object zxCmd, out int attackAreaType, out float effectRadius)
        {
            attackAreaType = 0;
            effectRadius = 0f;
            if (zxCmd == null || _mCmdGetDefaultParams == null)
                return false;
            try
            {
                object dp = _mCmdGetDefaultParams.Invoke(zxCmd, null);
                if (dp == null) return false;
                if (_pCmdDefAttackAreaType != null)
                    attackAreaType = Convert.ToInt32(_pCmdDefAttackAreaType.GetValue(dp, null));
                if (_pCmdDefEffectRadius != null)
                    effectRadius = Convert.ToSingle(_pCmdDefEffectRadius.GetValue(dp, null));
                return true;
            }
            catch { return false; }
        }

        public static string GetCustomCommandIdString(object command)
        {
            if (!IsCustomCommand(command) || _pCustomCmdInfo == null || _pCustomCmdInfoId == null)
                return null;
            try
            {
                object info = _pCustomCmdInfo.GetValue(command, null);
                return info != null ? _pCustomCmdInfoId.GetValue(info, null) as string : null;
            }
            catch { return null; }
        }

        public static object GetCustomCommandScript(object command)
        {
            if (!IsCustomCommand(command) || _pCustomCmdInfo == null || _pCustomCmdInfoScript == null)
                return null;
            try
            {
                object info = _pCustomCmdInfo.GetValue(command, null);
                return info != null ? _pCustomCmdInfoScript.GetValue(info, null) : null;
            }
            catch { return null; }
        }

        public static bool Is16200TechShopCommand(object command)
        {
            if (!IsCustomCommand(command))
                return false;
            string id = GetCustomCommandIdString(command);
            if (string.Equals(id, Sync.OneSixTwoZeroZeroManager.TechShopCustomCommandId, StringComparison.Ordinal))
                return true;
            return HasLevelScriptVariable("\u79d1\u6280\u70b9");
        }

        public static bool IsHeroBurstSkillCommand(object command)
        {
            return command != null && string.Equals(command.GetType().Name, "HeroBurstSkillCommand", StringComparison.Ordinal);
        }

        public static bool CanExecuteZxAction(object actionObj)
        {
            if (actionObj == null || _pActionCanExecute == null)
                return true;
            try { return _pActionCanExecute.GetValue(actionObj, null) is bool b ? b : true; }
            catch { return true; }
        }

        public static bool IsStateMutatingShopAction(object actionObj)
        {
            if (actionObj == null)
                return false;

            string actName = actionObj.GetType().Name;
            if ((TypeZXActionGiveResources != null && TypeZXActionGiveResources.IsInstanceOfType(actionObj))
                || (TypeZXActionGiveEntitiesAsBonus != null && TypeZXActionGiveEntitiesAsBonus.IsInstanceOfType(actionObj))
                || (TypeZXActionGrantTechnology != null && TypeZXActionGrantTechnology.IsInstanceOfType(actionObj))
                || (TypeZXActionGenerateUnits != null && TypeZXActionGenerateUnits.IsInstanceOfType(actionObj))
                || (TypeZXActionInfectRandomHouses != null && TypeZXActionInfectRandomHouses.IsInstanceOfType(actionObj))
                || (TypeZXActionRandom != null && TypeZXActionRandom.IsInstanceOfType(actionObj))
                || string.Equals(actName, "ZXAction_SendTrain", StringComparison.Ordinal)
                || string.Equals(actName, "ZXAction_TrainUnloadColonists", StringComparison.Ordinal))
            {
                return true;
            }

            string src = null;
            try { src = _pActionSourceCode?.GetValue(actionObj, null) as string; }
            catch { }
            if (string.IsNullOrWhiteSpace(src))
                return false;

            return ContainsStateMutatingZxCode(src);
        }

        public static bool ContainsStateMutatingZxCode(string src)
        {
            if (string.IsNullOrWhiteSpace(src))
                return false;

            if (src.IndexOf("ApplyRules", StringComparison.OrdinalIgnoreCase) >= 0
                || src.IndexOf("GiveGold", StringComparison.OrdinalIgnoreCase) >= 0
                || src.IndexOf("GiveWood", StringComparison.OrdinalIgnoreCase) >= 0
                || src.IndexOf("GiveStone", StringComparison.OrdinalIgnoreCase) >= 0
                || src.IndexOf("GiveIron", StringComparison.OrdinalIgnoreCase) >= 0
                || src.IndexOf("GiveOil", StringComparison.OrdinalIgnoreCase) >= 0
                || src.IndexOf("GiveEntities", StringComparison.OrdinalIgnoreCase) >= 0
                || src.IndexOf("GrantTechnology", StringComparison.OrdinalIgnoreCase) >= 0
                || src.IndexOf("\u79d1\u6280\u70b9", StringComparison.Ordinal) >= 0
                || src.IndexOf("-=", StringComparison.Ordinal) >= 0
                || src.IndexOf("+=", StringComparison.Ordinal) >= 0
                || src.IndexOf("*=", StringComparison.Ordinal) >= 0)
            {
                return true;
            }

            return false;
        }

        public static object GetOrInitScriptVariableValue(string name)
        {
            var vars = GetCurrentLevelScriptVariables();
            if (vars != null && vars.TryGetValue(name, out object val))
                return val;
            IList userVars = GetExtensionUserVariables(GetCurrentLevelExtension());
            if (userVars != null)
            {
                foreach (object uv in userVars)
                {
                    ReadUserVariable(uv, out string uvName, out object initialVal, out _);
                    if (string.Equals(uvName, name, StringComparison.OrdinalIgnoreCase))
                    {
                        if (vars != null) vars[uvName] = initialVal;
                        return initialVal;
                    }
                }
            }
            return null;
        }

        public static void ReadUserVariable(object uv, out string name, out object initialValue, out string commentsText)
        {
            name = null;
            initialValue = null;
            commentsText = null;
            if (uv == null) return;
            try
            {
                name = _pUserVarName?.GetValue(uv, null) as string;
                initialValue = _pUserVarInitialValue?.GetValue(uv, null);
                commentsText = _pUserVarCommentsText?.GetValue(uv, null) as string;
            }
            catch { }
        }

        public static string EvaluateZxCompilerText(string text)
        {
            if (string.IsNullOrEmpty(text) || _mZxCompilerProcessText == null) return text;
            try { return _mZxCompilerProcessText.Invoke(null, new object[] { text }) as string ?? text; }
            catch { return text; }
        }

        public static void ExecuteZxCompilerCode(string code)
        {
            if (string.IsNullOrWhiteSpace(code) || _mZxCompilerExecuteCode == null) return;
            _mZxCompilerExecuteCode.Invoke(null, new object[] { code });
        }

        public static string GetCustomActionOptionLabel(object actionObj, object chooseOptionParent)
        {
            if (actionObj == null) return string.Empty;
            try
            {
                if (chooseOptionParent != null && _mZxActionGetParentData != null)
                {
                    Type chooseDataType = TypeZXActionChooseOption?.GetNestedType("ActionData", BindingFlags.Public | BindingFlags.NonPublic);
                    if (chooseDataType != null)
                    {
                        MethodInfo gm = _mZxActionGetParentData.MakeGenericMethod(chooseDataType);
                        object data = gm.Invoke(actionObj, null);
                        if (data != null)
                        {
                            string opt = chooseDataType.GetProperty("Option", BindingFlags.Public | BindingFlags.Instance)?.GetValue(data, null) as string;
                            if (!string.IsNullOrWhiteSpace(opt))
                                return opt;
                        }
                    }
                }
                if (_mZxActionToOptionString != null)
                    return _mZxActionToOptionString.Invoke(actionObj, null) as string ?? string.Empty;
            }
            catch { }
            return actionObj.ToString() ?? string.Empty;
        }

        public static int GetRandomActionChildWeight(object actionObj)
        {
            if (actionObj == null || _mZxActionGetParentData == null || TypeZXActionRandom == null)
                return 1;
            try
            {
                Type rndDataType = TypeZXActionRandom.GetNestedType("ActionData", BindingFlags.Public | BindingFlags.NonPublic);
                if (rndDataType != null)
                {
                    MethodInfo gm = _mZxActionGetParentData.MakeGenericMethod(rndDataType);
                    object data = gm.Invoke(actionObj, null);
                    if (data != null)
                    {
                        object w = rndDataType.GetProperty("Weight", BindingFlags.Public | BindingFlags.Instance)?.GetValue(data, null);
                        if (w is int wi && wi > 0) return wi;
                    }
                }
            }
            catch { }
            return 1;
        }

        public static IEnumerable<object> GetActionChildren(object actionObj, bool executableOnly = false)
        {
            if (actionObj == null) yield break;
            PropertyInfo p = executableOnly ? _pActionExecutableActions : _pActionActions;
            if (p?.GetValue(actionObj, null) is IEnumerable seq)
            {
                foreach (object item in seq)
                {
                    if (item != null) yield return item;
                }
            }
        }

        public static void ReadActionCodeFields(object actionObj, out string conditionCode, out string sourceCode)
        {
            conditionCode = null;
            sourceCode = null;
            if (actionObj == null) return;
            try
            {
                conditionCode = _pActionConditionCode?.GetValue(actionObj, null) as string;
                sourceCode = _pActionSourceCode?.GetValue(actionObj, null) as string;
            }
            catch { }
        }

        public static IEnumerable<object> GetScriptAllActions(object scriptObj)
        {
            if (scriptObj == null || _pScriptAllActions == null) yield break;
            if (_pScriptAllActions.GetValue(scriptObj, null) is IEnumerable seq)
            {
                foreach (object item in seq)
                {
                    if (item != null) yield return item;
                }
            }
        }

        public static void AddResourcesPackToColony(object resourcesPack, bool addExceedingAsPickable)
        {
            if (resourcesPack == null || _mResourcesPackAddToColony == null) return;
            _mResourcesPackAddToColony.Invoke(resourcesPack, new object[] { addExceedingAsPickable });
        }

        public static void AddEntityBonusPackToColony(object entityBonusPack)
        {
            if (entityBonusPack == null || _mEntityBonusPackAddToColony == null) return;
            _mEntityBonusPackAddToColony.Invoke(entityBonusPack, null);
        }

        public static void GiveResourcesViaCodeVars(int gold, int wood, int stone, int iron, int oil)
        {
            if (gold != 0) _mCodeVarsGiveGold?.Invoke(null, new object[] { gold });
            if (wood != 0) _mCodeVarsGiveWood?.Invoke(null, new object[] { wood });
            if (stone != 0) _mCodeVarsGiveStone?.Invoke(null, new object[] { stone });
            if (iron != 0) _mCodeVarsGiveIron?.Invoke(null, new object[] { iron });
            if (oil != 0) _mCodeVarsGiveOil?.Invoke(null, new object[] { oil });
        }

        public static void GiveEntitiesViaCodeVars(string symbolOrTemplateName, int count)
        {
            if (string.IsNullOrWhiteSpace(symbolOrTemplateName) || count <= 0 || _mCodeVarsGiveEntities == null)
                return;
            _mCodeVarsGiveEntities.Invoke(null, new object[] { symbolOrTemplateName, count });
        }

        public static Dictionary<ulong, int> GetCurrentBonusEntityTemplatesDict()
        {
            var dict = GetLevelBonusTemplatesDict();
            if (dict != null) return dict;
            var ls = CurrentLevelState;
            if (ls == null || _pLevelStateBonusTemplates == null) return null;
            try { return _pLevelStateBonusTemplates.GetValue(ls, null) as Dictionary<ulong, int>; }
            catch { return null; }
        }

        internal static bool GrantBonusTemplateCountCore(Dictionary<ulong, int> bonusDict, ulong templateId, int count)
        {
            if (bonusDict == null || templateId == 0UL || count <= 0)
                return false;
            bonusDict.TryGetValue(templateId, out int existing);
            bonusDict[templateId] = existing + count;
            return true;
        }

        public static bool GrantBonusTemplateCount(DXEntityTemplate template, int count)
        {
            if (template == null || template.ID == 0UL || count <= 0) return false;
            var dict = GetCurrentBonusEntityTemplatesDict();
            if (!GrantBonusTemplateCountCore(dict, template.ID, count))
            {
                ModLogger.Warn($"[GameBridge] GrantBonusTemplateCount failed: BonusEntityTemplates dictionary unavailable (template={template.Name}, id={template.ID}, count={count}).");
                return false;
            }
            return true;
        }

        public static void ReadResourcesPackAmounts(object pack, out int gold, out int wood, out int stone, out int iron, out int oil, out int food, out int energy, out int workers)
        {
            gold = wood = stone = iron = oil = food = energy = workers = 0;
            if (pack == null) return;
            try
            {
                Type t = pack.GetType();
                gold = Convert.ToInt32(t.GetProperty("Gold")?.GetValue(pack, null) ?? 0);
                wood = Convert.ToInt32(t.GetProperty("Wood")?.GetValue(pack, null) ?? 0);
                stone = Convert.ToInt32(t.GetProperty("Stone")?.GetValue(pack, null) ?? 0);
                iron = Convert.ToInt32(t.GetProperty("Iron")?.GetValue(pack, null) ?? 0);
                oil = Convert.ToInt32(t.GetProperty("Oil")?.GetValue(pack, null) ?? 0);
                food = Convert.ToInt32(t.GetProperty("Food")?.GetValue(pack, null) ?? 0);
                energy = Convert.ToInt32(t.GetProperty("Energy")?.GetValue(pack, null) ?? 0);
                workers = Convert.ToInt32(t.GetProperty("Workers")?.GetValue(pack, null) ?? 0);
            }
            catch { }
        }

        public static IEnumerable<(DXEntityTemplate Template, int Quantity)> EnumerateEntityBonusPack(object pack)
        {
            if (pack == null) yield break;
            PropertyInfo pAll = pack.GetType().GetProperty("AllBonus", BindingFlags.Public | BindingFlags.Instance);
            if (!(pAll?.GetValue(pack, null) is IEnumerable seq)) yield break;

            foreach (object entry in seq)
            {
                if (entry == null) continue;
                Type et = entry.GetType();
                bool isEmpty = et.GetProperty("IsEmpty")?.GetValue(entry, null) is bool b && b;
                if (isEmpty) continue;
                DXEntityTemplate tmpl = et.GetProperty("Template")?.GetValue(entry, null) as DXEntityTemplate;
                object qObj = et.GetProperty("Quantity")?.GetValue(entry, null);
                int qty = qObj != null ? Convert.ToInt32(qObj) : 0;
                if (tmpl != null && qty > 0)
                    yield return (tmpl, qty);
            }
        }

        public static void ReadActionWindowMessage(object actionObj, out object winMsg, out bool showWindow)
        {
            winMsg = null;
            showWindow = true;
            if (actionObj == null) return;
            try
            {
                if (TypeZXActionShowWindow != null && TypeZXActionShowWindow.IsInstanceOfType(actionObj))
                {
                    winMsg = _pShowWindowMsg?.GetValue(actionObj, null);
                    showWindow = true;
                }
                else if (TypeZXActionChooseOption != null && TypeZXActionChooseOption.IsInstanceOfType(actionObj))
                {
                    winMsg = _pChooseOptionMsg?.GetValue(actionObj, null);
                    showWindow = true;
                }
                else if (TypeZXActionGiveResources != null && TypeZXActionGiveResources.IsInstanceOfType(actionObj))
                {
                    winMsg = _pGiveResourcesMsg?.GetValue(actionObj, null);
                    showWindow = _pGiveResourcesShowWin?.GetValue(actionObj, null) is bool b && b;
                }
                else if (TypeZXActionGiveEntitiesAsBonus != null && TypeZXActionGiveEntitiesAsBonus.IsInstanceOfType(actionObj))
                {
                    winMsg = _pGiveBonusMsg?.GetValue(actionObj, null);
                    showWindow = _pGiveBonusShowWin?.GetValue(actionObj, null) is bool b && b;
                }
                else if (TypeZXActionGrantTechnology != null && TypeZXActionGrantTechnology.IsInstanceOfType(actionObj))
                {
                    winMsg = _pGrantTechMsg?.GetValue(actionObj, null);
                    showWindow = _pGrantTechShowWin?.GetValue(actionObj, null) is bool b && b;
                }
            }
            catch { }
        }

        public static object GetGiveResourcesPack(object actionObj, out bool addExceeding)
        {
            addExceeding = true;
            if (actionObj == null) return null;
            try
            {
                addExceeding = _pGiveResourcesExceedPickable?.GetValue(actionObj, null) is bool b ? b : true;
                return _pGiveResourcesPack?.GetValue(actionObj, null);
            }
            catch { return null; }
        }

        public static object GetGiveBonusPack(object actionObj)
        {
            if (actionObj == null) return null;
            try { return _pGiveBonusPack?.GetValue(actionObj, null); }
            catch { return null; }
        }

        public static IList<object> GetGrantTechnologyCommands(object actionObj)
        {
            var result = new List<object>();
            if (actionObj == null || _pGrantTechList == null) return result;
            try
            {
                if (_pGrantTechList.GetValue(actionObj, null) is IEnumerable seq)
                {
                    foreach (object item in seq)
                    {
                        if (item != null) result.Add(item);
                    }
                }
            }
            catch { }
            return result;
        }

        public static void GrantTechnologyCommand(object techCmd)
        {
            if (techCmd == null) return;
            var ls = CurrentLevelState;
            object builderSys = _mZxSystemBuilderCurrent?.Invoke(null, null);
            if (ls == null || builderSys == null) return;

            try
            {
                object dp = _mCmdGetDefaultParams?.Invoke(techCmd, null);
                bool onlyOne = dp != null && dp.GetType().GetProperty("OnlyOneExecution")?.GetValue(dp, null) is bool b && b;
                if (onlyOne)
                    _mLsAddOnlyOne?.Invoke(ls, new object[] { techCmd, true });
                _mZxSystemBuilderNotifyResearch?.Invoke(builderSys, new object[] { null, techCmd });
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] GrantTechnologyCommand failed: {ex.Message}");
            }
        }

        public static string GetWindowMessageImageFile(object winMsg)
        {
            if (winMsg == null || _pWinMsgImageFile == null) return null;
            try { return _pWinMsgImageFile.GetValue(winMsg, null) as string; }
            catch { return null; }
        }

        public static string GetWindowMessageSoundFile(object winMsg)
        {
            if (winMsg == null || _pWinMsgCustomSoundFile == null) return null;
            try { return _pWinMsgCustomSoundFile.GetValue(winMsg, null) as string; }
            catch { return null; }
        }

        public static string GetEntityNameId(DXEntity entity)
        {
            if (entity == null || TypeCNameID == null || _pCNameIdNameId == null) return null;
            try
            {
                DXComponent comp = FindComponent(entity, TypeCNameID);
                return comp != null ? _pCNameIdNameId.GetValue(comp, null) as string : null;
            }
            catch { return null; }
        }

        public static void ClearCommandCenterCachedCommands()
        {
            try
            {
                if (_fCCommandableStaticCache != null && TypeCommandCenter != null)
                {
                    if (_fCCommandableStaticCache.GetValue(null) is IDictionary dict)
                        dict.Remove(TypeCommandCenter);
                }
            }
            catch { }
        }

        public static object InvokeMsgBoxAskForOption(bool allowCancel, object windowMessage, Action<int> onAccept, Action onCancel, string[] optionLabels)
        {
            if (_mMsgBoxAskForOption == null) return null;
            return _mMsgBoxAskForOption.Invoke(null, new object[] { allowCancel, windowMessage, onAccept, onCancel, optionLabels });
        }

        public static void RemoveModalWindowImmediate(object zxWindow)
        {
            if (zxWindow is DXObject obj)
            {
                try { obj.Animation?.Clear(); } catch { }
                try { DXModalScreen.RemoveModal(obj); } catch { }
            }
        }

        public static void ReadModFileCustomLevelMeta(object modFile, out DXLevel level, out int difficulty, out int infectedPopulation, out Guid projectId)
        {
            level = null;
            difficulty = 100;
            infectedPopulation = 100;
            projectId = Guid.Empty;
            if (modFile == null) return;
            try
            {
                level = AccessTools.Property(TypeZXModFileCustomLevel, "Level")?.GetValue(modFile, null) as DXLevel;
                object d = _pModFileCustomDifficulty?.GetValue(modFile, null);
                if (d != null) difficulty = Convert.ToInt32(d);
                object ip = _pModFileCustomInfectedPop?.GetValue(modFile, null);
                if (ip != null) infectedPopulation = Convert.ToInt32(ip);
                object idObj = _pModFileId?.GetValue(modFile, null);
                if (idObj is Guid g) projectId = g;
            }
            catch { }
        }

        public static bool GetGenerateUnitsActionInfo(object actionObj, out string generators, out object pack)
        {
            generators = null;
            pack = null;
            if (actionObj == null || TypeZXActionGenerateUnits == null || !TypeZXActionGenerateUnits.IsInstanceOfType(actionObj))
                return false;
            try
            {
                generators = _pGenUnitsGenerators?.GetValue(actionObj, null) as string;
                pack = _pGenUnitsPack?.GetValue(actionObj, null);
                return true;
            }
            catch { return false; }
        }

        public static int GetInfectRandomHousesCount(object actionObj)
        {
            if (actionObj == null || TypeZXActionInfectRandomHouses == null || !TypeZXActionInfectRandomHouses.IsInstanceOfType(actionObj))
                return 0;
            try
            {
                object v = _pInfectHousesCount?.GetValue(actionObj, null);
                return v != null ? Convert.ToInt32(v) : 0;
            }
            catch { return 0; }
        }

        public static void WriteCustomLevelAndProjectFiles(object modLevel, Guid projectGuid, string tabLevelPath, string tabProjectPath)
        {
            if (modLevel == null || TypeZXModFileCustomLevel == null || !TypeZXModFileCustomLevel.IsInstanceOfType(modLevel))
                throw new ArgumentException("modLevel must be a valid ZXModFileCustomLevel.", nameof(modLevel));
            if (_methodZXFileWrite == null)
                throw new InvalidOperationException("ZXFile<ZXModFile>.Write is not bound.");

            if (!string.IsNullOrEmpty(tabLevelPath))
            {
                string dir = System.IO.Path.GetDirectoryName(tabLevelPath);
                if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
                _methodZXFileWrite.Invoke(modLevel, new object[] { tabLevelPath });
            }

            if (!string.IsNullOrEmpty(tabProjectPath))
            {
                Type projType = GameAssembly?.GetType("ZX.ZXModFileProject");
                MethodInfo mProjWrite = projType?.BaseType != null
                    ? AccessTools.Method(projType.BaseType, ObfuscatedSymbols.Method_ZXFile_Write, new[] { typeof(string) })
                    : null;
                if (projType == null || mProjWrite == null)
                    throw new InvalidOperationException("ZXModFileProject bindings unavailable.");

                object proj = Activator.CreateInstance(projType, nonPublic: true);
                AccessTools.Property(projType, "ID")?.SetValue(proj, projectGuid, null);
                AccessTools.Property(projType, "ModFile")?.SetValue(proj, modLevel, null);

                string dir = System.IO.Path.GetDirectoryName(tabProjectPath);
                if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
                mProjWrite.Invoke(proj, new object[] { tabProjectPath });
            }
        }

        public static Dictionary<string, object> VerifyProjectAndLevelDeserialization(string tabLevelPath, string tabProjectPath)
        {
            var res = new Dictionary<string, object>();
            object fi = _methodZXFileInfoRead?.Invoke(null, new object[] { tabLevelPath });
            object lvlMod = _methodZXFileRead?.Invoke(null, new object[] { tabLevelPath });

            Type projType = GameAssembly?.GetType("ZX.ZXModFileProject");
            MethodInfo mProjRead = projType?.BaseType != null
                ? AccessTools.Method(projType.BaseType, ObfuscatedSymbols.Method_ZXFile_Read, new[] { typeof(string) })
                : null;
            object projObj = (mProjRead != null && System.IO.File.Exists(tabProjectPath))
                ? mProjRead.Invoke(null, new object[] { tabProjectPath })
                : null;

            DXLevel dxLvl = lvlMod != null ? AccessTools.Property(TypeZXModFileCustomLevel, "Level")?.GetValue(lvlMod, null) as DXLevel : null;
            object ext = dxLvl?.Extension;

            res["fileInfoOk"] = fi != null;
            res["levelReadOk"] = lvlMod != null && dxLvl != null && ext != null;
            res["projectReadOk"] = projObj != null && AccessTools.Property(projType, "ModFile")?.GetValue(projObj, null) != null;
            res["forceRandom"] = ext != null && IsForceRandomGeneration(ext);
            res["entityCount"] = dxLvl?.Entities?.Count ?? 0;
            res["userVarCount"] = GetExtensionUserVariables(ext)?.Count ?? 0;
            res["levelEventCount"] = GetExtensionLevelEvents(ext)?.Count ?? 0;
            res["customCommandId"] = GetExtensionCustomCommandId(ext) ?? string.Empty;
            res["passwordAfterRead"] = DXVision.Serialization.ZipSerializer.Current?.Password;
            return res;
        }
    }
}
