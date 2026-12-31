using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using DXVision;
using HarmonyLib;
using TABCoopMod.Commands;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Networking;
using TABCoopMod.Patches;
using TABCoopMod.Testing;
using TABCoopMod.UI;
using ZX.GUI;

namespace TABCoopMod.Sync
{
    public static partial class CoopSessionManager
    {
        private static void DrainAsyncQueues()
        {
            int curGen = _asyncGeneration;

            FlushHostMidpointPacketsNow();

            while (_outgoingPosSyncQueue.TryDequeue(out var batch))
            {
                if (batch.Generation != curGen || Transport == null) continue;
                try
                {
                    int totalChunks = batch.Chunks.Count;
                    for (int idx = 0; idx < totalChunks; idx++)
                    {
                        byte[] chunk = batch.Chunks[idx];
                        int len = chunk.Length;
                        Transport.SendToPeer(batch.TargetPlayerId, SendChannel.ReliableOrdered, PacketType.PosDriftSyncChunk, w =>
                        {
                            w.Write(batch.Seq);
                            w.Write(batch.Tick);
                            w.Write(batch.ApplyCorrection);
                            w.Write(totalChunks);
                            w.Write(idx);
                            w.Write(batch.TotalCompressedLen);
                            w.Write(len);
                            w.Write(chunk, 0, len);
                        });
                    }
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[AsyncPosAlign] Drain outgoing failed: {ex.Message}");
                }
            }

            while (_incomingPosAlignQueue.TryDequeue(out var item))
            {
                if (item.Generation != curGen || Transport == null) continue;

                if (item.SkipApplyBaselineOnly)
                {
                    if (item.BaselineAckSeq != 0 && Transport.IsActive)
                    {
                        Transport.SendToPeer(1, SendChannel.ReliableOrdered, PacketType.PosDriftStatsReport, w =>
                        {
                            w.Write(item.Tick);
                            w.Write(false);
                            w.Write(0);
                            w.Write(0);
                            w.Write(0);
                            w.Write(0);
                            w.Write(0);
                            w.Write(0);
                            w.Write(0f);
                            w.Write(0f);
                            w.Write(false);
                            w.Write("None");
                            w.Write(0);
                            w.Write(0);
                            w.Write(0);
                            w.Write(0);
                            w.Write(0);
                            w.Write(item.BaselineAckSeq);
                        });
                    }
                    continue;
                }

                var game = DXGame.Current;
                int nCells = DXWorldGrid.NCells;
                float maxCoord = nCells > 1 ? nCells - 0.5f : 10000f;

                // Phase 2A: Resource & reservation deltas (same-tick diff preserved across transit)
                // Note: StateHasher hashes P1's authoritative ledger in Multi-Faction mode, so Client must
                // push P1's context before applying base deltas, and apply any P2/P3 ledger diffs safely.
                bool anyResvApplied = false;
                bool isMultiActive = IsMultiFactionActive && FactionContextManager.IsInitialized;
                if (item.ApplyEconCorrection && game != null)
                {
                    if (isMultiActive && item.MultiFactionEconDeltas != null && item.MultiFactionEconDeltas.Length > 0)
                    {
                        for (int i = 0; i < item.MultiFactionEconDeltas.Length; i++)
                        {
                            var fd = item.MultiFactionEconDeltas[i];
                            if (FactionContextManager.ApplyAsyncEconDeltasForPlayer(
                                    fd.PlayerId,
                                    fd.Gold, fd.Wood, fd.Stone, fd.Iron, fd.Oil,
                                    fd.FoodReserved, fd.WorkersReserved, fd.EnergyReserved,
                                    fd.WoodProdRes, fd.StoneProdRes, fd.IronProdRes, fd.OilProdRes))
                            {
                                anyResvApplied = true;
                                ModLogger.Info(
                                    $"[AsyncEconAlign] Tick={item.Tick} applied P{fd.PlayerId} deltas: Gold={fd.Gold:+#;-#;0} Wood={fd.Wood:+#;-#;0} Stone={fd.Stone:+#;-#;0} Iron={fd.Iron:+#;-#;0} Oil={fd.Oil:+#;-#;0} Resv(F={fd.FoodReserved:+#;-#;0},W={fd.WorkersReserved:+#;-#;0},E={fd.EnergyReserved:+#;-#;0})");
                            }
                        }
                    }
                    else
                    {
                        bool hasBaseResDelta = item.DeltaGold != 0 || item.DeltaWood != 0 || item.DeltaStone != 0 || item.DeltaIron != 0 || item.DeltaOil != 0;
                        bool hasBaseResvDelta = item.DeltaFoodRes != 0 || item.DeltaWorkRes != 0 || item.DeltaEngRes != 0
                            || item.DeltaWoodProdRes != 0 || item.DeltaStoneProdRes != 0 || item.DeltaIronProdRes != 0 || item.DeltaOilProdRes != 0;
                        if (hasBaseResDelta || hasBaseResvDelta)
                        {
                            bool pushedP1 = isMultiActive;
                            if (pushedP1) FactionContextManager.PushContext(1);
                            try
                            {
                                if (item.DeltaGold != 0) GameBridge.AddLevelResourceDelta("Gold", item.DeltaGold);
                                if (item.DeltaWood != 0) GameBridge.AddLevelResourceDelta("Wood", item.DeltaWood);
                                if (item.DeltaStone != 0) GameBridge.AddLevelResourceDelta("Stone", item.DeltaStone);
                                if (item.DeltaIron != 0) GameBridge.AddLevelResourceDelta("Iron", item.DeltaIron);
                                if (item.DeltaOil != 0) GameBridge.AddLevelResourceDelta("Oil", item.DeltaOil);
                                if (hasBaseResvDelta)
                                {
                                    anyResvApplied |= GameBridge.ApplyLevelReservationDeltas(
                                        item.DeltaFoodRes, item.DeltaWorkRes, item.DeltaEngRes,
                                        item.DeltaWoodProdRes, item.DeltaStoneProdRes, item.DeltaIronProdRes, item.DeltaOilProdRes);
                                }
                            }
                            finally
                            {
                                if (pushedP1) FactionContextManager.PopContext();
                            }
                            ModLogger.Info(
                                $"[AsyncEconAlign] Tick={item.Tick} applied deltas{(pushedP1 ? " (P1)" : "")}: Gold={item.DeltaGold:+#;-#;0} Wood={item.DeltaWood:+#;-#;0} Stone={item.DeltaStone:+#;-#;0} Iron={item.DeltaIron:+#;-#;0} Oil={item.DeltaOil:+#;-#;0} Resv(F={item.DeltaFoodRes:+#;-#;0},W={item.DeltaWorkRes:+#;-#;0},E={item.DeltaEngRes:+#;-#;0})");
                        }
                    }
                }

                // Phase 2A-Tech: Authoritative OnlyOneExecutedCommands + CoopTech parity alignment
                int techFixed = 0;
                bool coopTechApplied = false;
                if (game != null && ((item.TechFixes != null && item.TechFixes.Count > 0) || item.ApplyCoopTechAlign))
                {
                    if (item.TechFixes != null)
                    {
                        for (int i = 0; i < item.TechFixes.Count; i++)
                        {
                            var tf = item.TechFixes[i];
                            if (tf.PlayerId >= 1 && tf.PlayerId <= 3 && isMultiActive)
                            {
                                if (FactionContextManager.ApplyAsyncTechDeltaForPlayer(tf.PlayerId, tf.CommandId, tf.ExpectedClientCount, tf.HostCount))
                                    techFixed++;
                            }
                            else if (tf.PlayerId == 0 && !isMultiActive)
                            {
                                var dict = GameBridge.GetLevelOnlyOneCommandsDict();
                                if (dict == null) continue;
                                int liveCount = dict.TryGetValue(tf.CommandId, out int c) ? c : 0;
                                if (liveCount != tf.ExpectedClientCount || liveCount == tf.HostCount)
                                    continue;
                                if (tf.HostCount > 0)
                                    dict[tf.CommandId] = tf.HostCount;
                                else
                                    dict.Remove(tf.CommandId);
                                techFixed++;
                            }
                        }
                    }

                    if (item.ApplyCoopTechAlign)
                    {
                        coopTechApplied = CoopTechManager.ApplyAuthoritativeStateFromAsync(
                            item.HostCoopTechWonderFlags,
                            item.HostCoopTechMask1,
                            item.HostCoopTechMask2,
                            item.HostCoopTechMask3);
                    }

                    if (techFixed > 0 || coopTechApplied)
                    {
                        CoopTechManager.SyncUnlockedMasksFromAuthority();
                        if (isMultiActive)
                            FactionContextManager.RecalculateAllFactions();
                        GameBridge.RefreshCommandPanel();
                        CommandExecutor.RequestCommandPanelRefresh();
                        ModLogger.Info($"[AsyncTechAlign] Tick={item.Tick} aligned {techFixed} tech entry/entries (coopTech={coopTechApplied}).");
                    }
                }

                // Phase 2B: Production queue alignment (guarded against stale transit overwrites)
                int prodFixed = 0;
                if (item.ProdQueueFixes != null && item.ProdQueueFixes.Count > 0 && game != null)
                {
                    for (int i = 0; i < item.ProdQueueFixes.Count; i++)
                    {
                        var pf = item.ProdQueueFixes[i];
                        DXEntity e = game.GetEntityByID(pf.EntityId);
                        if (e == null || e.Disposed) continue;
                        int[] liveCmds = GameBridge.ReadOrdersQueuedCommandIds(e);
                        if (!IntArraysEqual(liveCmds, pf.ExpectedClientCommandIds))
                            continue;
                        if (GameBridge.ApplyOrdersQueuedCommandIds(e, pf.HostCommandIds))
                            prodFixed++;
                    }
                    if (prodFixed > 0)
                    {
                        GameBridge.RefreshCommandPanel();
                        ModLogger.Info($"[AsyncProdAlign] Tick={item.Tick} aligned {prodFixed}/{item.ProdQueueFixes.Count} production queues.");
                    }
                }

                // Phase 2C: Small static structure alignment (missing/extra <= 8) + CInfected parity
                int structBuilt = 0, structDestroyed = 0, structInfFixed = 0;
                bool needEnergyGridRebuild = false;
                if (item.StructDestroys != null && item.StructDestroys.Count > 0 && game != null)
                {
                    for (int i = 0; i < item.StructDestroys.Count; i++)
                    {
                        DXEntity e = game.GetEntityByID(item.StructDestroys[i]);
                        if (e == null || e.Disposed || !GameBridge.IsStructureType(e.GetType())) continue;
                        bool hadEt = GameBridge.HasEnergyTransferer(e);
                        if (GameBridge.DestroySyncedExtraStructure(e))
                        {
                            structDestroyed++;
                            if (hadEt) needEnergyGridRebuild = true;
                        }
                    }
                }
                if (item.StructBuilds != null && item.StructBuilds.Count > 0 && game != null)
                {
                    for (int i = 0; i < item.StructBuilds.Count; i++)
                    {
                        var sb = item.StructBuilds[i];
                        if (game.GetEntityByID(sb.Id) != null) continue;
                        if (GameBridge.PlaceSyncedStructure(sb.Id, sb.TemplateId, sb.CellX, sb.CellY, sb.Width, sb.Height, sb.Life, sb.BuildFactor, sb.OwnerPlayerId))
                            structBuilt++;
                    }
                }
                if (item.StructInfectionFixes != null && item.StructInfectionFixes.Count > 0 && game != null
                    && item.IdTypeCollisions == 0 && item.SuspectedIdShiftCount < 3)
                {
                    for (int i = 0; i < item.StructInfectionFixes.Count; i++)
                    {
                        var sf = item.StructInfectionFixes[i];
                        if (item.CollidedIds != null && item.CollidedIds.Contains(sf.Id)) continue;
                        DXEntity e = game.GetEntityByID(sf.Id);
                        if (e == null || e.Disposed || !GameBridge.IsStructureType(e.GetType())) continue;
                        bool affectsGrid = GameBridge.HasEnergyTransferer(e) || GameBridge.IsCommandCenter(e);
                        if (GameBridge.TrySetSyncedBuildingInfectionState(e, sf.TargetInfected))
                        {
                            structInfFixed++;
                            if (affectsGrid) needEnergyGridRebuild = true;
                        }
                    }
                }
                if (needEnergyGridRebuild)
                    GameBridge.RebuildEnergyGridNow();
                if (structBuilt > 0 || structDestroyed > 0 || structInfFixed > 0)
                {
                    if (structInfFixed > 0)
                        GameBridge.RefreshCommandPanel();
                    ModLogger.Info($"[AsyncStructAlign] Tick={item.Tick} built={structBuilt} destroyed={structDestroyed} infAligned={structInfFixed}");
                }

                if (item.IdTypeCollisions == 0 && item.SuspectedIdShiftCount < 3
                    && (item.HostMaxId & 0xC000000000000000UL) == 0
                    && item.HostMaxId < 0x3FFFFFFFFFFFFFFFUL - 1024UL
                    && (long)item.HostMaxId > LockstepClock.CurrentSyncedEntityIdCounter)
                {
                    LockstepClock.SetSyncedEntityIdCounter((long)item.HostMaxId);
                }

                // Phase 3B: Small dynamic spawn alignment (1..32 missing entities, sorted by ID)
                // Never materialize non-player/zombie spawns inside the 18-cell player defense zone:
                // combat divergence near a base must resolve via favor-kill or clean resync, never by
                // popping zombies into a sealed base.
                PlayerDefenseCoarseGrid defenseGrid = null;
                int dynSpawned = 0;
                int dynSpawnBlockedNearBase = 0;
                int dynBlockedFavorKilled = 0;
                int dynTombstoneSkipped = 0;
                if (item.DynamicSpawns != null && item.DynamicSpawns.Count > 0 && game != null)
                {
                    for (int i = 0; i < item.DynamicSpawns.Count; i++)
                    {
                        var ds = item.DynamicSpawns[i];
                        if (game.GetEntityByID(ds.Id) != null) continue;
                        if (ds.TeamRaw != 0)
                        {
                            // Prevent resurrecting zombies the client just killed locally while 0x39 is in flight.
                            if (IsZombieInLocalKillTombstoneAndRequeue(ds.Id))
                            {
                                dynTombstoneSkipped++;
                                var fkList = item.FavorKillZombiesForHost ?? (item.FavorKillZombiesForHost = new List<ulong>(16));
                                if (fkList.Count < MaxFavorKillsPerEpoch && !fkList.Contains(ds.Id))
                                    fkList.Add(ds.Id);
                                continue;
                            }
                            if (defenseGrid == null)
                                defenseGrid = new PlayerDefenseCoarseGrid(game, nCells);
                            if (defenseGrid.TryGetMinDistSqToPlayer(ds.X, ds.Y, out float distSqSpawn)
                                && distSqSpawn <= PlayerDefenseCoarseGrid.MaxSafeRadiusSq)
                            {
                                dynSpawnBlockedNearBase++;
                                bool dsIdNotShifted = !item.IdCounterDrifted
                                    || (ds.Id & LockstepClock.SpawnerScopedGuidMask) == LockstepClock.SpawnerScopedGuidPrefix;
                                bool dsNotCollided = item.CollidedIds == null || !item.CollidedIds.Contains(ds.Id);
                                if (item.ApplyCorrection && item.IdTypeCollisions <= MaxIsolatedTypeCollisions && dsIdNotShifted && dsNotCollided)
                                {
                                    var fkList = item.FavorKillZombiesForHost ?? (item.FavorKillZombiesForHost = new List<ulong>(16));
                                    if (fkList.Count < MaxFavorKillsPerEpoch && !fkList.Contains(ds.Id))
                                    {
                                        fkList.Add(ds.Id);
                                        dynBlockedFavorKilled++;
                                    }
                                }
                                continue;
                            }
                        }
                        if (GameBridge.SpawnSyncedDynamicEntity(ds.Id, ds.TemplateId, ds.X, ds.Y, ds.Life, ds.TeamRaw, ds.TargetEntityId, ds.OwnerPlayerId, ds.AttackCommandCenter, ds.IsVeteran, ds.Experience))
                            dynSpawned++;
                    }
                    if (dynSpawned > 0 || dynSpawnBlockedNearBase > 0)
                        ModLogger.Info($"[AsyncSpawnAlign] Tick={item.Tick} spawned={dynSpawned}/{item.DynamicSpawns.Count} dynamic entities (blockedNearBase={dynSpawnBlockedNearBase}, favorKill={dynBlockedFavorKilled}).");
                }
                int unresolvedMissingOnClient = Math.Max(0, item.MissingOnClient - dynSpawned - dynBlockedFavorKilled);

                if (anyResvApplied || prodFixed > 0 || structBuilt > 0 || structDestroyed > 0 || structInfFixed > 0 || dynSpawned > 0)
                {
                    if (isMultiActive)
                        FactionContextManager.RecalculateAllFactions();
                    else
                        GameBridge.CallLevelStateRecalculate();
                    Patches.Patch_SystemForBuildings_EnergyDisable_MultiFaction.RefreshNow();
                }

                int appliedCount = 0;
                int protectedSelfOwned = 0;
                int favorFarKept = 0;
                int defenseZoneKillsApplied = 0;
                int unalignedBossCount = 0;
                int targetAligned = 0;
                HashSet<ulong> targetAlignedIds = null;
                HashSet<ulong> localDefenseKilledIds = null;
                List<ZombieFavorKeepFarFix> favorKeepFarFixes = null;
                byte localPid = CommandInterceptor.LocalPlayerId;
                int liveSimTick = game != null ? game.IAIterationInt : item.Tick;
                if (item.ApplyPosCorrection && item.Deltas != null && game != null)
                {
                    if (_lastEntityPosCorrectedTick.Count > 512)
                    {
                        int maxCooldown = Math.Max(EntityPosRealignCooldownTicks, PlayerUnitPosRealignCooldownTicks);
                        var expiredIds = new List<ulong>();
                        foreach (var kv in _lastEntityPosCorrectedTick)
                        {
                            int age = liveSimTick - kv.Value;
                            if (age < 0 || age >= maxCooldown)
                                expiredIds.Add(kv.Key);
                        }
                        for (int k = 0; k < expiredIds.Count; k++)
                            _lastEntityPosCorrectedTick.Remove(expiredIds[k]);
                    }

                    for (int i = 0; i < item.Deltas.Count; i++)
                    {
                        var d = item.Deltas[i];
                        if (item.CollidedIds != null && item.CollidedIds.Contains(d.Id))
                            continue;

                        DXEntity e = game.GetEntityByID(d.Id);
                        if (e == null || e.Disposed || e.PhysicalType != DXBodyType.Dynamic) continue;

                        bool isZombie = GameBridge.IsZombieType(e.GetType());
                        if (!isZombie && GameBridge.HasInsideBuildingComponent(e))
                            continue;
                        int cooldownTicks = isZombie ? EntityPosRealignCooldownTicks : PlayerUnitPosRealignCooldownTicks;
                        if (IsEntityWithinPosRealignCooldown(d.Id, liveSimTick, cooldownTicks))
                            continue;
                        float dist = (float)Math.Sqrt(d.Dx * d.Dx + d.Dy * d.Dy);
                        bool idNotShifted = !item.IdCounterDrifted
                            || (e.ID & LockstepClock.SpawnerScopedGuidMask) == LockstepClock.SpawnerScopedGuidPrefix;
                        float maxAllowedSnap = isZombie
                            ? (idNotShifted ? MaxWildernessZombieSnapCells : MaxIdCollisionDistCells)
                            : (idNotShifted ? MaxUnshiftedPlayerUnitSnapCells : MaxAsyncNudgeCells);
                        if (dist > maxAllowedSnap)
                            continue;
                        if (!isZombie && HasUnitOrderSinceTick(e.ID, item.Tick, liveSimTick))
                        {
                            protectedSelfOwned++;
                            continue;
                        }
                        if (!isZombie)
                        {
                            bool hasActiveMotion = GameBridge.IsEntityActivelyMoving(e)
                                || GameBridge.HasActiveUnitMoveOrActionOrder(e);
                            if (IsControllerUnitPosSyncActive)
                            {
                                byte ctrlOwner = ResolveEffectiveControllerOwner(e, out int ctrlLastOrderTick);
                                bool allyStreamFresh = ctrlOwner > 1
                                    && ctrlOwner < _lastPeerFactionUnitPosRecvTick.Length
                                    && IsFactionSlotOnline(ctrlOwner)
                                    && _lastPeerFactionUnitPosRecvTick[ctrlOwner] >= 0
                                    && (liveSimTick - _lastPeerFactionUnitPosRecvTick[ctrlOwner]) <= 180;
                                bool hasRecentCtrlOrder = ctrlLastOrderTick >= 0
                                    && liveSimTick >= ctrlLastOrderTick
                                    && (liveSimTick - ctrlLastOrderTick) <= OwnershipIdleGraceTicks;
                                bool activeControlled = hasActiveMotion
                                    || hasRecentCtrlOrder
                                    || (TryGetActiveUnitOwner(e.ID, liveSimTick, e, out byte activeOwnerId)
                                        && activeOwnerId == ctrlOwner);
                                float ownerOverrideThreshold = activeControlled
                                    ? SelfOwnedHostOverrideThreshold
                                    : IdleSelfOwnedOverrideThreshold;
                                if ((ctrlOwner == localPid || allyStreamFresh)
                                    && dist < ownerOverrideThreshold)
                                {
                                    protectedSelfOwned++;
                                    continue;
                                }
                                if (ctrlOwner > 0
                                    && _lastFactionPosSyncedTick.TryGetValue(e.ID, out int lastFacTick)
                                    && item.Tick <= lastFacTick)
                                {
                                    continue;
                                }
                            }
                            if (TryGetActiveUnitOwner(e.ID, liveSimTick, e, out byte ownerId)
                                && ownerId == localPid)
                            {
                                float selfThreshold = hasActiveMotion
                                    ? SelfOwnedHostOverrideThreshold
                                    : IdleSelfOwnedOverrideThreshold;
                                if (dist < selfThreshold)
                                {
                                    protectedSelfOwned++;
                                    continue;
                                }
                            }
                        }

                        float minThreshold = GameBridge.GetEntityPositionSnapThreshold(e, out float damping);
                        if (dist < minThreshold) continue;
                        if (isZombie && dist >= ZombiePathClearSnapCells)
                            damping = 1.0f;
                        else if (dist < 0.55f && damping < 0.90f)
                            damping = 0.90f;

                        float applyDx = dist < 2.2f ? d.Dx * damping : d.Dx;
                        float applyDy = dist < 2.2f ? d.Dy * damping : d.Dy;

                        float nx = LockstepClock.QuantizeCoord(e.Position.X + applyDx);
                        float ny = LockstepClock.QuantizeCoord(e.Position.Y + applyDy);
                        if (float.IsNaN(nx) || float.IsInfinity(nx) || float.IsNaN(ny) || float.IsInfinity(ny)) continue;

                        nx = Math.Max(0.5f, Math.Min(maxCoord, nx));
                        ny = Math.Max(0.5f, Math.Min(maxCoord, ny));

                        // Unconditional base-safety + player-favorable zombie alignment:
                        // 1) Never allow a >MaxAsyncNudgeCells zombie snap CLOSER into/inside the player defense zone;
                        //    however, if Client's copy falsely drifted inside the defense zone while Host's copy is
                        //    meaningfully further out on walkable ground, allow pulling it OUTWARD back to Host.
                        // 2) For <=MaxAsyncNudgeCells nudges inside the defense zone, never pull a zombie closer to
                        //    players; instead keep the safer position and ask Host to converge if walkable.
                        if (isZombie)
                        {
                            if (defenseGrid == null)
                                defenseGrid = new PlayerDefenseCoarseGrid(game, nCells);
                            PointF curPos = e.Position;
                            bool targetNearPlayer = defenseGrid.TryGetMinDistSqToPlayer(nx, ny, out float distSqH)
                                && distSqH <= PlayerDefenseCoarseGrid.MaxSafeRadiusSq;
                            float distSqC = float.MaxValue;
                            bool allowCrossWallOutward = false;
                            bool hasCurDist = (targetNearPlayer || dist > MaxAsyncZombieSnapCells)
                                && defenseGrid.TryGetMinDistSqToPlayer(curPos.X, curPos.Y, out distSqC);

                            if (dist > MaxAsyncZombieSnapCells)
                            {
                                bool curInsideDefense = hasCurDist && distSqC <= PlayerDefenseCoarseGrid.MaxSafeRadiusSq;
                                bool hostMuchSaferOutside = !targetNearPlayer
                                    || (distSqH > distSqC && (Math.Sqrt(distSqH) - Math.Sqrt(distSqC)) >= 4.0);
                                bool safeWildernessRealign = idNotShifted && !targetNearPlayer && !curInsideDefense
                                    && PlayerDefenseCoarseGrid.IsZombieSnapSegmentClear(
                                        curPos.X, curPos.Y, nx, ny, nCells, PlayerDefenseCoarseGrid.ZombieSolidStructureMask);
                                bool outwardSnap = curInsideDefense && hostMuchSaferOutside;
                                if ((!safeWildernessRealign && !outwardSnap)
                                    || !PlayerDefenseCoarseGrid.IsZombieFallbackCellWalkable(nx, ny, nCells))
                                {
                                    // Close the >16-cell defense dead-zone ("invisible Harpy"): if Host's copy of the
                                    // same zombie is inside the 18-cell player defense zone while Client's copy sits far
                                    // away and cannot be safely snapped in, never leave Host chewing on the base alone.
                                    if (targetNearPlayer && idNotShifted && item.ApplyCorrection)
                                    {
                                        bool isBoss = GameBridge.IsBossZombieType(e.GetType());
                                        if (isBoss
                                            && (!hasCurDist || distSqC > distSqH)
                                            && PlayerDefenseCoarseGrid.IsZombieFallbackCellWalkable(curPos.X, curPos.Y, nCells))
                                        {
                                            float safeX = LockstepClock.QuantizeCoord(Math.Max(0.5f, Math.Min(maxCoord, curPos.X)));
                                            float safeY = LockstepClock.QuantizeCoord(Math.Max(0.5f, Math.Min(maxCoord, curPos.Y)));
                                            _lastEntityPosCorrectedTick[e.ID] = liveSimTick;
                                            if (favorKeepFarFixes == null)
                                                favorKeepFarFixes = new List<ZombieFavorKeepFarFix>(16);
                                            if (favorKeepFarFixes.Count < MaxFavorKeepFarPerEpoch)
                                                favorKeepFarFixes.Add(new ZombieFavorKeepFarFix { Id = e.ID, X = safeX, Y = safeY });
                                            favorFarKept++;
                                        }
                                        else if (!isBoss)
                                        {
                                            _lastEntityPosCorrectedTick[e.ID] = liveSimTick;
                                            MarkZombieKilledRemotely(e.ID);
                                            if (GameBridge.TryCorrectLife(e, 0, forceKill: true))
                                                defenseZoneKillsApplied++;
                                            (localDefenseKilledIds ?? (localDefenseKilledIds = new HashSet<ulong>())).Add(e.ID);
                                            var fkList = item.FavorKillZombiesForHost ?? (item.FavorKillZombiesForHost = new List<ulong>(16));
                                            if (fkList.Count < MaxFavorKillsPerEpoch && !fkList.Contains(e.ID))
                                                fkList.Add(e.ID);
                                        }
                                        else if (dist > 20.0f && unalignedBossCount < 255)
                                        {
                                            unalignedBossCount++;
                                        }
                                    }
                                    continue;
                                }
                                allowCrossWallOutward = outwardSnap;
                            }

                            if (targetNearPlayer)
                            {
                                if (dist > MaxAsyncNudgeCells)
                                {
                                    bool pullingOutOfBase = hasCurDist
                                        && distSqC < distSqH
                                        && (Math.Sqrt(distSqH) - Math.Sqrt(distSqC)) >= 4.0
                                        && PlayerDefenseCoarseGrid.IsZombieFallbackCellWalkable(nx, ny, nCells);
                                    if (!pullingOutOfBase)
                                    {
                                        if (idNotShifted)
                                        {
                                            bool isBoss = GameBridge.IsBossZombieType(e.GetType());
                                            bool curFurtherOut = !hasCurDist
                                                || (distSqC > distSqH
                                                    && (Math.Sqrt(distSqC) - Math.Sqrt(distSqH)) >= PlayerDefenseCoarseGrid.MinFarAdvantageCells);
                                            if (curFurtherOut && PlayerDefenseCoarseGrid.IsZombieFallbackCellWalkable(curPos.X, curPos.Y, nCells))
                                            {
                                                float safeX = LockstepClock.QuantizeCoord(Math.Max(0.5f, Math.Min(maxCoord, curPos.X)));
                                                float safeY = LockstepClock.QuantizeCoord(Math.Max(0.5f, Math.Min(maxCoord, curPos.Y)));
                                                _lastEntityPosCorrectedTick[e.ID] = liveSimTick;
                                                if (favorKeepFarFixes == null)
                                                    favorKeepFarFixes = new List<ZombieFavorKeepFarFix>(16);
                                                if (favorKeepFarFixes.Count < MaxFavorKeepFarPerEpoch)
                                                    favorKeepFarFixes.Add(new ZombieFavorKeepFarFix { Id = e.ID, X = safeX, Y = safeY });
                                                favorFarKept++;
                                            }
                                            else if (!isBoss && item.ApplyCorrection)
                                            {
                                                _lastEntityPosCorrectedTick[e.ID] = liveSimTick;
                                                MarkZombieKilledRemotely(e.ID);
                                                if (GameBridge.TryCorrectLife(e, 0, forceKill: true))
                                                    defenseZoneKillsApplied++;
                                                (localDefenseKilledIds ?? (localDefenseKilledIds = new HashSet<ulong>())).Add(e.ID);
                                                var fkList = item.FavorKillZombiesForHost ?? (item.FavorKillZombiesForHost = new List<ulong>(16));
                                                if (fkList.Count < MaxFavorKillsPerEpoch && !fkList.Contains(e.ID))
                                                    fkList.Add(e.ID);
                                            }
                                        }
                                        continue;
                                    }
                                    allowCrossWallOutward = true;
                                }
                                else
                                {
                                    bool curIsSafer = ShouldClientDeferDefenseNudgeToFavorFar(hasCurDist, dist, distSqC, distSqH);
                                    if (curIsSafer)
                                    {
                                        if (PlayerDefenseCoarseGrid.IsZombieFallbackCellWalkable(curPos.X, curPos.Y, nCells))
                                        {
                                            float safeX = LockstepClock.QuantizeCoord(Math.Max(0.5f, Math.Min(maxCoord, curPos.X)));
                                            float safeY = LockstepClock.QuantizeCoord(Math.Max(0.5f, Math.Min(maxCoord, curPos.Y)));
                                            _lastEntityPosCorrectedTick[e.ID] = liveSimTick;
                                            if (favorKeepFarFixes == null)
                                                favorKeepFarFixes = new List<ZombieFavorKeepFarFix>(16);
                                            if (favorKeepFarFixes.Count < MaxFavorKeepFarPerEpoch)
                                                favorKeepFarFixes.Add(new ZombieFavorKeepFarFix { Id = e.ID, X = safeX, Y = safeY });
                                            favorFarKept++;
                                        }
                                        else if (idNotShifted && item.ApplyCorrection && !GameBridge.IsBossZombieType(e.GetType()))
                                        {
                                            _lastEntityPosCorrectedTick[e.ID] = liveSimTick;
                                            MarkZombieKilledRemotely(e.ID);
                                            if (GameBridge.TryCorrectLife(e, 0, forceKill: true))
                                                defenseZoneKillsApplied++;
                                            (localDefenseKilledIds ?? (localDefenseKilledIds = new HashSet<ulong>())).Add(e.ID);
                                            var fkList = item.FavorKillZombiesForHost ?? (item.FavorKillZombiesForHost = new List<ulong>(16));
                                            if (fkList.Count < MaxFavorKillsPerEpoch && !fkList.Contains(e.ID))
                                                fkList.Add(e.ID);
                                        }
                                        continue;
                                    }
                                    if (hasCurDist && distSqC < distSqH && (Math.Sqrt(distSqH) - Math.Sqrt(distSqC)) >= 4.0
                                        && PlayerDefenseCoarseGrid.IsZombieFallbackCellWalkable(nx, ny, nCells))
                                    {
                                        allowCrossWallOutward = true;
                                    }
                                }
                            }

                            // Guard all non-outward cross-cell zombie snaps (including dist <= MaxAsyncNudgeCells)
                            // so async alignment never drops zombies into or teleports them across walls/buildings/terrain.
                            if (!allowCrossWallOutward && dist <= MaxAsyncZombieSnapCells)
                            {
                                bool sameCell = (int)Math.Floor(curPos.X) == (int)Math.Floor(nx)
                                    && (int)Math.Floor(curPos.Y) == (int)Math.Floor(ny);
                                if (!sameCell && (!PlayerDefenseCoarseGrid.IsZombieFallbackCellWalkable(nx, ny, nCells)
                                    || !PlayerDefenseCoarseGrid.IsZombieSnapSegmentClear(
                                        curPos.X, curPos.Y, nx, ny, nCells, PlayerDefenseCoarseGrid.ZombieSolidTerrainAndWallMask)))
                                {
                                    if (!hasCurDist && dist >= CrossWallBlockedFavorKillMinCells)
                                        hasCurDist = defenseGrid.TryGetMinDistSqToPlayer(curPos.X, curPos.Y, out distSqC);
                                    bool curNearPlayer = hasCurDist && distSqC <= PlayerDefenseCoarseGrid.MaxSafeRadiusSq;
                                    bool nearAnyDefense = targetNearPlayer || curNearPlayer;

                                    // If a non-Boss zombie stays trapped across a wall/obstacle inside the defense zone
                                    // for >= 2 consecutive epochs at >= 2.5 cells, resolve it via player-favorable kill
                                    // instead of letting cross-wall stragglers pin NearD2/MaxDelta into a full reload.
                                    bool killedBlocked = false;
                                    if (nearAnyDefense && dist >= CrossWallBlockedFavorKillMinCells
                                        && idNotShifted && item.ApplyCorrection
                                        && !GameBridge.IsBossZombieType(e.GetType()))
                                    {
                                        if (_crossWallBlockedStreak.Count > 1024)
                                            _crossWallBlockedStreak.Clear();
                                        int blockedStreak = (_crossWallBlockedStreak.TryGetValue(e.ID, out int prevBlocked) ? prevBlocked : 0) + 1;
                                        if (blockedStreak >= CrossWallBlockedFavorKillStreak)
                                        {
                                            _crossWallBlockedStreak.Remove(e.ID);
                                            _lastEntityPosCorrectedTick[e.ID] = liveSimTick;
                                            MarkZombieKilledRemotely(e.ID);
                                            if (GameBridge.TryCorrectLife(e, 0, forceKill: true))
                                                defenseZoneKillsApplied++;
                                            (localDefenseKilledIds ?? (localDefenseKilledIds = new HashSet<ulong>())).Add(e.ID);
                                            var fkList = item.FavorKillZombiesForHost ?? (item.FavorKillZombiesForHost = new List<ulong>(16));
                                            if (fkList.Count < MaxFavorKillsPerEpoch && !fkList.Contains(e.ID))
                                                fkList.Add(e.ID);
                                            killedBlocked = true;
                                        }
                                        else
                                        {
                                            _crossWallBlockedStreak[e.ID] = blockedStreak;
                                        }
                                    }

                                    if (!killedBlocked
                                        && dist > 1.5f && targetNearPlayer && idNotShifted && item.ApplyCorrection
                                        && (!hasCurDist || distSqC > distSqH)
                                        && PlayerDefenseCoarseGrid.IsZombieFallbackCellWalkable(curPos.X, curPos.Y, nCells))
                                    {
                                        float safeX = LockstepClock.QuantizeCoord(Math.Max(0.5f, Math.Min(maxCoord, curPos.X)));
                                        float safeY = LockstepClock.QuantizeCoord(Math.Max(0.5f, Math.Min(maxCoord, curPos.Y)));
                                        _lastEntityPosCorrectedTick[e.ID] = liveSimTick;
                                        if (favorKeepFarFixes == null)
                                            favorKeepFarFixes = new List<ZombieFavorKeepFarFix>(16);
                                        if (favorKeepFarFixes.Count < MaxFavorKeepFarPerEpoch)
                                            favorKeepFarFixes.Add(new ZombieFavorKeepFarFix { Id = e.ID, X = safeX, Y = safeY });
                                        favorFarKept++;
                                    }
                                    continue;
                                }
                            }
                        }
                        else if (!GameBridge.TryFindSafeAsyncPlayerSnapTarget(e, ref nx, ref ny, nCells, e.Position.X, e.Position.Y, d.Dx, d.Dy))
                        {
                            continue;
                        }

                        if (_crossWallBlockedStreak.Count > 0)
                            _crossWallBlockedStreak.Remove(e.ID);

                        float actualDx = nx - e.Position.X;
                        float actualDy = ny - e.Position.Y;
                        Point prevCell = e.Cell;
                        var newPos = new PointF(nx, ny);
                        bool isParkedKin = isZombie && SwarmAlgorithmicOptManager.IsKinematicBodyParked(e);
                        bool isDormantOffMap = isZombie && ZombieSimulationLodManager.IsDormantBodyParkedOffMap(e);
                        bool skipBodyPhysWrite = isParkedKin || isDormantOffMap;
                        bool clearZombiePath = dist >= ZombiePathClearSnapCells;
                        bool unparkForLargeSnap = dist >= 2.0f;
                        if (isParkedKin && unparkForLargeSnap)
                        {
                            // Large jump/teleport on an M6-parked zombie: stage unpark so the physics thread
                            // switches Static -> Dynamic and restores body.PhysicPosition from e.Position cleanly.
                            SwarmAlgorithmicOptManager.UnparkKinematicBody(e);
                        }
                        if (isDormantOffMap && unparkForLargeSnap)
                        {
                            ZombieSimulationLodManager.WakeDormantEntity(e);
                        }
                        e.LastPosition = newPos;
                        e.Position = newPos;
                        var body = e.Body;
                        if (body != null && body.Handle != IntPtr.Zero)
                        {
                            body.LastPositionComputed = newPos;
                            body.PositionComputed = newPos;
                            if (!skipBodyPhysWrite)
                                body.PhysicPosition = newPos;
                        }
                        if (!isZombie)
                            GameBridge.ResetMovablePathAfterAsyncTeleport(e, zeroVelocity: dist >= 1.5f, snapDx: actualDx, snapDy: actualDy);
                        else if (dist >= 1.5f || clearZombiePath)
                            GameBridge.ResetZombieJumpAndVelocityAfterTeleport(e, clearPath: clearZombiePath);
                        if (isZombie && (dist > MaxAsyncNudgeCells
                            || e.Cell != prevCell
                            || (e.SceneObject != null && (!e.SceneObject.Visible || e.SceneObject.Opacity < 0.01f))))
                        {
                            GameBridge.RefreshEntityFogVisibility(e);
                        }
                        _lastEntityPosCorrectedTick[e.ID] = liveSimTick;
                        if (dist <= MaxAsyncNudgeCells)
                            RenderVisualInterpolationPatch.RecordVisualSnapOffset(e.ID, -actualDx, -actualDy);
                        if (item.TargetFixes != null && item.TargetFixes.TryGetValue(e.ID, out var snappedTf)
                            && (item.CollidedIds == null || !item.CollidedIds.Contains(snappedTf.TargetEntityId)))
                        {
                            // Never overwrite CMovable.TargetPosition on player units (!isZombie): player move/attack/patrol
                            // orders are driven deterministically by NetCommand + CRallyPoint, and writing a stale or null
                            // TargetPosition causes BHSoldier to abort active movement back to Stop.
                            if (GameBridge.TryAlignEntityCombatAndMoveTarget(
                                    e,
                                    snappedTf.TargetEntityId,
                                    snappedTf.MoveX,
                                    snappedTf.MoveY,
                                    alignMoveTarget: isZombie))
                                targetAligned++;
                            if (targetAlignedIds == null) targetAlignedIds = new HashSet<ulong>();
                            targetAlignedIds.Add(e.ID);
                        }
                        else if (item.HasTargetFixesPayload && isZombie && dist >= 2.5f)
                        {
                            // Host omits idle zombies (tgt==0 && NaN move) from TargetFixes; clear stale Client aggro.
                            if (GameBridge.TryAlignEntityCombatAndMoveTarget(e, 0UL, float.NaN, float.NaN, alignMoveTarget: true, onlyIfLocalIdle: false))
                                targetAligned++;
                        }
                        appliedCount++;
                    }
                }

                // Phase 3A: Align combat targets for non-snapped dynamic entities where Host holds
                // an active TargetEntityId != 0UL, plus macro-destination (>= 16 cells, e.g. different
                // CommandCenters after base infection/repair) alignment for idle AttackCommandCenter zombies
                // in Multi-Faction mode. Never overwrite sub-threshold waypoints here (alignMoveTarget: false
                // on normal targets), avoiding path-clearing churn on drifting units.
                if (item.TargetFixes != null && item.TargetFixes.Count > 0 && game != null)
                {
                    foreach (var kv in item.TargetFixes)
                    {
                        if (targetAlignedIds != null && targetAlignedIds.Contains(kv.Key)) continue;
                        bool macroZombieOnly = kv.Value.TargetEntityId == 0UL;
                        if (macroZombieOnly && (!isMultiActive
                            || float.IsNaN(kv.Value.MoveX) || float.IsNaN(kv.Value.MoveY)
                            || float.IsInfinity(kv.Value.MoveX) || float.IsInfinity(kv.Value.MoveY)))
                            continue;
                        if (item.CollidedIds != null && (item.CollidedIds.Contains(kv.Key) || (!macroZombieOnly && item.CollidedIds.Contains(kv.Value.TargetEntityId))))
                            continue;
                        if (IsEntityWithinPosRealignCooldown(kv.Key, liveSimTick, EntityPosRealignCooldownTicks))
                            continue;

                        bool posDrifted = item.DriftedPosIds15 != null && item.DriftedPosIds15.Contains(kv.Key);
                        DXEntity e = game.GetEntityByID(kv.Key);
                        if (e == null || e.Disposed || e.PhysicalType != DXBodyType.Dynamic) continue;
                        bool isZombieEnt = GameBridge.IsZombieType(e.GetType());
                        if (macroZombieOnly)
                        {
                            if (!isZombieEnt || !GameBridge.GetUnitAttackCommandCenter(e))
                                continue;
                            if (GameBridge.ShouldAlignMacroZombieDestination(e, kv.Value.MoveX, kv.Value.MoveY, minDistCells: 16.0f)
                                && GameBridge.TryAlignEntityCombatAndMoveTarget(
                                    e,
                                    0UL,
                                    kv.Value.MoveX,
                                    kv.Value.MoveY,
                                    alignMoveTarget: true,
                                    onlyIfLocalIdle: true))
                            {
                                targetAligned++;
                            }
                            continue;
                        }
                        if (!isZombieEnt)
                        {
                            if (GameBridge.HasInsideBuildingComponent(e))
                                continue;
                            if (HasUnitOrderSinceTick(e.ID, item.Tick, liveSimTick))
                                continue;
                            if (IsControllerUnitPosSyncActive)
                            {
                                byte ctrlOwner = ResolveEffectiveControllerOwner(e, out _);
                                bool allyStreamFresh = ctrlOwner > 1
                                    && ctrlOwner < _lastPeerFactionUnitPosRecvTick.Length
                                    && IsFactionSlotOnline(ctrlOwner)
                                    && _lastPeerFactionUnitPosRecvTick[ctrlOwner] >= 0
                                    && (liveSimTick - _lastPeerFactionUnitPosRecvTick[ctrlOwner]) <= 180;
                                if (ctrlOwner == localPid || allyStreamFresh)
                                    continue;
                            }
                        }
                        if (TryGetActiveUnitOwner(e.ID, liveSimTick, e, out byte ownerId) && ownerId == localPid)
                            continue;
                        if (GameBridge.TryAlignEntityCombatAndMoveTarget(
                                e,
                                kv.Value.TargetEntityId,
                                kv.Value.MoveX,
                                kv.Value.MoveY,
                                alignMoveTarget: false,
                                onlyIfLocalIdle: !posDrifted))
                            targetAligned++;
                    }
                }

                int lifeApplied = 0, killsApplied = defenseZoneKillsApplied, stragglerKillsApplied = 0, extraCausalUnitsPruned = 0;
                if (item.ApplyCorrection && item.LifeFixes != null && game != null)
                {
                    for (int i = 0; i < item.LifeFixes.Count; i++)
                    {
                        var lf = item.LifeFixes[i];
                        bool isVerifiedZombieCleanup = lf.Kill && lf.Delta == 0 && lf.ExpectedTeamFilter == 2;
                        bool isVerifiedCausalDynamicPrune = lf.Kill && lf.Delta == 0 && lf.ExpectedTeamFilter == 1 && LockstepClock.IsCausalScopedGuid(lf.Id);
                        if (!isVerifiedZombieCleanup && !isVerifiedCausalDynamicPrune && item.CollidedIds != null && item.CollidedIds.Contains(lf.Id)) continue;
                        if (localDefenseKilledIds != null && localDefenseKilledIds.Contains(lf.Id)) continue;
                        DXEntity e = game.GetEntityByID(lf.Id);
                        if (e == null || e.Disposed) continue;
                        Type et = e.GetType();
                        if (isVerifiedCausalDynamicPrune)
                        {
                            if (e.PhysicalType != DXBodyType.Dynamic || GameBridge.IsZombieType(et) || GameBridge.IsStructureType(et))
                                continue;
                            if (HasUnitOrderSinceTick(e.ID, item.Tick, liveSimTick))
                                continue;
                            e.Dispose();
                            GameBridge.FlushStartFramePostMethods();
                            killsApplied++;
                            stragglerKillsApplied++;
                            extraCausalUnitsPruned++;
                            continue;
                        }
                        // Unscoped missing-on-Host kills (Delta==0) remain strictly limited to zombies.
                        if (lf.Kill && lf.Delta == 0 && !GameBridge.IsZombieType(et)) continue;
                        if (lf.ExpectedTeamFilter == 1 && (e.PhysicalType != DXBodyType.Dynamic || GameBridge.IsZombieType(et))) continue;
                        if (lf.ExpectedTeamFilter == 2 && (e.PhysicalType != DXBodyType.Dynamic || !GameBridge.IsZombieType(et))) continue;
                        if (lf.ExpectedTeamFilter == 3 && !GameBridge.IsStructureType(et)) continue;
                        if (lf.ExpectedTeamFilter == 4 && (e.PhysicalType == DXBodyType.Dynamic || GameBridge.IsStructureType(et))) continue;
                        if (lf.Kill && GameBridge.IsZombieType(et))
                            MarkZombieKilledRemotely(e.ID);
                        if (GameBridge.TryCorrectLife(e, lf.Delta, lf.Kill))
                        {
                            if (lf.Kill)
                            {
                                killsApplied++;
                                if (isVerifiedZombieCleanup) stragglerKillsApplied++;
                            }
                            else lifeApplied++;
                        }
                    }
                    if (extraCausalUnitsPruned > 0)
                    {
                        if (isMultiActive)
                            FactionContextManager.RecalculateAllFactions();
                        else
                            GameBridge.CallLevelStateRecalculate();
                    }
                }
                int unresolvedMissingOnHost = Math.Max(0, item.MissingOnHost - stragglerKillsApplied);

                DXEntity maxEnt = item.MaxDeltaEntityId != 0 ? game?.GetEntityByID(item.MaxDeltaEntityId) : null;
                string maxType = maxEnt != null ? maxEnt.GetType().Name : "None";
                float onsetThreshold = (ModLogger.IsVerbose && !item.ApplyCorrection) ? 0.0001f : 0.05f;
                if (!_driftOnsetLogged && item.MaxDelta >= onsetThreshold && maxEnt != null)
                {
                    _driftOnsetLogged = true;
                    ModLogger.Info($"[DriftOnset] First observed pos drift at Tick={item.Tick}: EntityId={item.MaxDeltaEntityId}, Type={maxType}, Pos=({maxEnt.Position.X:F3},{maxEnt.Position.Y:F3}), MaxDelta={item.MaxDelta:F4}, Drifted001={item.Drifted001}, Rms={item.RmsDelta:F4}");
                }

                double alignNow = DXHelper_Environment.Ticks;
                bool notableAlign = killsApplied > 0 || lifeApplied > 0 || favorFarKept > 0
                    || (item.FavorKillZombiesForHost != null && item.FavorKillZombiesForHost.Count > 0)
                    || item.IdTypeCollisions > 0 || item.SuspectedIdShiftCount > 0
                    || unresolvedMissingOnClient >= 5 || unresolvedMissingOnHost >= 5
                    || item.MaxDelta >= 2.0f || item.ExceededThreshold
                    || ModLogger.IsVerbose;
                if (notableAlign || targetAligned > 0 || alignNow < _lastAsyncPosAlignLogMs || (alignNow - _lastAsyncPosAlignLogMs) >= PosAlignLogIntervalMs)
                {
                    _lastAsyncPosAlignLogMs = alignNow;
                    int favorKillCount = item.FavorKillZombiesForHost != null ? item.FavorKillZombiesForHost.Count : 0;
                    string idColSuffix = (item.IdTypeCollisions > 0 || item.SuspectedIdShiftCount > 0)
                        ? $" IdCol={item.IdTypeCollisions}/{item.SuspectedIdShiftCount}"
                        : string.Empty;
                    ModLogger.Info(
                        $"[AsyncPosAlign] Tick={item.Tick} Apply={item.ApplyCorrection}(pos={(item.ApplyPosCorrection ? 1 : 0)}:{appliedCount}/{item.ComparedCount}, selfProt={protectedSelfOwned}, favorFar={favorFarKept}, tgt={targetAligned}) " +
                        $"Drifted(>0.001={item.Drifted001}, >0.01={item.Drifted01}, >0.1={item.Drifted1}, >0.5={item.Drifted5}) " +
                        $"MaxDelta={item.MaxDelta:F4} Rms={item.RmsDelta:F4} MaxType={maxType} Exceeded={item.ExceededThreshold} " +
                        $"LifeDiff={item.LifeDiffCount} LifeFix={lifeApplied} Kills={killsApplied} FavorKills={favorKillCount} MissingOnHost={unresolvedMissingOnHost} MissingOnClient={unresolvedMissingOnClient}{idColSuffix}");
                }

                Transport.SendToPeer(1, SendChannel.ReliableOrdered, PacketType.PosDriftStatsReport, w =>
                {
                    w.Write(item.Tick);
                    w.Write(item.ApplyCorrection);
                    w.Write(appliedCount);
                    w.Write(item.ComparedCount);
                    w.Write(item.Drifted001);
                    w.Write(item.Drifted01);
                    w.Write(item.Drifted1);
                    w.Write(item.Drifted5);
                    w.Write(item.MaxDelta);
                    w.Write(item.RmsDelta);
                    w.Write(item.ExceededThreshold);
                    w.Write(maxType ?? "Unknown");
                    w.Write(item.LifeDiffCount);
                    w.Write(lifeApplied);
                    w.Write(killsApplied);
                    w.Write(unresolvedMissingOnHost);
                    w.Write(unresolvedMissingOnClient);
                    w.Write(item.BaselineAckSeq);
                    ushort fkCount = (ushort)(item.FavorKillZombiesForHost != null ? Math.Min(MaxFavorKillsPerEpoch, item.FavorKillZombiesForHost.Count) : 0);
                    w.Write(fkCount);
                    for (int fi = 0; fi < fkCount; fi++)
                        w.Write(item.FavorKillZombiesForHost[fi]);
                    ushort fpCount = (ushort)(favorKeepFarFixes != null ? Math.Min(MaxFavorKeepFarPerEpoch, favorKeepFarFixes.Count) : 0);
                    w.Write(fpCount);
                    for (int fi = 0; fi < fpCount; fi++)
                    {
                        var ff = favorKeepFarFixes[fi];
                        w.Write(ff.Id);
                        w.Write(ff.X);
                        w.Write(ff.Y);
                    }
                    w.Write(item.IdTypeCollisions);
                    w.Write(item.SuspectedIdShiftCount);
                    w.Write(item.NearPlayerCompared);
                    w.Write(item.NearPlayerDrifted5);
                    w.Write(item.NearPlayerRms);
                    int unresolvedNonZMissing = Math.Max(0, item.MissingNonZombieOnClient - structBuilt - dynSpawned);
                    w.Write(unresolvedNonZMissing);
                    w.Write((byte)Math.Min(255, unalignedBossCount));
                    w.Write((byte)Math.Min(255, structInfFixed));
                    w.Write(item.NearPlayerDrifted2);
                });
            }

            PlayerDefenseCoarseGrid hostDefenseGrid = null;
            while (_incomingZombieFavorAlignQueue.TryDequeue(out var favor))
            {
                if (favor.Generation != curGen || Transport == null || !Transport.IsHost) continue;
                if (!EnableAsyncPosAlign) continue;
                var game = DXGame.Current;
                if (game == null) continue;

                int curTick = game.IAIterationInt;
                int curGameTimeMs = game.GameTimeInt;
                int nCells = DXWorldGrid.NCells;
                float maxCoord = nCells > 1 ? nCells - 0.5f : 10000f;
                int hostFavorKills = 0;
                int hostFavorMoves = 0;

                if (favor.KillZombieIds != null && favor.KillZombieIds.Count > 0)
                {
                    for (int i = 0; i < favor.KillZombieIds.Count; i++)
                    {
                        DXEntity e = game.GetEntityByID(favor.KillZombieIds[i]);
                        if (e == null || e.Disposed || !GameBridge.IsZombieType(e.GetType())) continue;
                        MarkZombieKilledRemotely(e.ID);
                        if (GameBridge.TryCorrectLife(e, 0, forceKill: true))
                            hostFavorKills++;
                    }
                }

                if (favor.KeepFarFixes != null && favor.KeepFarFixes.Count > 0)
                {
                    if (hostDefenseGrid == null)
                        hostDefenseGrid = new PlayerDefenseCoarseGrid(game, nCells);
                    for (int i = 0; i < favor.KeepFarFixes.Count; i++)
                    {
                        var ff = favor.KeepFarFixes[i];
                        if (_lastEntityPosCorrectedTick.TryGetValue(ff.Id, out int prevTick))
                        {
                            int elapsed = curTick - prevTick;
                            if (elapsed >= 0 && elapsed < EntityPosRealignCooldownTicks)
                                continue;
                        }

                        DXEntity e = game.GetEntityByID(ff.Id);
                        if (e == null || e.Disposed || e.PhysicalType != DXBodyType.Dynamic) continue;
                        Type eType = e.GetType();
                        if (!GameBridge.IsZombieType(eType)) continue;
                        bool isBoss = GameBridge.IsBossZombieType(eType);

                        float nx = LockstepClock.QuantizeCoord(Math.Max(0.5f, Math.Min(maxCoord, ff.X)));
                        float ny = LockstepClock.QuantizeCoord(Math.Max(0.5f, Math.Min(maxCoord, ff.Y)));
                        bool hasHostCurDist = hostDefenseGrid.TryGetMinDistSqToPlayer(e.Position.X, e.Position.Y, out float curDistSq);
                        bool targetWalkable = PlayerDefenseCoarseGrid.IsZombieFallbackCellWalkable(nx, ny, nCells);

                        float dx = nx - e.Position.X;
                        float dy = ny - e.Position.Y;
                        float dist = (float)Math.Sqrt(dx * dx + dy * dy);
                        if (GameBridge.IsZombieMidJump(e) && dist < 4.0f)
                            continue;

                        bool isEngaged = !isBoss && GameBridge.IsZombieEngagedOrDamaged(e, curGameTimeMs);
                        float minOutwardDist = ComputeHostFavorMinOutwardDist(
                            isBoss,
                            isEngaged,
                            hasHostCurDist ? curDistSq : float.MaxValue);
                        float maxKeepFarDist = isBoss ? MaxWildernessZombieSnapCells : MaxAsyncZombieSnapCells;
                        bool canMoveOutward = targetWalkable
                            && dist >= minOutwardDist
                            && dist <= maxKeepFarDist
                            && hasHostCurDist
                            && (!hostDefenseGrid.TryGetMinDistSqToPlayer(nx, ny, out float targetDistSq) || targetDistSq > curDistSq);

                        if (canMoveOutward)
                        {
                            float actualDx = nx - e.Position.X;
                            float actualDy = ny - e.Position.Y;
                            Point prevCell = e.Cell;
                            var newPos = new PointF(nx, ny);
                            e.LastPosition = newPos;
                            e.Position = newPos;
                            var body = e.Body;
                            if (body != null && body.Handle != IntPtr.Zero)
                            {
                                body.LastPositionComputed = newPos;
                                body.PositionComputed = newPos;
                                body.PhysicPosition = newPos;
                            }
                            GameBridge.ResetZombieJumpAndVelocityAfterTeleport(e);
                            // Clear stale Host aggro/move target inside the player base so a pulled-out
                            // Harpy/zombie does not immediately jump right back over the wall.
                            GameBridge.TryAlignEntityCombatAndMoveTarget(e, 0UL, float.NaN, float.NaN, alignMoveTarget: true, onlyIfLocalIdle: false);
                            if (dist > MaxAsyncNudgeCells || e.Cell != prevCell)
                                GameBridge.RefreshEntityFogVisibility(e);
                            _lastEntityPosCorrectedTick[e.ID] = curTick;
                            if (dist <= 3.5f)
                                RenderVisualInterpolationPatch.RecordVisualSnapOffset(e.ID, -actualDx, -actualDy);
                            hostFavorMoves++;
                        }
                        else if (!isBoss && dist > MaxAsyncNudgeCells && hasHostCurDist && curDistSq <= PlayerDefenseCoarseGrid.MaxSafeRadiusSq)
                        {
                            MarkZombieKilledRemotely(e.ID);
                            if (GameBridge.TryCorrectLife(e, 0, forceKill: true))
                                hostFavorKills++;
                        }
                    }
                }

                if (hostFavorKills > 0 || hostFavorMoves > 0)
                    ModLogger.Info($"[ZombieFavorAlign] Applied from P{favor.SenderPlayerId} Tick={favor.Tick}: favorKills={hostFavorKills}, favorFar={hostFavorMoves}");
            }

            DrainWorldTriggerQueue(curGen);
            DrainClientZombieKillQueue(curGen);
            DrainFactionUnitPosQueue(curGen);
            DrainHostBossFastSyncQueue(curGen);

            while (_incomingReverseAlignQueue.TryDequeue(out var rev))
            {
                if (!EnableReverseUnitAlign || rev.Generation != curGen || Transport == null || !Transport.IsHost) continue;
                if (!EnableAsyncPosAlign || rev.Units == null || rev.Units.Count == 0) continue;
                if (!_tickPosCache.TryGetValue(rev.Tick, out var hostSamples) || hostSamples == null || hostSamples.Count == 0)
                    continue;

                var game = DXGame.Current;
                if (game == null) continue;
                int curTick = game.IAIterationInt;
                int curGameTimeMs = game.GameTimeInt;
                int nCells = DXWorldGrid.NCells;
                float maxCoord = nCells > 1 ? nCells - 0.5f : 10000f;
                int applied = 0;

                var revMap = new Dictionary<ulong, OwnedUnitPosSample>(rev.Units.Count);
                for (int i = 0; i < rev.Units.Count; i++)
                    revMap[rev.Units[i].Id] = rev.Units[i];

                for (int i = 0; i < hostSamples.Count; i++)
                {
                    var hs = hostSamples[i];
                    if (!hs.IsDynamic || !revMap.TryGetValue(hs.Id, out var u))
                        continue;

                    if (IsEntityWithinPosRealignCooldown(u.Id, curTick, EntityPosRealignCooldownTicks))
                        continue;

                    DXEntity e = game.GetEntityByID(u.Id);
                    if (e == null || e.Disposed || e.PhysicalType != DXBodyType.Dynamic) continue;
                    if (HasUnitOrderSinceTick(e.ID, rev.Tick, curTick))
                        continue;
                    if (!TryGetActiveUnitOwner(e.ID, curTick, e, out byte ownerId) || ownerId != rev.SenderPlayerId)
                        continue;

                    // Compare same-tick epoch samples (u@rev.Tick vs hs@rev.Tick) to eliminate tick-phase skew.
                    float dx = u.X - hs.X;
                    float dy = u.Y - hs.Y;
                    float dist = (float)Math.Sqrt(dx * dx + dy * dy);
                    if (dist < ReverseAlignMinThreshold || dist > MaxAsyncTeleportCells) continue;

                    float damping = dist < 2.2f ? 0.65f : 1.0f;
                    if (!TryApplySafePlayerUnitSnap(e, dx, dy, dist, damping, nCells, maxCoord, resetPath: true, zeroVelocity: dist >= 1.5f))
                        continue;
                    _lastEntityPosCorrectedTick[e.ID] = curTick;
                    applied++;
                }

                if (applied > 0)
                    ModLogger.Info($"[AsyncReverseAlign] Client({rev.SenderPlayerId}) Tick={rev.Tick} applied={applied}/{rev.Units.Count}");
            }
        }

