using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABCoopMod.Commands;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Localization;
using TABCoopMod.Sync;
using ZX;

namespace TABCoopMod.Patches
{
    // ========================================================================
    // 1. Custom Technology Registration, Params, Dynamic PanelPosition & UI
    // ========================================================================

    /// <summary>
    /// Registers the 4 native ZX.Commands.Technology instances into ZXGame.#=zCj$vlp8=
    /// once vanilla finishes populating commands and entity templates.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_ZXGame_InitCommands_RegisterCoopTechs
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeZXGame != null
                ? AccessTools.Method(GameBridge.TypeZXGame, ObfuscatedSymbols.Method_ZXGame_InitCommands, Type.EmptyTypes)
                : null;
        }

        [HarmonyPostfix]
        public static void Postfix()
        {
            CoopTechManager.EnsureCommandsRegistered();
        }
    }

    /// <summary>
    /// Intercepts ZXCommand.#=zS4$$Lew=() (rule table reload) for the 4 custom Technology
    /// instances so they never attempt to look up missing rows in ZXRules.dat.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_ZXCommand_LoadParams_CoopTech
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeZXCommand != null
                ? AccessTools.Method(GameBridge.TypeZXCommand, ObfuscatedSymbols.Method_ZXCommand_LoadParams, Type.EmptyTypes)
                : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance)
        {
            if (CoopTechManager.TryGetSpec(__instance, out var spec))
            {
                CoopTechManager.ApplyParamsForSpec(spec);
                return false;
            }
            return true;
        }
    }

    /// <summary>
    /// Dynamically assigns collision-free PanelPosition slots (1..13, avoiding 14/15 Pause/Destroy)
    /// for custom technologies when CCommandable.#=zRhI5xDfzIk02 builds the command list for
    /// SoldiersCenter, Foundry, AdvancedUnitCenter, and TheTransmutator.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_CCommandable_BuildAvailableCmds_CoopTechSlots
    {
        public static MethodBase TargetMethod()
        {
            if (GameBridge.TypeCCommandable == null || GameBridge.TypeZXEntity == null) return null;
            return AccessTools.Method(
                GameBridge.TypeCCommandable,
                ObfuscatedSymbols.Method_CCommandable_BuildAvailableCmds,
                new[] { GameBridge.TypeZXEntity });
        }

        [HarmonyPostfix]
        public static void Postfix(object __0, object __result)
        {
            if (__0 == null || !(__result is IList list)) return;

            Type entType = __0.GetType();
            if (!CoopTechManager.AreCommandsRegistered)
                CoopTechManager.EnsureCommandsRegistered();

            CoopTechSpec matchingSpec = null;
            var allSpecs = CoopTechManager.AllSpecs;
            for (int i = 0; i < allSpecs.Length; i++)
            {
                if (allSpecs[i].GetAvailableForType?.Invoke() == entType)
                {
                    matchingSpec = allSpecs[i];
                    break;
                }
            }
            if (matchingSpec == null || matchingSpec.CommandInstance == null)
                return;

            if (!list.Contains(matchingSpec.CommandInstance))
                list.Add(matchingSpec.CommandInstance);

            // If this custom tech has a mutually-exclusive CommandRequisite (e.g. ShockSuppression
            // requires TechShockingTower on the full 15-slot Foundry panel), inherit that requisite's
            // exact PanelPosition so it seamlessly replaces the requisite once researched with 0 collision.
            Type reqCmdType = matchingSpec.GetCommandRequisiteType?.Invoke();
            if (reqCmdType != null)
            {
                int reqPos = -1;
                for (int i = 0; i < list.Count; i++)
                {
                    object cmd = list[i];
                    if (cmd != null && cmd.GetType() == reqCmdType)
                    {
                        reqPos = GameBridge.GetCommandPanelPosition(cmd);
                        break;
                    }
                }
                if (reqPos >= 0 && reqPos <= 13)
                {
                    matchingSpec.AssignedPanelPosition = reqPos;
                    matchingSpec.HasResolvedPanelPosition = true;
                    GameBridge.SetCommandPanelPosition(matchingSpec.CommandInstance, reqPos);
                    ModLogger.Info($"[CoopTech] Assigned {matchingSpec.Kind} on {entType.Name} -> inherited {reqCmdType.Name} PanelPosition={reqPos}.");
                    return;
                }
            }

            var usedPositions = new HashSet<int>();
            for (int i = 0; i < list.Count; i++)
            {
                object cmd = list[i];
                if (cmd == null || ReferenceEquals(cmd, matchingSpec.CommandInstance))
                    continue;
                // UndoBuilding (slot 5) is strictly mutually exclusive with completed-building custom techs
                // (UndoBuilding shows only while IsBeingBuilt && BuildingFactor==0; CoopTech hides while IsBeingBuilt).
                if (string.Equals(cmd.GetType().Name, "UndoBuilding", StringComparison.Ordinal))
                    continue;
                int pos = GameBridge.GetCommandPanelPosition(cmd);
                if (pos >= 1 && pos <= 15)
                    usedPositions.Add(pos);
            }

            // Always reserve 14 & 15 for PauseProduction / Destroy
            usedPositions.Add(14);
            usedPositions.Add(15);

            int chosen = matchingSpec.PreferredPanelPosition;
            if (chosen < 1 || chosen > 13 || usedPositions.Contains(chosen))
            {
                chosen = 0;
                for (int slot = 1; slot <= 13; slot++)
                {
                    if (!usedPositions.Contains(slot))
                    {
                        chosen = slot;
                        break;
                    }
                }
            }

            matchingSpec.AssignedPanelPosition = chosen;
            matchingSpec.HasResolvedPanelPosition = true;
            GameBridge.SetCommandPanelPosition(matchingSpec.CommandInstance, chosen);
            ModLogger.Info($"[CoopTech] Assigned {matchingSpec.Kind} on {entType.Name} -> PanelPosition={chosen} (occupied=[{string.Join(",", usedPositions)}]).");
        }
    }

    /// <summary>
    /// Provides localized titles, dynamic Wonder-aware descriptions, native entity icons, and
    /// preset/origin-gated visibility for the 4 custom Technology commands.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_Technology_Title_CoopTech
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeTechnology != null && GameBridge.TypeZXEntity != null
                ? AccessTools.DeclaredMethod(GameBridge.TypeTechnology, ObfuscatedSymbols.Method_ZXCommand_GetTitle, new[] { GameBridge.TypeZXEntity })
                : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance, ref string __result)
        {
            if (CoopTechManager.TryGetSpec(__instance, out var spec))
            {
                __result = CoopTechManager.GetLocalizedTitle(spec);
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch]
    public static class Patch_ZXCommand_Description_CoopTech
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeZXCommand != null && GameBridge.TypeZXEntity != null
                ? AccessTools.DeclaredMethod(GameBridge.TypeZXCommand, ObfuscatedSymbols.Method_ZXCommand_GetDescription, new[] { GameBridge.TypeZXEntity })
                : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance, ref string __result)
        {
            if (CoopTechManager.TryGetSpec(__instance, out var spec))
            {
                __result = CoopTechManager.GetLocalizedDescription(spec);
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch]
    public static class Patch_Technology_Icon_CoopTech
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeTechnology != null && GameBridge.TypeZXEntity != null
                ? AccessTools.DeclaredMethod(GameBridge.TypeTechnology, ObfuscatedSymbols.Method_ZXCommand_GetIcon, new[] { GameBridge.TypeZXEntity })
                : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance, ref DXProjectImage __result)
        {
            if (CoopTechManager.TryGetSpec(__instance, out var spec))
            {
                __result = CoopTechManager.GetTechIcon(spec);
                return false;
            }
            return true;
        }
    }

    /// <summary>
    /// Controls visibility of the 4 custom technologies strictly under CoopTechManager.IsFeatureEnabled.
    /// Runs at Priority.High ahead of Patch_Technology_IsVisible_MultiFaction.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_Technology_IsVisible_CoopTech
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeTechnology != null && GameBridge.TypeZXEntity != null
                ? AccessTools.DeclaredMethod(GameBridge.TypeTechnology, ObfuscatedSymbols.Method_ZXCommand_IsVisible, new[] { GameBridge.TypeZXEntity })
                : null;
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.High)]
        public static bool Prefix(object __instance, object __0, ref bool __result)
        {
            if (!CoopTechManager.TryGetSpec(__instance, out var spec))
                return true;

            if (!CoopTechManager.IsFeatureEnabled)
            {
                __result = false;
                return false;
            }

            if (__0 is DXEntity execEnt)
            {
                if (GameBridge.IsBuildingBeingBuilt(execEnt))
                {
                    __result = false;
                    return false;
                }

                byte owner = CoopTechManager.ResolveOwnerSlot(execEnt);
                if (CoopTechManager.HasTech(owner, spec.Kind))
                {
                    __result = false;
                    return false;
                }

                // Hide techs with a mutually-exclusive CommandRequisite (e.g. ShockSuppression -> TechShockingTower)
                // until the requisite tech is completed, so it cleanly inherits the requisite's vacated slot.
                Type reqCmdType = spec.GetCommandRequisiteType?.Invoke();
                if (reqCmdType != null && !CoopTechManager.HasOwnerUnlockedCommandType(owner, reqCmdType))
                {
                    __result = false;
                    return false;
                }

                // Hide while this exact non-queueable building is actively researching this tech
                object cmdable = GameBridge.GetCommandableObject(execEnt);
                object curCmd = cmdable != null ? GameBridge.GetCurrentCommandObject(cmdable) : null;
                if (ReferenceEquals(curCmd, __instance))
                {
                    __result = false;
                    return false;
                }
            }

            __result = true;
            return false;
        }
    }

    /// <summary>
    /// Enforces feature gate, command prerequisite (TechShockingTower), building busy gate, and
    /// cross-building duplicate-research prevention for multi-instance SoldiersCenter / AdvancedUnitCenter.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_ZXCommand_CanExecute_CoopTech
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeZXCommand != null && GameBridge.TypeZXEntity != null
                ? AccessTools.DeclaredMethod(GameBridge.TypeZXCommand, ObfuscatedSymbols.Method_ZXCommand_CanExecute, new[] { GameBridge.TypeZXEntity })
                : null;
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.High)]
        public static bool Prefix(object __instance, object __0, ref bool __result)
        {
            if (!CoopTechManager.TryGetSpec(__instance, out var spec))
                return true;

            if (!CoopTechManager.IsFeatureEnabled)
            {
                __result = false;
                return false;
            }

            if (!(__0 is DXEntity execEnt))
                return true;

            byte owner = CoopTechManager.ResolveOwnerSlot(execEnt);

            if (CoopTechManager.HasTech(owner, spec.Kind))
            {
                GameBridge.SetCommandErrorMessage(__instance, Loc.T("tech.err_done"));
                __result = false;
                return false;
            }

            // Check technology prerequisite (e.g. TechShockingTower for Electromagnetic Suppression)
            Type reqCmdType = spec.GetCommandRequisiteType?.Invoke();
            if (reqCmdType != null && !CoopTechManager.HasOwnerUnlockedCommandType(owner, reqCmdType))
            {
                string reqLabel = reqCmdType == GameBridge.TypeTechShockingTower
                    ? Loc.T("tech.err_req_shock")
                    : reqCmdType.Name;
                GameBridge.SetCommandErrorMessage(__instance, Loc.F("tech.err_req", reqLabel));
                __result = false;
                return false;
            }

            // Prevent queuing non-queueable custom tech behind active Train orders on SoldiersCenter / AdvancedUnitCenter
            object cmdable = GameBridge.GetCommandableObject(execEnt);
            if (cmdable != null)
            {
                object curCmd = GameBridge.GetCurrentCommandObject(cmdable);
                IList queued = GameBridge.GetOrdersQueued(cmdable);
                if (curCmd != null || (queued != null && queued.Count > 0))
                {
                    GameBridge.SetCommandErrorMessage(__instance, Loc.T("tech.err_busy"));
                    __result = false;
                    return false;
                }
            }

            // Prevent two SoldiersCenters or two AdvancedUnitCenters from researching the same tech concurrently
            Type bldgType = spec.GetAvailableForType?.Invoke();
            if (CoopTechManager.IsTechAlreadyInProgressForOwner(owner, spec.CommandId, bldgType))
            {
                GameBridge.SetCommandErrorMessage(__instance, Loc.T("tech.err_other_bld"));
                __result = false;
                return false;
            }

            // Continue to vanilla CanExecute (handles StoneWorkshop BuildingRequisite, Enabled, IsBeingRepaired, CanAffordRes)
            return true;
        }
    }

    /// <summary>
    /// Finalizes custom tech unlocks on completion, strips custom tech IDs from building.OnlyOnceCommandsExecuted
    /// (so destroying/selling the building NEVER revokes the tech), recalculates economy for Oil Conservation,
    /// and updates the command panel.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_Technology_OnComplete_CoopTech
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeTechnology != null && GameBridge.TypeZXEntity != null
                ? AccessTools.DeclaredMethod(GameBridge.TypeTechnology, ObfuscatedSymbols.Method_Command_OnComplete, new[] { GameBridge.TypeZXEntity })
                : null;
        }

        [HarmonyPostfix]
        public static void Postfix(object __instance, object __0)
        {
            if (!CoopTechManager.TryGetSpec(__instance, out var spec))
                return;

            if (__0 is DXEntity execEnt)
            {
                // Strip from building.OnlyOnceCommandsExecuted so demolishing or losing the building never revokes the tech
                GameBridge.RemoveOnlyOnceCommandFromBuilding(execEnt, spec.CommandId);

                byte owner = CoopTechManager.ResolveOwnerSlot(execEnt);
                CoopTechManager.MarkTechUnlocked(owner, spec.Kind);

                if (spec.Kind == CoopTechKind.MechOilEfficiency)
                {
                    if (CoopSessionManager.IsMultiFactionActive && FactionContextManager.IsInitialized)
                        FactionContextManager.RecalculateAllFactions();
                    else
                        GameBridge.RecalcLevelStateResources();
                }

                // Notify local player (in Multi-Faction, only the researching owner; in Archon, everyone)
                bool shouldNotify = !CoopSessionManager.IsMultiFactionActive || owner == CommandInterceptor.LocalPlayerId;
                if (shouldNotify && !LockstepClock.LoadingLevel)
                {
                    string text = CoopTechManager.GetLocalizedCompleteText(spec);
                    DXProjectImage icon = CoopTechManager.GetTechIcon(spec);
                    LockstepClock.EnterVisualVfxContext();
                    try
                    {
                        GameBridge.EnqueueLevelNotification(execEnt.Cell, text, Color.Wheat, icon);
                    }
                    finally
                    {
                        LockstepClock.ExitVisualVfxContext();
                    }
                    CommandExecutor.ShowBannerOutsideDet(text, Color.LimeGreen, 4000);
                    CommandExecutor.RequestCommandPanelRefresh();
                }
            }
        }
    }

    /// <summary>
    /// Safety guard on ZXLevelState.AddOnlyOneExecuted (#=zNHCibbkaY4C1bNgYnQ==):
    /// blocks any revocation (add == false) of our 4 custom technologies when buildings are removed,
    /// and mirrors positive grants (add == true) into CoopTechManager fast bitmasks.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_LevelState_AddOnlyOneExecuted_CoopTechPermanent
    {
        public static MethodBase TargetMethod()
        {
            Type lsType = GameBridge.LevelStateType ?? GameBridge.GameAssembly?.GetType("ZX.ZXLevelState");
            if (lsType == null || GameBridge.TypeZXCommand == null) return null;
            return AccessTools.Method(lsType, ObfuscatedSymbols.Method_LevelState_AddOnlyOneExecuted, new[] { GameBridge.TypeZXCommand, typeof(bool) });
        }

        [HarmonyPrefix]
        public static bool Prefix(object __0, bool __1)
        {
            if (!__1 && CoopTechManager.TryGetSpec(__0, out _))
            {
                // Custom technologies are permanent once researched; never decrement on building removal
                return false;
            }
            return true;
        }

        [HarmonyPostfix]
        public static void Postfix(object __0, bool __1)
        {
            if (__1 && CoopTechManager.TryGetSpec(__0, out _))
                CoopTechManager.SyncUnlockedMasksFromAuthority();
        }
    }

    // ========================================================================
    // 2. Preview-Free Deterministic Allied Energy Grid Mirror & Grid Mobility
    // ========================================================================

    /// <summary>
    /// Keeps CoopTechManager's deterministic energy grid mirror synchronized across both
    /// Multi-Faction and Archon modes while strictly ignoring OCellAreaCursor hover previews.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_MapLayers_SyncDeterministicEnergyGrid_Rebuild
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            Type t = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXSystemMapLayers);
            if (t == null) yield break;

            var mRebuild = AccessTools.Method(t, ObfuscatedSymbols.Method_MapLayers_RebuildEnergyGrid, Type.EmptyTypes);
            if (mRebuild != null) yield return mRebuild;

            var mInit = AccessTools.Method(t, ObfuscatedSymbols.Method_MapLayers_InitEnergyConnectivity, Type.EmptyTypes);
            if (mInit != null && !Equals(mInit, mRebuild)) yield return mInit;

            if (ModLoaderCompat.IsModLoaderRuntime)
            {
                foreach (var m in AccessTools.GetDeclaredMethods(t))
                {
                    if (m.Name == "RebuildEnergyMap" && m.GetParameters().Length == 2)
                    {
                        yield return m;
                        break;
                    }
                }
            }
        }

        [HarmonyPostfix]
        public static void Postfix(object __instance)
        {
            if (__instance == null) return;
            uint[,] grid = GameBridge.GetMapLayersEnergyGrid(__instance);
            if (grid == null) return;

            // Ensure any local build-cursor energy preview is temporarily stripped while snapshotting.
            // On TABModLoader, RebuildEnergyMap can execute on DedicatedSimWorker where SuspendLocalBuildCursorEnergyPreview
            // safely skips UI mutation; if a local build cursor preview is currently active on the grid, rebuild the
            // mirror directly from completed scene transferers so hovered previews never pollute GridMobility.
            object savedCursor = GameBridge.SuspendLocalBuildCursorEnergyPreview();
            try
            {
                if (savedCursor == null && ModLoaderCompat.IsModLoaderRuntime && GameBridge.HasActiveLocalBuildCursorEnergyPreview())
                    CoopTechManager.RebuildCleanEnergyGridFromScene();
                else
                    CoopTechManager.SnapshotCleanEnergyGridFrom(grid);
            }
            finally
            {
                if (savedCursor != null)
                    GameBridge.RestoreLocalBuildCursorEnergyPreview(savedCursor);
            }
        }
    }

    [HarmonyPatch]
    public static class Patch_MapLayers_SyncDeterministicEnergyGrid_Incremental
    {
        public static MethodBase TargetMethod()
        {
            Type t = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXSystemMapLayers);
            if (t == null || GameBridge.TypeZXEntity == null) return null;
            return AccessTools.Method(
                t,
                ObfuscatedSymbols.Method_MapLayers_UpdateEnergyCells,
                new[] { GameBridge.TypeZXEntity, typeof(Point), typeof(int), typeof(int), typeof(bool) });
        }

        [HarmonyPostfix]
        public static void Postfix(object __instance, object __0, Point __1, int __2, int __3, bool __4)
        {
            if (ModLoaderCompat.IsModLoaderRuntime) return;
            // Ignore local OCellAreaCursor hover previews (__4 == true)
            if (__4) return;
            CoopTechManager.ApplyRealEnergyCellsDelta(__instance, __0 as DXEntity, __1, __2, __3, isPreview: false);
        }
    }

    /// <summary>
    /// Applies Grid Mobility (+15% base, +30% after TheAcademy is permanently completed) to all
    /// player units inside the allied deterministic energy grid, strictly ADDITIVE with Mayor speed bonuses
    /// (such as John C. Cogsworth's +50% Sniper speed).
    /// </summary>
    [HarmonyPatch]
    public static class Patch_CMovable_ComputeSpeed_GridMobility
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeCMovable != null
                ? AccessTools.Method(GameBridge.TypeCMovable, ObfuscatedSymbols.Method_CMovable_ComputeSpeed, Type.EmptyTypes)
                : null;
        }

        [HarmonyPostfix]
        public static void Postfix(DXComponent __instance, ref float __result)
        {
            if (!CoopTechManager.IsFeatureEnabled || __result <= 0f || __instance == null)
                return;

            DXEntity ent = __instance.Entity;
            if (ent == null || ent.Disposed)
                return;

            // Fast reject Zombies and non-player entities (~1ns)
            if (!GameBridge.IsPlayerEntity(ent))
                return;
            if (GameBridge.TypeColonist != null && GameBridge.TypeColonist.IsInstanceOfType(ent))
                return;
            if (!GameBridge.IsUnitEntity(ent))
                return;

            byte owner = CoopTechManager.ResolveOwnerSlot(ent);
            if (!CoopTechManager.HasTechFast(owner, CoopTechBit.GridMobility))
                return;

            if (!CoopTechManager.IsCellInDeterministicEnergyGrid(ent.CellX, ent.CellY))
                return;

            float defaultRatio = GameBridge.GetMovableDefaultSpeedRatio(__instance);
            if (defaultRatio <= 0f)
                return; // TMovementMode.Jump

            float bonus = (CoopTechManager.AcademyEverCompleted || CoopTechManager.ForceFullGridMobilityBonus)
                ? CoopTechManager.GridSpeedBonusAcademy
                : CoopTechManager.GridSpeedBonusBase;

            // Strictly additive with Mayor modifications via DefaultValues / CurrentParams ratio
            __result += __result * defaultRatio * bonus;
        }
    }

    // ========================================================================
    // 3. ShockingTower -30% Attack Frequency (5s / 150 ticks; Bosses via Spire)
    // ========================================================================

    /// <summary>
    /// Marks hit zombies in CoopTechManager when a ShockingTower applies damage.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_ZXCommand_ApplyDamage_ShockSuppressionMark
    {
        public static MethodBase TargetMethod()
        {
            if (GameBridge.TypeZXCommand == null || GameBridge.TypeZXEntity == null) return null;
            return AccessTools.Method(
                GameBridge.TypeZXCommand,
                ObfuscatedSymbols.Method_ZXCommand_ApplyDamageToTarget,
                new[] { GameBridge.TypeZXEntity, GameBridge.TypeZXEntity, typeof(int) });
        }

        [HarmonyPostfix]
        public static void Postfix(object __0, object __1)
        {
            if (!CoopTechManager.IsFeatureEnabled)
                return;
            if (!GameBridge.IsShockingTowerEntity(__0))
                return;
            if (!(__1 is DXEntity target) || target.Disposed)
                return;
            if (!GameBridge.IsZombieType(target.GetType()) || !GameBridge.IsEntityAlive(target))
                return;

            CoopTechManager.ApplyShockSlowAtk(__0 as DXEntity, target);
        }
    }

    /// <summary>
    /// Extends post-attack BData.WaitDuration by +3/7 of the full attack cycle (exact -30.0%
    /// attack frequency) for zombies currently affected by Electromagnetic Suppression.
    /// Zero per-tick polling and naturally cooperates with PrecomputedPerceptionManager.IsBehaviourWaiting.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_ZXCommand_PerformEffect_ShockSlowAtkConsume
    {
        public static MethodBase TargetMethod()
        {
            if (GameBridge.TypeZXCommand == null || GameBridge.TypeZXEntity == null || GameBridge.TypeZXCommandTarget == null)
                return null;
            return AccessTools.Method(
                GameBridge.TypeZXCommand,
                ObfuscatedSymbols.Method_ZXCommand_PerformEffect,
                new[] { GameBridge.TypeZXEntity, GameBridge.TypeZXCommandTarget });
        }

        [HarmonyPostfix]
        public static void Postfix(object __instance, object __0, bool __runOriginal)
        {
            if (!__runOriginal || Determinism.Zone0FourColorParallelExecutor.IsInZone0Worker)
                return;
            if (!CoopTechManager.IsFeatureEnabled)
                return;
            if (!(__0 is DXEntity attacker) || attacker.Disposed)
                return;
            if (!GameBridge.IsZombieType(attacker.GetType()))
                return;

            int curTick = DXGame.Current?.IAIterationInt ?? 0;
            if (!CoopTechManager.IsShockSlowAtkActive(attacker.ID, curTick))
                return;

            int cycleMs = GameBridge.TryGetCommandAttackCycleMs(__instance);
            if (cycleMs <= 0)
                return;

            int extraWaitMs = (cycleMs * 3 + 3) / 7;
            if (extraWaitMs > 0)
                GameBridge.TryAddZombieWaitDurationMs(attacker, extraWaitMs);
        }
    }

    // ========================================================================
    // 4. Acid-Resistant Coating (40% Multiplicative ZombieVenom Resistance)
    // ========================================================================

    /// <summary>
    /// Applies multiplicative 40% ZombieVenom damage reduction (retained = 60%, min 1)
    /// to all player units and buildings when the owning faction has researched Acid-Resistant Coating.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_CLife_ApplyDamage_AcidResistance
    {
        public static MethodBase TargetMethod()
        {
            Type tLife = GameBridge.TypeCLife ?? GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CLife);
            Type tDmgType = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXDamageType);
            if (tLife == null || tDmgType == null) return null;
            return AccessTools.Method(tLife, ObfuscatedSymbols.Method_CLife_ApplyDamage, new[] { typeof(int), typeof(bool), tDmgType });
        }

        [HarmonyPrefix]
        public static void Prefix(DXComponent __instance, ref int __0, ZXDamageType __2)
        {
            if (__2 != ZXDamageType.ZombieVenom || __0 <= 0 || !CoopTechManager.IsFeatureEnabled)
                return;

            DXEntity ent = __instance?.Entity;
            if (ent == null || ent.Disposed || !GameBridge.IsPlayerEntity(ent))
                return;

            byte owner = CoopTechManager.ResolveOwnerSlot(ent);
            if (!CoopTechManager.HasTechFast(owner, CoopTechBit.AcidResistantCoating))
                return;

            __0 = Math.Max(1, (__0 * CoopTechManager.VenomDamageRetainedPct + 50) / 100);
        }
    }

    // ========================================================================
    // 5. Oil Conservation (Halved Mechanical Unit Upkeep — Multi-Faction & Archon)
    // ========================================================================

    /// <summary>
    /// Applies halved mechanical unit Oil upkeep in Archon BalancedPlus mode on the outer
    /// ZXLevelState.RecalcResources (#=zgW9mPqUC4s5b) wrapper (safely avoiding the inner
    /// 'catch when' method #=zBpC6By32LAqv).
    /// </summary>
    [HarmonyPatch]
    public static class Patch_ZXLevelState_RecalcResources_ArchonHalfOil
    {
        public static MethodBase TargetMethod()
        {
            Type lsType = GameBridge.LevelStateType ?? GameBridge.GameAssembly?.GetType("ZX.ZXLevelState");
            return lsType != null
                ? AccessTools.Method(lsType, ObfuscatedSymbols.Method_ZXLevelState_RecalcResources, Type.EmptyTypes)
                : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(out bool __state)
        {
            __state = false;
            if (CoopSessionManager.IsMultiFactionActive && FactionContextManager.IsInitialized)
            {
                // Route ZXLevelState.#=zgW9mPqUC4s5b() directly to per-faction recalculation in
                // Multi-Faction mode. Patching #=zgW9mPqUC4s5b() lets the CLR JIT inline the 1-line
                // #=zv7139RDgRLf_PO97vA==() getter inside the wrapper, bypassing Patch_ZXLevelState_Recalculate_MultiFaction
                // if we ever let the original body execute.
                if (GameBridge.GetLevelStateNeedsRecalculateRaw() && !FactionContextManager.InRecalculateAll)
                    FactionContextManager.RecalculateAllFactions();
                return false;
            }

            if (LockstepClock.IsDeterministicModeActive && !LockstepClock.LoadingLevel)
                GameBridge.InvalidateAllBuildingsEnhancerCache();

            __state = CoopTechManager.IsMechOilHalvedForPlayer(1)
                && GameBridge.GetLevelStateNeedsRecalculateRaw();
            return true;
        }

        [HarmonyPostfix]
        public static void Postfix(bool __state)
        {
            if (!__state)
                return;
            CoopTechManager.ApplyArchonHalfOilAdjustmentAfterVanillaRecalc();
        }
    }

    /// <summary>
    /// Adjusts ZXCommand.#=z$HW1u2avGI2so0TLg6a61YZoudmtV6$W8A== (per-tick production gate for Train/Build)
    /// so training a mechanical unit with Oil Conservation checks the exact marginal halved oil requirement.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_ZXCommand_CheckPerTickProd_HalfOil
    {
        public static MethodBase TargetMethod()
        {
            if (GameBridge.TypeZXCommand == null || GameBridge.TypeZXEntity == null) return null;
            return AccessTools.Method(
                GameBridge.TypeZXCommand,
                ObfuscatedSymbols.Method_ZXCommand_CheckPerTickProd,
                new[] { GameBridge.TypeZXEntity });
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance, object __0, ref bool __result)
        {
            if (!CoopTechManager.IsFeatureEnabled)
                return true;
            if (!(__0 is DXEntity tmplEnt) || !GameBridge.IsMechanicalOilUnit(tmplEnt, out int rawOil))
                return true;

            byte owner = CoopSessionManager.IsMultiFactionActive && FactionContextManager.IsInitialized
                ? FactionContextManager.ActiveContextPlayerId
                : (byte)1;

            if (!CoopTechManager.IsMechOilHalvedForPlayer(owner))
                return true;

            int marginalOilNeed = CoopTechManager.ComputeMarginalTrainOilNeed(owner, rawOil);
            int curOilProd = GameBridge.GetLevelStateOilProduction();
            if (curOilProd < marginalOilNeed)
            {
                // Let vanilla populate its standard localized "Not enough Oil supply" error message
                return true;
            }

            // Marginal oil requirement is satisfied; verify Iron/Stone/Wood via standard checks if any
            // (Lucifer/Thanatos/Titan have 0 Iron/Stone/Wood ongoing consumption, so returning true cleanly succeeds).
            __result = true;
            return false;
        }
    }

    /// <summary>
    /// Keeps OilProductionReserved strictly synchronized with the aggregated Ceil((alive+queued)/2)
    /// formula whenever a mechanical Train command reserves or releases upkeep.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_Train_ReserveReleaseUpkeep_HalfOil
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            if (GameBridge.TypeTrain == null) yield break;

            var mRes = AccessTools.Method(GameBridge.TypeTrain, ObfuscatedSymbols.Method_Train_ReserveUpkeep, Type.EmptyTypes);
            if (mRes != null) yield return mRes;

            var mRel = AccessTools.Method(GameBridge.TypeTrain, ObfuscatedSymbols.Method_Train_ReleaseUpkeep, Type.EmptyTypes);
            if (mRel != null) yield return mRel;
        }

        [HarmonyPostfix]
        public static void Postfix(object __instance)
        {
            if (!CoopTechManager.IsFeatureEnabled)
                return;
            if (GameBridge.GetTrainCommandOilUpkeep(__instance) <= 0)
                return;

            if (CoopSessionManager.IsMultiFactionActive && FactionContextManager.IsInitialized)
            {
                if (!FactionContextManager.InRecalculateAll && !LockstepClock.LoadingLevel)
                    FactionContextManager.RecalculateAllFactions();
            }
            else if (CoopTechManager.IsMechOilHalvedForPlayer(1) && !LockstepClock.LoadingLevel)
            {
                GameBridge.RecalcLevelStateResources();
            }
        }
    }

    /// <summary>
    /// Updates Train hover tooltip ExtraDescription to display halved Oil upkeep once Oil Conservation is researched.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_Train_GetHelp_HalfOilTooltip
    {
        public static MethodBase TargetMethod()
        {
            if (GameBridge.TypeTrain == null || GameBridge.TypeZXEntity == null) return null;
            return AccessTools.DeclaredMethod(GameBridge.TypeTrain, ObfuscatedSymbols.Method_ZXCommand_GetHelp, new[] { GameBridge.TypeZXEntity });
        }

        [HarmonyPostfix]
        public static void Postfix(object __instance, object __0, object __result)
        {
            if (__result == null || !CoopTechManager.IsFeatureEnabled)
                return;
            int rawOil = GameBridge.GetTrainCommandOilUpkeep(__instance);
            if (rawOil <= 0)
                return;

            byte owner = __0 is DXEntity execEnt ? CoopTechManager.ResolveOwnerSlot(execEnt) : (byte)1;
            if (!CoopTechManager.IsMechOilHalvedForPlayer(owner))
                return;

            string extra = GameBridge.GetHelpExtraDescription(__result) ?? string.Empty;
            string halfStr = (rawOil % 2 == 0) ? (rawOil / 2).ToString() : $"{rawOil * 0.5f:0.0}";
            string note = Loc.F("tech.oil_tooltip", halfStr);
            GameBridge.SetHelpExtraDescription(__result, extra + note);
        }
    }
}
