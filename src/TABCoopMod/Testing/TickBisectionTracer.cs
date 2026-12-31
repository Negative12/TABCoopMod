using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using DXVision;
using HarmonyLib;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Sync;

namespace TABCoopMod.Testing
{
    /// <summary>
    /// Opt-in per-tick / per-phase determinism tracer (TABCOOP_TRACE_TICK_WINDOW="start:end[:detailStart:detailEnd]").
    /// Completely zero-overhead (single bool check) when unset. Used to bisect Host vs Client first-tick drift.
    /// </summary>
    internal static class TickBisectionTracer
    {
        private static readonly object _lock = new object();
        private static StreamWriter _summaryWriter;
        private static StreamWriter _unitsWriter;
        private static StreamWriter _zombiesWriter;
        private static int _lastFlushedTick = -1;
        private static int _autoDetailStartTick = -1;
        private static int _autoDetailUntilTick = -1;
        private static bool _autoDetailFlushed;
        private static readonly List<string> _unitBuffer = new List<string>(8192);
        private static readonly List<DXEntity> _unitScratch = new List<DXEntity>(512);
        private static readonly List<DXEntity> _zombieScratch = new List<DXEntity>(0);

        private static bool _metaInit;
        private static MethodInfo _mGetMov, _mGetSprite;
        private static FieldInfo _fMovEnable, _fMovTargetPos, _fMovPath, _fMovSpeed, _fMovBell, _fMovPop;
        private static FieldInfo _fSprCurAnim, _fSprAnimProg;
        private static PropertyInfo _pSprTimeStart, _pAnimAction, _pAnimDur;

        private static void EnsureInspectMeta()
        {
            if (_metaInit) return;
            _metaInit = true;
            try
            {
                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy;
                var asm = GameBridge.GameAssembly;
                var tZxEnt = GameBridge.TypeZXEntity ?? asm?.GetType("ZX.Entities.ZXEntity");
                var tMov = GameBridge.TypeCMovable ?? asm?.GetType("ZX.Components.CMovable");
                var tSpr = asm?.GetType("ZX.Components.CSprite");
                var tAnim = asm?.GetType("ZX.Components.SpriteAnimation");
                _mGetMov = tZxEnt != null ? AccessTools.Method(tZxEnt, ObfuscatedSymbols.Method_ZXEntity_GetMovable, Type.EmptyTypes) : null;
                _mGetSprite = tZxEnt != null ? AccessTools.Method(tZxEnt, ObfuscatedSymbols.Method_ZXEntity_GetSprite, Type.EmptyTypes) : null;
                _fMovEnable = tMov?.GetField(ObfuscatedSymbols.Field_CMovable_Enable, F);
                _fMovTargetPos = tMov?.GetField(ObfuscatedSymbols.Field_CMovable_TargetPosition, F);
                _fMovPath = tMov?.GetField(ObfuscatedSymbols.Field_CMovable_PathList, F);
                _fMovSpeed = tMov?.GetField(ObfuscatedSymbols.Field_CMovable_CurrentSpeed, F);
                _fMovBell = tMov?.GetField(ObfuscatedSymbols.Field_CMovable_BellFactor, F);
                _fMovPop = tMov?.GetField(ObfuscatedSymbols.Field_CMovable_PopWaypointNextTick, F);
                _fSprCurAnim = tSpr?.GetField(ObfuscatedSymbols.Field_CSprite_CurrentAnim, F);
                _fSprAnimProg = tSpr?.GetField(ObfuscatedSymbols.Field_CSprite_AnimProgress, F);
                _pSprTimeStart = tSpr?.GetProperty("TimeAnimationStart", F);
                _pAnimAction = tAnim?.GetProperty("Action", F);
                _pAnimDur = tAnim?.GetProperty("Duration", F);
            }
            catch { }
        }

        public static void Reset()
        {
            if (!TestHarnessConfig.TraceTickEnabled) return;
            lock (_lock)
            {
                CloseWritersNoThrow();
                _lastFlushedTick = -1;
                _autoDetailStartTick = -1;
                _autoDetailUntilTick = -1;
                _autoDetailFlushed = false;
                _unitBuffer.Clear();
                _zombieScratch.Clear();
            }
        }

