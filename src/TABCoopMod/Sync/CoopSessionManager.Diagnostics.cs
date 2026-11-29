using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using DXVision;
using TABCoopMod.Commands;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Networking;
using TABCoopMod.Testing;

namespace TABCoopMod.Sync
{
    public static partial class CoopSessionManager
    {
        private const int DiagCommandHistory = 512;
        private const int DiagAsyncHistory = 256;
        private const int DiagDigestHistory = 256;
        private const int DiagMaxDumps = 8;
        private const double DiagDumpCooldownMs = 15000.0;

        private sealed class DiagCommandEntry
        {
            public int LocalTick;
            public int TargetTick;
            public byte PlayerId;
            public NetCommandType Type;
            public int CommandId;
            public uint TraceId;
            public int EntityCount;
            public string Phase;
        }

        private sealed class DiagAsyncEntry
        {
            public int Tick;
            public string Kind;
            public int Count;
            public float MaxDelta;
            public string Detail;
        }

        private sealed class DiagDigestEntry
        {
            public int Tick;
            public long IdCounter;
            public long Pos;
            public long Coarse;
            public long Life;
            public long Aggro;
            public int AggroCount;
            public int EntityCount;
            public long Econ;
            public long Projectile;
        }

        private static readonly object _diagGate = new object();
        private static readonly Queue<DiagCommandEntry> _diagCommands = new Queue<DiagCommandEntry>();
        private static readonly Queue<DiagAsyncEntry> _diagAsync = new Queue<DiagAsyncEntry>();
        private static readonly Queue<DiagDigestEntry> _diagDigests = new Queue<DiagDigestEntry>();
        private static long _diagAsyncPosCount;
        private static long _diagAsyncSpawnCount;
        private static long _diagAsyncReverseCount;
        private static long _diagAsyncProdCount;
        private static int _diagPendingDumpTick = -1;
        private static string _diagPendingDumpReason;
        private static int _diagPendingDumpPeer;
        private static int _diagPendingHostDumpTick = -1;
        private static string _diagPendingHostDumpReason;
        private static int _diagPendingHostDumpPeer;
        private static int _diagReadyClientDumpTick = -1;
        private static string _diagReadyClientDumpReason;
        private static int _diagReadyClientDumpPeer;
        private static double _lastDiagDumpMs = -100000.0;
        private static int _diagDumpCount;
        private static bool _diagFirstMismatchDumped;
        private static int _lastVisionLogTick = -100000;

        private static void DiagnosticResetSession()
        {
            lock (_diagGate)
            {
                _diagCommands.Clear();
                _diagAsync.Clear();
                _diagDigests.Clear();
                _diagPendingDumpTick = -1;
                _diagPendingDumpReason = null;
                _diagPendingDumpPeer = 0;
                _diagPendingHostDumpTick = -1;
                _diagPendingHostDumpReason = null;
                _diagPendingHostDumpPeer = 0;
                _diagReadyClientDumpTick = -1;
                _diagReadyClientDumpReason = null;
                _diagReadyClientDumpPeer = 0;
                _lastDiagDumpMs = -100000.0;
                _diagDumpCount = 0;
                _diagFirstMismatchDumped = false;
                _lastVisionLogTick = -100000;
                _diagAsyncPosCount = 0;
                _diagAsyncSpawnCount = 0;
                _diagAsyncReverseCount = 0;
                _diagAsyncProdCount = 0;
            }
        }

        internal static string TakeAsyncPerfSummary()
        {
            lock (_diagGate)
            {
                string s = $"pos={_diagAsyncPosCount} spawn={_diagAsyncSpawnCount} reverse={_diagAsyncReverseCount} prod={_diagAsyncProdCount}";
                _diagAsyncPosCount = 0;
                _diagAsyncSpawnCount = 0;
                _diagAsyncReverseCount = 0;
                _diagAsyncProdCount = 0;
                return s;
            }
        }

