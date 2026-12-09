using System;
using System.Collections.Generic;
using System.Drawing;
using TABCoopMod.Core;
using TABCoopMod.Patches;
using Xunit;

namespace TABCoopMod.Tests
{
    public sealed class PendingResourceLedgerTests
    {
        private static Func<GameBridge.PendingResourceCost, GameBridge.PendingResourceCost, bool> FixedBudget(
            int gold,
            int wood = 1000,
            int stone = 1000,
            int iron = 1000,
            int oil = 1000,
            int energy = 1000,
            int food = 1000,
            int workers = 1000)
        {
            return (candidate, pending) => GameBridge.CanAffordWithPendingAmounts(
                in candidate,
                in pending,
                gold,
                wood,
                stone,
                iron,
                oil,
                energy,
                food,
                workers);
        }

        [Fact]
        public void CanAffordWithPendingAmounts_ChecksOnlyPositiveCandidateDimensions()
        {
            var goldEnergyCost = new GameBridge.PendingResourceCost { Gold = 180, Energy = 4 };
            var pendingOne = new GameBridge.PendingResourceCost { Gold = 180, Energy = 4 };

            // Even with negative unrelated Food/Workers, zero-cost candidate dimensions must not fail.
            Assert.True(GameBridge.CanAffordWithPendingAmounts(
                in goldEnergyCost, in pendingOne,
                curGold: 360, curWood: 0, curStone: 0, curIron: 0, curOil: 0,
                availEnergy: 8, availFood: -5, availWorkers: -2));

            // Exceeding Gold after pending must fail.
            Assert.False(GameBridge.CanAffordWithPendingAmounts(
                in goldEnergyCost, in pendingOne,
                curGold: 359, curWood: 100, curStone: 100, curIron: 100, curOil: 100,
                availEnergy: 20, availFood: 20, availWorkers: 20));

            // Exceeding Energy after pending must fail.
            Assert.False(GameBridge.CanAffordWithPendingAmounts(
                in goldEnergyCost, in pendingOne,
                curGold: 500, curWood: 100, curStone: 100, curIron: 100, curOil: 100,
                availEnergy: 7, availFood: 20, availWorkers: 20));
        }

        [Fact]
        public void TryReserveOrder_BatchUpgrade_StopsAtAffordableCountAndPreventsSameExecutorDuplicate()
        {
            var ledger = new LocalPendingResourceLedger();
            var upgradeCost = new GameBridge.PendingResourceCost { Gold = 120, Wood = 4 };
            var budget = FixedBudget(gold: 300, wood: 100);
            const byte playerId = 1;
            const int upgradeCmdId = 42;

            // Clicking Upgrade across 6 selected buildings with 300G: only 2 (240G) should reserve; 3..6 reject.
            int accepted = 0;
            for (int i = 0; i < 6; i++)
            {
                bool ok = ledger.TryReserveOrder(
                    playerId,
                    executorId: (ulong)(1000 + i),
                    commandId: upgradeCmdId,
                    slotIndex: 0,
                    uniqueKind: PendingOrderUniqueKind.PerExecutor,
                    cost: upgradeCost,
                    currentTick: 10,
                    nowMs: 100.0,
                    isPaused: false,
                    canAfford: budget,
                    out _,
                    out _,
                    out _);
                if (ok) accepted++;
            }

            Assert.Equal(2, accepted);
            Assert.Equal(2, ledger.Count);

            // Re-clicking Upgrade on building #1000 before replay must reject even if Gold grew later.
            var largerBudget = FixedBudget(gold: 1000, wood: 100);
            bool dupSameExecutor = ledger.TryReserveOrder(
                playerId,
                executorId: 1000UL,
                commandId: upgradeCmdId,
                slotIndex: 0,
                uniqueKind: PendingOrderUniqueKind.PerExecutor,
                cost: upgradeCost,
                currentTick: 11,
                nowMs: 120.0,
                isPaused: false,
                canAfford: largerBudget,
                out _,
                out _,
                out string dupReason);
            Assert.False(dupSameExecutor);
            Assert.Contains("duplicate", dupReason, StringComparison.OrdinalIgnoreCase);

            // Confirming #1000 releases one pending reservation without touching #1001.
            Assert.True(ledger.ConfirmOrder(playerId, 1000UL, upgradeCmdId, 0));
            Assert.Equal(1, ledger.Count);
            Assert.False(ledger.ConfirmOrder(playerId, 1000UL, upgradeCmdId, 0));

            // With remaining pending=120G (from #1001) and curGold=300G, one more upgrade for #1002 now fits (240 <= 300).
            bool afterConfirm = ledger.TryReserveOrder(
                playerId,
                executorId: 1002UL,
                commandId: upgradeCmdId,
                slotIndex: 0,
                uniqueKind: PendingOrderUniqueKind.PerExecutor,
                cost: upgradeCost,
                currentTick: 12,
                nowMs: 140.0,
                isPaused: false,
                canAfford: budget,
                out _,
                out _,
                out _);
            Assert.True(afterConfirm);
            Assert.Equal(2, ledger.Count);
        }