        public static void TraceCommandExecuted(int simTick, string cmdSummary)
        {
            if (!TestHarnessConfig.TraceTickEnabled) return;
            if (!CoopSessionManager.IsInSyncedLevel) return;
            if (simTick < TestHarnessConfig.TraceTickStart || simTick > TestHarnessConfig.TraceTickEnd) return;

            lock (_lock)
            {
                EnsureWritersOpened();
                _summaryWriter?.WriteLine($"T={simTick:D4} CMD {cmdSummary}");
                if (_autoDetailStartTick < 0
                    && cmdSummary != null
                    && cmdSummary.IndexOf("t=GroupMoveOrPatrol", StringComparison.Ordinal) >= 0
                    && cmdSummary.IndexOf("ex=240", StringComparison.Ordinal) >= 0)
                {
                    _autoDetailStartTick = simTick;
                    _autoDetailUntilTick = simTick + 10;
                    _autoDetailFlushed = false;
                    _unitBuffer.Clear();
                }
            }
        }

        public static void TracePhase(int tick, string phase, bool allowFlush = false)
        {
            if (!TestHarnessConfig.TraceTickEnabled) return;
            if (!CoopSessionManager.IsInSyncedLevel || LockstepClock.LoadingLevel) return;
            if (tick < TestHarnessConfig.TraceTickStart || tick > TestHarnessConfig.TraceTickEnd) return;

            var game = DXGame.Current;
            var entities = GameBridge.GetEntitiesList(game);
            if (entities == null) return;

            lock (_lock)
            {
                EnsureWritersOpened();
                if (_summaryWriter == null) return;

                _unitScratch.Clear();
                bool writeZombies = _zombiesWriter != null
                    && tick >= TestHarnessConfig.TraceDetailStart
                    && tick <= TestHarnessConfig.TraceDetailEnd
                    && (phase == "PostStep" || phase == "PostPhys");
                if (writeZombies) _zombieScratch.Clear();
                int unitCount = 0;
                int structCount = 0;
                int zombieCount = 0;
                int projCount = 0;
                int colonistCount = 0;
                int otherCount = 0;

                ulong zHash = 0;
                ulong sHash = 0;
                ulong projHash = 0;
                ulong colHash = 0;

                Type armyType = GameBridge.TypeHumanArmyUnit;
                for (int i = 0; i < entities.Count; i++)
                {
                    var e = entities[i];
                    if (e == null || e.Disposed) continue;
                    Type t = e.GetType();
                    if (armyType != null && armyType.IsInstanceOfType(e))
                    {
                        _unitScratch.Add(e);
                        unitCount++;
                    }
                    else if (GameBridge.IsZombieType(t))
                    {
                        if (GameBridge.IsEntityAlive(e))
                        {
                            zombieCount++;
                            zHash ^= MixEntityPos(e);
                            if (writeZombies) _zombieScratch.Add(e);
                        }
                    }
                    else if (GameBridge.IsStructureType(t))
                    {
                        structCount++;
                        sHash ^= MixEntityPos(e);
                    }
                    else if (GameBridge.IsColonistType(t))
                    {
                        colonistCount++;
                        colHash ^= MixEntityPos(e);
                    }
                    else if (t != typeof(DXEntity))
                    {
                        string tn = t.Name;
                        if (tn.IndexOf("Projectile", StringComparison.OrdinalIgnoreCase) >= 0
                            || tn.IndexOf("Proyectile", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            projCount++;
                            projHash ^= MixEntityPos(e);
                        }
                        else
                        {
                            otherCount++;
                        }
                    }
                    else
                    {
                        otherCount++;
                    }
                }

                _unitScratch.Sort((a, b) => a.ID.CompareTo(b.ID));

                ulong uPosHash = 14695981039346656037UL;
                ulong uBodyHash = 14695981039346656037UL;
                ulong uVelHash = 14695981039346656037UL;
                ulong uPvHash = 14695981039346656037UL;
                ulong uPfHash = 14695981039346656037UL;
                ulong uPmHash = 14695981039346656037UL;
                for (int i = 0; i < _unitScratch.Count; i++)
                {
                    var u = _unitScratch[i];
                    FnvMix64(ref uPosHash, u.ID);
                    FnvMix32(ref uPosHash, FloatBits(u.Position.X));
                    FnvMix32(ref uPosHash, FloatBits(u.Position.Y));

                    var b = u.Body;
                    if (b != null)
                    {
                        FnvMix64(ref uBodyHash, u.ID);
                        FnvMix32(ref uBodyHash, FloatBits(b.PositionComputed.X));
                        FnvMix32(ref uBodyHash, FloatBits(b.PositionComputed.Y));

                        FnvMix64(ref uVelHash, u.ID);
                        FnvMix32(ref uVelHash, FloatBits(b.Velocity.X));
                        FnvMix32(ref uVelHash, FloatBits(b.Velocity.Y));

                        if (b.Handle != IntPtr.Zero)
                        {
                            var pv = b.PhysicVelocity;
                            FnvMix64(ref uPvHash, u.ID);
                            FnvMix32(ref uPvHash, FloatBits(pv.X));
                            FnvMix32(ref uPvHash, FloatBits(pv.Y));

                            var pf = b.PhysicForce;
                            FnvMix64(ref uPfHash, u.ID);
                            FnvMix32(ref uPfHash, FloatBits(pf.X));
                            FnvMix32(ref uPfHash, FloatBits(pf.Y));

                            FnvMix64(ref uPmHash, u.ID);
                            FnvMix32(ref uPmHash, FloatBits(b.PhysicMass));
                        }
                    }
                }

                ulong gtBits = unchecked((ulong)BitConverter.DoubleToInt64Bits(game.GameTime));
                ulong ltBits = unchecked((ulong)BitConverter.DoubleToInt64Bits(DXGame.LastGameTimeIAUpdate));
                ulong ptBits = unchecked((ulong)BitConverter.DoubleToInt64Bits(DXPhysicWorld.TimeBodyPosition));

                _summaryWriter.WriteLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "T={0:D4} P={1,-9} u={2} uP={3:X16} uB={4:X16} uV={5:X16} uPV={6:X16} uPF={7:X16} uPM={8:X16} z={9} zH={10:X16} s={11} sH={12:X16} physN={13} iter={14} rngS={15} rngT={16} guid={17}",
                    tick, phase,
                    unitCount, uPosHash, uBodyHash, uVelHash, uPvHash, uPfHash, uPmHash,
                    zombieCount, zHash,
                    structCount, sHash,
                    DXPhysicWorld.NUpdates, AdaptivePhysicsStepPatch.CurrentIterations,
                    DeterministicSandboxPatches.DiagRngScopedCalls,
                    DeterministicSandboxPatches.DiagRngGenCalls,
                    DeterministicSandboxPatches.DiagGuidCalls));

                bool inAutoBuf = _autoDetailStartTick > 0 && tick >= _autoDetailStartTick && tick <= _autoDetailUntilTick;
                bool writeUnits = (inAutoBuf || (_unitsWriter != null && tick >= TestHarnessConfig.TraceDetailStart && tick <= TestHarnessConfig.TraceDetailEnd))
                    && (phase == "PreCmd" || phase == "PostCmd" || phase == "PostLogic");
                if (writeUnits)
                {
                    EnsureInspectMeta();
                    string hdr = $"# T={tick:D4} P={phase} u={unitCount} s={structCount} z={zombieCount} physN={DXPhysicWorld.NUpdates}";
                    if (inAutoBuf) _unitBuffer.Add(hdr);
                    else _unitsWriter.WriteLine(hdr);

                    for (int i = 0; i < _unitScratch.Count; i++)
                    {
                        var u = _unitScratch[i];
                        var b = u.Body;
                        float pvx = (b != null && b.Handle != IntPtr.Zero) ? b.PhysicVelocity.X : float.NaN;
                        float pvy = (b != null && b.Handle != IntPtr.Zero) ? b.PhysicVelocity.Y : float.NaN;
                        float pfx = (b != null && b.Handle != IntPtr.Zero) ? b.PhysicForce.X : float.NaN;
                        float pfy = (b != null && b.Handle != IntPtr.Zero) ? b.PhysicForce.Y : float.NaN;
                        float pm = (b != null && b.Handle != IntPtr.Zero) ? b.PhysicMass : float.NaN;
                        bool canDir = b != null && b.Handle != IntPtr.Zero && LockstepClock.NativePhysicsDirectAccessor.CanDirectWriteAwakeForce(b.Handle);

                        bool movEn = false, pop = false;
                        string tgt = "-";
                        int pathCnt = -1;
                        string path0 = "-";
                        float spd = float.NaN, bell = float.NaN;
                        string animAct = "-";
                        int animDur = -1, timeStart = -1;
                        float animProg = float.NaN;
                        try
                        {
                            object mov = _mGetMov?.Invoke(u, null);
                            if (mov != null)
                            {
                                movEn = _fMovEnable != null && (bool)_fMovEnable.GetValue(mov);
                                pop = _fMovPop != null && (bool)_fMovPop.GetValue(mov);
                                var tp = _fMovTargetPos != null ? (PointF?)_fMovTargetPos.GetValue(mov) : null;
                                if (tp.HasValue) tgt = string.Format(CultureInfo.InvariantCulture, "{0:F3},{1:F3}", tp.Value.X, tp.Value.Y);
                                if (_fMovPath?.GetValue(mov) is IList pl)
                                {
                                    pathCnt = pl.Count;
                                    if (pl.Count > 0)
                                    {
                                        var sb = new StringBuilder(pl.Count * 9);
                                        for (int pi = 0; pi < pl.Count; pi++)
                                        {
                                            if (pi > 0) sb.Append(';');
                                            if (pl[pi] is Point pt) sb.Append(pt.X).Append(',').Append(pt.Y);
                                            else sb.Append('?');
                                        }
                                        path0 = sb.ToString();
                                    }
                                }
                                if (_fMovSpeed != null) spd = (float)_fMovSpeed.GetValue(mov);
                                if (_fMovBell != null) bell = (float)_fMovBell.GetValue(mov);
                            }
                            object spr = _mGetSprite?.Invoke(u, null);
                            if (spr != null)
                            {
                                if (_fSprAnimProg != null) animProg = (float)_fSprAnimProg.GetValue(spr);
                                if (_pSprTimeStart != null) timeStart = (int)_pSprTimeStart.GetValue(spr, null);
                                object anim = _fSprCurAnim?.GetValue(spr);
                                if (anim != null)
                                {
                                    animAct = _pAnimAction?.GetValue(anim, null)?.ToString() ?? "-";
                                    if (_pAnimDur != null) animDur = (int)_pAnimDur.GetValue(anim, null);
                                }
                            }
                        }
                        catch { }

                        string line = string.Format(
                            CultureInfo.InvariantCulture,
                            "{0}|pos=({1:F5},{2:F5})|pv=({3:F5},{4:F5})|pf=({5:F5},{6:F5})|m={7:F2}|en={8}|pop={9}|tgt={10}|pc={11}|p0={12}|spd={13:F4}|bell={14:F4}|act={15}|dur={16}|ts={17}|ap={18:F5}|cd={19}",
                            u.ID, u.Position.X, u.Position.Y,
                            pvx, pvy, pfx, pfy, pm,
                            movEn ? 1 : 0, pop ? 1 : 0, tgt, pathCnt, path0, spd, bell,
                            animAct, animDur, timeStart, animProg, canDir ? 1 : 0);
                        if (inAutoBuf) _unitBuffer.Add(line);
                        else _unitsWriter.WriteLine(line);
                    }
                }

                if (_autoDetailStartTick > 0 && !_autoDetailFlushed && tick > _autoDetailUntilTick)
                {
                    _autoDetailFlushed = true;
                    EnsureUnitsWriterOpened();
                    if (_unitsWriter != null)
                    {
                        for (int i = 0; i < _unitBuffer.Count; i++)
                            _unitsWriter.WriteLine(_unitBuffer[i]);
                        _unitsWriter.Flush();
                    }
                    _unitBuffer.Clear();
                }

                if (writeZombies)
                {
                    _zombieScratch.Sort((a, b) => a.ID.CompareTo(b.ID));
                    _zombiesWriter.WriteLine($"# T={tick:D4} P={phase} z={_zombieScratch.Count} physN={DXPhysicWorld.NUpdates}");
                    for (int i = 0; i < _zombieScratch.Count; i++)
                    {
                        var z = _zombieScratch[i];
                        var c = z.Cell;
                        _zombiesWriter.WriteLine(string.Format(
                            CultureInfo.InvariantCulture,
                            "{0}|{1}|({2:F5},{3:F5})|({4},{5})|{6}",
                            z.ID, z.GetType().Name, z.Position.X, z.Position.Y, c.X, c.Y,
                            SwarmAlgorithmicOptManager.FormatKinematicDiagForTrace(z)));
                    }
                    _zombieScratch.Clear();
                    _zombiesWriter.Flush();
                }

                if (allowFlush && tick != _lastFlushedTick && (tick % 5 == 0 || tick >= TestHarnessConfig.TraceTickEnd - 2))
                {
                    _lastFlushedTick = tick;
                    _summaryWriter?.Flush();
                    _unitsWriter?.Flush();
                    _zombiesWriter?.Flush();
                }
            }
        }