        private static void DiagnosticMaybeLogVision(int tick)
        {
            if (tick - _lastVisionLogTick < 300 && tick >= _lastVisionLogTick) return;
            _lastVisionLogTick = tick;

            ulong exploredHash = GameBridge.GetExploredCellsHash(out int exploredCount);
            ulong visibleHash = GameBridge.GetVisibleCellsHash(out int visibleCount);
            ModLogger.Info(
                $"[VisionStats] tick={tick} role={(Transport != null && Transport.IsHost ? "Host" : "Client")} " +
                $"showFullMap={GameBridge.GetLevelStateShowFullMap()} fog={GameBridge.GetFogEnabled()} shadow={GameBridge.GetShadowEnabled()} " +
                $"explored={exploredHash:X16}/{exploredCount} visible={visibleHash:X16}/{visibleCount} " +
                $"idCounter={LockstepClock.CurrentSyncedEntityIdCounter}");
        }

        private static void DiagnosticOnFirstChecksumMismatch(int tick, byte peerId)
        {
            lock (_diagGate)
            {
                if (_diagFirstMismatchDumped) return;
                _diagFirstMismatchDumped = true;
            }
            DiagnosticBeginHostDump(tick, $"first-hash-mismatch peer=P{peerId}", peerId);
            ModLogger.Info($"[Diag] First checksum mismatch at tick={tick} with P{peerId}; diagnostic dump requested.");
        }

        private static void DiagnosticRecordCommand(string phase, NetCommand cmd, int localTick)
        {
            if (cmd == null) return;
            lock (_diagGate)
            {
                _diagCommands.Enqueue(new DiagCommandEntry
                {
                    LocalTick = localTick,
                    TargetTick = cmd.TargetSimTick,
                    PlayerId = cmd.PlayerId,
                    Type = cmd.Type,
                    CommandId = cmd.CommandId,
                    TraceId = cmd.TraceId,
                    EntityCount = cmd.ExecutorEntityIds?.Length ?? 0,
                    Phase = phase
                });
                while (_diagCommands.Count > DiagCommandHistory) _diagCommands.Dequeue();
            }
        }

        private static void DiagnosticRecordAsync(string kind, int tick, int count, float maxDelta, string detail)
        {
            lock (_diagGate)
            {
                if (string.Equals(kind, "pos", StringComparison.Ordinal)) _diagAsyncPosCount++;
                else if (string.Equals(kind, "spawn", StringComparison.Ordinal)) _diagAsyncSpawnCount++;
                else if (string.Equals(kind, "reverse", StringComparison.Ordinal)) _diagAsyncReverseCount++;
                else if (string.Equals(kind, "prod", StringComparison.Ordinal)) _diagAsyncProdCount++;

                _diagAsync.Enqueue(new DiagAsyncEntry
                {
                    Tick = tick,
                    Kind = kind ?? string.Empty,
                    Count = count,
                    MaxDelta = maxDelta,
                    Detail = detail ?? string.Empty
                });
                while (_diagAsync.Count > DiagAsyncHistory) _diagAsync.Dequeue();
            }
        }

        private static void DiagnosticRecordDigest(in StateHasher.LevelStateSnapshotDigest digest, long idCounter)
        {
            lock (_diagGate)
            {
                _diagDigests.Enqueue(new DiagDigestEntry
                {
                    Tick = digest.SimTick,
                    IdCounter = idCounter,
                    Pos = digest.PosChecksum,
                    Coarse = digest.CoarsePosChecksum,
                    Life = digest.LifeChecksum,
                    Aggro = digest.ZombieAggroChecksum,
                    AggroCount = digest.AggroZombieCount,
                    EntityCount = digest.EntityCount,
                    Econ = digest.Gold ^ digest.Wood ^ digest.Stone ^ digest.Iron ^ digest.Oil,
                    Projectile = digest.ProjectileChecksum
                });
                while (_diagDigests.Count > DiagDigestHistory) _diagDigests.Dequeue();
            }
        }