        private static bool TryApplySafePlayerUnitSnap(
            DXEntity e,
            float dx,
            float dy,
            float dist,
            float damping,
            int nCells,
            float maxCoord,
            bool resetPath,
            bool zeroVelocity)
        {
            if (e == null || e.Disposed || GameBridge.HasInsideBuildingComponent(e))
                return false;
            float nx = LockstepClock.QuantizeCoord(Math.Max(0.5f, Math.Min(maxCoord, e.Position.X + dx * damping)));
            float ny = LockstepClock.QuantizeCoord(Math.Max(0.5f, Math.Min(maxCoord, e.Position.Y + dy * damping)));
            if (float.IsNaN(nx) || float.IsInfinity(nx) || float.IsNaN(ny) || float.IsInfinity(ny))
                return false;

            if (!GameBridge.TryFindSafeAsyncPlayerSnapTarget(e, ref nx, ref ny, nCells, e.Position.X, e.Position.Y, dx, dy))
                return false;

            float actualDx = nx - e.Position.X;
            float actualDy = ny - e.Position.Y;
            var newPos = new PointF(nx, ny);
            e.LastPosition = newPos;
            e.Position = newPos;
            var body = e.Body;
            if (body != null && body.Handle != IntPtr.Zero)
            {
                body.LastPositionComputed = newPos;
                body.PositionComputed = newPos;
                body.PhysicPosition = newPos;
            }
            if (resetPath)
                GameBridge.ResetMovablePathAfterAsyncTeleport(e, zeroVelocity: zeroVelocity, snapDx: actualDx, snapDy: actualDy);
            if (dist <= MaxAsyncNudgeCells)
                RenderVisualInterpolationPatch.RecordVisualSnapOffset(e.ID, -actualDx, -actualDy);
            return true;
        }