        [Fact]
        public void TryReserveBuildAndOrder_ShareUnifiedPendingBudget()
        {
            var ledger = new LocalPendingResourceLedger();
            var buildCost = new GameBridge.PendingResourceCost { Gold = 200, Wood = 10 };
            var upgradeCost = new GameBridge.PendingResourceCost { Gold = 120, Wood = 4 };
            var budget = FixedBudget(gold: 300, wood: 50);

            Assert.True(ledger.TryReserveBuild(
                playerId: 1,
                footprint: new Rectangle(10, 10, 2, 2),
                typeName: "ZX.Entities.Dwelling",
                isBonus: false,
                cost: buildCost,
                currentTick: 50,
                nowMs: 500.0,
                isPaused: false,
                canAfford: budget,
                out long ghostId,
                out _,
                out _));
            Assert.True(ghostId > 0);

            // 200 (pending build) + 120 (upgrade) = 320 > 300 budget -> must reject upgrade.
            Assert.False(ledger.TryReserveOrder(
                playerId: 1,
                executorId: 2001UL,
                commandId: 77,
                slotIndex: 0,
                uniqueKind: PendingOrderUniqueKind.PerExecutor,
                cost: upgradeCost,
                currentTick: 50,
                nowMs: 510.0,
                isPaused: false,
                canAfford: budget,
                out _,
                out var pendingBefore,
                out _));
            Assert.Equal(200, pendingBefore.Gold);

            // Confirming the build frees the 200G reservation so the upgrade now fits in remaining budget.
            ledger.ConfirmBuild("ZX.Entities.Dwelling", new Rectangle(10, 10, 2, 2), out long removedGhostId);
            Assert.Equal(ghostId, removedGhostId);

            Assert.True(ledger.TryReserveOrder(
                playerId: 1,
                executorId: 2001UL,
                commandId: 77,
                slotIndex: 0,
                uniqueKind: PendingOrderUniqueKind.PerExecutor,
                cost: upgradeCost,
                currentTick: 51,
                nowMs: 550.0,
                isPaused: false,
                canAfford: budget,
                out _,
                out _,
                out _));
        }

        [Fact]
        public void TryReserveOrder_UniquenessModes_BehaveDistinctlyForTrainTechAndMercenary()
        {
            var ledger = new LocalPendingResourceLedger();
            var unitCost = new GameBridge.PendingResourceCost { Gold = 120, Food = 1, Workers = 1 };
            var budget = FixedBudget(gold: 300, food: 5, workers: 5);

            // Train (None) allows stacking on the same Soldier Center while resources remain.
            Assert.True(ledger.TryReserveOrder(1, 500UL, 10, 0, PendingOrderUniqueKind.None, unitCost, 1, 100.0, false, budget, out _, out _, out _));
            Assert.True(ledger.TryReserveOrder(1, 500UL, 10, 0, PendingOrderUniqueKind.None, unitCost, 1, 110.0, false, budget, out _, out _, out _));
            Assert.False(ledger.TryReserveOrder(1, 500UL, 10, 0, PendingOrderUniqueKind.None, unitCost, 1, 120.0, false, budget, out _, out _, out _));

            // Confirm removes one stacked Train entry at a time (FIFO).
            Assert.True(ledger.ConfirmOrder(1, 500UL, 10, 0));
            Assert.Equal(1, ledger.Count);
            Assert.True(ledger.ConfirmOrder(1, 500UL, 10, 0));
            Assert.Equal(0, ledger.Count);

            // Technology (PerCommand) rejects queuing the same tech CommandId even on another Research Center.
            var techCost = new GameBridge.PendingResourceCost { Gold = 250 };
            var largeBudget = FixedBudget(gold: 2000);
            Assert.True(ledger.TryReserveOrder(1, 601UL, 88, 0, PendingOrderUniqueKind.PerCommand, techCost, 2, 200.0, false, largeBudget, out _, out _, out _));
            Assert.False(ledger.TryReserveOrder(1, 602UL, 88, 0, PendingOrderUniqueKind.PerCommand, techCost, 2, 210.0, false, largeBudget, out _, out _, out _));
            Assert.True(ledger.ConfirmOrder(1, 601UL, 88, 0));

            // ContractMercenary (PerExecutorSlot) blocks re-clicking the same Inn slot, allows a different slot.
            Assert.True(ledger.TryReserveOrder(1, 700UL, 99, 1, PendingOrderUniqueKind.PerExecutorSlot, techCost, 3, 300.0, false, largeBudget, out _, out _, out _));
            Assert.False(ledger.TryReserveOrder(1, 700UL, 99, 1, PendingOrderUniqueKind.PerExecutorSlot, techCost, 3, 310.0, false, largeBudget, out _, out _, out _));
            Assert.True(ledger.TryReserveOrder(1, 700UL, 99, 2, PendingOrderUniqueKind.PerExecutorSlot, techCost, 3, 320.0, false, largeBudget, out _, out _, out _));
            Assert.False(ledger.ConfirmOrder(1, 700UL, 99, 3));
            Assert.True(ledger.ConfirmOrder(1, 700UL, 99, 1));
            Assert.True(ledger.ConfirmOrder(1, 700UL, 99, 2));
            Assert.Equal(0, ledger.Count);
        }