        private static void DiagnosticOnTickCompleted(int completedTick)
        {
            if (completedTick <= 0) return;
            int targetTick = -1;
            string reason = null;
            int peer = 0;
            lock (_diagGate)
            {
                if (_diagPendingDumpTick >= 0 && completedTick >= _diagPendingDumpTick)
                {
                    targetTick = _diagPendingDumpTick;
                    reason = _diagPendingDumpReason ?? "requested";
                    peer = _diagPendingDumpPeer;
                    _diagPendingDumpTick = -1;
                    _diagPendingDumpReason = null;
                    _diagPendingDumpPeer = 0;
                }
            }
            if (targetTick < 0) return;
            lock (_diagGate)
            {
                _diagReadyClientDumpTick = completedTick;
                _diagReadyClientDumpReason = reason;
                _diagReadyClientDumpPeer = peer;
            }
        }

        private static void DiagnosticFlushPendingDump()
        {
            int hostTick = -1;
            string hostReason = null;
            int hostPeer = 0;
            int clientTick = -1;
            string clientReason = null;
            int clientPeer = 0;
            lock (_diagGate)
            {
                if (_diagPendingHostDumpTick >= 0)
                {
                    hostTick = _diagPendingHostDumpTick;
                    hostReason = _diagPendingHostDumpReason;
                    hostPeer = _diagPendingHostDumpPeer;
                    _diagPendingHostDumpTick = -1;
                    _diagPendingHostDumpReason = null;
                    _diagPendingHostDumpPeer = 0;
                }
                if (_diagReadyClientDumpTick >= 0)
                {
                    clientTick = _diagReadyClientDumpTick;
                    clientReason = _diagReadyClientDumpReason;
                    clientPeer = _diagReadyClientDumpPeer;
                    _diagReadyClientDumpTick = -1;
                    _diagReadyClientDumpReason = null;
                    _diagReadyClientDumpPeer = 0;
                }
            }

            if (hostTick >= 0)
            {
                if (DiagnosticCanDumpNow())
                {
                    DiagnosticDumpNow("Host", hostTick, hostReason, hostPeer);
                    try
                    {
                        if (Transport != null && Transport.IsActive)
                        {
                            Transport.Broadcast(SendChannel.ReliableCommand, PacketType.DiagnosticDumpRequest, w =>
                            {
                                w.Write(hostTick);
                                w.Write(hostReason ?? string.Empty);
                            });
                        }
                    }
                    catch (Exception ex)
                    {
                        ModLogger.Warn($"[Diag] Failed to broadcast dump request: {ex.Message}");
                    }
                }
                else
                {
                    ModLogger.Info($"[Diag] Dump suppressed at tick={hostTick} reason='{hostReason}' (count={_diagDumpCount}, cooldown).");
                }
            }

            if (clientTick >= 0)
                DiagnosticDumpNow("Client", clientTick, clientReason, clientPeer);
        }

        private static bool DiagnosticCanDumpNow()
        {
            double now = DXHelper_Environment.Ticks;
            lock (_diagGate)
            {
                if (_diagDumpCount >= DiagMaxDumps || (now - _lastDiagDumpMs) < DiagDumpCooldownMs)
                    return false;
                _diagDumpCount++;
                _lastDiagDumpMs = now;
                return true;
            }
        }

        private static void DiagnosticBeginHostDump(int tick, string reason, int peerId)
        {
            lock (_diagGate)
            {
                if (_diagPendingHostDumpTick >= 0) return;
                _diagPendingHostDumpTick = tick;
                _diagPendingHostDumpReason = reason ?? "hard-desync";
                _diagPendingHostDumpPeer = peerId;
            }
        }

        private static void DiagnosticOnDumpRequested(int tick, string reason)
        {
            if (Transport == null || Transport.IsHost) return;
            int localTick = DXGame.Current?.IAIterationInt ?? 0;
            if (localTick < tick)
            {
                lock (_diagGate)
                {
                    _diagPendingDumpTick = tick;
                    _diagPendingDumpReason = reason ?? "requested";
                    _diagPendingDumpPeer = 1;
                }
                ModLogger.Info($"[Diag] Client will dump at tick={tick} (currently {localTick}, reason='{reason}').");
                return;
            }

            DiagnosticDumpNow("Client", localTick, reason ?? "requested", 1);
        }