        private static void MarkZombieKilledRemotely(ulong id)
        {
            if (id == 0UL) return;
            lock (_zombieKillSync)
            {
                if (_remotelyKilledZombieIdSet.Add(id))
                {
                    _remotelyKilledZombieIdOrder.Enqueue(id);
                    while (_remotelyKilledZombieIdOrder.Count > MaxRemoteZombieKillMemory)
                    {
                        ulong oldest = _remotelyKilledZombieIdOrder.Dequeue();
                        _remotelyKilledZombieIdSet.Remove(oldest);
                    }
                }
            }
        }

        private static void DrainHostBossFastSyncQueue(int curGen)
        {
            if (Transport == null || Transport.IsHost || !EnableAsyncPosAlign || IsStrictMode)
            {
                while (_incomingHostBossSyncQueue.TryDequeue(out _)) { }
                _deferredHostBossSync = null;
                return;
            }

            var game = DXGame.Current;
            if (game == null) return;
            int curTick = game.IAIterationInt;

            while (_incomingHostBossSyncQueue.TryDequeue(out var msg))
            {
                if (msg.Generation != curGen || msg.Bosses == null || msg.Bosses.Count == 0)
                    continue;
                if (_deferredHostBossSync != null && _deferredHostBossSync.Tick > msg.Tick)
                    continue;
                _deferredHostBossSync = msg;
            }

            var pkt = _deferredHostBossSync;
            if (pkt == null) return;
            if (pkt.Generation != curGen)
            {
                _deferredHostBossSync = null;
                return;
            }
            if (curTick < pkt.Tick || (curTick == pkt.Tick && !_bossPosHistory.ContainsKey(pkt.Tick)))
            {
                if (pkt.Tick - curTick > 180)
                    _deferredHostBossSync = null;
                return;
            }

            _deferredHostBossSync = null;
            if (curTick - pkt.Tick > 240)
                return;

            bool hasSameTickHist = _bossPosHistory.TryGetValue(pkt.Tick, out var localAtTick);
            if (!hasSameTickHist && curTick - pkt.Tick > 4)
                return;

            int nCells = DXWorldGrid.NCells;
            float maxCoord = nCells > 1 ? nCells - 0.5f : 10000f;
            PlayerDefenseCoarseGrid defenseGrid = null;

            for (int i = 0; i < pkt.Bosses.Count; i++)
            {
                var b = pkt.Bosses[i];
                DXEntity e = game.GetEntityByID(b.Id);
                if (e == null || e.Disposed || !GameBridge.IsBossZombieType(e.GetType()))
                    continue;

                if (b.Life <= 0)
                {
                    if (GameBridge.IsEntityAlive(e))
                    {
                        MarkZombieKilledRemotely(e.ID);
                        GameBridge.TryCorrectLife(e, 0, forceKill: true);
                    }
                    continue;
                }

                BossHistEntry histEntry = default(BossHistEntry);
                bool hasEntityHist = hasSameTickHist && localAtTick.TryGetValue(b.Id, out histEntry);

                int curLife = GameBridge.GetLifeValue(e);
                if (hasEntityHist && curLife > 0 && histEntry.Life > 0 && histEntry.Life != b.Life)
                {
                    int lifeDelta = b.Life - histEntry.Life;
                    if (GameBridge.TryCorrectLife(e, lifeDelta, forceKill: false))
                    {
                        // Propagate applied HP delta into recorded Boss snapshots >= pkt.Tick so subsequent
                        // 15-tick BossFastSync packets cannot double/triple-apply the same damage delta.
                        foreach (var hkv in _bossPosHistory)
                        {
                            if (hkv.Key >= pkt.Tick && hkv.Value != null && hkv.Value.TryGetValue(b.Id, out var he))
                            {
                                he.Life = Math.Max(0, he.Life + lifeDelta);
                                hkv.Value[b.Id] = he;
                            }
                        }
                    }
                }

                float refX, refY;
                if (hasEntityHist)
                {
                    refX = histEntry.Pos.X;
                    refY = histEntry.Pos.Y;
                }
                else
                {
                    refX = e.Position.X;
                    refY = e.Position.Y;
                }

                float dx = b.X - refX;
                float dy = b.Y - refY;
                float dist = (float)Math.Sqrt(dx * dx + dy * dy);

                GameBridge.GetZombieAggroSignature(e, out bool localAlerted);
                GameBridge.GetEntityCombatAndMoveTargets(e, out ulong localTgtId, out _, out _);
                bool tgtDrift = hasEntityHist
                    ? (b.IsAlerted != histEntry.IsAlerted || b.TargetEntityId != histEntry.TargetEntityId)
                    : (b.IsAlerted && !localAlerted);
                if (tgtDrift || dist >= BossFastAlignDeadzoneCells)
                {
                    GameBridge.TryAlignEntityCombatAndMoveTarget(
                        e,
                        b.TargetEntityId,
                        b.MoveX,
                        b.MoveY,
                        alignMoveTarget: true,
                        onlyIfLocalIdle: false);
                }

                if (dist < BossFastAlignDeadzoneCells || dist > MaxWildernessZombieSnapCells)
                    continue;

                float damping = dist < 1.5f ? 0.85f : 1.0f;
                float nx = LockstepClock.QuantizeCoord(Math.Max(0.5f, Math.Min(maxCoord, e.Position.X + dx * damping)));
                float ny = LockstepClock.QuantizeCoord(Math.Max(0.5f, Math.Min(maxCoord, e.Position.Y + dy * damping)));
                if (float.IsNaN(nx) || float.IsInfinity(nx) || float.IsNaN(ny) || float.IsInfinity(ny))
                    continue;

                // Block >8-cell cross-map sudden teleports straight into the 18.5-cell defense zone, while allowing
                // continuous <=8-cell inward crowd-barge tracking for Bosses already near the battlefront so Giants/Mutants
                // never stall behind a small-zombie crowd while Host's Boss is already smashing the wall.
                // Always prevent cross-cell snaps from landing in or leaping straight through walls/buildings/terrain
                // unless strictly pulling a falsely-inside Boss back outward away from the base.
                PointF curBossPos = e.Position;
                bool bossSameCell = (int)Math.Floor(curBossPos.X) == (int)Math.Floor(nx)
                    && (int)Math.Floor(curBossPos.Y) == (int)Math.Floor(ny);
                bool bossOutwardPull = false;
                if (dist > MaxAsyncNudgeCells)
                {
                    if (defenseGrid == null)
                        defenseGrid = new PlayerDefenseCoarseGrid(game, nCells);
                    bool tgtNear = defenseGrid.TryGetMinDistSqToPlayer(nx, ny, out float dSqH)
                        && dSqH <= PlayerDefenseCoarseGrid.MaxSafeRadiusSq;
                    float dSqC = float.MaxValue;
                    bool curNear = tgtNear
                        && defenseGrid.TryGetMinDistSqToPlayer(curBossPos.X, curBossPos.Y, out dSqC)
                        && dSqC <= PlayerDefenseCoarseGrid.MaxSafeRadiusSq;
                    if (tgtNear)
                    {
                        bool allowInwardCrowdBarge = curNear && dist <= Patches.WorldSpawnScheduler.MaxBossMeleeBargeCells;
                        if (!allowInwardCrowdBarge && (!curNear || dSqH < dSqC))
                            continue;
                        if (curNear && dSqH > dSqC)
                            bossOutwardPull = true;
                    }
                    if (!PlayerDefenseCoarseGrid.IsZombieFallbackCellWalkable(nx, ny, nCells))
                        continue;
                }
                else if (!bossSameCell)
                {
                    if (defenseGrid == null)
                        defenseGrid = new PlayerDefenseCoarseGrid(game, nCells);
                    if (defenseGrid.TryGetMinDistSqToPlayer(nx, ny, out float dSqH)
                        && defenseGrid.TryGetMinDistSqToPlayer(curBossPos.X, curBossPos.Y, out float dSqC)
                        && dSqC <= PlayerDefenseCoarseGrid.MaxSafeRadiusSq
                        && dSqH > dSqC
                        && (Math.Sqrt(dSqH) - Math.Sqrt(dSqC)) >= 4.0)
                    {
                        bossOutwardPull = true;
                    }
                    if (!PlayerDefenseCoarseGrid.IsZombieFallbackCellWalkable(nx, ny, nCells))
                        continue;
                }

                if (!bossSameCell && !bossOutwardPull
                    && !PlayerDefenseCoarseGrid.IsZombieSnapSegmentClear(
                        curBossPos.X, curBossPos.Y, nx, ny, nCells, PlayerDefenseCoarseGrid.ZombieSolidTerrainAndWallMask))
                {
                    continue;
                }

                float actualDx = nx - e.Position.X;
                float actualDy = ny - e.Position.Y;
                Point prevCell = e.Cell;
                var newPos = new PointF(nx, ny);
                e.LastPosition = newPos;
                e.Position = newPos;
                var body = e.Body;
                if (body != null && body.Handle != IntPtr.Zero)
                {
                    body.LastPositionComputed = newPos;
                    body.PositionComputed = newPos;
                    body.PhysicPosition = newPos;
                }
                if (dist >= 1.5f)
                    GameBridge.ResetZombieJumpAndVelocityAfterTeleport(e);
                if (dist > MaxAsyncNudgeCells || e.Cell != prevCell)
                    GameBridge.RefreshEntityFogVisibility(e);
                _lastEntityPosCorrectedTick[e.ID] = curTick;
                // Propagate applied displacement into recorded Boss snapshots >= pkt.Tick so consecutive
                // 15-tick BossFastSync packets cannot re-apply the same position delta.
                foreach (var hkv in _bossPosHistory)
                {
                    if (hkv.Key >= pkt.Tick && hkv.Value != null && hkv.Value.TryGetValue(b.Id, out var he))
                    {
                        he.Pos = new PointF(he.Pos.X + actualDx, he.Pos.Y + actualDy);
                        hkv.Value[b.Id] = he;
                    }
                }
                if (dist <= Patches.WorldSpawnScheduler.MaxBossSmoothVisualGlideCells)
                    RenderVisualInterpolationPatch.RecordVisualSnapOffset(e.ID, -actualDx, -actualDy, Patches.WorldSpawnScheduler.MaxBossSmoothVisualGlideCells);
            }
        }

