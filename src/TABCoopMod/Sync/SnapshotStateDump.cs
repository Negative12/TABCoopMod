using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using DXVision;
using TABCoopMod.Core;
using TABCoopMod.Determinism;

namespace TABCoopMod.Sync
{
    /// <summary>
    /// Read-only sidecar dump of the live deterministic state at snapshot export/load time.
    /// The vanilla .zxsav is encrypted and cannot be inspected directly; this captures the same
    /// logical state from the game's entity/level objects so Host and Client dumps can be diffed.
    /// </summary>
    internal static class SnapshotStateDump
    {
        private static readonly object _dumpLock = new object();
        private static int _dumpSeq;

        internal static void Dump(string reason, string snapshotPath = null)
        {
            var game = DXGame.Current;
            if (game == null || GameBridge.CurrentLevelState == null)
                return;

            try
            {
                lock (_dumpLock)
                {
                    DumpCore(game, reason, snapshotPath);
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[SnapshotDump] Failed (reason={reason}): {ex.Message}");
            }
        }

        private static void DumpCore(DXGame game, string reason, string snapshotPath)
        {
            string role = CoopSessionManager.Transport != null && CoopSessionManager.Transport.IsHost ? "Host" : "Client";
            int tick = game.IAIterationInt;
            int pid = System.Diagnostics.Process.GetCurrentProcess().Id;
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
            int seq = ++_dumpSeq;

            string baseDir = Path.GetDirectoryName(ModLogger.LogFilePath);
            if (string.IsNullOrEmpty(baseDir))
                baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string dir = Path.Combine(baseDir, "TABCoopMod_SnapshotDumps");
            Directory.CreateDirectory(dir);

            string safeReason = Sanitize(reason);
            string path = Path.Combine(dir, $"{stamp}_{role}_{safeReason}_t{tick}_p{pid}_{seq}.txt");

            var dynamicPositions = new List<StateHasher.EntityPosSample>(4096);
            var prodQueues = new List<StateHasher.ProdQueueSample>(64);
            StateHasher.LevelStateSnapshotDigest digest;
            try
            {
                digest = StateHasher.ComputeDigest(dynamicPositions, prodQueues);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[SnapshotDump] ComputeDigest failed: {ex.Message}");
                digest = default;
            }

            int exploredCount, visibleCount;
            ulong exploredHash = 0UL, visibleHash = 0UL;
            try
            {
                exploredHash = GameBridge.GetExploredCellsHash(out exploredCount);
                visibleHash = GameBridge.GetVisibleCellsHash(out visibleCount);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[SnapshotDump] vision hash failed: {ex.Message}");
                exploredCount = 0;
                visibleCount = 0;
            }

            var entities = GameBridge.GetEntitiesList(game);
            if (entities == null && game.Entities != null)
            {
                entities = new List<DXEntity>();
                foreach (var e in game.Entities)
                    entities.Add(e);
            }

            int rawEntityCount = entities != null ? entities.Count : 0;
            if (entities != null)
                entities.Sort((a, b) => a == null ? (b == null ? 0 : -1) : (b == null ? 1 : a.ID.CompareTo(b.ID)));

            int written = 0;
            int ignored = 0;
            int local = 0;

            using (var sw = new StreamWriter(
                new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 65536),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                sw.WriteLine("# TABCoopMod snapshot state dump v1");
                sw.WriteLine($"# generated={DateTime.Now:O}");
                sw.WriteLine($"# reason={reason}");
                sw.WriteLine($"# role={role}");
                sw.WriteLine($"# pid={pid}");
                sw.WriteLine($"# tick={tick}");
                sw.WriteLine($"# gameTime={game.GameTimeInt}");
                sw.WriteLine($"# gameSpeed={F((float)game.GameSpeed)}");
                sw.WriteLine($"# paused={game.Paused}");
                sw.WriteLine($"# pausedBySession={LockstepClock.PausedBySession}");
                sw.WriteLine($"# sessionSeed={CoopSessionManager.CurrentSessionSeed}");
                sw.WriteLine($"# idCounter={LockstepClock.CurrentSyncedEntityIdCounter}");
                sw.WriteLine($"# rng=[synced=0x{LockstepClock.SyncedRngFingerprint:X16} aux=0x{LockstepClock.AuxRngFingerprint:X16} render=0x{LockstepClock.RenderRngFingerprint:X16}]");
                sw.WriteLine($"# vision=[showFullMap={GameBridge.GetLevelStateShowFullMap()} fog={GameBridge.GetFogEnabled()} shadow={GameBridge.GetShadowEnabled()} explored=0x{exploredHash:X16}/{exploredCount} visible=0x{visibleHash:X16}/{visibleCount}]");
                sw.WriteLine($"# digest={digest}");
                sw.WriteLine($"# digestChecksums=[pos={digest.PosChecksum} coarse={digest.CoarsePosChecksum} life={digest.LifeChecksum} aggro={digest.ZombieAggroChecksum} proj={digest.ProjectileChecksum} prod={digest.ProductionChecksum} reserve={digest.ReservationChecksum}]");
                sw.WriteLine($"# digestCounts=[entities={digest.EntityCount} projectiles={digest.ProjectileCount} queuedOrders={digest.QueuedOrderCount} aggroZombies={digest.AggroZombieCount}]");
                sw.WriteLine($"# economy=[gold={GameBridge.GetLevelInt("Gold")} wood={GameBridge.GetLevelInt("Wood")} stone={GameBridge.GetLevelInt("Stone")} iron={GameBridge.GetLevelInt("Iron")} oil={GameBridge.GetLevelInt("Oil")}]");
                sw.WriteLine($"# multiFaction={CoopSessionManager.IsMultiFactionActive} activePlayers={FactionOwnershipTracker.ActivePlayerCount} trackedOwners={FactionOwnershipTracker.TrackedEntityCount}");
                sw.WriteLine($"# ownershipHash=0x{FactionOwnershipTracker.ComputeOwnershipHash():X16} economyHash=0x{FactionContextManager.ComputeEconomyHash():X16} wonderHash=0x{WonderCrowdfundManager.ComputeHash():X16}");
                sw.WriteLine($"# rawEntities={rawEntityCount}");
                sw.WriteLine($"# snapshotPath={snapshotPath ?? string.Empty}");
                sw.WriteLine("# columns: kind\tid\ttype\towner\tplayer\tzombie\tstructure\tdynamic\tlocal\tx\ty\tqx\tqy\tlife\ttarget\tmoveX\tmoveY\torders");

                WriteFactionRows(sw);

                if (entities != null)
                {
                    for (int i = 0; i < entities.Count; i++)
                    {
                        var e = entities[i];
                        if (e == null || e.Disposed)
                            continue;

                        bool isLocal = (e.ID & 0x8000000000000000UL) != 0UL;
                        if (isLocal)
                        {
                            local++;
                            continue;
                        }

                        var type = e.GetType();
                        string typeName = type.Name;
                        if (type == typeof(DXEntity)
                            || string.Equals(typeName, "Raven", StringComparison.Ordinal)
                            || GameBridge.IsColonistType(type))
                        {
                            ignored++;
                            continue;
                        }

                        try
                        {
                            WriteEntityRow(sw, e, typeName);
                            written++;
                        }
                        catch (Exception ex)
                        {
                            sw.WriteLine($"E\t{e.ID}\tERROR\t{Sanitize(ex.Message)}");
                        }
                    }
                }

                sw.WriteLine($"# writtenEntities={written} ignoredTransient={ignored} localUi={local}");
            }

            ModLogger.Info(
                $"[SnapshotDump] reason={reason} role={role} tick={tick} entities={written}/{rawEntityCount} " +
                $"digest={digest} path=\"{path}\"");
        }

        private static void WriteFactionRows(StreamWriter sw)
        {
            if (!FactionContextManager.IsInitialized)
            {
                sw.WriteLine("# factions=uninitialized");
                return;
            }

            for (byte p = 1; p <= 3; p++)
            {
                var ledger = FactionContextManager.GetLedger(p);
                if (ledger == null)
                    continue;

                var e = ledger.Economy;
                sw.WriteLine(
                    $"F\t{p}\texiled={FactionOwnershipTracker.IsExiled(p)}" +
                    $"\tgold={e.Gold}\twood={e.Wood}\tstone={e.Stone}\tiron={e.Iron}\toil={e.Oil}" +
                    $"\tstorage={e.ResourceStorage}\tfood={e.FoodSupply}/{e.FoodNeeded}\tworkers={e.WorkersSupply}/{e.WorkersNeeded}" +
                    $"\tenergy={e.EnergySupply}/{e.EnergyNeeded}\tcolonists={e.Colonists}\tshowFullMap={ledger.ShowFullMap}" +
                    $"\tbonusTemplates={ledger.BonusEntityTemplates.Count}\tonlyOne={ledger.OnlyOneExecutedCommands.Count}");
            }
        }

        private static void WriteEntityRow(StreamWriter sw, DXEntity e, string typeName)
        {
            float x = e.Position.X;
            float y = e.Position.Y;
            long qx = (long)Math.Round(x * 100f);
            long qy = (long)Math.Round(y * 100f);
            bool dynamic = e.PhysicalType == DXBodyType.Dynamic;
            bool zombie = GameBridge.IsZombieType(e.GetType());
            bool structure = GameBridge.IsStructureType(e.GetType());
            bool player = GameBridge.IsPlayerEntity(e);
            byte owner = FactionOwnershipTracker.GetOwner(e.ID);
            int life = GameBridge.GetLifeValue(e);

            ulong target = 0UL;
            float moveX = float.NaN;
            float moveY = float.NaN;
            if (dynamic)
            {
                try { GameBridge.GetEntityCombatAndMoveTargets(e, out target, out moveX, out moveY); }
                catch { }
            }

            string orders = string.Empty;
            if (!zombie)
            {
                try
                {
                    IList list = GameBridge.GetOrdersQueued(GameBridge.GetCommandableObject(e));
                    if (list != null && list.Count > 0)
                    {
                        var ids = new StringBuilder(list.Count * 8);
                        for (int i = 0; i < list.Count; i++)
                        {
                            if (i > 0) ids.Append(',');
                            ids.Append(GameBridge.GetOrderCommandId(list[i]));
                        }
                        orders = ids.ToString();
                    }
                }
                catch { }
            }

            sw.Write('E'); sw.Write('\t');
            sw.Write(e.ID.ToString(CultureInfo.InvariantCulture)); sw.Write('\t');
            sw.Write(typeName); sw.Write('\t');
            sw.Write(owner.ToString(CultureInfo.InvariantCulture)); sw.Write('\t');
            sw.Write(player ? '1' : '0'); sw.Write('\t');
            sw.Write(zombie ? '1' : '0'); sw.Write('\t');
            sw.Write(structure ? '1' : '0'); sw.Write('\t');
            sw.Write(dynamic ? '1' : '0'); sw.Write('\t');
            sw.Write('0'); sw.Write('\t');
            sw.Write(F(x)); sw.Write('\t');
            sw.Write(F(y)); sw.Write('\t');
            sw.Write(qx.ToString(CultureInfo.InvariantCulture)); sw.Write('\t');
            sw.Write(qy.ToString(CultureInfo.InvariantCulture)); sw.Write('\t');
            sw.Write(life.ToString(CultureInfo.InvariantCulture)); sw.Write('\t');
            sw.Write(target.ToString(CultureInfo.InvariantCulture)); sw.Write('\t');
            sw.Write(F(moveX)); sw.Write('\t');
            sw.Write(F(moveY)); sw.Write('\t');
            sw.Write(orders);
            sw.Write('\n');
        }

        private static string F(float value)
        {
            if (float.IsNaN(value)) return "NaN";
            if (float.IsPositiveInfinity(value)) return "+Inf";
            if (float.IsNegativeInfinity(value)) return "-Inf";
            return value.ToString("R", CultureInfo.InvariantCulture);
        }

        private static string Sanitize(string value)
        {
            if (string.IsNullOrEmpty(value)) return "unknown";
            var sb = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
            }
            return sb.ToString();
        }
    }
}
