using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using HarmonyLib;
using TABCoopMod.Bootstrap;
using TABCoopMod.Core;
using TABCoopMod.Patches;
using Xunit;

namespace TABCoopMod.Tests
{
    public sealed class ReflectionAndHarmonyContractTests
    {
        [Fact]
        public void GameBridge_InitializeAndValidate_HasZeroMissingBindings()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            Assert.True(GameBridge.IsInitialized);
            Assert.NotNull(GameBridge.GameAssembly);
            Assert.NotNull(GameBridge.EngineAssembly);
            Assert.NotNull(GameBridge.TypeZXGame);
            Assert.NotNull(GameBridge.TypeZXSystem);
            Assert.NotNull(GameBridge.TypeZXSystemGameLevel);
            Assert.NotNull(GameBridge.TypeZXSystemMainMenu);
            Assert.NotNull(GameBridge.TypeZXEntity);
            Assert.NotNull(GameBridge.TypeZXCommandTarget);
            Assert.NotNull(GameBridge.TypeStructure);
            Assert.NotNull(GameBridge.TypeBuilding);
            Assert.NotNull(GameBridge.TypeZombie);
            Assert.NotNull(GameBridge.TypeInteract);
            Assert.NotNull(GameBridge.TypePickableItem);
        }

        private sealed class FakeMiniMapColorEntity
        {
            public System.Drawing.Color? MiniMapColor => System.Drawing.Color.DodgerBlue;
        }

        [Fact]
        public void MultiFactionMinimapColorAndRepaintBindings_ResolveAcrossCasings()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            MethodInfo vanillaGetter = GameBridge.FindMinimapColorGetter(GameBridge.TypeZXEntity);
            Assert.NotNull(vanillaGetter);
            Assert.Equal(vanillaGetter, Patch_ZXEntity_MinimapColor_MultiFaction.TargetMethod());

            MethodInfo modLoaderCasingGetter = GameBridge.FindMinimapColorGetter(typeof(FakeMiniMapColorEntity));
            Assert.NotNull(modLoaderCasingGetter);
            Assert.Equal("get_MiniMapColor", modLoaderCasingGetter.Name);