        private static void EnsureWritersOpened()
        {
            if (_summaryWriter != null) return;
            try
            {
                string dir = TestHarnessConfig.OutputDirectory;
                if (string.IsNullOrEmpty(dir))
                    dir = GameBridge.GetSavesDirectory();
                if (string.IsNullOrEmpty(dir))
                    dir = AppDomain.CurrentDomain.BaseDirectory;

                string role = !string.IsNullOrWhiteSpace(TestHarnessConfig.Role)
                    ? TestHarnessConfig.Role.Trim()
                    : (CoopSessionManager.Transport?.IsHost == true ? "host" : "client");

                string sumPath = Path.Combine(dir, $"coop_trace_summary_{role}.txt");
                _summaryWriter = new StreamWriter(new FileStream(sumPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), Encoding.UTF8, 65536);

                if (TestHarnessConfig.TraceDetailEnd >= TestHarnessConfig.TraceDetailStart && TestHarnessConfig.TraceDetailStart > 0)
                {
                    EnsureUnitsWriterOpened();
                    EnsureZombiesWriterOpened();
                }

                ModLogger.Info($"[TickBisectionTracer] Tracing window={TestHarnessConfig.TraceTickStart}..{TestHarnessConfig.TraceTickEnd} detail={TestHarnessConfig.TraceDetailStart}..{TestHarnessConfig.TraceDetailEnd} -> {sumPath}");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[TickBisectionTracer] Open writers failed: {ex.Message}");
                CloseWritersNoThrow();
            }
        }

