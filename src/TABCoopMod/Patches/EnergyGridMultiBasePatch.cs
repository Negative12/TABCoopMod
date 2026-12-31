using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Sync;
using ZX;

namespace TABCoopMod.Patches
{
    /// <summary>
    /// Phase 4 M1: Replaces ZXSystemMapLayers.#=zK$nELVArHhqXXa$0lA==() broken non-reference-counted
    /// energy grid rebuild with a reference-counted topological propagation across one or more
    /// anchor CommandCenters.
    /// Vanilla #=zK$nELVArHhqXXa$0lA==() wrote energyGrid=1 per cell without resetting active
    /// CEnergyTransferer state, causing connected TeslaTowers (which require energyGrid >= 2 while
    /// active so they cannot self-power) to cascade-disconnect within 30 ticks even in Archon mode
    /// whenever AsyncStructAlign / PlaceSyncedStructure calls RebuildEnergyGridNow().
    /// </summary>
    [HarmonyPatch]
    public static class EnergyGridMultiBasePatch
    {
        public static bool ShouldUseRefCountedRebuild(
            bool isModLoaderRuntime,
            bool isMultiFactionActive,
            bool isSessionActive,
            bool isDeterministicActive,
            bool isModCreatedLevel,
            bool isOwnershipInitialized)
        {
            if (isModLoaderRuntime)
                return false;
            return isMultiFactionActive
                || isSessionActive
                || isDeterministicActive
                || (isModCreatedLevel && isOwnershipInitialized);
        }

        public static bool ShouldResetDisconnectedBuildingBeforeRefresh(
            bool isCommandCenter,
            bool isActiveTransferer,
            uint cellValue)
        {
            if (isCommandCenter)
                return false;
            return cellValue == 0u || (isActiveTransferer && cellValue < 2u);
        }

        public static bool IsCellWithinEnergyStampCircle(Point cell, Point sourceCell, int transferRadius)
        {
            if (transferRadius < 0)
                return false;
            long dx = (long)cell.X - sourceCell.X;
            long dy = (long)cell.Y - sourceCell.Y;
            long radius = (long)transferRadius + 1L;
            return dx * dx + dy * dy < radius * radius;
        }

