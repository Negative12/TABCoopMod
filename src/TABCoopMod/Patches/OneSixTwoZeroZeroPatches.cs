using System;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABCoopMod.Core;
using TABCoopMod.Sync;

namespace TABCoopMod.Patches
{
    /// <summary>
    /// Suppresses 16200 special-zombie death-split bursts (Harpy, Venom, Mutant, Giant) before Final Swarm
    /// triggers while leaving building infection bursts intact. Prevents O(k^2) wall-base collision stalls
    /// and RaiseZombies network burst storms while preserving balanced effective HP, AOE vulnerability,
    /// and Hero kill experience.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_ZXEntity_RaiseZombies_NoSplit16200
    {
        public static MethodBase TargetMethod()
        {
            Type t = GameBridge.TypeZXEntity ?? GameBridge.GameAssembly?.GetType("ZX.Entities.ZXEntity");
            return t != null
                ? AccessTools.DeclaredMethod(t, ObfuscatedSymbols.Method_ZXEntity_SpawnInfectedUnits, Type.EmptyTypes)
                : null;
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.High)]
        public static bool Prefix(DXEntity __instance)
        {
            if (!CoopSessionManager.IsSessionActive)
                return true;

            if (OneSixTwoZeroZeroManager.ShouldScaleAndSuppressSplitForEntity(__instance, out _))
                return false;

            return true;
        }
    }

    /// <summary>
    /// Scales incoming attack damage against 16200 No-Split special zombies (single-target 1 / BetaHp,
    /// AOE GammaAoe / BetaHp) and awards Hero bonus experience upon lethal blows matching the suppressed
    /// split spawns (+8 Harpy/Venom, +50 Mutant, +100 Giant). Automatically returns to 1.00x when
    /// Day 95.5 Final Swarm starts.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_ZXCommand_ApplyDamageToTarget_NoSplit16200
    {
        public struct NoSplitHitState
        {
            public bool Active;
            public object Actor;
            public DXEntity Target;
            public OneSixTwoZeroZeroManager.NoSplitZombieSpec Spec;
        }

        public static MethodBase TargetMethod()
        {
            if (GameBridge.TypeZXCommand == null || GameBridge.TypeZXEntity == null)
                return null;

            return AccessTools.Method(
                GameBridge.TypeZXCommand,
                ObfuscatedSymbols.Method_ZXCommand_ApplyDamageToTarget,
                new[] { GameBridge.TypeZXEntity, GameBridge.TypeZXEntity, typeof(int) });
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.High)]
        public static void Prefix(object __instance, object __0, object __1, ref int __2, out NoSplitHitState __state)
        {
            __state = default;
            if (__2 <= 0 || !CoopSessionManager.IsSessionActive)
                return;

            if (!(__1 is DXEntity targetEnt) || targetEnt.Disposed)
                return;

            if (!OneSixTwoZeroZeroManager.ShouldScaleAndSuppressSplitForEntity(targetEnt, out var spec))
                return;

            if (!GameBridge.IsEntityAlive(targetEnt))
                return;

            bool isAoe = GameBridge.IsShockingTowerEntity(__0)
                || (GameBridge.TryGetCommandAttackAreaInfo(__instance, out int areaType, out float effectRadius)
                    && areaType >= 2
                    && effectRadius >= 0.25f);

            int curLife = GameBridge.GetLifeValue(targetEnt);
            int curTick = DXGame.Current?.IAIterationInt ?? 0;

            __2 = OneSixTwoZeroZeroManager.ComputeScaledNoSplitDamage(
                __2,
                isAoe,
                spec,
                targetEnt.ID,
                curLife,
                curTick);

            __state = new NoSplitHitState
            {
                Active = true,
                Actor = __0,
                Target = targetEnt,
                Spec = spec
            };
        }

        [HarmonyPostfix]
        public static void Postfix(NoSplitHitState __state)
        {
            if (!__state.Active || __state.Target == null)
                return;

            if (GameBridge.IsEntityAlive(__state.Target))
                return;

            if (__state.Spec.BonusHeroExp > 0 && GameBridge.IsHeroEntity(__state.Actor))
            {
                GameBridge.AddHumanExperienceDirect(__state.Actor, __state.Spec.BonusHeroExp);
            }
        }
    }

    /// <summary>
    /// Guards local non-pausing browsing of 16200 CustomCommandCenterCommand ID=2 ("Tech Point System"):
    /// read-only submenus browse freely without pausing roommates; as soon as any executable
    /// purchase leaf action is reached, intercepts before local mutation and submits a lockstep
    /// <see cref="Commands.NetCommandType.CustomTechShopPurchase"/> containing the recorded choice path.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_ZXAction_Execute_TechShop16200
    {
        public static MethodBase TargetMethod()
        {
            Type t = GameBridge.TypeZXAction ?? GameBridge.GameAssembly?.GetType("ZX.Editor.ZXAction");
            return t != null
                ? AccessTools.Method(t, ObfuscatedSymbols.Method_ZXAction_Execute, new[] { typeof(Action) })
                : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance)
        {
            if (OneSixTwoZeroZeroManager.IsAbortingLocalTechShop)
                return false;

            if (!OneSixTwoZeroZeroManager.IsLocalTechShopBrowsing)
                return true;

            if (OneSixTwoZeroZeroManager.LocalShopChoiceDepth <= 0)
                return true;

            if (!GameBridge.CanExecuteZxAction(__instance))
                return true;

            if (!GameBridge.IsStateMutatingShopAction(__instance))
                return true;

            ulong execId = OneSixTwoZeroZeroManager.LocalShopExecutorId;
            int cmdId = OneSixTwoZeroZeroManager.LocalShopCommandId;
            int[] path = OneSixTwoZeroZeroManager.ConsumeLocalShopPathAndBeginAbort();
            CommandInterceptor.DispatchCustomTechShopPurchase(execId, cmdId, path);
            return false;
        }
    }

    /// <summary>
    /// Lowers 3-Player Multi-Faction Lv4 Mayor colonist threshold to 1,000 (matching the 3P frenzy
    /// threshold) while preserving 1,200 in 2-Player and Archon modes.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_ZXMayor_GetNColonistPerLevel_16200
    {
        public static MethodBase TargetMethod()
        {
            Type t = GameBridge.TypeZXMayor ?? GameBridge.GameAssembly?.GetType("ZX.ZXMayor");
            return t != null
                ? AccessTools.Method(t, ObfuscatedSymbols.Method_ZXMayor_GetColonistsPerLevel, new[] { typeof(int) })
                : null;
        }

        [HarmonyPostfix]
        public static void Postfix(int __0, ref int __result)
        {
            if (__0 != 4)
                return;
            if (!OneSixTwoZeroZeroManager.IsMultiFactionActive)
                return;
            if (OneSixTwoZeroZeroManager.GetEffectiveMultiFactionPlayerCount() >= 3)
                __result = 1000;
        }
    }

    /// <summary>
    /// Applies Multi-Faction physical gathering multipliers on positive resource-supply building
    /// outputs (2P: 1.35x Wood/Stone/Iron/Food, 1.50x Oil; 3P: 1.65x Wood/Stone/Iron/Food,
    /// 1.85x Oil) while keeping housing gold tax, workers, CommandCenter starter food, and upkeep 1.00x.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_Building_TotalSupplies_16200
    {
        public static System.Collections.Generic.IEnumerable<MethodBase> TargetMethods()
        {
            Type t = GameBridge.TypeBuilding ?? GameBridge.GameAssembly?.GetType("ZX.Entities.Building");
            if (t == null) yield break;

            foreach (string propName in new[]
            {
                "TotalFoodSupply",
                "TotalWoodSupply",
                "TotalStoneSupply",
                "TotalIronSupply",
                "TotalOilSupply"
            })
            {
                var getter = AccessTools.PropertyGetter(t, propName);
                if (getter != null)
                    yield return getter;
            }
        }

        [HarmonyPostfix]
        public static void Postfix(object __instance, MethodBase __originalMethod, ref int __result)
        {
            if (__result <= 0)
                return;
            if (!CoopSessionManager.IsMultiFactionActive && !CoopBalanceManager.TestOverrideMultiFaction.HasValue)
                return;
            bool isOil = __originalMethod != null
                && string.Equals(__originalMethod.Name, "get_TotalOilSupply", StringComparison.Ordinal);
            __result = OneSixTwoZeroZeroManager.ScalePositiveBuildingSupplyIfApplicable(__instance, __result, isOil);
        }
    }
}