        private static void DrainWorldTriggerQueue(int curGen)
        {
            if (Transport == null || !Transport.IsHost || !EnableAsyncPosAlign || IsStrictMode)
            {
                while (_incomingWorldTriggerQueue.TryDequeue(out _)) { }
                return;
            }
            while (_incomingWorldTriggerQueue.TryDequeue(out var req))
            {
                if (req.Generation != curGen || req.EntityId == 0UL)
                    continue;
                Patches.WorldSpawnScheduler.HandleHostReceivedClientTriggerNotify(req.Kind, req.EntityId, req.CellX, req.CellY);
            }
        }

        private static void DrainClientZombieKillQueue(int curGen)
        {
            if (!IsDirectZombieKillSyncActive)
            {
                while (_incomingClientZombieKillQueue.TryDequeue(out _)) { }
                _deferredClientZombieKills.Clear();
                return;
            }

            var game = DXGame.Current;
            if (game == null) return;

            while (_incomingClientZombieKillQueue.TryDequeue(out var incoming))
            {
                if (incoming.Generation != curGen || incoming.ZombieIds == null || incoming.ZombieIds.Count == 0)
                    continue;
                _deferredClientZombieKills.Add(incoming);
            }

            if (_deferredClientZombieKills.Count == 0)
                return;

            const int KillMaturityLeadTicks = 2;
            int curTick = game.IAIterationInt;
            int totalReceived = 0;
            int executedKills = 0;
            byte lastSender = 0;
            int keepCount = 0;

            for (int b = 0; b < _deferredClientZombieKills.Count; b++)
            {
                var batch = _deferredClientZombieKills[b];
                if (batch.Generation != curGen || batch.ZombieIds == null || batch.ZombieIds.Count == 0)
                    continue;

                // Wait until the local simulation has cleanly completed the client's kill tick (+1 tick margin)
                // so normal 1-tick client lead or modal pauses never cause premature early kills in lockstep.
                if (batch.KillTick > 0 && curTick < batch.KillTick + KillMaturityLeadTicks)
                {
                    if (batch.KillTick - curTick <= 1200)
                        _deferredClientZombieKills[keepCount++] = batch;
                    continue;
                }

                lastSender = batch.SenderSlot;
                for (int i = 0; i < batch.ZombieIds.Count; i++)
                {
                    ulong zid = batch.ZombieIds[i];
                    totalReceived++;
                    MarkZombieKilledRemotely(zid);
                    DXEntity e = game.GetEntityByID(zid);
                    if (e == null || e.Disposed || !GameBridge.IsZombieType(e.GetType()))
                        continue;
                    if (GameBridge.TryCorrectLife(e, 0, forceKill: true))
                        executedKills++;
                }
            }

            if (keepCount < _deferredClientZombieKills.Count)
                _deferredClientZombieKills.RemoveRange(keepCount, _deferredClientZombieKills.Count - keepCount);

            if (executedKills > 0)
            {
                double now = DXHelper_Environment.Ticks;
                if (ModLogger.IsVerbose || now < _lastDirectZombieKillLogMs || (now - _lastDirectZombieKillLogMs) >= 3000.0)
                {
                    _lastDirectZombieKillLogMs = now;
                    ModLogger.Info($"[ClientZombieKill] Executed immediate kill batch (from P{lastSender}): killed={executedKills}/{totalReceived}");
                }
            }
        }