        public static MethodBase TargetMethod()
        {
            Type t = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXSystemMapLayers);
            return t != null
                ? AccessTools.Method(t, ObfuscatedSymbols.Method_MapLayers_RebuildEnergyGrid, Type.EmptyTypes)
                : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance)
        {
            if (!ShouldUseRefCountedRebuild(
                ModLoaderCompat.UsesRewrittenEnergySystem,
                CoopSessionManager.IsMultiFactionActive,
                CoopSessionManager.IsSessionActive,
                LockstepClock.IsDeterministicModeActive,
                FactionOwnershipTracker.IsModCreatedLevel,
                FactionOwnershipTracker.IsInitialized))
                return true;

            var ccs = GameBridge.GetEnergyAnchorCommandCenters();
            if (ccs.Count == 0)
                return false;

            var game = DXGame.Current;
            var level = DXLevel.Current;
            var terrain = GameBridge.GetTerrainResourceCells();
            var energyGrid = GameBridge.GetMapLayersEnergyGrid(__instance);
            var energyLock = GameBridge.GetMapLayersEnergyLock(__instance);
            Type tEt = GameBridge.TypeCEnergyTransferer;
            Type tBldg = GameBridge.TypeBuilding;
            if (game == null || level == null || terrain == null || energyGrid == null || tEt == null || tBldg == null)
                return true;

            GameBridge.SetMapLayersEnergyInitDone(__instance, false);

            // Clear grid & local build-cursor preview flag atomically before releasing non-reentrant DXSimpleLock.
            // Also zero CoopTechManager's preview-free mirror so Steps 1-2 accumulate fresh non-preview stamps
            // (zero stale double-counting, zero risk of baking a concurrent main-thread hover preview).
            energyLock?.Enter();
            try
            {
                Array.Clear(energyGrid, 0, (int)energyGrid.LongLength);
                CoopTechManager.ZeroCleanEnergyGrid(level.NCells);
                GameBridge.ClearCursorEnergyPreviewFlagOnly();
            }
            finally
            {
                energyLock?.Exit();
            }

            var transferers = new List<DXComponent>(64);
            var transfererByEntity = new Dictionary<DXEntity, DXComponent>(64);
            foreach (var comp in game.ComponentsOfType(tEt))
            {
                if (comp != null && comp.Entity != null && !comp.Entity.Disposed)
                {
                    GameBridge.ResetCEnergyTransfererState(comp, comp.Entity.Cell);
                    transferers.Add(comp);
                    if (!transfererByEntity.ContainsKey(comp.Entity))
                        transfererByEntity[comp.Entity] = comp;
                }
            }
            if (transferers.Count > 1)
                transferers.Sort((a, b) => GameBridge.CompareEntitiesDeterministically(a.Entity, b.Entity));

            // Collect buildings without preemptively forcing ConnectedToEnergy=false / Enabled=false:
            // mutating them before Steps 1-3 finish exposes a transient full-map blackout to rendering
            // and leaves buildings disabled if an exception aborts the rebuild mid-flight.
            var buildings = new List<DXEntity>(128);
            foreach (var ent in game.EntitiesOfType(tBldg))
            {
                if (ent == null || ent.Disposed) continue;
                buildings.Add(ent);
            }
            if (buildings.Count > 1)
                buildings.Sort(GameBridge.CompareEntitiesDeterministically);

            // 1. Stamp +1 energy radius from every anchor CommandCenter first.
            int nCells = level.NCells;
            int minScanX = nCells, maxScanX = -1, minScanY = nCells, maxScanY = -1;
            void ExpandBounds(DXEntity src)
            {
                if (src == null) return;
                int r = GameBridge.GetEntityEnergyTransferRadius(src) + 2;
                Point c = src.Cell;
                if (c.X - r < minScanX) minScanX = c.X - r;
                if (c.X + r > maxScanX) maxScanX = c.X + r;
                if (c.Y - r < minScanY) minScanY = c.Y - r;
                if (c.Y + r > maxScanY) maxScanY = c.Y + r;
            }

            var stampedTransferers = new HashSet<DXComponent>();
            for (int i = 0; i < ccs.Count; i++)
            {
                var ccComp = GameBridge.FindComponent(ccs[i], tEt) as DXComponent;
                if (ccComp != null)
                {
                    GameBridge.InvokeCEnergyTransfererUpdateGrid(ccComp);
                    if (GameBridge.IsCEnergyTransfererActive(ccComp))
                        stampedTransferers.Add(ccComp);
                    ExpandBounds(ccs[i]);
                }
            }

            // 2. Propagate outward hop-by-hop across connected TeslaTowers so each connected tower
            // stamps its own +1 (making its own cell >= 2) while truly disconnected towers stay off.
            bool progress = true;
            while (progress)
            {
                progress = false;
                for (int i = 0; i < transferers.Count; i++)
                {
                    var comp = transferers[i];
                    if (GameBridge.IsCEnergyTransfererActive(comp))
                        continue;

                    var ent = comp.Entity;
                    if (ent == null || ent.Disposed || GameBridge.IsCommandCenter(ent))
                        continue;

                    Point cell = ent.Cell;
                    if ((uint)cell.X >= (uint)nCells || (uint)cell.Y >= (uint)nCells)
                        continue;
                    if (energyGrid[cell.X, cell.Y] == 0u)
                        continue;

                    if (!GameBridge.IsEntityEnabled(ent))
                    {
                        GameBridge.SetBuildingHasEnergyConnection(ent, true);
                        GameBridge.InvokeStructureUpdateEnabled(ent);
                    }
                    if (GameBridge.IsEntityEnabled(ent))
                    {
                        GameBridge.InvokeCEnergyTransfererUpdateGrid(comp);
                        if (GameBridge.IsCEnergyTransfererActive(comp))
                        {
                            stampedTransferers.Add(comp);
                            progress = true;
                            ExpandBounds(ent);
                        }
                    }
                    else
                    {
                        // Keep ConnectedToEnergy accurate even if tower is disabled manually / under construction.
                        GameBridge.SetBuildingHasEnergyConnection(ent, true);
                    }
                }
            }

            // 3. Prune any orphan cells separated by walls/mountains/water with no path to any CommandCenter,
            // bounded strictly to the active energy AABB instead of scanning empty outer map regions.
            int loX = Math.Max(0, minScanX);
            int hiX = Math.Min(nCells - 1, maxScanX);
            int loY = Math.Max(0, minScanY);
            int hiY = Math.Min(nCells - 1, maxScanY);
            energyLock?.Enter();
            try
            {
                Point lastValid = new Point(-10, -10);
                for (int i = loX; i <= hiX; i++)
                {
                    for (int j = loY; j <= hiY; j++)
                    {
                        if (energyGrid[i, j] == 0u)
                            continue;

                        var terr = terrain[i, j];
                        if (terr == ZXTerrainResourceType.Sea || terr == ZXTerrainResourceType.Mountain)
                        {
                            energyGrid[i, j] = 0u;
                            continue;
                        }

                        Point pt = new Point(i, j);
                        if (lastValid.DistanceManhattan(pt) <= 1)
                        {
                            lastValid = pt;
                            continue;
                        }

                        if (lastValid.X >= 0 && GameBridge.InvokeMapLayersHasPathBetween(__instance, pt, lastValid))
                        {
                            lastValid = pt;
                            continue;
                        }

                        if (GameBridge.InvokeMapLayersHasPathToAnyCC(__instance, pt))
                        {
                            lastValid = pt;
                            continue;
                        }

                        energyGrid[i, j] = 0u;
                    }
                }

                GameBridge.SetMapLayersEnergyInitDone(__instance, true);
                GameBridge.NotifyMapLayersEnergyChanged(__instance, false);
                CoopTechManager.PruneCleanEnergyGridOrphans(terrain, loX, hiX, loY, hiY);
            }
            finally
            {
                energyLock?.Exit();
            }

            // 4a. Deactivate disconnected buildings (and unstamp any active transferer pruned in Step 3)
            // before calling RefreshEnergy, so reset _IsActive=false transferers cannot re-stamp +1.
            HashSet<DXEntity> deactivated = null;
            for (int i = 0; i < buildings.Count; i++)
            {
                var ent = buildings[i];
                bool isCc = GameBridge.IsCommandCenter(ent);
                if (isCc)
                    continue;
                Point cell = ent.Cell;
                uint cellVal = ((uint)cell.X < (uint)nCells && (uint)cell.Y < (uint)nCells)
                    ? energyGrid[cell.X, cell.Y]
                    : 0u;
                bool hasComp = transfererByEntity.TryGetValue(ent, out var comp);
                bool isActiveTransferer = hasComp && stampedTransferers.Contains(comp);
                if (ShouldResetDisconnectedBuildingBeforeRefresh(isCc, isActiveTransferer, cellVal))
                {
                    GameBridge.SetBuildingHasEnergyConnection(ent, false);
                    GameBridge.InvokeStructureUpdateEnabled(ent);
                    if (isActiveTransferer)
                        GameBridge.InvokeCEnergyTransfererUpdateGrid(comp);
                    (deactivated ?? (deactivated = new HashSet<DXEntity>())).Add(ent);
                }
            }

            // 4b. Refresh ConnectedToEnergy and Enabled across all remaining buildings on this tick.
            for (int i = 0; i < buildings.Count; i++)
            {
                if (deactivated != null && deactivated.Contains(buildings[i]))
                    continue;
                GameBridge.InvokeBuildingRefreshEnergy(buildings[i], true);
            }
            for (int i = 0; i < buildings.Count; i++)
            {
                if (deactivated != null && deactivated.Contains(buildings[i]))
                    continue;
                GameBridge.InvokeStructureUpdateEnabled(buildings[i]);
            }

            return false;
        }
    }

    /// <summary>
    /// Replaces CEnergyTransferer.#=zeJrYi6vVVMO8Q25qqH7ixNY=() (per-tick disconnected-tower check)
    /// which vanilla seeds solely from local ZXSystemGameLevel.Current.CurrentCommandCenter.
    /// In Separated Multi-Faction matches, Host had CC1 while Client had CC2, causing each peer to
    /// disconnect the other player's CommandCenter energy grid every single tick.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_CEnergyTransferer_CheckDisconnectedMultiBase
    {
        public static MethodBase TargetMethod()
        {
            Type t = GameBridge.TypeCEnergyTransferer ?? GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CEnergyTransferer);
            return t != null
                ? AccessTools.Method(t, ObfuscatedSymbols.Method_CEnergyTransferer_CheckDisconnected, Type.EmptyTypes)
                : null;
        }

        public static bool ShouldUseSafeDisconnectedCheck(
            bool usesRewrittenEnergySystem,
            bool isMultiFactionActive,
            bool isSessionActive,
            bool isDeterministicActive,
            bool isModCreatedLevel,
            bool isOwnershipInitialized)
        {
            return EnergyGridMultiBasePatch.ShouldUseRefCountedRebuild(
                usesRewrittenEnergySystem,
                isMultiFactionActive,
                isSessionActive,
                isDeterministicActive,
                isModCreatedLevel,
                isOwnershipInitialized);
        }

        /// <summary>
        /// Three-pass deactivation for disconnected CEnergyTransferer islands:
        /// 1) Disable every disconnected tower (HasEnergyConnection=false + UpdateEnabled) before any grid unstamp;
        /// 2) Unstamp every disconnected tower from energyGrid (UpdateGrid sees Enabled=false != _IsActive=true);
        /// 3) Re-assert HasEnergyConnection=false + UpdateEnabled + UpdateGrid on all disconnected towers in case
        ///    an earlier tower's NotifyNeighbors refreshed an already-unstamped sibling while a third sibling was
        ///    still stamped on energyGrid, eliminating the 30Hz power-flicker &amp; PathFinderFast TPS collapse.
        /// </summary>
        internal static void DeactivateDisconnectedTransferers<TComp>(
            IList<TComp> remaining,
            Action<TComp> setDisconnected,
            Action<TComp> updateEnabled,
            Action<TComp> updateGrid)
        {
            if (remaining == null || remaining.Count == 0)
                return;

            for (int i = 0; i < remaining.Count; i++)
            {
                var comp = remaining[i];
                setDisconnected(comp);
                updateEnabled(comp);
            }

            for (int i = 0; i < remaining.Count; i++)
            {
                updateGrid(remaining[i]);
            }

            for (int i = 0; i < remaining.Count; i++)
            {
                var comp = remaining[i];
                setDisconnected(comp);
                updateEnabled(comp);
                updateGrid(comp);
            }
        }

        [HarmonyPrefix]
        public static bool Prefix()
        {
            if (!ShouldUseSafeDisconnectedCheck(
                ModLoaderCompat.UsesRewrittenEnergySystem,
                CoopSessionManager.IsMultiFactionActive,
                CoopSessionManager.IsSessionActive,
                LockstepClock.IsDeterministicModeActive,
                FactionOwnershipTracker.IsModCreatedLevel,
                FactionOwnershipTracker.IsInitialized))
                return true;
            var ccs = GameBridge.GetEnergyAnchorCommandCenters();
            if (ccs.Count == 0)
                return false;

            var game = DXGame.Current;
            Type tEt = GameBridge.TypeCEnergyTransferer;
            if (game == null || tEt == null)
                return true;

            var remaining = new List<DXComponent>(32);
            var connected = new List<DXComponent>(32);
            var connectedSet = new HashSet<DXComponent>();

            // Seed BFS with every alive CommandCenter's CEnergyTransferer.
            for (int i = 0; i < ccs.Count; i++)
            {
                var comp = GameBridge.FindComponent(ccs[i], tEt) as DXComponent;
                if (comp != null && connectedSet.Add(comp))
                    connected.Add(comp);
            }

            foreach (var comp in game.ComponentsOfType(tEt))
            {
                if (comp == null || connectedSet.Contains(comp)) continue;
                var ent = comp.Entity;
                if (ent == null || ent.Disposed) continue;
                if (!GameBridge.IsEntityEnabled(ent)) continue;
                remaining.Add(comp);
            }
            if (remaining.Count > 1)
                remaining.Sort((a, b) => GameBridge.CompareEntitiesDeterministically(a.Entity, b.Entity));

            bool progress = true;
            while (progress)
            {
                progress = false;
                for (int i = remaining.Count - 1; i >= 0; i--)
                {
                    var cand = remaining[i];
                    Point cell = cand.Entity.Cell;
                    bool linked = false;
                    for (int j = 0; j < connected.Count; j++)
                    {
                        var srcEnt = connected[j].Entity;
                        if (srcEnt == null) continue;
                        int r = GameBridge.GetEntityEnergyTransferRadius(srcEnt);
                        if (EnergyGridMultiBasePatch.IsCellWithinEnergyStampCircle(cell, srcEnt.Cell, r))
                        {
                            linked = true;
                            break;
                        }
                    }
                    if (linked)
                    {
                        progress = true;
                        connected.Add(cand);
                        connectedSet.Add(cand);
                        remaining.RemoveAt(i);
                    }
                }
            }

            if (remaining.Count > 0 && GameBridge.TypeBuilding != null)
            {
                var disconnectedBuildings = new List<DXComponent>(remaining.Count);
                for (int i = 0; i < remaining.Count; i++)
                {
                    var ent = remaining[i].Entity;
                    if (ent != null && GameBridge.TypeBuilding.IsInstanceOfType(ent))
                        disconnectedBuildings.Add(remaining[i]);
                }

                DeactivateDisconnectedTransferers(
                    disconnectedBuildings,
                    comp => GameBridge.SetBuildingHasEnergyConnection(comp.Entity, false),
                    comp => GameBridge.InvokeStructureUpdateEnabled(comp.Entity),
                    comp => GameBridge.InvokeCEnergyTransfererUpdateGrid(comp));
            }

            return false;
        }
    }

    /// <summary>
    /// Replaces ZXSystemMapLayers.#=z9ok_i231SPp6b3Ux7A==() (level-init energy island pruning)
    /// so separated CommandCenter islands are each validated against ANY CommandCenter via
    /// #=zs1C_pLjYHbdEceIG1y8dYemfTA9s(cell) instead of requiring connectivity to a single cached
    /// cell from the first-scanned island.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_MapLayers_InitEnergyConnectivityMultiBase
    {
        public static MethodBase TargetMethod()
        {
            Type t = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXSystemMapLayers);
            return t != null
                ? AccessTools.Method(t, ObfuscatedSymbols.Method_MapLayers_InitEnergyConnectivity, Type.EmptyTypes)
                : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance)
        {
            if (ModLoaderCompat.UsesRewrittenEnergySystem)
                return true;
            if (!CoopSessionManager.IsMultiFactionActive
                && !(FactionOwnershipTracker.IsModCreatedLevel && FactionOwnershipTracker.IsInitialized))
                return true;
            var ccs = GameBridge.GetAliveCommandCentersCached();

            var game = DXGame.Current;
            var level = DXLevel.Current;
            var terrain = GameBridge.GetTerrainResourceCells();
            var energyGrid = GameBridge.GetMapLayersEnergyGrid(__instance);
            if (game == null || level == null || terrain == null || energyGrid == null)
                return true;

            GameBridge.SetMapLayersEnergyInitDone(__instance, false);

            Type tEt = GameBridge.TypeCEnergyTransferer;
            Type tBldg = GameBridge.TypeBuilding;
            if (tEt != null)
            {
                var transferers = new List<DXComponent>(64);
                foreach (var comp in game.ComponentsOfType(tEt))
                {
                    if (comp != null && comp.Entity != null && !comp.Entity.Disposed)
                        transferers.Add(comp);
                }
                if (transferers.Count > 1)
                    transferers.Sort((a, b) => GameBridge.CompareEntitiesDeterministically(a.Entity, b.Entity));
                for (int i = 0; i < transferers.Count; i++)
                    GameBridge.InvokeCEnergyTransfererUpdateGrid(transferers[i]);
            }
            if (tBldg != null)
            {
                var buildings = new List<DXEntity>(128);
                foreach (var ent in game.EntitiesOfType(tBldg))
                {
                    if (ent != null && !ent.Disposed)
                        buildings.Add(ent);
                }
                if (buildings.Count > 1)
                    buildings.Sort(GameBridge.CompareEntitiesDeterministically);
                for (int i = 0; i < buildings.Count; i++)
                    GameBridge.InvokeBuildingRefreshEnergy(buildings[i], true);
                for (int i = 0; i < buildings.Count; i++)
                    GameBridge.InvokeStructureUpdateEnabled(buildings[i]);
            }

            int nCells = level.NCells;
            Point lastValid = new Point(-10, -10);
            for (int i = 0; i < nCells; i++)
            {
                for (int j = 0; j < nCells; j++)
                {
                    if (energyGrid[i, j] == 0u)
                        continue;

                    var terr = terrain[i, j];
                    if (terr == ZXTerrainResourceType.Sea || terr == ZXTerrainResourceType.Mountain)
                    {
                        energyGrid[i, j] = 0u;
                        continue;
                    }

                    Point pt = new Point(i, j);
                    if (lastValid.DistanceManhattan(pt) <= 1)
                    {
                        lastValid = pt;
                        continue;
                    }

                    if (lastValid.X >= 0 && GameBridge.InvokeMapLayersHasPathBetween(__instance, pt, lastValid))
                    {
                        lastValid = pt;
                        continue;
                    }

                    // Multi-base fix: if not reachable from the previous island's cached cell,
                    // test reachability to ANY alive CommandCenter before pruning!
                    if (GameBridge.InvokeMapLayersHasPathToAnyCC(__instance, pt))
                    {
                        lastValid = pt;
                        continue;
                    }

                    energyGrid[i, j] = 0u;
                }
            }

            GameBridge.SetMapLayersEnergyInitDone(__instance, true);
            return false;
        }
    }

    /// <summary>
    /// Replaces ZXSystemMapLayers.#=zMxZdonzH58cOsMui6Q==() (incremental energy add/remove)
    /// so the post-add connectivity prune also falls back to #=zs1C_pLjYHbdEceIG1y8dYemfTA9s(cell)
    /// across disconnected base islands instead of wiping cells that cannot reach a single cached cell.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_MapLayers_UpdateEnergyCellsMultiBase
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

        [HarmonyPrefix]
        public static bool Prefix(object __instance, object __0, Point __1, int __2, int __3, bool __4)
        {
            if (ModLoaderCompat.UsesRewrittenEnergySystem)
                return true;
            if (!CoopSessionManager.IsMultiFactionActive
                && !(FactionOwnershipTracker.IsModCreatedLevel && FactionOwnershipTracker.IsInitialized))
                return true;
            var ccs = GameBridge.GetAliveCommandCentersCached();

            var terrain = GameBridge.GetTerrainResourceCells();
            var energyGrid = GameBridge.GetMapLayersEnergyGrid(__instance);
            var energyLock = GameBridge.GetMapLayersEnergyLock(__instance);
            if (terrain == null || energyGrid == null)
                return true;

            bool isCc = __0 != null && GameBridge.IsCommandCenter(__0 as DXEntity);
            int radius = __3 + 1;
            int nCells = DXWorldGrid.NCells;

            energyLock?.Enter();
            try
            {
                DXHelper_Circle.ProcessCells(__1, radius, nCells, (int x, int y) =>
                {
                    var terr = terrain[x, y];
                    if (terr == ZXTerrainResourceType.Sea || terr == ZXTerrainResourceType.Mountain || terr == ZXTerrainResourceType.Wood
                        || (!GameBridge.InvokeLevelSysIsCellPlayableForEnergy(x, y) && !isCc))
                    {
                        energyGrid[x, y] = 0u;
                    }
                    else
                    {
                        long next = (long)energyGrid[x, y] + __2;
                        if (next >= 0L)
                            energyGrid[x, y] = (uint)next;
                    }
                });

                if (GameBridge.GetMapLayersEnergyInitDone(__instance) && __2 > 0)
                {
                    Point lastValid = new Point(-10, -10);
                    DXHelper_Circle.ProcessCells(__1, radius, nCells, (int x, int y) =>
                    {
                        if (energyGrid[x, y] != 1u)
                            return;

                        Point pt = new Point(x, y);
                        if (lastValid.DistanceManhattan(pt) <= 1)
                        {
                            lastValid = pt;
                            return;
                        }

                        if (lastValid.X >= 0 && GameBridge.InvokeMapLayersHasPathBetween(__instance, pt, lastValid))
                        {
                            lastValid = pt;
                            return;
                        }

                        if (GameBridge.InvokeMapLayersHasPathToAnyCC(__instance, pt))
                        {
                            lastValid = pt;
                            return;
                        }

                        energyGrid[x, y] = 0u;
                    });
                }

                GameBridge.NotifyMapLayersEnergyChanged(__instance, __4);
            }
            finally
            {
                energyLock?.Exit();
            }

            return false;
        }
    }

    /// <summary>
    /// TABModLoader v1.1.7+ rewrote CEnergyTransferer.RecomputeWorldEnergy to use a deterministic
    /// reference-free flood fill across all CommandCenter entities, except it seeds
    /// SysMiniMapUpdater.RebuildReachability(List&lt;Point&gt;) only from local CurrentCommandCenter.
    /// Applied conditionally only on TABModLoader runtime so Vanilla patch discovery stays untouched.
    /// </summary>
    public static class ModLoaderMultiBaseEnergyPatch
    {
        public static void ApplyIfModLoader(Harmony harmony)
        {
            if (!ModLoaderCompat.IsModLoaderRuntime || !ModLoaderCompat.UsesRewrittenEnergySystem || harmony == null)
                return;

            try
            {
                Type t = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXSystemMapLayers);
                MethodInfo target = t != null
                    ? AccessTools.Method(t, "RebuildReachability", new[] { typeof(List<Point>) })
                    : null;
                if (target == null)
                {
                    ModLogger.Warn("[ModLoaderCompat] SysMiniMapUpdater.RebuildReachability(List<Point>) not found; multi-base reachability hook skipped.");
                    return;
                }

                MethodInfo prefix = AccessTools.Method(typeof(ModLoaderMultiBaseEnergyPatch), nameof(RebuildReachabilityPrefix));
                harmony.Patch(target, prefix: new HarmonyMethod(prefix));
                ModLogger.Info("[ModLoaderCompat] Patched SysMiniMapUpdater.RebuildReachability for Multi-Faction multi-CC reachability.");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[ModLoaderCompat] Failed patching RebuildReachability: {ex.Message}");
            }
        }

        public static void RebuildReachabilityPrefix(List<Point> __0)
        {
            if (__0 == null)
                return;
            if (!CoopSessionManager.IsMultiFactionActive
                && !(FactionOwnershipTracker.IsModCreatedLevel && FactionOwnershipTracker.IsInitialized))
                return;

            var ccs = GameBridge.GetEnergyAnchorCommandCenters();
            __0.Clear();
            for (int i = 0; i < ccs.Count; i++)
            {
                var cc = ccs[i];
                if (cc != null && !cc.Disposed)
                    __0.Add(cc.Cell);
            }
        }
    }

    /// <summary>
    /// Guards ZXSystemMapLayers.UpdateEnergyCells against leaking its non-reentrant DXSimpleLock
    /// if an exception escapes between Enter() and Exit(), preventing permanent spinlock hangs.
    /// </summary>
    [HarmonyPatch]
    public static class MapDrawerEnergyLockGuardPatch
    {
        private static long _lastWarnTs;

        public static MethodBase TargetMethod()
        {
            Type t = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXSystemMapLayers);
            if (t == null || GameBridge.TypeZXEntity == null) return null;
            return AccessTools.Method(
                t,
                ObfuscatedSymbols.Method_MapLayers_UpdateEnergyCells,
                new[] { GameBridge.TypeZXEntity, typeof(Point), typeof(int), typeof(int), typeof(bool) });
        }

        [HarmonyPrefix]
        public static void Prefix(object __instance, out DXSimpleLock __state)
        {
            DXSimpleLock energyLock = GameBridge.GetMapLayersEnergyLock(__instance);
            // Only unwind the lock in Finalizer if it was available when entering this call.
            __state = (energyLock != null && energyLock.Available) ? energyLock : null;
        }

        [HarmonyFinalizer]
        public static Exception Finalizer(Exception __exception, DXSimpleLock __state)
        {
            if (__exception == null)
                return null;

            if (__state != null && !__state.Available)
            {
                __state.Exit();
                ModLogger.WarnImmediate(
                    $"[MapLayers] Released leaked DXSimpleLock after exception in UpdateEnergyCells: {__exception.GetType().Name}: {__exception.Message}");
            }
            else
            {
                ModLogger.WarnThrottled(
                    ref _lastWarnTs,
                    5000.0,
                    $"[MapLayers] Exception in UpdateEnergyCells (lockAvailable={__state?.Available}): {__exception.GetType().Name}: {__exception.Message}");
            }

            return __exception;
        }
    }

    /// <summary>
    /// Replaces Building.#=zDGe0WvyHfDUGJ1AUiA==(bool) (RefreshEnergy / DetectIfHasEnergy) in
    /// deterministic mode so building power state is evaluated strictly from CoopTechManager's
    /// preview-free deterministic energy grid rather than vanilla MapLayers.EnergyGrid +
    /// OCellAreaCursor.InBuildingModeExtraEnergyEnabled (which had an InRange <= vs ProcessCells <
    /// boundary mismatch, render-vs-sim thread race, and valid->invalid hover transition leak).
    /// </summary>
    [HarmonyPatch]
    public static class Patch_Building_RefreshEnergy_PreviewFree
    {
        private static bool _metaInit;
        private static FieldInfo _fLastEnergyChanges;

        private static void EnsureMeta()
        {
            if (_metaInit) return;
            _metaInit = true;
            try
            {
                Type tBldg = GameBridge.TypeBuilding ?? GameBridge.GameAssembly?.GetType("ZX.Entities.Building");
                if (tBldg == null) return;
                const BindingFlags F = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;
                foreach (var fi in tBldg.GetFields(F))
                {
                    if (fi.FieldType == typeof(uint))
                    {
                        _fLastEnergyChanges = fi;
                        break;
                    }
                }
            }
            catch { }
        }

        public static MethodBase TargetMethod()
        {
            Type tBldg = GameBridge.TypeBuilding ?? GameBridge.GameAssembly?.GetType("ZX.Entities.Building");
            return tBldg != null
                ? AccessTools.Method(tBldg, ObfuscatedSymbols.Method_Building_RefreshEnergy, new[] { typeof(bool) })
                : null;
        }

        internal static bool EvaluatePreviewFreeBuildingEnergy(
            bool inScene,
            bool isCommandCenter,
            bool oldConnected,
            int transferRadius,
            bool isBeingBuilt,
            uint cleanCellEnergy,
            bool forceCheck,
            bool isFrameMod180,
            uint mapChanges,
            uint buildingLastChanges,
            Func<bool> hasCleanPathToCc,
            out uint updatedLastChanges,
            out bool didUpdateLastChanges)
        {
            updatedLastChanges = buildingLastChanges;
            didUpdateLastChanges = false;
            if (!inScene)
                return false;
            if (isCommandCenter)
                return true;

            int required = 1;
            if (oldConnected && transferRadius > 0 && !isBeingBuilt)
                required++;

            bool connected = cleanCellEnergy >= (uint)required;
            if (connected && (forceCheck || isFrameMod180) && mapChanges > buildingLastChanges)
            {
                updatedLastChanges = mapChanges;
                didUpdateLastChanges = true;
                connected = hasCleanPathToCc != null && hasCleanPathToCc();
            }
            return connected;
        }

        [HarmonyPrefix]
        public static bool Prefix(DXEntity __instance, bool __0)
        {
            if (!LockstepClock.IsDeterministicModeActive
                || LockstepClock.LoadingLevel
                || ModLoaderCompat.UsesRewrittenEnergySystem
                || __instance == null)
                return true;

            bool oldConnected = GameBridge.GetBuildingHasEnergyConnection(__instance);
            bool inScene = __instance.InScene;
            bool isCc = inScene && GameBridge.IsCommandCenter(__instance);

            uint cleanVal = 0u;
            if (inScene && !isCc)
            {
                Point cell = __instance.Cell;
                if (!CoopTechManager.TryGetCleanEnergyCount(cell.X, cell.Y, out cleanVal))
                    return true; // Clean mirror not initialized yet -> fall back cleanly to vanilla
            }

            EnsureMeta();
            object mapLayers = (inScene && !isCc) ? GameBridge.GetMapLayersInstance() : null;
            uint mapChanges = mapLayers != null ? GameBridge.GetMapLayersNEnergyMapChanges(mapLayers) : 0u;
            uint lastChanges = (_fLastEnergyChanges != null) ? (uint)_fLastEnergyChanges.GetValue(__instance) : 0u;
            int transferRadius = GameBridge.GetEntityEnergyTransferRadius(__instance);
            bool isBeingBuilt = inScene && !isCc && GameBridge.IsBuildingBeingBuilt(__instance);
            bool isMod180 = inScene && !isCc && !__0 && __instance.IsIAFrameModule(180);

            bool newConnected = EvaluatePreviewFreeBuildingEnergy(
                inScene,
                isCc,
                oldConnected,
                transferRadius,
                isBeingBuilt,
                cleanVal,
                __0,
                isMod180,
                mapChanges,
                lastChanges,
                () => CoopTechManager.HasCleanEnergyPathToAnyCC(__instance.Cell),
                out uint updatedLastChanges,
                out bool didUpdateLastChanges);

            if (didUpdateLastChanges && _fLastEnergyChanges != null)
                _fLastEnergyChanges.SetValue(__instance, updatedLastChanges);

            GameBridge.SetBuildingHasEnergyConnection(__instance, newConnected);

            if (oldConnected != newConnected && transferRadius > 0)
            {
                Type tEt = GameBridge.TypeCEnergyTransferer;
                if (tEt != null)
                {
                    object et = GameBridge.FindComponent(__instance, tEt);
                    if (et != null)
                        GameBridge.InvokeCEnergyTransfererUpdateGrid(et);
                }
            }
            return false;
        }
    }
}