        private static void DiagnosticDumpNow(string role, int tick, string reason, int peerId)
        {
            try
            {
                var game = DXGame.Current;
                if (game == null) return;

                string baseDir = GameBridge.GetSavesDirectory();
                if (string.IsNullOrWhiteSpace(baseDir))
                    baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "TABCoopMod_Diagnostics");
                string dir = Path.Combine(baseDir, "TABCoopMod_Diagnostics");
                Directory.CreateDirectory(dir);

                string safeReason = SanitizeDiagnosticToken(reason);
                string path = Path.Combine(dir,
                    $"coop_diag_{role}_{tick}_{DateTime.Now:yyyyMMdd_HHmmss}_{safeReason}.txt");

                var sb = new StringBuilder(1 << 20);
                sb.Append("# TABCoopMod diagnostic dump\n");
                sb.Append("time=").Append(DateTime.Now.ToString("O", CultureInfo.InvariantCulture)).Append('\n');
                sb.Append("role=").Append(role).Append('\n');
                sb.Append("tick=").Append(tick).Append('\n');
                sb.Append("localTick=").Append(game.IAIterationInt).Append('\n');
                sb.Append("reason=").Append(reason ?? string.Empty).Append('\n');
                sb.Append("peer=").Append(peerId).Append('\n');
                sb.Append("sessionSeed=").Append(CurrentSessionSeed).Append('\n');
                sb.Append("sessionActive=").Append(IsSessionActive).Append('\n');
                sb.Append("inSyncedLevel=").Append(IsInSyncedLevel).Append('\n');
                sb.Append("inputDelayTicks=").Append(InputDelayTicks).Append('\n');
                sb.Append("parallelWorkers=").Append(TestHarnessConfig.ParallelWorkers).Append('\n');
                sb.Append("resyncMode=").Append(EffectiveResyncMode).Append('\n');
                sb.Append("physicsQuant=").Append(TestHarnessConfig.PhysicsQuantScale).Append('\n');
                sb.Append("adaptivePhysIter=").Append(TestHarnessConfig.AdaptivePhysicsIterations).Append('\n');
                sb.Append("disablePerception=").Append(TestHarnessConfig.DisablePerceptionPrecompute).Append('\n');
                sb.Append("disableAsyncTick=").Append(TestHarnessConfig.DisableAsyncTick).Append('\n');
                sb.Append("gameSpeed=").Append(game.GameSpeed.ToString(CultureInfo.InvariantCulture)).Append('\n');
                sb.Append("gameTime=").Append(game.GameTime.ToString("F6", CultureInfo.InvariantCulture)).Append('\n');
                sb.Append("paused=").Append(game.Paused).Append('\n');
                sb.Append("pausedBySession=").Append(LockstepClock.PausedBySession).Append('\n');
                sb.Append("inModal=").Append(DXVision.GUI.DXModalScreen.IsInModal).Append('\n');
                sb.Append("showFullMap=").Append(GameBridge.GetLevelStateShowFullMap()).Append('\n');
                sb.Append("fogEnabled=").Append(GameBridge.GetFogEnabled()).Append('\n');
                sb.Append("shadowEnabled=").Append(GameBridge.GetShadowEnabled()).Append('\n');
                ulong exploredHash = GameBridge.GetExploredCellsHash(out int exploredCount);
                ulong visibleHash = GameBridge.GetVisibleCellsHash(out int visibleCount);
                sb.Append("exploredHash=").Append(exploredHash.ToString("X", CultureInfo.InvariantCulture)).Append('\n');
                sb.Append("exploredCount=").Append(exploredCount).Append('\n');
                sb.Append("visibleHash=").Append(visibleHash.ToString("X", CultureInfo.InvariantCulture)).Append('\n');
                sb.Append("visibleCount=").Append(visibleCount).Append('\n');
                sb.Append("idCounter=").Append(LockstepClock.CurrentSyncedEntityIdCounter).Append('\n');
                sb.Append("modVersion=").Append(ModInfo.Version ?? string.Empty).Append('\n');
                sb.Append("os=").Append(Environment.OSVersion).Append('\n');
                sb.Append("processorCount=").Append(Environment.ProcessorCount).Append('\n');
                sb.Append("machine=").Append(Environment.MachineName).Append('\n');
                sb.Append("transport=").Append(Transport?.GetType().Name ?? "(none)").Append('\n');
                sb.Append("env.TABCOOP_PARALLEL_WORKERS=").Append(GetDiagnosticEnv("TABCOOP_PARALLEL_WORKERS")).Append('\n');
                sb.Append("env.TABCOOP_RESYNC_MODE=").Append(GetDiagnosticEnv("TABCOOP_RESYNC_MODE")).Append('\n');
                sb.Append("env.TABCOOP_DISABLE_PERCEPTION=").Append(GetDiagnosticEnv("TABCOOP_DISABLE_PERCEPTION")).Append('\n');
                sb.Append("env.TABCOOP_DISABLE_ACTIVE_UPDATE=").Append(GetDiagnosticEnv("TABCOOP_DISABLE_ACTIVE_UPDATE")).Append('\n');
                sb.Append("env.TABCOOP_DISABLE_ASYNC_TICK=").Append(GetDiagnosticEnv("TABCOOP_DISABLE_ASYNC_TICK")).Append('\n');
                sb.Append("env.TABCOOP_PHYSICS_QUANT=").Append(GetDiagnosticEnv("TABCOOP_PHYSICS_QUANT")).Append('\n');

                List<DiagDigestEntry> digests;
                List<DiagCommandEntry> commands;
                List<DiagAsyncEntry> asyncEntries;
                lock (_diagGate)
                {
                    digests = new List<DiagDigestEntry>(_diagDigests);
                    commands = new List<DiagCommandEntry>(_diagCommands);
                    asyncEntries = new List<DiagAsyncEntry>(_diagAsync);
                }

                sb.Append("\n# RECENT DIGESTS\n");
                for (int i = 0; i < digests.Count; i++)
                {
                    var d = digests[i];
                    sb.Append("t=").Append(d.Tick)
                      .Append(" id=").Append(d.IdCounter)
                      .Append(" pos=").Append(d.Pos.ToString("X", CultureInfo.InvariantCulture))
                      .Append(" coarse=").Append(d.Coarse.ToString("X", CultureInfo.InvariantCulture))
                      .Append(" life=").Append(d.Life.ToString("X", CultureInfo.InvariantCulture))
                      .Append(" aggro=").Append(d.Aggro.ToString("X", CultureInfo.InvariantCulture))
                      .Append(" aggroN=").Append(d.AggroCount)
                      .Append(" ent=").Append(d.EntityCount)
                      .Append(" econ=").Append(d.Econ.ToString("X", CultureInfo.InvariantCulture))
                      .Append(" proj=").Append(d.Projectile.ToString("X", CultureInfo.InvariantCulture))
                      .Append('\n');
                }

                sb.Append("\n# RECENT COMMANDS\n");
                for (int i = 0; i < commands.Count; i++)
                {
                    var c = commands[i];
                    sb.Append("local=").Append(c.LocalTick)
                      .Append(" target=").Append(c.TargetTick)
                      .Append(" p=").Append(c.PlayerId)
                      .Append(" type=").Append(c.Type)
                      .Append(" cmdId=").Append(c.CommandId)
                      .Append(" trace=").Append(c.TraceId)
                      .Append(" ents=").Append(c.EntityCount)
                      .Append(" phase=").Append(c.Phase)
                      .Append('\n');
                }

                sb.Append("\n# RECENT ASYNC CORRECTIONS\n");
                for (int i = 0; i < asyncEntries.Count; i++)
                {
                    var a = asyncEntries[i];
                    sb.Append("t=").Append(a.Tick)
                      .Append(" kind=").Append(a.Kind)
                      .Append(" count=").Append(a.Count)
                      .Append(" maxDelta=").Append(a.MaxDelta.ToString("F4", CultureInfo.InvariantCulture))
                      .Append(" detail=").Append(a.Detail)
                      .Append('\n');
                }

                var entities = new List<DXEntity>();
                if (game.Entities != null)
                {
                    foreach (var e in game.Entities)
                    {
                        if (e == null || e.Disposed) continue;
                        // Local/UI-only IDs and ambient entities intentionally differ between peers.
                        if ((e.ID & 0x8000000000000000UL) != 0) continue;
                        Type et = e.GetType();
                        if (et == typeof(DXEntity) || string.Equals(et.Name, "Raven", StringComparison.Ordinal)
                            || GameBridge.IsColonistType(et))
                            continue;
                        entities.Add(e);
                    }
                }
                entities.Sort((a, b) => a.ID.CompareTo(b.ID));

                sb.Append("\n# ENTITIES\n");
                sb.Append("# id|type|owner|life|posX|posY|bodyX|bodyY|velX|velY|targetId|moveX|moveY|aggro|alert\n");
                for (int i = 0; i < entities.Count; i++)
                {
                    var e = entities[i];
                    try
                    {
                        var body = e.Body;
                        PointF p = e.Position;
                        float bx = body != null ? body.PositionComputed.X : float.NaN;
                        float by = body != null ? body.PositionComputed.Y : float.NaN;
                        PointF v = body != null ? body.Velocity : PointF.Empty;
                        ulong targetId = 0UL;
                        float moveX = float.NaN;
                        float moveY = float.NaN;
                        if (body != null && e.PhysicalType == DXBodyType.Dynamic)
                            GameBridge.GetEntityCombatAndMoveTargets(e, out targetId, out moveX, out moveY);
                        bool alerted = false;
                        long aggro = GameBridge.GetZombieAggroSignature(e, out alerted);
                        byte owner = FactionOwnershipTracker.GetOwner(e.ID);

                        sb.Append(e.ID).Append('|')
                          .Append(e.GetType().Name).Append('|')
                          .Append(owner).Append('|')
                          .Append(GameBridge.GetLifeValue(e)).Append('|')
                          .Append(p.X.ToString("F4", CultureInfo.InvariantCulture)).Append('|')
                          .Append(p.Y.ToString("F4", CultureInfo.InvariantCulture)).Append('|')
                          .Append(bx.ToString("F4", CultureInfo.InvariantCulture)).Append('|')
                          .Append(by.ToString("F4", CultureInfo.InvariantCulture)).Append('|')
                          .Append(v.X.ToString("F4", CultureInfo.InvariantCulture)).Append('|')
                          .Append(v.Y.ToString("F4", CultureInfo.InvariantCulture)).Append('|')
                          .Append(targetId).Append('|')
                          .Append(moveX.ToString("F4", CultureInfo.InvariantCulture)).Append('|')
                          .Append(moveY.ToString("F4", CultureInfo.InvariantCulture)).Append('|')
                          .Append(aggro).Append('|')
                          .Append(alerted ? 1 : 0)
                          .Append('\n');
                    }
                    catch
                    {
                        // A diagnostic dump must never take down the session.
                    }
                }

                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
                ModLogger.Warn($"[Diag] Wrote {entities.Count} entities, {commands.Count} commands, {digests.Count} digests -> {path}");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[Diag] Dump failed: {ex}");
            }
        }

        private static string GetDiagnosticEnv(string name)
        {
            try { return Environment.GetEnvironmentVariable(name) ?? string.Empty; }
            catch { return string.Empty; }
        }

        private static string SanitizeDiagnosticToken(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "dump";
            var sb = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length && sb.Length < 40; i++)
            {
                char c = value[i];
                sb.Append(char.IsLetterOrDigit(c) ? c : '_');
            }
            return sb.Length == 0 ? "dump" : sb.ToString();
        }
    }
}
