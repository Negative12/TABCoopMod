using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABCoopMod.Commands;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Sync;

namespace TABCoopMod.Patches
{
    // ========================================================================
    // 1. Custom Level File Analysis (ZXModFile.LoadFromFile) & Host LoadLevel Hook
    // ========================================================================

    [HarmonyPatch]
    public static class CustomModFileLoadAnalyzePatch
    {
        public static MethodBase TargetMethod()
        {
            return AccessTools.Method(typeof(DXVision.Serialization.ZipSerializer), nameof(DXVision.Serialization.ZipSerializer.ReadCrypted), new[] { typeof(string), typeof(string) });
        }

        [HarmonyPostfix]
        public static void Postfix(object __result)
        {
            if (__result == null || GameBridge.TypeZXModFileCustomLevel == null)
                return;
            if (!GameBridge.TypeZXModFileCustomLevel.IsInstanceOfType(__result))
                return;

            try
            {
                CustomMapAnalyzer.AnalyzeLoadedCustomLevel(__result);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[CustomLevelPatch] Failed analyzing loaded CustomLevel: {ex.Message}");
            }
        }
    }

    [HarmonyPatch]
    public static class CustomLevelInitScaleAndSdkPatch
    {
        private static bool _lastLevelHadCustomCcCommand;

        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeZXSystemGameLevel != null
                ? AccessTools.Method(GameBridge.TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_InitLevel, new[] { typeof(DXLevel) })
                : null;
        }