            MethodInfo repaintMethod = GameBridge.MethodMapLayersRepaintEntities;
            Assert.NotNull(repaintMethod);
            Assert.Equal(typeof(void), repaintMethod.ReturnType);
            Assert.Empty(repaintMethod.GetParameters());
            Assert.False(repaintMethod.IsStatic);
        }

        private static FieldInfo[] GetRuntimeSwitchableSymbolFields()
        {
            return typeof(ObfuscatedSymbols)
                .GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(f => f.FieldType == typeof(string) && !f.IsLiteral)
                .ToArray();
        }

        private static Dictionary<string, string> CaptureSymbolValues(FieldInfo[] symbolFields)
        {
            var values = new Dictionary<string, string>(symbolFields.Length, StringComparer.Ordinal);
            foreach (FieldInfo f in symbolFields)
                values[f.Name] = f.GetValue(null) as string;
            return values;
        }

        private static void RestoreSymbolValues(FieldInfo[] symbolFields, IReadOnlyDictionary<string, string> vanillaValues)
        {
            // ApplyRuntimeProfile(true) is a one-way startup switch; restore vanilla field values & flag for subsequent tests.
            foreach (FieldInfo f in symbolFields)
            {
                if (vanillaValues.TryGetValue(f.Name, out string orig))
                    f.SetValue(null, orig);
            }
            PropertyInfo pApplied = typeof(ObfuscatedSymbols).GetProperty("IsModLoaderProfileApplied", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            pApplied?.GetSetMethod(nonPublic: true)?.Invoke(null, new object[] { false });
            FieldInfo fApplied = typeof(ObfuscatedSymbols).GetField("IsModLoaderProfileApplied", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            fApplied?.SetValue(null, false);
        }

        [Fact]
        public void ObfuscatedSymbols_DualRuntimeProfiles_HaveNoNullOrEmptyEntries()
        {
            FieldInfo[] symbolFields = GetRuntimeSwitchableSymbolFields();
            Assert.True(symbolFields.Length >= 350, $"Expected >=350 runtime-switchable symbol fields, got {symbolFields.Length}.");

            ObfuscatedSymbols.ApplyRuntimeProfile(false);
            var vanillaValues = CaptureSymbolValues(symbolFields);
            foreach (FieldInfo f in symbolFields)
                Assert.False(string.IsNullOrWhiteSpace(vanillaValues[f.Name]), $"Vanilla symbol '{f.Name}' is null or empty.");

            var modLoaderValues = new Dictionary<string, string>(symbolFields.Length, StringComparer.Ordinal);

            try
            {
                ObfuscatedSymbols.ApplyRuntimeProfile(true);
                int switchedCount = 0;
                foreach (FieldInfo f in symbolFields)
                {
                    string val = f.GetValue(null) as string;
                    Assert.False(string.IsNullOrWhiteSpace(val), $"TABModLoader symbol '{f.Name}' is null or empty.");
                    modLoaderValues[f.Name] = val;
                    if (!string.Equals(val, vanillaValues[f.Name], StringComparison.Ordinal))
                        switchedCount++;
                }

                Assert.True(switchedCount >= 200, $"Expected TABModLoader profile to remap >=200 obfuscated symbols, but only {switchedCount} changed.");

                // Guard against adding new vanilla #=z... symbols without mapping them in ApplyRuntimeProfile(true).
                var unmappedObfuscated = symbolFields
                    .Where(f => !string.Equals(f.Name, nameof(ObfuscatedSymbols.Type_ZXSteamManager), StringComparison.Ordinal)
                             && !string.Equals(f.Name, nameof(ObfuscatedSymbols.Method_SteamMgr_RunCallbacks), StringComparison.Ordinal))
                    .Where(f => (modLoaderValues[f.Name] ?? string.Empty).Contains("#="))
                    .Select(f => $"{f.Name}={modLoaderValues[f.Name]}")
                    .ToArray();
                Assert.True(unmappedObfuscated.Length == 0,
                    "Found unmapped obfuscated symbol(s) under ApplyRuntimeProfile(true):\n" + string.Join("\n", unmappedObfuscated));

                // Guard critical MainMenu & CampaignHub deobfuscated mappings (verified against TABModLoader v1.1.9).
                Assert.Equal("BCampaign_Activated", ObfuscatedSymbols.Method_MainMenu_OnNewCampaign);
                Assert.Equal("GetEntitiesInEffectAreaFromActor", ObfuscatedSymbols.Method_ZXCommand_GetTargetsInAttackArea);
                Assert.Equal("UpdateByBeingAttacked", ObfuscatedSymbols.Method_CEntityWatcher_AlertOnAttack);
                Assert.Equal("ActionTarget", ObfuscatedSymbols.Field_BData_ActionTarget);
                Assert.Equal("EntityRef", ObfuscatedSymbols.Field_ZXCommandTarget_EntityRef);
                Assert.Equal("ShowCampaignDashboard", ObfuscatedSymbols.Method_ZXGame_ExitLevelToCampaign);
                Assert.Equal("ShowVideo", ObfuscatedSymbols.Method_ZXGame_PlayVideo);
                Assert.Equal("ShowCreditsScreen", ObfuscatedSymbols.Method_ZXGame_ShowCampaignCompleted);
                Assert.Equal("UpdateSection", ObfuscatedSymbols.Method_CampaignSys_SetSection);
                Assert.Equal("ChangeDifficulty", ObfuscatedSymbols.Method_CampaignSys_ShowDifficultyDlg);
                Assert.Equal("CheckHeroSelection", ObfuscatedSymbols.Method_CampaignSys_ShowHeroChooseDlg);
                Assert.Equal("ShowGameNews", ObfuscatedSymbols.Method_CampaignSys_ShowNewsDlg);
                Assert.Equal("ShowEndMissionWindow", ObfuscatedSymbols.Method_CampaignSys_ShowMissionEndStats);
                Assert.Equal("ShowMissionInfoWindow", ObfuscatedSymbols.Method_CampaignSys_ShowMissionInLevelDlg);
                Assert.Equal("ShowCampaignStatsWindow", ObfuscatedSymbols.Method_CampaignSys_ShowCampaignScoreDlg);
                Assert.Equal("UpdateTreeResearch", ObfuscatedSymbols.Method_CampaignSys_RefreshResearchTree);
                Assert.Equal("LoadPageHero", ObfuscatedSymbols.Method_CampaignSys_RefreshHeroPanel);
                Assert.Equal("UpdatePageHero", ObfuscatedSymbols.Method_CampaignSys_RefreshHeroPerks);
                Assert.Equal("PlaceCameraOnWorldMap", ObfuscatedSymbols.Method_CampaignSys_PanToWorldPoint);
                Assert.Equal("CreateMissionInfoWindow", ObfuscatedSymbols.Method_CampaignSys_OpenMissionWindow);
                Assert.Equal("LoadPageMissions", ObfuscatedSymbols.Method_CampaignSys_InitWorldMap);
                Assert.Equal("_AllowInteraction", ObfuscatedSymbols.Field_CampaignSys_InputEnabled);
                Assert.Equal("_OMissionSection", ObfuscatedSymbols.Field_CampaignSys_WorldMapObj);
                Assert.Equal("_CameraScalingTarget", ObfuscatedSymbols.Field_CampaignSys_WorldMapZoom);
                Assert.Equal("_OTreeResearch", ObfuscatedSymbols.Field_CampaignSys_TechTreeCtrl);
                Assert.Equal("_OHeroSection", ObfuscatedSymbols.Field_CampaignSys_HeroPanelObj);
                Assert.Equal("_ODashboard", ObfuscatedSymbols.Field_CampaignSys_RootHudObj);
                Assert.Equal("_OMissions", ObfuscatedSymbols.Field_CampaignSys_MissionObjList);
                Assert.Equal("_ORowContent", ObfuscatedSymbols.Field_CampaignSys_HudStripObj);
                Assert.Equal("UpdateAvailableMissions", ObfuscatedSymbols.Method_CampaignState_UnlockRefresh);
                Assert.Equal("UndoUnlockResearch", ObfuscatedSymbols.Method_CampaignState_RefundResearch);
                Assert.Equal("UnlockPerk", ObfuscatedSymbols.Method_CampaignState_BuyHeroPerk);
                Assert.Equal("UndoPerkTaken", ObfuscatedSymbols.Method_CampaignState_RefundHeroPerk);
                Assert.Equal("set_LastMissionPlayed", ObfuscatedSymbols.Method_CampaignState_SetLastMission);
                Assert.Equal("GetRandomRoamingPosition", ObfuscatedSymbols.Field_ZXBehaviour_PickRoamingCell);
                Assert.Equal("UnitShouldAttackCommandCenter", ObfuscatedSymbols.Field_ZXBehaviour_AttackCCCheck);
                Assert.Equal("GetClosestCommandCenterPosition", ObfuscatedSymbols.Field_ZXBehaviour_SetInfectedDestiny);
                Assert.Equal("GetCommandCenterPosition", ObfuscatedSymbols.Field_ZXBehaviour_SetInfectedDestiny2);
                Assert.Equal("GetCommandCenterAsTarget", ObfuscatedSymbols.Field_ZXBehaviour_TargetCurrentCC);
                Assert.Equal("GetNearestBuilding", ObfuscatedSymbols.Method_ZXBehaviour_FindBuildingOrCC);
                Assert.Equal("GetNearestEnabledBuilding", ObfuscatedSymbols.Method_ZXBehaviour_FindEnabledBldgOrCC);
                Assert.Equal("ColonistGetRandomFarmPosition", ObfuscatedSymbols.Field_ZXBehaviour_PickFarmCell);
                Assert.Equal("WatchForEnemies", ObfuscatedSymbols.Method_ZXBehaviour_WatchIntervalGate);
            }
            finally
            {
                RestoreSymbolValues(symbolFields, vanillaValues);
            }

            foreach (FieldInfo f in symbolFields)
            {
                string restored = f.GetValue(null) as string;
                Assert.Equal(vanillaValues[f.Name], restored);
            }
        }

        [Fact]
        public void ObfuscatedSymbols_ModLoaderZXBehaviourFields_MatchVanillaNodeNames()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            FieldInfo[] symbolFields = GetRuntimeSwitchableSymbolFields();
            var vanillaValues = CaptureSymbolValues(symbolFields);

            Type tBeh = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXBehaviour);
            Assert.NotNull(tBeh);

            FieldInfo[] zxBehaviourFields = symbolFields
                .Where(f => f.Name.StartsWith("Field_ZXBehaviour_", StringComparison.Ordinal))
                .ToArray();
            Assert.NotEmpty(zxBehaviourFields);

            var expectedNodeNames = new Dictionary<string, string>(zxBehaviourFields.Length, StringComparer.Ordinal);
            foreach (FieldInfo symField in zxBehaviourFields)
            {
                string vanillaFieldName = vanillaValues[symField.Name];
                FieldInfo behField = tBeh.GetField(vanillaFieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                Assert.NotNull(behField);

                object node = behField.GetValue(null);
                Assert.NotNull(node);

                string nodeName = AccessTools.Property(node.GetType(), "Name")?.GetValue(node) as string;
                Assert.False(string.IsNullOrWhiteSpace(nodeName), $"ZXBehaviour.{vanillaFieldName} returned empty DXNode.Name.");
                expectedNodeNames[symField.Name] = nodeName;
            }

            try
            {
                ObfuscatedSymbols.ApplyRuntimeProfile(true);
                foreach (FieldInfo symField in zxBehaviourFields)
                {
                    string modLoaderFieldName = symField.GetValue(null) as string;
                    Assert.Equal(expectedNodeNames[symField.Name], modLoaderFieldName);
                }
            }
            finally
            {
                RestoreSymbolValues(symbolFields, vanillaValues);
            }
        }

        [Fact]
        public void AllHarmonyPatchClasses_ResolveNonNullTargets_AndValidHookMethods()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            Type[] allTypes = typeof(ModEntry).Assembly.GetTypes();
            Type[] patchTypes = allTypes
                .Where(t => t.GetCustomAttributes(typeof(HarmonyPatch), inherit: true).Length > 0)
                .ToArray();

            Assert.True(patchTypes.Length >= 200, $"Expected >=200 [HarmonyPatch] classes, found {patchTypes.Length}.");

            var failures = new List<string>();
            const BindingFlags StaticAll = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags InstanceOrStaticAll = StaticAll | BindingFlags.Instance;

            foreach (Type pt in patchTypes)
            {
                foreach (MethodInfo m in pt.GetMethods(InstanceOrStaticAll))
                {
                    bool isNamedHook = m.Name == "Prefix" || m.Name == "Postfix" || m.Name == "Transpiler" || m.Name == "Finalizer"
                        || m.Name == "TargetMethod" || m.Name == "TargetMethods" || m.Name == "Prepare";
                    bool hasHookAttr = m.GetCustomAttributes(typeof(HarmonyPrefix), false).Length > 0
                        || m.GetCustomAttributes(typeof(HarmonyPostfix), false).Length > 0
                        || m.GetCustomAttributes(typeof(HarmonyTranspiler), false).Length > 0
                        || m.GetCustomAttributes(typeof(HarmonyFinalizer), false).Length > 0;

                    if ((isNamedHook || hasHookAttr) && !m.IsStatic)
                        failures.Add($"{pt.FullName}.{m.Name} must be static for Harmony.");
                }

                MethodInfo prepare = pt.GetMethod("Prepare", StaticAll, null, Type.EmptyTypes, null);
                if (prepare != null && prepare.ReturnType == typeof(bool))
                {
                    bool shouldApply = (bool)prepare.Invoke(null, null);
                    if (!shouldApply)
                        continue;
                }

                MethodInfo tm = pt.GetMethod("TargetMethod", StaticAll, null, Type.EmptyTypes, null);
                MethodInfo tms = pt.GetMethod("TargetMethods", StaticAll, null, Type.EmptyTypes, null);

                if (tm != null)
                {
                    try
                    {
                        var target = tm.Invoke(null, null) as MethodBase;
                        if (target == null)
                            failures.Add($"{pt.FullName}.TargetMethod() returned null.");
                        else
                            ValidateHookInstanceParameters(pt, target, failures);
                    }
                    catch (Exception ex)
                    {
                        failures.Add($"{pt.FullName}.TargetMethod() threw {ex.InnerException?.GetType().Name ?? ex.GetType().Name}: {ex.InnerException?.Message ?? ex.Message}");
                    }
                }
                else if (tms != null)
                {
                    try
                    {
                        var enumerable = tms.Invoke(null, null) as IEnumerable;
                        var resolvedList = new List<MethodBase>();
                        if (enumerable != null)
                        {
                            foreach (object item in enumerable)
                            {
                                if (item is MethodBase mb)
                                    resolvedList.Add(mb);
                                else
                                    failures.Add($"{pt.FullName}.TargetMethods() yielded a null MethodBase element.");
                            }
                        }
                        if (resolvedList.Count == 0)
                            failures.Add($"{pt.FullName}.TargetMethods() yielded 0 targets.");
                    }
                    catch (Exception ex)
                    {
                        failures.Add($"{pt.FullName}.TargetMethods() threw {ex.InnerException?.GetType().Name ?? ex.GetType().Name}: {ex.InnerException?.Message ?? ex.Message}");
                    }
                }
            }

            Assert.True(failures.Count == 0, "Harmony contract failures:\n" + string.Join("\n", failures));
        }

        [Fact]
        public void MultiHookHarmonyClasses_PreserveDeterministicTypeDefOrder()
        {
            Type[] patchTypes = typeof(ModEntry).Assembly.GetTypes()
                .Where(t => t.GetCustomAttributes(typeof(HarmonyPatch), inherit: true).Length > 0)
                .ToArray();

            int IndexOfPatch(string simpleName)
            {
                for (int i = 0; i < patchTypes.Length; i++)
                {
                    if (string.Equals(patchTypes[i].Name, simpleName, StringComparison.Ordinal))
                        return i;
                }
                return -1;
            }

            void AssertRegisteredBefore(string earlier, string later)
            {
                int idxA = IndexOfPatch(earlier);
                int idxB = IndexOfPatch(later);
                Assert.True(idxA >= 0, $"Patch class '{earlier}' not found.");
                Assert.True(idxB >= 0, $"Patch class '{later}' not found.");
                Assert.True(idxA < idxB, $"Expected '{earlier}' (#{idxA}) to register before '{later}' (#{idxB}).");
            }

            // Critical co-hooked game methods without explicit HarmonyPriority:
            AssertRegisteredBefore("Patch_CInfectionNest_GenerateUnits_Scheduled", "ScopedEntityAndComponentRngPatch");
            AssertRegisteredBefore("ScopedEntityAndComponentRngPatch", "ScopedSpawnerGuidIsolationPatch");
            AssertRegisteredBefore("LevelEventTriggerPatch", "ScopedLevelEventRngPatch");
            AssertRegisteredBefore("ScopedLevelEventRngPatch", "FinalSwarmRoamerStaggerPatch");
            AssertRegisteredBefore("VisualVfxIsolationPatch", "CosmeticColonistSpawnThrottlePatch");
            AssertRegisteredBefore("DXPhysicWorldClearPatch", "PhysicWorldClear1uPatch");
        }

        [Fact]
        public void WorldSpawnScheduler_ResolversAndSourceFiles_UseCentralObfuscatedSymbolsOnly()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            MethodInfo mNoise = WorldSpawnScheduler.ResolveGetNoiseActivityCellMethod();
            Assert.NotNull(mNoise);
            Assert.Equal(ObfuscatedSymbols.Method_ZXEntity_DetectCellWithActivity, mNoise.Name);

            MethodInfo mSpawn = WorldSpawnScheduler.ResolveInfectionNestSpawnToSceneMethod();
            Assert.NotNull(mSpawn);
            Assert.Equal(ObfuscatedSymbols.Method_CInfectionNest_SpawnToScene, mSpawn.Name);

            string dir = AppContext.BaseDirectory;
            string srcRoot = null;
            for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
            {
                string candidate = Path.Combine(dir, "src", "TABCoopMod");
                if (File.Exists(Path.Combine(candidate, "Core", "ObfuscatedSymbols.cs")))
                {
                    srcRoot = candidate;
                    break;
                }
                dir = Path.GetDirectoryName(dir);
            }
            Assert.False(string.IsNullOrEmpty(srcRoot), "Could not locate src/TABCoopMod from test base directory.");

            var rxObfString = new Regex(@"""(?:[^""\\]|\\.)*#=[zq][^""]*""", RegexOptions.Compiled);
            var violations = new List<string>();
            foreach (string file in Directory.GetFiles(srcRoot, "*.cs", SearchOption.AllDirectories))
            {
                if (file.IndexOf("\\obj\\", StringComparison.OrdinalIgnoreCase) >= 0
                    || file.IndexOf("\\bin\\", StringComparison.OrdinalIgnoreCase) >= 0
                    || string.Equals(Path.GetFileName(file), "ObfuscatedSymbols.cs", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string[] lines = File.ReadAllLines(file);
                for (int i = 0; i < lines.Length; i++)
                {
                    string ln = lines[i];
                    string trimmed = ln.TrimStart();
                    if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith("*", StringComparison.Ordinal))
                        continue;

                    int commentIdx = ln.IndexOf("//", StringComparison.Ordinal);
                    string codePart = commentIdx >= 0 ? ln.Substring(0, commentIdx) : ln;
                    if (rxObfString.IsMatch(codePart))
                        violations.Add($"{Path.GetFileName(file)}:{i + 1}: {trimmed}");
                }
            }

            Assert.True(violations.Count == 0,
                "Found hardcoded obfuscated string literal(s) outside ObfuscatedSymbols.cs:\n" + string.Join("\n", violations));
        }

        [Fact]
        public void AllCompiledDynamicMethods_PassClrJitVerification_WithoutInvalidProgramException()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            Assembly modAsm = typeof(ModEntry).Assembly;
            const BindingFlags StaticAll = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

            // Trigger every static DynamicMethod initializer across Core, Determinism, Patches, and Testing.
            var initializerNames = new HashSet<string>(StringComparer.Ordinal)
            {
                "EnsureMeta",
                "EnsureInit",
                "EnsureFastDelegates",
                "EnsureFastDelegate",
                "EnsureEndgameMeta",
                "EnsureDelegates",
                "EnsureFastPerfDelegates",
                "EnsureFastEconomyPerfDelegates",
                "EnsureOverlayFastDelegates",
                "EnsureFastRunLogicBody",
                "EnsureMergedPhysicsReadbackDelegates",
                "EnsureRawEntityPosDelegates",
                "PrewarmFastDelegates",
                "PrewarmFastDelegate",
                "EnsureFixedCacheMeta",
                "EnsureRawCellDelegate",
                "EnsureSceneRenderDelegates",
                "TryCompileFastPerfDelegates",
            };

            foreach (Type t in modAsm.GetTypes())
            {
                if (string.IsNullOrEmpty(t.Namespace))
                    continue;
                foreach (MethodInfo m in t.GetMethods(StaticAll))
                {
                    if (m.GetParameters().Length != 0 || !initializerNames.Contains(m.Name))
                        continue;
                    try { m.Invoke(null, null); } catch { }
                }
            }

            // Also warm parameterized DynamicMethod factories that bind against concrete game types.
            Type tResGen = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CResourceGenerator);
            MethodInfo mResGenBind = typeof(Patch_CResourceGenerator_UpdateSceneObject_Guard)
                .GetMethod("EnsureBound", StaticAll, null, new[] { typeof(Type) }, null);
            if (tResGen != null && mResGenBind != null)
                mResGenBind.Invoke(null, new object[] { tResGen });

            Type tNest = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CInfectionNest);
            MethodInfo mNestFactory = typeof(WorldSpawnScheduler)
                .GetMethod("GetOrCreateNestListFactory", StaticAll, null, new[] { typeof(Type) }, null);
            if (tNest != null && mNestFactory != null)
                mNestFactory.Invoke(null, new object[] { tNest });

            int totalDynamicMethods = 0;
            var jitFailures = new List<string>();
            bool verifiedLifeUnstable = false;

            foreach (Type t in modAsm.GetTypes())
            {
                FieldInfo[] fields;
                try { fields = t.GetFields(StaticAll); }
                catch { continue; }

                foreach (FieldInfo f in fields)
                {
                    if (!typeof(Delegate).IsAssignableFrom(f.FieldType))
                        continue;
                    Delegate del = null;
                    try { del = f.GetValue(null) as Delegate; }
                    catch { continue; }
                    if (del == null)
                        continue;

                    MethodInfo meth = del.Method;
                    if (meth == null || !string.Equals(meth.GetType().Name, "RTDynamicMethod", StringComparison.Ordinal))
                        continue;

                    totalDynamicMethods++;
                    try
                    {
                        // Forces full CLR JIT compilation and IL stack/type verification on all basic blocks.
                        RuntimeHelpers.PrepareDelegate(del);
                    }
                    catch (Exception ex)
                    {
                        Exception root = ex.GetBaseException();
                        jitFailures.Add($"{t.FullName}.{f.Name} ({meth.Name}): {root.GetType().Name}: {root.Message}");
                    }

                    if (string.Equals(meth.Name, "TABCoop_SOpt_LifeUnstable", StringComparison.Ordinal))
                    {
                        verifiedLifeUnstable = true;
                        var fn = Assert.IsType<Func<DXVision.DXEntity, bool>>(del);
                        Assert.False(fn(null));
                    }
                }
            }

            Assert.True(totalDynamicMethods >= 145, $"Expected >=145 compiled DynamicMethods to be JIT-verified, found {totalDynamicMethods}.");
            Assert.True(verifiedLifeUnstable, "Expected TABCoop_SOpt_LifeUnstable DynamicMethod to be compiled and JIT-verified.");
            Assert.True(jitFailures.Count == 0,
                "DynamicMethod CLR JIT verification failed:\n" + string.Join("\n", jitFailures));
        }

        private static void ValidateHookInstanceParameters(Type patchType, MethodBase target, List<string> failures)
        {
            const BindingFlags StaticAll = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            foreach (MethodInfo hook in patchType.GetMethods(StaticAll))
            {
                if (hook.Name != "Prefix" && hook.Name != "Postfix" && hook.Name != "Finalizer")
                    continue;

                foreach (ParameterInfo p in hook.GetParameters())
                {
                    Type pType = p.ParameterType.IsByRef ? p.ParameterType.GetElementType() : p.ParameterType;
                    if (p.Name == "__instance")
                    {
                        if (target.IsStatic)
                        {
                            failures.Add($"{patchType.FullName}.{hook.Name} declares __instance, but target {target.DeclaringType?.FullName}.{target.Name} is static.");
                        }
                        else if (pType != typeof(object) && target.DeclaringType != null && !pType.IsAssignableFrom(target.DeclaringType))
                        {
                            failures.Add($"{patchType.FullName}.{hook.Name} __instance ({pType.FullName}) is not assignable from {target.DeclaringType.FullName}.");
                        }
                    }
                    else if (p.Name == "__result" && target is MethodInfo tmi)
                    {
                        if (tmi.ReturnType == typeof(void))
                        {
                            failures.Add($"{patchType.FullName}.{hook.Name} declares __result, but target {target.DeclaringType?.FullName}.{target.Name} returns void.");
                        }
                        else if (pType != typeof(object) && !pType.IsAssignableFrom(tmi.ReturnType))
                        {
                            failures.Add($"{patchType.FullName}.{hook.Name} __result ({pType.FullName}) is not assignable from return type {tmi.ReturnType.FullName}.");
                        }
                    }
                }
            }
        }
    }
}