        private static void DrainFactionUnitPosQueue(int curGen)
        {
            if (!IsControllerUnitPosSyncActive)
            {
                while (_incomingFactionUnitPosQueue.TryDequeue(out _)) { }
                _deferredFactionUnitPosByOwner.Clear();
                return;
            }

            var game = DXGame.Current;
            if (game == null || Transport == null) return;

            int curTick = game.IAIterationInt;
            byte localPid = CommandInterceptor.LocalPlayerId;
            if (localPid < 1 || localPid > 3)
                localPid = GetFactionSlotForTransportId(Transport.LocalPlayerId);

            while (_incomingFactionUnitPosQueue.TryDequeue(out var msg))
            {
                if (msg.Generation != curGen || msg.AuthoritativeOwner == localPid || msg.Units == null || msg.Units.Count == 0)
                    continue;
                if (msg.AuthoritativeOwner < _lastPeerFactionUnitPosRecvTick.Length)
                    _lastPeerFactionUnitPosRecvTick[msg.AuthoritativeOwner] = curTick;
                if (_deferredFactionUnitPosByOwner.TryGetValue(msg.AuthoritativeOwner, out var existing)
                    && existing.Tick > msg.Tick)
                    continue;
                _deferredFactionUnitPosByOwner[msg.AuthoritativeOwner] = msg;
            }

            if (_deferredFactionUnitPosByOwner.Count == 0)
                return;

            int nCells = DXWorldGrid.NCells;
            float maxCoord = nCells > 1 ? nCells - 0.5f : 10000f;
            List<byte> readyOwners = null;

            foreach (var kv in _deferredFactionUnitPosByOwner)
            {
                var pkt = kv.Value;
                if (pkt.Generation != curGen)
                {
                    (readyOwners ?? (readyOwners = new List<byte>(4))).Add(kv.Key);
                    continue;
                }
                if (curTick < pkt.Tick || (curTick == pkt.Tick && !_factionPosHistory.ContainsKey(pkt.Tick)))
                {
                    if (pkt.Tick - curTick > 180)
                        (readyOwners ?? (readyOwners = new List<byte>(4))).Add(kv.Key);
                    continue;
                }

                (readyOwners ?? (readyOwners = new List<byte>(4))).Add(kv.Key);
                if (curTick - pkt.Tick > 240)
                    continue;

                bool hasSameTickHist = _factionPosHistory.TryGetValue(pkt.Tick, out var localAtTick);
                if (!hasSameTickHist)
                    continue;

                int applied = 0;
                int unitCount = pkt.Units.Count;
                for (int i = 0; i < unitCount; i++)
                {
                    var u = pkt.Units[i];
                    DXEntity e = game.GetEntityByID(u.Id);
                    if (e == null || e.Disposed || e.PhysicalType != DXBodyType.Dynamic
                        || GameBridge.IsZombieType(e.GetType())
                        || GameBridge.HasInsideBuildingComponent(e))
                        continue;

                    byte curOwner = ResolveEffectiveControllerOwner(e, out int lastOrderTick);
                    if (curOwner == localPid)
                        continue;
                    if (pkt.Tick < lastOrderTick)
                        continue;
                    if (IsEntityWithinPosRealignCooldown(e.ID, curTick, PlayerUnitPosRealignCooldownTicks))
                        continue;

                    bool hostCustodian = pkt.AuthoritativeOwner == 1
                        && curOwner != 1
                        && curOwner != localPid
                        && !IsFactionSlotOnline(curOwner);
                    if (curOwner != pkt.AuthoritativeOwner && !hostCustodian)
                        continue;

                    if (!localAtTick.TryGetValue(u.Id, out PointF histPt))
                        continue;
                    float refX = histPt.X;
                    float refY = histPt.Y;

                    float dx = u.X - refX;
                    float dy = u.Y - refY;
                    float dist = (float)Math.Sqrt(dx * dx + dy * dy);
                    if (dist < FactionUnitAlignDeadzoneCells || dist > MaxUnshiftedPlayerUnitSnapCells)
                        continue;

                    float moveDx = e.Position.X - refX;
                    float moveDy = e.Position.Y - refY;
                    float moveSinceTickSq = moveDx * moveDx + moveDy * moveDy;
                    ComputeFactionUnitSnapParams(dist, moveSinceTickSq, out float damping, out bool needResetPath, out bool zeroVelocity);
                    if (!TryApplySafePlayerUnitSnap(e, dx, dy, dist, damping, nCells, maxCoord, resetPath: needResetPath, zeroVelocity: zeroVelocity))
                        continue;

                    _lastFactionPosSyncedTick[e.ID] = pkt.Tick;
                    _lastEntityPosCorrectedTick[e.ID] = curTick;
                    applied++;
                }

                if (applied > 0)
                {
                    double nowLog = DXHelper_Environment.Ticks;
                    if (ModLogger.IsVerbose || nowLog < _lastFactionUnitPosLogMs || (nowLog - _lastFactionUnitPosLogMs) >= 3000.0)
                    {
                        _lastFactionUnitPosLogMs = nowLog;
                        ModLogger.Info($"[FactionUnitPosAlign] Applied P{pkt.AuthoritativeOwner}->P{localPid} Tick={pkt.Tick} (cur={curTick}, mode={(IsMultiFactionActive ? "MF" : "Archon")}): applied={applied}/{unitCount}");
                    }
                }
            }

            if (readyOwners != null)
            {
                for (int i = 0; i < readyOwners.Count; i++)
                    _deferredFactionUnitPosByOwner.Remove(readyOwners[i]);
            }
        }

        private static bool IsFactionSlotOnline(byte slot)
        {
            if (slot == 1) return true;
            var peers = GetEffectivePeers();
            if (peers == null) return false;
            for (int i = 0; i < peers.Count; i++)
            {
                var p = peers[i];
                if (p != null && p.EffectiveFactionSlot == slot)
                    return true;
            }
            return false;
        }
    }
}