        [HarmonyPrefix]
        public static void Prefix(DXLevel __0)
        {
            if (__0 == null) return;
            object ext = GameBridge.GetLevelExtension(__0);
            string customCmdId = ext != null ? GameBridge.GetExtensionCustomCommandId(ext) : null;
            bool hasCustomCmd = !string.IsNullOrWhiteSpace(customCmdId);
            if (hasCustomCmd || _lastLevelHadCustomCcCommand)
                GameBridge.ClearCommandCenterCachedCommands();
            _lastLevelHadCustomCcCommand = hasCustomCmd;
            if (ext == null) return;

            if (!CoopSessionManager.IsSessionActive)
            {
                if (!GameBridge.IsLoadingSaveLevel())
                {
                    var spProfile = CustomMapAnalyzer.ActiveProfile
                        ?? CustomMapAnalyzer.AnalyzeLevelAndExtension(__0, ext, Guid.Empty, string.Empty, 100, 100);
                    if (spProfile != null && spProfile.HasHandCraftedMultiFactionPlaceholders)
                        CustomMapAnalyzer.CleanUnusedHandCraftedPlaceholdersForSingleOrArchon(__0, spProfile);
                }
                return;
            }

            if (CoopSessionManager.Transport == null || !CoopSessionManager.Transport.IsHost)
                return;

            // Only apply Host-side custom level scaling & placeholder conversion during fresh CustomMap creation
            if (CoopSessionManager.IsSnapshotReloadOrBarrierInProgress || GameBridge.IsLoadingSaveLevel())
                return;
            string gameMode = GameBridge.GetGameStateProperty("GameMode")?.ToString();
            if (!string.Equals(gameMode, "CustomLevel", StringComparison.Ordinal))
                return;
            if (CoopSessionManager.HostLaunchIntent == HostLaunchKind.LoadSave)
                return;

            var vars = GameBridge.GetCurrentLevelScriptVariables();
            if (vars != null && vars.TryGetValue("TABCOOP_CustomInitDone", out object initDone) && initDone is bool bInit && bInit)
                return;
            if (vars != null)
                vars["TABCOOP_CustomInitDone"] = true;

            var profile = CustomMapAnalyzer.ActiveProfile;
            if (profile == null)
            {
                profile = CustomMapAnalyzer.AnalyzeLevelAndExtension(__0, ext, Guid.Empty, string.Empty, 100, 100);
                CustomMapAnalyzer.SetActiveProfile(profile);
            }

            if (profile.ForceMultiFaction && !CoopSessionManager.IsMultiFactionActive)
            {
                CoopSessionManager.ApplySyncedMultiFactionSettings(CoopGameMode.MultiFaction, CoopSessionManager.DefeatRule);
                ModLogger.Info("[CustomLevel] Map declares forceMultiFaction=true; automatically switched session to MultiFaction mode.");
            }

            int players = Math.Max(2, CoopSessionManager.GetEffectivePeers().Count);
            bool isMulti = CoopSessionManager.IsMultiFactionActive;

            if (profile.HasHandCraftedMultiFactionPlaceholders)
            {
                if (isMulti)
                {
                    byte[] slots = CoopSessionManager.GetOccupiedFactionSlotsSorted();
                    CustomMapAnalyzer.TryApplyHandCraftedMultiFactionSetup(__0, profile, slots);
                }
                else
                {
                    CustomMapAnalyzer.CleanUnusedHandCraftedPlaceholdersForSingleOrArchon(__0, profile);
                }
            }

            bool isEligibleRandomCustom = profile.ForceRandomGeneration && (isMulti ? profile.AllowMultiFactionRandomGen : true);
            bool isEligibleHandCraftedMf = isMulti && profile.HasHandCraftedMultiFactionPlaceholders;
            if (isEligibleRandomCustom || isEligibleHandCraftedMf)
            {
                IList events = GameBridge.GetExtensionLevelEvents(ext);
                CustomMapAnalyzer.ScaleCustomLevelEventsOnce(events, profile, players, CoopSessionManager.BalancePreset, isMulti);
            }
        }
    }

    // ========================================================================
    // 2. Client Asset Fallback & Localization RNG Isolation
    // ========================================================================

    [HarmonyPatch]
    public static class CustomFileInfoContentPathPatch
    {
        [ThreadStatic]
        private static bool _inContentPathFallback;

        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeZXFileInfo != null
                ? AccessTools.PropertyGetter(GameBridge.TypeZXFileInfo, "ContentPath")
                : null;
        }

        [HarmonyPostfix]
        public static void Postfix(object __instance, ref string __result)
        {
            if (__result != null || __instance == null || _inContentPathFallback)
                return;

            _inContentPathFallback = true;
            try
            {
                string fallback = CustomLevelAssetSync.ResolveClientFallbackContentPath(__instance);
                if (!string.IsNullOrEmpty(fallback))
                {
                    __result = fallback;
                    return;
                }
                string fileName = AccessTools.Property(GameBridge.TypeZXFileInfo, "FileName")?.GetValue(__instance, null) as string;
                if (!string.IsNullOrEmpty(fileName) && System.IO.File.Exists(fileName))
                    __result = System.IO.Path.GetDirectoryName(fileName);
            }
            finally
            {
                _inContentPathFallback = false;
            }
        }
    }

    [HarmonyPatch]
    public static class CustomLevelLocalizationRngPatch
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeZXCompiler != null
                ? AccessTools.Method(GameBridge.TypeZXCompiler, ObfuscatedSymbols.Method_ZXCompiler_ProcessText, new[] { typeof(string) })
                : null;
        }

        [HarmonyPrefix]
        public static void Prefix()
        {
            LockstepClock.EnterVisualVfxContext();
        }

        [HarmonyFinalizer]
        public static void Finalizer()
        {
            LockstepClock.ExitVisualVfxContext();
        }
    }

    // ========================================================================
    // 3. ZXScript Execution Scope, Startup Script & Event RNG/GUID Isolation
    // ========================================================================

    internal static class CustomLevelCanonicalContextHelper
    {
        public static bool TryPushCanonicalContextIfNeeded()
        {
            if (!CoopSessionManager.IsMultiFactionActive
                || !FactionContextManager.IsInitialized
                || FactionContextManager.ContextDepth != 0)
            {
                return false;
            }

            var aliveSlots = MultiWaveSwarmContext.CollectAlivePlayerSlots(out _);
            byte canonicalPid = aliveSlots != null && aliveSlots.Count > 0 ? aliveSlots[0] : (byte)1;
            if (canonicalPid < 1 || canonicalPid > 3) canonicalPid = 1;
            FactionContextManager.PushContext(canonicalPid);
            return true;
        }
    }

    [HarmonyPatch]
    public static class CustomLevelProcessEventsStartScriptPatch
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeZXSystemGameLevel != null
                ? AccessTools.Method(GameBridge.TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_ProcessLevelEvents, Type.EmptyTypes)
                : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(out bool __state, ref bool __result)
        {
            __state = false;
            if (CustomLevelRuntimeManager.RequestStartupScriptOrDeferLevelEvents())
            {
                __result = true;
                return false;
            }
            __state = CustomLevelCanonicalContextHelper.TryPushCanonicalContextIfNeeded();
            return true;
        }

        [HarmonyFinalizer]
        public static void Finalizer(bool __state)
        {
            if (__state)
                FactionContextManager.PopContext();
        }
    }

    [HarmonyPatch]
    public static class CustomScriptScopedRngAndDepthPatch
    {
        public struct ScriptScopeState
        {
            public bool PushedScriptDepth;
            public bool PushedRng;
            public bool PushedGuid;
            public bool PushedCanonicalContext;
        }

        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeZXActionBlock != null
                ? AccessTools.Method(GameBridge.TypeZXActionBlock, ObfuscatedSymbols.Method_ZXAction_OnExecute, new[] { typeof(Action) })
                : null;
        }

        [HarmonyPrefix]
        public static void Prefix(object __instance, out ScriptScopeState __state)
        {
            __state = default(ScriptScopeState);
            __state.PushedCanonicalContext = CustomLevelCanonicalContextHelper.TryPushCanonicalContextIfNeeded();
            CustomLevelRuntimeManager.EnterScriptScope();
            __state.PushedScriptDepth = true;

            if (LockstepClock.IsDeterministicModeActive)
            {
                object curScript = GameBridge.GetCurrentExecutingZxScript();
                int scriptId = GameBridge.ComputeDeterministicScriptId(curScript ?? __instance);
                ulong scopeId = 0x5A58534300000000UL | unchecked((uint)scriptId);
                LockstepClock.PushRngScope(scopeId, LockstepClock.RngDomainTag.SystemUpdate);
                __state.PushedRng = true;

                if (!LockstepClock.LoadingLevel
                    && (CoopSessionManager.IsInSyncedLevel || Testing.DeterministicReplayVerifier.IsRunning))
                {
                    LockstepClock.PushSpawnerGuidBucket(LockstepClock.FoldLevelEventGuidBucket(scriptId, LockstepClock.CurrentSimTick));
                    LockstepClock.EnterSyncedGuidGrant();
                    __state.PushedGuid = true;
                }
            }
        }

        [HarmonyFinalizer]
        public static void Finalizer(ScriptScopeState __state)
        {
            if (__state.PushedGuid)
            {
                LockstepClock.ExitSyncedGuidGrant();
                LockstepClock.PopSpawnerGuidScope();
            }
            if (__state.PushedRng)
                LockstepClock.PopRngScope();
            if (__state.PushedScriptDepth)
                CustomLevelRuntimeManager.ExitScriptScope();
            if (__state.PushedCanonicalContext)
                FactionContextManager.PopContext();
        }
    }

    [HarmonyPatch]
    public static class CustomCodeVarsTeamColonistsPatch
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeZXCodeVariablesAndFunctions != null
                ? AccessTools.PropertyGetter(GameBridge.TypeZXCodeVariablesAndFunctions, "Colonists")
                : null;
        }

        [HarmonyPostfix]
        public static void Postfix(ref int __result)
        {
            if (!CoopSessionManager.IsMultiFactionActive
                || !FactionContextManager.IsInitialized
                || CustomLevelRuntimeManager.IsInExplicitPerPlayerContext)
            {
                return;
            }

            if (OneSixTwoZeroZeroManager.IsMultiFactionActive)
            {
                int maxSingle = FactionContextManager.GetMaxFactionColonists();
                int players = OneSixTwoZeroZeroManager.GetEffectiveMultiFactionPlayerCount();
                int frenzyThreshold = OneSixTwoZeroZeroManager.GetFrenzyColonistThreshold(players);
                if (frenzyThreshold < 1200 && maxSingle >= frenzyThreshold && maxSingle < 1200)
                    __result = 1200;
                else
                    __result = maxSingle;
                return;
            }

            int total = FactionContextManager.GetTotalTeamColonists();
            float scale = CustomMapAnalyzer.ActiveProfile?.GoalColonistsScaleOverride ?? 1.0f;
            __result = scale > 1.001f ? (int)Math.Round(total / scale) : total;
        }
    }

    // ========================================================================
    // 4. Author SDK v1: Log("TABCOOP:...") Syscall Bus
    // ========================================================================

    [HarmonyPatch]
    public static class AuthorSdkLogSyscallPatch
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeZXCodeVariablesAndFunctions != null
                ? AccessTools.Method(GameBridge.TypeZXCodeVariablesAndFunctions, "Log", new[] { typeof(string) })
                : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(string __0)
        {
            if (!CoopSessionManager.IsSessionActive)
                return true;
            if (CustomLevelRuntimeManager.TryExecuteAuthorSdkLogSyscall(__0))
                return false;
            return true;
        }
    }

    // ========================================================================
    // 5. ZXAction Interceptions (Random / ChooseOption / Rewards / InfectHouses)
    // ========================================================================

    [HarmonyPatch]
    public static class CustomActionRandomMultiFactionPatch
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeZXActionRandom != null
                ? AccessTools.Method(GameBridge.TypeZXActionRandom, ObfuscatedSymbols.Method_ZXAction_OnExecute, new[] { typeof(Action) })
                : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance, Action __0)
        {
            return CustomLevelRuntimeManager.TryHandleRandomActionMultiFaction(__instance, __0);
        }
    }

    [HarmonyPatch]
    public static class CustomActionChooseOptionMultiFactionPatch
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeZXActionChooseOption != null
                ? AccessTools.Method(GameBridge.TypeZXActionChooseOption, ObfuscatedSymbols.Method_ZXAction_OnExecute, new[] { typeof(Action) })
                : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance, Action __0)
        {
            return CustomLevelRuntimeManager.TryHandleChooseOptionMultiFaction(__instance, __0);
        }
    }

    [HarmonyPatch]
    public static class CustomActionGiveResourcesPatch
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeZXActionGiveResources != null
                ? AccessTools.Method(GameBridge.TypeZXActionGiveResources, ObfuscatedSymbols.Method_ZXAction_OnExecute, new[] { typeof(Action) })
                : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance, Action __0)
        {
            if (!CoopSessionManager.IsSessionActive) return true;

            if (CustomLevelRuntimeManager.IsSuppressingInnerPerPlayerModal)
            {
                object pack = GameBridge.GetGiveResourcesPack(__instance, out bool addExceeding);
                GameBridge.AddResourcesPackToColony(pack, addExceeding);
                __0?.Invoke();
                return false;
            }

            if (CustomLevelRuntimeManager.ShouldMirrorSharedMultiFactionGive())
            {
                GameBridge.ReadActionWindowMessage(__instance, out _, out bool showWin);
                if (!showWin)
                {
                    object pack = GameBridge.GetGiveResourcesPack(__instance, out bool addExceeding);
                    CustomLevelRuntimeManager.ApplySharedMultiFactionResourcesPack(pack, addExceeding);
                    __0?.Invoke();
                    return false;
                }
            }
            return true;
        }
    }

    [HarmonyPatch]
    public static class CustomActionGiveBonusEntitiesPatch
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeZXActionGiveEntitiesAsBonus != null
                ? AccessTools.Method(GameBridge.TypeZXActionGiveEntitiesAsBonus, ObfuscatedSymbols.Method_ZXAction_OnExecute, new[] { typeof(Action) })
                : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance, Action __0)
        {
            if (!CoopSessionManager.IsSessionActive) return true;

            if (CustomLevelRuntimeManager.IsSuppressingInnerPerPlayerModal)
            {
                object pack = GameBridge.GetGiveBonusPack(__instance);
                GameBridge.AddEntityBonusPackToColony(pack);
                __0?.Invoke();
                return false;
            }

            if (CustomLevelRuntimeManager.ShouldMirrorSharedMultiFactionGive())
            {
                GameBridge.ReadActionWindowMessage(__instance, out _, out bool showWin);
                if (!showWin)
                {
                    object pack = GameBridge.GetGiveBonusPack(__instance);
                    CustomLevelRuntimeManager.ApplySharedMultiFactionBonusPack(pack, CustomLevelRuntimeManager.SharedMultiFactionPickerSlot);
                    __0?.Invoke();
                    return false;
                }
            }
            return true;
        }
    }

    [HarmonyPatch]
    public static class CustomActionGrantTechPatch
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeZXActionGrantTechnology != null
                ? AccessTools.Method(GameBridge.TypeZXActionGrantTechnology, ObfuscatedSymbols.Method_ZXAction_OnExecute, new[] { typeof(Action) })
                : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance, Action __0)
        {
            if (!CoopSessionManager.IsSessionActive) return true;

            if (CustomLevelRuntimeManager.IsSuppressingInnerPerPlayerModal)
            {
                var cmds = GameBridge.GetGrantTechnologyCommands(__instance);
                for (int i = 0; i < cmds.Count; i++)
                    GameBridge.GrantTechnologyCommand(cmds[i]);
                __0?.Invoke();
                return false;
            }

            if (CoopSessionManager.IsMultiFactionActive)
            {
                GameBridge.ReadActionWindowMessage(__instance, out _, out bool showWin);
                if (!showWin)
                {
                    CustomLevelRuntimeManager.ApplyMultiFactionGrantTechnology(__instance);
                    __0?.Invoke();
                    return false;
                }
            }
            return true;
        }
    }

    [HarmonyPatch]
    public static class CustomActionInfectRandomHousesDeterministicPatch
    {
        private static Type _typeDwelling;
        private static PropertyInfo _propDwellingInfected;
        private static Type _typeCInfected;
        private static MethodInfo _methodApplyLifeDamage;
        private static MethodInfo _methodGetLife;

        public static MethodBase TargetMethod()
        {
            _typeDwelling = GameBridge.GameAssembly?.GetType("ZX.Entities.Dwelling");
            _propDwellingInfected = _typeDwelling?.GetProperty("Infected", BindingFlags.Public | BindingFlags.Instance);
            _typeCInfected = GameBridge.GameAssembly?.GetType("ZX.Components.CInfected");
            return GameBridge.TypeZXActionInfectRandomHouses != null
                ? AccessTools.Method(GameBridge.TypeZXActionInfectRandomHouses, ObfuscatedSymbols.Method_ZXAction_OnExecute, new[] { typeof(Action) })
                : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance, Action __0)
        {
            if (!LockstepClock.IsDeterministicModeActive || DXGame.Current == null || _typeDwelling == null || _typeCInfected == null)
                return true;

            int count = GameBridge.GetInfectRandomHousesCount(__instance);
            if (count <= 0)
            {
                __0?.Invoke();
                return false;
            }

            var candidates = new List<DXEntity>();
            foreach (DXEntity d in DXGame.Current.EntitiesOfType(_typeDwelling))
            {
                if (d == null || d.Disposed) continue;
                bool inf = _propDwellingInfected != null && _propDwellingInfected.GetValue(d, null) is bool b && b;
                if (!inf) candidates.Add(d);
            }

            candidates.Sort((a, b) => a.ID.CompareTo(b.ID));

            for (int i = 0; i < count && candidates.Count > 0; i++)
            {
                int idx = DXRandom.Global.Next(0, candidates.Count);
                DXEntity chosen = candidates[idx];
                candidates.RemoveAt(idx);

                if (Activator.CreateInstance(_typeCInfected) is DXComponent infComp)
                    chosen.AddComponent(infComp);

                if (_methodGetLife == null && GameBridge.TypeZXEntity != null)
                    _methodGetLife = AccessTools.Method(GameBridge.TypeZXEntity, ObfuscatedSymbols.Method_ZXEntity_GetLife, Type.EmptyTypes);
                object lifeComp = _methodGetLife?.Invoke(chosen, null);
                object dp = GameBridge.GetEntityDefaultParamsBoxed(chosen);
                int maxLife = dp != null ? Convert.ToInt32(dp.GetType().GetProperty("Life")?.GetValue(dp, null) ?? 100) : 100;
                int dmg = (int)(maxLife * 0.25f);
                if (lifeComp != null && dmg > 0)
                {
                    if (_methodApplyLifeDamage == null)
                    {
                        Type tDmgType = GameBridge.GameAssembly?.GetType("ZX.ZXDamageType");
                        if (tDmgType != null)
                            _methodApplyLifeDamage = AccessTools.Method(lifeComp.GetType(), ObfuscatedSymbols.Method_CLife_ApplyDamage, new[] { typeof(int), typeof(bool), tDmgType });
                    }
                    if (_methodApplyLifeDamage != null)
                    {
                        Type tDmgType = _methodApplyLifeDamage.GetParameters()[2].ParameterType;
                        _methodApplyLifeDamage.Invoke(lifeComp, new object[] { dmg, false, Enum.ToObject(tDmgType, 0) });
                    }
                }
            }

            __0?.Invoke();
            return false;
        }
    }

    [HarmonyPatch]
    public static class CustomCodeVarsGiveResourcesMirrorPatch
    {
        private static readonly string[] MethodNames = { "GiveGold", "GiveWood", "GiveStone", "GiveIron", "GiveOil" };

        public static IEnumerable<MethodBase> TargetMethods()
        {
            if (GameBridge.TypeZXCodeVariablesAndFunctions == null)
                yield break;
            for (int i = 0; i < MethodNames.Length; i++)
            {
                var m = AccessTools.Method(GameBridge.TypeZXCodeVariablesAndFunctions, MethodNames[i], new[] { typeof(int) });
                if (m != null) yield return m;
            }
        }

        [HarmonyPrefix]
        public static bool Prefix(MethodBase __originalMethod, int __0)
        {
            if (__0 == 0 || !CoopSessionManager.IsSessionActive || !CoopSessionManager.IsMultiFactionActive)
                return true;
            string methodName = __originalMethod?.Name;
            int g = methodName == "GiveGold" ? __0 : 0;
            int w = methodName == "GiveWood" ? __0 : 0;
            int s = methodName == "GiveStone" ? __0 : 0;
            int ir = methodName == "GiveIron" ? __0 : 0;
            int o = methodName == "GiveOil" ? __0 : 0;
            return !CustomLevelRuntimeManager.TryMirrorCodeVarGiveToAliveFactions(g, w, s, ir, o);
        }
    }

    [HarmonyPatch]
    public static class CustomCodeVarsGiveEntitiesMirrorPatch
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeZXCodeVariablesAndFunctions != null
                ? AccessTools.Method(GameBridge.TypeZXCodeVariablesAndFunctions, "GiveEntities", new[] { typeof(string), typeof(int) })
                : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(string __0, int __1)
        {
            if (string.IsNullOrEmpty(__0) || __1 <= 0 || !CoopSessionManager.IsSessionActive || !CoopSessionManager.IsMultiFactionActive)
                return true;
            return !CustomLevelRuntimeManager.TryMirrorCodeVarGiveToAliveFactions(0, 0, 0, 0, 0, __0, __1);
        }

        [HarmonyPostfix]
        public static void Postfix()
        {
            if (CoopSessionManager.IsSessionActive)
                CommandExecutor.RequestCommandPanelRefresh();
        }
    }

    // ========================================================================
    // 6. All 5 ZXMessageBox Custom-Script Modal Intercepts + ZXWindow.Hide
    // ========================================================================

    [HarmonyPatch]
    public static class MsgBoxAskForOptionSyncPatch
    {
        public static MethodBase TargetMethod()
        {
            if (GameBridge.TypeZXMessageBoxHelper == null || GameBridge.TypeZXWindowMessage == null)
                return null;
            return AccessTools.Method(
                GameBridge.TypeZXMessageBoxHelper,
                ObfuscatedSymbols.Method_MsgBox_AskForOption,
                new[] { typeof(bool), GameBridge.TypeZXWindowMessage, typeof(Action<int>), typeof(Action), typeof(string[]) });
        }

        [HarmonyPrefix]
        public static bool Prefix(object __1, ref Action<int> __2, ref Action __3, string[] __4, out int __state)
        {
            __state = 0;
            if (OneSixTwoZeroZeroManager.IsInTechShopReplay)
            {
                if (OneSixTwoZeroZeroManager.TryPopTechShopReplayChoice(__4?.Length ?? 0, out int chosenIdx))
                    __2?.Invoke(chosenIdx);
                else
                    __3?.Invoke();
                return false;
            }
            if (OneSixTwoZeroZeroManager.IsLocalTechShopBrowsing)
            {
                Action<int> origAccept = __2;
                Action origCancel = __3;
                __2 = idx =>
                {
                    OneSixTwoZeroZeroManager.RecordLocalTechShopChoice(idx);
                    origAccept?.Invoke(idx);
                };
                __3 = () =>
                {
                    OneSixTwoZeroZeroManager.EndLocalTechShopBrowsing();
                    origCancel?.Invoke();
                };
                return true;
            }

            Action<int> wAccept = __2;
            Action wCancel = __3;
            Action dummyOk = null;
            if (CustomLevelRuntimeManager.TryInterceptMessageBoxCall(0, __1, __2, __3, null, __4, ref wAccept, ref wCancel, ref dummyOk, out __state))
            {
                __2 = wAccept;
                __3 = wCancel;
            }
            return true;
        }

        [HarmonyPostfix]
        public static void Postfix(object __result, int __state)
        {
            if (__state != 0 && __result != null)
                CustomLevelRuntimeManager.RegisterTrackedWindow(__state, __result);
        }
    }

    [HarmonyPatch]
    public static class MsgBoxShowMessageSyncPatch
    {
        public static MethodBase TargetMethod()
        {
            if (GameBridge.TypeZXMessageBoxHelper == null || GameBridge.TypeZXWindowMessage == null)
                return null;
            return AccessTools.Method(
                GameBridge.TypeZXMessageBoxHelper,
                ObfuscatedSymbols.Method_MsgBox_ShowWindowMsg,
                new[] { GameBridge.TypeZXWindowMessage, typeof(Action) });
        }

        [HarmonyPrefix]
        public static bool Prefix(object __0, ref Action __1, out int __state)
        {
            __state = 0;
            if (OneSixTwoZeroZeroManager.IsInTechShopReplay || CustomLevelRuntimeManager.IsSuppressingInnerPerPlayerModal)
            {
                __1?.Invoke();
                return false;
            }
            if (OneSixTwoZeroZeroManager.IsLocalTechShopBrowsing)
                return true;

            Action<int> dummyAccept = null;
            Action dummyCancel = null;
            Action wOk = __1;
            if (CustomLevelRuntimeManager.TryInterceptMessageBoxCall(1, __0, null, null, __1, null, ref dummyAccept, ref dummyCancel, ref wOk, out __state))
                __1 = wOk;
            return true;
        }

        [HarmonyPostfix]
        public static void Postfix(object __result, int __state)
        {
            if (__state != 0 && __result != null)
                CustomLevelRuntimeManager.RegisterTrackedWindow(__state, __result);
        }
    }

    [HarmonyPatch]
    public static class MsgBoxGiveResourcesSyncPatch
    {
        public static MethodBase TargetMethod()
        {
            if (GameBridge.TypeZXMessageBoxHelper == null || GameBridge.TypeZXWindowMessage == null || GameBridge.TypeZXResourcesPack == null)
                return null;
            return AccessTools.Method(
                GameBridge.TypeZXMessageBoxHelper,
                ObfuscatedSymbols.Method_MsgBox_GiveResources,
                new[] { GameBridge.TypeZXResourcesPack, GameBridge.TypeZXWindowMessage, typeof(Action), typeof(bool) });
        }

        [HarmonyPrefix]
        public static bool Prefix(object __0, object __1, ref Action __2, bool __3, out int __state)
        {
            __state = 0;
            object pack = __0;
            bool addExceeding = __3;
            Action userOk = __2;
            Action replayApplyAndOk = () =>
            {
                if (CoopSessionManager.IsMultiFactionActive)
                    CustomLevelRuntimeManager.ApplySharedMultiFactionResourcesPack(pack, addExceeding);
                else
                    GameBridge.AddResourcesPackToColony(pack, addExceeding);
                userOk?.Invoke();
            };

            if (OneSixTwoZeroZeroManager.IsInTechShopReplay)
            {
                replayApplyAndOk();
                return false;
            }
            if (OneSixTwoZeroZeroManager.IsLocalTechShopBrowsing)
                return true;

            Action<int> dummyAccept = null;
            Action dummyCancel = null;
            Action wOk = __2;
            if (CustomLevelRuntimeManager.TryInterceptMessageBoxCall(2, __1, null, null, replayApplyAndOk, null, ref dummyAccept, ref dummyCancel, ref wOk, out __state, pendingModalPack: pack))
                __2 = wOk;
            return true;
        }

        [HarmonyPostfix]
        public static void Postfix(object __result, int __state)
        {
            if (__state != 0 && __result != null)
                CustomLevelRuntimeManager.RegisterTrackedWindow(__state, __result);
        }
    }

    [HarmonyPatch]
    public static class MsgBoxGiveBonusEntitiesSyncPatch
    {
        public static MethodBase TargetMethod()
        {
            if (GameBridge.TypeZXMessageBoxHelper == null || GameBridge.TypeZXWindowMessage == null || GameBridge.TypeZXEntityBonusPack == null)
                return null;
            return AccessTools.Method(
                GameBridge.TypeZXMessageBoxHelper,
                ObfuscatedSymbols.Method_MsgBox_GiveBonusEntities,
                new[] { GameBridge.TypeZXWindowMessage, GameBridge.TypeZXEntityBonusPack, typeof(Action) });
        }

        [HarmonyPrefix]
        public static bool Prefix(object __0, object __1, ref Action __2, out int __state)
        {
            __state = 0;
            object pack = __1;
            Action userOk = __2;
            Action replayApplyAndOk = () =>
            {
                if (CoopSessionManager.IsMultiFactionActive)
                    CustomLevelRuntimeManager.ApplySharedMultiFactionBonusPack(pack, OneSixTwoZeroZeroManager.IsInTechShopReplay ? OneSixTwoZeroZeroManager.TechShopReplayPlayerId : CustomLevelRuntimeManager.SharedMultiFactionPickerSlot);
                else
                    GameBridge.AddEntityBonusPackToColony(pack);
                userOk?.Invoke();
            };

            if (OneSixTwoZeroZeroManager.IsInTechShopReplay)
            {
                replayApplyAndOk();
                return false;
            }
            if (OneSixTwoZeroZeroManager.IsLocalTechShopBrowsing)
                return true;

            Action<int> dummyAccept = null;
            Action dummyCancel = null;
            Action wOk = __2;
            if (CustomLevelRuntimeManager.TryInterceptMessageBoxCall(3, __0, null, null, replayApplyAndOk, null, ref dummyAccept, ref dummyCancel, ref wOk, out __state, pendingModalPack: pack))
                __2 = wOk;
            return true;
        }

        [HarmonyPostfix]
        public static void Postfix(object __result, int __state)
        {
            if (__state != 0 && __result != null)
                CustomLevelRuntimeManager.RegisterTrackedWindow(__state, __result);
        }
    }

    [HarmonyPatch]
    public static class MsgBoxGiveBonusTechsSyncPatch
    {
        public static MethodBase TargetMethod()
        {
            if (GameBridge.TypeZXMessageBoxHelper == null || GameBridge.TypeZXWindowMessage == null || GameBridge.TypeZXCommand == null)
                return null;
            Type listCmdType = typeof(List<>).MakeGenericType(GameBridge.TypeZXCommand);
            return AccessTools.Method(
                GameBridge.TypeZXMessageBoxHelper,
                ObfuscatedSymbols.Method_MsgBox_GiveBonusTechs,
                new[] { GameBridge.TypeZXWindowMessage, listCmdType, typeof(Action) });
        }

        [HarmonyPrefix]
        public static bool Prefix(object __0, IList __1, ref Action __2, out int __state)
        {
            __state = 0;
            IList techList = __1;
            Action userOk = __2;
            Action replayGrantAndOk = () =>
            {
                if (CoopSessionManager.IsMultiFactionActive && techList != null)
                {
                    var aliveSlots = MultiWaveSwarmContext.CollectAlivePlayerSlots(out _);
                    if (aliveSlots.Count > 0)
                    {
                        for (int s = 1; s < aliveSlots.Count; s++)
                        {
                            byte pid = aliveSlots[s];
                            FactionContextManager.PushContext(pid);
                            try
                            {
                                for (int i = 0; i < techList.Count; i++)
                                    GameBridge.GrantTechnologyCommand(techList[i]);
                            }
                            finally
                            {
                                FactionContextManager.PopContext();
                            }
                        }

                        FactionContextManager.PushContext(aliveSlots[0]);
                        try
                        {
                            userOk?.Invoke();
                        }
                        finally
                        {
                            FactionContextManager.PopContext();
                        }
                    }
                    else
                    {
                        userOk?.Invoke();
                    }
                }
                else
                {
                    userOk?.Invoke();
                }
            };

            if (OneSixTwoZeroZeroManager.IsInTechShopReplay)
            {
                replayGrantAndOk();
                return false;
            }
            if (OneSixTwoZeroZeroManager.IsLocalTechShopBrowsing)
                return true;

            Action<int> dummyAccept = null;
            Action dummyCancel = null;
            Action wOk = __2;
            if (CustomLevelRuntimeManager.TryInterceptMessageBoxCall(4, __0, null, null, replayGrantAndOk, null, ref dummyAccept, ref dummyCancel, ref wOk, out __state))
                __2 = wOk;
            return true;
        }

        [HarmonyPostfix]
        public static void Postfix(object __result, int __state)
        {
            if (__state != 0 && __result != null)
                CustomLevelRuntimeManager.RegisterTrackedWindow(__state, __result);
        }
    }

    [HarmonyPatch]
    public static class SuppressPrematureUiPackApplyPatch
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            if (GameBridge.TypeZXResourcesPack != null)
            {
                var mRes = AccessTools.Method(GameBridge.TypeZXResourcesPack, ObfuscatedSymbols.Method_ResourcesPack_AddToColony, new[] { typeof(bool) });
                if (mRes != null) yield return mRes;
            }
            if (GameBridge.TypeZXEntityBonusPack != null)
            {
                var mBonus = AccessTools.Method(GameBridge.TypeZXEntityBonusPack, ObfuscatedSymbols.Method_EntityBonusPack_AddToColony, Type.EmptyTypes);
                if (mBonus != null) yield return mBonus;
            }
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance)
        {
            if (CoopSessionManager.IsSessionActive
                && !CommandExecutor.IsReplayingCommand
                && !CustomLevelRuntimeManager.IsSuppressingInnerPerPlayerModal
                && CustomLevelRuntimeManager.IsPendingModalPack(__instance))
            {
                // Suppress premature local UI button AddToColony ONLY for the pack owned by an
                // active synced modal; silent (ShowWindow=false) reward packs pass through untouched.
                return false;
            }
            return true;
        }

        [HarmonyPostfix]
        public static void Postfix(bool __runOriginal)
        {
            if (__runOriginal && CoopSessionManager.IsSessionActive)
                CommandExecutor.RequestCommandPanelRefresh();
        }
    }

    [HarmonyPatch]
    public static class SyncedCustomZxWindowHidePatch
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeZXWindow != null
                ? AccessTools.Method(GameBridge.TypeZXWindow, ObfuscatedSymbols.Method_ZXWindow_Hide, new[] { typeof(Action) })
                : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance, Action __0)
        {
            if (__instance == null || CustomLevelRuntimeManager.IsClosingWindowFromReplay)
                return true;
            if (!CustomLevelRuntimeManager.IsTrackedSyncedWindow(__instance))
                return true;

            // Remove modal immediately (bypassing 150ms fade and premature Paused = _PreviousPaused)
            // and invoke the wrapped submission delegate immediately.
            GameBridge.RemoveModalWindowImmediate(__instance);
            __0?.Invoke();
            return false;
        }
    }

    // ========================================================================
    // 7. Shared TheInn 3-Player Mirrored Mercenary Store Patches
    // ========================================================================

    [HarmonyPatch]
    public static class SharedTheInnOnUpdateMirrorPatch
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeTheInn != null
                ? AccessTools.DeclaredMethod(GameBridge.TypeTheInn, "OnUpdate", Type.EmptyTypes)
                : null;
        }

        [HarmonyPrefix]
        public static void Prefix(DXEntity __instance, out int __state)
        {
            CoopSharedInnStore.BeginInnUpdate(__instance, out __state);
        }

        [HarmonyFinalizer]
        public static void Finalizer(DXEntity __instance, int __state)
        {
            CoopSharedInnStore.EndInnUpdate(__instance, __state);
        }
    }

    [HarmonyPatch]
    public static class SharedTheInnGetMercenariesPatch
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeTheInn != null
                ? AccessTools.Method(GameBridge.TypeTheInn, ObfuscatedSymbols.Method_TheInn_GetMercenaries, Type.EmptyTypes)
                : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(DXEntity __instance, ref List<DXEntityTemplate> __result)
        {
            var store = CoopSharedInnStore.TryGetActivePlayerStore(__instance);
            if (store != null)
            {
                __result = store;
                return false;
            }
            return true;
        }
    }
}
