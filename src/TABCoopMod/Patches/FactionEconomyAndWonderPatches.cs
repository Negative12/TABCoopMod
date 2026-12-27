using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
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
    internal static class FactionMayorBannerTracker
    {
        public static string LastAppliedMayorName;
        public static byte LastAppliedPlayerId;
    }

    // ========================================================================
    // 1. Per-Faction Context Swaps for Economy & Command Lifecycle
    // ========================================================================

    /// <summary>
    /// Hooks ZXLevelState.NeedsRecalculate (#=zv7139RDgRLf_PO97vA==) cleanly (avoiding
    /// ZXLevelState.Recalculate's C# 'catch when' filter IL) so every dirty recalculation
    /// recomputes all player ledgers and shared Spire energy pool without resetting ZXLevelState to a merged sum.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_ZXLevelState_Recalculate_MultiFaction
    {
        [ThreadStatic]
        private static bool _inRecalcAll;

        public static MethodBase TargetMethod()
        {
            Type t = GameBridge.LevelStateType ?? GameBridge.GameAssembly?.GetType("ZX.ZXLevelState");
            return t != null ? AccessTools.Method(t, ObfuscatedSymbols.Method_LevelState_GetEnableRecalc, Type.EmptyTypes) : null;
        }

        [HarmonyPrefix]
        public static void Prefix()
        {
            // In single-faction deterministic mode, invalidate Building.UnderEnhancerBuilding's render-frame
            // cache before vanilla ZXLevelState.#=zBpC6By32LAqv() sums totals (RecalculateAllFactions does
            // this per-faction in Multi-Faction mode). Note: #=zBpC6By32LAqv() itself contains Eazfuscator
            // 'catch when' IL and must not be patched directly.
            if (LockstepClock.IsDeterministicModeActive && !LockstepClock.LoadingLevel && !CoopSessionManager.IsMultiFactionActive)
                GameBridge.InvalidateAllBuildingsEnhancerCache();
        }

        [HarmonyPostfix]
        public static void Postfix(ref bool __result)
        {
            if (!__result || !CoopSessionManager.IsMultiFactionActive || !FactionContextManager.IsInitialized)
                return;

            // Even inside PushContext (ContextDepth > 0) or re-entrant/concurrent calls, never let
            // vanilla ZXLevelState.#=zBpC6By32LAqv() run a global full-map sum over the active owner's
            // ledger. RecalculateAllFactions() flushes the active owner, recalculates all factions
            // independently, and restores the active owner.
            // Do NOT clear NeedsRecalculate: vanilla sets it true once after level init as an enable flag
            // and never sets it back to true on building completion/destruction.
            if (!_inRecalcAll && !FactionContextManager.InRecalculateAll)
            {
                _inRecalcAll = true;
                try
                {
                    FactionContextManager.RecalculateAllFactions();
                }
                finally
                {
                    _inRecalcAll = false;
                }
            }
            __result = false;
        }
    }

    /// <summary>
    /// Routes resource generator 8-hour production ticks & CommandCenter 8-hour step (#=zgLWBIL0dUIT9ZcCNSQ==)
    /// into the owning player's independent ledger.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_CResourceGenerator_Update_Context
    {
        private static Func<object, bool> _fastShouldRunGenerator;
        private static bool _genGuardCompiled;

        private static bool ShouldPushContextForGenerator(DXComponent comp)
        {
            if (!_genGuardCompiled)
            {
                _genGuardCompiled = true;
                try
                {
                    Type t = GameBridge.TypeCResourceGenerator ?? GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CResourceGenerator);
                    var gCounter = t?.GetProperty("Counter", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetGetMethod(true);
                    var gInterval = t?.GetProperty("GenerationIntervalMs", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetGetMethod(true);
                    if (t != null && gCounter != null && gInterval != null)
                    {
                        var dm = new System.Reflection.Emit.DynamicMethod(
                            "TABCoop_ShouldRunResourceGen",
                            typeof(bool),
                            new[] { typeof(object) },
                            typeof(Patch_CResourceGenerator_Update_Context).Module,
                            skipVisibility: true);
                        var il = dm.GetILGenerator();
                        var loc = il.DeclareLocal(t);
                        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
                        il.Emit(System.Reflection.Emit.OpCodes.Castclass, t);
                        il.Emit(System.Reflection.Emit.OpCodes.Stloc, loc);
                        il.Emit(System.Reflection.Emit.OpCodes.Ldloc, loc);
                        il.Emit(System.Reflection.Emit.OpCodes.Callvirt, gCounter);
                        il.Emit(System.Reflection.Emit.OpCodes.Ldc_R8, 33.34);
                        il.Emit(System.Reflection.Emit.OpCodes.Add);
                        il.Emit(System.Reflection.Emit.OpCodes.Ldloc, loc);
                        il.Emit(System.Reflection.Emit.OpCodes.Callvirt, gInterval);
                        il.Emit(System.Reflection.Emit.OpCodes.Conv_R8);
                        il.Emit(System.Reflection.Emit.OpCodes.Clt);
                        il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4_0);
                        il.Emit(System.Reflection.Emit.OpCodes.Ceq);
                        il.Emit(System.Reflection.Emit.OpCodes.Ret);
                        _fastShouldRunGenerator = (Func<object, bool>)dm.CreateDelegate(typeof(Func<object, bool>));
                    }
                }
                catch
                {
                    _fastShouldRunGenerator = null;
                }
            }
            return _fastShouldRunGenerator == null || _fastShouldRunGenerator(comp);
        }

        public static MethodBase TargetMethod()
        {
            Type t = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CResourceGenerator);
            return t != null ? AccessTools.Method(t, ObfuscatedSymbols.Method_CResourceGenerator_Update, Type.EmptyTypes) : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(DXComponent __instance, out bool __state)
        {
            __state = false;
            var ent = __instance?.Entity;
            if (ent != null && GameBridge.IsBuildingInfected(ent))
            {
                // An infected CommandCenter keeps Enabled=true solely to anchor the TeslaTower perimeter;
                // block its CResourceGenerator so 8-hour base gold/tax settlement never runs while infected.
                return false;
            }
            if (!CoopSessionManager.IsMultiFactionActive || !FactionContextManager.IsInitialized)
            {
                if (!CoopSessionManager.IsMultiFactionActive
                    && LockstepClock.IsDeterministicModeActive
                    && !LockstepClock.LoadingLevel
                    && ent != null
                    && GameBridge.IsEntityEnabled(ent)
                    && GameBridge.IsCommandCenter(ent)
                    && ShouldPushContextForGenerator(__instance))
                {
                    // Vanilla ZXLevelState.UpdateResourcesStats (#=zBpC6By32LAqv) only runs on render frames
                    // (OnStartFrame). Refresh before Archon CommandCenter 8-hour settlement so multi-tick
                    // catchup and background pumping never compute tax from stale GoldGeneratedByCommandCenter.
                    GameBridge.CallLevelStateRecalculate();
                }
                return true;
            }
            if (ent == null || !GameBridge.IsEntityEnabled(ent))
                return true;
            if (!ShouldPushContextForGenerator(__instance))
                return true;

            byte owner = FactionOwnershipTracker.ResolveOrAssignOwner(ent);
            if (owner != 0)
            {
                if (GameBridge.IsCommandCenter(ent) && !LockstepClock.LoadingLevel)
                    FactionContextManager.RecalculateAllFactions();
                FactionContextManager.PushContext(owner);
                __state = true;
            }
            return true;
        }

        [HarmonyFinalizer]
        public static void Finalizer(bool __state)
        {
            if (__state) FactionContextManager.PopContext();
        }
    }

    /// <summary>
    /// Replaces Building.UnderEnhancerBuilding's local Render_Iteration>>4 cache with deterministic
    /// simulation-state tracking (#43), keeping Archon and Multi-Faction resource enhancers synchronized
    /// regardless of render FPS, window minimization, or multi-tick fast-forward.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_Building_GetUnderEnhancerBuilding
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeBuilding != null
                ? AccessTools.PropertyGetter(GameBridge.TypeBuilding, "UnderEnhancerBuilding")
                : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(DXEntity __instance, ref object __result)
        {
            if (GameBridge.TryGetUnderEnhancerBuildingsDeterministic(__instance, out object detResult))
            {
                __result = detResult;
                return false;
            }
            return true;
        }
    }

    /// <summary>
    /// Ensures Building.UnderEnhancerBuilding cache stamps are invalidated deterministically before
    /// single-faction ZXLevelState recalculation or 8-hour tax steps, orders Archon negative-gold
    /// unit desertion deterministically by (Level asc, ID asc), and routes Multi-Faction 8-hour
    /// upkeep / oil unit stock drain / negative-gold unit desertion strictly through Execute8HourStepForPlayer.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_ZXLevelState_Determinism_EnhancerCacheReset
    {
        public static MethodBase TargetMethod()
        {
            Type lsType = GameBridge.LevelStateType ?? GameBridge.GameAssembly?.GetType("ZX.ZXLevelState");
            return lsType != null ? AccessTools.Method(lsType, ObfuscatedSymbols.Method_LevelState_8hStep, new[] { typeof(int) }) : null;
        }

        public static IOrderedEnumerable<T> DeterministicOrderUnitsByLevelThenId<T>(
            IEnumerable<T> source,
            Func<T, int> levelSelector) where T : DXEntity
        {
            IOrderedEnumerable<T> ordered = Enumerable.OrderBy(source, levelSelector);
            if (!LockstepClock.IsDeterministicModeActive)
                return ordered;
            return Enumerable.ThenBy(ordered, e => e != null ? e.ID : 0UL);
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            Type tUnit = GameBridge.TypeUnit ?? GameBridge.GameAssembly?.GetType("ZX.Entities.Unit");
            MethodInfo genericReplacement = tUnit != null
                ? typeof(Patch_ZXLevelState_Determinism_EnhancerCacheReset)
                    .GetMethod(nameof(DeterministicOrderUnitsByLevelThenId), BindingFlags.Public | BindingFlags.Static)
                    ?.MakeGenericMethod(tUnit)
                : null;

            int replaced = 0;
            foreach (var ins in instructions)
            {
                if (genericReplacement != null
                    && (ins.opcode == OpCodes.Call || ins.opcode == OpCodes.Callvirt)
                    && ins.operand is MethodInfo mi
                    && mi.IsGenericMethod
                    && mi.DeclaringType == typeof(Enumerable)
                    && mi.Name == nameof(Enumerable.OrderBy))
                {
                    var ga = mi.GetGenericArguments();
                    if (ga.Length == 2 && ga[0] == tUnit && ga[1] == typeof(int))
                    {
                        var call = new CodeInstruction(OpCodes.Call, genericReplacement);
                        call.labels.AddRange(ins.labels);
                        call.blocks.AddRange(ins.blocks);
                        replaced++;
                        yield return call;
                        continue;
                    }
                }
                yield return ins;
            }

            if (replaced != 1)
            {
                ModLogger.Warn($"[Determinism] Expected 1 OrderBy<Unit,int> in OnCommandCenterGoldGenerated, replaced {replaced}.");
            }
        }

        [HarmonyPrefix]
        public static bool Prefix(out int __state)
        {
            __state = -1;
            if (LockstepClock.IsDeterministicModeActive && !LockstepClock.LoadingLevel)
            {
                if (!CoopSessionManager.IsMultiFactionActive)
                    GameBridge.CallLevelStateRecalculate();
                else
                    GameBridge.InvalidateAllBuildingsEnhancerCache();
            }

            if (CoopSessionManager.IsMultiFactionActive && FactionContextManager.IsInitialized && !LockstepClock.LoadingLevel)
            {
                byte pid = FactionContextManager.CurrentActiveOwner;
                if (pid >= 1 && pid <= 3)
                    FactionContextManager.Execute8HourStepForPlayer(pid);
                return false;
            }

            if (!CoopSessionManager.IsMultiFactionActive
                && !LockstepClock.LoadingLevel
                && CoopTechManager.IsMechOilHalvedForPlayer(1))
            {
                GameBridge.ReadRawLevelEconomyState(out var pre);
                __state = pre.Oil;
            }
            return true;
        }

        [HarmonyPostfix]
        public static void Postfix(int __state)
        {
            if (__state < 0 || CoopSessionManager.IsMultiFactionActive || LockstepClock.LoadingLevel)
                return;
            if (!CoopTechManager.IsMechOilHalvedForPlayer(1))
                return;

            int nonMechOil = 0, mechRawOil = 0;
            var game = DXGame.Current;
            Type tHuman = GameBridge.TypeHuman;
            if (game != null && tHuman != null)
            {
                foreach (var h in game.EntitiesOfType(tHuman))
                {
                    if (h == null || h.Disposed || !GameBridge.IsPlayerEntity(h) || !GameBridge.IsEntityAlive(h)) continue;
                    var dp = GameBridge.GetEntityDefaultParamsBoxed(h);
                    if (dp == null) continue;
                    GameBridge.ReadDefaultParamsStats(dp, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _,
                        out _, out _, out _, out int og, out _, out _, out _, out _, out _);
                    if (og < 0 && GameBridge.IsUnitEntity(h))
                        mechRawOil += -og;
                    else
                        nonMechOil += og;
                }
            }

            if (mechRawOil <= 0)
                return;

            GameBridge.ReadRawLevelEconomyState(out var post);
            int cap = Math.Max(50, post.ResourceStorage);
            int expectedDelta = nonMechOil - CoopTechManager.ComputeHalvedOilUpkeep(mechRawOil);
            int targetOil = Math.Max(0, Math.Min(cap, __state + expectedDelta));
            int diff = targetOil - post.Oil;
            if (diff != 0)
                GameBridge.AdjustLevelStateOilDirect(diff);
        }
    }

    /// <summary>
    /// Ensures Building.RecalcResources (#=z3rO8Jok=) adds the scaled Spire energy supply
    /// ((800 * (2 + N - 1)) / 2 -> 1200 in 2P, 1600 in 3P) directly to TheSpire's cached resources.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_Building_RecalcResources_SpireScale
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeBuilding != null
                ? AccessTools.Method(GameBridge.TypeBuilding, ObfuscatedSymbols.Method_Building_RecalcResources, Type.EmptyTypes)
                : null;
        }

        [HarmonyPrefix]
        public static void Prefix(object __instance, out bool __state)
        {
            __state = false;
            if (!CoopSessionManager.IsMultiFactionActive || !FactionContextManager.IsInitialized || FactionContextManager.InRecalculateAll || !(__instance is DXEntity ent))
                return;

            byte owner = FactionOwnershipTracker.ResolveOrAssignOwner(ent);
            if (owner != 0 && FactionContextManager.CurrentActiveOwner != owner)
            {
                FactionContextManager.PushContext(owner);
                __state = true;
            }
        }

        [HarmonyPostfix]
        public static void Postfix(object __instance)
        {
            if (!CoopSessionManager.IsMultiFactionActive || !WonderCrowdfundManager.IsInitialized || __instance == null)
                return;
            if (GameBridge.TypeTheSpire != null && GameBridge.TypeTheSpire.IsInstanceOfType(__instance))
            {
                int baseEnergy = GameBridge.GetEntityDefaultEnergySupply(__instance as DXEntity, 800);
                int scaledEnergy = WonderCrowdfundManager.GetScaledSpireEnergy(baseEnergy);
                GameBridge.ApplyBuildingEnergyOverride(__instance, scaledEnergy);
            }
        }

        [HarmonyFinalizer]
        public static void Finalizer(bool __state)
        {
            if (__state) FactionContextManager.PopContext();
        }
    }

    /// <summary>
    /// Synchronizes PickableItem pickup (#=zmrUbwuk=) via idempotent lockstep NetCommandType.PickupItem
    /// in live multiplayer sessions so minor sub-cell unit position drift never causes AsyncEconAlign to
    /// claw back picked-up resources, and swaps CurrentCommandCenter + ledger to the picker's faction.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_PickableItem_Consume_Context
    {
        public struct PickupScopeState
        {
            public bool PushedContext;
            public bool SwappedCachedCc;
            public DXEntity PrevCachedCc;
            public Point? PrevCachedCell;
            public DXEntity OwnerCc;
            public MultiFactionCurrentCcScopeHelper.SwapState LevelSysCcScope;
        }

        private static readonly object _pickupDedupLock = new object();
        private static readonly Dictionary<ulong, int> _recentPickupDispatches = new Dictionary<ulong, int>();
        private static int _lastDispatchTick;

        internal static void ResetPickupDispatchDedup()
        {
            lock (_pickupDedupLock)
            {
                _recentPickupDispatches.Clear();
                _lastDispatchTick = 0;
            }
        }

        internal static bool TryClaimPickupDispatchWindow(ulong pickableId, int curTick, bool isGameplayInputLocked)
        {
            if (pickableId == 0UL || isGameplayInputLocked)
                return false;

            lock (_pickupDedupLock)
            {
                if (curTick < _lastDispatchTick || _recentPickupDispatches.Count > 256)
                    _recentPickupDispatches.Clear();
                _lastDispatchTick = curTick;

                if (_recentPickupDispatches.TryGetValue(pickableId, out int prevTick) && curTick - prevTick < 45)
                    return false;

                _recentPickupDispatches[pickableId] = curTick;
                return true;
            }
        }

        public static MethodBase TargetMethod()
        {
            Type t = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_PickableItem);
            Type tHuman = GameBridge.GameAssembly?.GetType("ZX.Entities.Human");
            if (t == null || tHuman == null) return null;
            return AccessTools.Method(t, ObfuscatedSymbols.Method_PickableItem_Pick, new[] { tHuman });
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance, object __0, out PickupScopeState __state)
        {
            __state = default;
            if (__instance == null || __0 == null)
                return true;

            if (CommandInterceptor.IsInterceptionEnabled
                && !CommandExecutor.IsReplayingCommand
                && CoopSessionManager.IsSessionActive
                && CoopSessionManager.IsInSyncedLevel
                && !LockstepClock.LoadingLevel)
            {
                if (!(__instance is DXEntity pickable) || !(__0 is DXEntity picker)
                    || pickable.Disposed || picker.Disposed || GameBridge.IsPickableAlreadyPicked(pickable))
                {
                    return false;
                }

                int curTick = DXGame.Current?.IAIterationInt ?? 0;
                if (!TryClaimPickupDispatchWindow(pickable.ID, curTick, CoopSessionManager.IsGameplayInputLocked))
                    return false;

                byte dispatchOwner = CoopSessionManager.IsMultiFactionActive && FactionOwnershipTracker.IsInitialized
                    ? FactionOwnershipTracker.ResolveOrAssignOwner(picker)
                    : CommandInterceptor.LocalPlayerId;
                if (dispatchOwner == 0)
                    dispatchOwner = CommandInterceptor.LocalPlayerId != 0 ? CommandInterceptor.LocalPlayerId : (byte)1;

                var netCmd = new NetCommand
                {
                    Type = NetCommandType.PickupItem,
                    PlayerId = dispatchOwner,
                    TargetSimTick = curTick,
                    ExecutorEntityIds = new[] { picker.ID },
                    TargetEntityId = pickable.ID
                };
                CommandInterceptor.OnLocalCommandCaptured?.Invoke(netCmd);
                return false;
            }

            if (!CoopSessionManager.IsMultiFactionActive || !FactionContextManager.IsInitialized)
                return true;

            if (__0 is DXEntity pickerEnt)
            {
                byte owner = FactionOwnershipTracker.ResolveOrAssignOwner(pickerEnt);
                if (owner != 0)
                {
                    if (FactionContextManager.CurrentActiveOwner != owner)
                    {
                        FactionContextManager.PushContext(owner);
                        __state.PushedContext = true;
                    }
                    MultiFactionCurrentCcScopeHelper.EnterForOwner(owner, out __state.LevelSysCcScope);
                    DXEntity ownerCc = FactionOwnershipTracker.GetPrimaryCommandCenterForPlayer(owner);
                    if (ownerCc != null && !ownerCc.Disposed)
                    {
                        __state.OwnerCc = ownerCc;
                        __state.SwappedCachedCc = GameBridge.SwapLevelStateCachedCC(
                            ownerCc, out __state.PrevCachedCc, out __state.PrevCachedCell);
                    }
                }
            }
            return true;
        }

        [HarmonyFinalizer]
        public static void Finalizer(PickupScopeState __state)
        {
            try
            {
                if (__state.OwnerCc != null && !__state.OwnerCc.Disposed)
                    GameBridge.CallBuildingRecalculateNear(__state.OwnerCc);
            }
            finally
            {
                if (__state.SwappedCachedCc)
                    GameBridge.RestoreLevelStateCachedCC(__state.PrevCachedCc, __state.PrevCachedCell);
                MultiFactionCurrentCcScopeHelper.Exit(in __state.LevelSysCcScope);
                if (__state.PushedContext)
                {
                    FactionContextManager.PopContext();
                    if (!LockstepClock.LoadingLevel)
                        FactionContextManager.RecalculateAllFactions();
                }
            }
        }
    }

    /// <summary>
    /// Intercepts GoldPerKill drops arriving on the simulation thread outside any faction context
    /// (ContextDepth == 0) and distributes them deterministically without IL-patching CLife.Update.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_ZXLevelState_AddGoldDirect_KillBounty
    {
        public static MethodBase TargetMethod()
        {
            Type t = GameBridge.LevelStateType ?? GameBridge.GameAssembly?.GetType("ZX.ZXLevelState");
            return t != null ? AccessTools.Method(t, ObfuscatedSymbols.Method_LevelState_AddGoldDirect, new[] { typeof(int) }) : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(int __0)
        {
            if (!CoopSessionManager.IsMultiFactionActive || !FactionContextManager.IsInitialized)
                return true;
            if (LockstepClock.LoadingLevel || FactionContextManager.ContextDepth > 0)
                return true;
            if (!LockstepClock.IsSimulationThreadActive || __0 <= 0)
                return true;

            FactionContextManager.DistributeKillGoldDeterministically(__0);
            return false;
        }
    }

    /// <summary>
    /// Context-swaps queued command advancement & cancellations in CCommandable into the entity owner's ledger.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_CCommandable_QueueMethods_Context
    {
        private static MethodBase _mUpdateTick;
        private static Func<object, bool> _fastHasProgressCmd;
        private static bool _cmdGuardCompiled;

        private static bool HasProgressCmdFast(DXComponent comp)
        {
            if (!_cmdGuardCompiled)
            {
                _cmdGuardCompiled = true;
                try
                {
                    Type t = GameBridge.TypeCCommandable;
                    var fActive = t?.GetField(ObfuscatedSymbols.Field_CCommandable_ShouldUpdateCmd, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (t != null && fActive != null && fActive.FieldType == typeof(bool))
                    {
                        var dm = new System.Reflection.Emit.DynamicMethod(
                            "TABCoop_CCommandableHasProgress",
                            typeof(bool),
                            new[] { typeof(object) },
                            typeof(Patch_CCommandable_QueueMethods_Context).Module,
                            skipVisibility: true);
                        var il = dm.GetILGenerator();
                        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
                        il.Emit(System.Reflection.Emit.OpCodes.Castclass, t);
                        il.Emit(System.Reflection.Emit.OpCodes.Ldfld, fActive);
                        il.Emit(System.Reflection.Emit.OpCodes.Ret);
                        _fastHasProgressCmd = (Func<object, bool>)dm.CreateDelegate(typeof(Func<object, bool>));
                    }
                }
                catch
                {
                    _fastHasProgressCmd = null;
                }
            }
            return _fastHasProgressCmd == null || _fastHasProgressCmd(comp);
        }

        public static IEnumerable<MethodBase> TargetMethods()
        {
            Type t = GameBridge.TypeCCommandable;
            if (t == null) yield break;

            var mAdv = AccessTools.Method(t, ObfuscatedSymbols.Method_CCommandable_AdvanceQueue, Type.EmptyTypes);
            if (mAdv != null) yield return mAdv;

            var mCancelCur = AccessTools.Method(t, ObfuscatedSymbols.Method_CCommandable_CancelCurrent, Type.EmptyTypes);
            if (mCancelCur != null) yield return mCancelCur;

            var mCancelAt = AccessTools.Method(t, ObfuscatedSymbols.Method_CCommandable_CancelQueueAt, new[] { typeof(int) });
            if (mCancelAt != null) yield return mCancelAt;

            var mUpdate = AccessTools.Method(t, ObfuscatedSymbols.Method_CLife_Update, Type.EmptyTypes);
            _mUpdateTick = mUpdate;
            if (mUpdate != null) yield return mUpdate;
        }

        [HarmonyPrefix]
        public static void Prefix(DXComponent __instance, MethodBase __originalMethod, out bool __state)
        {
            __state = false;
            if (!CoopSessionManager.IsMultiFactionActive || !FactionContextManager.IsInitialized || __instance?.Entity == null)
                return;
            if (ReferenceEquals(__originalMethod, _mUpdateTick) && !HasProgressCmdFast(__instance))
                return;

            byte owner = FactionOwnershipTracker.ResolveOrAssignOwner(__instance.Entity);
            if (owner != 0)
            {
                FactionContextManager.PushContext(owner);
                __state = true;
            }
        }

        [HarmonyFinalizer]
        public static void Finalizer(bool __state)
        {
            if (__state) FactionContextManager.PopContext();
        }
    }

    /// <summary>
    /// Context-swaps direct ZXCommand execution / completion / cancellation overrides
    /// (Technology, Upgrade, UndoBuilding, Destroy) into the executor entity owner's ledger,
    /// and forwards Functional Wonder construction cancels into WonderCrowdfundManager.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_ZXCommand_Lifecycle_Context
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            if (GameBridge.GameAssembly == null || GameBridge.TypeZXEntity == null) yield break;

            string[] typeNames =
            {
                ObfuscatedSymbols.Type_Technology,
                ObfuscatedSymbols.Type_UndoBuilding,
                ObfuscatedSymbols.Type_Destroy,
                ObfuscatedSymbols.Type_Upgrade,
                ObfuscatedSymbols.Type_Repair,
                "ZX.Commands.Train"
            };

            foreach (string name in typeNames)
            {
                Type t = GameBridge.GameAssembly.GetType(name);
                if (t == null) continue;

                var mExec = GameBridge.TypeZXCommandTarget != null
                    ? AccessTools.Method(t, ObfuscatedSymbols.Method_Command_ExecuteImpl, new[] { GameBridge.TypeZXEntity, GameBridge.TypeZXCommandTarget })
                    : null;
                if (mExec != null && mExec.DeclaringType == t) yield return mExec;

                var mComp = AccessTools.Method(t, ObfuscatedSymbols.Method_Command_OnComplete, new[] { GameBridge.TypeZXEntity });
                if (mComp != null && mComp.DeclaringType == t) yield return mComp;

                var mRef = AccessTools.Method(t, ObfuscatedSymbols.Method_ZXCommand_CancelRefund, new[] { GameBridge.TypeZXEntity });
                if (mRef != null && mRef.DeclaringType == t) yield return mRef;

                var mQueued = AccessTools.Method(t, ObfuscatedSymbols.Method_ZXCommand_OnEnqueue, new[] { GameBridge.TypeZXEntity });
                if (mQueued != null && mQueued.DeclaringType == t) yield return mQueued;

                var mUnqueued = AccessTools.Method(t, ObfuscatedSymbols.Method_ZXCommand_OnDequeue, new[] { GameBridge.TypeZXEntity });
                if (mUnqueued != null && mUnqueued.DeclaringType == t) yield return mUnqueued;
            }

            if (GameBridge.TypeZXCommand != null)
            {
                var mCancel = AccessTools.Method(GameBridge.TypeZXCommand, ObfuscatedSymbols.Method_ZXCommand_CancelProgress, new[] { GameBridge.TypeZXEntity, typeof(bool) });
                if (mCancel != null) yield return mCancel;
            }
        }

        [HarmonyPrefix]
        public static void Prefix(object __instance, object __0, MethodBase __originalMethod, out bool __state)
        {
            __state = false;
            if (!CoopSessionManager.IsMultiFactionActive || !FactionContextManager.IsInitialized)
                return;

            if (__0 is DXEntity exec)
            {
                // Intercept Functional Wonder construction cancellation BEFORE building disappears
                if (__originalMethod != null && __originalMethod.Name == ObfuscatedSymbols.Method_Command_ExecuteImpl)
                {
                    string cmdTypeName = __instance?.GetType().FullName;
                    bool isUndo = cmdTypeName == ObfuscatedSymbols.Type_UndoBuilding;
                    bool isDestroy = cmdTypeName == ObfuscatedSymbols.Type_Destroy;
                    if ((isUndo || isDestroy) && WonderCrowdfundManager.TryClassifyEntityType(exec.GetType(), out var wKind))
                    {
                        var st = WonderCrowdfundManager.GetState(wKind);
                        if (st != null && st.BuildingEntityId == exec.ID)
                        {
                            if (GameBridge.IsBuildingBeingBuilt(exec))
                            {
                                WonderCrowdfundManager.HandleConstructionCanceled(wKind, isUndo ? 100 : 50);
                            }
                            else
                            {
                                // Completed Functional Wonder manually destroyed -> re-open BuildFunding
                                WonderCrowdfundManager.HandleWonderDestroyed(wKind, exec.ID, recalculateFactions: false);
                            }
                        }
                    }
                }

                byte owner = FactionOwnershipTracker.ResolveOrAssignOwner(exec);
                if (owner != 0)
                {
                    FactionContextManager.PushContext(owner);
                    __state = true;
                }
            }
        }

        [HarmonyPostfix]
        public static void Postfix(object __instance, object __0, MethodBase __originalMethod)
        {
            if (CoopSessionManager.IsMultiFactionActive
                && __originalMethod != null
                && __originalMethod.Name == ObfuscatedSymbols.Method_Command_OnComplete
                && GameBridge.TypeRepair != null
                && GameBridge.TypeRepair.IsInstanceOfType(__instance)
                && __0 is DXEntity repairedEnt
                && GameBridge.IsCommandCenter(repairedEnt))
            {
                ModLogger.InfoImmediate($"[FactionOwnership] CommandCenter ID={repairedEnt.ID} repair completed -> restoring base economic settlement.");
                GameBridge.HandleCommandCenterRepaired(repairedEnt);
            }
        }

        [HarmonyFinalizer]
        public static void Finalizer(bool __state)
        {
            if (__state) FactionContextManager.PopContext();
        }
    }

    // ========================================================================
    // 2. Functional & Output Wonder Isolation, Tech/Limited Buildings & Completion
    // ========================================================================

    internal static class MultiFactionTechAndLimitHelpers
    {
        private static bool _helpersInit;
        private static Func<object, object, bool> _callCreateEntityIsVisible;
        private static Func<object, object, bool> _callZXCmdIsVisible;
        private static Func<object, object, bool> _callZXCmdCanExecute;
        private static Func<object, object, bool> _callCheckPerTickProd;
        private static MethodInfo _mErrAllBuilt;
        private static MethodInfo _mErrMinColonists;
        private static MethodInfo _mErrNotEnoughRes;

        private static void EnsureHelpers()
        {
            if (_helpersInit) return;
            _helpersInit = true;
            try
            {
                Type tCmd = GameBridge.TypeZXCommand;
                Type tEnt = GameBridge.TypeZXEntity;
                Type tCreate = GameBridge.GameAssembly?.GetType("ZX.Commands.CreateEntityCommand");
                if (tCmd == null || tEnt == null) return;

                if (tCreate != null)
                {
                    var mCreateVis = AccessTools.DeclaredMethod(tCreate, ObfuscatedSymbols.Method_ZXCommand_IsVisible, new[] { tEnt });
                    if (mCreateVis != null)
                        _callCreateEntityIsVisible = CompileNonVirtualTwoArgBool(mCreateVis, tCreate, tEnt, "TABCoop_CallCreateEntityIsVisible");
                }

                var mCmdVis = AccessTools.DeclaredMethod(tCmd, ObfuscatedSymbols.Method_ZXCommand_IsVisible, new[] { tEnt });
                if (mCmdVis != null)
                    _callZXCmdIsVisible = CompileNonVirtualTwoArgBool(mCmdVis, tCmd, tEnt, "TABCoop_CallZXCmdIsVisible");

                var mCmdExec = AccessTools.DeclaredMethod(tCmd, ObfuscatedSymbols.Method_ZXCommand_CanExecute, new[] { tEnt });
                if (mCmdExec != null)
                    _callZXCmdCanExecute = CompileNonVirtualTwoArgBool(mCmdExec, tCmd, tEnt, "TABCoop_CallZXCmdCanExecute");

                var mProd = AccessTools.DeclaredMethod(tCmd, ObfuscatedSymbols.Method_ZXCommand_CheckPerTickProd, new[] { tEnt });
                if (mProd != null)
                    _callCheckPerTickProd = CompileNonVirtualTwoArgBool(mProd, tCmd, tEnt, "TABCoop_CallCheckPerTickProd");

                _mErrAllBuilt = AccessTools.DeclaredMethod(tCmd, ObfuscatedSymbols.Method_ZXCommand_MaxInstancesMsg, Type.EmptyTypes);
                _mErrMinColonists = AccessTools.DeclaredMethod(tCmd, ObfuscatedSymbols.Method_ZXCommand_MinColonistsMsg, Type.EmptyTypes);
                _mErrNotEnoughRes = AccessTools.DeclaredMethod(tCmd, ObfuscatedSymbols.Method_ZXCommand_NotEnoughResourcesMsg, Type.EmptyTypes);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[MultiFactionTechAndLimitHelpers] Init warning: {ex.Message}");
            }
        }

        private static Func<object, object, bool> CompileNonVirtualTwoArgBool(MethodInfo target, Type thisType, Type argType, string name)
        {
            var dm = new System.Reflection.Emit.DynamicMethod(
                name,
                typeof(bool),
                new[] { typeof(object), typeof(object) },
                typeof(MultiFactionTechAndLimitHelpers).Module,
                skipVisibility: true);
            var il = dm.GetILGenerator();
            il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
            il.Emit(System.Reflection.Emit.OpCodes.Castclass, thisType);
            il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);
            il.Emit(System.Reflection.Emit.OpCodes.Castclass, argType);
            il.Emit(System.Reflection.Emit.OpCodes.Call, target);
            il.Emit(System.Reflection.Emit.OpCodes.Ret);
            return (Func<object, object, bool>)dm.CreateDelegate(typeof(Func<object, object, bool>));
        }

        public static byte ResolveActivePlayer(object executor)
        {
            byte owner = 0;
            if (executor is DXEntity execEnt)
            {
                owner = FactionOwnershipTracker.GetOwner(execEnt.ID);
                if (owner == 0)
                    owner = FactionOwnershipTracker.GetBoundInstanceOwner(execEnt);
            }
            if (owner == 0 && CommandExecutor.ActiveCommandPlayerId != 0)
                owner = CommandExecutor.ActiveCommandPlayerId;
            if (owner == 0 && FactionContextManager.ContextDepth > 0)
                owner = FactionContextManager.CurrentActiveOwner;
            if (owner == 0)
                owner = FactionOwnershipTracker.LocalPlayerId;
            if (owner == 0)
                owner = FactionContextManager.CurrentActiveOwner;
            return owner != 0 ? owner : (byte)1;
        }

        public static byte ResolveActivePlayerForCommand(object cmd, object executor)
        {
            if (cmd != null
                && executor is DXEntity execEnt
                && CoopSharedInnStore.IsSharedInn(execEnt.ID)
                && GameBridge.IsContractMercenaryCommand(cmd))
            {
                byte buyer = (CommandExecutor.IsReplayingCommand && CommandExecutor.ActiveCommandPlayerId != 0)
                    ? CommandExecutor.ActiveCommandPlayerId
                    : CommandInterceptor.LocalPlayerId;
                if (CoopSharedInnStore.CanPlayerAccessMercenaryShop(buyer, execEnt))
                    return buyer;
            }
            return ResolveActivePlayer(executor);
        }

        public static int CountOwnedEntitiesOfType(Type entType, byte owner)
        {
            var game = DXGame.Current;
            if (game == null || entType == null) return 0;
            int count = 0;
            lock (DXGame.SyncLogic)
            {
                foreach (var ent in game.EntitiesOfType(entType))
                {
                    if (ent == null || ent.Disposed) continue;
                    if (FactionOwnershipTracker.GetOwner(ent.ID) == owner)
                        count++;
                }
            }
            return count;
        }

        public static bool HasOwnedEnabledEntityOfType(Type entType, byte owner)
        {
            var game = DXGame.Current;
            if (game == null || entType == null) return false;
            lock (DXGame.SyncLogic)
            {
                foreach (var ent in game.EntitiesOfType(entType))
                {
                    if (ent == null || ent.Disposed) continue;
                    if (FactionOwnershipTracker.GetOwner(ent.ID) == owner && GameBridge.IsEntityEnabled(ent))
                        return true;
                }
            }
            return false;
        }

        public static bool CallCreateEntityBaseIsVisible(object cmd, object executor)
        {
            EnsureHelpers();
            return _callCreateEntityIsVisible == null || _callCreateEntityIsVisible(cmd, executor);
        }

        public static bool CallZXCommandBaseIsVisible(object cmd, object executor)
        {
            EnsureHelpers();
            return _callZXCmdIsVisible == null || _callZXCmdIsVisible(cmd, executor);
        }

        public static bool CallZXCommandBaseCanExecute(object cmd, object executor)
        {
            EnsureHelpers();
            return _callZXCmdCanExecute == null || _callZXCmdCanExecute(cmd, executor);
        }

        public static bool CallCheckPerTickProduction(object cmd, object tmplEnt)
        {
            EnsureHelpers();
            return _callCheckPerTickProd == null || _callCheckPerTickProd(cmd, tmplEnt);
        }

        public static string GetAllInstancesBuiltError(object cmd)
        {
            EnsureHelpers();
            try
            {
                if (_mErrAllBuilt != null && cmd != null)
                    return _mErrAllBuilt.Invoke(cmd, null) as string;
            }
            catch { }
            return "All instances already built";
        }

        public static string FormatMinColonistsError(object cmd, int requiredColonists)
        {
            EnsureHelpers();
            try
            {
                if (_mErrMinColonists != null && cmd != null)
                {
                    string fmt = _mErrMinColonists.Invoke(cmd, null) as string;
                    if (!string.IsNullOrEmpty(fmt))
                        return string.Format(fmt, requiredColonists);
                }
            }
            catch { }
            return $"Requires {requiredColonists} colonists";
        }

        public static string GetNotEnoughResourcesError(object cmd)
        {
            EnsureHelpers();
            try
            {
                if (_mErrNotEnoughRes != null && cmd != null)
                {
                    string msg = _mErrNotEnoughRes.Invoke(cmd, null) as string;
                    if (!string.IsNullOrWhiteSpace(msg))
                        return msg.TrimEnd('.', '。', ' ', ':');
                }
            }
            catch { }
            return "Not enough resources";
        }

        public static string FormatWonderVoucherRequiredError(FunctionalWonderType kind)
        {
            var st = WonderCrowdfundManager.GetState(kind);
            if (st != null && st.Phase == WonderPhase.Researching)
                return "Wonder research in progress (F7)";
            if (st != null && st.Phase == WonderPhase.ResearchFunding)
                return "Requires Wonder research in F7";
            return "Requires Wonder build crowdfunding (F7)";
        }

        public static string FormatWonderUpkeepError(object cmd, int workReq, int workAvail, int foodReq, int foodAvail, int engReq, int engAvail)
        {
            var parts = new List<string>(3);
            if (workReq > 0 && workAvail < workReq) parts.Add($"Workers {workAvail}/{workReq}");
            if (foodReq > 0 && foodAvail < foodReq) parts.Add($"Food {foodAvail}/{foodReq}");
            if (engReq > 0 && engAvail < engReq) parts.Add($"Energy {engAvail}/{engReq}");
            string baseMsg = GetNotEnoughResourcesError(cmd);
            return parts.Count > 0 ? $"{baseMsg} ({string.Join(", ", parts)})" : baseMsg;
        }

        public static string FormatBuildingRequisiteError(Type buildingReq, byte owner)
        {
            string name = GameBridge.GetEntityTemplateDisplayName(buildingReq);
            var game = DXGame.Current;
            if (game != null && buildingReq != null && owner > 0)
            {
                bool hasUnderConstruction = false;
                bool hasDisabled = false;
                foreach (var ent in game.EntitiesOfType(buildingReq))
                {
                    if (ent == null || ent.Disposed || !GameBridge.IsPlayerEntity(ent)) continue;
                    if (FactionOwnershipTracker.ResolveOrAssignOwner(ent) != owner) continue;
                    if (!GameBridge.IsEntityAlive(ent) || GameBridge.IsBuildingInfected(ent)) continue;
                    if (GameBridge.IsBuildingBeingBuilt(ent))
                        hasUnderConstruction = true;
                    else if (!GameBridge.IsEntityEnabled(ent))
                        hasDisabled = true;
                }
                if (hasUnderConstruction)
                    return $"Requires {name} (under construction)";
                if (hasDisabled)
                    return $"Requires powered & active {name}";
            }
            return $"Requires {name}";
        }
    }

    /// <summary>
    /// Isolates MaxInstances > 0 buildings/Wonders:
    /// - Functional Wonders (Telescope/Academy/Spire): strictly 1 globally across team.
    /// - Output Wonders (CrystalPalace/Transmutator/Victorious) & other MaxInstances>0 (WoodWorkshop/StoneWorkshop/Foundry/etc.): per player.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_Build_AllInstancesAlreadyBuilt_MultiFaction
    {
        private static PropertyInfo _pBuildEntity;

        public static MethodBase TargetMethod()
        {
            Type tBuild = GameBridge.GameAssembly?.GetType("ZX.Commands.Build");
            return tBuild != null ? AccessTools.PropertyGetter(tBuild, "AllInstancesAlreadyBuilt") : null;
        }

        [HarmonyPostfix]
        public static void Postfix(object __instance, ref bool __result)
        {
            if (!CoopSessionManager.IsMultiFactionActive || !FactionContextManager.IsInitialized || __instance == null)
                return;

            if (_pBuildEntity == null)
                _pBuildEntity = __instance.GetType().GetProperty("Entity", BindingFlags.Public | BindingFlags.Instance);
            var tmplEnt = _pBuildEntity?.GetValue(__instance) as DXEntity;
            if (tmplEnt == null) return;

            Type entType = tmplEnt.GetType();
            if (WonderCrowdfundManager.TryClassifyEntityType(entType, out var fKind))
            {
                __result = WonderCrowdfundManager.IsWonderBlockedGlobally(fKind);
                return;
            }

            object dp = GameBridge.GetEntityDefaultParamsBoxed(tmplEnt);
            if (dp == null) return;
            GameBridge.ReadEntityBuildLimits(dp, out int maxInstances, out _, out _);
            if (maxInstances <= 0)
            {
                __result = false;
                return;
            }

            byte activeOwner = MultiFactionTechAndLimitHelpers.ResolveActivePlayer(null);
            __result = MultiFactionTechAndLimitHelpers.CountOwnedEntitiesOfType(entType, activeOwner) >= maxInstances;
        }
    }

    /// <summary>
    /// Shared helper to temporarily zero Gold/Wood/Stone/Iron/Oil on a Functional Wonder entity
    /// default params under VoucherCostSwapLock while ReadyVoucher is active (keeping ValueType
    /// signatures untouched for Desktop CLR 4.6 Harmony compatibility).
    /// </summary>
    public static class WonderVoucherCostHelper
    {
        public struct CostSwapState
        {
            public bool LockTaken;
            public bool Swapped;
            public object Dp;
            public int G, W, S, I, O;
        }

        public static void EnterZeroCost(Type entType, DXEntity candidateEntity, bool requireTemplateRef, out CostSwapState state)
        {
            state = default;
            if (!CoopSessionManager.IsMultiFactionActive || !WonderCrowdfundManager.IsInitialized || entType == null)
                return;
            if (!WonderCrowdfundManager.TryClassifyEntityType(entType, out var fKind)
                || !WonderCrowdfundManager.CanPlaceBuildVoucher(fKind))
                return;

            var tmpl = DXGame.Current?.GetEntityFromType(entType) as DXEntity;
            if (tmpl == null)
                return;
            if (requireTemplateRef && !ReferenceEquals(candidateEntity, tmpl))
                return;

            object dp = GameBridge.GetEntityDefaultParamsBoxed(tmpl);
            if (dp == null)
                return;

            System.Threading.Monitor.Enter(GameBridge.VoucherCostSwapLock, ref state.LockTaken);
            try
            {
                if (GameBridge.PushZeroCostOnDefaultParams(dp, out int g, out int w, out int s, out int i, out int o))
                {
                    state.Swapped = true;
                    state.Dp = dp;
                    state.G = g;
                    state.W = w;
                    state.S = s;
                    state.I = i;
                    state.O = o;
                }
                else if (state.LockTaken)
                {
                    System.Threading.Monitor.Exit(GameBridge.VoucherCostSwapLock);
                    state.LockTaken = false;
                }
            }
            catch
            {
                if (state.LockTaken)
                {
                    System.Threading.Monitor.Exit(GameBridge.VoucherCostSwapLock);
                    state.LockTaken = false;
                }
            }
        }

        public static void ExitZeroCost(CostSwapState state)
        {
            try
            {
                if (state.Swapped)
                    GameBridge.PopZeroCostOnDefaultParams(state.Dp, state.G, state.W, state.S, state.I, state.O);
            }
            finally
            {
                if (state.LockTaken)
                    System.Threading.Monitor.Exit(GameBridge.VoucherCostSwapLock);
            }
        }
    }

    /// <summary>
    /// Temporarily zeroes Gold/Wood/Stone/Iron/Oil on the Functional Wonder entity template while
    /// Build.#=zcPu1$70ruiRE(ZXEntity) evaluates a ReadyVoucher, keeping ValueType return untouched in CLR 4.6.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_Build_VoucherCost
    {
        private static PropertyInfo _pEntityTypeProp;

        public static MethodBase TargetMethod()
        {
            Type tBuild = GameBridge.GameAssembly?.GetType("ZX.Commands.Build");
            if (tBuild == null || GameBridge.TypeZXEntity == null) return null;
            return AccessTools.Method(tBuild, ObfuscatedSymbols.Method_ZXCommand_GetCost, new[] { GameBridge.TypeZXEntity });
        }

        [HarmonyPrefix]
        public static void Prefix(object __instance, out WonderVoucherCostHelper.CostSwapState __state)
        {
            __state = default;
            if (__instance == null) return;
            if (_pEntityTypeProp == null)
                _pEntityTypeProp = __instance.GetType().GetProperty("EntityType", BindingFlags.Public | BindingFlags.Instance);
            Type entType = _pEntityTypeProp?.GetValue(__instance) as Type;
            WonderVoucherCostHelper.EnterZeroCost(entType, null, requireTemplateRef: false, out __state);
        }

        [HarmonyFinalizer]
        public static void Finalizer(WonderVoucherCostHelper.CostSwapState __state)
        {
            WonderVoucherCostHelper.ExitZeroCost(__state);
        }
    }

    /// <summary>
    /// Mirrors Patch_Build_VoucherCost for ZXResourcesCost.#=zoL958Hc=(ZXEntity) so OCellAreaCursor's
    /// map placement check (ZXEntity.#=zHioNf2xvLKIpURojtg==) sees 0 Gold/Wood/Stone/Iron/Oil while a
    /// Functional Wonder ReadyVoucher is active instead of demanding a second 1.0x vanilla stockpile.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_ZXResourcesCost_VoucherForEntity
    {
        public static MethodBase TargetMethod()
        {
            if (GameBridge.TypeZXResourcesCost == null || GameBridge.TypeZXEntity == null) return null;
            return AccessTools.Method(GameBridge.TypeZXResourcesCost, ObfuscatedSymbols.Method_ZXResourcesCost_ForEntity, new[] { GameBridge.TypeZXEntity });
        }

        [HarmonyPrefix]
        public static void Prefix(object __0, out WonderVoucherCostHelper.CostSwapState __state)
        {
            __state = default;
            if (__0 is DXEntity ent)
                WonderVoucherCostHelper.EnterZeroCost(ent.GetType(), ent, requireTemplateRef: true, out __state);
        }

        [HarmonyFinalizer]
        public static void Finalizer(WonderVoucherCostHelper.CostSwapState __state)
        {
            WonderVoucherCostHelper.ExitZeroCost(__state);
        }
    }

    [HarmonyPatch]
    public static class Patch_Build_IsVisible_Wonder
    {
        private static PropertyInfo _pEntityTypeProp;

        public static MethodBase TargetMethod()
        {
            Type tBuild = GameBridge.GameAssembly?.GetType("ZX.Commands.Build");
            if (tBuild == null || GameBridge.TypeZXEntity == null) return null;
            return AccessTools.Method(tBuild, ObfuscatedSymbols.Method_ZXCommand_IsVisible, new[] { GameBridge.TypeZXEntity });
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance, object __0, ref bool __result)
        {
            if (!CoopSessionManager.IsMultiFactionActive || !FactionContextManager.IsInitialized || __instance == null)
                return true;

            if (_pEntityTypeProp == null)
                _pEntityTypeProp = __instance.GetType().GetProperty("EntityType", BindingFlags.Public | BindingFlags.Instance);
            Type entType = _pEntityTypeProp?.GetValue(__instance) as Type;
            if (entType == null) return true;

            if (WonderCrowdfundManager.IsInitialized && WonderCrowdfundManager.TryClassifyEntityType(entType, out var fKind))
            {
                if (!WonderCrowdfundManager.CanPlaceBuildVoucher(fKind))
                    return true;

                if (WonderCrowdfundManager.IsWonderBlockedGlobally(fKind))
                {
                    __result = false;
                    return false;
                }
                if (fKind == FunctionalWonderType.Telescope && __0 != null && GameBridge.GetCommandCenterTelescopeEnabled(__0))
                {
                    __result = false;
                    return false;
                }

                __result = true;
                return false;
            }

            // Isolate MaxInstances > 0 visibility per player so P1 building a WoodWorkshop/StoneWorkshop/Foundry/
            // OutputWonder does not hide the build command from P2/P3.
            var tmpl = DXGame.Current?.GetEntityFromType(entType) as DXEntity;
            object dp = tmpl != null ? GameBridge.GetEntityDefaultParamsBoxed(tmpl) : null;
            if (dp == null) return true;
            GameBridge.ReadEntityBuildLimits(dp, out int maxInstances, out _, out _);
            if (maxInstances <= 0)
                return true;

            byte owner = MultiFactionTechAndLimitHelpers.ResolveActivePlayer(__0);
            FactionContextManager.PushContext(owner);
            try
            {
                if (!MultiFactionTechAndLimitHelpers.CallCreateEntityBaseIsVisible(__instance, __0))
                {
                    __result = false;
                    return false;
                }

                __result = MultiFactionTechAndLimitHelpers.CountOwnedEntitiesOfType(entType, owner) < maxInstances;
                return false;
            }
            finally
            {
                FactionContextManager.PopContext();
            }
        }
    }

    /// <summary>
    /// Ensures ZXCommand.IsVisible and CreateEntityCommand.IsVisible (covering all maxInstances==0
    /// tech-unlocked buildings, Train, and Upgrade commands) always drain any concurrent DedicatedSimWorker
    /// tick on the main thread and evaluate OnlyOneExecutedCommandsFinished against the executor's owner ledger.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_CommandVisibility_OwnerContext_MultiFaction
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            if (GameBridge.TypeZXEntity == null) yield break;

            if (GameBridge.TypeZXCommand != null)
            {
                var mCmdVis = AccessTools.DeclaredMethod(
                    GameBridge.TypeZXCommand,
                    ObfuscatedSymbols.Method_ZXCommand_IsVisible,
                    new[] { GameBridge.TypeZXEntity });
                if (mCmdVis != null) yield return mCmdVis;
            }

            Type tCreate = GameBridge.GameAssembly?.GetType("ZX.Commands.CreateEntityCommand");
            if (tCreate != null)
            {
                var mCreateVis = AccessTools.DeclaredMethod(
                    tCreate,
                    ObfuscatedSymbols.Method_ZXCommand_IsVisible,
                    new[] { GameBridge.TypeZXEntity });
                if (mCreateVis != null) yield return mCreateVis;
            }
        }

        [HarmonyPrefix]
        public static void Prefix(object __instance, object __0, out bool __state)
        {
            __state = false;
            if (!CoopSessionManager.IsMultiFactionActive || !FactionContextManager.IsInitialized)
                return;

            byte owner = MultiFactionTechAndLimitHelpers.ResolveActivePlayerForCommand(__instance, __0);
            if (owner != 0)
            {
                if (!Determinism.DeterministicSandboxPatches.IsAsyncTickInFlight
                    && FactionContextManager.CurrentActiveOwner == owner)
                {
                    return;
                }
                FactionContextManager.PushContext(owner);
                __state = true;
            }
        }

        [HarmonyFinalizer]
        public static void Finalizer(bool __state)
        {
            if (__state) FactionContextManager.PopContext();
        }
    }

    [HarmonyPatch]
    public static class Patch_Build_CanExecute_Wonder
    {
        private static PropertyInfo _pEntityTypeProp;

        public static MethodBase TargetMethod()
        {
            Type tBuild = GameBridge.GameAssembly?.GetType("ZX.Commands.Build");
            if (tBuild == null || GameBridge.TypeZXEntity == null) return null;
            return AccessTools.Method(tBuild, ObfuscatedSymbols.Method_ZXCommand_CanExecute, new[] { GameBridge.TypeZXEntity });
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance, object __0, ref bool __result, out bool __state)
        {
            __state = false;
            if (!CoopSessionManager.IsMultiFactionActive || !FactionContextManager.IsInitialized || __instance == null)
                return true;

            if (_pEntityTypeProp == null)
                _pEntityTypeProp = __instance.GetType().GetProperty("EntityType", BindingFlags.Public | BindingFlags.Instance);
            Type entType = _pEntityTypeProp?.GetValue(__instance) as Type;
            if (entType == null) return true;

            byte owner = MultiFactionTechAndLimitHelpers.ResolveActivePlayer(__0);
            if (owner != 0)
            {
                FactionContextManager.PushContext(owner);
                __state = true;
            }

            if (WonderCrowdfundManager.IsInitialized && WonderCrowdfundManager.TryClassifyEntityType(entType, out var fKind))
            {
                if (WonderCrowdfundManager.IsWonderBlockedGlobally(fKind))
                {
                    GameBridge.SetCommandErrorMessage(__instance, MultiFactionTechAndLimitHelpers.GetAllInstancesBuiltError(__instance));
                    __result = false;
                    return false;
                }
                if (!WonderCrowdfundManager.CanPlaceBuildVoucher(fKind))
                {
                    GameBridge.SetCommandErrorMessage(__instance, MultiFactionTechAndLimitHelpers.FormatWonderVoucherRequiredError(fKind));
                    __result = false;
                    return false;
                }
                // Once ReadyVoucher is active (team unlocked + funded Research & Build), allow any non-blocked placement
                // that passes the placer's own upkeep check (Workers/Food/Energy) without single-player colonist/Foundry locks.
                var wonderTmpl = DXGame.Current?.GetEntityFromType(entType) as DXEntity;
                if (wonderTmpl != null && GameBridge.TryGetEntityResourcesCost(entType, out _, out _, out _, out _, out _, out int foodReq, out int workReq, out int engReq))
                {
                    if (GameBridge.ReadRawLevelEconomyState(out var e))
                    {
                        int freeWorkers = e.WorkersSupply - e.WorkersNeeded;
                        int freeFood = e.FoodSupply - e.FoodNeeded;
                        int freeEng = e.EnergySupply - e.EnergyNeeded;
                        bool workersOk = workReq <= 0 || freeWorkers >= workReq;
                        bool foodOk = foodReq <= 0 || freeFood >= foodReq;
                        bool engOk = engReq <= 0 || freeEng >= engReq;
                        __result = workersOk && foodOk && engOk;
                        if (!__result)
                        {
                            GameBridge.SetCommandErrorMessage(__instance,
                                MultiFactionTechAndLimitHelpers.FormatWonderUpkeepError(__instance, workReq, freeWorkers, foodReq, freeFood, engReq, freeEng));
                            ModLogger.Info($"[WonderCrowdfund] CanExecute({fKind}, P{owner}) false: need(W={workReq},F={foodReq},E={engReq}), avail(W={freeWorkers},F={freeFood},E={freeEng})");
                        }
                        return false;
                    }
                }
                __result = true;
                return false;
            }

            // Isolate MaxInstances, MinColonistsRequisite scaling, and BuildingRequisite per player
            // for all non-Functional-Wonder buildings (WoodWorkshop, StoneWorkshop, Foundry, Output Wonders, etc.).
            var tmpl = DXGame.Current?.GetEntityFromType(entType) as DXEntity;
            object dp = tmpl != null ? GameBridge.GetEntityDefaultParamsBoxed(tmpl) : null;
            if (dp == null) return true;

            GameBridge.ReadEntityBuildLimits(dp, out int maxInstances, out int minColonists, out Type buildingReq);
            if (maxInstances <= 0 && minColonists <= 0 && buildingReq == null)
                return true;

            int ownedCount = MultiFactionTechAndLimitHelpers.CountOwnedEntitiesOfType(entType, owner);

            if (maxInstances > 0 && ownedCount >= maxInstances)
            {
                GameBridge.SetCommandErrorMessage(__instance, MultiFactionTechAndLimitHelpers.GetAllInstancesBuiltError(__instance));
                __result = false;
                return false;
            }

            if (minColonists > 0)
            {
                int reqCol = minColonists * (1 + ownedCount);
                int haveCol = GameBridge.ReadRawLevelEconomyState(out var eco) ? eco.Colonists : 0;
                if (reqCol > haveCol)
                {
                    GameBridge.SetCommandErrorMessage(__instance, MultiFactionTechAndLimitHelpers.FormatMinColonistsError(__instance, reqCol));
                    __result = false;
                    return false;
                }
            }

            if (!MultiFactionTechAndLimitHelpers.CallCheckPerTickProduction(__instance, tmpl))
            {
                __result = false;
                return false;
            }

            if (buildingReq != null && !MultiFactionTechAndLimitHelpers.HasOwnedEnabledEntityOfType(buildingReq, owner))
            {
                GameBridge.SetCommandErrorMessage(__instance, MultiFactionTechAndLimitHelpers.FormatBuildingRequisiteError(buildingReq, owner));
                __result = false;
                return false;
            }

            __result = MultiFactionTechAndLimitHelpers.CallZXCommandBaseCanExecute(__instance, __0);
            return false;
        }

        [HarmonyFinalizer]
        public static void Finalizer(bool __state)
        {
            if (__state) FactionContextManager.PopContext();
        }
    }

    /// <summary>
    /// Isolates ZXCommandDefaultParams.BuildingRequisite per player for all ZXCommand subclasses
    /// (Train, Upgrade, Technology, Build base.CanExecute, etc.).
    /// </summary>
    [HarmonyPatch]
    public static class Patch_ZXCommand_CanExecute_BuildingRequisite
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeZXCommand != null && GameBridge.TypeZXEntity != null
                ? AccessTools.DeclaredMethod(GameBridge.TypeZXCommand, ObfuscatedSymbols.Method_ZXCommand_CanExecute, new[] { GameBridge.TypeZXEntity })
                : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance, object __0, ref bool __result, out bool __state)
        {
            __state = false;
            if (!CoopSessionManager.IsMultiFactionActive || !FactionContextManager.IsInitialized || __instance == null)
                return true;

            byte owner = MultiFactionTechAndLimitHelpers.ResolveActivePlayerForCommand(__instance, __0);
            if (owner != 0)
            {
                FactionContextManager.PushContext(owner);
                __state = true;
            }

            if (GameBridge.IsBuildOrBonusCommand(__instance, out bool isBonus) && isBonus)
            {
                Type bonusBuildingType = GameBridge.GetBuildingTypeFromCommand(__instance);
                if (bonusBuildingType != null
                    && WonderCrowdfundManager.IsInitialized
                    && WonderCrowdfundManager.TryClassifyEntityType(bonusBuildingType, out var fBonusKind)
                    && WonderCrowdfundManager.IsWonderBlockedGlobally(fBonusKind))
                {
                    GameBridge.SetCommandErrorMessage(__instance, MultiFactionTechAndLimitHelpers.GetAllInstancesBuiltError(__instance));
                    __result = false;
                    return false;
                }
                return true;
            }

            Type buildingReq = GameBridge.GetCommandBuildingRequisite(__instance);
            if (buildingReq == null)
                return true;

            if (!MultiFactionTechAndLimitHelpers.HasOwnedEnabledEntityOfType(buildingReq, owner))
            {
                GameBridge.SetCommandErrorMessage(__instance, MultiFactionTechAndLimitHelpers.FormatBuildingRequisiteError(buildingReq, owner));
                __result = false;
                return false;
            }

            return true;
        }

        [HarmonyFinalizer]
        public static void Finalizer(bool __state)
        {
            if (__state) FactionContextManager.PopContext();
        }
    }

    /// <summary>
    /// Isolates Technology.IsVisible (#=zXAX1VeKTLe7O) MaxInstances filtering per player
    /// so P1 building a MaxInstances=1 tech-unlocked building (e.g. Output Wonder) does not
    /// hide that research command from P2/P3.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_Technology_IsVisible_MultiFaction
    {
        private static PropertyInfo _pEntitiesProvided;

        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeTechnology != null && GameBridge.TypeZXEntity != null
                ? AccessTools.DeclaredMethod(GameBridge.TypeTechnology, ObfuscatedSymbols.Method_ZXCommand_IsVisible, new[] { GameBridge.TypeZXEntity })
                : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance, object __0, ref bool __result)
        {
            if (!CoopSessionManager.IsMultiFactionActive || !FactionContextManager.IsInitialized || __instance == null)
                return true;

            byte owner = MultiFactionTechAndLimitHelpers.ResolveActivePlayer(__0);
            FactionContextManager.PushContext(owner);
            try
            {
                if (!MultiFactionTechAndLimitHelpers.CallZXCommandBaseIsVisible(__instance, __0))
                {
                    __result = false;
                    return false;
                }

                if (_pEntitiesProvided == null)
                    _pEntitiesProvided = GameBridge.TypeTechnology?.GetProperty("EntitiesProvided", BindingFlags.Public | BindingFlags.Instance);
                var provided = _pEntitiesProvided?.GetValue(__instance) as IList<Type>;
                if (provided == null || provided.Count == 0)
                {
                    __result = true;
                    return false;
                }

                bool allBlocked = true;
                for (int i = 0; i < provided.Count; i++)
                {
                    Type entType = provided[i];
                    if (entType == null) continue;

                    if (WonderCrowdfundManager.IsInitialized && WonderCrowdfundManager.TryClassifyEntityType(entType, out var fKind))
                    {
                        if (!WonderCrowdfundManager.IsWonderBlockedGlobally(fKind))
                        {
                            allBlocked = false;
                            break;
                        }
                        continue;
                    }

                    var tmpl = DXGame.Current?.GetEntityFromType(entType) as DXEntity;
                    object dp = tmpl != null ? GameBridge.GetEntityDefaultParamsBoxed(tmpl) : null;
                    if (dp == null)
                    {
                        allBlocked = false;
                        break;
                    }
                    GameBridge.ReadEntityBuildLimits(dp, out int maxInstances, out _, out _);
                    if (maxInstances <= 0 || MultiFactionTechAndLimitHelpers.CountOwnedEntitiesOfType(entType, owner) < maxInstances)
                    {
                        allBlocked = false;
                        break;
                    }
                }

                __result = !allBlocked;
                return false;
            }
            finally
            {
                FactionContextManager.PopContext();
            }
        }
    }

    /// <summary>
    /// Scopes Research Completed HUD alerts & audio (#=z5Ns_eH8ENLF7HFU5mg==.#=zalinkamoakzVjdmD2zQ3iqw=)
    /// strictly to the researching workshop's owner in Multi-Faction mode (using that player's CC cell),
    /// and schedules an immediate command-panel refresh when local research completes.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_SystemBuilder_NotifyResearchComplete_MultiFaction
    {
        public struct ResearchNotifyScopeState
        {
            public bool RestoredCell;
            public Point? PrevCcCell;
            public bool EnteredVfx;
        }

        public static MethodBase TargetMethod()
        {
            Type tBuilderSys = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXSystemBuilder);
            if (tBuilderSys == null || GameBridge.TypeZXEntity == null || GameBridge.TypeZXCommand == null)
                return null;
            return AccessTools.Method(
                tBuilderSys,
                ObfuscatedSymbols.Method_SystemBuilder_NotifyResearchComplete,
                new[] { GameBridge.TypeZXEntity, GameBridge.TypeZXCommand });
        }

        [HarmonyPrefix]
        public static bool Prefix(object __0, out ResearchNotifyScopeState __state)
        {
            __state = default;
            if (!CoopSessionManager.IsMultiFactionActive || !FactionOwnershipTracker.IsInitialized)
            {
                CommandExecutor.RequestCommandPanelRefresh();
                return true;
            }

            byte owner = __0 is DXEntity workshop ? FactionOwnershipTracker.ResolveOrAssignOwner(workshop) : (byte)0;
            if (owner != 0 && owner != CommandInterceptor.LocalPlayerId)
            {
                return false;
            }

            CommandExecutor.RequestCommandPanelRefresh();
            LockstepClock.EnterVisualVfxContext();
            __state.EnteredVfx = true;
            if (owner != 0)
            {
                DXEntity ownerCc = FactionOwnershipTracker.GetPrimaryCommandCenterForPlayer(owner);
                if (ownerCc != null && GameBridge.SetLevelStateCurrentCommandCenterCell(ownerCc.Cell, out Point? prev))
                {
                    __state.RestoredCell = true;
                    __state.PrevCcCell = prev;
                }
            }
            return true;
        }

        [HarmonyFinalizer]
        public static void Finalizer(ResearchNotifyScopeState __state)
        {
            if (__state.RestoredCell)
                GameBridge.SetLevelStateCurrentCommandCenterCell(__state.PrevCcCell, out _);
            if (__state.EnteredVfx)
                LockstepClock.ExitVisualVfxContext();
        }
    }

    /// <summary>
    /// Ensures Building.OnSceneRemoved decrements OnlyOneExecutedCommandsFinished on the owning
    /// player's ledger when a tech-researching building (WoodWorkshop/StoneWorkshop/Foundry) is destroyed/sold.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_Building_OnSceneRemoved_Context
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeBuilding != null
                ? AccessTools.DeclaredMethod(GameBridge.TypeBuilding, "OnSceneRemoved", Type.EmptyTypes)
                : null;
        }

        [HarmonyPrefix]
        public static void Prefix(object __instance, out bool __state)
        {
            __state = false;
            if (LockstepClock.LoadingLevel || GameBridge.IsLoadingSaveLevel())
                return;
            if (!CoopSessionManager.IsMultiFactionActive || !FactionContextManager.IsInitialized || FactionContextManager.InRecalculateAll || !(__instance is DXEntity ent))
                return;
            if (!GameBridge.IsPlayerEntity(ent))
                return;

            byte owner = FactionOwnershipTracker.ResolveOwnerAllowingDisposed(ent);
            if (owner != 0)
            {
                FactionContextManager.PushContext(owner);
                __state = true;
            }
        }

        [HarmonyFinalizer]
        public static void Finalizer(object __instance, bool __state)
        {
            if (__state) FactionContextManager.PopContext();
            if (CoopSessionManager.IsMultiFactionActive
                && FactionContextManager.IsInitialized
                && !LockstepClock.LoadingLevel
                && !GameBridge.IsLoadingSaveLevel()
                && __instance is DXEntity ent
                && GameBridge.IsPlayerEntity(ent))
            {
                FactionContextManager.RecalculateAllFactions();
                CommandExecutor.RequestCommandPanelRefresh();
            }
        }
    }

    [HarmonyPatch]
    public static class Patch_TechTelescope_IsVisible
    {
        public static MethodBase TargetMethod()
        {
            Type tTechTelescope = GameBridge.TypeTechGreatTelescope;
            if (tTechTelescope == null || GameBridge.TypeZXEntity == null) return null;
            return AccessTools.Method(tTechTelescope, ObfuscatedSymbols.Method_ZXCommand_IsVisible, new[] { GameBridge.TypeZXEntity });
        }

        [HarmonyPrefix]
        public static bool Prefix(ref bool __result)
        {
            if (!CoopSessionManager.IsMultiFactionActive || !WonderCrowdfundManager.IsInitialized)
                return true;

            __result = !WonderCrowdfundManager.IsWonderBlockedGlobally(FunctionalWonderType.Telescope);
            return false;
        }
    }

    /// <summary>
    /// Consumes Functional Wonder Build vouchers when placement succeeds in Build.#=zBTwSMLo=.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_Build_ConsumeWonderVoucher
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

        [HarmonyPostfix]
        public static void Postfix(DXEntity __result, object __0, Type __2)
        {
            if (!CoopSessionManager.IsMultiFactionActive || !WonderCrowdfundManager.IsInitialized)
                return;
            if (!WonderCrowdfundManager.TryClassifyEntityType(__2, out var fKind))
                return;

            byte placerPid = CommandExecutor.ActiveCommandPlayerId;
            if (placerPid == 0) placerPid = FactionOwnershipTracker.GetOwner(__0 as DXEntity);
            if (placerPid == 0) placerPid = FactionOwnershipTracker.LocalPlayerId;

            if (fKind == FunctionalWonderType.Telescope && __0 is DXEntity cc && GameBridge.GetCommandCenterTelescopeEnabled(cc))
            {
                if (!WonderCrowdfundManager.ConsumeBuildVoucher(FunctionalWonderType.Telescope, placerPid, cc.ID))
                    WonderCrowdfundManager.MarkBonusConstructionStarted(FunctionalWonderType.Telescope, placerPid, cc.ID);
            }
            else if (__result != null)
            {
                if (!WonderCrowdfundManager.ConsumeBuildVoucher(fKind, placerPid, __result.ID) && GameBridge.IsPlayerEntity(__result))
                    WonderCrowdfundManager.MarkBonusConstructionStarted(fKind, placerPid, __result.ID);
            }
        }
    }

    /// <summary>
    /// Detects Functional Wonder completion when Building / CommandCenter / Structure UpdateEnabled transitions out of IsBeingBuilt.
    /// (Building and CommandCenter override UpdateEnabled without always calling Structure.UpdateEnabled.)
    /// </summary>
    [HarmonyPatch]
    public static class Patch_Structure_WonderCompletion
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            var seen = new HashSet<MethodBase>();
            Type[] types = { GameBridge.TypeBuilding, GameBridge.TypeCommandCenter, GameBridge.TypeStructure };
            foreach (Type t in types)
            {
                if (t == null) continue;
                var m = AccessTools.DeclaredMethod(t, ObfuscatedSymbols.Method_Structure_UpdateEnabled, Type.EmptyTypes)
                     ?? AccessTools.Method(t, ObfuscatedSymbols.Method_Structure_UpdateEnabled, Type.EmptyTypes);
                if (m != null && seen.Add(m))
                    yield return m;
            }
        }

        [HarmonyPostfix]
        public static void Postfix(object __instance)
        {
            if (LockstepClock.LoadingLevel || !(__instance is DXEntity ent))
                return;

            GameBridge.MarkEnhancersDirty(ent);

            Type entType = ent.GetType();
            if (!CoopSessionManager.IsMultiFactionActive)
            {
                if (entType == GameBridge.TypeCommandCenter
                    && LockstepClock.IsDeterministicModeActive
                    && !GameBridge.GetLevelStateShowFullMap()
                    && !GameBridge.IsBuildingBeingBuilt(ent)
                    && GameBridge.GetCommandCenterTelescopeEnabled(ent)
                    && !GameBridge.IsLoadingSaveLevel())
                {
                    object cBuildable = GameBridge.TypeCBuildable != null ? GameBridge.FindComponent(ent, GameBridge.TypeCBuildable) : null;
                    bool finished = cBuildable == null || GameBridge.GetBuildableFactor(cBuildable) >= 0.999f;
                    if (finished)
                    {
                        GameBridge.SetLevelStateShowFullMap(true);
                        GameBridge.SetFogEnabled(false);
                        GameBridge.SetShadowEnabled(false);
                        ModLogger.Info($"[WonderSync] Archon Silent Beholder completed deterministically at Tick={DXGame.Current?.IAIterationInt ?? 0} -> ShowFullMap=true.");
                    }
                }
                else if (entType == GameBridge.TypeTheAcademy
                    && !GameBridge.IsBuildingBeingBuilt(ent)
                    && !GameBridge.IsLoadingSaveLevel()
                    && GameBridge.IsPlayerEntity(ent))
                {
                    CoopTechManager.MarkAcademyCompletedPermanently(notifyBanner: true);
                }
                else if (entType == GameBridge.TypeTheSpire
                    && !GameBridge.IsBuildingBeingBuilt(ent)
                    && !GameBridge.IsLoadingSaveLevel()
                    && GameBridge.IsPlayerEntity(ent))
                {
                    CoopTechManager.MarkSpireCompletedPermanently(notifyBanner: true);
                }
                return;
            }

            if (!WonderCrowdfundManager.IsInitialized)
                return;

            if (entType == GameBridge.TypeCommandCenter)
            {
                var st = WonderCrowdfundManager.GetState(FunctionalWonderType.Telescope);
                if (st != null && st.Phase == WonderPhase.Building
                    && !GameBridge.IsBuildingBeingBuilt(ent)
                    && GameBridge.GetCommandCenterTelescopeEnabled(ent)
                    && !GameBridge.IsLoadingSaveLevel())
                {
                    object cBuildable = GameBridge.TypeCBuildable != null ? GameBridge.FindComponent(ent, GameBridge.TypeCBuildable) : null;
                    bool finished = cBuildable == null || GameBridge.GetBuildableFactor(cBuildable) >= 0.999f;
                    if (finished)
                        WonderCrowdfundManager.HandleConstructionCompleted(FunctionalWonderType.Telescope, ent);
                }
            }
            else if (WonderCrowdfundManager.TryClassifyEntityType(entType, out var fKind))
            {
                var st = WonderCrowdfundManager.GetState(fKind);
                if (!GameBridge.IsBuildingBeingBuilt(ent) && !GameBridge.IsLoadingSaveLevel())
                {
                    if (st != null && st.Phase != WonderPhase.Completed && GameBridge.IsPlayerEntity(ent))
                        WonderCrowdfundManager.HandleConstructionCompleted(fKind, ent);
                    if (fKind == FunctionalWonderType.Academy && GameBridge.IsPlayerEntity(ent))
                        CoopTechManager.MarkAcademyCompletedPermanently(notifyBanner: true);
                    else if (fKind == FunctionalWonderType.Spire && GameBridge.IsPlayerEntity(ent))
                        CoopTechManager.MarkSpireCompletedPermanently(notifyBanner: true);
                }
            }
        }
    }

    /// <summary>
    /// Isolates ZXSystemBuilder.#=zIwycfxEZxdY3 (unit/building completion HUD & audio notifications,
    /// including the throwaway `new TheGreatTelescope()` dummy entity allocated when Silent Beholder
    /// completes on CommandCenter) inside VisualVfxContext so UI allocations never shift _syncedEntityIdCounter,
    /// and suppresses ordinary teammate building/unit completion toasts when MuteAllyAlerts is enabled.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_SystemBuilder_NotifyEntityComplete_VfxIsolation
    {
        public static MethodBase TargetMethod()
        {
            Type tBuilderSys = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXSystemBuilder);
            if (tBuilderSys == null || GameBridge.TypeZXEntity == null)
                return null;
            return AccessTools.Method(
                tBuilderSys,
                ObfuscatedSymbols.Method_SystemBuilder_NotifyEntityComplete,
                new[] { GameBridge.TypeZXEntity });
        }

        [HarmonyPrefix]
        public static bool Prefix(object __0, ref bool __result, out bool __state)
        {
            if (__0 is DXEntity ent
                && !GameBridge.IsCommandCenter(ent)
                && !WonderCrowdfundManager.TryClassifyEntityType(ent.GetType(), out _)
                && LocalPreferencesStore.ShouldMuteAllyEntity(ent, keepCommandCenter: true))
            {
                LocalPreferencesStore.RecordSuppressedCompletionAlert();
                __state = false;
                __result = false;
                return false;
            }

            LockstepClock.EnterVisualVfxContext();
            __state = true;
            return true;
        }

        [HarmonyFinalizer]
        public static void Finalizer(bool __state)
        {
            if (__state)
                LockstepClock.ExitVisualVfxContext();
        }
    }

    /// <summary>
    /// Isolates Multi-Faction under-attack alerts (UnitsAttacked / ColonyAttacked / WallsAttacked)
    /// and ordinary building infection alerts (BuildingsInfected, preserving CommandCenter infection
    /// warnings for the whole team) when local MuteAllyAlerts is enabled, while wrapping allowed
    /// executions in VisualVfxContext so local alert allocations never touch synced GUID/RNG streams.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_SystemBuilder_IsolateAllyAttackAndInfectionAlerts
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            Type tBuilderSys = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXSystemBuilder);
            if (tBuilderSys == null || GameBridge.TypeZXEntity == null)
                yield break;

            var mAttacked = AccessTools.Method(
                tBuilderSys,
                ObfuscatedSymbols.Method_SystemBuilder_NotifyEntityAttacked,
                new[] { GameBridge.TypeZXEntity });
            if (mAttacked != null) yield return mAttacked;

            var mInfected = AccessTools.Method(
                tBuilderSys,
                ObfuscatedSymbols.Method_SystemBuilder_NotifyBuildingInfected,
                new[] { GameBridge.TypeZXEntity });
            if (mInfected != null) yield return mInfected;
        }

        [HarmonyPrefix]
        public static bool Prefix(MethodBase __originalMethod, object __0, ref bool __result, out bool __state)
        {
            if (__0 is DXEntity ent)
            {
                bool isInfection = string.Equals(
                    __originalMethod?.Name,
                    ObfuscatedSymbols.Method_SystemBuilder_NotifyBuildingInfected,
                    StringComparison.Ordinal);

                if (LocalPreferencesStore.ShouldMuteAllyEntity(ent, keepCommandCenter: isInfection))
                {
                    if (isInfection)
                        LocalPreferencesStore.RecordSuppressedInfectedAlert();
                    else
                        LocalPreferencesStore.RecordSuppressedAttackAlert();

                    __state = false;
                    __result = false;
                    return false;
                }
            }

            LockstepClock.EnterVisualVfxContext();
            __state = true;
            return true;
        }

        [HarmonyFinalizer]
        public static void Finalizer(bool __state)
        {
            if (__state)
                LockstepClock.ExitVisualVfxContext();
        }
    }

    /// <summary>
    /// Suppresses the 2-second Color.Red minimap pixel blink on attacked teammate structures/units
    /// (replacing Color.Red with the ally's steady faction color) when MuteAllyAlerts is enabled.
    /// Fast-exits in a single int comparison for 99.99% of minimap pixel paints.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_MapLayers_SuppressAllyMinimapAttackBlinkRect
    {
        private const int RedArgb = -65536; // Color.Red.ToArgb() == 0xFFFF0000

        public static MethodBase TargetMethod()
        {
            Type tLayers = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXSystemMapLayers);
            return tLayers != null
                ? AccessTools.Method(
                    tLayers,
                    ObfuscatedSymbols.Method_MapLayers_PaintEntityMinimap,
                    new[] { typeof(Rectangle), typeof(Color) })
                : null;
        }

        [HarmonyPrefix]
        public static void Prefix(Rectangle __0, ref Color __1)
        {
            if (__1.ToArgb() != RedArgb
                || !CoopSessionManager.IsMultiFactionActive
                || !FactionOwnershipTracker.IsInitialized
                || !LocalPreferencesStore.MuteAllyAlerts)
            {
                return;
            }

            int cx = __0.X + (__0.Width >> 1);
            int cy = __0.Y + (__0.Height >> 1);
            if (GameBridge.TryResolveAllySteadyMinimapColor(cx, cy, __0, CommandInterceptor.LocalPlayerId, out Color steady))
            {
                __1 = steady;
                LocalPreferencesStore.RecordSuppressedMinimapBlink();
            }
        }
    }

    [HarmonyPatch]
    public static class Patch_MapLayers_SuppressAllyMinimapAttackBlinkPoint
    {
        private const int RedArgb = -65536;

        public static MethodBase TargetMethod()
        {
            Type tLayers = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXSystemMapLayers);
            return tLayers != null
                ? AccessTools.Method(
                    tLayers,
                    ObfuscatedSymbols.Method_MapLayers_PaintEntityMinimap,
                    new[] { typeof(Point), typeof(Color) })
                : null;
        }

        [HarmonyPrefix]
        public static void Prefix(Point __0, ref Color __1)
        {
            if (__1.ToArgb() != RedArgb
                || !CoopSessionManager.IsMultiFactionActive
                || !FactionOwnershipTracker.IsInitialized
                || !LocalPreferencesStore.MuteAllyAlerts)
            {
                return;
            }

            if (GameBridge.TryResolveAllySteadyMinimapColor(__0.X, __0.Y, null, CommandInterceptor.LocalPlayerId, out Color steady))
            {
                __1 = steady;
                LocalPreferencesStore.RecordSuppressedMinimapBlink();
            }
        }
    }

    /// <summary>
    /// Prevents blocking single-player "WONDER COMPLETED" fullscreen modals from pausing or stealing
    /// input on co-op peers in both Multi-Faction and Archon multiplayer sessions.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_LevelSystem_SuppressWonderModal
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeZXSystemGameLevel != null && GameBridge.TypeZXEntity != null
                ? AccessTools.Method(GameBridge.TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_ShowWonderCompleted, new[] { GameBridge.TypeZXEntity })
                : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(object __0)
        {
            if (CoopSessionManager.IsMultiFactionActive && WonderCrowdfundManager.IsInitialized)
            {
                if (__0 is DXEntity ent && WonderCrowdfundManager.TryClassifyEntityType(ent.GetType(), out var fKind))
                {
                    var st = WonderCrowdfundManager.GetState(fKind);
                    if (st != null && st.Phase == WonderPhase.Building)
                        WonderCrowdfundManager.HandleConstructionCompleted(fKind, ent);
                    string label = WonderCrowdfundManager.GetDisplayName(fKind);
                    string extra = fKind == FunctionalWonderType.Spire
                        ? Loc.F("wonder.extra_spire", WonderCrowdfundManager.GetScaledSpireEnergy(800))
                        : (fKind == FunctionalWonderType.Academy ? Loc.T("wonder.extra_academy") : Loc.T("wonder.extra_telescope"));
                    GameBridge.ShowTopBanner(Loc.F("wonder.done_banner", label, extra), Color.LimeGreen, 4500);
                    return false;
                }
                return true;
            }

            if (CoopSessionManager.IsSessionActive && __0 is DXEntity wonderEnt)
            {
                if (WonderCrowdfundManager.TryClassifyEntityType(wonderEnt.GetType(), out var aKind))
                {
                    if (aKind == FunctionalWonderType.Telescope)
                    {
                        GameBridge.SetLevelStateShowFullMap(true);
                        GameBridge.SetFogEnabled(false);
                        GameBridge.SetShadowEnabled(false);
                    }
                    string label = WonderCrowdfundManager.GetDisplayName(aKind);
                    GameBridge.ShowTopBanner(Loc.F("wonder.done_banner", label, string.Empty), Color.LimeGreen, 4000);
                }
                else
                {
                    GameBridge.ShowTopBanner(Loc.F("wonder.done_banner", wonderEnt.GetType().Name, string.Empty), Color.LimeGreen, 4000);
                }
                return false;
            }
            return true;
        }
    }

    /// <summary>
    /// Detects Functional Wonder death/destruction in ZXLevelState.RecordEntityDead.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_LevelState_WonderDestroyed
    {
        public static MethodBase TargetMethod()
        {
            Type lsType = GameBridge.LevelStateType ?? GameBridge.GameAssembly?.GetType("ZX.ZXLevelState");
            return lsType != null
                ? AccessTools.Method(lsType, ObfuscatedSymbols.Method_LevelState_RecordEntityDead, new[] { typeof(DXEntity) })
                : null;
        }

        [HarmonyPrefix]
        public static void Prefix(object __0)
        {
            FactionSpawnContext.ActiveDyingLifeEntity = null;
            if (__0 is DXEntity deadEnt)
            {
                CoopTechManager.NotifyEntityDeadOrDisposed(deadEnt.ID);
                if (CoopSessionManager.IsMultiFactionActive
                    && WonderCrowdfundManager.IsInitialized
                    && WonderCrowdfundManager.TryClassifyEntityType(deadEnt.GetType(), out var fKind))
                {
                    WonderCrowdfundManager.HandleWonderDestroyed(fKind, deadEnt.ID, recalculateFactions: false);
                }
            }
        }
    }

    // ========================================================================
    // 3. Mayor Sync Extensions: Inject Custom 0% Transfer Fee Mayor & Banner
    // ========================================================================

    [HarmonyPatch]
    public static class Patch_ZXMayor_RegisterCustomMultiFactionMayors
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeZXMayor != null
                ? AccessTools.Method(GameBridge.TypeZXMayor, ObfuscatedSymbols.Method_ZXMayor_LoadAll, Type.EmptyTypes)
                : null;
        }

        [HarmonyPostfix]
        public static void Postfix()
        {
            GameBridge.ApplyZeroFeeMayorToRegistry();
        }
    }

    [HarmonyPatch]
    public static class Patch_ZXMayor_Apply_MultiFactionBanner
    {
        public static MethodBase TargetMethod()
        {
            Type lsType = GameBridge.LevelStateType ?? GameBridge.GameAssembly?.GetType("ZX.ZXLevelState");
            return GameBridge.TypeZXMayor != null && lsType != null
                ? AccessTools.Method(GameBridge.TypeZXMayor, ObfuscatedSymbols.Method_ZXMayor_Apply, new[] { lsType })
                : null;
        }

        [HarmonyPostfix]
        public static void Postfix(object __instance)
        {
            if (!CoopSessionManager.IsMultiFactionActive || __instance == null)
                return;

            string mayorId = GameBridge.GetMayorId(__instance);
            if (mayorId == FactionContextManager.CoopMayorZeroFeeId && FactionContextManager.IsInitialized)
            {
                FactionContextManager.ZeroTransferFeeActive = true;
                ModLogger.Info("[MultiFaction] Custom Mayor applied: Team Resource Transfer Fee permanently reduced from 20% to 0%!");
            }

            FactionMayorBannerTracker.LastAppliedMayorName = GameBridge.GetMayorName(__instance) ?? mayorId;
            FactionMayorBannerTracker.LastAppliedPlayerId = CommandExecutor.ActiveCommandPlayerId;
        }
    }

    [HarmonyPatch]
    public static class Patch_ZXMayor_Name_Custom
    {
        public static MethodBase TargetMethod() =>
            GameBridge.TypeZXMayor != null ? AccessTools.PropertyGetter(GameBridge.TypeZXMayor, "Name") : null;

        [HarmonyPostfix]
        public static void Postfix(object __instance, ref string __result)
        {
            if (__instance != null && GameBridge.GetMayorId(__instance) == FactionContextManager.CoopMayorZeroFeeId)
                __result = GameBridge.GetZeroFeeMayorName();
        }
    }

    [HarmonyPatch]
    public static class Patch_ZXMayor_Quote_Custom
    {
        public static MethodBase TargetMethod() =>
            GameBridge.TypeZXMayor != null ? AccessTools.PropertyGetter(GameBridge.TypeZXMayor, "Quote") : null;

        [HarmonyPostfix]
        public static void Postfix(object __instance, ref string __result)
        {
            if (__instance != null && GameBridge.GetMayorId(__instance) == FactionContextManager.CoopMayorZeroFeeId)
                __result = GameBridge.GetZeroFeeMayorQuote();
        }
    }

    [HarmonyPatch]
    public static class Patch_ZXMayor_Features_Custom
    {
        public static MethodBase TargetMethod() =>
            GameBridge.TypeZXMayor != null ? AccessTools.PropertyGetter(GameBridge.TypeZXMayor, "Features") : null;

        [HarmonyPostfix]
        public static void Postfix(object __instance, ref string __result)
        {
            if (__instance != null && GameBridge.GetMayorId(__instance) == FactionContextManager.CoopMayorZeroFeeId)
                __result = GameBridge.GetZeroFeeMayorFeatures();
        }
    }

    // ========================================================================
    // 4. Faction Minimap & Selection/Ring Color Override (ZXEntity.MinimapColor)
    // ========================================================================

    [HarmonyPatch]
    public static class Patch_ZXEntity_MinimapColor_MultiFaction
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.FindMinimapColorGetter(GameBridge.TypeZXEntity);
        }

        [HarmonyPostfix]
        public static void Postfix(DXEntity __instance, ref Color? __result)
        {
            if (!__result.HasValue || !CoopSessionManager.IsMultiFactionActive || !FactionOwnershipTracker.IsInitialized || __instance == null)
                return;
            if (GameBridge.IsZombieType(__instance.GetType()) || !GameBridge.IsPlayerEntity(__instance))
                return;

            byte owner = FactionOwnershipTracker.GetOwner(__instance.ID);
            if (owner >= 1 && owner <= 3)
                __result = FactionOwnershipTracker.GetPlayerColor(owner);
        }
    }

    /// <summary>
    /// Ensures every vanilla manual/autosave/save-and-exit flow (ZXGame.SaveGameFlow) persists the latest
    /// Multi-Faction ownership map, ledgers, Wonder state, and map metadata into ZXLevelState.ScriptVariables
    /// right before ZipSerializer writes the .zxsav archive.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_ZXGame_SaveGameFlow_MultiFaction
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeZXGame != null
                ? AccessTools.Method(
                    GameBridge.TypeZXGame,
                    ObfuscatedSymbols.Method_ZXGame_SaveGameFlow,
                    new[] { typeof(string), typeof(Action), typeof(bool), typeof(bool) })
                : null;
        }

        [HarmonyPrefix]
        public static void Prefix(bool __2)
        {
            // confirmModal == false means actual save execution is running now.
            if (__2) return;
            if (GameBridge.CurrentLevelState != null)
            {
                if (CoopSessionManager.IsMultiFactionActive || FactionOwnershipTracker.IsInitialized)
                    FactionOwnershipTracker.SaveToLevelScriptVariables();
                else if (FactionOwnershipTracker.IsModCreatedLevel)
                    FactionOwnershipTracker.SaveOriginMetaToLevelScriptVariables();
            }
        }
    }

    /// <summary>
    /// Guarantees every serialization of ZXLevelState (manual save, Save&Exit, autosave, backup save,
    /// and snapshot export) writes the latest Multi-Faction ownership, slot-player bindings, ledgers,
    /// and Wonder state into ZXLevelState.ScriptVariables right before serialization.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_ZXLevelState_SaveTimeState_MultiFaction
    {
        public static MethodBase TargetMethod()
        {
            Type t = GameBridge.LevelStateType ?? GameBridge.GameAssembly?.GetType("ZX.ZXLevelState");
            return t != null
                ? AccessTools.Method(t, ObfuscatedSymbols.Method_ZXLevelState_SaveTimeState, Type.EmptyTypes)
                : null;
        }

        [HarmonyPrefix]
        public static void Prefix(object __instance)
        {
            if (__instance == null || !ReferenceEquals(__instance, GameBridge.CurrentLevelState))
                return;
            if (CoopSessionManager.IsMultiFactionActive || FactionOwnershipTracker.IsInitialized)
            {
                FactionOwnershipTracker.SaveToLevelScriptVariables();
            }
            else if (FactionOwnershipTracker.IsModCreatedLevel)
            {
                FactionOwnershipTracker.SaveOriginMetaToLevelScriptVariables();
            }
            if (LockstepClock.IsDeterministicModeActive)
            {
                LockstepClock.SaveDeterministicStateToLevelScriptVariables();
            }
        }
    }

    // ========================================================================
    // 5. Multi-Faction Deterministic CurrentCommandCenter Scoping
    //    (Resource overflow PickableItem spawns & Building placement path check)
    // ========================================================================

    public static class MultiFactionCurrentCcScopeHelper
    {
        public struct SwapState
        {
            public bool Swapped;
            public DXEntity PrevCc;
        }

        public static void EnterForOwner(byte ownerPid, out SwapState state)
        {
            state = default;
            if (!CoopSessionManager.IsMultiFactionActive || !FactionOwnershipTracker.IsInitialized)
                return;
            if (ownerPid < 1 || ownerPid > 3)
                return;

            DXEntity targetCc = FactionOwnershipTracker.GetPrimaryCommandCenterForPlayer(ownerPid)
                ?? FactionOwnershipTracker.GetPrimaryCommandCenterForPlayer(1);
            if (targetCc == null)
                return;

            DXEntity prevCc = GameBridge.GetLevelSysCurrentCommandCenter();
            if (ReferenceEquals(prevCc, targetCc))
                return;

            GameBridge.SetLevelSysCurrentCommandCenter(targetCc);
            state = new SwapState { Swapped = true, PrevCc = prevCc };
        }

        internal static void Exit(in SwapState state)
        {
            if (state.Swapped)
                GameBridge.SetLevelSysCurrentCommandCenter(state.PrevCc);
        }
    }

    /// <summary>
    /// Ensures resource storage overflow PickableItem drops (ZXLevelState.#=z1IJD3jdQHb0_U6q0SvO_li0=)
    /// spawn around the overflowing faction's CommandCenter on ALL peers instead of each peer's local
    /// CurrentCommandCenter (which diverged pickable positions and DXGuid counts between Host and Client).
    /// </summary>
    [HarmonyPatch]
    public static class Patch_LevelState_SpawnOverflowPickable_MultiFaction
    {
        public static MethodBase TargetMethod()
        {
            if (GameBridge.LevelStateType == null) return null;
            return AccessTools.Method(GameBridge.LevelStateType, ObfuscatedSymbols.Method_LevelState_SpawnOverflowPickable);
        }

        [HarmonyPrefix]
        public static void Prefix(out MultiFactionCurrentCcScopeHelper.SwapState __state)
        {
            __state = default;
            if (!CoopSessionManager.IsMultiFactionActive || !FactionContextManager.IsInitialized)
                return;
            byte owner = CommandExecutor.ActiveCommandPlayerId > 0
                ? CommandExecutor.ActiveCommandPlayerId
                : FactionContextManager.CurrentActiveOwner;
            MultiFactionCurrentCcScopeHelper.EnterForOwner(owner, out __state);
        }

        [HarmonyFinalizer]
        public static void Finalizer(MultiFactionCurrentCcScopeHelper.SwapState __state)
        {
            MultiFactionCurrentCcScopeHelper.Exit(in __state);
        }
    }

    /// <summary>
    /// Ensures ZXEntity.#=zHioNf2xvLKIpURojtg== (building placement reachability check to CurrentCommandCenter)
    /// validates pathability to the acting player's own CommandCenter during command replay / faction context
    /// rather than each peer's local CurrentCommandCenter.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_ZXEntity_CanPlaceAtCenter_MultiFaction
    {
        public static MethodBase TargetMethod()
        {
            if (GameBridge.TypeZXEntity == null) return null;
            return AccessTools.Method(GameBridge.TypeZXEntity, ObfuscatedSymbols.Method_ZXEntity_CanPlaceAtCenter, new[] { typeof(int), typeof(int) });
        }

        private static byte ResolvePlacingOwner()
        {
            if (CommandExecutor.ActiveCommandPlayerId > 0)
                return CommandExecutor.ActiveCommandPlayerId;
            if (FactionContextManager.ContextDepth > 0)
                return FactionContextManager.CurrentActiveOwner;
            return FactionOwnershipTracker.LocalPlayerId;
        }

        [HarmonyPrefix]
        public static void Prefix(out MultiFactionCurrentCcScopeHelper.SwapState __state)
        {
            __state = default;
            if (!CoopSessionManager.IsMultiFactionActive || !FactionContextManager.IsInitialized)
                return;
            byte owner = ResolvePlacingOwner();
            if (owner > 0)
                MultiFactionCurrentCcScopeHelper.EnterForOwner(owner, out __state);
        }

        [HarmonyPostfix]
        public static void Postfix(DXEntity __instance, ref bool __result)
        {
            if (!__result || __instance == null || !CoopSessionManager.IsMultiFactionActive || !FactionOwnershipTracker.IsInitialized)
                return;
            byte owner = ResolvePlacingOwner();
            if (owner == 0) return;

            Rectangle area = __instance.CellArea;
            if (area.Width <= 0 || area.Height <= 0) return;

            foreach (var trapEnt in DXWorldGrid.EntitiesAtCellArea(area, 2048u))
            {
                if (trapEnt == null || trapEnt.Disposed) continue;
                byte trapOwner = FactionOwnershipTracker.ResolveOrAssignOwner(trapEnt);
                if (trapOwner != 0 && trapOwner != owner)
                {
                    __result = false;
                    break;
                }
            }
        }

        [HarmonyFinalizer]
        public static void Finalizer(MultiFactionCurrentCcScopeHelper.SwapState __state)
        {
            MultiFactionCurrentCcScopeHelper.Exit(in __state);
        }
    }

    /// <summary>
    /// Ensures Train.CanExecute (#=zKc8Kpc_EaFhf) pushes the training building owner's context BEFORE
    /// checking Oil/Iron/Stone/Wood per-tick production (#=z$HW1u2avGI2so0TLg6a61YZoudmtV6$W8A==),
    /// preventing teammates' OilProduction from unlocking or blocking oil unit training.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_Train_CanExecute_Context
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeTrain != null && GameBridge.TypeZXEntity != null
                ? AccessTools.DeclaredMethod(GameBridge.TypeTrain, ObfuscatedSymbols.Method_ZXCommand_CanExecute, new[] { GameBridge.TypeZXEntity })
                : null;
        }

        [HarmonyPrefix]
        public static void Prefix(object __0, out bool __state)
        {
            __state = false;
            if (!CoopSessionManager.IsMultiFactionActive || !FactionContextManager.IsInitialized)
                return;
            byte owner = MultiFactionTechAndLimitHelpers.ResolveActivePlayer(__0);
            if (owner != 0)
            {
                FactionContextManager.PushContext(owner);
                __state = true;
            }
        }

        [HarmonyFinalizer]
        public static void Finalizer(bool __state)
        {
            if (__state) FactionContextManager.PopContext();
        }
    }

    /// <summary>
    /// Isolates SystemForBuildings.#=zODytuS1LHM4E_N3DvA== (negative-energy building shutdown) per faction
    /// with deterministic (EnergyNeeded desc, ID asc) tie-breaking, and blocks local render-thread runs
    /// during multiplayer sessions so negative energy on Client never shuts down Host's StoneWorkshop/Foundry.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_SystemForBuildings_EnergyDisable_MultiFaction
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeSystemForBuildings != null
                ? AccessTools.Method(GameBridge.TypeSystemForBuildings, ObfuscatedSymbols.Method_SystemForBuildings_RefreshEnergyDisable, Type.EmptyTypes)
                : null;
        }

        private static bool ApplyEnergyBudgetToGroup(List<(DXEntity Bldg, int EngNeed, bool SkipBudget)> group, int freeEnergy)
        {
            if (group == null || group.Count == 0) return false;
            group.Sort((a, b) =>
            {
                int c = b.EngNeed.CompareTo(a.EngNeed);
                return c != 0 ? c : a.Bldg.ID.CompareTo(b.Bldg.ID);
            });

            bool anyChanged = false;
            int num = freeEnergy;
            for (int i = 0; i < group.Count; i++)
            {
                var item = group[i];
                bool prev = GameBridge.GetBuildingDisabledByNoEnergy(item.Bldg);
                bool next;
                if (item.SkipBudget)
                {
                    next = false;
                }
                else if (num < 0)
                {
                    next = true;
                    num += item.EngNeed;
                }
                else
                {
                    next = false;
                }

                if (prev != next)
                {
                    GameBridge.SetBuildingDisabledByNoEnergy(item.Bldg, next);
                    GameBridge.InvokeStructureUpdateEnabled(item.Bldg);
                    anyChanged = true;
                }
                else
                {
                    GameBridge.InvokeStructureUpdateEnabled(item.Bldg);
                }
            }
            return anyChanged;
        }

        private static readonly Dictionary<Type, int> _unitEnergyNeedCache = new Dictionary<Type, int>(32);
        private static int _anyHumanNeedsEnergyState; // 0 = unknown, 1 = none, 2 = yes

        private static int GetCachedUnitEnergyNeed(DXEntity unit)
        {
            Type ut = unit.GetType();
            if (_unitEnergyNeedCache.TryGetValue(ut, out int cached))
                return cached;
            object udp = GameBridge.GetEntityDefaultParamsBoxed(unit);
            int eng = 0;
            if (udp != null)
            {
                GameBridge.ReadDefaultParamsStats(udp, out _, out _, out _, out _, out _, out _, out _,
                    out _, out _, out eng, out _, out _, out _, out _, out _, out _, out _, out _, out _);
            }
            _unitEnergyNeedCache[ut] = eng;
            return eng;
        }

        private static bool AnyHumanTemplateNeedsEnergy()
        {
            int st = _anyHumanNeedsEnergyState;
            if (st != 0) return st == 2;
            Type tHuman = GameBridge.TypeHuman;
            var proj = DXProject.Current;
            if (tHuman == null || proj?.EntityTemplates == null)
                return false;
            bool any = false;
            foreach (var kv in proj.EntityTemplates)
            {
                var tplEnt = kv.Value?.Entity;
                if (tplEnt == null || !tHuman.IsInstanceOfType(tplEnt)) continue;
                if (GetCachedUnitEnergyNeed(tplEnt) > 0)
                {
                    any = true;
                    break;
                }
            }
            _anyHumanNeedsEnergyState = any ? 2 : 1;
            return any;
        }

        public static void RefreshNow()
        {
            if (!LockstepClock.IsDeterministicModeActive || LockstepClock.LoadingLevel)
                return;
            bool prevSim = LockstepClock.InDeterministicContext;
            LockstepClock.InDeterministicContext = true;
            try
            {
                Prefix();
            }
            finally
            {
                LockstepClock.InDeterministicContext = prevSim;
            }
        }

        [HarmonyPrefix]
        public static bool Prefix()
        {
            if (!LockstepClock.IsDeterministicModeActive)
                return true;
            if (LockstepClock.LoadingLevel || GameBridge.CurrentLevelState == null)
                return false;

            // Block render-thread invocations during multiplayer sessions so simulation state (Enabled)
            // only mutates deterministically on lockstep simulation ticks (_TaskLogic or sync MainThread).
            if (!LockstepClock.IsSimulationThreadActive)
            {
                if (CoopSessionManager.IsSessionActive)
                    return false;
                if (DXGame.Current != null && !DXGame.Current.Paused)
                    return false;
            }

            var game = DXGame.Current;
            if (game == null || GameBridge.TypeBuilding == null)
                return false;

            try
            {
                if (CoopSessionManager.IsMultiFactionActive && FactionContextManager.IsInitialized)
                {
                    // Compute per-faction energy supply & demand directly without mutating ZXLevelState on _TaskLogic worker thread.
                    var supplyByOwner = new int[4];
                    var neededByOwner = new int[4];
                    var byOwner = new List<(DXEntity Bldg, int EngNeed, bool SkipBudget)>[4];
                    var sharedGroup = new List<(DXEntity Bldg, int EngNeed, bool SkipBudget)>(64);
                    bool spireAliveEnabled = false;
                    Type tSpire = GameBridge.TypeTheSpire;

                    for (byte p = 1; p <= 3; p++)
                    {
                        byOwner[p] = new List<(DXEntity, int, bool)>(32);
                        var ledger = FactionContextManager.GetLedger(p);
                        if (ledger != null)
                            supplyByOwner[p] += ledger.TestExtraEnergy;
                    }

                    if (GameBridge.TypeStructure != null)
                    {
                        foreach (var st in game.EntitiesOfType(GameBridge.TypeStructure))
                        {
                            if (st == null || st.Disposed || !GameBridge.HasActiveOrQueuedOrders(st))
                                continue;
                            if (!GameBridge.IsPlayerEntity(st) || !GameBridge.IsEntityAlive(st) || GameBridge.IsBuildingInfected(st))
                                continue;
                            int fr = 0, wr = 0, er = 0, wpr = 0, spr = 0, ipr = 0, opr = 0;
                            GameBridge.AccumulateStructureActiveReservations(st, ref fr, ref wr, ref er, ref wpr, ref spr, ref ipr, ref opr);
                            if (er == 0) continue;
                            byte sOwner = FactionOwnershipTracker.ResolveOrAssignOwner(st);
                            if (sOwner < 1 || sOwner > 3) continue;
                            neededByOwner[sOwner] += er;
                        }
                    }

                    foreach (var b in game.EntitiesOfType(GameBridge.TypeBuilding))
                    {
                        if (b == null || b.Disposed || !GameBridge.IsPlayerEntity(b)) continue;
                        byte bOwner = FactionOwnershipTracker.ResolveOrAssignOwner(b);
                        if (bOwner < 1 || bOwner > 3) continue;

                        object dp = GameBridge.GetEntityDefaultParamsBoxed(b);
                        if (dp == null) continue;

                        if (tSpire != null && tSpire.IsInstanceOfType(b)
                            && GameBridge.IsEntityEnabled(b) && !GameBridge.IsBuildingBeingBuilt(b) && !GameBridge.IsBuildingInfected(b))
                        {
                            spireAliveEnabled = true;
                        }

                        bool skip = GameBridge.GetBuildingDisabledManually(b) || GameBridge.IsBuildingInfected(b);
                        GameBridge.ReadDefaultParamsStats(dp, out _, out _, out _, out _, out _, out _, out _, out _, out _, out int engNeed,
                            out _, out _, out _, out _, out _, out _, out _, out _, out _);

                        if (!skip)
                        {
                            neededByOwner[bOwner] += engNeed;
                            if (GameBridge.GetBuildingCanSupplyResources(b))
                            {
                                GameBridge.ReadBuildingTotals(b, out _, out _, out int totalEngSup, out _, out _, out _, out _, out _, out _);
                                supplyByOwner[bOwner] += totalEngSup;
                                if (tSpire != null && tSpire.IsInstanceOfType(b) && WonderCrowdfundManager.IsInitialized)
                                {
                                    int baseSpire = GameBridge.GetEntityDefaultEnergySupply(b, 800);
                                    supplyByOwner[bOwner] += WonderCrowdfundManager.ComputeSpireEnergyScaleDelta(totalEngSup, baseSpire);
                                }
                            }
                        }

                        if (GameBridge.CanBuildingDisableWithoutEnergy(dp))
                        {
                            byOwner[bOwner].Add((b, engNeed, skip));
                            if (!FactionOwnershipTracker.IsExiled(bOwner))
                                sharedGroup.Add((b, engNeed, skip));
                        }
                    }

                    // Match FactionContextManager.RecalculateAllFactions() by including unit & DefensiveMachine
                    // energy upkeep (e.g. Executor 10 energy, GreatBallista 2 energy, Wasp 1 energy).
                    // Vanilla Human units all have EnergyNeeded==0, so skip scanning hundreds of Human units in O(1).
                    Type tHuman = GameBridge.TypeHuman;
                    if (tHuman != null && AnyHumanTemplateNeedsEnergy())
                    {
                        foreach (var u in game.EntitiesOfType(tHuman))
                        {
                            if (u == null || u.Disposed || !GameBridge.IsPlayerEntity(u) || !GameBridge.IsEntityAlive(u))
                                continue;
                            int uEngNeed = GetCachedUnitEnergyNeed(u);
                            if (uEngNeed <= 0) continue;
                            byte uOwner = FactionOwnershipTracker.ResolveOrAssignOwner(u);
                            if (uOwner >= 1 && uOwner <= 3)
                                neededByOwner[uOwner] += uEngNeed;
                        }
                    }
                    Type tDefMachine = GameBridge.TypeDefensiveMachine;
                    if (tDefMachine != null)
                    {
                        foreach (var dm in game.EntitiesOfType(tDefMachine))
                        {
                            if (dm == null || dm.Disposed || !GameBridge.IsPlayerEntity(dm) || !GameBridge.IsEntityAlive(dm))
                                continue;
                            if (tHuman != null && tHuman.IsInstanceOfType(dm))
                                continue;
                            int uEngNeed = GetCachedUnitEnergyNeed(dm);
                            if (uEngNeed <= 0) continue;
                            byte uOwner = FactionOwnershipTracker.ResolveOrAssignOwner(dm);
                            if (uOwner >= 1 && uOwner <= 3)
                                neededByOwner[uOwner] += uEngNeed;
                        }
                    }

                    if (spireAliveEnabled)
                    {
                        int totalSup = 0, totalNeed = 0;
                        for (byte pid = 1; pid <= 3; pid++)
                        {
                            if (FactionContextManager.GetLedger(pid) == null || FactionOwnershipTracker.IsExiled(pid)) continue;
                            totalSup += supplyByOwner[pid];
                            totalNeed += neededByOwner[pid];
                        }
                        ApplyEnergyBudgetToGroup(sharedGroup, totalSup - totalNeed);
                    }
                    else
                    {
                        for (byte pid = 1; pid <= 3; pid++)
                        {
                            if (FactionContextManager.GetLedger(pid) == null || FactionOwnershipTracker.IsExiled(pid)) continue;
                            ApplyEnergyBudgetToGroup(byOwner[pid], supplyByOwner[pid] - neededByOwner[pid]);
                        }
                    }
                    return false;
                }

                // Single-faction / Archon deterministic tie-break by (EnergyNeeded desc, ID asc).
                // Refresh ZXLevelState first because vanilla only updates EnergySupply/EnergyNeeded
                // on render frames (OnStartFrame), not inside simulation multi-tick catchup.
                GameBridge.CallLevelStateRecalculate();
                if (!GameBridge.TryGetLevelStateEnergyFree(out int archonFreeEnergy))
                {
                    if (!GameBridge.ReadRawLevelEconomyState(out var archonEco))
                        return false;
                    archonFreeEnergy = archonEco.EnergySupply - archonEco.EnergyNeeded;
                }

                var allGroup = new List<(DXEntity Bldg, int EngNeed, bool SkipBudget)>(64);
                foreach (var b in game.EntitiesOfType(GameBridge.TypeBuilding))
                {
                    if (b == null || b.Disposed || !GameBridge.IsPlayerEntity(b)) continue;
                    object dp = GameBridge.GetEntityDefaultParamsBoxed(b);
                    if (dp == null || !GameBridge.CanBuildingDisableWithoutEnergy(dp)) continue;
                    GameBridge.ReadDefaultParamsStats(dp, out _, out _, out _, out _, out _, out _, out _, out _, out _, out int engNeed,
                        out _, out _, out _, out _, out _, out _, out _, out _, out _);
                    bool skip = GameBridge.GetBuildingDisabledManually(b) || GameBridge.IsBuildingInfected(b);
                    allGroup.Add((b, engNeed, skip));
                }
                ApplyEnergyBudgetToGroup(allGroup, archonFreeEnergy);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[EnergyDisable] Refresh failed: {ex.Message}");
            }
            return false;
        }
    }

    /// <summary>
    /// Preserves deserialized CResourceGenerator.Counter across Structure.OnSceneAdded -> UpdateEnabled ->
    /// OnEnabledChanged during save/snapshot loads so snapshot reloads neither reset production progress bars
    /// to 0% nor desync Client's generator phase relative to Host.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_CResourceGenerator_PreserveCounterOnLoad
    {
        public struct CounterRestoreState
        {
            public bool Restore;
            public double SavedCounter;
        }

        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeCResourceGenerator != null
                ? AccessTools.DeclaredMethod(GameBridge.TypeCResourceGenerator, ObfuscatedSymbols.Method_ZXComponent_OnEnabledChanged, new[] { typeof(bool) })
                : null;
        }

        [HarmonyPrefix]
        public static void Prefix(object __instance, out CounterRestoreState __state)
        {
            __state = default;
            if (__instance == null || !LockstepClock.IsDeterministicModeActive)
                return;
            if (!LockstepClock.LoadingLevel && !GameBridge.IsLoadingSaveLevel())
                return;

            double c = GameBridge.GetResourceGeneratorCounter(__instance);
            if (c > 0.0)
                __state = new CounterRestoreState { Restore = true, SavedCounter = c };
        }

        [HarmonyPostfix]
        public static void Postfix(object __instance, CounterRestoreState __state)
        {
            if (__state.Restore)
                GameBridge.SetResourceGeneratorCounter(__instance, __state.SavedCounter);
        }
    }

    /// <summary>
    /// Fixes right-side army unit portrait HUD (#=zrzf6zLNtxR3U) flickering every frame on tied counts
    /// (due to unstable IntroSort over >16 HumanArmyUnit templates) and scopes unit counts to LocalPlayerId
    /// in Multi-Faction mode. Discovers clip child IDs from DXObject_ProjectClip._ObjectsIDs without calling
    /// Eazfuscator's StackTrace-checked string decryptor.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_LevelSys_ArmyUnitPortraits_StableAndOwned
    {
        private struct PortraitEntry
        {
            public DXEntity TemplateEntity;
            public Type UnitType;
            public ulong TemplateId;
            public DXProjectImage PortraitImage;
            public int Count;
        }

        private struct CachedSlotState
        {
            public DXObject_ProjectClip SlotRef;
            public ulong TemplateId;
            public int Count;
            public bool Visible;
        }

        private static FieldInfo _fClipObjectsIds;
        private static string _imgChildId;
        private static string _txtChildId;
        private static List<PortraitEntry> _entries;
        private static DXGame _lastGame;
        private static IList _lastSlotsRef;
        private static int _lastSimTick = int.MinValue;
        private static byte _lastLocalOwner = 255;
        private static bool _lastFilterMode;
        private static double _lastWallScanMs = -1000.0;
        private static CachedSlotState[] _slotCache;

        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeZXSystemGameLevel != null
                ? AccessTools.Method(GameBridge.TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_UpdateArmyUnitPortraits, Type.EmptyTypes)
                : null;
        }

        private static bool EnsureChildIdsFromVisibleSlot(IList slots)
        {
            if (_imgChildId != null && _txtChildId != null)
                return true;
            if (slots == null || slots.Count == 0)
                return false;

            if (_fClipObjectsIds == null)
                _fClipObjectsIds = typeof(DXObject_ProjectClip).GetField("_ObjectsIDs", BindingFlags.NonPublic | BindingFlags.Instance);
            if (_fClipObjectsIds == null)
                return false;

            for (int i = 0; i < slots.Count; i++)
            {
                if (!(slots[i] is DXObject_ProjectClip clip) || !clip.Visible)
                    continue;
                if (!(_fClipObjectsIds.GetValue(clip) is Dictionary<string, DXObject> map) || map.Count < 2)
                    continue;

                string foundImg = null;
                string foundTxt = null;
                foreach (var kv in map)
                {
                    if (kv.Value == null) continue;
                    if (kv.Value.Tag != null)
                        foundImg = kv.Key;
                    else
                        foundTxt = kv.Key;
                }
                if (!string.IsNullOrEmpty(foundImg) && !string.IsNullOrEmpty(foundTxt))
                {
                    _imgChildId = foundImg;
                    _txtChildId = foundTxt;
                    return true;
                }
            }
            return false;
        }

        private static void EnsureTemplateEntries(DXGame game)
        {
            if (_lastGame != game)
            {
                _lastGame = game;
                _entries = null;
                _lastSlotsRef = null;
                _slotCache = null;
                _lastSimTick = int.MinValue;
                _lastWallScanMs = -1000.0;
            }
            if (_entries != null && _entries.Count > 0)
                return;
            if (game?.EntitiesOfTemplates == null || GameBridge.TypeHumanArmyUnit == null)
                return;

            var list = new List<PortraitEntry>(24);
            foreach (var ent in game.EntitiesOfTemplates)
            {
                if (ent == null || !GameBridge.TypeHumanArmyUnit.IsInstanceOfType(ent))
                    continue;
                ulong tid = ent.Template != null ? ent.Template.ID : (ulong)list.Count;
                list.Add(new PortraitEntry
                {
                    TemplateEntity = ent,
                    UnitType = ent.GetType(),
                    TemplateId = tid,
                    PortraitImage = GameBridge.GetEntityPortraitImage(ent),
                    Count = 0
                });
            }
            _entries = list;
        }

        private static void RenderSortedOwnedPortraits(IList slots)
        {
            var game = DXGame.Current;
            if (game == null || slots == null || _imgChildId == null || _txtChildId == null)
                return;

            EnsureTemplateEntries(game);
            if (_entries == null || _entries.Count == 0)
                return;

            bool filterByLocalOwner = CoopSessionManager.IsMultiFactionActive && FactionOwnershipTracker.IsInitialized;
            byte localOwner = CommandInterceptor.LocalPlayerId;
            int simTick = game.IAIterationInt;
            double nowMs = DXHelper_Environment.Ticks;
            bool slotsChanged = !ReferenceEquals(_lastSlotsRef, slots) || _slotCache == null || _slotCache.Length != slots.Count;

            if (!slotsChanged
                && simTick == _lastSimTick
                && localOwner == _lastLocalOwner
                && filterByLocalOwner == _lastFilterMode
                && nowMs - _lastWallScanMs < 120.0)
            {
                return;
            }

            _lastSimTick = simTick;
            _lastLocalOwner = localOwner;
            _lastFilterMode = filterByLocalOwner;
            _lastWallScanMs = nowMs;
            if (slotsChanged)
            {
                _lastSlotsRef = slots;
                _slotCache = new CachedSlotState[slots.Count];
            }

            lock (DXGame.SyncLogic)
            {
                for (int i = 0; i < _entries.Count; i++)
                {
                    var entry = _entries[i];
                    int count = 0;
                    foreach (var dXEntity in game.EntitiesOfType(entry.UnitType))
                    {
                        if (dXEntity == null || dXEntity.Disposed) continue;
                        if (!GameBridge.IsPlayerEntity(dXEntity) || !GameBridge.IsEntityAlive(dXEntity)) continue;
                        if (filterByLocalOwner && FactionOwnershipTracker.GetOwner(dXEntity.ID) != localOwner) continue;
                        count++;
                    }
                    entry.Count = count;
                    _entries[i] = entry;
                }
            }

            _entries.Sort((a, b) =>
            {
                int c = b.Count.CompareTo(a.Count);
                return c != 0 ? c : a.TemplateId.CompareTo(b.TemplateId);
            });

            int limit = Math.Min(slots.Count, _entries.Count);
            for (int i = 0; i < slots.Count; i++)
            {
                if (!(slots[i] is DXObject_ProjectClip slot))
                    continue;

                ref var cached = ref _slotCache[i];
                if (i >= limit || _entries[i].Count < 1)
                {
                    if (!ReferenceEquals(cached.SlotRef, slot) || cached.Visible || slot.Visible)
                    {
                        slot.Visible = false;
                        cached.SlotRef = slot;
                        cached.Visible = false;
                        cached.Count = 0;
                        cached.TemplateId = ulong.MaxValue;
                    }
                    continue;
                }

                var entry = _entries[i];
                bool refChanged = !ReferenceEquals(cached.SlotRef, slot) || !cached.Visible || !slot.Visible;
                bool tmplChanged = refChanged || cached.TemplateId != entry.TemplateId;
                bool countChanged = refChanged || cached.Count != entry.Count;

                if (!slot.Visible)
                    slot.Visible = true;
                if (tmplChanged)
                {
                    DXProjectImage img = entry.PortraitImage ?? GameBridge.GetEntityPortraitImage(entry.TemplateEntity);
                    slot.ChangeObjectImage(_imgChildId, img);
                    DXObject imgObj = slot.GetObjectFromID(_imgChildId, false);
                    if (imgObj != null)
                        imgObj.Tag = entry.TemplateEntity;
                }
                if (countChanged)
                {
                    slot.ChangeObjectText(_txtChildId, entry.Count.ToString());
                }

                cached.SlotRef = slot;
                cached.Visible = true;
                cached.TemplateId = entry.TemplateId;
                cached.Count = entry.Count;
            }
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance)
        {
            if (_imgChildId == null || _txtChildId == null)
                return true;

            IList slots = GameBridge.GetArmyUnitPortraitSlots(__instance);
            if (slots == null)
                return true;

            RenderSortedOwnedPortraits(slots);
            return false;
        }

        [HarmonyPostfix]
        public static void Postfix(object __instance)
        {
            if (_imgChildId != null && _txtChildId != null)
                return;

            IList slots = GameBridge.GetArmyUnitPortraitSlots(__instance);
            if (EnsureChildIdsFromVisibleSlot(slots))
                RenderSortedOwnedPortraits(slots);
        }
    }

    /// <summary>
    /// Defensive guard on CResourceGenerator's EventOnUpdateSceneObject handler (resolved from
    /// OnEntityAttached IL so it works identically on Vanilla and TABModLoader without obfuscated
    /// method names). Lazily repairs CSelectable if missing from the cached field, and safely
    /// hides the meter without throwing NullReferenceException or dividing by zero if CSelectable,
    /// OEntityMeter, GenerationIntervalMs, or DXGame.Current is unavailable (e.g., corrupted saves
    /// or reordered/detached components during DXEntity.SceneChanged).
    /// </summary>
    [HarmonyPatch]
    public static class Patch_CResourceGenerator_UpdateSceneObject_Guard
    {
        private const int MaxLoggedEntities = 32;
        private static readonly object BindSync = new object();
        private static readonly HashSet<ulong> LoggedEntityIds = new HashSet<ulong>();

        private static bool _bindAttempted;
        private static bool _bindSucceeded;
        private static Type _cachedResGenType;
        private static Type _selectableType;
        private static Func<object, DXComponent> _getSelectable;
        private static Action<object, DXComponent> _setSelectable;
        private static Func<object, DXObject> _getMeter;
        private static Func<object, int> _getIntervalMs;
        private static Func<DXEntity, List<DXComponent>> _getEntityComponents;

        public static MethodBase TargetMethod()
        {
            Type tResGen = GameBridge.TypeCResourceGenerator ?? GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CResourceGenerator);
            if (tResGen == null)
                return null;

            MethodInfo onAttach = AccessTools.DeclaredMethod(tResGen, "OnEntityAttached", Type.EmptyTypes);
            if (onAttach == null)
                return null;

            var instructions = PatchProcessor.GetOriginalInstructions(onAttach);
            for (int i = 0; i < instructions.Count; i++)
            {
                var ins = instructions[i];
                if ((ins.opcode == OpCodes.Callvirt || ins.opcode == OpCodes.Call) &&
                    ins.operand is MethodInfo callTarget &&
                    string.Equals(callTarget.Name, "add_EventOnUpdateSceneObject", StringComparison.Ordinal))
                {
                    for (int k = i - 1; k >= 0; k--)
                    {
                        if (instructions[k].opcode == OpCodes.Ldftn &&
                            instructions[k].operand is MethodInfo handler &&
                            handler.DeclaringType == tResGen &&
                            handler.GetParameters().Length == 0 &&
                            handler.ReturnType == typeof(void))
                        {
                            return handler;
                        }
                    }
                }
            }

            return null;
        }

        internal static bool EnsureBound(Type tResGen)
        {
            if (_bindAttempted && ReferenceEquals(_cachedResGenType, tResGen))
                return _bindSucceeded;

            lock (BindSync)
            {
                if (_bindAttempted && ReferenceEquals(_cachedResGenType, tResGen))
                    return _bindSucceeded;

                _cachedResGenType = tResGen;
                _bindAttempted = true;
                _bindSucceeded = false;

                if (tResGen == null)
                    return false;

                FieldInfo fSelectable = null;
                FieldInfo fMeter = null;
                foreach (FieldInfo f in tResGen.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    if (f.FieldType.FullName == "ZX.Components.CSelectable")
                        fSelectable = f;
                    else if (f.FieldType.FullName == ObfuscatedSymbols.Type_OEntityMeter ||
                             string.Equals(f.FieldType.Name, "OEntityMeter", StringComparison.Ordinal))
                        fMeter = f;
                }

                PropertyInfo propInterval = tResGen.GetProperty("GenerationIntervalMs", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo getInterval = propInterval?.GetGetMethod(nonPublic: true);
                FieldInfo fEntityComponents = AccessTools.Field(typeof(DXEntity), "_Components");

                if (fSelectable == null || fMeter == null || getInterval == null || fEntityComponents == null)
                {
                    ModLogger.Warn($"[CResourceGeneratorGuard] Missing bindings: sel={fSelectable != null}, meter={fMeter != null}, interval={getInterval != null}, comps={fEntityComponents != null}");
                    return false;
                }

                _selectableType = fSelectable.FieldType;

                var dmGetSel = new DynamicMethod(
                    "TABCoop_CResGen_GetSelectable",
                    typeof(DXComponent),
                    new[] { typeof(object) },
                    typeof(Patch_CResourceGenerator_UpdateSceneObject_Guard).Module,
                    skipVisibility: true);
                ILGenerator ilGetSel = dmGetSel.GetILGenerator();
                ilGetSel.Emit(OpCodes.Ldarg_0);
                ilGetSel.Emit(OpCodes.Castclass, tResGen);
                ilGetSel.Emit(OpCodes.Ldfld, fSelectable);
                ilGetSel.Emit(OpCodes.Ret);
                _getSelectable = (Func<object, DXComponent>)dmGetSel.CreateDelegate(typeof(Func<object, DXComponent>));

                var dmSetSel = new DynamicMethod(
                    "TABCoop_CResGen_SetSelectable",
                    typeof(void),
                    new[] { typeof(object), typeof(DXComponent) },
                    typeof(Patch_CResourceGenerator_UpdateSceneObject_Guard).Module,
                    skipVisibility: true);
                ILGenerator ilSetSel = dmSetSel.GetILGenerator();
                ilSetSel.Emit(OpCodes.Ldarg_0);
                ilSetSel.Emit(OpCodes.Castclass, tResGen);
                ilSetSel.Emit(OpCodes.Ldarg_1);
                ilSetSel.Emit(OpCodes.Castclass, fSelectable.FieldType);
                ilSetSel.Emit(OpCodes.Stfld, fSelectable);
                ilSetSel.Emit(OpCodes.Ret);
                _setSelectable = (Action<object, DXComponent>)dmSetSel.CreateDelegate(typeof(Action<object, DXComponent>));

                var dmGetMeter = new DynamicMethod(
                    "TABCoop_CResGen_GetMeter",
                    typeof(DXObject),
                    new[] { typeof(object) },
                    typeof(Patch_CResourceGenerator_UpdateSceneObject_Guard).Module,
                    skipVisibility: true);
                ILGenerator ilGetMeter = dmGetMeter.GetILGenerator();
                ilGetMeter.Emit(OpCodes.Ldarg_0);
                ilGetMeter.Emit(OpCodes.Castclass, tResGen);
                ilGetMeter.Emit(OpCodes.Ldfld, fMeter);
                ilGetMeter.Emit(OpCodes.Ret);
                _getMeter = (Func<object, DXObject>)dmGetMeter.CreateDelegate(typeof(Func<object, DXObject>));

                var dmGetInterval = new DynamicMethod(
                    "TABCoop_CResGen_GetIntervalMs",
                    typeof(int),
                    new[] { typeof(object) },
                    typeof(Patch_CResourceGenerator_UpdateSceneObject_Guard).Module,
                    skipVisibility: true);
                ILGenerator ilGetInterval = dmGetInterval.GetILGenerator();
                ilGetInterval.Emit(OpCodes.Ldarg_0);
                ilGetInterval.Emit(OpCodes.Castclass, tResGen);
                ilGetInterval.Emit(OpCodes.Callvirt, getInterval);
                ilGetInterval.Emit(OpCodes.Ret);
                _getIntervalMs = (Func<object, int>)dmGetInterval.CreateDelegate(typeof(Func<object, int>));

                var dmGetComps = new DynamicMethod(
                    "TABCoop_CResGen_GetEntityComponents",
                    typeof(List<DXComponent>),
                    new[] { typeof(DXEntity) },
                    typeof(Patch_CResourceGenerator_UpdateSceneObject_Guard).Module,
                    skipVisibility: true);
                ILGenerator ilGetComps = dmGetComps.GetILGenerator();
                ilGetComps.Emit(OpCodes.Ldarg_0);
                ilGetComps.Emit(OpCodes.Ldfld, fEntityComponents);
                ilGetComps.Emit(OpCodes.Ret);
                _getEntityComponents = (Func<DXEntity, List<DXComponent>>)dmGetComps.CreateDelegate(typeof(Func<DXEntity, List<DXComponent>>));

                _bindSucceeded = true;
                return true;
            }
        }

        [HarmonyPrefix]
        public static bool Prefix(DXComponent __instance)
        {
            if (__instance == null)
                return false;

            if (!EnsureBound(__instance.GetType()))
                return true;

            DXEntity ent = __instance.Entity;
            DXComponent sel = _getSelectable(__instance);
            if (sel == null && ent != null && !ent.Disposed && _selectableType != null)
            {
                List<DXComponent> comps = _getEntityComponents(ent);
                if (comps != null)
                {
                    for (int i = 0; i < comps.Count; i++)
                    {
                        DXComponent comp = comps[i];
                        if (comp != null && _selectableType.IsInstanceOfType(comp))
                        {
                            sel = comp;
                            _setSelectable(__instance, sel);
                            break;
                        }
                    }
                }
            }

            DXObject meter = _getMeter(__instance);
            int intervalMs = _getIntervalMs(__instance);
            if (sel == null || meter == null || intervalMs <= 0 || DXGame.Current == null)
            {
                if (meter != null && meter.Scene != null)
                    meter.RemoveFromScene();

                ulong id = ent != null ? ent.ID : 0UL;
                bool shouldLog = false;
                lock (BindSync)
                {
                    if (LoggedEntityIds.Count < MaxLoggedEntities && LoggedEntityIds.Add(id))
                        shouldLog = true;
                }
                if (shouldLog)
                {
                    ModLogger.Warn(
                        $"[CResourceGeneratorGuard] Guarded incomplete UpdateSceneObject on Entity ID={id} ({ent?.GetType().Name ?? "null"}): " +
                        $"sel={(sel != null)}, meter={(meter != null)}, intervalMs={intervalMs}, game={(DXGame.Current != null)}");
                }
                return false;
            }

            return true;
        }
    }
}