        [Fact]
        public void PruneExpired_RespectsPausedAndUnpausedWindows()
        {
            var ledger = new LocalPendingResourceLedger();
            var cost = new GameBridge.PendingResourceCost { Gold = 100 };
            var budget = FixedBudget(gold: 1000);

            Assert.True(ledger.TryReserveBuild(
                playerId: 1,
                footprint: new Rectangle(1, 1, 2, 2),
                typeName: "ZX.Entities.Dwelling",
                isBonus: false,
                cost: cost,
                currentTick: 100,
                nowMs: 1000.0,
                isPaused: true,
                canAfford: budget,
                out long ghostId,
                out _,
                out _));
            Assert.True(ledger.TryReserveOrder(
                playerId: 1,
                executorId: 888UL,
                commandId: 12,
                slotIndex: 0,
                uniqueKind: PendingOrderUniqueKind.PerExecutor,
                cost: cost,
                currentTick: 100,
                nowMs: 1000.0,
                isPaused: true,
                canAfford: budget,
                out _,
                out _,
                out _));

            // While paused for 60s (even with clock jump), synced Co-op entries MUST NOT expire.
            ledger.PruneExpired(currentTick: 500, nowMs: 61000.0, isPaused: true, out List<long> expiredWhilePaused, requireTickProgress: true);
            Assert.Null(expiredWhilePaused);
            Assert.Equal(2, ledger.Count);

            // Once unpaused: if both wall-clock (>3000ms) AND tick progress (>120 ticks) exceeded, both expire.
            ledger.PruneExpired(currentTick: 221, nowMs: 4100.0, isPaused: false, out List<long> expiredAfterResume, requireTickProgress: true);
            Assert.NotNull(expiredAfterResume);
            Assert.Single(expiredAfterResume);
            Assert.Equal(ghostId, expiredAfterResume[0]);
            Assert.Equal(0, ledger.Count);

            // Clear() empties remaining entries immediately.
            Assert.True(ledger.TryReserveOrder(1, 889UL, 12, 0, PendingOrderUniqueKind.PerExecutor, cost, 200, 2000.0, false, budget, out _, out _, out _));
            Assert.Equal(1, ledger.Count);
            ledger.Clear();
            Assert.Equal(0, ledger.Count);
        }

        [Fact]
        public void PruneExpired_DoesNotExpireWhileSimulationTickIsStalledDuringPeerLag()
        {
            var ledger = new LocalPendingResourceLedger();
            var buildCost = new GameBridge.PendingResourceCost { Gold = 30, Wood = 4, Energy = 1 };
            var budget = FixedBudget(gold: 40, wood: 5, energy: 2);

            // Player can afford 1 building ("能造一个") when peer lags at tick=100.
            Assert.True(ledger.TryReserveBuild(
                playerId: 1,
                footprint: new Rectangle(10, 10, 2, 2),
                typeName: "ZX.Entities.TentHouse",
                isBonus: false,
                cost: buildCost,
                currentTick: 100,
                nowMs: 1000.0,
                isPaused: false,
                canAfford: budget,
                out long g1,
                out _,
                out _,
                requireTickProgress: true));
            Assert.True(g1 > 0);

            // Even after 30 seconds of real wall-clock time while teammate stalls at tick 100..105 (unpaused!),
            // pending reservation MUST remain active and block placing a 2nd building at another spot.
            Assert.False(ledger.TryReserveBuild(
                playerId: 1,
                footprint: new Rectangle(20, 20, 2, 2),
                typeName: "ZX.Entities.TentHouse",
                isBonus: false,
                cost: buildCost,
                currentTick: 105,
                nowMs: 31000.0,
                isPaused: false,
                canAfford: budget,
                out _,
                out List<long> expiredDuringLag,
                out var pendingDuringLag,
                requireTickProgress: true));
            Assert.Null(expiredDuringLag);
            Assert.Equal(30, pendingDuringLag.Gold);
            Assert.Equal(1, ledger.Count);

            // Even a backward clock jitter does not drop entries while tick is stalled.
            ledger.PruneExpired(currentTick: 105, nowMs: 500.0, isPaused: false, out List<long> expiredOnClockJitter, requireTickProgress: true);
            Assert.Null(expiredOnClockJitter);
            Assert.Equal(1, ledger.Count);

            // Only if tick somehow rolled backwards (save reload edge case) does it auto-prune immediately.
            ledger.PruneExpired(currentTick: 50, nowMs: 600.0, isPaused: false, out List<long> expiredOnRollback, requireTickProgress: true);
            Assert.NotNull(expiredOnRollback);
            Assert.Equal(g1, expiredOnRollback[0]);
            Assert.Equal(0, ledger.Count);
        }

