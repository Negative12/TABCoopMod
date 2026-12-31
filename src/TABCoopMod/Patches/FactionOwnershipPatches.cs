using System;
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
    internal static class FactionSpawnContext
    {
        [ThreadStatic]
        public static byte ActiveSpawningOwner;

        [ThreadStatic]
        public static byte ActiveInfectionOriginOwner;

        [ThreadStatic]
        public static bool SuppressAllyCreationVoice;

        [ThreadStatic]
        public static DXEntity ActiveDyingLifeEntity;

        [ThreadStatic]
        public static int ActiveDyingLifeSimTick;

        [ThreadStatic]
        public static DXEntity PendingHiredMercenaryUnit;

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DXEntity, System.Runtime.CompilerServices.StrongBox<byte>> _archonPendingSpawnOwners
            = new System.Runtime.CompilerServices.ConditionalWeakTable<DXEntity, System.Runtime.CompilerServices.StrongBox<byte>>();

        public static void BindArchonPendingSpawnOwner(DXEntity entity, byte owner)
        {
            if (entity == null || owner == 0) return;
            lock (_archonPendingSpawnOwners)
            {
                if (_archonPendingSpawnOwners.TryGetValue(entity, out var box))
                    box.Value = owner;
                else
                    _archonPendingSpawnOwners.Add(entity, new System.Runtime.CompilerServices.StrongBox<byte>(owner));
            }
        }

        public static byte ConsumeArchonPendingSpawnOwner(DXEntity entity)
        {
            if (entity == null) return 0;
            lock (_archonPendingSpawnOwners)
            {
                if (_archonPendingSpawnOwners.TryGetValue(entity, out var box))
                {
                    _archonPendingSpawnOwners.Remove(entity);
                    return box.Value;
                }
            }
            return 0;
        }
    }

    // ========================================================================
    // 1. Selection & Pre-Selection Filtering (CSelectable)
    // ========================================================================

    [HarmonyPatch]
    public static class Patch_CSelectable_FilterByOwner
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            Type t = GameBridge.GameAssembly?.GetType("ZX.Components.CSelectable");
            if (t == null) yield break;

            var mSel = AccessTools.Method(t, ObfuscatedSymbols.Method_CSelectable_SetSelectedInternal, new[] { typeof(bool) });
            if (mSel != null) yield return mSel;

            var mPreSel = AccessTools.Method(t, ObfuscatedSymbols.Method_CSelectable_UpdateIluminator, new[] { typeof(bool) });
            if (mPreSel != null) yield return mPreSel;
        }

        [HarmonyPrefix]
        public static bool Prefix(DXComponent __instance, bool __0)
        {
            if (!__0 || !CoopSessionManager.IsMultiFactionActive)
                return true;

            var ent = __instance?.Entity;
            if (ent == null) return true;

            if (!FactionOwnershipTracker.CanLocalPlayerSelect(ent))
                return false;

            return true;
        }
    }

    // ========================================================================
    // 2. Ownership Propagation: Build, Train, Bonus, Upgrade, NeutralJoinable, Dispose
    // ========================================================================

    [HarmonyPatch]
    public static class Patch_Build_PropagateOwner
    {
        public static MethodBase TargetMethod()
        {
            Type tBuild = GameBridge.GameAssembly?.GetType("ZX.Commands.Build");
            if (tBuild == null || GameBridge.TypeZXEntity == null || GameBridge.TypeZXCommandTarget == null)
                return null;
            return AccessTools.Method(
                tBuild,
                ObfuscatedSymbols.Method_Build_PlaceBuilding,
                new[] { GameBridge.TypeZXEntity, GameBridge.TypeZXCommandTarget, typeof(Type), typeof(bool), typeof(bool), typeof(DXEntityTemplate) });
        }

        public struct BuildOwnerScopeState
        {
            public byte PrevSpawnOwner;
            public bool PushedContext;
        }

        [HarmonyPrefix]
        public static void Prefix(object __0, out BuildOwnerScopeState __state)
        {
            __state = new BuildOwnerScopeState
            {
                PrevSpawnOwner = FactionSpawnContext.ActiveSpawningOwner,
                PushedContext = false
            };
            if (!CoopSessionManager.IsMultiFactionActive) return;

            byte owner = CommandExecutor.ActiveCommandPlayerId;
            if (owner == 0) owner = FactionSpawnContext.ActiveSpawningOwner;
            if (owner == 0 && __0 is DXEntity execEnt)
                owner = FactionOwnershipTracker.ResolveOrAssignOwner(execEnt);
            if (owner == 0 && FactionContextManager.ContextDepth > 0)
                owner = FactionContextManager.CurrentActiveOwner;

            if (owner != 0)
            {
                FactionSpawnContext.ActiveSpawningOwner = owner;
                if (FactionContextManager.IsInitialized && FactionContextManager.CurrentActiveOwner != owner)
                {
                    FactionContextManager.PushContext(owner);
                    __state.PushedContext = true;
                }
            }
        }

        [HarmonyPostfix]
        public static void Postfix(DXEntity __result, object __0)
        {
            if (!CoopSessionManager.IsMultiFactionActive || __result == null)
                return;

            // Prefer authoritative lockstep command / spawn PlayerId first so a missing or fallback
            // executor owner (including deferred trap/wall overwrite rebuilds) never misattributes structures.
            byte owner = CommandExecutor.ActiveCommandPlayerId;
            if (owner == 0) owner = FactionSpawnContext.ActiveSpawningOwner;
            if (owner == 0) owner = FactionOwnershipTracker.ResolveOrAssignOwner(__0 as DXEntity);
            if (owner != 0)
            {
                FactionOwnershipTracker.BindEntityInstanceOwner(__result, owner);
            }
        }

        [HarmonyFinalizer]
        public static void Finalizer(BuildOwnerScopeState __state)
        {
            if (__state.PushedContext)
                FactionContextManager.PopContext();
            FactionSpawnContext.ActiveSpawningOwner = __state.PrevSpawnOwner;
        }
    }

    [HarmonyPatch]
    public static class Patch_Train_RecordArchonTrainer
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeTrain != null && GameBridge.TypeZXEntity != null && GameBridge.TypeZXCommandTarget != null
                ? AccessTools.Method(
                    GameBridge.TypeTrain,
                    ObfuscatedSymbols.Method_Command_ExecuteImpl,
                    new[] { GameBridge.TypeZXEntity, GameBridge.TypeZXCommandTarget })
                : null;
        }

        [HarmonyPrefix]
        public static void Prefix(object __0)
        {
            if (CoopSessionManager.IsMultiFactionActive || !CoopSessionManager.IsArchonStickyOwnerSyncActive)
                return;

            byte owner = CommandExecutor.ActiveCommandPlayerId;
            if (owner >= 1 && owner <= 3 && __0 is DXEntity building && !building.Disposed)
                CoopSessionManager.SetArchonBuildingTrainer(building.ID, owner);
        }
    }

    [HarmonyPatch]
    public static class Patch_Train_PropagateOwner
    {
        public struct TrainOwnerScopeState
        {
            public byte PrevOwner;
            public bool PrevSuppressVoice;
        }

        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeTrain != null && GameBridge.TypeZXEntity != null
                ? AccessTools.Method(GameBridge.TypeTrain, ObfuscatedSymbols.Method_Command_OnComplete, new[] { GameBridge.TypeZXEntity })
                : null;
        }

        [HarmonyPrefix]
        public static void Prefix(object __0, out TrainOwnerScopeState __state)
        {
            __state = new TrainOwnerScopeState
            {
                PrevOwner = FactionSpawnContext.ActiveSpawningOwner,
                PrevSuppressVoice = FactionSpawnContext.SuppressAllyCreationVoice
            };
            if (!CoopSessionManager.IsMultiFactionActive)
            {
                if (CoopSessionManager.IsArchonStickyOwnerSyncActive)
                {
                    byte archonTrainer = __0 is DXEntity bldg
                        ? CoopSessionManager.GetArchonBuildingTrainer(bldg.ID)
                        : (byte)0;
                    if (archonTrainer == 0) archonTrainer = CommandExecutor.ActiveCommandPlayerId;
                    if (archonTrainer != 0)
                        FactionSpawnContext.ActiveSpawningOwner = archonTrainer;
                }
                return;
            }

            byte owner = FactionOwnershipTracker.ResolveOrAssignOwner(__0 as DXEntity);
            if (owner == 0) owner = CommandExecutor.ActiveCommandPlayerId;
            if (owner != 0)
            {
                FactionSpawnContext.ActiveSpawningOwner = owner;
                if (LocalPreferencesStore.MuteAllyAlerts && owner != CommandInterceptor.LocalPlayerId)
                    FactionSpawnContext.SuppressAllyCreationVoice = true;
            }
        }

        [HarmonyFinalizer]
        public static void Finalizer(TrainOwnerScopeState __state)
        {
            FactionSpawnContext.ActiveSpawningOwner = __state.PrevOwner;
            FactionSpawnContext.SuppressAllyCreationVoice = __state.PrevSuppressVoice;
        }
    }

    /// <summary>
    /// Tracks the dying entity right when CLife dispatches ZXMessage.Died (immediately before
    /// non-3D global SoundsOnDie playback) so Patch_Audio_SuppressReplayUnitVoice can mute
    /// teammate soldier death screams locally without patching CLife.OnUpdate's exception-filter IL.
    /// </summary>
    [HarmonyPatch(typeof(DXComponent), nameof(DXComponent.SendMessage), new[] { typeof(DXMessage) })]
    public static class Patch_DXComponent_TrackDyingLifeEntity
    {
        [HarmonyPrefix]
        public static void Prefix(DXComponent __instance)
        {
            if (!CoopSessionManager.IsMultiFactionActive
                || !FactionOwnershipTracker.IsInitialized
                || !LocalPreferencesStore.MuteAllyAlerts
                || __instance == null)
            {
                return;
            }

            Type tLife = GameBridge.TypeCLife;
            if (tLife != null && tLife.IsInstanceOfType(__instance))
            {
                DXEntity ent = __instance.Entity;
                if (ent != null && !GameBridge.IsEntityAlive(ent))
                {
                    FactionSpawnContext.ActiveDyingLifeEntity = ent;
                    FactionSpawnContext.ActiveDyingLifeSimTick = DXGame.Current?.IAIterationInt ?? -1;
                }
            }
        }
    }

    [HarmonyPatch]
    public static class Patch_EntityBonusCreation_PropagateOwner
    {
        public struct BonusContextState
        {
            public byte PrevOwner;
            public bool RestoredCell;
            public Point? PrevCcCell;
        }

        public static MethodBase TargetMethod()
        {
            Type tBonus = GameBridge.GameAssembly?.GetType("ZX.Commands.EntityBonusCreation");
            if (tBonus == null || GameBridge.TypeZXEntity == null || GameBridge.TypeZXCommandTarget == null)
                return null;
            return AccessTools.Method(
                tBonus,
                ObfuscatedSymbols.Method_Command_ExecuteImpl,
                new[] { GameBridge.TypeZXEntity, GameBridge.TypeZXCommandTarget });
        }

        [HarmonyPrefix]
        public static void Prefix(object __0, out BonusContextState __state)
        {
            __state = new BonusContextState
            {
                PrevOwner = FactionSpawnContext.ActiveSpawningOwner,
                RestoredCell = false,
                PrevCcCell = null
            };
            if (!CoopSessionManager.IsMultiFactionActive)
            {
                if (CoopSessionManager.IsArchonStickyOwnerSyncActive)
                {
                    byte archonOwner = CommandExecutor.ActiveCommandPlayerId;
                    if (archonOwner != 0)
                        FactionSpawnContext.ActiveSpawningOwner = archonOwner;
                }
                return;
            }

            byte owner = CommandExecutor.ActiveCommandPlayerId;
            if (owner == 0) owner = FactionOwnershipTracker.ResolveOrAssignOwner(__0 as DXEntity);
            if (owner != 0)
            {
                FactionSpawnContext.ActiveSpawningOwner = owner;
                DXEntity ownerCc = FactionOwnershipTracker.GetPrimaryCommandCenterForPlayer(owner);
                if (ownerCc != null && GameBridge.SetLevelStateCurrentCommandCenterCell(ownerCc.Cell, out Point? prev))
                {
                    __state.RestoredCell = true;
                    __state.PrevCcCell = prev;
                }
            }
        }

        [HarmonyFinalizer]
        public static void Finalizer(BonusContextState __state)
        {
            FactionSpawnContext.ActiveSpawningOwner = __state.PrevOwner;
            if (__state.RestoredCell)
            {
                GameBridge.SetLevelStateCurrentCommandCenterCell(__state.PrevCcCell, out _);
            }
        }
    }

    /// <summary>
    /// Scopes ContractMercenary.Inn to the target executor TheInn (fixing Multi-Faction mode where
    /// vanilla FirstOrDefault() always resolved P1's Inn), prevents List[-1] / out-of-range
    /// ArgumentOutOfRangeException on ContractMercenary.EntityTemplate, and propagates faction
    /// ownership to hired mercenary units.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_ContractMercenary_InnScope
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            Type tMerc = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ContractMercenary);
            Type tEnt = GameBridge.TypeZXEntity;
            Type tTarget = GameBridge.TypeZXCommandTarget;
            if (tMerc != null && tEnt != null)
            {
                string[] oneArgMethods =
                {
                    ObfuscatedSymbols.Method_ZXCommand_IsVisible,
                    ObfuscatedSymbols.Method_ZXCommand_CanExecute,
                    ObfuscatedSymbols.Method_ZXCommand_GetTitle,
                    ObfuscatedSymbols.Method_ZXCommand_GetDescription,
                    ObfuscatedSymbols.Method_ZXCommand_GetIcon,
                    ObfuscatedSymbols.Method_ZXCommand_GetCost
                };
                foreach (string name in oneArgMethods)
                {
                    var m = AccessTools.Method(tMerc, name, new[] { tEnt });
                    if (m != null) yield return m;
                }
                if (tTarget != null)
                {
                    var mExec = AccessTools.Method(tMerc, ObfuscatedSymbols.Method_Command_ExecuteImpl, new[] { tEnt, tTarget });
                    if (mExec != null) yield return mExec;
                }
            }

            if (GameBridge.TypeZXCommand != null && tEnt != null)
            {
                var mHelp = AccessTools.Method(GameBridge.TypeZXCommand, ObfuscatedSymbols.Method_ZXCommand_GetHelp, new[] { tEnt });
                if (mHelp != null) yield return mHelp;
            }
        }

        [HarmonyPrefix]
        public static void Prefix(object __0, out DXEntity __state)
        {
            __state = GameBridge.ActiveContractMercenaryInn;
            if (__0 is DXEntity ent && GameBridge.IsTheInnEntity(ent))
                GameBridge.ActiveContractMercenaryInn = ent;
        }

        [HarmonyFinalizer]
        public static void Finalizer(DXEntity __state)
        {
            GameBridge.ActiveContractMercenaryInn = __state;
        }
    }

    [HarmonyPatch]
    public static class Patch_ContractMercenary_GetInn
    {
        public static MethodBase TargetMethod()
        {
            Type tMerc = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ContractMercenary);
            return tMerc != null ? AccessTools.PropertyGetter(tMerc, "Inn") : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(ref DXEntity __result)
        {
            DXEntity scoped = GameBridge.ActiveContractMercenaryInn;
            if (scoped != null && !scoped.Disposed)
            {
                __result = scoped;
                return false;
            }

            if (CoopSessionManager.IsMultiFactionActive
                && !LockstepClock.IsSimulationThreadActive
                && !CommandExecutor.IsReplayingCommand)
            {
                DXEntity selectedInn = GameBridge.GetLocalSelectedTheInn();
                if (selectedInn != null)
                {
                    __result = selectedInn;
                    return false;
                }
            }
            return true;
        }
    }

    [HarmonyPatch]
    public static class Patch_ContractMercenary_SafeEntityTemplate
    {
        public static MethodBase TargetMethod()
        {
            Type tMerc = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ContractMercenary);
            return tMerc != null ? AccessTools.PropertyGetter(tMerc, "EntityTemplate") : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance, ref DXEntityTemplate __result)
        {
            if (GameBridge.TryResolveSafeContractMercenaryTemplate(__instance, out DXEntityTemplate safeTemplate))
            {
                __result = safeTemplate;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch]
    public static class Patch_ContractMercenary_PropagateOwner
    {
        public static MethodBase TargetMethod()
        {
            Type tMerc = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ContractMercenary);
            if (tMerc == null || GameBridge.TypeZXEntity == null || GameBridge.TypeZXCommandTarget == null)
                return null;
            return AccessTools.Method(
                tMerc,
                ObfuscatedSymbols.Method_Command_ExecuteImpl,
                new[] { GameBridge.TypeZXEntity, GameBridge.TypeZXCommandTarget });
        }

        [HarmonyPrefix]
        public static void Prefix(object __0, out byte __state)
        {
            __state = FactionSpawnContext.ActiveSpawningOwner;
            FactionSpawnContext.PendingHiredMercenaryUnit = null;
            if (!CoopSessionManager.IsMultiFactionActive)
            {
                if (CoopSessionManager.IsArchonStickyOwnerSyncActive)
                {
                    byte archonOwner = CommandExecutor.ActiveCommandPlayerId;
                    if (archonOwner != 0)
                        FactionSpawnContext.ActiveSpawningOwner = archonOwner;
                }
                return;
            }

            byte owner = CommandExecutor.ActiveCommandPlayerId;
            if (owner == 0) owner = FactionOwnershipTracker.ResolveOrAssignOwner(__0 as DXEntity);
            if (owner != 0)
                FactionSpawnContext.ActiveSpawningOwner = owner;
        }

        [HarmonyPostfix]
        public static void Postfix(object __0)
        {
            DXEntity unit = FactionSpawnContext.PendingHiredMercenaryUnit;
            FactionSpawnContext.PendingHiredMercenaryUnit = null;
            if (unit != null
                && CoopSessionManager.IsMultiFactionActive
                && __0 is DXEntity innEnt
                && CoopSharedInnStore.IsSharedInn(innEnt.ID))
            {
                byte buyer = FactionOwnershipTracker.GetOwner(unit.ID);
                if (buyer != 0)
                    CoopSharedInnStore.RelocateRemoteHiredMercenary(unit, innEnt, buyer);
            }
        }

        [HarmonyFinalizer]
        public static void Finalizer(byte __state)
        {
            FactionSpawnContext.ActiveSpawningOwner = __state;
        }
    }

    [HarmonyPatch(typeof(DXEntity), "InvokeAddToScene", new[] { typeof(DXObject) })]
    public static class Patch_DXEntity_InvokeAddToScene_AssignOwner
    {
        [HarmonyPrefix]
        public static void Prefix(DXEntity __instance)
        {
            if (__instance == null)
                return;
            if (!CoopSessionManager.IsMultiFactionActive)
            {
                if (CoopSessionManager.IsArchonStickyOwnerSyncActive && GameBridge.IsPlayerEntity(__instance))
                {
                    byte archonOwner = FactionSpawnContext.ActiveSpawningOwner;
                    if (archonOwner == 0) archonOwner = CommandExecutor.ActiveCommandPlayerId;
                    if (archonOwner != 0)
                        FactionSpawnContext.BindArchonPendingSpawnOwner(__instance, archonOwner);
                }
                return;
            }
            byte owner = FactionSpawnContext.ActiveSpawningOwner;
            if (owner == 0) owner = CommandExecutor.ActiveCommandPlayerId;
            if (owner != 0 && GameBridge.IsPlayerEntity(__instance))
            {
                FactionOwnershipTracker.BindEntityInstanceOwner(__instance, owner);
            }
            if (GameBridge.IsCommandCenter(__instance))
                GameBridge.InvalidateCommandCenterCache();
        }
    }

    /// <summary>
    /// Finalizes ownership registration, faction tinting, and canonical CCommandable command cache
    /// whenever any player DXEntity enters the scene directly (Build, Upgrade, Train deferred OnStartFrame,
    /// Bonus, Mercenary) after DXGame.AddEntityToList has guaranteed a non-zero ID and SceneObject.
    /// </summary>
    [HarmonyPatch(typeof(DXEntity), "AddToScene", new[] { typeof(DXObject) })]
    public static class Patch_DXEntity_AddToScene_AssignOwner
    {
        [HarmonyPostfix]
        public static void Postfix(DXEntity __instance)
        {
            if (__instance == null || __instance.Disposed)
                return;

            if (GameBridge.IsCommandCenter(__instance))
                GameBridge.InvalidateCommandCenterCache();

            if (GameBridge.IsPlayerEntity(__instance))
                GameBridge.EnsureCanonicalCommandableCacheForType(__instance.GetType());

            if (LockstepClock.LoadingLevel)
                return;

            if (CoopSessionManager.IsMultiFactionActive
                && FactionOwnershipTracker.IsInitialized
                && (__instance.ID & 0x8000000000000000UL) == 0UL
                && !GameBridge.IsPlayerEntity(__instance)
                && GameBridge.IsZombieType(__instance.GetType()))
            {
                byte infectionOrigin = FactionSpawnContext.ActiveInfectionOriginOwner;
                if (infectionOrigin >= 1 && infectionOrigin <= 3)
                {
                    FactionOwnershipTracker.RegisterInfectionSpawnedZombie(__instance.ID, infectionOrigin);
                    if (FactionOwnershipTracker.ShouldDemoteInfectionOriginAtSpawn(infectionOrigin))
                    {
                        GameBridge.SetUnitAttackCommandCenter(__instance, false);
                    }
                }
                return;
            }

            if (!CoopSessionManager.IsMultiFactionActive)
            {
                if (CoopSessionManager.IsArchonStickyOwnerSyncActive
                    && __instance.PhysicalType == DXBodyType.Dynamic
                    && GameBridge.IsPlayerEntity(__instance)
                    && !GameBridge.IsZombieType(__instance.GetType()))
                {
                    byte archonOwner = FactionSpawnContext.ConsumeArchonPendingSpawnOwner(__instance);
                    if (archonOwner == 0) archonOwner = FactionSpawnContext.ActiveSpawningOwner;
                    if (archonOwner == 0) archonOwner = CommandExecutor.ActiveCommandPlayerId;
                    CoopSessionManager.RecordArchonSpawnedUnitOwner(__instance, archonOwner);
                }
                return;
            }

            if (!GameBridge.IsPlayerEntity(__instance))
                return;

            byte owner = FactionOwnershipTracker.GetOwner(__instance.ID);
            if (owner == 0) owner = FactionOwnershipTracker.GetBoundInstanceOwner(__instance);
            if (owner == 0) owner = FactionSpawnContext.ActiveSpawningOwner;
            if (owner == 0) owner = CommandExecutor.ActiveCommandPlayerId;
            if (owner >= 1 && owner <= 3)
            {
                FactionOwnershipTracker.SetOwner(__instance.ID, owner);
                GameBridge.RefreshEntityFactionColor(__instance, FactionOwnershipTracker.GetPlayerColor(owner));
                if (GameBridge.IsTheInnEntity(__instance) && CoopSharedInnStore.ConsumeArmedSharedInnFlag(owner))
                    CoopSharedInnStore.RegisterSharedInn(__instance);
                if (__instance.PhysicalType == DXBodyType.Dynamic
                    && GameBridge.ActiveContractMercenaryInn != null
                    && CoopSharedInnStore.IsSharedInn(GameBridge.ActiveContractMercenaryInn.ID))
                {
                    FactionSpawnContext.PendingHiredMercenaryUnit = __instance;
                }
            }
            else if (LockstepClock.IsSimulationThreadActive || CommandExecutor.IsReplayingCommand)
            {
                // Deferred creation paths (OnStartFrame callbacks etc.) can reach AddToScene with no command /
                // spawn context. Fall back to builder-instance / nearest-CC ownership instead of leaving the
                // new structure permanently ownerless (nobody could repair, demolish, train or claim it).
                byte healed = FactionOwnershipTracker.TryHealUnownedEntity(__instance);
                if (healed != 0)
                    ModLogger.Warn($"[FactionOwnership] AddToScene without context: assigned {__instance.GetType().Name} (ID={__instance.ID}) -> P{healed}.");
            }
        }
    }

    /// <summary>
    /// Prevents pre-placed map Fortress walls / non-salvable ruin structures (whose template DefaultParams
    /// have CanBeDestroyed=false) from poisoning CCommandable's static per-Type AvailableCommands dictionary
    /// (#=zLGijJIRgCor_hMppCw==) during InitLevel, which stripped the Destroy (demolish) option from player-built
    /// Ballista and WallWood/WallStone after snapshot sync or save reload.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_CCommandable_CanonicalTemplateCommands
    {
        public static MethodBase TargetMethod()
        {
            Type tCmdComp = GameBridge.GameAssembly?.GetType("ZX.Components.CCommandable");
            return tCmdComp != null && GameBridge.TypeZXEntity != null
                ? AccessTools.Method(tCmdComp, ObfuscatedSymbols.Method_CCommandable_BuildAvailableCmds, new[] { GameBridge.TypeZXEntity })
                : null;
        }

        [HarmonyPrefix]
        public static void Prefix(ref object __0)
        {
            if (!(__0 is DXEntity ent))
                return;
            DXEntity canonical = GameBridge.GetCanonicalTemplateEntity(ent.GetType());
            if (canonical != null && !object.ReferenceEquals(canonical, ent)
                && GameBridge.TypeZXEntity != null && GameBridge.TypeZXEntity.IsInstanceOfType(canonical))
            {
                __0 = canonical;
            }
        }
    }

    [HarmonyPatch]
    public static class Patch_ZXEntity_TransferUpgradeOwner
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            Type tEntity = GameBridge.TypeZXEntity;
            if (tEntity == null || GameBridge.GameAssembly == null) yield break;

            var baseMethod = AccessTools.Method(tEntity, ObfuscatedSymbols.Method_ZXEntity_TransferUpgradeState, new[] { tEntity });
            if (baseMethod != null) yield return baseMethod;

            Type[] types;
            try { types = GameBridge.GameAssembly.GetTypes(); }
            catch (ReflectionTypeLoadException rtle) { types = rtle.Types; }
            if (types == null) yield break;

            foreach (Type t in types)
            {
                if (t == null || t == tEntity || !t.IsSubclassOf(tEntity)) continue;
                var m = t.GetMethod(
                    ObfuscatedSymbols.Method_ZXEntity_TransferUpgradeState,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    null,
                    new[] { tEntity },
                    null);
                if (m != null && !m.IsAbstract)
                    yield return m;
            }
        }

        [HarmonyPrefix]
        public static void Prefix(DXEntity __instance, DXEntity __0)
        {
            if (!CoopSessionManager.IsMultiFactionActive || __instance == null || __0 == null)
                return;

            byte owner = FactionOwnershipTracker.ResolveOrAssignOwner(__instance);
            if (owner == 0) owner = CommandExecutor.ActiveCommandPlayerId;
            if (owner != 0)
            {
                FactionOwnershipTracker.BindEntityInstanceOwner(__0, owner);
            }
        }
    }

    [HarmonyPatch]
    public static class Patch_CNeutralJoinable_PropagateOwner
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeCNeutralJoinable != null
                ? AccessTools.Method(GameBridge.TypeCNeutralJoinable, ObfuscatedSymbols.Method_CNeutralJoinable_Update, Type.EmptyTypes)
                : null;
        }

        [HarmonyPrefix]
        public static void Prefix(DXComponent __instance, out byte __state)
        {
            __state = 0;
            if (!CoopSessionManager.IsMultiFactionActive || __instance?.Entity == null)
                return;
            var ent = __instance.Entity;
            if (GameBridge.IsPlayerEntity(ent))
                return;

            // Match vanilla CNeutralJoinable (.OfType<Unit>().Any()): strictly consider alive player Units
            // within Enlarge(1), and award control deterministically to the closest touching Unit's owner
            // (tie-breaking by lowest Unit Entity.ID) so nearby player walls/towers never hijack ownership.
            var nearby = DXWorldGrid.EntitiesAtCellArea(ent.CellArea.Enlarge(1), 32u);
            if (nearby == null || nearby.Count == 0) return;

            Type tUnit = GameBridge.TypeUnit;
            PointF center = ent.Position;
            float bestDistSq = float.MaxValue;
            ulong bestId = ulong.MaxValue;
            byte bestOwner = 0;
            for (int i = 0; i < nearby.Count; i++)
            {
                var u = nearby[i];
                if (u == null || u.Disposed) continue;
                if (tUnit != null && !tUnit.IsInstanceOfType(u)) continue;
                if (!GameBridge.IsPlayerEntity(u) || !GameBridge.IsEntityAlive(u)) continue;

                byte owner = FactionOwnershipTracker.ResolveOrAssignOwner(u);
                if (owner == 0) continue;

                float dx = u.Position.X - center.X;
                float dy = u.Position.Y - center.Y;
                float distSq = dx * dx + dy * dy;
                bool better = distSq < bestDistSq - 0.0001f
                    || (Math.Abs(distSq - bestDistSq) <= 0.0001f && u.ID < bestId);
                if (better)
                {
                    bestDistSq = distSq;
                    bestId = u.ID;
                    bestOwner = owner;
                }
            }
            __state = bestOwner;
        }

        [HarmonyPostfix]
        public static void Postfix(DXComponent __instance, byte __state)
        {
            if (!CoopSessionManager.IsMultiFactionActive || __state == 0 || __instance?.Entity == null)
                return;

            var ent = __instance.Entity;
            if (GameBridge.IsPlayerEntity(ent))
            {
                FactionOwnershipTracker.SetOwner(ent.ID, __state);
                GameBridge.EnsureCanonicalCommandableCacheForType(ent.GetType());
                GameBridge.RefreshEntityFactionColor(ent, FactionOwnershipTracker.GetPlayerColor(__state));
                if (FactionContextManager.IsInitialized && !LockstepClock.LoadingLevel)
                    FactionContextManager.RecalculateAllFactions();

                string displayName = GameBridge.GetEntityTemplateDisplayName(ent.GetType());
                CommandExecutor.ShowBannerOutsideDet(
                    Loc.F("claim.neutral_banner", __state, displayName),
                    FactionOwnershipTracker.GetPlayerColor(__state),
                    3200);
                ModLogger.Info($"[FactionOwnership] Neutral entity {ent.GetType().Name} (ID={ent.ID}) claimed by closest touching unit -> P{__state}.");
            }
        }
    }

    [HarmonyPatch(typeof(DXEntity), "Dispose", new Type[0])]
    public static class Patch_DXEntity_Dispose_CleanupOwner
    {
        /// <summary>
        /// True on the CLR finalizer thread: not the render/main thread, not the captured logic/physics
        /// worker, and not a thread-pool thread (parallel loops). Game-logic disposal never runs there.
        /// </summary>
        internal static bool IsFinalizerLikeThread()
        {
            var t = System.Threading.Thread.CurrentThread;
            int id = t.ManagedThreadId;
            if (id == LockstepClock.MainThreadId || id == LockstepClock.LogicThreadId || id == LockstepClock.PhysicsThreadId)
                return false;
            return t.IsBackground && !t.IsThreadPoolThread;
        }

        [HarmonyPrefix]
        public static void Prefix(DXEntity __instance, out bool __state)
        {
            __state = false;
            if (__instance == null || __instance.Disposed || LockstepClock.LoadingLevel)
                return;

            // DXEntity.~DXEntity() invokes Dispose() from the GC finalizer thread without
            // GC.SuppressFinalize or checking Disposed. A live entity is always strongly referenced by
            // DXGame, so a finalizer-origin Dispose can only target a stale/orphan instance (typically a
            // pre-reload copy sharing the ID of a live entity). Worse, DXGame.GetEntityByID is an unlocked
            // Dictionary.TryGetValue racing with main-thread entity add/remove, so it can spuriously miss and
            // let us erase the owner of a still-live building (ownerless Ballista / Barracks). Never touch
            // ownership or debuff state from the finalizer thread.
            if (IsFinalizerLikeThread())
                return;

            // Never erase ownership or debuff state when a different live instance owns this ID.
            var game = DXGame.Current;
            if (game != null)
            {
                var live = game.GetEntityByID(__instance.ID);
                if (live != null && !object.ReferenceEquals(live, __instance))
                    return;
            }

            CoopTechManager.NotifyEntityDeadOrDisposed(__instance.ID);
            GameBridge.MarkEnhancersDirty(__instance);

            if (!CoopSessionManager.IsMultiFactionActive)
            {
                if (CoopSessionManager.IsArchonStickyOwnerSyncActive)
                    CoopSessionManager.RemoveArchonTrackedUnit(__instance.ID);
                return;
            }

            if (GameBridge.IsCommandCenter(__instance))
            {
                byte prevCcOwner = FactionOwnershipTracker.GetOwner(__instance.ID);
                ModLogger.Warn($"[FactionOwnership] Patch_DXEntity_Dispose_CleanupOwner disposing CommandCenter ID={__instance.ID} at ({__instance.CellX},{__instance.CellY}) (prevOwner=P{prevCcOwner}, alive={GameBridge.IsEntityAlive(__instance)}, infected={GameBridge.IsBuildingInfected(__instance)}, inScene={__instance.InScene}, tick={DXGame.Current?.IAIterationInt ?? -1}, thread={System.Threading.Thread.CurrentThread.ManagedThreadId}).");
                if (WonderCrowdfundManager.IsInitialized)
                    WonderCrowdfundManager.HandleCommandCenterDestroyed(__instance.ID);
            }
            else if (WonderCrowdfundManager.IsInitialized
                && (__instance.ID & 0x8000000000000000UL) == 0UL
                && WonderCrowdfundManager.TryClassifyEntityType(__instance.GetType(), out var disposedWonderKind))
            {
                // Catch direct Entity.Dispose() paths (notably CInfected when a building under construction
                // is infected by zombies, which bypasses CLife.Death / ZXLevelState.RecordEntityDead).
                WonderCrowdfundManager.HandleWonderDestroyed(disposedWonderKind, __instance.ID, recalculateFactions: false);
                if (disposedWonderKind == FunctionalWonderType.Spire)
                    __state = true;
            }
            FactionOwnershipTracker.RememberInstanceOwnerBeforeDispose(__instance);
            FactionOwnershipTracker.RemoveEntity(__instance.ID);
            if (GameBridge.IsCommandCenter(__instance))
                GameBridge.InvalidateCommandCenterCache();
        }

        [HarmonyPostfix]
        public static void Postfix(bool __state)
        {
            if (__state && CoopSessionManager.IsMultiFactionActive && FactionContextManager.IsInitialized && !LockstepClock.LoadingLevel)
                FactionContextManager.RecalculateAllFactions();
        }
    }

    /// <summary>
    /// Ensures ZXSystemGameLevel's Select CommandCenter action (bottom-right Select Base button &amp;
    /// CommandCenter hotkey) always points to the local player's own live CommandCenter rather than
    /// a null/disposed reference or a teammate's CommandCenter (which CSelectable ownership filtering
    /// would silently block). Pure local UI state: never mutates synced ownership tables.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_LevelSys_SelectCommandCenter
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.ResolveLevelSysSelectCommandCenterMethod();
        }

        [HarmonyPrefix]
        public static void Prefix()
        {
            if (LockstepClock.LoadingLevel)
                return;

            if (CoopSessionManager.IsMultiFactionActive && FactionOwnershipTracker.IsInitialized)
            {
                byte localId = CommandInterceptor.LocalPlayerId;
                DXEntity myCc = FactionOwnershipTracker.GetPrimaryCommandCenterForPlayer(localId);
                if (myCc != null)
                {
                    GameBridge.SetLevelSysCurrentCommandCenter(myCc);
                }
                else if (!FactionOwnershipTracker.IsExiled(localId))
                {
                    FactionOwnershipTracker.LogCommandCenterOwnerDiagnostic("SelectBaseButton", localId);
                }
                return;
            }

            DXEntity curCc = GameBridge.GetLevelSysCurrentCommandCenter();
            if (curCc == null || curCc.Disposed || !GameBridge.IsEntityAlive(curCc))
            {
                var aliveCcs = GameBridge.GetAllCommandCenters(aliveOnly: true);
                if (aliveCcs.Count > 0)
                    GameBridge.SetLevelSysCurrentCommandCenter(aliveCcs[0]);
            }
        }
    }

    // ========================================================================
    // 3. CommandCenter Death / Exile Handover (ZXLevelState.RecordEntityDead)
    // ========================================================================

    [HarmonyPatch]
    public static class Patch_LevelState_HandleCommandCenterDeath
    {
        public static MethodBase TargetMethod()
        {
            Type lsType = GameBridge.LevelStateType ?? GameBridge.GameAssembly?.GetType("ZX.ZXLevelState");
            return lsType != null
                ? AccessTools.Method(lsType, ObfuscatedSymbols.Method_LevelState_RecordEntityDead, new[] { typeof(DXEntity) })
                : null;
        }

        [HarmonyPrefix]
        public static void Prefix(DXEntity __0)
        {
            if (__0 == null || !GameBridge.IsCommandCenter(__0))
                return;

            if (CoopSessionManager.IsSessionActive
                && CoopSessionManager.IsInSyncedLevel
                && CoopSessionManager.Transport != null
                && CoopSessionManager.Transport.IsHost
                && !FactionOwnershipTracker.IsApplyingSyncedCcState)
            {
                CoopSessionManager.DispatchHostCommandCenterStateSync(__0.ID, 2);
            }

            if (!CoopSessionManager.IsMultiFactionActive)
                return;

            GameBridge.InvalidateCommandCenterCache();
            if (WonderCrowdfundManager.IsInitialized)
                WonderCrowdfundManager.HandleCommandCenterDestroyed(__0.ID);
            FactionOwnershipTracker.HandleCommandCenterDestroyed(__0);
        }

        [HarmonyPostfix]
        public static void Postfix(DXEntity __0)
        {
            if (!CoopSessionManager.IsMultiFactionActive || !FactionContextManager.IsInitialized || LockstepClock.LoadingLevel || __0 == null)
                return;
            if (!GameBridge.IsCommandCenter(__0) && GameBridge.IsPlayerEntity(__0))
                FactionContextManager.RecalculateAllFactions();
        }
    }

    /// <summary>
    /// Intercepts zombie infection application (CInfected.#=zwFrxy9J7y13r) on CommandCenter:
    /// - Under Multi-Faction AllBasesLost while at least one other uninfected CommandCenter survives,
    ///   applies non-defeat repairable infection (halts 8-hour CommandCenter gold/tax settlement,
    ///   retains all units & buildings of the player, and exposes ZX.Commands.Repair to restore the CC)
    ///   without scheduling TriggerGameEnd(false).
    /// - When the last uninfected CommandCenter is infected (or under AnyBaseLost), lets TriggerGameEnd(false)
    ///   proceed to Host-authoritative team defeat.
    /// Also isolates CInfected's visual InfectionSmokeRef entity allocation to VisualVfxContext so pool misses
    /// never shift _syncedEntityIdCounter.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_CInfected_CommandCenterInfection
    {
        [ThreadStatic]
        internal static bool InSceneAddedCall;

        [ThreadStatic]
        internal static bool EnteredSmokeVfxAfterApply;

        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeCInfected != null
                ? AccessTools.Method(GameBridge.TypeCInfected, ObfuscatedSymbols.Method_CInfected_ApplyInfection, Type.EmptyTypes)
                : null;
        }

        private static int CountOtherUninfectedCommandCenters(DXEntity currentCc)
        {
            var seenIds = new HashSet<ulong>();
            int count = 0;
            int curTick = DXGame.Current?.IAIterationInt ?? -1;

            var allAlive = GameBridge.GetAllCommandCenters(aliveOnly: false);
            for (int i = 0; i < allAlive.Count; i++)
            {
                var other = allAlive[i];
                if (other == null || other.Disposed || other.ID == currentCc.ID) continue;
                if (!GameBridge.IsEntityAlive(other) || GameBridge.IsBuildingInfected(other)) continue;
                if (FactionOwnershipTracker.IsPendingCcInfectionSync(other.ID, curTick)) continue;
                if (GameBridge.TypeCInfected != null && GameBridge.HasComponent(other, GameBridge.TypeCInfected)) continue;
                if (seenIds.Add(other.ID))
                    count++;
            }

            // During InitLevel save/snapshot deserialization, LevelEntities may not have called AddToScene()
            // on every CommandCenter yet; also scan ZXLevelState.LevelEntities so deserialization order never
            // mistakes an infected CC for the last CC.
            if (LockstepClock.LoadingLevel || GameBridge.IsLoadingSaveLevel())
            {
                var levelEnts = GameBridge.GetLevelStateEntitiesList();
                if (levelEnts != null)
                {
                    for (int i = 0; i < levelEnts.Count; i++)
                    {
                        if (!(levelEnts[i] is DXEntity other) || other.Disposed || other.ID == currentCc.ID) continue;
                        if (!GameBridge.IsCommandCenter(other) || !GameBridge.IsPlayerEntity(other)) continue;
                        if (!GameBridge.IsEntityAlive(other) || GameBridge.IsBuildingInfected(other)) continue;
                        if (FactionOwnershipTracker.IsPendingCcInfectionSync(other.ID, curTick)) continue;
                        if (GameBridge.TypeCInfected != null && GameBridge.HasComponent(other, GameBridge.TypeCInfected)) continue;
                        if (seenIds.Add(other.ID))
                            count++;
                    }
                }
            }

            return count;
        }

        [HarmonyPrefix]
        public static bool Prefix(DXComponent __instance)
        {
            var cc = __instance?.Entity;
            if (cc == null || cc.Disposed)
                return true;

            if (!GameBridge.IsCommandCenter(cc))
            {
                GameBridge.AbortActiveRepairOnBuildingInfection(cc);
                return true;
            }

            // Client never autonomously infects or ends the match on a CommandCenter: wait for Host's
            // lockstep SyncCommandCenterState (repairable infection) or LevelEnd (final defeat).
            if (CoopSessionManager.IsSessionActive
                && CoopSessionManager.IsInSyncedLevel
                && CoopSessionManager.Transport != null
                && !CoopSessionManager.Transport.IsHost
                && !FactionOwnershipTracker.IsApplyingSyncedCcState
                && !LockstepClock.LoadingLevel
                && !GameBridge.IsLoadingSaveLevel())
            {
                // Keep Client CC HP symmetric with Host while awaiting the lockstep SyncCommandCenterState
                // packet under AllBasesLost so Client zombies do not stop attacking a Life<=0 CC early.
                if (CoopSessionManager.IsMultiFactionActive
                    && CoopSessionManager.DefeatRule == MultiFactionDefeatRule.AllBasesLost
                    && CountOtherUninfectedCommandCenters(cc) > 0)
                {
                    int syncedLife = GameBridge.ComputeRepairableCommandCenterInfectedLife(cc);
                    if (GameBridge.GetLifeValue(cc) <= 0 && syncedLife > 0)
                        GameBridge.TrySetEntityLifeExact(cc, syncedLife);
                }
                DXEntity targetCc = cc;
                DXGame.Current?.PostMethods_OnStartFrame?.Invoke(() =>
                {
                    if (targetCc != null && !targetCc.Disposed && !GameBridge.IsBuildingInfected(targetCc))
                        GameBridge.TrySetSyncedBuildingInfectionState(targetCc, false);
                });
                return false;
            }

            if (!CoopSessionManager.IsMultiFactionActive)
                return true;

            int otherSurvivingCcs = CountOtherUninfectedCommandCenters(cc);
            if (CoopSessionManager.DefeatRule == MultiFactionDefeatRule.AllBasesLost && otherSurvivingCcs > 0)
            {
                // In live multiplayer sessions, defer Host's repairable CC infection to the exact same
                // lockstep TargetSimTick as Clients (carrying Host's exact post-infection life) so both
                // peers drop DXWorldGrid, redirect zombies, and start any later Repair from identical state.
                if (CoopSessionManager.IsSessionActive
                    && CoopSessionManager.IsInSyncedLevel
                    && CoopSessionManager.Transport != null
                    && CoopSessionManager.Transport.IsHost
                    && !CoopSessionManager.IsGameplayInputLocked
                    && !FactionOwnershipTracker.IsApplyingSyncedCcState
                    && !LockstepClock.LoadingLevel
                    && !GameBridge.IsLoadingSaveLevel())
                {
                    int curTick = DXGame.Current?.IAIterationInt ?? 0;
                    if (FactionOwnershipTracker.TryMarkPendingCcInfectionSync(cc.ID, curTick))
                    {
                        int syncedLife = GameBridge.ComputeRepairableCommandCenterInfectedLife(cc);
                        if (GameBridge.GetLifeValue(cc) <= 0 && syncedLife > 0)
                            GameBridge.TrySetEntityLifeExact(cc, syncedLife);
                        ModLogger.InfoImmediate($"[FactionOwnership] CommandCenter ID={cc.ID} infected under AllBasesLost ({otherSurvivingCcs} uninfected CC(s) remain) -> scheduling lockstep infection sync (life={syncedLife}).");
                        CoopSessionManager.DispatchHostCommandCenterStateSync(cc.ID, 1, syncedLife);
                    }
                    DXEntity targetCc = cc;
                    DXGame.Current?.PostMethods_OnStartFrame?.Invoke(() =>
                    {
                        if (targetCc != null && !targetCc.Disposed && !GameBridge.IsBuildingInfected(targetCc))
                            GameBridge.TrySetSyncedBuildingInfectionState(targetCc, false);
                    });
                    return false;
                }

                ModLogger.InfoImmediate($"[FactionOwnership] CommandCenter ID={cc.ID} infected under AllBasesLost ({otherSurvivingCcs} uninfected CC(s) remain) -> preserving ownership & enabling Repair.");
                GameBridge.ApplyRepairableCommandCenterInfection(cc, GameBridge.PendingSyncedCcInfectedLife);
                if (!FactionOwnershipTracker.IsApplyingSyncedCcState)
                    CoopSessionManager.DispatchHostCommandCenterStateSync(cc.ID, 1, GameBridge.GetLifeValue(cc));
                return false;
            }

            ModLogger.InfoImmediate($"[FactionOwnership] Final CommandCenter ID={cc.ID} infected (rule={CoopSessionManager.DefeatRule}, otherHealthy={otherSurvivingCcs}) -> proceeding to team defeat.");
            GameBridge.InvalidateCommandCenterCache();
            return true;
        }

        [HarmonyPostfix]
        public static void Postfix()
        {
            if (InSceneAddedCall && !EnteredSmokeVfxAfterApply)
            {
                LockstepClock.EnterVisualVfxContext();
                EnteredSmokeVfxAfterApply = true;
            }
        }
    }

    [HarmonyPatch]
    public static class Patch_CInfected_OnSceneAdded_SmokeIsolation
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeCInfected != null
                ? AccessTools.DeclaredMethod(GameBridge.TypeCInfected, "OnSceneAdded", Type.EmptyTypes)
                : null;
        }

        [HarmonyPrefix]
        public static void Prefix()
        {
            Patch_CInfected_CommandCenterInfection.InSceneAddedCall = true;
            Patch_CInfected_CommandCenterInfection.EnteredSmokeVfxAfterApply = false;
        }

        [HarmonyFinalizer]
        public static void Finalizer()
        {
            if (Patch_CInfected_CommandCenterInfection.EnteredSmokeVfxAfterApply)
            {
                LockstepClock.ExitVisualVfxContext();
                Patch_CInfected_CommandCenterInfection.EnteredSmokeVfxAfterApply = false;
            }
            Patch_CInfected_CommandCenterInfection.InSceneAddedCall = false;
        }
    }

    [HarmonyPatch]
    public static class Patch_CInfected_OnSceneRemoved_SmokeIsolation
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeCInfected != null
                ? AccessTools.DeclaredMethod(GameBridge.TypeCInfected, "OnSceneRemoved", Type.EmptyTypes)
                : null;
        }

        [HarmonyPrefix]
        public static void Prefix() => LockstepClock.EnterVisualVfxContext();

        [HarmonyFinalizer]
        public static void Finalizer() => LockstepClock.ExitVisualVfxContext();
    }

    [HarmonyPatch]
    public static class Patch_CInfected_OnEntityDetached_CommandCenterRestored
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeCInfected != null
                ? AccessTools.DeclaredMethod(GameBridge.TypeCInfected, "OnEntityDetached", Type.EmptyTypes)
                : null;
        }

        [HarmonyPostfix]
        public static void Postfix(DXComponent __instance)
        {
            var cc = __instance?.Entity;
            if (cc == null || cc.Disposed || !CoopSessionManager.IsMultiFactionActive)
                return;
            if (!GameBridge.IsCommandCenter(cc))
                return;

            GameBridge.InvalidateCommandCenterCache();
        }
    }

    // ========================================================================
    // 4. Multi-Base Zombie AI Routing & Roaming Exclusion (ZXBehaviour)
    // ========================================================================

    [HarmonyPatch]
    public static class Patch_ZXBehaviour_SetInfectedDestinyMultiBase
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            Type tBeh = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXBehaviour);
            if (tBeh == null) yield break;

            var f1 = tBeh.GetField(ObfuscatedSymbols.Field_ZXBehaviour_SetInfectedDestiny, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            object n1 = f1?.GetValue(null);
            var d1 = n1 != null ? AccessTools.Property(n1.GetType(), "OnExecute")?.GetValue(n1) as Delegate : null;
            if (d1?.Method != null) yield return d1.Method;

            var f2 = tBeh.GetField(ObfuscatedSymbols.Field_ZXBehaviour_SetInfectedDestiny2, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            object n2 = f2?.GetValue(null);
            var d2 = n2 != null ? AccessTools.Property(n2.GetType(), "OnExecute")?.GetValue(n2) as Delegate : null;
            if (d2?.Method != null) yield return d2.Method;
        }

        [HarmonyPostfix]
        public static void Postfix(object __0, ref IARes __result)
        {
            if (!CoopSessionManager.IsMultiFactionActive || __0 == null)
                return;

            DXEntity owner = GameBridge.GetBDataOwner(__0);
            if (FactionOwnershipTracker.HasFallenCommandCenters
                && GameBridge.TryGetBDataLastEnemyPosition(__0, out PointF lastEnemy)
                && FactionOwnershipTracker.IsPointOnFallenCommandCenter(lastEnemy))
            {
                GameBridge.SetBDataLastEnemyPosition(__0, null);
            }

            DXEntity targetCc = FactionOwnershipTracker.PickTargetCommandCenterForZombie(owner, splitDistantById: true);
            if (targetCc != null)
            {
                GameBridge.SetBDataTargetPosition(__0, (PointF)targetCc.Cell);
            }
        }
    }

    [HarmonyPatch]
    public static class Patch_ZXBehaviour_AttackCommandCenterCheckMultiBase
    {
        public static MethodBase TargetMethod()
        {
            Type tBeh = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXBehaviour);
            if (tBeh == null) return null;

            var fCheck = tBeh.GetField(ObfuscatedSymbols.Field_ZXBehaviour_AttackCCCheck, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            object nCheck = fCheck?.GetValue(null);
            var dExec = nCheck != null ? AccessTools.Property(nCheck.GetType(), "OnExecute")?.GetValue(nCheck) as Delegate : null;
            return dExec?.Method;
        }

        [HarmonyPostfix]
        public static void Postfix(object __0, ref IARes __result)
        {
            if (__result != IARes.Success
                || !FactionOwnershipTracker.HasFallenBasesOrExiledPlayers
                || __0 == null
                || !CoopSessionManager.IsMultiFactionActive)
                return;

            DXEntity owner = GameBridge.GetBDataOwner(__0);
            if (FactionOwnershipTracker.TryDemoteFallenInfectionZombie(__0, owner))
            {
                __result = IARes.Fail;
                return;
            }

            if (!FactionOwnershipTracker.HasFallenCommandCenters
                || !GameBridge.TryGetBDataTargetPosition(__0, out PointF curTarget)
                || !FactionOwnershipTracker.IsPointOnFallenCommandCenter(curTarget))
                return;

            DXEntity nextCc = FactionOwnershipTracker.PickTargetCommandCenterForZombie(owner, splitDistantById: true);
            if (nextCc != null)
            {
                if (owner != null)
                    FactionOwnershipTracker.ReassignZombieSwarmTargetIfPresent(owner.ID, FactionOwnershipTracker.GetOwner(nextCc.ID));
                object movable = GameBridge.GetMovableObject(owner);
                GameBridge.RedirectZombieToDestination(owner, __0, movable, (PointF)nextCc.Cell);
            }
        }
    }

    [HarmonyPatch]
    public static class Patch_ZXEntity_SpawnInfectedUnits_InfectionOrigin
    {
        public struct InfectionOriginScopeState
        {
            public byte PrevOriginOwner;
            public bool Applied;
        }

        public static MethodBase TargetMethod()
        {
            Type t = GameBridge.TypeZXEntity ?? GameBridge.GameAssembly?.GetType("ZX.Entities.ZXEntity");
            return t != null
                ? AccessTools.DeclaredMethod(t, ObfuscatedSymbols.Method_ZXEntity_SpawnInfectedUnits, Type.EmptyTypes)
                : null;
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.VeryLow)]
        public static void Prefix(DXEntity __instance, out InfectionOriginScopeState __state)
        {
            __state = new InfectionOriginScopeState
            {
                PrevOriginOwner = FactionSpawnContext.ActiveInfectionOriginOwner,
                Applied = false
            };
            if (!CoopSessionManager.IsMultiFactionActive || !FactionOwnershipTracker.IsInitialized || __instance == null)
                return;

            byte origin = FactionOwnershipTracker.GetInfectionOriginOwnerForSpawner(__instance);
            if (origin >= 1 && origin <= 3)
            {
                FactionSpawnContext.ActiveInfectionOriginOwner = origin;
                __state.Applied = true;
            }
        }

        [HarmonyFinalizer]
        public static void Finalizer(InfectionOriginScopeState __state)
        {
            if (__state.Applied)
                FactionSpawnContext.ActiveInfectionOriginOwner = __state.PrevOriginOwner;
        }
    }

    [HarmonyPatch]
    public static class Patch_ZXBehaviour_TargetCommandCenterMultiBase
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            Type tBeh = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXBehaviour);
            if (tBeh == null) yield break;

            var fTargetCc = tBeh.GetField(ObfuscatedSymbols.Field_ZXBehaviour_TargetCurrentCC, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            object nTargetCc = fTargetCc?.GetValue(null);
            var dTargetCc = nTargetCc != null ? AccessTools.Property(nTargetCc.GetType(), "OnExecute")?.GetValue(nTargetCc) as Delegate : null;
            if (dTargetCc?.Method != null) yield return dTargetCc.Method;

            var mFind1 = AccessTools.Method(tBeh, ObfuscatedSymbols.Method_ZXBehaviour_FindBuildingOrCC, new[] { typeof(int) });
            if (mFind1 != null)
            {
                object n1 = mFind1.Invoke(null, new object[] { 10 });
                var d1 = n1 != null ? AccessTools.Property(n1.GetType(), "OnExecute")?.GetValue(n1) as Delegate : null;
                if (d1?.Method != null) yield return d1.Method;
            }

            var mFind2 = AccessTools.Method(tBeh, ObfuscatedSymbols.Method_ZXBehaviour_FindEnabledBldgOrCC, new[] { typeof(int) });
            if (mFind2 != null)
            {
                object n2 = mFind2.Invoke(null, new object[] { 10 });
                var d2 = n2 != null ? AccessTools.Property(n2.GetType(), "OnExecute")?.GetValue(n2) as Delegate : null;
                if (d2?.Method != null) yield return d2.Method;
            }
        }

        [HarmonyPostfix]
        public static void Postfix(object __0, ref IARes __result)
        {
            if (!CoopSessionManager.IsMultiFactionActive || __0 == null)
                return;

            DXEntity currentTarget = GameBridge.GetBDataTargetEntity(__0);
            if (currentTarget != null && !GameBridge.IsCommandCenter(currentTarget))
                return;

            DXEntity owner = GameBridge.GetBDataOwner(__0);
            DXEntity targetCc = FactionOwnershipTracker.PickTargetCommandCenterForZombie(owner, splitDistantById: true);
            if (targetCc != null)
            {
                GameBridge.SetBDataTargetEntity(__0, targetCc);
                __result = IARes.Success;
            }
        }
    }

    [HarmonyPatch]
    public static class Patch_ZXBehaviour_RoamingMultiBaseClamp
    {
        private static readonly object _cellsAwayLock = new object();
        private static PropertyInfo _propCellsAwayCC;
        private static Func<object, int> _fastGetCellsAwayCC;
        private static volatile bool _cellsAwayCompiled;

        internal static void PrewarmFastDelegate()
        {
            if (_cellsAwayCompiled) return;
            Type tUnit = GameBridge.GameAssembly?.GetType("ZX.Entities.Unit");
            if (tUnit != null)
                EnsureCellsAwayCompiled(tUnit);
        }

        private static void EnsureCellsAwayCompiled(Type candidateType)
        {
            if (_cellsAwayCompiled || candidateType == null) return;
            lock (_cellsAwayLock)
            {
                if (_cellsAwayCompiled) return;
                try
                {
                    if (_propCellsAwayCC == null)
                        _propCellsAwayCC = candidateType.GetProperty("CellsAwayCommandCenterWhenRoaming", BindingFlags.Public | BindingFlags.Instance);
                    if (_propCellsAwayCC == null) return;
                    var getter = _propCellsAwayCC.GetGetMethod(true);
                    var declType = _propCellsAwayCC.DeclaringType;
                    if (getter != null && declType != null)
                    {
                        var dm = new System.Reflection.Emit.DynamicMethod(
                            "TABCoop_GetCellsAwayCC",
                            typeof(int),
                            new[] { typeof(object) },
                            typeof(Patch_ZXBehaviour_RoamingMultiBaseClamp).Module,
                            skipVisibility: true);
                        var il = dm.GetILGenerator();
                        var lblBad = il.DefineLabel();
                        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
                        il.Emit(System.Reflection.Emit.OpCodes.Isinst, declType);
                        il.Emit(System.Reflection.Emit.OpCodes.Dup);
                        il.Emit(System.Reflection.Emit.OpCodes.Brfalse_S, lblBad);
                        il.Emit(System.Reflection.Emit.OpCodes.Callvirt, getter);
                        il.Emit(System.Reflection.Emit.OpCodes.Ret);
                        il.MarkLabel(lblBad);
                        il.Emit(System.Reflection.Emit.OpCodes.Pop);
                        il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4_M1);
                        il.Emit(System.Reflection.Emit.OpCodes.Ret);
                        _fastGetCellsAwayCC = (Func<object, int>)dm.CreateDelegate(typeof(Func<object, int>));
                    }
                }
                catch
                {
                    _fastGetCellsAwayCC = null;
                }
                finally
                {
                    _cellsAwayCompiled = true;
                }
            }
        }

        private static int GetCellsAwayCCFast(object owner)
        {
            if (owner == null) return 0;
            if (!_cellsAwayCompiled)
                EnsureCellsAwayCompiled(owner.GetType());

            var fast = _fastGetCellsAwayCC;
            if (fast != null)
            {
                int val = fast(owner);
                return val >= 0 ? val : 0;
            }
            var prop = _propCellsAwayCC;
            if (prop == null || !prop.DeclaringType.IsInstanceOfType(owner))
                return 0;
            return Convert.ToInt32(prop.GetValue(owner));
        }

        public static MethodBase TargetMethod()
        {
            Type tBeh = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXBehaviour);
            if (tBeh == null) return null;

            var fRoam = tBeh.GetField(ObfuscatedSymbols.Field_ZXBehaviour_PickRoamingCell, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            object nRoam = fRoam?.GetValue(null);
            var dOpen = nRoam != null ? AccessTools.Property(nRoam.GetType(), "OnOpen")?.GetValue(nRoam) as Delegate : null;
            return dOpen?.Method;
        }

        [HarmonyPrefix]
        public static bool Prefix(object __0)
        {
            if (!Determinism.LockstepClock.IsDeterministicModeActive || __0 == null)
                return true;

            DXEntity owner = GameBridge.GetBDataOwner(__0);
            if (Determinism.ZombieSimulationLodManager.ShouldSuppressFarFieldIdleRoam(owner))
            {
                GameBridge.SetBDataTargetPosition(__0, null);
                return false;
            }
            return true;
        }

        [HarmonyPostfix]
        public static void Postfix(object __0)
        {
            if (!CoopSessionManager.IsMultiFactionActive || __0 == null)
                return;

            PointF? targetPos = GameBridge.GetBDataTargetPosition(__0);
            if (!targetPos.HasValue) return;

            DXEntity owner = GameBridge.GetBDataOwner(__0);
            if (owner == null) return;

            int minCells = GetCellsAwayCCFast(owner);
            if (minCells <= 0) return;

            var ccs = GameBridge.GetAliveCommandCentersCached();
            if (ccs.Count <= 1) return;

            Point targetCell = Point.Truncate(targetPos.Value);
            for (int i = 0; i < ccs.Count; i++)
            {
                Point ccCell = ccs[i].Cell;
                if (!owner.Cell.InRange(ccCell, minCells) && targetCell.InRange(ccCell, minCells))
                {
                    GameBridge.SetBDataTargetPosition(__0, null);
                    return;
                }
            }
        }
    }
}