        private static void EnsureUnitsWriterOpened()
        {
            if (_unitsWriter != null) return;
            try
            {
                string dir = TestHarnessConfig.OutputDirectory;
                if (string.IsNullOrEmpty(dir))
                    dir = GameBridge.GetSavesDirectory();
                if (string.IsNullOrEmpty(dir))
                    dir = AppDomain.CurrentDomain.BaseDirectory;

                string role = !string.IsNullOrWhiteSpace(TestHarnessConfig.Role)
                    ? TestHarnessConfig.Role.Trim()
                    : (CoopSessionManager.Transport?.IsHost == true ? "host" : "client");

                string unitPath = Path.Combine(dir, $"coop_trace_units_{role}.txt");
                _unitsWriter = new StreamWriter(new FileStream(unitPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), Encoding.UTF8, 65536);
            }
            catch { }
        }

        private static void EnsureZombiesWriterOpened()
        {
            if (_zombiesWriter != null) return;
            try
            {
                string dir = TestHarnessConfig.OutputDirectory;
                if (string.IsNullOrEmpty(dir))
                    dir = GameBridge.GetSavesDirectory();
                if (string.IsNullOrEmpty(dir))
                    dir = AppDomain.CurrentDomain.BaseDirectory;

                string role = !string.IsNullOrWhiteSpace(TestHarnessConfig.Role)
                    ? TestHarnessConfig.Role.Trim()
                    : (CoopSessionManager.Transport?.IsHost == true ? "host" : "client");

                string zombiePath = Path.Combine(dir, $"coop_trace_zombies_{role}.txt");
                _zombiesWriter = new StreamWriter(new FileStream(zombiePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), Encoding.UTF8, 65536);
            }
            catch { }
        }

        private static void CloseWritersNoThrow()
        {
            try { _summaryWriter?.Flush(); _summaryWriter?.Dispose(); } catch { }
            try { _unitsWriter?.Flush(); _unitsWriter?.Dispose(); } catch { }
            try { _zombiesWriter?.Flush(); _zombiesWriter?.Dispose(); } catch { }
            _summaryWriter = null;
            _unitsWriter = null;
            _zombiesWriter = null;
        }

        private static ulong MixEntityPos(DXEntity e)
        {
            ulong x = e.ID * 11400714819323198485UL;
            x ^= (ulong)FloatBits(e.Position.X) * 0x9E3779B97F4A7C15UL;
            x ^= ((ulong)FloatBits(e.Position.Y) << 17) * 0xBF58476D1CE4E5B9UL;
            x ^= x >> 30;
            x *= 0xBF58476D1CE4E5B9UL;
            x ^= x >> 27;
            return x;
        }

        private static void FnvMix64(ref ulong h, ulong v)
        {
            h ^= v;
            h *= 1099511628211UL;
        }

        private static void FnvMix32(ref ulong h, uint v)
        {
            h ^= v;
            h *= 1099511628211UL;
        }

        private static unsafe uint FloatBits(float v) => *(uint*)&v;
    }
}