        [Fact]
        public void EmpirePointsLedger_PreDeductsAcrossArmyAndDefenseWhilePausedAndDisambiguatesSlots()
        {
            var ledger = new LocalPendingResourceLedger();
            var armyCost = new GameBridge.PendingResourceCost { EmpirePoints = 20 };
            var wallCost = new GameBridge.PendingResourceCost { EmpirePoints = 10 };
            Func<GameBridge.PendingResourceCost, GameBridge.PendingResourceCost, bool> empireBudget =
                (candidate, pending) => GameBridge.CanAffordWithPendingAmounts(
                    in candidate, in pending,
                    curGold: 0, curWood: 0, curStone: 0, curIron: 0, curOil: 0,
                    availEnergy: 0, availFood: 0, availWorkers: 0,
                    availEmpirePoints: 40);

            const byte pid = 1;
            const ulong outpostId = 9001UL;
            const int sharedArmyCmdId = 70001;

            // Paused Swarm deployment: 20 EmpirePoints for slot 1 + 20 for slot 2 = 40 total.
            Assert.True(ledger.TryReserveOrder(pid, outpostId, sharedArmyCmdId, slotIndex: 1, PendingOrderUniqueKind.None, armyCost, currentTick: 0, nowMs: 100.0, isPaused: true, empireBudget, out _, out _, out _, requireTickProgress: true));
            Assert.True(ledger.TryReserveOrder(pid, outpostId, sharedArmyCmdId, slotIndex: 2, PendingOrderUniqueKind.None, armyCost, currentTick: 0, nowMs: 120.0, isPaused: true, empireBudget, out _, out _, out _, requireTickProgress: true));

            // Next defense wall (+10 = 50 > 40) must reject even though Gold/Wood are 0.
            Assert.False(ledger.TryReserveBuild(pid, new Rectangle(12, 12, 1, 1), "ZX.Entities.StoneWall", isBonus: false, wallCost, currentTick: 0, nowMs: 140.0, isPaused: true, empireBudget, out _, out _, out _, requireTickProgress: true));

            // Paused pruning for 60s must keep unconfirmed Empire orders intact.
            ledger.PruneExpired(currentTick: 0, nowMs: 61000.0, isPaused: true, out List<long> expiredWhilePaused, requireTickProgress: true);
            Assert.Null(expiredWhilePaused);
            Assert.Equal(2, ledger.Count);

            // Confirming slot 2 removes ONLY slot 2 (not slot 1 despite identical sharedArmyCmdId).
            Assert.False(ledger.ConfirmOrder(pid, outpostId, sharedArmyCmdId, slotIndex: 3));
            Assert.True(ledger.ConfirmOrder(pid, outpostId, sharedArmyCmdId, slotIndex: 2));
            Assert.Equal(1, ledger.Count);

            // Remaining 20 EmpirePoints now fits two 10-point walls at distinct footprints.
            Assert.True(ledger.TryReserveBuild(pid, new Rectangle(12, 12, 1, 1), "ZX.Entities.StoneWall", isBonus: false, wallCost, currentTick: 0, nowMs: 200.0, isPaused: true, empireBudget, out long gWall, out _, out _, requireTickProgress: true));
            Assert.True(gWall > 0);
            Assert.True(ledger.ConfirmOrder(pid, outpostId, sharedArmyCmdId, slotIndex: 1));
            ledger.ConfirmBuild("ZX.Entities.StoneWall", new Rectangle(12, 12, 1, 1), out long removedWallGhost);
            Assert.Equal(gWall, removedWallGhost);
            Assert.Equal(0, ledger.Count);
        }
    }
}
