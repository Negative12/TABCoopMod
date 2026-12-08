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
    public struct SnapshotProgressUiState
    {
        public bool Active;
        public float Progress01;
        public string Title;
        public string Detail;
    }

    public enum LobbyRoomPhase : byte
    {
        Idle = 0,
        InLobby = 1,
        HostSelectingMenu = 2,
        HostLoadingLevel = 3,
        InGame = 4
    }

    public enum HostLaunchKind : byte
    {
        None = 0,
        NewSurvival = 1,
        LoadSave = 2,
        CustomMap = 3
    }

    public enum LobbyHostNoticeType : byte
    {
        PhaseChanged = 1,
        ReturnToLobby = 2
    }

    internal enum PauseSyncControlOp : byte
    {
        SetCountdownEnabledRequest = 1,
        CountdownEnabledSync = 2,
        ResumeCountdownRequest = 3,
        CountdownStateSync = 4
    }

    /// <summary>
    /// Orchestrates the Archon Mode Co-op Session:
    /// 1. Initial & Resync Save-Stream Transfer (.zxsav + .zxcheck chunked over Reliable channel)
    /// 2. 30Hz Lockstep Command Turn Synchronization (works both when Running and when Paused!)
    /// 3. Periodic 60-Tick StateHash verification & Auto-Resync trigger
    /// 4. 20Hz Unreliable Ally Cursor & Minimap Camera Viewport broadcast
    /// </summary>
    public static partial class CoopSessionManager
    {
        public const int ChunkSizeBytes = 32768; // 32 KB per reliable packet
        public const int SyncSeed = 20261109;

        public static INetworkTransport Transport { get; private set; }
        public static bool IsSessionActive => Transport != null && Transport.IsActive;
        public static bool IsInSyncedLevel { get; private set; }
        public static bool IsInSyncBarrier =>
            IsSessionActive && !IsInSyncedLevel &&
            (_hostSnapshotReloadPending || _awaitingSnapshotLoad || _awaitingClientSnapshotAck
             || _pendingClientSnapshotLoadPath != null || _pendingHostSnapshotExport
             || GameBridge.CurrentLevelState != null);
        public static bool IsGameplayInputLocked => IsInSyncBarrier;
        public static int CurrentSessionSeed { get; private set; } = SyncSeed;
        public static LobbyRoomPhase RoomPhase { get; private set; } = LobbyRoomPhase.Idle;
        public static CoopBalancePreset BalancePreset { get; private set; } = CoopBalancePreset.Balanced;
        // 0 = auto (actual player count, capped at MaxBalanceEnhancementPlayers); 2/3 = explicit scaling tier.
        public static int BalanceEnhancementPlayers { get; private set; } = 0;
        /// <summary>
        /// Number of assignable faction/slot ids for the current mode.
        /// Multi-faction uses CoopLimits.MaxFactions (default 3); Archon uses CoopLimits.MaxPlayers (6).
        /// </summary>
        public static int MaxFactionSlots =>
            GameMode == CoopGameMode.MultiFaction ? CoopLimits.MaxFactions : CoopLimits.MaxPlayers;
        /// <summary>
        /// Transport-level local player id (1..MaxPlayers). Distinct from CommandInterceptor.LocalPlayerId
        /// which represents the active in-game FactionId (1..MaxFactions) in Multi-Faction mode.
        /// </summary>
        public static byte LocalTransportPlayerId =>
            (Transport != null && Transport.LocalPlayerId >= 1)
                ? Transport.LocalPlayerId
                : (CommandInterceptor.LocalPlayerId >= 1 ? CommandInterceptor.LocalPlayerId : (byte)1);
        public static CoopGameMode GameMode { get; private set; } = CoopGameMode.Archon;
        public static MultiFactionDefeatRule DefeatRule { get; private set; } = MultiFactionDefeatRule.AllBasesLost;
        public static MultiFactionSpawnMode SpawnMode { get; private set; } = MultiFactionSpawnMode.Separated;
        public static bool ResumeCountdownEnabled { get; private set; } = true;
        public static bool IsMultiFactionActive => IsSessionActive && GameMode == CoopGameMode.MultiFaction;
        public static HostLaunchKind HostLaunchIntent { get; private set; } = HostLaunchKind.None;
        public static string HostActionHint { get; private set; } = string.Empty;
        public static bool ShouldOpenLobbyOnMainMenu { get; set; }
        public static string HostOriginalSaveName { get; private set; } = string.Empty;

        public sealed class DisconnectedPeerReservation
        {
            public ulong SteamId64;
            public string PlayerName;
            public byte FactionSlot;
            public double DisconnectedAtTicks;
        }

        public static readonly List<DisconnectedPeerReservation> DisconnectedMatchPeers = new List<DisconnectedPeerReservation>();
        public static bool HasDisconnectAlert { get; private set; }
        public static byte DisconnectAlertSlot { get; private set; }
        public static string DisconnectAlertPlayerName { get; private set; } = string.Empty;
        public static bool DisconnectAlertDismissed { get; set; }

        // Local loopback network fluctuation simulation (only applies to LocalTcpLoopbackTransport).
        public static bool LocalChaosEnabled { get; private set; }
        public static int LocalChaosLatencyMs { get; private set; } = 80;
        public static int LocalChaosJitterMs { get; private set; } = 20;
        public static double LocalChaosLossRate { get; private set; } = 0.02;
        public static bool IsLocalChaosLockedByEnv => TestHarnessConfig.HasChaos;
        public static bool IsLocalLoopbackSession =>
            UnwrapTransport() is LocalTcpLoopbackTransport loop && !loop.IsLanMode;
        public static bool IsLanSession =>
            UnwrapTransport() is LocalTcpLoopbackTransport lan && lan.IsLanMode;

        /// <summary>
        /// True only for genuinely local transports (same-machine loopback, LAN TCP peers, or Steam
        /// peers upgraded onto LAN/Virtual-LAN TCP with &lt;=15ms RTT) with chaos injection disabled.
        /// In this case the host keeps input delay at one tick instead of treating frame-scheduling
        /// jitter as WAN latency.
        /// </summary>
        public static bool IsFastLocalPath
        {
            get
            {
                if (Transport == null) return false;
                if (Transport is ChaosTransport chaos && chaos.IsChaosActive) return false;

                var unwrapped = UnwrapTransport();
                if (unwrapped is LocalTcpLoopbackTransport local)
                {
                    if (!local.IsLanMode) return true;
                    if (!local.IsHost)
                    {
                        if (!local.IsLoopbackOrPrivateLanTarget) return false;
                        // Mixed rooms (e.g. LAN + frp WAN) raise InputDelayTicks above 1t, and
                        // Client-to-Host frp tunnels still appear as 127.0.0.1 despite WAN RTT.
                        return InputDelayTicks <= MinInputDelayTicks
                            && (LocalRttToHostMs < 0.0 || LocalRttToHostMs <= 15.0);
                    }

                    var peers = Transport.ConnectedPeers;
                    if (peers == null || peers.Count == 0) return false;

                    double now = DXHelper_Environment.Ticks;
                    bool hasClient = false;
                    for (int i = 0; i < peers.Count; i++)
                    {
                        var p = peers[i];
                        if (p == null || p.PlayerId == 1) continue;
                        hasClient = true;
                        if (!p.IsLocalOrPrivateLan) return false;
                        if (_peerSmoothedRttMs.TryGetValue(p.PlayerId, out double peerRtt)
                            && _peerRttSampleTicks.TryGetValue(p.PlayerId, out double sampleTs)
                            && (now - sampleTs <= RttStalePeerMs || now < sampleTs)
                            && peerRtt > 15.0)
                        {
                            return false;
                        }
                    }
                    return hasClient;
                }

                if (unwrapped is SteamP2PTransport steam)
                {
                    if (!steam.IsHost)
                    {
                        if (!steam.IsPeerLanTcpActive(1)) return false;
                        return InputDelayTicks <= MinInputDelayTicks
                            && (LocalRttToHostMs < 0.0 || LocalRttToHostMs <= 15.0);
                    }

                    var peers = Transport.ConnectedPeers;
                    if (peers == null || peers.Count == 0) return false;

                    double now = DXHelper_Environment.Ticks;
                    bool hasClient = false;
                    for (int i = 0; i < peers.Count; i++)
                    {
                        var p = peers[i];
                        if (p == null || p.PlayerId == 1) continue;
                        hasClient = true;
                        if (!p.IsLocalOrPrivateLan && !steam.IsPeerLanTcpActive(p.PlayerId)) return false;
                        if (_peerSmoothedRttMs.TryGetValue(p.PlayerId, out double peerRtt)
                            && _peerRttSampleTicks.TryGetValue(p.PlayerId, out double sampleTs)
                            && (now - sampleTs <= RttStalePeerMs || now < sampleTs)
                            && peerRtt > 15.0)
                        {
                            return false;
                        }
                    }
                    return hasClient;
                }

                return false;
            }
        }

        public static INetworkTransport UnwrapTransport(INetworkTransport transport = null)
        {
            var t = transport ?? Transport;
            while (t is ChaosTransport chaos)
                t = chaos.InnerTransport;
            return t;
        }
        private static volatile bool _pendingClientReturnToMainMenu;
        private static volatile bool _suppressReturnNotice;
        private static readonly List<PeerInfo> _lobbyRoster = new List<PeerInfo>();

        public static IReadOnlyList<PeerInfo> LobbyRoster => _lobbyRoster;
        public static event Action LobbyStateChanged;

        public static bool EnableAutoResync = true;
        // Host-authoritative async correction radius. Host positions are valid on the client because
        // static terrain/buildings are identical, so diverged units up to this distance are snapped back.
        public const float MinAsyncPosSnapCells = 0.06f;
        public const float MaxAsyncNudgeCells = 8.0f;
        public const float MaxAsyncTeleportCells = 8.0f;
        public const float MaxAsyncZombieSnapCells = 16.0f;
        public const float MaxWildernessZombieSnapCells = 56.0f;
        public const float MaxUnshiftedPlayerUnitSnapCells = 96.0f;
        public const float MaxIdCollisionDistCells = 24.0f;
        public const double AsyncPosAlignCooldownMs = 2000.0;
        public const double AsyncSoftPosAlignCooldownMs = 2000.0;
        public const int EntityPosRealignCooldownTicks = 55;
        public const int PlayerUnitPosRealignCooldownTicks = 45;
        public const float BossFastAlignDeadzoneCells = 0.15f;
        public const int MaxBossFastSyncEntries = 64;
        private const int MaxStragglerCleanupPerEpoch = 384;
        private const int MaxDynamicSpawnsPerEpoch = 256;

        private const byte SampleKindOtherStatic = 0;
        private const byte SampleKindStructure = 1;
        private const byte SampleKindDynamicNonZombie = 2;
        private const byte SampleKindDynamicZombie = 3;

        private static byte EncodeSampleKind(in StateHasher.EntityPosSample s)
        {
            if (s.IsDynamic)
                return s.IsZombie ? SampleKindDynamicZombie : SampleKindDynamicNonZombie;
            return s.IsStructure ? SampleKindStructure : SampleKindOtherStatic;
        }

        // Per-owner differential alignment (docs/11 Section 1)
        public static bool EnableReverseUnitAlign = false;        // Single Host authority eliminates Client->Host->Client3 ping-pong & unvalidated Host jumps
        public const int OwnershipLeaseTicks = 300;               // 10s base lease
        public const int ActiveMoveOwnershipCapTicks = 1800;    // 60s lease cap while unit is still marching/executing an order
        public const int OwnershipIdleGraceTicks = 90;            // 3s idle grace after last order
        public const float SelfOwnedHostOverrideThreshold = 1.50f; // Converge smoothly before units run away >= 3.5 cells
        public const float ReverseAlignMinThreshold = 0.25f;      // Keep Host/Client owned squad within ~0.2-0.3 cells
        public const int MaxReverseAlignUnitsPerReport = 64;
        private const int MaxFavorKillsPerEpoch = 1024;
        private const int MaxFavorKeepFarPerEpoch = 512;
        private const int MaxIsolatedTypeCollisions = 8;

        // Multi-Faction & Archon controller-authoritative unit sync & unverified direct client zombie kills
        public static bool EnableMultiFactionOwnerUnitAlign = true;
        public static bool EnableArchonStickyOwnerSync = true;
        public static bool EnableClientDirectZombieKill = true;
        public const int FactionUnitPosSyncIntervalTicks = 15; // 0.5s at 30Hz
        public const int FactionPosHistoryDepth = 16;          // 240 ticks (8s) same-tick history
        public const float FactionUnitAlignDeadzoneCells = 0.35f;
        public const float FactionUnitHardPathResetCells = 1.50f;
        public const int MaxFactionUnitsPerSync = 512;
        public const int MaxArchonStickyOwnedUnits = 4096;
        public const int MaxDirectZombieKillBatch = 256;
        public const int MaxRemoteZombieKillMemory = 4096;

        public static bool IsControllerUnitPosSyncActive =>
            IsSessionActive
            && IsInSyncedLevel
            && EnableAsyncPosAlign
            && !IsStrictMode
            && (IsMultiFactionActive ? EnableMultiFactionOwnerUnitAlign : EnableArchonStickyOwnerSync);

        public static bool IsDirectZombieKillSyncActive =>
            IsSessionActive
            && IsInSyncedLevel
            && EnableAsyncPosAlign
            && !IsStrictMode
            && EnableClientDirectZombieKill;

        public static bool IsArchonStickyOwnerSyncActive =>
            IsSessionActive
            && IsInSyncedLevel
            && !IsMultiFactionActive
            && EnableArchonStickyOwnerSync;

        public static bool IsArchonStickyOwnerRingsActive =>
            IsArchonStickyOwnerSyncActive;

        public static bool HasVersionMismatch { get; private set; }
        public static string VersionMismatchSummary { get; private set; } = string.Empty;
        public static bool HasLocalExternalModsConflict { get; private set; }
        public static string LocalExternalModsSummary { get; private set; } = string.Empty;
        public static string LocalClientSafeModsSummary { get; private set; } = string.Empty;
        private static readonly HashSet<string> _versionMismatchAlertedKeys = new HashSet<string>();
        private static string _pendingVersionMismatchAlert;
        private static bool _externalModsBannerLogged;
        public static string SteamLobbyError { get; private set; } = string.Empty;
        private static string _pendingSteamLobbyErrorAlert;

        // Tiered reload policy (async_align). Positions / HP / aggro / projectiles / 5-resource econ /
        // production queues / small structure & entity deltas are corrected continuously without pausing;
        // only sustained or large-scale divergence forces a full reload.
        private const int EconReloadStreak = 3;              // ~6s persistent time/clock mismatch (L3 hard)
        private const int CcStateReloadStreak = 2;           // ~4s CommandCenter alive/infected/exile mismatch (L3 hard)
        private const int AsyncEconFallbackStreak = 6;       // ~12s fallback if async econ/prod/resv fails to converge (L2 soft)
        private const int InfectionCascadeReloadStreak = 3;  // ~6s un-converged building infection expansion (L2 soft)
        private const int SevereInfectionL3PerEpoch = 6;     // >=6 infected buildings/epoch x3 -> L3 hard reload
        private const int SevereInfectionCascadePerEpoch = 12; // Require >=2 consecutive epochs when >=12 structures repaired per epoch (L3 hard)
        private const int StructuralReloadStreak = 6;        // ~12s non-zombie structural delta beyond tolerance (L2 soft)
        private const int SevereStructuralL3Delta = 32;      // >32 non-zombie delta x4 -> L3 hard reload
        private const int SevereStructuralL3Streak = 4;
        private const int MissingEntityReloadStreak = 6;     // ~12s bidirectional unresolved missing entities (L2 soft)
        private const int SevereParallelBattlefieldMissing = 250; // >=250 unresolved missing entities x4 -> L3 hard reload
        private const int SevereParallelBattlefieldStreak = 4;
        private const int IdCollisionReloadStreak = 3;       // ~6s confirmed cross-type / severe ID-shift collisions (L3 hard)
        private const int MildIdCollisionReloadStreak = 8;   // ~16s unresolved 1..8 isolated type collisions blocking struct align (L2 soft)
        private const int IdDriftReloadStreak = 8;           // ~16s unbroken >8192 SyncedIdCounter runaway (L3 hard)
        private const int WidePosReloadStreak = 6;           // ~12s un-diluted near-player drift after corrections (L2 soft)
        private const int SevereNearPosL3Streak = 4;         // >=100 near-player entities >2.0 cells x4 -> L3 hard reload
        private const int HeavySwarmAwakeDynamicThreshold = 12000;
        private const int HeavySwarmAggroThreshold = 2500;
        private const double HardResyncSafetyFloorMs = 20000.0;
        private const double StructuralResyncCooldownMs = 120000.0;
        private const double LongPeriodRealignMs = 300000.0; // 5 min continuous non-zombie substantive divergence
        private const double ManualResyncAdvisoryIntervalMs = 45000.0;
        private static double _lastManualResyncAdvisoryTicks = -100000.0;

        private static bool IsHeavyActiveSwarmForReloadDeferral(int aggroZombieCount)
        {
            int awakeDyn = Math.Max(0, LockstepClock.SyncedDynamicBodyCount - ZombieSimulationLodManager.LastTickDormantZombieCount);
            return awakeDyn >= HeavySwarmAwakeDynamicThreshold || aggroZombieCount >= HeavySwarmAggroThreshold;
        }

        private static void ShowLocalL2ManualAdvisoryBanner(string reasonTag, bool fromHostBroadcast)
        {
            double now = DXHelper_Environment.Ticks;
            if (!fromHostBroadcast && now >= _lastManualResyncAdvisoryTicks && (now - _lastManualResyncAdvisoryTicks) < ManualResyncAdvisoryIntervalMs)
                return;
            _lastManualResyncAdvisoryTicks = now;
            ModLogger.Warn($"[CoopSessionManager] L2 advisory surfaced ({reasonTag}, remote={fromHostBroadcast}): suggesting manual F9 sync during combat lull.");
            GameBridge.ShowTopBanner("检测到局部状态偏差（后台修补中），建议在战斗间隙按 F9 手动同步", Color.Gold, 4000);
        }

        private static void EmitManualResyncAdvisoryBanner(string reasonTag)
        {
            double now = DXHelper_Environment.Ticks;
            if (now >= _lastManualResyncAdvisoryTicks && (now - _lastManualResyncAdvisoryTicks) < ManualResyncAdvisoryIntervalMs)
                return;
            ShowLocalL2ManualAdvisoryBanner(reasonTag, fromHostBroadcast: false);
            if (Transport != null && Transport.IsHost && Transport.ConnectedPeers != null && Transport.ConnectedPeers.Count > 1)
            {
                string tagCopy = reasonTag ?? "drift";
                Transport.Broadcast(SendChannel.ReliableCommand, PacketType.L2ManualResyncAdvisory, w => w.Write(tagCopy));
            }
        }

        private sealed class PeerDesyncStreakState
        {
            public int VerifiedChecksumCycles;
            public bool EconEarlyBypassUsed;
            public int ConsecutiveProjOnlyMismatch;
            public int ConsecutiveHardMismatch;
            public int ConsecutivePosExceeded;
            public int ConsecutiveEconMismatch;
            public int ConsecutiveCcStateMismatch;
            public int ConsecutiveAsyncEconMismatch;
            public int ConsecutiveStructuralMismatch;
            public int ConsecutiveSevereStructuralMismatch;
            public int ConsecutiveMissingOnClient;
            public int ConsecutiveSevereMissingBattlefield;
            public int ConsecutiveIdCounterDrift;
            public int ConsecutiveIdCollisions;
            public int ConsecutiveMildIdCollisions;
            public int ConsecutiveUnalignedBoss;
            public int ConsecutiveSubCoarsePosDrift;
            public int ConsecutiveResDiffEpochs;
            public int ConsecutiveInfectionCascade;
            public int ConsecutiveSevereInfectionCascade;
            public int ConsecutiveSevereNearPosDrift;
            public int LastClientMissingOnClient;
            public int LastClientMissingOnHost;
            public double DivergedSinceTicks = -1.0;

            /// <summary>
            /// Clears only checksum-epoch streaks on an exact Stage-1 FullHash match; keeps
            /// VerifiedChecksumCycles, EconEarlyBypassUsed, and async PosDriftStatsReport counters intact.
            /// </summary>
            public void ResetChecksumMatchStreaks()
            {
                ConsecutiveProjOnlyMismatch = 0;
                ConsecutiveHardMismatch = 0;
                ConsecutiveEconMismatch = 0;
                ConsecutiveCcStateMismatch = 0;
                ConsecutiveAsyncEconMismatch = 0;
                ConsecutiveStructuralMismatch = 0;
                ConsecutiveSevereStructuralMismatch = 0;
                ConsecutiveIdCounterDrift = 0;
                ConsecutiveSubCoarsePosDrift = 0;
                ConsecutiveResDiffEpochs = 0;
                DivergedSinceTicks = -1.0;
            }

            public void Reset()
            {
                VerifiedChecksumCycles = 0;
                EconEarlyBypassUsed = false;
                ConsecutiveProjOnlyMismatch = 0;
                ConsecutiveHardMismatch = 0;
                ConsecutivePosExceeded = 0;
                ConsecutiveEconMismatch = 0;
                ConsecutiveCcStateMismatch = 0;
                ConsecutiveAsyncEconMismatch = 0;
                ConsecutiveStructuralMismatch = 0;
                ConsecutiveSevereStructuralMismatch = 0;
                ConsecutiveMissingOnClient = 0;
                ConsecutiveSevereMissingBattlefield = 0;
                ConsecutiveIdCounterDrift = 0;
                ConsecutiveIdCollisions = 0;
                ConsecutiveMildIdCollisions = 0;
                ConsecutiveUnalignedBoss = 0;
                ConsecutiveSubCoarsePosDrift = 0;
                ConsecutiveResDiffEpochs = 0;
                ConsecutiveInfectionCascade = 0;
                ConsecutiveSevereInfectionCascade = 0;
                ConsecutiveSevereNearPosDrift = 0;
                LastClientMissingOnClient = 0;
                LastClientMissingOnHost = 0;
                DivergedSinceTicks = -1.0;
            }
        }

        private static readonly Dictionary<byte, PeerDesyncStreakState> _peerDesyncStates =
            new Dictionary<byte, PeerDesyncStreakState>();

        private static PeerDesyncStreakState GetOrCreatePeerDesyncState(byte peerId)
        {
            if (!_peerDesyncStates.TryGetValue(peerId, out var st))
            {
                st = new PeerDesyncStreakState();
                _peerDesyncStates[peerId] = st;
            }
            return st;
        }

        private static void ResetPeerDesyncState(byte peerId)
        {
            if (_peerDesyncStates.TryGetValue(peerId, out var st))
                st.Reset();
        }

        // Periodic log throttling (verbose mode bypasses via ModLogger.IsVerbose)
        private const double ChecksumSummaryIntervalMs = 30000.0;
        private const double PosAlignLogIntervalMs = 30000.0;
        private static string _lastChecksumLogKind;
        private static double _lastChecksumMatchLogMs = -100000.0;
        private static double _lastChecksumTransientLogMs = -100000.0;
        private static double _lastChecksumSoftLogMs = -100000.0;
        private static double _lastPosDriftStatsLogMs = -100000.0;
        private static double _lastAsyncPosAlignLogMs = -100000.0;
        private static double _lastStage2FallbackLogMs = -100000.0;
        private static int _suppressedChecksumMatchCount;
        private static int _suppressedChecksumSoftCount;

        private static void ResetTieredResyncState()
        {
            _peerDesyncStates.Clear();
        }

        private static double GetPeerTimestamp(Dictionary<byte, double> map, byte peerId)
        {
            return map.TryGetValue(peerId, out double v) ? v : -100000.0;
        }

        private static double _lastAutoResyncTicks = -100000.0;
        private static readonly Dictionary<byte, double> _peerLastManualResyncRequestTicks = new Dictionary<byte, double>();
        private static readonly Dictionary<byte, double> _peerLastPosSyncSentTicks = new Dictionary<byte, double>();
        private static readonly Dictionary<byte, double> _peerLastFullPosAlignSentTicks = new Dictionary<byte, double>();
        private static readonly Dictionary<ulong, int> _lastEntityPosCorrectedTick = new Dictionary<ulong, int>();
        private static bool _desyncDumped;

        private static string EffectiveResyncMode =>
            string.IsNullOrEmpty(TestHarnessConfig.ResyncMode) ? "async_align" : TestHarnessConfig.ResyncMode.ToLowerInvariant();
        internal static bool IsStrictMode => EffectiveResyncMode == "strict";
        internal static bool EnableAsyncPosAlign => EffectiveResyncMode == "async_align";
        private static double AutoResyncCooldownMs =>
            TestHarnessConfig.ResyncCooldownMs > 0
                ? TestHarnessConfig.ResyncCooldownMs
                : (IsStrictMode ? 15000.0 : 180000.0);

        private static readonly List<NetCommand> _localOutgoingQueue = new List<NetCommand>();
        private static readonly List<NetCommand> _hostTurnBuffer = new List<NetCommand>();
        private static readonly SortedDictionary<int, List<NetCommand>> _hostSymmetricQueue =
            new SortedDictionary<int, List<NetCommand>>();

        // True network lockstep: Host stamps every command with TargetSimTick = simTick + InputDelayTicks
        // and broadcasts a heartbeat for EVERY tick (even empty), so all peers execute the same
        // commands on the same tick regardless of network latency. InputDelayTicks adapts cleanly
        // between 1..4 ticks based on smoothed peer RTT.
        public const int MinInputDelayTicks = 1;
        public const int MaxInputDelayTicks = 4;
        public static int InputDelayTicks { get; private set; } = 1;

        private static readonly int ForcedInputDelayTicks =
            int.TryParse(Environment.GetEnvironmentVariable("TABCOOP_FORCE_INPUT_DELAY"), out int forcedDelay) ? forcedDelay : 0;
        public static double CurrentSmoothedRttMs { get; private set; }
        public static double LocalRttToHostMs { get; private set; } = -1.0;

        public sealed class RoomPeerLinkSnapshot
        {
            public byte PlayerId;
            public string PlayerName;
            public string PathSummary;
            public string BulkPathSummary;
            public uint BulkKbps;
            public double RawRttMs;
            public double EstimatedActualDelayMs;
        }

        private static readonly Dictionary<byte, RoomPeerLinkSnapshot> _syncedRoomPeerLinks =
            new Dictionary<byte, RoomPeerLinkSnapshot>();
        private static readonly SortedDictionary<int, List<NetCommand>> _pendingTurnCommands =
            new SortedDictionary<int, List<NetCommand>>();
        private static TurnInputTickGate _networkGate = new TurnInputTickGate();
        private static int _hostLastBroadcastSimTick = -1;
        private static int _hostLastBroadcastTargetTick = -1;
        private static int _hostSealedPauseAtTick = -1;

        private const int HostTurnHistoryRingSize = 1024;
        private struct HostTurnHistorySlot
        {
            public int Seq;
            public byte[] Payload;
        }
        private struct BufferedTurnBroadcast
        {
            public int TargetTick;
            public List<NetCommand> Cmds;
        }
        private static readonly HostTurnHistorySlot[] _hostTurnHistoryRing = new HostTurnHistorySlot[HostTurnHistoryRingSize];
        private static int _hostTurnSeq;
        private static int _clientExpectedTurnSeq = 1;
        private static readonly SortedDictionary<int, BufferedTurnBroadcast> _clientOutOfOrderTurns = new SortedDictionary<int, BufferedTurnBroadcast>();
        private static double _lastTurnGapRequestTicks = -100000.0;
        private static double _lastSnapshotAckSentTicks = -100000.0;
        private static bool _hasSentSessionStartInLevel;
        private static int _lastSentSessionStartTick;
        private static int _lastSentSessionStartSeed;
        private static long _lastSentSessionStartIdCounter;
        private static byte _lastSentSessionStartDelay;
        private static byte _lastSentSessionStartProtoFlags;
        private static ushort _lastSentSessionStartPosQuant;
        private static ushort _lastSentSessionStartVelQuant;
        private static CoopBalancePreset _lastSentSessionStartPreset;
        private static byte _lastSentSessionStartSwarmOptFlags;
        private static ushort _lastSentSessionStartWaveCapDiv10;
        private static ushort _lastSentSessionStartFarKinMinDiv10;
        private static uint _rttPingSeq;
        private static double _lastRttProbeTicks = -100000.0;
        private static double _lastDelayAdjustTicks = -100000.0;
        private static readonly Dictionary<byte, double> _peerSmoothedRttMs = new Dictionary<byte, double>();
        private static readonly Dictionary<byte, double> _peerRttSampleTicks = new Dictionary<byte, double>();
        private static readonly Dictionary<byte, int> _peerLastSimTick = new Dictionary<byte, int>();
        private static readonly Dictionary<byte, double> _peerLastSimTickWallMs = new Dictionary<byte, double>();
        private static readonly Dictionary<byte, double> _peerSmoothedMsptMs = new Dictionary<byte, double>();
        private static readonly Dictionary<byte, double> _peerSmoothedFrameMs = new Dictionary<byte, double>();
        private static byte _syncedRoomBottleneckPid;
        private static byte _syncedRoomBottleneckKind;
        private const byte BottleneckKind_None = 0;
        private const byte BottleneckKind_Compute = 1;
        private const byte BottleneckKind_FrameRate = 2;
        private const byte BottleneckKind_Network = 3;
        private const double RttProbeIntervalMs = 500.0;
        private const double RttStalePeerMs = 5000.0;
        private const double ClientLagStaleMs = 3500.0;
        private const int HostBackpressureSlowLagTicks = 5;
        private const int HostBackpressureHoldLagTicks = 9;
        private const double DelayAdjustCooldownMs = 1500.0;
        private static int _gateLastObservedTick = -1;
        private static double _gateWaitStartTicks = -1.0;
        private static double _gateLastWarnTicks = -1.0;
        private static double GateTimeoutMs => 3000.0 * Testing.TestHarnessConfig.TimeoutScale;
        private static bool _pendingOpenGameMenuAfterPause;
        private static double _pendingOpenGameMenuRequestedAtTicks = -1.0;
        private static bool _allowDirectGameMenuOpenOnce;
        private static bool _coopGameMenuModalOpened;
        private static double _lastManualResyncRequestTicks = -100000.0;
        private const double GameMenuPauseWaitTimeoutMs = 1500.0;
        private const double ManualResyncCooldownMs = 5000.0;
        private static int _hostWaitLastTick = -1;
        private static double _hostWaitLastTickChangeTicks = -1000.0;
        private static double _hostWaitLastLogTicks = -1000.0;
        private static double _hostWaitLastBannerTicks = -1000.0;
        public static bool HostWaitStatusActive { get; private set; }
        public static string HostWaitStatusText { get; private set; } = string.Empty;

        private static bool _awaitingSnapshotLoad;
        private static bool _awaitingClientSnapshotAck;
        private static double _awaitingClientAckStartTicks = -1.0;
        private static bool _hostSnapshotReloadPending;
        private static bool _hostWaitingOwnReload;
        private static bool _clientSnapshotAckReceived;
        private static readonly HashSet<byte> _clientSnapshotAckPeers = new HashSet<byte>();
        private static bool _deferredSessionStartPending;
        private static int _deferredSessionStartTick;
        private static int _deferredSessionStartSeed;
        private static long _deferredSessionStartIdCounter;
        private static byte _deferredSessionStartHostDelay;
        private static byte _deferredSessionStartProtoFlags;
        private static ushort _deferredSessionStartPosQuant;
        private static ushort _deferredSessionStartVelQuant;
        private static byte _deferredSessionStartParallelWorkers;
        private static CoopBalancePreset _deferredSessionStartBalancePreset;
        private static byte _deferredSessionStartSwarmOptFlags;
        private static ushort _deferredSessionStartWaveCapDiv10;
        private static ushort _deferredSessionStartFarKinMinDiv10;
        private static bool _hasEnteredSyncedLevelInMatch;
        private static ulong[][] _pendingResyncSelectionGroups;
        private static bool _lateJoinInProgress;
        private static byte _lateJoinPeerId;
        private static bool _lateJoinForcedPause;
        private static bool _lateJoinWasAlreadyPaused;
        private static string _pendingJoinRejectReason;
        public static bool IsHostSnapshotReloadPending => _hostSnapshotReloadPending;
        public static bool IsSnapshotReloadOrBarrierInProgress =>
            _hostSnapshotReloadPending
            || _hostWaitingOwnReload
            || _awaitingSnapshotLoad
            || _awaitingClientSnapshotAck
            || _clientWaitingSessionStartAfterAck
            || _pendingHostSnapshotExport
            || _deferredSessionStartPending
            || !string.IsNullOrEmpty(_pendingClientSnapshotLoadPath);
        private static bool IsAnySnapshotSyncActive =>
            LockstepClock.LoadingLevel
            || GameBridge.IsGameLoading()
            || _pendingHostSnapshotExport
            || _awaitingClientSnapshotAck
            || _hostSnapshotReloadPending
            || _hostWaitingOwnReload
            || _awaitingSnapshotLoad
            || _lateJoinInProgress;

        // Deferred work: never export/load from inside a deep engine callback (LevelLoadComplete
        // postfix / network PollEvents). Doing the ZIP save from that stack exhausted the 1 MB main
        // thread stack (0xc00000fd) and re-entered the session callbacks.
        private static bool _pendingHostSnapshotExport;
        private static string _pendingClientSnapshotLoadPath;
        private static byte[] _pendingBroadcastSavBytes;
        private static string _pendingBroadcastChkText;
        private static int _pendingBroadcastSeed;
        private static long _pendingBroadcastIdCounter;
        private static bool _kickingLoadFade;
        private static int _loadFadeKickFrames;
        private static double _loadFadeKickStartTicks = -1.0;
        private static double LoadFadeTimeoutMs => 90000.0 * Testing.TestHarnessConfig.TimeoutScale;

        // Snapshot receive buffer on Client. Chaos/jitter can deliver chunks out of order (even
        // before SnapshotBegin), so buffer by index and assemble in order once all are present.
        private static readonly Dictionary<int, byte[]> _incomingChunks = new Dictionary<int, byte[]>();
        private static int _expectedChunks;
        private static int _expectedSaveBytes;
        private static string _incomingCheckContent = string.Empty;
        private static int _incomingRandomSeed = 1337;
        private static long _incomingEntityIdCounter;
        private static double _lastSnapshotRxTicks = -1.0;
        private static double _lastSnapshotChunkRequestTicks = -1.0;
        private static double _firstUnheadedChunkRxTicks = -1.0;
        private static double _clientHostLoadingPhaseSinceTicks = -1.0;
        private static int _clientReceivedSnapshotBytes;
        private static int _clientRxLastSampleBytes;
        private static double _clientRxLastSampleTicks = -1.0;
        private static double _clientSmoothedRxBps;
        private static bool _clientWaitingSessionStartAfterAck;
        private static int _lastAssembledSaveBytes;
        private static int _lastAssembledChunks;
        private static string _lastAssembledCheckContent = string.Empty;
        private static int _lastAssembledSeed;
        private static long _lastAssembledIdCounter;
        private static double _lastAssembledAtTicks = -1.0;

        private static double SnapshotAckPostTransferTimeoutMs => 90000.0 * Testing.TestHarnessConfig.TimeoutScale;
        private static int _snapshotTxTotalBytes;
        private static readonly Dictionary<byte, long> _hostPeerLastPendingBytes = new Dictionary<byte, long>();
        private static readonly Dictionary<byte, long> _hostPeerMinPendingBytes = new Dictionary<byte, long>();
        private static readonly Dictionary<byte, double> _hostPeerTxRateBps = new Dictionary<byte, double>();
        private static readonly Dictionary<byte, double> _hostPeerLastRateSampleTicks = new Dictionary<byte, double>();

        public static bool IsClientReceivingSnapshot =>
            IsSessionActive && Transport != null && !Transport.IsHost && (_expectedChunks > 0 || _incomingChunks.Count > 0);

        private static byte[] _activeSnapshotSavBytes;
        private static int _activeSnapshotTotalChunks;
        private static string _activeSnapshotCheckContent = string.Empty;
        private static int _activeSnapshotSeed;
        private static long _activeSnapshotIdCounter;

        // Ally Cursor & Camera State
        public sealed class AllyVisualState
        {
            public byte PlayerId;
            public PointF MouseWorldPosition;
            public RectangleF CameraWorldArea;
            public DateTime LastUpdatedUtc;
        }

        public sealed class TickDigestRecord
        {
            public StateHasher.LevelStateSnapshotDigest Digest;
            public string Summary;
            public List<OwnedUnitPosSample> OwnedUnits;
            public long SyncedIdCounter;
            public bool HasFullDetail = true;
            public bool DetailUnavailable;
            public bool DetailRequested;
            public double DetailRequestedAtMs;
            public ulong DetailMixHash;
        }

        private struct UnitOwnershipEntry
        {
            public byte PlayerId;
            public int LastOrderTick;
        }

        public struct OwnedUnitPosSample
        {
            public ulong Id;
            public float X;
            public float Y;
        }

        private sealed class PendingReverseAlignApply
        {
            public int Generation;
            public byte SenderPlayerId;
            public int Tick;
            public List<OwnedUnitPosSample> Units;
        }

        private sealed class PosSyncReceiveBuffer
        {
            public int SimTick;
            public bool ApplyCorrection;
            public int TotalChunks;
            public int CompressedTotalLen;
            public readonly Dictionary<int, byte[]> Chunks = new Dictionary<int, byte[]>();
        }

        private struct EntityDeltaFix
        {
            public ulong Id;
            public float Dx;
            public float Dy;
        }

        private struct EntityLifeFix
        {
            public ulong Id;
            public int Delta;
            public bool Kill;
            public byte ExpectedTeamFilter; // 0 = any, 1 = dynamic non-zombie, 2 = dynamic zombie, 3 = structure, 4 = other static
        }

        private sealed class OutgoingPosSyncBatch
        {
            public int Generation;
            public byte TargetPlayerId;
            public int Seq;
            public int Tick;
            public bool ApplyCorrection;
            public int TotalCompressedLen;
            public List<byte[]> Chunks;
        }

        private struct TechEntry
        {
            public int CommandId;
            public int Count;
        }

        private struct TechFixItem
        {
            public byte PlayerId; // 0 = Archon ZXLevelState, 1..3 = MultiFaction ledger
            public int CommandId;
            public int ExpectedClientCount;
            public int HostCount;
        }

        private struct FactionEconEntry
        {
            public byte PlayerId;
            public int Gold, Wood, Stone, Iron, Oil;
            public int FoodReserved, WorkersReserved, EnergyReserved;
            public int WoodProdRes, StoneProdRes, IronProdRes, OilProdRes;
            public TechEntry[] Techs;
        }

        private struct EconSnapshot
        {
            public int Gold, Wood, Stone, Iron, Oil;
            public int FoodReserved, WorkersReserved, EnergyReserved;
            public int WoodProdRes, StoneProdRes, IronProdRes, OilProdRes;
            public FactionEconEntry[] Factions;
            public TechEntry[] Techs;
            public bool HasCoopTechState;
            public ulong CoopTechPackedState;
        }

        private struct StructSampleMeta
        {
            public ulong Id;
            public ulong TemplateId;
            public int CellX;
            public int CellY;
            public byte Width;
            public byte Height;
            public int Life;
            public float BuildFactor;
            public byte OwnerPlayerId;
        }

        private struct StructInfectionFix
        {
            public ulong Id;
            public bool TargetInfected;
        }

        private struct DynamicTargetSample
        {
            public ulong Id;
            public ulong TargetEntityId;
            public float MoveX;
            public float MoveY;
        }

        private struct DynamicSpawnMeta
        {
            public ulong Id;
            public ulong TemplateId;
            public byte TeamRaw;
            public ulong TargetEntityId;
            public byte OwnerPlayerId;
        }

        private struct ZombieFavorKeepFarFix
        {
            public ulong Id;
            public float X;
            public float Y;
        }

        private sealed class PendingZombieFavorAlign
        {
            public int Generation;
            public int Tick;
            public byte SenderPlayerId;
            public List<ulong> KillZombieIds;
            public List<ZombieFavorKeepFarFix> KeepFarFixes;
        }

        private struct FactionUnitPosEntry
        {
            public ulong Id;
            public float X;
            public float Y;
        }

        private sealed class PendingFactionUnitPosSync
        {
            public int Generation;
            public byte AuthoritativeOwner;
            public int Tick;
            public List<FactionUnitPosEntry> Units;
        }

        private sealed class PendingClientZombieKill
        {
            public int Generation;
            public byte SenderSlot;
            public List<ulong> ZombieIds;
        }

        /// <summary>
        /// Lightweight 16x16 coarse spatial grid of live player structures and units used to evaluate
        /// player-favorable zombie position alignment with O(1) pruning for non-frontline zombies.
        /// Uses 2x2 sub-cell deduplication (1 ulong bitmask per 16x16 bucket) so maps with thousands of
        /// Wall segments keep bucket sizes strictly O(1) bounded without affecting normal zombie pathing.
        /// </summary>
        private sealed class PlayerDefenseCoarseGrid
        {
            public const int CoarseCellSize = 16;
            public const float MaxSafeRadiusSq = 18.5f * 18.5f;
            public const float MinFarAdvantageCells = 0.35f;

            private readonly int _nCells;
            private readonly int _gridSide;
            private readonly bool[] _dangerMask;
            private readonly ulong[] _subCellMasks;
            private readonly List<PointF>[] _buckets;

            public PlayerDefenseCoarseGrid(DXGame game, int nCells)
            {
                _nCells = Math.Max(32, nCells);
                _gridSide = (_nCells + CoarseCellSize - 1) / CoarseCellSize;
                int totalBuckets = _gridSide * _gridSide;
                _dangerMask = new bool[totalBuckets];
                _subCellMasks = new ulong[totalBuckets];
                _buckets = new List<PointF>[totalBuckets];

                if (game == null) return;
                lock (DXGame.SyncLogic)
                {
                    AddPlayerEntities(game.EntitiesOfType(GameBridge.TypeStructure ?? GameBridge.TypeBuilding));
                    AddPlayerEntities(game.EntitiesOfType(GameBridge.TypeUnit));
                }
            }

            private void AddPlayerEntities(IEnumerable<DXEntity> entities)
            {
                if (entities == null) return;
                foreach (var ent in entities)
                {
                    if (ent == null || ent.Disposed) continue;
                    if (!GameBridge.IsPlayerEntity(ent)) continue;

                    PointF p = ent.Position;
                    if (float.IsNaN(p.X) || float.IsInfinity(p.X) || float.IsNaN(p.Y) || float.IsInfinity(p.Y)) continue;

                    int gx = Math.Max(0, Math.Min(_gridSide - 1, (int)(p.X / CoarseCellSize)));
                    int gy = Math.Max(0, Math.Min(_gridSide - 1, (int)(p.Y / CoarseCellSize)));
                    int idx = gy * _gridSide + gx;

                    int subX = ((int)p.X >> 1) & 7;
                    int subY = ((int)p.Y >> 1) & 7;
                    ulong subBit = 1UL << ((subY << 3) | subX);
                    ulong prevSubMask = _subCellMasks[idx];
                    if ((prevSubMask & subBit) != 0UL)
                        continue;
                    _subCellMasks[idx] = prevSubMask | subBit;

                    var bucket = _buckets[idx];
                    if (bucket == null)
                    {
                        bucket = new List<PointF>(8);
                        _buckets[idx] = bucket;
                    }
                    bucket.Add(p);

                    if (prevSubMask == 0UL)
                    {
                        int minX = Math.Max(0, gx - 1);
                        int maxX = Math.Min(_gridSide - 1, gx + 1);
                        int minY = Math.Max(0, gy - 1);
                        int maxY = Math.Min(_gridSide - 1, gy + 1);
                        for (int ny = minY; ny <= maxY; ny++)
                        {
                            int row = ny * _gridSide;
                            for (int nx = minX; nx <= maxX; nx++)
                                _dangerMask[row + nx] = true;
                        }
                    }
                }
            }

            public bool HasDangerNear(float x, float y)
            {
                int gx = Math.Max(0, Math.Min(_gridSide - 1, (int)(x / CoarseCellSize)));
                int gy = Math.Max(0, Math.Min(_gridSide - 1, (int)(y / CoarseCellSize)));
                return _dangerMask[gy * _gridSide + gx];
            }

            public bool TryGetMinDistSqToPlayer(float x, float y, out float minDistSq)
            {
                minDistSq = float.MaxValue;
                int gx = Math.Max(0, Math.Min(_gridSide - 1, (int)(x / CoarseCellSize)));
                int gy = Math.Max(0, Math.Min(_gridSide - 1, (int)(y / CoarseCellSize)));
                if (!_dangerMask[gy * _gridSide + gx])
                    return false;

                int minX = Math.Max(0, gx - 1);
                int maxX = Math.Min(_gridSide - 1, gx + 1);
                int minY = Math.Max(0, gy - 1);
                int maxY = Math.Min(_gridSide - 1, gy + 1);
                bool found = false;
                for (int ny = minY; ny <= maxY; ny++)
                {
                    int row = ny * _gridSide;
                    for (int nx = minX; nx <= maxX; nx++)
                    {
                        var bucket = _buckets[row + nx];
                        if (bucket == null) continue;
                        for (int i = 0; i < bucket.Count; i++)
                        {
                            float dx = bucket[i].X - x;
                            float dy = bucket[i].Y - y;
                            float d2 = dx * dx + dy * dy;
                            if (d2 < minDistSq)
                            {
                                minDistSq = d2;
                                found = true;
                            }
                        }
                    }
                }
                return found;
            }

            public static bool IsZombieFallbackCellWalkable(float x, float y, int nCells)
            {
                if (float.IsNaN(x) || float.IsInfinity(x) || float.IsNaN(y) || float.IsInfinity(y))
                    return false;
                int cx = (int)x;
                int cy = (int)y;
                if (cx < 1 || cy < 1 || cx >= nCells - 1 || cy >= nCells - 1)
                    return false;
                return DXWorldGrid.ExistCell(cx, cy) && DXWorldGrid.IsCellAvailable(cx, cy);
            }
        }

        private struct DynamicSpawnSample
        {
            public ulong Id;
            public ulong TemplateId;
            public float X;
            public float Y;
            public int Life;
            public byte TeamRaw;
            public ulong TargetEntityId;
            public byte OwnerPlayerId;
        }

        private struct ProdQueueFixItem
        {
            public ulong EntityId;
            public int[] ExpectedClientCommandIds;
            public int[] HostCommandIds;
        }

        private sealed class PendingPosAlignApply
        {
            public int Generation;
            public int Tick;
            public bool ApplyCorrection;
            public bool ApplyPosCorrection;
            public int ComparedCount;
            public int Drifted001, Drifted01, Drifted1, Drifted5;
            public float MaxDelta;
            public float RmsDelta;
            public ulong MaxDeltaEntityId;
            public ulong HostMaxId;
            public bool ExceededThreshold;
            public bool IdCounterDrifted;
            public bool HasTargetFixesPayload;
            public List<EntityDeltaFix> Deltas;
            public List<EntityLifeFix> LifeFixes;
            public int LifeDiffCount, MissingOnHost, MissingOnClient, MissingNonZombieOnClient;
            public int NearPlayerCompared, NearPlayerDrifted5, NearPlayerDrifted2;
            public float NearPlayerRms;
            public bool ApplyEconCorrection;
            public int DeltaGold, DeltaWood, DeltaStone, DeltaIron, DeltaOil;
            public int DeltaFoodRes, DeltaWorkRes, DeltaEngRes;
            public int DeltaWoodProdRes, DeltaStoneProdRes, DeltaIronProdRes, DeltaOilProdRes;
            public FactionEconEntry[] MultiFactionEconDeltas;
            public List<TechFixItem> TechFixes;
            public bool ApplyCoopTechAlign;
            public ulong HostCoopTechPackedState;
            public List<ProdQueueFixItem> ProdQueueFixes;
            public List<StructSampleMeta> StructBuilds;
            public List<ulong> StructDestroys;
            public List<StructInfectionFix> StructInfectionFixes;
            public Dictionary<ulong, DynamicTargetSample> TargetFixes;
            public HashSet<ulong> DriftedPosIds15;
            public List<DynamicSpawnSample> DynamicSpawns;
            public List<ulong> FavorKillZombiesForHost;
            public int IdTypeCollisions;
            public int SuspectedIdShiftCount;
            public HashSet<ulong> CollidedIds;
            public int BaselineAckSeq;
            public bool SkipApplyBaselineOnly;
        }

        public static readonly Dictionary<byte, AllyVisualState> AllyStates = new Dictionary<byte, AllyVisualState>();
        private static readonly StateHasher.IncrementalEpochHasher _epochHasher = new StateHasher.IncrementalEpochHasher();
        private static readonly ConcurrentQueue<OutgoingPosSyncBatch> _outgoingPosSyncQueue =
            new ConcurrentQueue<OutgoingPosSyncBatch>();
        private static readonly ConcurrentQueue<PendingPosAlignApply> _incomingPosAlignQueue =
            new ConcurrentQueue<PendingPosAlignApply>();
        private static readonly ConcurrentQueue<PendingReverseAlignApply> _incomingReverseAlignQueue =
            new ConcurrentQueue<PendingReverseAlignApply>();
        private static readonly ConcurrentQueue<PendingZombieFavorAlign> _incomingZombieFavorAlignQueue =
            new ConcurrentQueue<PendingZombieFavorAlign>();
        private struct BossFastSyncEntry
        {
            public ulong Id;
            public float X;
            public float Y;
            public int Life;
            public bool IsAlerted;
            public ulong TargetEntityId;
            public float MoveX;
            public float MoveY;
        }

        private sealed class PendingHostBossFastSync
        {
            public int Generation;
            public int Tick;
            public List<BossFastSyncEntry> Bosses;
        }

        private static readonly ConcurrentQueue<PendingFactionUnitPosSync> _incomingFactionUnitPosQueue =
            new ConcurrentQueue<PendingFactionUnitPosSync>();
        private static readonly ConcurrentQueue<PendingHostBossFastSync> _incomingHostBossSyncQueue =
            new ConcurrentQueue<PendingHostBossFastSync>();
        private static readonly ConcurrentQueue<PendingClientZombieKill> _incomingClientZombieKillQueue =
            new ConcurrentQueue<PendingClientZombieKill>();
        private static readonly Dictionary<byte, PendingFactionUnitPosSync> _deferredFactionUnitPosByOwner =
            new Dictionary<byte, PendingFactionUnitPosSync>();
        private static PendingHostBossFastSync _deferredHostBossSync;
        private static readonly Dictionary<int, Dictionary<ulong, PointF>> _factionPosHistory =
            new Dictionary<int, Dictionary<ulong, PointF>>();
        private static readonly Queue<int> _factionPosHistoryOrder = new Queue<int>();
        private static readonly Dictionary<int, Dictionary<ulong, PointF>> _bossPosHistory =
            new Dictionary<int, Dictionary<ulong, PointF>>();
        private static readonly Queue<int> _bossPosHistoryOrder = new Queue<int>();
        private static readonly Dictionary<ulong, int> _lastFactionPosSyncedTick = new Dictionary<ulong, int>();
        private static readonly List<KeyValuePair<ulong, byte>> _scratchFactionOwners =
            new List<KeyValuePair<ulong, byte>>(256);
        private static readonly object _zombieKillSync = new object();
        private static readonly List<ulong> _pendingOutboundZombieKills = new List<ulong>(64);
        private static readonly HashSet<ulong> _pendingSentZombieKillSet = new HashSet<ulong>();
        private static readonly HashSet<ulong> _remotelyKilledZombieIdSet = new HashSet<ulong>();
        private static readonly Queue<ulong> _remotelyKilledZombieIdOrder = new Queue<ulong>();
        private static double _lastDirectZombieKillLogMs = -100000.0;
        private static double _lastFactionUnitPosLogMs = -100000.0;
        private static readonly object _clientEpochZombieLock = new object();
        private static readonly HashSet<ulong> _clientLastEpochAliveZombies = new HashSet<ulong>();
        private static int _clientLastEpochZombieTick = -1;
        private static readonly object _unitOwnershipSync = new object();
        private static readonly Dictionary<ulong, UnitOwnershipEntry> _unitOwnership =
            new Dictionary<ulong, UnitOwnershipEntry>();
        private static readonly HashSet<ulong> _archonTrackedUnitIds = new HashSet<ulong>();
        private static readonly Dictionary<ulong, byte> _archonBuildingTrainer = new Dictionary<ulong, byte>();
        private static int _controllerUnitSyncCursor;
        private static volatile int _asyncGeneration;
        private static readonly HashSet<byte> _posSyncBuildInFlightPeers = new HashSet<byte>();

        private static double _lastCursorBroadcastTicks;
        private static int _lastCheckedSimTick = -1;
        private static bool _firstChecksumPosDumped;
        private static bool _driftOnsetLogged;
        private static int _posSyncSeq;

        // Modal / engine pause keepalive & E2E command latency telemetry
        private static double _hostLastPauseKeepaliveSentTicks = -100000.0;
        private static double _clientHostPauseKeepaliveUntilTicks = -1.0;
        private static int _clientHostPausedTick = -1;
        private static bool _clientHostInModalPause;
        private static bool _levelEndedSynced;
        public static bool IsReceivingRemoteLevelEnd { get; private set; }
        public static bool IsLevelEndedSynced => _levelEndedSynced;
        private static uint _nextTraceSeq;
        private static readonly Dictionary<uint, long> _localCmdSentTs = new Dictionary<uint, long>();
        private static readonly List<double> _cmdE2ELatencySamplesMs = new List<double>();
        private static double _lastLatencyStatsLogTicks = -100000.0;

        private static readonly Dictionary<int, TickDigestRecord> _hostTickDigests = new Dictionary<int, TickDigestRecord>();
        private static readonly Dictionary<int, Dictionary<byte, TickDigestRecord>> _clientTickDigests =
            new Dictionary<int, Dictionary<byte, TickDigestRecord>>();
        private static readonly Dictionary<int, List<StateHasher.EntityPosSample>> _tickPosCache =
            new Dictionary<int, List<StateHasher.EntityPosSample>>();
        private static readonly Dictionary<int, EconSnapshot> _tickEconCache =
            new Dictionary<int, EconSnapshot>();
        private static readonly Dictionary<int, List<StateHasher.ProdQueueSample>> _tickProdCache =
            new Dictionary<int, List<StateHasher.ProdQueueSample>>();
        private static readonly Queue<int> _tickPosCacheOrder = new Queue<int>();
        private static readonly Dictionary<int, PosSyncReceiveBuffer> _posSyncIncoming =
            new Dictionary<int, PosSyncReceiveBuffer>();

        private const byte SessionStartProtoFlag_CompactBinary = 1 << 0;
        private const byte SessionStartProtoFlag_AdaptivePhysIter = 1 << 1;
        private const byte SessionStartProtoFlag_StartPaused = 1 << 2;
        private const byte SessionStartProtoFlag_ZombieDormancy = 1 << 3;
        private const byte SessionStartProtoFlag_BehaviourLod = 1 << 4;
        private const byte SessionStartProtoFlag_Phys1Bypass = 1 << 5;
        private const byte SessionStartProtoFlag_DisableResumeCountdown = 1 << 6;
        private static bool _useCompactWireProtocol;
        public static bool SyncedAdaptivePhysicsIterations { get; private set; }
        public static bool SyncedZombieDormancy { get; private set; } = true;
        public static bool SyncedBehaviourLod { get; private set; } = true;
        public static bool SyncedPhys1Bypass { get; private set; } = true;
        public static bool SyncedOptWaveMetering { get; private set; } = true;
        public static bool SyncedOptRoamerStagger { get; private set; } = true;
        public static bool SyncedOptFarKinematic { get; private set; } = true;
        public static int SyncedWaveActiveCap { get; private set; } = 25000;
        public static int SyncedFarKinematicMinActive { get; private set; } = 10000;
        public static int SyncedPhysicsPosQuantScale { get; private set; } = TestHarnessConfig.DefaultPhysicsQuantScale;
        public static int SyncedPhysicsVelQuantScale { get; private set; } = TestHarnessConfig.DefaultPhysicsVelQuantScale;
        private static PointF _lastSentCursorWorldPos = new PointF(-9999f, -9999f);
        private static RectangleF _lastSentCamArea = RectangleF.Empty;
        private static double _lastCursorCamPacketMs = -100000.0;
        private static double _lastSyncedIdCounterHealTicks = -100000.0;

        private sealed class ClientEpochDetailEntry
        {
            public StateHasher.LevelStateSnapshotDigest Digest;
            public List<OwnedUnitPosSample> OwnedUnits;
        }

        private struct DriftBaselineEntry
        {
            public float X;
            public float Y;
            public int Life;
            public byte Kind;
        }

        private sealed class HostPendingBaseline
        {
            public byte PeerId;
            public int Tick;
            public int Seq;
            public Dictionary<ulong, DriftBaselineEntry> Samples;
        }

        private const int ClientEpochDetailCacheLimit = 32;
        private static readonly Dictionary<int, ClientEpochDetailEntry> _clientEpochDetails = new Dictionary<int, ClientEpochDetailEntry>();
        private static readonly Queue<int> _clientEpochDetailOrder = new Queue<int>();
        private static readonly object _driftBaselineLock = new object();
        private static readonly Dictionary<byte, (int Seq, Dictionary<ulong, DriftBaselineEntry> Samples)> _hostAckedBaselineByPeer =
            new Dictionary<byte, (int, Dictionary<ulong, DriftBaselineEntry>)>();
        private static readonly Dictionary<int, HostPendingBaseline> _hostPendingBaselinesBySeq =
            new Dictionary<int, HostPendingBaseline>();
        private const int ClientDriftBaselineHistoryLimit = 8;
        private static int _clientPrevDriftSeq;
        private static Dictionary<ulong, StateHasher.EntityPosSample> _clientPrevDriftSamples;
        private static readonly Dictionary<int, Dictionary<ulong, StateHasher.EntityPosSample>> _clientDriftBaselinesBySeq =
            new Dictionary<int, Dictionary<ulong, StateHasher.EntityPosSample>>();
        private static readonly Queue<int> _clientDriftBaselineOrder = new Queue<int>();

        private static ushort QuantizeCursorCoord(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value)) return 0;
            int scaled = (int)Math.Round((value + 128.0) * 32.0, MidpointRounding.ToEven);
            if (scaled < 0) return 0;
            if (scaled > 65535) return 65535;
            return (ushort)scaled;
        }

        private static float DequantizeCursorCoord(ushort q)
        {
            return (q / 32.0f) - 128.0f;
        }

        private static string FormatDigestSummary(in StateHasher.LevelStateSnapshotDigest d)
        {
            return $"Pos={d.PosChecksum:X16} Coarse={d.CoarsePosChecksum:X16} Life={d.LifeChecksum:X16} " +
                   $"Aggro={d.ZombieAggroChecksum:X16}({d.AggroZombieCount}) Proj={d.ProjectileChecksum:X16} " +
                   $"Prod={d.ProductionChecksum:X16} Resv={d.ReservationChecksum:X16} " +
                   $"(entities={d.EntityCount} proj={d.ProjectileCount} queued={d.QueuedOrderCount} " +
                   $"res={d.Gold}/{d.Wood}/{d.Stone}/{d.Iron}/{d.Oil} time={d.GameTimeMs})";
        }

        private static ulong ComputeDetailMixHash(in StateHasher.LevelStateSnapshotDigest d, List<OwnedUnitPosSample> ownedUnits)
        {
            ulong h = 14695981039346656037UL;
            h = (h ^ unchecked((ulong)d.ZombieAggroChecksum)) * 1099511628211UL;
            h = (h ^ unchecked((ulong)d.ProjectileChecksum)) * 1099511628211UL;
            h = (h ^ unchecked((ulong)d.ProductionChecksum)) * 1099511628211UL;
            h = (h ^ unchecked((ulong)d.ReservationChecksum)) * 1099511628211UL;
            h = (h ^ (uint)d.Gold) * 1099511628211UL;
            h = (h ^ (uint)d.Wood) * 1099511628211UL;
            h = (h ^ (uint)d.Stone) * 1099511628211UL;
            h = (h ^ (uint)d.Iron) * 1099511628211UL;
            h = (h ^ (uint)d.Oil) * 1099511628211UL;
            if (d.PosBuckets != null)
                for (int i = 0; i < d.PosBuckets.Length; i++) h = (h ^ d.PosBuckets[i]) * 1099511628211UL;
            if (d.LifeBuckets != null)
                for (int i = 0; i < d.LifeBuckets.Length; i++) h = (h ^ d.LifeBuckets[i]) * 1099511628211UL;
            if (d.EntityBuckets != null)
                for (int i = 0; i < d.EntityBuckets.Length; i++) h = (h ^ d.EntityBuckets[i]) * 1099511628211UL;
            if (ownedUnits != null)
                for (int i = 0; i < ownedUnits.Count; i++)
                    h = (h ^ ownedUnits[i].Id) * 1099511628211UL;
            return h;
        }

        private static bool TryPackPos5B(float x, float y, out ulong packed)
        {
            packed = 0;
            if (float.IsNaN(x) || float.IsNaN(y) || x < -64f || y < -64f || x >= 959f || y >= 959f)
                return false;
            double sx = Math.Round((x + 64.0) * 256.0, MidpointRounding.ToEven);
            double sy = Math.Round((y + 64.0) * 256.0, MidpointRounding.ToEven);
            if (sx < 0 || sx > 262143.0 || sy < 0 || sy > 262143.0)
                return false;
            uint qx = (uint)sx;
            uint qy = (uint)sy;
            float rx = (qx / 256.0f) - 64.0f;
            float ry = (qy / 256.0f) - 64.0f;
            if (Math.Abs(rx - x) > 1e-4f || Math.Abs(ry - y) > 1e-4f)
                return false;
            packed = (ulong)qx | ((ulong)qy << 18);
            return true;
        }

        private static void WritePacked5B(BinaryWriter w, ulong packed)
        {
            w.Write((byte)(packed & 0xFFUL));
            w.Write((byte)((packed >> 8) & 0xFFUL));
            w.Write((byte)((packed >> 16) & 0xFFUL));
            w.Write((byte)((packed >> 24) & 0xFFUL));
            w.Write((byte)((packed >> 32) & 0xFFUL));
        }

        private static void ReadPacked5B(BinaryReader r, out float x, out float y)
        {
            ulong b0 = r.ReadByte();
            ulong b1 = r.ReadByte();
            ulong b2 = r.ReadByte();
            ulong b3 = r.ReadByte();
            ulong b4 = r.ReadByte();
            ulong packed = b0 | (b1 << 8) | (b2 << 16) | (b3 << 24) | (b4 << 32);
            uint qx = (uint)(packed & 0x3FFFFUL);
            uint qy = (uint)((packed >> 18) & 0x3FFFFUL);
            x = (qx / 256.0f) - 64.0f;
            y = (qy / 256.0f) - 64.0f;
        }

        private static void ResetSyncTrackingState()
        {
            _asyncGeneration++;
            lock (_posSyncBuildInFlightPeers) _posSyncBuildInFlightPeers.Clear();
            _lastSentCursorWorldPos = new PointF(-9999f, -9999f);
            _lastSentCamArea = RectangleF.Empty;
            _lastCursorCamPacketMs = -100000.0;
            _clientEpochDetails.Clear();
            _clientEpochDetailOrder.Clear();
            lock (_driftBaselineLock)
            {
                _hostAckedBaselineByPeer.Clear();
                _hostPendingBaselinesBySeq.Clear();
                _clientPrevDriftSeq = 0;
                _clientPrevDriftSamples = null;
                _clientDriftBaselinesBySeq.Clear();
                _clientDriftBaselineOrder.Clear();
            }
            _lastCheckedSimTick = -1;
            _peerLastPosSyncSentTicks.Clear();
            _peerLastFullPosAlignSentTicks.Clear();
            _lastEntityPosCorrectedTick.Clear();
            _driftOnsetLogged = false;
            _hostLastPauseKeepaliveSentTicks = -100000.0;
            _clientHostPauseKeepaliveUntilTicks = -1.0;
            _clientHostPausedTick = -1;
            _clientHostInModalPause = false;
            _levelEndedSynced = false;
            IsReceivingRemoteLevelEnd = false;
            lock (_localCmdSentTs) _localCmdSentTs.Clear();
            lock (_cmdE2ELatencySamplesMs) _cmdE2ELatencySamplesMs.Clear();
            _lastLatencyStatsLogTicks = -100000.0;
            _lastChecksumLogKind = null;
            _lastChecksumMatchLogMs = -100000.0;
            _lastChecksumTransientLogMs = -100000.0;
            _lastChecksumSoftLogMs = -100000.0;
            _lastPosDriftStatsLogMs = -100000.0;
            _lastAsyncPosAlignLogMs = -100000.0;
            _lastStage2FallbackLogMs = -100000.0;
            _lastSyncedIdCounterHealTicks = -100000.0;
            _suppressedChecksumMatchCount = 0;
            _suppressedChecksumSoftCount = 0;
            ResetTieredResyncState();
            _epochHasher.Reset();
            _hostTickDigests.Clear();
            _clientTickDigests.Clear();
            _tickPosCache.Clear();
            _tickEconCache.Clear();
            _tickProdCache.Clear();
            _tickPosCacheOrder.Clear();
            _posSyncIncoming.Clear();
            while (_outgoingPosSyncQueue.TryDequeue(out _)) { }
            while (_incomingPosAlignQueue.TryDequeue(out _)) { }
            while (_incomingReverseAlignQueue.TryDequeue(out _)) { }
            while (_incomingZombieFavorAlignQueue.TryDequeue(out _)) { }
            ClearMultiFactionLiveSyncQueues();
            Determinism.ZombieMidpointCanceller.Reset();
            lock (_clientEpochZombieLock)
            {
                _clientLastEpochAliveZombies.Clear();
                _clientLastEpochZombieTick = -1;
            }
            lock (_unitOwnershipSync)
            {
                _unitOwnership.Clear();
                _archonTrackedUnitIds.Clear();
                _archonBuildingTrainer.Clear();
                _controllerUnitSyncCursor = 0;
            }
            _peerLastSimTick.Clear();
            _peerLastSimTickWallMs.Clear();
            _peerSmoothedMsptMs.Clear();
            _peerSmoothedFrameMs.Clear();
            _syncedRoomBottleneckPid = 0;
            _syncedRoomBottleneckKind = BottleneckKind_None;
            CommandInterceptor.ClearPendingLocalBuilds();
            PauseSyncController.CancelCountdown();
            Patches.MayorSyncPatch.ResetTracking();
            ClearHostWaitStatus();
            _pendingOpenGameMenuAfterPause = false;
            _hostWaitLastTick = -1;
            _hostWaitLastTickChangeTicks = -1000.0;
            _hostWaitLastLogTicks = -1000.0;
            _hostWaitLastBannerTicks = -1000.0;
            ResetTurnSequenceState();
        }

        private static void ResetTurnSequenceState()
        {
            _hostTurnSeq = 0;
            for (int i = 0; i < _hostTurnHistoryRing.Length; i++)
                _hostTurnHistoryRing[i] = default;
            _clientExpectedTurnSeq = 1;
            _clientOutOfOrderTurns.Clear();
            _lastTurnGapRequestTicks = -100000.0;
        }

        private static void ClearMultiFactionLiveSyncQueues()
        {
            while (_incomingFactionUnitPosQueue.TryDequeue(out _)) { }
            while (_incomingHostBossSyncQueue.TryDequeue(out _)) { }
            while (_incomingClientZombieKillQueue.TryDequeue(out _)) { }
            _deferredFactionUnitPosByOwner.Clear();
            _deferredHostBossSync = null;
            _factionPosHistory.Clear();
            _factionPosHistoryOrder.Clear();
            _bossPosHistory.Clear();
            _bossPosHistoryOrder.Clear();
            _lastFactionPosSyncedTick.Clear();
            _lastDirectZombieKillLogMs = -100000.0;
            _lastFactionUnitPosLogMs = -100000.0;
            lock (_zombieKillSync)
            {
                _pendingOutboundZombieKills.Clear();
                _pendingSentZombieKillSet.Clear();
                _remotelyKilledZombieIdSet.Clear();
                _remotelyKilledZombieIdOrder.Clear();
            }
        }

        public static int RollNewGameSeed()
        {
            if (TestHarnessConfig.Enabled)
            {
                CurrentSessionSeed = SyncSeed;
                return CurrentSessionSeed;
            }
            int seed = unchecked((int)(DateTime.UtcNow.Ticks ^ Guid.NewGuid().GetHashCode()));
            if (seed == 0 || seed == 1337) seed = 20261110;
            CurrentSessionSeed = seed;
            LockstepClock.EnableDeterministicSandbox(CurrentSessionSeed);
            LockstepClock.RequestPostLoadCalibration(CurrentSessionSeed, markLoading: false);
            LockstepClock.ResetBehaviourRandom(CurrentSessionSeed);
            ModLogger.Info($"[CoopSessionManager] Rolled dynamic session seed: {CurrentSessionSeed}");
            return CurrentSessionSeed;
        }

        public static bool HasJoinedClient
        {
            get
            {
                if (Transport == null) return false;
                foreach (var p in GetEffectivePeers())
                {
                    if (p.PlayerId != 1) return true;
                }
                return false;
            }
        }

        public static bool AreAllClientsReady
        {
            get
            {
                bool hasClient = false;
                foreach (var p in GetEffectivePeers())
                {
                    if (p.PlayerId == 1) continue;
                    hasClient = true;
                    if (!p.IsReady) return false;
                }
                return hasClient;
            }
        }

        public static bool CanHostStartGame =>
            IsSessionActive && Transport.IsHost && AreAllClientsReady && !HasVersionMismatch && !HasLocalExternalModsConflict;

        /// <summary>
        /// Re-evaluates active third-party TABModLoader sub-mods via two-stage static sync auditing:
        /// pure ClientSafe QoL sub-mods are allowed automatically, while SyncAffecting sub-mods lock ready/start.
        /// </summary>
        public static void RefreshLocalExternalModsConflict()
        {
            if (!ModLoaderCompat.IsModLoaderRuntime)
            {
                HasLocalExternalModsConflict = false;
                LocalExternalModsSummary = string.Empty;
                LocalClientSafeModsSummary = string.Empty;
                return;
            }

            var audits = ModLoaderCompat.GetActiveExternalModAudits();
            var syncMods = new List<SubModAuditRecord>();
            var safeNames = new List<string>();
            for (int i = 0; i < audits.Count; i++)
            {
                if (audits[i].Safety == SubModSyncSafety.SyncAffecting)
                    syncMods.Add(audits[i]);
                else
                    safeNames.Add(audits[i].Name);
            }

            bool hasConflict = syncMods.Count > 0;
            string nextSummary = string.Empty;
            if (hasConflict)
            {
                if (syncMods.Count == 1)
                {
                    nextSummary = $"⚠ 检测到影响同步的子模组：{syncMods[0].Name}（{syncMods[0].Reason}）";
                }
                else if (syncMods.Count <= 3)
                {
                    var names = new List<string>(syncMods.Count);
                    for (int i = 0; i < syncMods.Count; i++) names.Add(syncMods[i].Name);
                    nextSummary = $"⚠ 检测到影响同步的子模组：{string.Join("、", names)}";
                }
                else
                {
                    nextSummary = $"⚠ 检测到影响同步的子模组：{syncMods[0].Name}、{syncMods[1].Name} 等 {syncMods.Count} 个";
                }
            }

            string nextSafeSummary = string.Empty;
            if (safeNames.Count > 0)
            {
                string safePreview = safeNames.Count <= 3
                    ? string.Join("、", safeNames)
                    : $"{safeNames[0]}、{safeNames[1]} 等 {safeNames.Count} 个";
                nextSafeSummary = $"✓ 已自动放行客户端辅助模组：{safePreview}";
            }

            bool changed = HasLocalExternalModsConflict != hasConflict
                || !string.Equals(LocalExternalModsSummary, nextSummary, StringComparison.Ordinal)
                || !string.Equals(LocalClientSafeModsSummary, nextSafeSummary, StringComparison.Ordinal);
            HasLocalExternalModsConflict = hasConflict;
            LocalExternalModsSummary = nextSummary;
            LocalClientSafeModsSummary = nextSafeSummary;

            if (hasConflict && !_externalModsBannerLogged)
            {
                _externalModsBannerLogged = true;
                var detailList = new List<string>(syncMods.Count);
                for (int i = 0; i < syncMods.Count; i++)
                    detailList.Add($"{syncMods[i].Name} [{syncMods[i].Reason}]");
                ModLogger.Warn($"[CoopSessionManager] Blocking multiplayer ready/start due to sync-affecting sub-mods: {string.Join("; ", detailList)}");
            }
            else if (!hasConflict && _externalModsBannerLogged)
            {
                _externalModsBannerLogged = false;
                ModLogger.Info("[CoopSessionManager] No sync-affecting ModLoader sub-mods active; multiplayer gate unlocked.");
            }

            if (changed && IsSessionActive && Transport != null)
            {
                if (Transport.IsHost)
                {
                    if (UnwrapTransport(Transport) is SteamP2PTransport steam)
                        steam.RefreshLobbyVersionMetadata();
                }
                else if (hasConflict && LocalPeer != null && LocalPeer.IsReady)
                {
                    SetLocalReady(false);
                }
                LobbyStateChanged?.Invoke();
            }
        }

        public static PeerInfo LocalPeer
        {
            get
            {
                if (Transport == null) return null;
                foreach (var p in GetEffectivePeers())
                {
                    if (p.PlayerId == Transport.LocalPlayerId) return p;
                }
                return null;
            }
        }

        public static IReadOnlyList<PeerInfo> GetEffectivePeers()
        {
            if (_lobbyRoster.Count > 0) return _lobbyRoster;
            if (Transport?.ConnectedPeers != null) return Transport.ConnectedPeers;
            return Array.Empty<PeerInfo>();
        }

        public static void SetLocalReady(bool ready)
        {
            if (!IsSessionActive || Transport.IsHost) return;
            byte localId = Transport.LocalPlayerId;
            if (localId == 0) return;

            RefreshLocalExternalModsConflict();
            if (ready && (HasVersionMismatch || HasLocalExternalModsConflict))
            {
                ModLogger.Warn("[CoopSessionManager] Refusing SetLocalReady(true) due to version/environment mismatch or active external sub-mods.");
                LobbyStateChanged?.Invoke();
                return;
            }

            foreach (var p in _lobbyRoster)
            {
                if (p.PlayerId == localId)
                {
                    p.IsReady = ready;
                    break;
                }
            }
            Transport.SyncPeers(_lobbyRoster);
            Transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.ClientReadyState, w =>
            {
                w.Write(ready);
            });
            LobbyStateChanged?.Invoke();
        }

        public static void SetHostLaunchIntent(HostLaunchKind kind)
        {
            HostLaunchIntent = kind;
        }

        public static void SetHostRoomPhase(LobbyRoomPhase phase, string hint = "")
        {
            if (!IsSessionActive || !Transport.IsHost) return;
            if (phase == LobbyRoomPhase.Idle || phase == LobbyRoomPhase.InLobby)
                HostLaunchIntent = HostLaunchKind.None;
            RoomPhase = phase;
            HostActionHint = hint ?? string.Empty;
            BroadcastLobbyRoster();
            LobbyStateChanged?.Invoke();
        }

        public static void SetBalancePreset(CoopBalancePreset preset)
        {
            if (!IsSessionActive || !Transport.IsHost) return;
            if (BalancePreset == preset) return;
            BalancePreset = preset;
            ModLogger.Info($"[CoopSessionManager] BalancePreset changed to {preset}.");
            BroadcastLobbyRoster();
            LobbyStateChanged?.Invoke();
        }

        public static void ToggleBalancePreset()
        {
            if (!IsSessionActive || !Transport.IsHost) return;
            CoopBalancePreset next;
            switch (BalancePreset)
            {
                case CoopBalancePreset.Balanced:
                    next = CoopBalancePreset.BalancedPlus;
                    break;
                case CoopBalancePreset.BalancedPlus:
                    next = CoopBalancePreset.Vanilla;
                    break;
                default:
                    next = CoopBalancePreset.Balanced;
                    break;
            }
            SetBalancePreset(next);
        }

        internal static void ApplySyncedBalancePreset(CoopBalancePreset preset)
        {
            BalancePreset = preset;
        }

        public static void SetBalanceEnhancementPlayers(int value)
        {
            if (!IsSessionActive || !Transport.IsHost) return;
            int clamped = Math.Max(0, Math.Min(CoopLimits.MaxBalanceEnhancementPlayers, value));
            if (clamped == 1) clamped = 2; // 1P enhancement is not a supported tier.
            if (BalanceEnhancementPlayers == clamped) return;
            BalanceEnhancementPlayers = clamped;
            ModLogger.Info($"[CoopSessionManager] BalanceEnhancementPlayers changed to {clamped} (0=auto).");
            BroadcastLobbyRoster();
            LobbyStateChanged?.Invoke();
        }

        public static int GetEffectiveBalanceEnhancementPlayers()
        {
            int actual = GetEffectivePeers().Count;
            if (actual < 2) return 0;
            int effective = BalanceEnhancementPlayers > 0
                ? BalanceEnhancementPlayers
                : Math.Min(actual, CoopLimits.MaxBalanceEnhancementPlayers);
            return Math.Max(2, Math.Min(CoopLimits.MaxBalanceEnhancementPlayers, effective));
        }

        /// <summary>
        /// Requests a deterministic ShowFullMap transition. In co-op this is a lockstep command
        /// (target tick), so every peer changes fog/watch state on the same simulation tick.
        /// Single-player/no-session applies immediately.
        /// </summary>
        public static void RequestShowFullMap(bool show)
        {
            bool localBefore = GameBridge.GetLevelStateShowFullMap();
            if (!IsSessionActive || !IsInSyncedLevel || Transport == null)
            {
                ApplyShowFullMap(show, CommandInterceptor.LocalPlayerId);
                return;
            }

            int currentTick = DXGame.Current?.IAIterationInt ?? 0;
            int targetTick = currentTick + Math.Max(1, InputDelayTicks);
            ModLogger.Info($"[FogSync] RequestShowFullMap({show}) role={(Transport.IsHost ? "Host" : "Client")} currentTick={currentTick} targetTick={targetTick} localBefore={localBefore}.");
            CommandInterceptor.Dispatch(new NetCommand
            {
                Type = NetCommandType.SetShowFullMap,
                PlayerId = CommandInterceptor.LocalPlayerId,
                TargetSimTick = targetTick,
                TargetPausedState = show
            });
        }

        public static void ApplyShowFullMap(bool show, byte sourcePlayerId)
        {
            bool before = GameBridge.GetLevelStateShowFullMap();
            GameBridge.SetLevelStateShowFullMap(show);
            if (show)
            {
                // Keep the deterministic zombie-watch path and the local visual fog in agreement.
                GameBridge.SetFogEnabled(false);
                GameBridge.SetShadowEnabled(false);
            }
            ModLogger.Info($"[FogSync] ApplyShowFullMap({show}) role={(Transport != null && Transport.IsHost ? "Host" : "Client")} tick={DXGame.Current?.IAIterationInt ?? 0} source=P{sourcePlayerId} before={before} after={GameBridge.GetLevelStateShowFullMap()}.");
        }

        public static void SetGameMode(CoopGameMode mode)
        {
            if (!IsSessionActive || !Transport.IsHost) return;
            if (GameMode == mode) return;

            GameMode = mode;
            if (mode == CoopGameMode.MultiFaction)
                NormalizeRosterFactionsForMultiFaction();
            ModLogger.Info($"[CoopSessionManager] GameMode changed to {mode}.");
            BroadcastLobbyRoster();
            LobbyStateChanged?.Invoke();
        }

        /// <summary>
        /// Ensures every peer in the lobby holds a valid faction slot in 1..CoopLimits.MaxFactions
        /// when switching into Multi-Faction mode. Players whose Archon seat exceeded MaxFactions
        /// are placed into the least-populated faction automatically.
        /// </summary>
        private static void NormalizeRosterFactionsForMultiFaction()
        {
            int maxF = CoopLimits.MaxFactions;
            if (maxF < 1) return;
            var counts = new int[maxF + 1];
            for (int i = 0; i < _lobbyRoster.Count; i++)
            {
                var p = _lobbyRoster[i];
                if (p == null) continue;
                byte s = p.EffectiveFactionSlot;
                if (s >= 1 && s <= maxF)
                {
                    p.FactionSlot = s;
                    counts[s]++;
                }
            }
            for (int i = 0; i < _lobbyRoster.Count; i++)
            {
                var p = _lobbyRoster[i];
                if (p == null) continue;
                if (p.FactionSlot >= 1 && p.FactionSlot <= maxF) continue;
                byte best = 1;
                for (byte f = 2; f <= maxF; f++)
                {
                    if (counts[f] < counts[best])
                        best = f;
                }
                p.FactionSlot = best;
                counts[best]++;
            }
            SyncLocalFactionSlotFromRoster();
        }

        /// <summary>
        /// Validates whether the current lobby state can launch in the selected GameMode.
        /// In Multi-Faction mode, at least 2 distinct factions must have at least 1 player
        /// (empty factions do not spawn bases).
        /// </summary>
        public static bool CanLaunchCurrentMode(out string blockReason)
        {
            blockReason = null;
            if (GameMode != CoopGameMode.MultiFaction)
                return true;
            var peers = GetEffectivePeers();
            if (peers.Count < 2)
                return true;
            byte[] occupied = GetOccupiedFactionSlotsSorted();
            if (occupied.Length < 2)
            {
                blockReason = $"多基地模式至少需要 2 个不同阵营有玩家（当前所有玩家都在阵营{(occupied.Length > 0 ? occupied[0] : 1)}），请切换阵营或点击【随机均匀分配】";
                return false;
            }
            return true;
        }

        /// <summary>
        /// Multi-Faction now supports up to CoopLimits.MaxPlayers (6) sharing CoopLimits.MaxFactions bases.
        /// Keep this helper as a defensive normalization hook when the roster changes.
        /// </summary>
        private static void EnforceGameModePlayerLimit()
        {
            if (!IsSessionActive || Transport == null || !Transport.IsHost) return;
            if (GameMode == CoopGameMode.MultiFaction)
                NormalizeRosterFactionsForMultiFaction();
        }
        public static void ToggleGameMode()
        {
            if (!IsSessionActive || !Transport.IsHost) return;
            SetGameMode(GameMode == CoopGameMode.Archon ? CoopGameMode.MultiFaction : CoopGameMode.Archon);
        }

        public static void SetDefeatRule(MultiFactionDefeatRule rule)
        {
            if (!IsSessionActive || !Transport.IsHost) return;
            if (DefeatRule == rule) return;
            DefeatRule = rule;
            ModLogger.Info($"[CoopSessionManager] DefeatRule changed to {rule}.");
            BroadcastLobbyRoster();
            LobbyStateChanged?.Invoke();
        }

        public static void ToggleDefeatRule()
        {
            if (!IsSessionActive || !Transport.IsHost) return;
            SetDefeatRule(DefeatRule == MultiFactionDefeatRule.AllBasesLost
                ? MultiFactionDefeatRule.AnyBaseLost
                : MultiFactionDefeatRule.AllBasesLost);
        }

        internal static void ApplySyncedMultiFactionSettings(CoopGameMode mode, MultiFactionDefeatRule defeatRule)
        {
            GameMode = mode;
            DefeatRule = defeatRule;
        }

        public static void SetSpawnMode(MultiFactionSpawnMode mode)
        {
            if (!IsSessionActive || !Transport.IsHost) return;
            if (SpawnMode == mode) return;
            SpawnMode = mode;
            ModLogger.Info($"[CoopSessionManager] SpawnMode changed to {mode}.");
            BroadcastLobbyRoster();
            LobbyStateChanged?.Invoke();
        }

        public static void ToggleSpawnMode()
        {
            if (!IsSessionActive || !Transport.IsHost) return;
            SetSpawnMode(SpawnMode == MultiFactionSpawnMode.Separated
                ? MultiFactionSpawnMode.Clustered
                : MultiFactionSpawnMode.Separated);
        }

        internal static void ApplySyncedSpawnMode(MultiFactionSpawnMode mode)
        {
            SpawnMode = mode;
        }

        public static bool ToggleResumeCountdown()
        {
            return SetResumeCountdownEnabled(!ResumeCountdownEnabled);
        }

        public static bool SetResumeCountdownEnabled(bool enabled)
        {
            if (LockstepClock.LoadingLevel || GameBridge.IsGameLoading() || GameBridge.IsLevelEnded() || IsGameplayInputLocked)
                return ResumeCountdownEnabled;

            if (!IsSessionActive || Transport == null)
            {
                bool changed = ResumeCountdownEnabled != enabled;
                ResumeCountdownEnabled = enabled;
                if (!enabled)
                    PauseSyncController.CancelCountdown();
                if (changed && GameBridge.CurrentLevelState != null)
                    ShowPauseCountdownSettingBanner(enabled, CommandInterceptor.LocalPlayerId);
                return ResumeCountdownEnabled;
            }

            if (Transport.IsHost)
            {
                byte hostSlot = GetFactionSlotForTransportId(1);
                ApplyHostResumeCountdownSetting(enabled, hostSlot);
                return ResumeCountdownEnabled;
            }

            Transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.PauseSyncControl, w =>
            {
                w.Write((byte)PauseSyncControlOp.SetCountdownEnabledRequest);
                w.Write(enabled);
            });
            return ResumeCountdownEnabled;
        }

        private static void ApplyHostResumeCountdownSetting(bool enabled, byte initiatorSlot)
        {
            bool changed = ResumeCountdownEnabled != enabled;
            ResumeCountdownEnabled = enabled;
            if (!enabled && PauseSyncController.CountdownActive)
                PauseSyncController.CancelCountdown(broadcastToPeers: true);

            if (changed)
            {
                ModLogger.Info($"[CoopSessionManager] ResumeCountdownEnabled changed to {enabled} by P{initiatorSlot}.");
                Transport.Broadcast(SendChannel.ReliableCommand, PacketType.PauseSyncControl, w =>
                {
                    w.Write((byte)PauseSyncControlOp.CountdownEnabledSync);
                    w.Write(enabled);
                    w.Write(initiatorSlot);
                });
                if (!IsInSyncedLevel)
                {
                    BroadcastLobbyRoster();
                    LobbyStateChanged?.Invoke();
                }
                else if (GameBridge.CurrentLevelState != null)
                {
                    ShowPauseCountdownSettingBanner(enabled, initiatorSlot);
                }
            }
        }

        private static void ApplySyncedResumeCountdownEnabled(bool enabled, bool showBanner, byte initiatorSlot)
        {
            bool changed = ResumeCountdownEnabled != enabled;
            ResumeCountdownEnabled = enabled;
            if (!enabled)
                PauseSyncController.CancelCountdown(broadcastToPeers: false);
            if (changed)
            {
                ModLogger.Info($"[CoopSessionManager] Synced ResumeCountdownEnabled={enabled} (by P{initiatorSlot}).");
                if (showBanner && IsInSyncedLevel && GameBridge.CurrentLevelState != null)
                    ShowPauseCountdownSettingBanner(enabled, initiatorSlot);
            }
        }

        private static void ShowPauseCountdownSettingBanner(bool enabled, byte initiatorSlot)
        {
            bool paused = LockstepClock.PausedBySession || (DXGame.Current != null && DXGame.Current.Paused);
            int durationMs = paused ? 0 : 2200;
            string who = initiatorSlot >= 1 && initiatorSlot <= CoopLimits.MaxPlayers ? $"P{initiatorSlot}" : "Player";
            string msg = enabled
                ? $"{who} 已开启解除暂停倒计时 (3s)"
                : $"{who} 已关闭解除暂停倒计时 (瞬时恢复)";
            GameBridge.ShowTopBanner(msg, enabled ? Color.LightGreen : Color.Gold, durationMs);
        }

        internal static void SendClientResumeRequest()
        {
            if (!IsSessionActive || !IsInSyncedLevel || Transport == null || Transport.IsHost)
                return;
            Transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.PauseSyncControl, w =>
            {
                w.Write((byte)PauseSyncControlOp.ResumeCountdownRequest);
            });
        }

        internal static void BroadcastPauseCountdownState(bool active, byte secondsRemaining, byte initiatorSlot)
        {
            if (!IsSessionActive || Transport == null || !Transport.IsHost)
                return;
            Transport.Broadcast(SendChannel.ReliableCommand, PacketType.PauseSyncControl, w =>
            {
                w.Write((byte)PauseSyncControlOp.CountdownStateSync);
                w.Write(active);
                w.Write(secondsRemaining);
                w.Write(initiatorSlot);
            });
        }

        private static ChaosConfig BuildLocalChaosConfig()
        {
            return new ChaosConfig
            {
                Enabled = LocalChaosEnabled,
                LatencyMs = LocalChaosLatencyMs,
                JitterMs = LocalChaosJitterMs,
                LossRate = LocalChaosLossRate,
                Seed = 12345
            };
        }

        public static void SetLocalChaosSettings(bool enabled, int latencyMs, int jitterMs, double lossRate)
        {
            if (TestHarnessConfig.HasChaos) return;
            if (IsSessionActive && (!Transport.IsHost || !IsLocalLoopbackSession)) return;

            LocalChaosEnabled = enabled;
            LocalChaosLatencyMs = Math.Max(0, Math.Min(500, latencyMs));
            LocalChaosJitterMs = Math.Max(0, Math.Min(300, jitterMs));
            LocalChaosLossRate = Math.Round(Math.Max(0.0, Math.Min(0.30, lossRate)), 3);

            if (IsLocalLoopbackSession && Transport is ChaosTransport chaos)
            {
                chaos.UpdateConfig(BuildLocalChaosConfig());
            }

            if (IsSessionActive && Transport.IsHost && IsLocalLoopbackSession)
            {
                BroadcastLobbyRoster();
            }
            LobbyStateChanged?.Invoke();
        }

        public static void ToggleLocalChaosEnabled()
        {
            SetLocalChaosSettings(!LocalChaosEnabled, LocalChaosLatencyMs, LocalChaosJitterMs, LocalChaosLossRate);
        }

        public static void BroadcastLobbyRoster()
        {
            if (!IsSessionActive || !Transport.IsHost) return;

            if (_lobbyRoster.Count == 0 && Transport.ConnectedPeers != null)
            {
                foreach (var p in Transport.ConnectedPeers)
                {
                    _lobbyRoster.Add(new PeerInfo
                    {
                        PlayerId = p.PlayerId,
                        PlayerName = p.PlayerName,
                        SteamId64 = p.SteamId64,
                        IsReady = p.PlayerId == 1 || p.IsReady,
                        IsLocalOrPrivateLan = p.IsLocalOrPrivateLan
                    });
                }
            }

            Transport.SyncPeers(_lobbyRoster);
            Transport.Broadcast(SendChannel.ReliableCommand, PacketType.LobbyRosterSync, w =>
            {
                w.Write((byte)RoomPhase);
                w.Write(HostActionHint ?? string.Empty);
                w.Write((byte)_lobbyRoster.Count);
                foreach (var p in _lobbyRoster)
                {
                    w.Write(p.PlayerId);
                    w.Write(p.PlayerName ?? string.Empty);
                    w.Write(p.SteamId64);
                    w.Write(p.IsReady);
                }
                w.Write((byte)BalancePreset);
                w.Write((byte)BalanceEnhancementPlayers);
                bool hasChaos = IsLocalLoopbackSession && !TestHarnessConfig.HasChaos;
                w.Write(hasChaos);
                if (hasChaos)
                {
                    w.Write(LocalChaosEnabled);
                    w.Write(LocalChaosLatencyMs);
                    w.Write(LocalChaosJitterMs);
                    w.Write((float)LocalChaosLossRate);
                }
                w.Write((byte)GameMode);
                w.Write((byte)DefeatRule);
                w.Write((byte)SpawnMode);
                w.Write((byte)_lobbyRoster.Count);
                foreach (var p in _lobbyRoster)
                    w.Write(p.EffectiveFactionSlot);
                w.Write(ResumeCountdownEnabled);
            });
            SyncLocalFactionSlotFromRoster();
        }

        public static byte GetFactionSlotForTransportId(byte transportPlayerId)
        {
            if (transportPlayerId == 0) return 1;
            for (int i = 0; i < _lobbyRoster.Count; i++)
            {
                var p = _lobbyRoster[i];
                if (p != null && p.PlayerId == transportPlayerId)
                    return p.EffectiveFactionSlot;
            }
            var peers = Transport?.ConnectedPeers;
            if (peers != null)
            {
                for (int i = 0; i < peers.Count; i++)
                {
                    var p = peers[i];
                    if (p != null && p.PlayerId == transportPlayerId)
                        return p.EffectiveFactionSlot;
                }
            }
            return transportPlayerId;
        }

        public static byte[] GetOccupiedFactionSlotsSorted()
        {
            var set = new SortedSet<byte>();
            int maxSlot = GameMode == CoopGameMode.MultiFaction ? CoopLimits.MaxFactions : CoopLimits.MaxPlayers;
            if (IsSessionActive)
            {
                foreach (var p in GetEffectivePeers())
                {
                    if (p == null) continue;
                    byte s = p.EffectiveFactionSlot;
                    if (s >= 1 && s <= maxSlot) set.Add(s);
                }
            }
            if (set.Count == 0)
            {
                byte fallback = (byte)(CommandInterceptor.LocalPlayerId >= 1 && CommandInterceptor.LocalPlayerId <= maxSlot ? CommandInterceptor.LocalPlayerId : 1);
                set.Add(fallback);
            }
            var arr = new byte[set.Count];
            set.CopyTo(arr);
            return arr;
        }

        public static int[] GetFactionMemberCounts()
        {
            var counts = new int[CoopLimits.MaxFactions + 1];
            foreach (var p in GetEffectivePeers())
            {
                if (p == null) continue;
                byte s = p.EffectiveFactionSlot;
                if (s >= 1 && s <= CoopLimits.MaxFactions)
                    counts[s]++;
            }
            return counts;
        }

        private static void SyncLocalFactionSlotFromRoster()
        {
            if (Transport == null || Transport.LocalPlayerId == 0)
            {
                CommandInterceptor.LocalPlayerId = 1;
                return;
            }
            int maxSlot = MaxFactionSlots;
            byte slot = GetFactionSlotForTransportId(Transport.LocalPlayerId);
            if (slot < 1 || slot > maxSlot)
            {
                slot = (byte)(GameMode == CoopGameMode.MultiFaction
                    ? ((Transport.LocalPlayerId - 1) % CoopLimits.MaxFactions) + 1
                    : Transport.LocalPlayerId);
            }
            if (CommandInterceptor.LocalPlayerId != slot)
            {
                CommandInterceptor.LocalPlayerId = slot;
                ModLogger.Info($"[CoopSessionManager] Local FactionSlot bound to {(GameMode == CoopGameMode.MultiFaction ? $"Faction {slot}" : $"P{slot}")} (TransportPlayerId={Transport.LocalPlayerId}).");
            }
            if (IsMultiFactionActive && FactionContextManager.IsInitialized)
            {
                FactionContextManager.SyncRestingOwnerIfIdle();
            }
        }

        /// <summary>
        /// Called deterministically on all peers during AllBasesLost exile handover when a faction loses
        /// its last CommandCenter: reassigns every member of the fallen faction into recipientFaction so
        /// they continue playing cooperatively as Archon teammates in the surviving base.
        /// </summary>
        internal static void ReassignExiledFactionMembers(byte deadFaction, byte recipientFaction)
        {
            if (!IsMultiFactionActive || deadFaction < 1 || recipientFaction < 1
                || deadFaction > CoopLimits.MaxFactions || recipientFaction > CoopLimits.MaxFactions
                || deadFaction == recipientFaction)
            {
                return;
            }

            bool changed = false;
            for (int i = 0; i < _lobbyRoster.Count; i++)
            {
                var p = _lobbyRoster[i];
                if (p != null && p.EffectiveFactionSlot == deadFaction)
                {
                    p.FactionSlot = recipientFaction;
                    changed = true;
                }
            }
            var peers = Transport?.ConnectedPeers;
            if (peers != null)
            {
                for (int i = 0; i < peers.Count; i++)
                {
                    var p = peers[i];
                    if (p != null && p.EffectiveFactionSlot == deadFaction)
                    {
                        p.FactionSlot = recipientFaction;
                        changed = true;
                    }
                }
            }
            for (int i = 0; i < DisconnectedMatchPeers.Count; i++)
            {
                if (DisconnectedMatchPeers[i].FactionSlot == deadFaction)
                    DisconnectedMatchPeers[i].FactionSlot = recipientFaction;
            }

            SyncLocalFactionSlotFromRoster();
            if (changed)
            {
                FactionOwnershipTracker.CaptureCurrentLobbySlotBindings(clearExisting: false);
                ModLogger.Info($"[CoopSessionManager] Reassigned exiled Faction {deadFaction} members -> Faction {recipientFaction}.");
            }
        }

        private static byte AllocateFreeFactionSlotForJoiningPeer(PeerInfo peer, byte? preferredSlot = null)
        {
            if (GameMode == CoopGameMode.MultiFaction)
            {
                int maxF = CoopLimits.MaxFactions;
                if (preferredSlot.HasValue && preferredSlot.Value >= 1 && preferredSlot.Value <= maxF)
                    return preferredSlot.Value;
                if (peer != null
                    && FactionOwnershipTracker.IsInitialized
                    && FactionOwnershipTracker.TryResolveSavedSlotForPeer(peer.SteamId64, peer.PlayerName, null, out byte savedSlot)
                    && savedSlot >= 1 && savedSlot <= maxF)
                {
                    return savedSlot;
                }
                if (peer != null && peer.FactionSlot >= 1 && peer.FactionSlot <= maxF)
                    return peer.FactionSlot;

                // Place new Multi-Faction player into the least-populated faction (even distribution by default).
                var counts = new int[maxF + 1];
                for (int i = 0; i < _lobbyRoster.Count; i++)
                {
                    var p = _lobbyRoster[i];
                    if (p == null || (peer != null && p.PlayerId == peer.PlayerId)) continue;
                    byte s = p.EffectiveFactionSlot;
                    if (s >= 1 && s <= maxF) counts[s]++;
                }
                byte best = 1;
                for (byte f = 2; f <= maxF; f++)
                {
                    if (counts[f] < counts[best])
                        best = f;
                }
                return best;
            }

            int maxArchon = CoopLimits.MaxPlayers;
            var used = new HashSet<byte>();
            for (int i = 0; i < _lobbyRoster.Count; i++)
            {
                var p = _lobbyRoster[i];
                if (p == null || (peer != null && p.PlayerId == peer.PlayerId)) continue;
                used.Add(p.EffectiveFactionSlot);
            }

            if (preferredSlot.HasValue && preferredSlot.Value >= 1 && preferredSlot.Value <= maxArchon && !used.Contains(preferredSlot.Value))
                return preferredSlot.Value;
            if (peer != null && peer.FactionSlot >= 1 && peer.FactionSlot <= maxArchon && !used.Contains(peer.FactionSlot))
                return peer.FactionSlot;
            if (peer != null && peer.PlayerId >= 1 && peer.PlayerId <= maxArchon && !used.Contains(peer.PlayerId))
                return peer.PlayerId;

            for (byte s = 1; s <= maxArchon; s++)
            {
                if (!used.Contains(s)) return s;
            }
            return peer != null && peer.PlayerId >= 1 ? peer.PlayerId : (byte)1;
        }

        private static void RestoreRosterSlotsFromSavedBindings()
        {
            if (_lobbyRoster.Count == 0 || !FactionOwnershipTracker.HasSavedSlotBindings)
                return;

            int maxF = CoopLimits.MaxFactions;
            var assignedByPeerId = new Dictionary<byte, byte>();
            var counts = new int[maxF + 1];

            // Pass 1: exact SteamId64 matches (non-exclusive: multiple players may share one faction).
            for (int i = 0; i < _lobbyRoster.Count; i++)
            {
                var p = _lobbyRoster[i];
                if (p == null || p.SteamId64 == 0UL) continue;
                if (FactionOwnershipTracker.TryResolveSavedSlotForPeer(p.SteamId64, null, null, out byte slot)
                    && slot >= 1 && slot <= maxF)
                {
                    assignedByPeerId[p.PlayerId] = slot;
                    counts[slot]++;
                }
            }

            // Pass 2: PlayerName fallback (LAN / Loopback / offline SteamId=0).
            for (int i = 0; i < _lobbyRoster.Count; i++)
            {
                var p = _lobbyRoster[i];
                if (p == null || assignedByPeerId.ContainsKey(p.PlayerId)) continue;
                if (FactionOwnershipTracker.TryResolveSavedSlotForPeer(p.SteamId64, p.PlayerName, null, out byte slot)
                    && slot >= 1 && slot <= maxF)
                {
                    assignedByPeerId[p.PlayerId] = slot;
                    counts[slot]++;
                }
            }

            if (assignedByPeerId.Count == 0)
                return;

            byte[] participating = FactionOwnershipTracker.GetParticipatingSlotsSorted();
            for (int i = 0; i < _lobbyRoster.Count; i++)
            {
                var p = _lobbyRoster[i];
                if (p == null) continue;
                if (assignedByPeerId.TryGetValue(p.PlayerId, out byte matchedSlot))
                {
                    p.FactionSlot = matchedSlot;
                    continue;
                }

                // Unmatched player: prefer least-populated alive participating faction.
                byte fallback = 0;
                int bestCnt = int.MaxValue;
                if (participating != null)
                {
                    for (int k = 0; k < participating.Length; k++)
                    {
                        byte cand = participating[k];
                        if (cand < 1 || cand > maxF || FactionOwnershipTracker.IsExiled(cand)) continue;
                        if (counts[cand] < bestCnt)
                        {
                            bestCnt = counts[cand];
                            fallback = cand;
                        }
                    }
                    if (fallback == 0 && participating.Length > 0)
                        fallback = participating[0];
                }
                if (fallback == 0)
                    fallback = 1;
                p.FactionSlot = fallback;
                counts[fallback]++;
            }

            SyncLocalFactionSlotFromRoster();
            FactionOwnershipTracker.CaptureCurrentLobbySlotBindings(clearExisting: false);
            ModLogger.Info($"[CoopSessionManager] Restored {assignedByPeerId.Count} player faction binding(s) from Multi-Faction save.");
        }

        public static void RequestSeatSwap(byte targetSlot)
        {
            int maxSlot = MaxFactionSlots;
            if (targetSlot < 1 || targetSlot > maxSlot) return;
            if (!IsSessionActive || Transport == null || IsInSyncedLevel || RoomPhase != LobbyRoomPhase.InLobby)
                return;
            if (Transport.LocalPlayerId == 0) return;

            if (Transport.IsHost)
            {
                ApplyHostSeatSwap(Transport.LocalPlayerId, targetSlot);
                return;
            }

            Transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.LobbySeatSwapRequest, w =>
            {
                w.Write(targetSlot);
            });
        }

        /// <summary>
        /// Host-only helper: directly assign any player in the lobby to a target faction (1..MaxFactions)
        /// in Multi-Faction mode without displacing other players in that faction.
        /// </summary>
        public static void RequestHostAssignFaction(byte targetTransportPlayerId, byte targetFaction)
        {
            if (!IsSessionActive || Transport == null || !Transport.IsHost) return;
            if (IsInSyncedLevel || RoomPhase != LobbyRoomPhase.InLobby) return;
            if (GameMode != CoopGameMode.MultiFaction) return;
            if (targetFaction < 1 || targetFaction > CoopLimits.MaxFactions) return;
            ApplyHostSeatSwap(targetTransportPlayerId, targetFaction);
        }

        /// <summary>
        /// Host-only helper: randomly and evenly distributes all online lobby players across
        /// Math.Min(playerCount, CoopLimits.MaxFactions) distinct factions (max size difference <= 1).
        /// </summary>
        public static void RandomizeFactionsEvenly()
        {
            if (!IsSessionActive || Transport == null || !Transport.IsHost) return;
            if (IsInSyncedLevel || RoomPhase != LobbyRoomPhase.InLobby) return;
            if (GameMode != CoopGameMode.MultiFaction) return;
            if (_lobbyRoster.Count == 0) return;

            int n = _lobbyRoster.Count;
            int maxF = CoopLimits.MaxFactions;
            int k = Math.Min(n, maxF);
            if (k < 1) return;

            var rng = new Random(unchecked(Environment.TickCount ^ Guid.NewGuid().GetHashCode()));

            var shuffledPeers = new List<PeerInfo>(_lobbyRoster);
            for (int i = shuffledPeers.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                var tmp = shuffledPeers[i];
                shuffledPeers[i] = shuffledPeers[j];
                shuffledPeers[j] = tmp;
            }

            var factions = new List<byte>(maxF);
            for (byte f = 1; f <= maxF; f++) factions.Add(f);
            for (int i = factions.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                byte tmp = factions[i];
                factions[i] = factions[j];
                factions[j] = tmp;
            }

            for (int i = 0; i < shuffledPeers.Count; i++)
            {
                shuffledPeers[i].FactionSlot = factions[i % k];
            }

            var assignLog = new System.Text.StringBuilder();
            for (int i = 0; i < _lobbyRoster.Count; i++)
            {
                var p = _lobbyRoster[i];
                if (p == null) continue;
                if (assignLog.Length > 0) assignLog.Append(", ");
                assignLog.Append('P').Append(p.PlayerId).Append('(').Append(p.PlayerName).Append(")->F").Append(p.EffectiveFactionSlot);
            }
            ModLogger.Info($"[CoopSessionManager] Randomized {n} player(s) evenly across {k} faction(s): {assignLog}");
            SyncLocalFactionSlotFromRoster();
            BroadcastLobbyRoster();
            LobbyStateChanged?.Invoke();
        }

        private static void ApplyHostSeatSwap(byte requesterTransportId, byte targetSlot)
        {
            if (!IsSessionActive || Transport == null || !Transport.IsHost) return;
            int maxSlot = MaxFactionSlots;
            if (IsInSyncedLevel || RoomPhase != LobbyRoomPhase.InLobby || targetSlot < 1 || targetSlot > maxSlot) return;

            var requester = _lobbyRoster.Find(p => p.PlayerId == requesterTransportId);
            if (requester == null) return;
            byte oldSlot = requester.EffectiveFactionSlot;
            if (oldSlot == targetSlot) return;

            if (GameMode == CoopGameMode.MultiFaction)
            {
                // Multi-Faction allows unlimited players per faction (cooperative team Archon):
                // never displace existing members of targetSlot.
                requester.FactionSlot = targetSlot;
                ModLogger.Info($"[CoopSessionManager] Lobby faction select: Transport P{requesterTransportId} ({requester.PlayerName}) Faction {oldSlot} -> Faction {targetSlot}.");
            }
            else
            {
                var occupant = _lobbyRoster.Find(p => p.PlayerId != requesterTransportId && p.EffectiveFactionSlot == targetSlot);
                if (occupant != null)
                    occupant.FactionSlot = oldSlot;
                requester.FactionSlot = targetSlot;

                ModLogger.Info($"[CoopSessionManager] Lobby seat swap: Transport P{requesterTransportId} ({requester.PlayerName}) P{oldSlot} -> P{targetSlot}" +
                    (occupant != null ? $" (swapped with Transport P{occupant.PlayerId})" : " (empty slot)"));
            }

            SyncLocalFactionSlotFromRoster();
            BroadcastLobbyRoster();
            LobbyStateChanged?.Invoke();
        }

        public static void DismissDisconnectAlert()
        {
            DisconnectAlertDismissed = true;
        }

        public static void ClearDisconnectAlertAndReservations()
        {
            DisconnectedMatchPeers.Clear();
            HasDisconnectAlert = false;
            DisconnectAlertSlot = 0;
            DisconnectAlertPlayerName = string.Empty;
            DisconnectAlertDismissed = false;
            UI.DisconnectNoticeOverlay.Reset();
        }

        private static void EnsureDisconnectAlertUpdated(bool broadcastToClients = false)
        {
            if (DisconnectedMatchPeers.Count == 0)
            {
                bool wasActive = HasDisconnectAlert;
                HasDisconnectAlert = false;
                DisconnectAlertSlot = 0;
                DisconnectAlertPlayerName = string.Empty;
                DisconnectAlertDismissed = false;
                if (wasActive && broadcastToClients)
                    BroadcastDisconnectNotice(false, 0, string.Empty);
                return;
            }

            var latest = DisconnectedMatchPeers[DisconnectedMatchPeers.Count - 1];
            HasDisconnectAlert = true;
            DisconnectAlertSlot = latest.FactionSlot;
            DisconnectAlertPlayerName = latest.PlayerName ?? $"Player {latest.FactionSlot}";
            DisconnectAlertDismissed = false;
            if (broadcastToClients)
                BroadcastDisconnectNotice(true, DisconnectAlertSlot, DisconnectAlertPlayerName);
        }

        private static void BroadcastDisconnectNotice(bool active, byte slot, string playerName)
        {
            if (Transport == null || !Transport.IsHost || !IsSessionActive) return;
            Transport.Broadcast(SendChannel.ReliableCommand, PacketType.PeerDisconnectNotice, w =>
            {
                w.Write(active);
                w.Write(slot);
                w.Write(playerName ?? string.Empty);
            });
        }

        public static void TogglePauseForDisconnectWait()
        {
            if (!IsSessionActive || !IsInSyncedLevel) return;
            bool curPaused = LockstepClock.PausedBySession || (DXGame.Current != null && DXGame.Current.Paused);
            bool nextPaused = !curPaused;

            if (Transport == null || Transport.ConnectedPeers == null || Transport.ConnectedPeers.Count <= 1)
            {
                // Host is alone waiting for disconnect reconnect; toggle session pause immediately.
                LockstepClock.SetSessionPause(nextPaused);
                if (DXGame.Current != null)
                    DXGame.Current.Paused = nextPaused;
                GameBridge.ShowTopBanner(
                    nextPaused ? "已暂停游戏，等待断线玩家通过 Steam 加入重连" : "已恢复游戏",
                    nextPaused ? Color.Gold : Color.SpringGreen,
                    3000);
                return;
            }

            PauseSyncController.RequestPause(nextPaused);
        }

        public static bool HostSaveAndExitFromAlert(string overrideSaveName = null)
        {
            if (!IsSessionActive || Transport == null || !Transport.IsHost)
                return false;
            return GameBridge.SaveCurrentLevelAndExit(overrideSaveName);
        }

        public static void StartHostSession(bool useLoopback, int lanPort = 0, int lanUdpPort = 0, string publicUdpEndpoint = null)
        {
            StopSession();
            int seed = RollNewGameSeed();
            LockstepClock.EnableDeterministicSandbox(seed);
            LockstepClock.RequestPostLoadCalibration(seed, markLoading: false);
            LockstepClock.ResetBehaviourRandom(seed);

            LocalTcpLoopbackTransport.HostRoomPhaseProvider = () => (byte)RoomPhase;
            Transport = lanPort > 0
                ? (INetworkTransport)CreateLanTransport(host: true, port: lanPort, udpPort: lanUdpPort, publicUdpEndpoint: publicUdpEndpoint)
                : CreateTransport(useLoopback);
            BindTransportEvents();
            Transport.StartHost(CoopLimits.MaxPlayers);

            _lobbyRoster.Clear();
            if (Transport.ConnectedPeers != null)
            {
                foreach (var p in Transport.ConnectedPeers)
                {
                    _lobbyRoster.Add(new PeerInfo
                    {
                        PlayerId = p.PlayerId,
                        PlayerName = p.PlayerName,
                        SteamId64 = p.SteamId64,
                        IsReady = true,
                        IsLocalOrPrivateLan = p.IsLocalOrPrivateLan
                    });
                }
            }
            RoomPhase = LobbyRoomPhase.InLobby;
            HostLaunchIntent = HostLaunchKind.None;
            BalancePreset = CoopBalancePreset.Balanced;
            GameMode = CoopGameMode.Archon;
            DefeatRule = MultiFactionDefeatRule.AllBasesLost;
            SpawnMode = MultiFactionSpawnMode.Separated;
            ResumeCountdownEnabled = true;
            FactionOwnershipTracker.Reset();
            HostActionHint = string.Empty;

            CommandInterceptor.LocalPlayerId = 1;
            CommandInterceptor.OnLocalCommandCaptured = OnLocalCommandCaptured;
            RefreshLocalExternalModsConflict();
            string hostMode = lanPort > 0 ? "LanTcp" : (useLoopback ? "LocalLoopback" : "SteamP2P");
            ModLogger.Info($"[CoopSessionManager] Started Host Session (Mode={hostMode}, seed={seed}, verTag={ModInfo.HandshakeVersionTag}).");
            LobbyStateChanged?.Invoke();
        }

        public static void JoinSession(bool useLoopback, string targetAddressOrSteamId, bool lanMode = false)
        {
            StopSession();
            RefreshLocalExternalModsConflict();
            CurrentSessionSeed = SyncSeed;
            LockstepClock.EnableDeterministicSandbox(CurrentSessionSeed);
            LockstepClock.RequestPostLoadCalibration(CurrentSessionSeed, markLoading: false);
            LockstepClock.ResetBehaviourRandom(CurrentSessionSeed);

            Transport = lanMode
                ? (INetworkTransport)CreateLanTransport(host: false, port: 0)
                : CreateTransport(useLoopback);
            BindTransportEvents();
            Transport.ConnectToHost(targetAddressOrSteamId);

            RoomPhase = LobbyRoomPhase.InLobby;
            HostLaunchIntent = HostLaunchKind.None;
            BalancePreset = CoopBalancePreset.Balanced;
            GameMode = CoopGameMode.Archon;
            DefeatRule = MultiFactionDefeatRule.AllBasesLost;
            SpawnMode = MultiFactionSpawnMode.Separated;
            ResumeCountdownEnabled = true;
            FactionOwnershipTracker.Reset();
            HostActionHint = string.Empty;
            CommandInterceptor.OnLocalCommandCaptured = OnLocalCommandCaptured;
            string joinMode = lanMode ? "LanTcp" : (useLoopback ? "LocalLoopback" : "SteamP2P");
            ModLogger.Info($"[CoopSessionManager] Joining Session at '{targetAddressOrSteamId}' (Mode={joinMode}).");
            LobbyStateChanged?.Invoke();
        }

        public static void StopSession(bool preserveRejectReason = false)
        {
            CommandInterceptor.IsInterceptionEnabled = false;
            CommandInterceptor.OnLocalCommandCaptured = null;
            CommandInterceptor.SuppressIndividualMoveExecution = false;
            CommandInterceptor.InQueueAutoAdvance = false;
            CommandExecutor.IsReplayingCommand = false;
            IsInSyncedLevel = false;
            RoomPhase = LobbyRoomPhase.Idle;
            HostLaunchIntent = HostLaunchKind.None;
            BalancePreset = CoopBalancePreset.Balanced;
            GameMode = CoopGameMode.Archon;
            DefeatRule = MultiFactionDefeatRule.AllBasesLost;
            SpawnMode = MultiFactionSpawnMode.Separated;
            ResumeCountdownEnabled = true;
            FactionOwnershipTracker.Reset();
            HostActionHint = string.Empty;
            HasVersionMismatch = false;
            VersionMismatchSummary = string.Empty;
            _versionMismatchAlertedKeys.Clear();
            _pendingVersionMismatchAlert = null;
            _externalModsBannerLogged = false;
            RefreshLocalExternalModsConflict();
            SteamLobbyError = string.Empty;
            _pendingSteamLobbyErrorAlert = null;
            ShouldOpenLobbyOnMainMenu = false;
            _pendingClientReturnToMainMenu = false;
            _suppressReturnNotice = false;
            _lobbyRoster.Clear();
            LocalTcpLoopbackTransport.HostRoomPhaseProvider = null;
            ResetSyncTrackingState();
            LockstepClock.DisableDeterministicSandbox();
            AllyStates.Clear();
            _localOutgoingQueue.Clear();
            _hostTurnBuffer.Clear();
            _hostSymmetricQueue.Clear();
            _pendingTurnCommands.Clear();
            UI.MultiFactionPanel.Reset();
            UI.ManualSyncButton.Reset();
            UI.ResumeCountdownToggleButton.Reset();
            UI.AllyAlertToggleButton.Reset();
            UI.PerfOverlayRenderer.Reset();
            UI.SnapshotProgressOverlay.Reset();
            ClearDisconnectAlertAndReservations();
            _pendingOpenGameMenuAfterPause = false;
            _pendingOpenGameMenuRequestedAtTicks = -1.0;
            _allowDirectGameMenuOpenOnce = false;
            _coopGameMenuModalOpened = false;
            _lastManualResyncRequestTicks = -100000.0;
            _peerLastManualResyncRequestTicks.Clear();
            UI.AllyOverlayRenderer.ClearUnitFactionRings();
            _hostLastBroadcastSimTick = -1;
            _hostLastBroadcastTargetTick = -1;
            _hostSealedPauseAtTick = -1;
            InputDelayTicks = MinInputDelayTicks;
            CurrentSmoothedRttMs = 0.0;
            LocalRttToHostMs = -1.0;
            _syncedRoomPeerLinks.Clear();
            _lastRttProbeTicks = -100000.0;
            _lastDelayAdjustTicks = -100000.0;
            _peerSmoothedRttMs.Clear();
            _peerRttSampleTicks.Clear();
            _peerLastSimTick.Clear();
            _peerLastSimTickWallMs.Clear();
            _peerSmoothedMsptMs.Clear();
            _peerSmoothedFrameMs.Clear();
            _syncedRoomBottleneckPid = 0;
            _syncedRoomBottleneckKind = BottleneckKind_None;
            _gateLastObservedTick = -1;
            _gateWaitStartTicks = -1.0;
            _awaitingSnapshotLoad = false;
            _awaitingClientSnapshotAck = false;
            _awaitingClientAckStartTicks = -1.0;
            _hostSnapshotReloadPending = false;
            _hostWaitingOwnReload = false;
            _clientSnapshotAckReceived = false;
            _clientSnapshotAckPeers.Clear();
            _deferredSessionStartPending = false;
            _hasEnteredSyncedLevelInMatch = false;
            _pendingResyncSelectionGroups = null;
            _lastAutoResyncTicks = -100000.0;
            _peerLastPosSyncSentTicks.Clear();
            _peerLastFullPosAlignSentTicks.Clear();
            _lastEntityPosCorrectedTick.Clear();
            ClearMultiFactionLiveSyncQueues();
            _pendingHostSnapshotExport = false;
            _pendingClientSnapshotLoadPath = null;
            _lateJoinInProgress = false;
            _lateJoinPeerId = 0;
            _lateJoinForcedPause = false;
            if (!preserveRejectReason)
                _pendingJoinRejectReason = null;
            ResetClientReconnectState();
            _pendingBroadcastSavBytes = null;
            _pendingBroadcastChkText = null;
            _kickingLoadFade = false;
            _loadFadeKickStartTicks = -1.0;
            _incomingChunks.Clear();
            _expectedChunks = 0;
            _expectedSaveBytes = 0;
            _clientReceivedSnapshotBytes = 0;
            _clientRxLastSampleBytes = 0;
            _clientRxLastSampleTicks = -1.0;
            _clientSmoothedRxBps = 0.0;
            _clientWaitingSessionStartAfterAck = false;
            _hasSentSessionStartInLevel = false;
            _lastSnapshotAckSentTicks = -100000.0;
            _lastAssembledSaveBytes = 0;
            _lastAssembledChunks = 0;
            _lastAssembledCheckContent = string.Empty;
            _lastAssembledSeed = 0;
            _lastAssembledIdCounter = 0;
            _lastAssembledAtTicks = -1.0;
            _lastSnapshotRxTicks = -1.0;
            _lastSnapshotChunkRequestTicks = -1.0;
            _firstUnheadedChunkRxTicks = -1.0;
            _clientHostLoadingPhaseSinceTicks = -1.0;
            ClearActiveSnapshotCache();
            _peerSmoothedMsptMs.Clear();
            _peerSmoothedFrameMs.Clear();
            _syncedRoomBottleneckPid = 0;
            _syncedRoomBottleneckKind = BottleneckKind_None;
            _networkGate = new TurnInputTickGate();
            DXGame.LastGameTimeIAUpdate = 0.0;
            DXPhysicWorld.LastGameTimeUpdatePhysics = 0.0;

            if (Transport != null)
            {
                Transport.Dispose();
                Transport = null;
            }
            try
            {
                if (DXGame.Current != null && !DXGame.Current.InputEnabled)
                    DXGame.Current.InputEnabled = true;
            }
            catch { }
            LobbyStateChanged?.Invoke();
        }

        public static void OnReturningToMainMenu()
        {
            if (!IsSessionActive) return;

            bool isHost = Transport.IsHost;
            bool suppressBroadcast = _suppressReturnNotice;
            _suppressReturnNotice = false;

            IsInSyncedLevel = false;
            CommandInterceptor.IsInterceptionEnabled = false;
            try
            {
                if (DXGame.Current != null && !DXGame.Current.InputEnabled)
                    DXGame.Current.InputEnabled = true;
            }
            catch { }
            CommandInterceptor.SuppressIndividualMoveExecution = false;
            CommandInterceptor.InQueueAutoAdvance = false;
            CommandExecutor.IsReplayingCommand = false;
            PauseSyncController.CancelCountdown();
            LockstepClock.SetSessionPause(false);
            RenderVisualInterpolationPatch.ExitVisualSceneUpdate(DXGame.Current);
            RenderVisualInterpolationPatch.Reset();

            ResetSyncTrackingState();
            Patches.CustomMapSyncManager.ResetForLevelBoundary(resetDefaultParams: true);
            AllyStates.Clear();
            _localOutgoingQueue.Clear();
            _hostTurnBuffer.Clear();
            _hostSymmetricQueue.Clear();
            _pendingTurnCommands.Clear();
            UI.MultiFactionPanel.Reset();
            UI.ManualSyncButton.Reset();
            UI.ResumeCountdownToggleButton.Reset();
            UI.AllyAlertToggleButton.Reset();
            UI.PerfOverlayRenderer.Reset();
            UI.SnapshotProgressOverlay.Reset();
            ClearDisconnectAlertAndReservations();
            _pendingOpenGameMenuAfterPause = false;
            _pendingOpenGameMenuRequestedAtTicks = -1.0;
            _allowDirectGameMenuOpenOnce = false;
            _coopGameMenuModalOpened = false;
            _lastManualResyncRequestTicks = -100000.0;
            _peerLastManualResyncRequestTicks.Clear();
            UI.AllyOverlayRenderer.ClearUnitFactionRings();
            _hostLastBroadcastSimTick = -1;
            _hostLastBroadcastTargetTick = -1;
            _hostSealedPauseAtTick = -1;
            InputDelayTicks = MinInputDelayTicks;
            CurrentSmoothedRttMs = 0.0;
            LocalRttToHostMs = -1.0;
            _syncedRoomPeerLinks.Clear();
            _lastRttProbeTicks = -100000.0;
            _lastDelayAdjustTicks = -100000.0;
            _peerSmoothedRttMs.Clear();
            _peerRttSampleTicks.Clear();
            _peerLastSimTick.Clear();
            _peerLastSimTickWallMs.Clear();
            _peerSmoothedMsptMs.Clear();
            _peerSmoothedFrameMs.Clear();
            _syncedRoomBottleneckPid = 0;
            _syncedRoomBottleneckKind = BottleneckKind_None;
            _gateLastObservedTick = -1;
            _gateWaitStartTicks = -1.0;
            _awaitingSnapshotLoad = false;
            _awaitingClientSnapshotAck = false;
            _awaitingClientAckStartTicks = -1.0;
            _hostSnapshotReloadPending = false;
            _hostWaitingOwnReload = false;
            _clientSnapshotAckReceived = false;
            _clientSnapshotAckPeers.Clear();
            _deferredSessionStartPending = false;
            _hasEnteredSyncedLevelInMatch = false;
            _pendingResyncSelectionGroups = null;
            LockstepClock.ClearLoadingFlag();
            FactionOwnershipTracker.Reset();
            _pendingHostSnapshotExport = false;
            _pendingClientSnapshotLoadPath = null;
            _lateJoinInProgress = false;
            _lateJoinPeerId = 0;
            _lateJoinForcedPause = false;
            _pendingJoinRejectReason = null;
            ResetClientReconnectState();
            _pendingBroadcastSavBytes = null;
            _pendingBroadcastChkText = null;
            _kickingLoadFade = false;
            _loadFadeKickStartTicks = -1.0;
            _incomingChunks.Clear();
            _expectedChunks = 0;
            _expectedSaveBytes = 0;
            _clientReceivedSnapshotBytes = 0;
            _clientRxLastSampleBytes = 0;
            _clientRxLastSampleTicks = -1.0;
            _clientSmoothedRxBps = 0.0;
            _clientWaitingSessionStartAfterAck = false;
            _hasSentSessionStartInLevel = false;
            _lastSnapshotAckSentTicks = -100000.0;
            _lastAssembledSaveBytes = 0;
            _lastAssembledChunks = 0;
            _lastAssembledCheckContent = string.Empty;
            _lastAssembledSeed = 0;
            _lastAssembledIdCounter = 0;
            _lastAssembledAtTicks = -1.0;
            _lastSnapshotRxTicks = -1.0;
            _lastSnapshotChunkRequestTicks = -1.0;
            _firstUnheadedChunkRxTicks = -1.0;
            _clientHostLoadingPhaseSinceTicks = -1.0;
            ClearActiveSnapshotCache();
            _peerSmoothedMsptMs.Clear();
            _peerSmoothedFrameMs.Clear();
            _syncedRoomBottleneckPid = 0;
            _syncedRoomBottleneckKind = BottleneckKind_None;
            _networkGate = new TurnInputTickGate();
            DXGame.LastGameTimeIAUpdate = 0.0;
            DXPhysicWorld.LastGameTimeUpdatePhysics = 0.0;
            LockstepClock.TickGate = null;

            ShouldOpenLobbyOnMainMenu = true;

            if (isHost)
            {
                foreach (var p in _lobbyRoster)
                {
                    if (p.PlayerId != 1) p.IsReady = false;
                }
                RoomPhase = LobbyRoomPhase.InLobby;
                HostActionHint = string.Empty;
                RollNewGameSeed();

                if (!suppressBroadcast)
                {
                    Transport.Broadcast(SendChannel.ReliableCommand, PacketType.LobbyHostNotice, w =>
                    {
                        w.Write((byte)LobbyHostNoticeType.ReturnToLobby);
                    });
                }
                BroadcastLobbyRoster();
                ModLogger.Info("[CoopSessionManager] Host returning to Main Menu -> preserved connection and returned room to Lobby.");
            }
            else
            {
                if (!suppressBroadcast)
                {
                    SetLocalReady(false);
                    ModLogger.Info("[CoopSessionManager] Client returning to Main Menu -> preserved connection and notified Host Unready.");
                }
                else
                {
                    foreach (var p in _lobbyRoster)
                    {
                        if (p.PlayerId != 1) p.IsReady = false;
                    }
                    RoomPhase = LobbyRoomPhase.InLobby;
                    HostActionHint = string.Empty;
                    Transport.SyncPeers(_lobbyRoster);
                    ModLogger.Info("[CoopSessionManager] Client followed Host back to Lobby.");
                }
            }
            LobbyStateChanged?.Invoke();
        }

        private static INetworkTransport CreateLanTransport(bool host, int port, int udpPort = 0, string publicUdpEndpoint = null)
        {
            INetworkTransport transport = new LocalTcpLoopbackTransport
            {
                IsLanMode = true,
                BindAddress = host ? "0.0.0.0" : "127.0.0.1",
                ListenPort = (host && port > 0 && port <= 65535) ? port : LocalTcpLoopbackTransport.DefaultPort,
                ListenUdpPort = (host && udpPort > 0 && udpPort <= 65535) ? udpPort : 0,
                PublicUdpEndpoint = host ? (publicUdpEndpoint ?? string.Empty) : string.Empty
            };
            if (TestHarnessConfig.HasChaos)
            {
                var envCfg = ChaosConfig.FromString(TestHarnessConfig.ChaosSpec);
                envCfg.Enabled = true;
                LocalChaosEnabled = true;
                LocalChaosLatencyMs = envCfg.LatencyMs;
                LocalChaosJitterMs = envCfg.JitterMs;
                LocalChaosLossRate = envCfg.LossRate;
                transport = new ChaosTransport(transport, envCfg);
                ModLogger.Info($"[CoopSessionManager] Chaos injection active on LanTcp: {TestHarnessConfig.ChaosSpec}");
            }
            return transport;
        }

        private static INetworkTransport CreateTransport(bool useLoopback)
        {
            INetworkTransport transport = useLoopback
                ? (INetworkTransport)new LocalTcpLoopbackTransport()
                : new SteamP2PTransport();

            if (TestHarnessConfig.HasChaos)
            {
                var envCfg = ChaosConfig.FromString(TestHarnessConfig.ChaosSpec);
                envCfg.Enabled = true;
                LocalChaosEnabled = true;
                LocalChaosLatencyMs = envCfg.LatencyMs;
                LocalChaosJitterMs = envCfg.JitterMs;
                LocalChaosLossRate = envCfg.LossRate;
                transport = new ChaosTransport(transport, envCfg);
                ModLogger.Info($"[CoopSessionManager] Chaos injection active: {TestHarnessConfig.ChaosSpec}");
            }
            else if (useLoopback)
            {
                transport = new ChaosTransport(transport, BuildLocalChaosConfig());
            }
            return transport;
        }

        private static void BindTransportEvents()
        {
            Transport.OnPeerConnected += peer =>
            {
                ModLogger.Info($"[CoopSessionManager] Peer connected: {peer?.PlayerName} (PlayerId={peer?.PlayerId}, Slot={peer?.EffectiveFactionSlot}, LocalId={Transport.LocalPlayerId})");

                if (Transport.IsHost)
                {
                    if (GameBridge.CurrentLevelState != null && peer != null)
                    {
                        bool isDuplicateActivePeer = peer.SteamId64 != 0 && _lobbyRoster.Exists(p =>
                            p.PlayerId == peer.PlayerId && p.SteamId64 == peer.SteamId64);
                        if (isDuplicateActivePeer
                            && ((_lateJoinInProgress && _lateJoinPeerId == peer.PlayerId)
                                || _pendingHostSnapshotExport
                                || _awaitingClientSnapshotAck
                                || _hostSnapshotReloadPending))
                        {
                            ModLogger.Info($"[LateJoin] Ignoring duplicate handshake for active P{peer.PlayerId} while sync is in progress.");
                            return;
                        }

                        if (!TryAcceptLateJoin(peer))
                        {
                            LobbyStateChanged?.Invoke();
                            return;
                        }

                        UpsertHostLobbyPeer(peer, ready: true, forcedFactionSlot: peer.FactionSlot);
                        RemoveDisconnectedReservationForPeer(peer);
                        EnsureDisconnectAlertUpdated(broadcastToClients: true);
                        BroadcastLobbyRoster();
                        GameBridge.ShowTopBanner($"P{peer.EffectiveFactionSlot} ({peer.PlayerName}) 正在重连加入，正在同步战局...", Color.Cyan, 4000);
                        RequestSnapshotBroadcast();
                    }
                    else
                    {
                        if (peer != null)
                            UpsertHostLobbyPeer(peer, ready: peer.PlayerId == 1 || peer.IsReady);
                        GameBridge.ShowTopBanner($"Co-op Peer Connected: {peer?.PlayerName}", Color.SpringGreen, 3000);
                        BroadcastLobbyRoster();
                    }
                }
                else
                {
                    GameBridge.ShowTopBanner($"Co-op Peer Connected: {peer?.PlayerName}", Color.SpringGreen, 3000);
                    if (Transport.ConnectedPeers != null && Transport.ConnectedPeers.Count > 0)
                    {
                        _lobbyRoster.Clear();
                        foreach (var p in Transport.ConnectedPeers)
                        {
                            _lobbyRoster.Add(new PeerInfo
                            {
                                PlayerId = p.PlayerId,
                                FactionSlot = p.EffectiveFactionSlot,
                                PlayerName = p.PlayerName,
                                SteamId64 = p.SteamId64,
                                IsReady = p.IsReady,
                                IsLocalOrPrivateLan = p.IsLocalOrPrivateLan
                            });
                        }
                    }
                    SyncLocalFactionSlotFromRoster();
                }
                LobbyStateChanged?.Invoke();
            };

            Transport.OnPeerDisconnected += playerId =>
            {
                var deadPeer = _lobbyRoster.Find(p => p.PlayerId == playerId);
                byte deadSlot = deadPeer?.EffectiveFactionSlot ?? playerId;
                string deadName = !string.IsNullOrEmpty(deadPeer?.PlayerName) ? deadPeer.PlayerName : $"Player {deadSlot}";
                ulong deadSteamId = deadPeer?.SteamId64 ?? 0UL;

                AllyStates.Remove(deadSlot);
                _peerSmoothedRttMs.Remove(playerId);
                _peerRttSampleTicks.Remove(playerId);
                _syncedRoomPeerLinks.Remove(playerId);
                _peerLastSimTick.Remove(playerId);
                _peerLastSimTickWallMs.Remove(playerId);
                _peerDesyncStates.Remove(playerId);
                _peerLastManualResyncRequestTicks.Remove(playerId);
                _peerLastPosSyncSentTicks.Remove(playerId);
                _peerLastFullPosAlignSentTicks.Remove(playerId);
                _clientSnapshotAckPeers.Remove(playerId);
                if (playerId == _lateJoinPeerId)
                {
                    bool abortedLateJoinExport = _lateJoinInProgress && _pendingHostSnapshotExport;
                    _lateJoinInProgress = false;
                    _lateJoinPeerId = 0;
                    if (abortedLateJoinExport)
                    {
                        _pendingHostSnapshotExport = false;
                        if (_lateJoinForcedPause)
                            LockstepClock.SetSessionPause(false);
                    }
                    _lateJoinForcedPause = false;
                    _lateJoinWasAlreadyPaused = false;
                }
                _lobbyRoster.RemoveAll(p => p.PlayerId == playerId);
                if (Transport != null && Transport.IsHost)
                    UpdateAdaptiveInputDelay();

                if (Transport != null && Transport.IsHost)
                {
                    bool inActiveMatch = playerId != 1
                        && (IsInSyncedLevel || (GameBridge.CurrentLevelState != null && !GameBridge.IsLevelEnded()));
                    if (inActiveMatch)
                    {
                        DisconnectedMatchPeers.RemoveAll(r =>
                            (deadSteamId != 0UL && r.SteamId64 == deadSteamId)
                            || r.FactionSlot == deadSlot);
                        DisconnectedMatchPeers.Add(new DisconnectedPeerReservation
                        {
                            SteamId64 = deadSteamId,
                            PlayerName = deadName,
                            FactionSlot = deadSlot,
                            DisconnectedAtTicks = DXHelper_Environment.Ticks
                        });
                        if (UnwrapTransport() is SteamP2PTransport steamTrans)
                            steamTrans.SetLobbyJoinable(true);

                        EnsureDisconnectAlertUpdated(broadcastToClients: true);
                        ModLogger.Warn($"[Disconnect] Mid-game peer {deadName} (TransportP{playerId}, FactionSlot P{deadSlot}) disconnected. Ownership preserved; slot P{deadSlot} reserved for Steam rejoin.");
                        GameBridge.ShowTopBanner($"玩家 {deadName} (P{deadSlot}) 已断线（基地已保留）！可暂停等待 Steam 加入重连或保存退出", Color.OrangeRed, 6000);
                    }
                    else
                    {
                        GameBridge.ShowTopBanner($"Player {deadSlot} Disconnected", Color.OrangeRed, 3000);
                    }

                    BroadcastLobbyRoster();
                    LobbyStateChanged?.Invoke();
                    if (_awaitingClientSnapshotAck && AreAllConnectedClientsSnapshotAcked())
                    {
                        _clientSnapshotAckReceived = true;
                        TryCompleteHostSyncBarrier();
                    }
                }
                else if (Transport != null && !Transport.IsHost)
                {
                    if (playerId == 1)
                    {
                        _networkGate.MarkReady(int.MaxValue);
                        IsInSyncedLevel = false;
                        bool hasRejectReason = !string.IsNullOrEmpty(_pendingJoinRejectReason);
                        if (!hasRejectReason)
                            GameBridge.ShowTopBanner("Host disconnected / Room disbanded", Color.OrangeRed, 3500);
                        StopSession(preserveRejectReason: hasRejectReason);
                    }
                    else
                    {
                        if (IsInSyncedLevel || (GameBridge.CurrentLevelState != null && !GameBridge.IsLevelEnded()))
                        {
                            HasDisconnectAlert = true;
                            DisconnectAlertSlot = deadSlot;
                            DisconnectAlertPlayerName = deadName;
                            DisconnectAlertDismissed = false;
                            GameBridge.ShowTopBanner($"玩家 {deadName} (P{deadSlot}) 已断线（基地保留，等待房主处理）", Color.OrangeRed, 5000);
                        }
                        else
                        {
                            GameBridge.ShowTopBanner($"Player {deadSlot} Disconnected", Color.OrangeRed, 3000);
                        }
                        LobbyStateChanged?.Invoke();
                    }
                }
            };

            Transport.OnPacketReceived += OnPacketReceived;
            Transport.OnVersionMismatch += OnTransportVersionMismatch;
            if (UnwrapTransport(Transport) is SteamP2PTransport steamTransport)
            {
                steamTransport.OnLobbyReady += () =>
                {
                    SteamLobbyError = string.Empty;
                    _pendingSteamLobbyErrorAlert = null;
                    LobbyStateChanged?.Invoke();
                };
                steamTransport.OnLobbyError += OnSteamLobbyError;
            }
        }

        private static void OnSteamLobbyError(string shortError, string detailError)
        {
            SteamLobbyError = shortError ?? string.Empty;
            _pendingSteamLobbyErrorAlert = detailError ?? shortError;
            LobbyStateChanged?.Invoke();
        }

        private static void OnTransportVersionMismatch(string peerName, string localVer, string remoteVer)
        {
            string peerLabel = string.IsNullOrEmpty(peerName)
                ? (Transport != null && Transport.IsHost ? "客机" : "房主")
                : peerName;
            string localDisp = ModLoaderCompat.FormatVersionTagDisplay(localVer);
            string remoteDisp = ModLoaderCompat.FormatVersionTagDisplay(remoteVer);
            bool envOnly = ModLoaderCompat.IsEnvironmentOnlyMismatch(localVer, remoteVer);

            HasVersionMismatch = true;
            VersionMismatchSummary = envOnly
                ? $"⚠ 运行环境不一致：本机 {localDisp} ≠ {peerLabel} {remoteDisp}"
                : $"⚠ 版本不一致：本机 {localDisp} ≠ {peerLabel} {remoteDisp}";

            if (Transport != null && !Transport.IsHost && LocalPeer != null && LocalPeer.IsReady)
            {
                SetLocalReady(false);
            }

            string key = $"{peerLabel}|{localVer}|{remoteVer}";
            if (_versionMismatchAlertedKeys.Add(key))
            {
                ModLogger.Warn($"[CoopSessionManager] {VersionMismatchSummary}");
                _pendingVersionMismatchAlert = envOnly
                    ? $"检测到联机双方游戏运行环境不一致！\n\n" +
                      $"本机环境：{localDisp}\n" +
                      $"对端 ({peerLabel})：{remoteDisp}\n\n" +
                      $"TABModLoader 修改了底层伤害结算、部队散开与电网传播逻辑，原版与 ModLoader 混连（或启用外部子模组）必定发生严重不同步。\n" +
                      $"请双方统一使用「纯 Steam 原版」或「相同版本 ModLoader（且在【模组】界面禁用其他子Mod）」，重新建立房间后再开始游戏！"
                    : $"检测到联机 Mod 版本或运行环境不一致！\n\n" +
                      $"本机版本：{localDisp}\n" +
                      $"对端 ({peerLabel})：{remoteDisp}\n\n" +
                      $"版本或环境不一致会导致市长候选不同、伤害/寻路计算分叉与严重不同步。\n" +
                      $"请所有联机玩家保持完全相同的 TABCoopMod 版本与运行环境（纯原版，或同版本 ModLoader 且无外部子Mod）后再开始游戏！";
                GameBridge.ShowTopBanner($"环境/版本不一致: {localDisp} != {remoteDisp}", Color.OrangeRed, 5000);
            }
            LobbyStateChanged?.Invoke();
        }

        /// <summary>
        /// Host accepts a peer that connected while a level is running. The existing
        /// full-resync path pauses everyone, lets the new client load, then resumes.
        /// </summary>
        private static void RemoveDisconnectedReservationForPeer(PeerInfo peer)
        {
            if (peer == null || DisconnectedMatchPeers.Count == 0) return;
            DisconnectedMatchPeers.RemoveAll(r =>
                (peer.SteamId64 != 0 && r.SteamId64 == peer.SteamId64)
                || r.FactionSlot == peer.EffectiveFactionSlot);
        }

        private static byte ResolveReconnectingFactionSlot(PeerInfo peer)
        {
            var occupied = new HashSet<byte>();
            foreach (var p in _lobbyRoster)
            {
                if (p != null && p.PlayerId != 0 && p.PlayerId != peer.PlayerId)
                    occupied.Add(p.EffectiveFactionSlot);
            }

            if (GameMode == CoopGameMode.MultiFaction)
            {
                // Multi-Faction allows shared factions: reconnect directly to the player's own reservation without requiring exclusivity.
                if (peer.SteamId64 != 0)
                {
                    var exactSteam = DisconnectedMatchPeers.Find(r => r.SteamId64 == peer.SteamId64);
                    if (exactSteam != null) return exactSteam.FactionSlot;
                }
                if (DisconnectedMatchPeers.Count > 0)
                {
                    string cleanName = (peer.PlayerName ?? string.Empty).Split('#')[0];
                    var nameMatch = DisconnectedMatchPeers.Find(r =>
                        !string.IsNullOrEmpty(r.PlayerName)
                        && string.Equals(r.PlayerName.Split('#')[0], cleanName, StringComparison.OrdinalIgnoreCase));
                    if (nameMatch != null) return nameMatch.FactionSlot;

                    var anyRes = DisconnectedMatchPeers.Find(r => !occupied.Contains(r.FactionSlot)) ?? DisconnectedMatchPeers[0];
                    if (anyRes != null) return anyRes.FactionSlot;
                }
                return FactionOwnershipTracker.PickReconnectFactionSlot(peer.SteamId64, occupied, peer.PlayerName);
            }

            if (peer.SteamId64 != 0)
            {
                var exactSteam = DisconnectedMatchPeers.Find(r => r.SteamId64 == peer.SteamId64 && !occupied.Contains(r.FactionSlot));
                if (exactSteam != null) return exactSteam.FactionSlot;
            }

            if (DisconnectedMatchPeers.Count > 0)
            {
                string cleanName = (peer.PlayerName ?? string.Empty).Split('#')[0];
                var nameMatch = DisconnectedMatchPeers.Find(r =>
                    !occupied.Contains(r.FactionSlot)
                    && !string.IsNullOrEmpty(r.PlayerName)
                    && string.Equals(r.PlayerName.Split('#')[0], cleanName, StringComparison.OrdinalIgnoreCase));
                if (nameMatch != null) return nameMatch.FactionSlot;

                var anyRes = DisconnectedMatchPeers.Find(r => !occupied.Contains(r.FactionSlot));
                if (anyRes != null) return anyRes.FactionSlot;
            }

            // Archon supports up to MaxPlayers (6). Prefer the peer's own slot (PlayerId), then any
            // free slot up to the cap (so a 4th..6th player can join mid-game, not just 2..3).
            int archonCap = CoopLimits.MaxPlayers;
            if (peer.PlayerId >= 1 && peer.PlayerId <= archonCap && !occupied.Contains(peer.PlayerId))
                return peer.PlayerId;
            for (byte s = 2; s <= archonCap; s++)
                if (!occupied.Contains(s)) return s;
            return !occupied.Contains(1) ? (byte)1 : (byte)0;
        }

        private static void UpsertHostLobbyPeer(PeerInfo peer, bool ready, byte? forcedFactionSlot = null)
        {
            if (peer == null) return;
            _lobbyRoster.RemoveAll(p =>
                p.PlayerId == peer.PlayerId
                || (peer.SteamId64 != 0 && p.SteamId64 == peer.SteamId64 && p.PlayerId != 1));
            byte slot = AllocateFreeFactionSlotForJoiningPeer(peer, forcedFactionSlot);
            peer.FactionSlot = slot;
            _lobbyRoster.Add(new PeerInfo
            {
                PlayerId = peer.PlayerId,
                FactionSlot = slot,
                PlayerName = peer.PlayerName,
                SteamId64 = peer.SteamId64,
                IsReady = peer.PlayerId == 1 || ready,
                IsLocalOrPrivateLan = peer.IsLocalOrPrivateLan
            });
            _lobbyRoster.Sort((a, b) => a.PlayerId.CompareTo(b.PlayerId));
            SyncLocalFactionSlotFromRoster();
        }

        private static bool TryAcceptLateJoin(PeerInfo peer)
        {
            if (peer == null || !IsSessionActive || Transport == null || !Transport.IsHost)
                return false;

            if (!IsInSyncedLevel)
            {
                RejectLateJoin(peer, "房主正在加载，暂不能加入");
                return false;
            }

            string reason = null;
            byte resolvedSlot = 0;
            if (LockstepClock.LoadingLevel || GameBridge.IsGameLoading())
                reason = "房主正在加载，暂不能加入";
            else if (GameBridge.IsLevelEnded())
                reason = "本局已结束";
            else if (_pendingHostSnapshotExport || _awaitingClientSnapshotAck
                || _hostSnapshotReloadPending || _hostWaitingOwnReload || _lateJoinInProgress)
                reason = "房主正在同步，请稍后再试";
            else
            {
                int otherClientCount = 0;
                foreach (var p in GetEffectivePeers())
                {
                    if (p != null && p.PlayerId != 1 && p.PlayerId != peer.PlayerId)
                        otherClientCount++;
                }
                int lateJoinCap = CoopLimits.MaxPlayers;
                int maxClients = Math.Max(1, lateJoinCap - 1); // host + clients
                if (otherClientCount >= maxClients)
                {
                    reason = $"房间已满（最多 {lateJoinCap} 人）";
                }
                else
                {
                    resolvedSlot = ResolveReconnectingFactionSlot(peer);
                    if (resolvedSlot == 0)
                        reason = GameMode == CoopGameMode.MultiFaction
                            ? "当前独立基地对局无可用空闲阵营槽位"
                            : "当前对局无可用空闲位置";
                }
            }

            if (!string.IsNullOrEmpty(reason))
            {
                RejectLateJoin(peer, reason);
                return false;
            }

            peer.FactionSlot = resolvedSlot;
            _lateJoinInProgress = true;
            _lateJoinPeerId = peer.PlayerId;
            _lateJoinWasAlreadyPaused = LockstepClock.PausedBySession;
            _lateJoinForcedPause = !_lateJoinWasAlreadyPaused;

            ModLogger.Info($"[LateJoin] Accepted Transport P{peer.PlayerId} into FactionSlot P{resolvedSlot} (wasAlreadyPaused={_lateJoinWasAlreadyPaused}); pausing for full snapshot resync.");
            LockstepClock.SetSessionPause(true);
            return true;
        }

        private static void RejectLateJoin(PeerInfo peer, string reason)
        {
            if (peer == null) return;
            ModLogger.Warn($"[LateJoin] Rejected P{peer.PlayerId}: {reason}");
            try
            {
                Transport?.SendToPeer(peer.PlayerId, SendChannel.ReliableCommand, PacketType.JoinRejected,
                    w => w.Write(reason));
            }
            catch { }
            int removed = _lobbyRoster.RemoveAll(p => p.PlayerId == peer.PlayerId);
            try { Transport?.DisconnectPeer(peer.PlayerId); } catch { }
            if (removed > 0)
                BroadcastLobbyRoster();
            GameBridge.ShowTopBanner(reason, Color.OrangeRed, 3500);
        }

        /// <summary>
        /// Host exports the current level and broadcasts a fresh snapshot. Reused by
        /// manual/auto resync and by late join; existing clients reload for determinism.
        /// </summary>
        public static void RequestSnapshotBroadcast()
        {
            if (Transport == null || !Transport.IsHost || GameBridge.CurrentLevelState == null)
                return;
            _pendingHostSnapshotExport = true;
        }

        /// <summary>
        /// Manual resync requested from the in-game button / F9.
        /// Host: export and broadcast a fresh snapshot. Client: ask the Host to do it.
        /// </summary>
        public static bool RequestManualResync()
        {
            if (!IsSessionActive || !IsInSyncedLevel || Transport == null)
                return false;

            if (GameBridge.IsLevelEnded())
            {
                GameBridge.ShowTopBanner("本局已结束，无法手动同步", Color.Orange, 1600);
                return false;
            }

            if (IsAnySnapshotSyncActive)
            {
                GameBridge.ShowTopBanner("同步已在进行中...", Color.Gold, 1600);
                return false;
            }

            double now = DXHelper_Environment.Ticks;
            if (now - _lastManualResyncRequestTicks < ManualResyncCooldownMs && now >= _lastManualResyncRequestTicks)
            {
                GameBridge.ShowTopBanner("手动同步冷却中，请稍候", Color.Gold, 1400);
                return false;
            }
            _lastManualResyncRequestTicks = now;

            if (Transport.IsHost)
            {
                _lastAutoResyncTicks = now;
                ResetTieredResyncState();
                ModLogger.WarnImmediate("[CoopSessionManager] Manual resync requested by Host.");
                GameBridge.ShowTopBanner("手动同步：正在导出并广播快照...", Color.Cyan, 3000);
                RequestSnapshotBroadcast();
                return true;
            }

            ModLogger.Info("[CoopSessionManager] Manual resync requested by Client; asking Host.");
            Transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.ManualResyncRequest, _ => { });
            GameBridge.ShowTopBanner("已请求房主手动同步...", Color.Cyan, 2200);
            return true;
        }

        /// <summary>
        /// Called by the game-menu open hook before the vanilla menu is allowed to open.
        /// In co-op, first apply a synchronized pause, then open the menu on a later frame.
        /// </summary>
        public static void RequestOpenGameMenuAfterPause()
        {
            if (!IsSessionActive || !IsInSyncedLevel || Transport == null)
                return;
            if (LockstepClock.PausedBySession)
            {
                _pendingOpenGameMenuAfterPause = false;
                _pendingOpenGameMenuRequestedAtTicks = -1.0;
                _allowDirectGameMenuOpenOnce = true;
                GameBridge.OpenLevelGameMenu();
                return;
            }

            double now = DXHelper_Environment.Ticks;
            if (_pendingOpenGameMenuAfterPause)
            {
                if (now - _pendingOpenGameMenuRequestedAtTicks >= 250.0)
                {
                    _pendingOpenGameMenuAfterPause = false;
                    _pendingOpenGameMenuRequestedAtTicks = -1.0;
                    _allowDirectGameMenuOpenOnce = true;
                    GameBridge.OpenLevelGameMenu();
                }
                return;
            }

            _pendingOpenGameMenuAfterPause = true;
            _pendingOpenGameMenuRequestedAtTicks = now;
            PauseSyncController.RequestPause(true);
        }

        internal static bool ConsumeDirectGameMenuBypass()
        {
            if (!_allowDirectGameMenuOpenOnce) return false;
            _allowDirectGameMenuOpenOnce = false;
            return true;
        }

        internal static void NotifyCoopGameMenuOpened()
        {
            if (!IsSessionActive || !IsInSyncedLevel) return;
            _coopGameMenuModalOpened = true;
            if (!DXVision.GUI.DXModalScreen.IsInModal
                && !LockstepClock.PausedBySession
                && DXGame.Current != null && DXGame.Current.Paused)
            {
                _coopGameMenuModalOpened = false;
                DXGame.Current.Paused = false;
            }
        }

        public static void CancelPendingGameMenuOpen()
        {
            _pendingOpenGameMenuAfterPause = false;
            _pendingOpenGameMenuRequestedAtTicks = -1.0;
        }

        /// <summary>
        /// Snapshots the local player's 1..8 control groups (as deterministic entity IDs) right
        /// before an in-game Auto-resync reload replaces ZXLevelState. Gated on
        /// _hasEnteredSyncedLevelInMatch so initial lobby loads never overwrite a loaded save's
        /// groups or leak groups from an earlier match.
        /// </summary>
        private static void CaptureLocalControlGroupsForMidGameReload()
        {
            if (!_hasEnteredSyncedLevelInMatch || GameBridge.CurrentLevelState == null)
                return;
            if (_pendingResyncSelectionGroups != null)
                return;
            _pendingResyncSelectionGroups = GameBridge.CaptureSelectionGroupEntityIds();
        }

        /// <summary>
        /// Restores the locally captured 1..8 control groups onto the newly loaded ZXLevelState
        /// after OnLevelLoadComplete. Control groups are local-only per Archon player and are not
        /// present in the Host's snapshot for Clients.
        /// </summary>
        private static void RestoreLocalControlGroupsAfterMidGameReload()
        {
            var saved = _pendingResyncSelectionGroups;
            _pendingResyncSelectionGroups = null;
            if (saved != null)
                GameBridge.RestoreSelectionGroupEntityIds(saved);
        }

        /// <summary>
        /// Exports the Host's current level state into a temporary .zxsav + .zxcheck pair
        /// and streams it to all connected peers in 32KB chunks.
        /// </summary>
        public static void BroadcastCurrentLevelSnapshot()
        {
            if (Transport == null || !Transport.IsHost || GameBridge.CurrentLevelState == null)
                return;

            double wasGameSpeed = DXGame.Current.GameSpeed;
            bool wasPausedBefore = LockstepClock.PausedBySession;
            bool wasInputEnabled = DXGame.Current != null && DXGame.Current.InputEnabled;
            bool wasInSyncedLevel = IsInSyncedLevel;
            bool wasInterceptionEnabled = CommandInterceptor.IsInterceptionEnabled;
            bool enteredReloadTransition = false;
            bool reloadLaunchStarted = false;
            try
            {
                Determinism.DeterministicSandboxPatches.FlushPendingAsyncTick(DXGame.Current);
                Determinism.DeterministicSandboxPatches.ResetAsyncTickState();
                CaptureLocalControlGroupsForMidGameReload();
                DXGame.Current.Paused = true;

                string savesDir = GameBridge.GetSavesDirectory();
                string tempBaseName = "coop_host_snapshot";
                string savPath = Path.Combine(savesDir, tempBaseName + ".zxsav");
                string chkPath = Path.Combine(savesDir, tempBaseName + ".zxcheck");

                if (IsMultiFactionActive)
                {
                    if (!FactionOwnershipTracker.IsInitialized)
                    {
                        if (FactionOwnershipTracker.HasPendingCcOwners)
                        {
                            byte[] slots = GetOccupiedFactionSlotsSorted();
                            FactionOwnershipTracker.AssignInitialOwnershipFromLevel(slots.Length, slots);
                        }
                        else
                        {
                            ModLogger.Warn("[CoopSessionManager] Multi-Faction active without initialized or pending generated CCs; reverting non-mod map to Archon Vanilla.");
                            FactionOwnershipTracker.Reset(preservePendingGeneration: false);
                            ApplySyncedMultiFactionSettings(CoopGameMode.Archon, MultiFactionDefeatRule.AllBasesLost);
                            ApplySyncedBalancePreset(CoopBalancePreset.Vanilla);
                            SyncLocalFactionSlotFromRoster();
                            BroadcastLobbyRoster();
                        }
                    }
                    if (IsMultiFactionActive)
                        FactionOwnershipTracker.SaveToLevelScriptVariables();
                }
                else if (FactionOwnershipTracker.IsModCreatedLevel)
                {
                    FactionOwnershipTracker.SaveOriginMetaToLevelScriptVariables();
                }

                string curSaveName = GameBridge.CurrentGameStateName;
                if (!string.IsNullOrWhiteSpace(curSaveName)
                    && !string.Equals(curSaveName, "coop_host_snapshot", StringComparison.OrdinalIgnoreCase))
                {
                    HostOriginalSaveName = curSaveName;
                }

                ModLogger.Info($"[CoopSessionManager] Exporting Host snapshot to {savPath}...");
                GameBridge.WriteSaveFile(savPath);

                byte[] savBytes = File.ReadAllBytes(savPath);
                string chkText = File.Exists(chkPath) ? File.ReadAllText(chkPath) : string.Empty;
                int syncSeed = CurrentSessionSeed;
                long idCounter = LockstepClock.CurrentSyncedEntityIdCounter;

                ResetSyncTrackingState();
                _pendingTurnCommands.Clear();
                _hostTurnBuffer.Clear();
                _hostSymmetricQueue.Clear();
                _localOutgoingQueue.Clear();
                _hostSealedPauseAtTick = -1;

                bool hasRemotePeers = Transport.ConnectedPeers != null && Transport.ConnectedPeers.Count > 1;
                if (!hasRemotePeers)
                {
                    LockstepClock.ApplyDeterministicLevelBaseline(syncSeed, idCounter);
                    EnterSyncedLevel();
                    _awaitingClientSnapshotAck = false;
                    _awaitingClientAckStartTicks = -1.0;
                    _hostSnapshotReloadPending = false;
                    _hostWaitingOwnReload = false;
                    _clientSnapshotAckReceived = false;
                    _clientSnapshotAckPeers.Clear();
                    return;
                }

                // Exit synced-level state during symmetric reload so neither peer runs ticks/inputs early.
                enteredReloadTransition = true;
                IsInSyncedLevel = false;
                CommandInterceptor.IsInterceptionEnabled = false;
                LockstepClock.SetSessionPause(true);
                if (DXGame.Current != null) DXGame.Current.InputEnabled = false;

                _hostSnapshotReloadPending = true;
                _hostWaitingOwnReload = true;
                _clientSnapshotAckReceived = false;
                _clientSnapshotAckPeers.Clear();
                _awaitingClientSnapshotAck = false;
                _awaitingClientAckStartTicks = -1.0;

                if (!IsLocalLoopbackSession)
                {
                    // Distinct machines / disks (Steam P2P or LAN TCP): enqueue snapshot chunks immediately BEFORE
                    // Host starts its own symmetric reload so network streaming and Host reload run in parallel.
                    _pendingBroadcastSavBytes = null;
                    _pendingBroadcastChkText = null;
                    BroadcastSnapshotChunksToClients(savBytes, chkText, syncSeed, idCounter);
                    string modeTag = IsLanSession ? "LAN TCP" : "Steam P2P";
                    ModLogger.InfoImmediate($"[CoopSessionManager] Parallel {modeTag} reload: queued snapshot ({savBytes.Length:N0} bytes) before starting Host reload of {savPath}...");
                }
                else
                {
                    // Local loopback shares the same Saves directory (coop_host_snapshot.zxsav), so Host reloads
                    // first before streaming to avoid same-disk file-lock collisions.
                    _pendingBroadcastSavBytes = savBytes;
                    _pendingBroadcastChkText = chkText;
                    _pendingBroadcastSeed = syncSeed;
                    _pendingBroadcastIdCounter = idCounter;
                    ModLogger.Info($"[CoopSessionManager] Host starting symmetric reload of {savPath} ({savBytes.Length:N0} bytes) before broadcasting...");
                }

                LockstepClock.EnableDeterministicSandbox(syncSeed);
                LockstepClock.RequestPostLoadCalibration(syncSeed, idCounter);
                if (DXGame.Current != null && DXGame.Current.Paused) DXGame.Current.Paused = false;
                GameBridge.PrepareForProgrammaticLoad();
                GameBridge.LoadSaveFileAndEnter(savPath);
                reloadLaunchStarted = true;
                _kickingLoadFade = true;
                _loadFadeKickFrames = 0;
                _loadFadeKickStartTicks = -1.0;

                GameBridge.ShowTopBanner($"Reloading Host Snapshot ({savBytes.Length / 1024} KB)...", Color.Cyan, 2500);
            }
            catch (Exception ex)
            {
                ModLogger.Error("[CoopSessionManager] Failed to broadcast level snapshot", ex);
                _pendingBroadcastSavBytes = null;
                _pendingBroadcastChkText = null;
                _hostSnapshotReloadPending = false;
                _hostWaitingOwnReload = false;
                _awaitingClientSnapshotAck = false;
                _awaitingClientAckStartTicks = -1.0;
                _lateJoinInProgress = false;
                _lateJoinPeerId = 0;
                if (_lateJoinForcedPause)
                {
                    _lateJoinForcedPause = false;
                    LockstepClock.SetSessionPause(false);
                }
                if (enteredReloadTransition && !reloadLaunchStarted && GameBridge.CurrentLevelState != null)
                {
                    IsInSyncedLevel = wasInSyncedLevel;
                    CommandInterceptor.IsInterceptionEnabled = wasInterceptionEnabled;
                    LockstepClock.SetSessionPause(wasPausedBefore);
                    try { if (DXGame.Current != null) DXGame.Current.InputEnabled = wasInputEnabled; } catch { }
                }
            }
            finally
            {
                // Never restore a zero speed: that would look like an engine pause and stall the
                // host heartbeat. Session pauses are handled separately via LockstepClock.PausedBySession.
                try { DXGame.Current.GameSpeed = wasGameSpeed > 0.0 ? wasGameSpeed : 1.0; } catch { }
                try { if (DXGame.Current != null && DXGame.Current.Paused) DXGame.Current.Paused = false; } catch { }
                if (_awaitingClientSnapshotAck || _hostWaitingOwnReload)
                {
                    LockstepClock.SetSessionPause(true);
                }
            }
        }

        private static void ClearActiveSnapshotCache()
        {
            _activeSnapshotSavBytes = null;
            _activeSnapshotTotalChunks = 0;
            _activeSnapshotCheckContent = string.Empty;
            _activeSnapshotSeed = 0;
            _activeSnapshotIdCounter = 0;
            _snapshotTxTotalBytes = 0;
            _hostPeerLastPendingBytes.Clear();
            _hostPeerMinPendingBytes.Clear();
            _hostPeerTxRateBps.Clear();
            _hostPeerLastRateSampleTicks.Clear();
        }

        private static void BroadcastSnapshotChunksToClients(byte[] savBytes, string chkText, int syncSeed, long idCounter)
        {
            if (savBytes == null || Transport == null || !Transport.IsHost) return;
            int totalChunks = (savBytes.Length + ChunkSizeBytes - 1) / ChunkSizeBytes;
            _activeSnapshotSavBytes = savBytes;
            _activeSnapshotTotalChunks = totalChunks;
            _activeSnapshotCheckContent = chkText ?? string.Empty;
            _activeSnapshotSeed = syncSeed;
            _activeSnapshotIdCounter = idCounter;
            _snapshotTxTotalBytes = savBytes.Length;
            _hostPeerLastPendingBytes.Clear();
            _hostPeerMinPendingBytes.Clear();
            _hostPeerTxRateBps.Clear();
            _hostPeerLastRateSampleTicks.Clear();
            _clientSnapshotAckReceived = false;
            _clientSnapshotAckPeers.Clear();
            _awaitingClientSnapshotAck = true;
            double startTicks = DXHelper_Environment.Ticks;
            _awaitingClientAckStartTicks = startTicks;
            ModLogger.InfoImmediate($"[CoopSessionManager] Broadcasting Snapshot ({savBytes.Length:N0} bytes in {totalChunks} chunks, seed={syncSeed}, idCounter={idCounter})...");
            GameBridge.ShowTopBanner("Waiting for Client to finish loading...", Color.Cyan, 4000);
            Transport.Broadcast(SendChannel.ReliableOrdered, PacketType.SnapshotBegin, w =>
            {
                w.Write(savBytes.Length);
                w.Write(totalChunks);
                w.Write(chkText ?? string.Empty);
                w.Write(syncSeed);
                w.Write(idCounter);
            });
            for (int i = 0; i < totalChunks; i++)
            {
                int offset = i * ChunkSizeBytes;
                int len = Math.Min(ChunkSizeBytes, savBytes.Length - offset);
                int chunkIndex = i;
                Transport.Broadcast(SendChannel.ReliableOrdered, PacketType.SnapshotChunk, w =>
                {
                    w.Write(chunkIndex);
                    w.Write(len);
                    w.Write(savBytes, offset, len);
                });
            }

            double postEnqueueTicks = DXHelper_Environment.Ticks;
            if (Transport is ITransportDiagnostics diag)
            {
                foreach (var p in GetEffectivePeers())
                {
                    if (p.PlayerId == 1) continue;
                    if (diag.TryGetPeerOutboundBulkPendingBytes(p.PlayerId, out long initPending))
                    {
                        long clampedInit = Math.Max(0L, initPending);
                        _hostPeerLastPendingBytes[p.PlayerId] = clampedInit;
                        _hostPeerMinPendingBytes[p.PlayerId] = clampedInit;
                        _hostPeerLastRateSampleTicks[p.PlayerId] = postEnqueueTicks;
                    }
                }
            }
        }

        private static void UpdateHostSnapshotBarrierProgress(double now)
        {
            if (Transport == null || !Transport.IsHost || !_awaitingClientSnapshotAck) return;
            var diag = Transport as ITransportDiagnostics;
            if (diag == null) return;

            foreach (var p in GetEffectivePeers())
            {
                byte pid = p.PlayerId;
                if (pid == 1) continue;
                if (!diag.TryGetPeerOutboundBulkPendingBytes(pid, out long rawPending))
                    continue;

                long pending = Math.Max(0L, rawPending);
                if (!_hostPeerLastPendingBytes.TryGetValue(pid, out long prevPending))
                {
                    _hostPeerLastPendingBytes[pid] = pending;
                    _hostPeerMinPendingBytes[pid] = pending;
                    _hostPeerLastRateSampleTicks[pid] = now;
                    continue;
                }

                // Renew the post-transfer ack timeout ONLY when outbound snapshot bytes reach a strictly lower
                // watermark (> 0 -> lower). Once a peer's snapshot queue hits 0, subsequent 0 -> X -> 0 fluctuations
                // (e.g. background probes or small control frames) can never reset the barrier timeout forever.
                if (!_hostPeerMinPendingBytes.TryGetValue(pid, out long minPending))
                    minPending = prevPending;
                if (!_clientSnapshotAckPeers.Contains(pid) && minPending > 0 && pending < minPending)
                {
                    _hostPeerMinPendingBytes[pid] = pending;
                    _awaitingClientAckStartTicks = now;
                }

                double lastSampleTicks = _hostPeerLastRateSampleTicks.TryGetValue(pid, out double st) ? st : now;
                double dtMs = now - lastSampleTicks;
                if (dtMs >= 200.0)
                {
                    long drained = Math.Max(0L, prevPending - pending);
                    double instBps = drained * 1000.0 / dtMs;
                    double prevRate = _hostPeerTxRateBps.TryGetValue(pid, out double r) ? r : 0.0;
                    _hostPeerTxRateBps[pid] = prevRate <= 1.0 ? instBps : (prevRate * 0.65 + instBps * 0.35);
                    _hostPeerLastPendingBytes[pid] = pending;
                    _hostPeerLastRateSampleTicks[pid] = now;
                }
                else if (pending > prevPending)
                {
                    // Retransmit or SnapshotChunkRequest added bytes; re-anchor sample baseline cleanly.
                    _hostPeerLastPendingBytes[pid] = pending;
                    _hostPeerLastRateSampleTicks[pid] = now;
                }
            }
        }

        private static string FormatTransferRate(double bytesPerSec)
        {
            if (bytesPerSec <= 512.0) return "-- KB/s";
            double kbps = bytesPerSec / 1024.0;
            if (kbps >= 1024.0)
                return $"{kbps / 1024.0:F2} MB/s";
            return $"{kbps:F0} KB/s";
        }

        private static string FormatShortEta(long remainingBytes, double bytesPerSec)
        {
            if (remainingBytes <= 0 || bytesPerSec <= 1024.0) return string.Empty;
            int sec = (int)Math.Ceiling(remainingBytes / bytesPerSec);
            if (sec <= 0) return string.Empty;
            if (sec >= 60)
                return $"预计 ~{sec / 60}分{sec % 60:D2}秒";
            return $"预计 ~{sec}秒";
        }

        public static bool TryGetSnapshotProgressUiState(out SnapshotProgressUiState state)
        {
            state = default;
            if (!IsSessionActive || Transport == null) return false;

            double now = DXHelper_Environment.Ticks;
            if (Transport.IsHost)
            {
                if (!_awaitingClientSnapshotAck || IsInSyncedLevel)
                    return false;

                UpdateHostSnapshotBarrierProgress(now);
                int totalBytes = _snapshotTxTotalBytes > 0
                    ? _snapshotTxTotalBytes
                    : (_activeSnapshotSavBytes != null ? _activeSnapshotSavBytes.Length : 0);
                double totalMb = totalBytes / (1024.0 * 1024.0);
                var diag = Transport as ITransportDiagnostics;

                int remoteCount = 0;
                double sumProgress = 0.0;
                bool anySending = false;
                var peerParts = new List<string>(2);

                foreach (var p in GetEffectivePeers())
                {
                    if (p.PlayerId == 1) continue;
                    remoteCount++;
                    byte slot = p.EffectiveFactionSlot;
                    string shortName = p.PlayerName ?? $"P{slot}";
                    int hashIdx = shortName.IndexOf('#');
                    if (hashIdx > 0) shortName = shortName.Substring(0, hashIdx);
                    if (shortName.Length > 10) shortName = shortName.Substring(0, 10);

                    if (_clientSnapshotAckPeers.Contains(p.PlayerId))
                    {
                        sumProgress += 1.0;
                        peerParts.Add($"P{slot} {shortName}: 已就绪 ✓");
                        continue;
                    }

                    long pending = 0;
                    string bulkRouteTag = string.Empty;
                    if (diag != null)
                    {
                        if (diag.TryGetPeerOutboundBulkPendingBytes(p.PlayerId, out long rawP))
                            pending = Math.Max(0L, rawP);
                        if (diag.TryGetPeerDiagnostics(p.PlayerId, out var pDiag)
                            && !string.IsNullOrEmpty(pDiag.BulkPathSummary)
                            && !string.Equals(pDiag.BulkPathSummary, pDiag.PathSummary, StringComparison.Ordinal))
                        {
                            bulkRouteTag = $" [{pDiag.BulkPathSummary}]";
                        }
                    }

                    if (totalBytes > 0 && pending > 0)
                    {
                        anySending = true;
                        long sent = Math.Max(0L, totalBytes - Math.Min((long)totalBytes, pending));
                        double frac = Math.Max(0.0, Math.Min(0.99, (double)sent / totalBytes));
                        sumProgress += frac;
                        double rate = _hostPeerTxRateBps.TryGetValue(p.PlayerId, out double bps) ? bps : 0.0;
                        peerParts.Add($"P{slot} {shortName}{bulkRouteTag}: 发送 {(int)(frac * 100.0)}% ({FormatTransferRate(rate)})");
                    }
                    else
                    {
                        sumProgress += 0.96;
                        peerParts.Add($"P{slot} {shortName}: 传输完毕，客机载入中...");
                    }
                }

                if (remoteCount <= 0) return false;
                state.Active = true;
                state.Progress01 = (float)Math.Max(0.0, Math.Min(1.0, sumProgress / remoteCount));
                state.Title = anySending
                    ? $"正在向队友传输同步快照 ({totalMb:F1} MB · {(int)(state.Progress01 * 100f)}%)"
                    : $"快照传输完成 ({totalMb:F1} MB)，等待队友载入关卡...";
                state.Detail = string.Join("   |   ", peerParts);
                return true;
            }
            else
            {
                if (IsInSyncedLevel) return false;

                if (_expectedChunks > 0 || _incomingChunks.Count > 0)
                {
                    if (_clientRxLastSampleTicks < 0.0)
                    {
                        _clientRxLastSampleTicks = now;
                        _clientRxLastSampleBytes = _clientReceivedSnapshotBytes;
                    }
                    else
                    {
                        double dtMs = now - _clientRxLastSampleTicks;
                        if (dtMs >= 200.0)
                        {
                            int deltaBytes = Math.Max(0, _clientReceivedSnapshotBytes - _clientRxLastSampleBytes);
                            double instBps = deltaBytes * 1000.0 / dtMs;
                            _clientSmoothedRxBps = _clientSmoothedRxBps <= 1.0
                                ? instBps
                                : (_clientSmoothedRxBps * 0.65 + instBps * 0.35);
                            _clientRxLastSampleBytes = _clientReceivedSnapshotBytes;
                            _clientRxLastSampleTicks = now;
                        }
                    }

                    double rxMb = _clientReceivedSnapshotBytes / (1024.0 * 1024.0);
                    if (_expectedSaveBytes > 0 && _expectedChunks > 0)
                    {
                        int totalBytes = _expectedSaveBytes;
                        float frac = (float)Math.Max(0.0, Math.Min(0.99, (double)_clientReceivedSnapshotBytes / totalBytes));
                        double totMb = totalBytes / (1024.0 * 1024.0);
                        string chunkPart = $"{_incomingChunks.Count}/{_expectedChunks} 块";
                        string eta = totalBytes > _clientReceivedSnapshotBytes
                            ? FormatShortEta(totalBytes - _clientReceivedSnapshotBytes, _clientSmoothedRxBps)
                            : string.Empty;

                        state.Active = true;
                        state.Progress01 = frac;
                        state.Title = $"正在接收关卡同步快照: {(int)(frac * 100f)}% ({rxMb:F1} / {totMb:F1} MB)";
                        state.Detail = string.IsNullOrEmpty(eta)
                            ? $"分片: {chunkPart}   ·   速率: {FormatTransferRate(_clientSmoothedRxBps)}"
                            : $"分片: {chunkPart}   ·   速率: {FormatTransferRate(_clientSmoothedRxBps)}   ·   {eta}";
                        return true;
                    }
                    else
                    {
                        int maxChunkIdx = 0;
                        foreach (var k in _incomingChunks.Keys)
                        {
                            if (k > maxChunkIdx) maxChunkIdx = k;
                        }
                        int minTotalChunks = Math.Max(_incomingChunks.Count + 4, maxChunkIdx + 2);
                        float estFrac = (float)Math.Max(0.05, Math.Min(0.85, (double)_incomingChunks.Count / minTotalChunks));
                        state.Active = true;
                        state.Progress01 = estFrac;
                        state.Title = $"正在接收关卡同步快照 (已收 {rxMb:F1} MB，等待包头信息...)";
                        state.Detail = $"分片: 已预收 {_incomingChunks.Count} 块   ·   速率: {FormatTransferRate(_clientSmoothedRxBps)}";
                        return true;
                    }
                }

                if (_pendingClientSnapshotLoadPath != null || _awaitingSnapshotLoad)
                {
                    state.Active = true;
                    state.Progress01 = 1f;
                    state.Title = "快照接收完毕 (100%)，正在载入关卡...";
                    state.Detail = "正在反序列化存档与初始化场景，请稍候...";
                    return true;
                }

                if (_clientWaitingSessionStartAfterAck)
                {
                    state.Active = true;
                    state.Progress01 = 1f;
                    state.Title = "本地关卡载入完成 (100%)";
                    state.Detail = "正在等待房主与其他队友完成同步屏障...";
                    return true;
                }

                return false;
            }
        }

        private static void HandleHostSnapshotAckTimeout()
        {
            ModLogger.Warn($"[CoopSessionManager] Timed out ({SnapshotAckPostTransferTimeoutMs / 1000.0:F0}s without transfer/ack progress) waiting for Client SnapshotLoadedAck; disconnecting timed-out peer(s) and completing barrier.");

            var unackedPeers = new List<PeerInfo>();
            foreach (var p in GetEffectivePeers())
            {
                if (p == null || p.PlayerId == 1) continue;
                if (!_clientSnapshotAckPeers.Contains(p.PlayerId))
                    unackedPeers.Add(p);
            }

            bool timedOutLateJoin = _lateJoinInProgress && _lateJoinPeerId != 0 && !_clientSnapshotAckPeers.Contains(_lateJoinPeerId);
            bool preservePauseOnResume = timedOutLateJoin && _lateJoinWasAlreadyPaused;
            if (timedOutLateJoin)
            {
                _lateJoinInProgress = false;
                _lateJoinPeerId = 0;
                _lateJoinForcedPause = false;
                _lateJoinWasAlreadyPaused = false;
            }

            bool anyReserved = false;
            bool inActiveMatch = _hasEnteredSyncedLevelInMatch && GameBridge.CurrentLevelState != null && !GameBridge.IsLevelEnded();
            for (int i = 0; i < unackedPeers.Count; i++)
            {
                var peer = unackedPeers[i];
                byte playerId = peer.PlayerId;
                byte slot = peer.EffectiveFactionSlot;
                string name = !string.IsNullOrEmpty(peer.PlayerName) ? peer.PlayerName : $"Player {slot}";
                ulong steamId = peer.SteamId64;

                try
                {
                    Transport?.SendToPeer(playerId, SendChannel.ReliableCommand, PacketType.JoinRejected,
                        w => w.Write("快照同步等待超时，已自动断开，请重新加入"));
                }
                catch { }

                AllyStates.Remove(slot);
                _peerSmoothedRttMs.Remove(playerId);
                _peerRttSampleTicks.Remove(playerId);
                _syncedRoomPeerLinks.Remove(playerId);
                _peerLastSimTick.Remove(playerId);
                _peerLastSimTickWallMs.Remove(playerId);
                _peerSmoothedMsptMs.Remove(playerId);
                _peerSmoothedFrameMs.Remove(playerId);
                _peerDesyncStates.Remove(playerId);
                _peerLastManualResyncRequestTicks.Remove(playerId);
                _peerLastPosSyncSentTicks.Remove(playerId);
                _peerLastFullPosAlignSentTicks.Remove(playerId);
                _lobbyRoster.RemoveAll(p => p.PlayerId == playerId);

                if (inActiveMatch)
                {
                    DisconnectedMatchPeers.RemoveAll(r =>
                        (steamId != 0UL && r.SteamId64 == steamId)
                        || r.FactionSlot == slot);
                    DisconnectedMatchPeers.Add(new DisconnectedPeerReservation
                    {
                        SteamId64 = steamId,
                        PlayerName = name,
                        FactionSlot = slot,
                        DisconnectedAtTicks = DXHelper_Environment.Ticks
                    });
                    anyReserved = true;
                }

                try { Transport?.DisconnectPeer(playerId); } catch { }
                ModLogger.Warn($"[CoopSessionManager] Disconnected timed-out Client({playerId}/P{slot}, {name}) after {SnapshotAckPostTransferTimeoutMs / 1000.0:F0}s SnapshotLoadedAck timeout.");
            }

            if (anyReserved && UnwrapTransport() is SteamP2PTransport steamTrans)
                steamTrans.SetLobbyJoinable(true);

            if (unackedPeers.Count > 0)
            {
                UpdateAdaptiveInputDelay();
                if (inActiveMatch)
                    EnsureDisconnectAlertUpdated(broadcastToClients: true);
                BroadcastLobbyRoster();
                LobbyStateChanged?.Invoke();
                GameBridge.ShowTopBanner("部分玩家同步快照超时已断开，战局继续（可重新加入）", Color.Orange, 4500);
            }

            _clientSnapshotAckReceived = true;
            TryCompleteHostSyncBarrier(preservePauseOnResume);

            // Safety net: ensure barrier clears and already-acked peers receive SessionStart even if anything prevented TryCompleteHostSyncBarrier().
            if (_hostSnapshotReloadPending || _awaitingClientSnapshotAck)
            {
                _hostSnapshotReloadPending = false;
                _awaitingClientSnapshotAck = false;
                _awaitingClientAckStartTicks = -1.0;
                _clientSnapshotAckReceived = false;
                _clientSnapshotAckPeers.Clear();
                ClearActiveSnapshotCache();
                ResetSyncTrackingState();
                EnterSyncedLevel(preservePauseOnResume);
                BroadcastSessionStartPacket(preservePauseOnResume);
            }
        }

        private static void PrepareHostSessionStartConfig()
        {
            _useCompactWireProtocol = true;
            SyncedAdaptivePhysicsIterations = TestHarnessConfig.AdaptivePhysicsIterations;
            SyncedZombieDormancy = !TestHarnessConfig.DisableZombieDormancy;
            SyncedBehaviourLod = !TestHarnessConfig.DisableBehaviourLod;
            SyncedPhys1Bypass = !TestHarnessConfig.DisablePhys1Bypass;
            SyncedOptWaveMetering = TestHarnessConfig.OptWaveMetering;
            SyncedOptRoamerStagger = TestHarnessConfig.OptRoamerStagger;
            SyncedOptFarKinematic = TestHarnessConfig.OptFarKinematic;
            SyncedWaveActiveCap = Math.Max(4000, Math.Min(100000, TestHarnessConfig.WaveActiveCap));
            SyncedFarKinematicMinActive = Math.Max(0, Math.Min(100000, TestHarnessConfig.FarKinematicMinActive));
            SyncedPhysicsPosQuantScale = Math.Max(0, Math.Min(32768, TestHarnessConfig.PhysicsQuantScale));
            SyncedPhysicsVelQuantScale = Math.Max(0, Math.Min(32768, TestHarnessConfig.PhysicsVelQuantScale));
        }

        private static void BroadcastSessionStartPacket(bool startPaused, byte onlyPeerId = 0)
        {
            if (Transport == null || !Transport.IsHost) return;
            PrepareHostSessionStartConfig();
            int startTick = _hasSentSessionStartInLevel && onlyPeerId != 0
                ? _lastSentSessionStartTick
                : (DXGame.Current?.IAIterationInt ?? 0);
            long idCounter = _hasSentSessionStartInLevel && onlyPeerId != 0
                ? _lastSentSessionStartIdCounter
                : LockstepClock.CurrentSyncedEntityIdCounter;
            byte protoFlags = (byte)(SessionStartProtoFlag_CompactBinary
                | (SyncedAdaptivePhysicsIterations ? SessionStartProtoFlag_AdaptivePhysIter : 0)
                | (startPaused ? SessionStartProtoFlag_StartPaused : 0)
                | (SyncedZombieDormancy ? SessionStartProtoFlag_ZombieDormancy : 0)
                | (SyncedBehaviourLod ? SessionStartProtoFlag_BehaviourLod : 0)
                | (SyncedPhys1Bypass ? SessionStartProtoFlag_Phys1Bypass : 0)
                | (!ResumeCountdownEnabled ? SessionStartProtoFlag_DisableResumeCountdown : 0));
            byte swarmOptFlags = (byte)(
                (SyncedOptWaveMetering ? 1 : 0)
                | (SyncedOptFarKinematic ? 2 : 0)
                | (SyncedOptRoamerStagger ? 4 : 0));
            ushort waveCapDiv10 = (ushort)Math.Max(400, Math.Min(65535, SyncedWaveActiveCap / 10));
            ushort farKinMinDiv10 = (ushort)Math.Max(0, Math.Min(65535, SyncedFarKinematicMinActive / 10));

            if (onlyPeerId == 0)
            {
                _hasSentSessionStartInLevel = true;
                _lastSentSessionStartTick = startTick;
                _lastSentSessionStartSeed = CurrentSessionSeed;
                _lastSentSessionStartIdCounter = idCounter;
                _lastSentSessionStartDelay = (byte)InputDelayTicks;
                _lastSentSessionStartProtoFlags = protoFlags;
                _lastSentSessionStartPosQuant = (ushort)SyncedPhysicsPosQuantScale;
                _lastSentSessionStartVelQuant = (ushort)SyncedPhysicsVelQuantScale;
                _lastSentSessionStartPreset = BalancePreset;
                _lastSentSessionStartSwarmOptFlags = swarmOptFlags;
                _lastSentSessionStartWaveCapDiv10 = waveCapDiv10;
                _lastSentSessionStartFarKinMinDiv10 = farKinMinDiv10;
                Transport.Broadcast(SendChannel.ReliableCommand, PacketType.SessionStart, w =>
                {
                    w.Write(startTick);
                    w.Write(CurrentSessionSeed);
                    w.Write(idCounter);
                    w.Write((byte)InputDelayTicks);
                    w.Write(protoFlags);
                    w.Write((ushort)SyncedPhysicsPosQuantScale);
                    w.Write((ushort)SyncedPhysicsVelQuantScale);
                    w.Write((byte)BalancePreset);
                    w.Write((byte)TABCoopMod.Testing.TestHarnessConfig.ParallelWorkers);
                    w.Write(swarmOptFlags);
                    w.Write(waveCapDiv10);
                    w.Write(farKinMinDiv10);
                });
            }
            else
            {
                Transport.SendToPeer(onlyPeerId, SendChannel.ReliableCommand, PacketType.SessionStart, w =>
                {
                    w.Write(_lastSentSessionStartTick);
                    w.Write(_lastSentSessionStartSeed);
                    w.Write(_lastSentSessionStartIdCounter);
                    w.Write(_lastSentSessionStartDelay);
                    w.Write(_lastSentSessionStartProtoFlags);
                    w.Write(_lastSentSessionStartPosQuant);
                    w.Write(_lastSentSessionStartVelQuant);
                    w.Write((byte)_lastSentSessionStartPreset);
                    w.Write((byte)TABCoopMod.Testing.TestHarnessConfig.ParallelWorkers);
                    w.Write(_lastSentSessionStartSwarmOptFlags);
                    w.Write(_lastSentSessionStartWaveCapDiv10);
                    w.Write(_lastSentSessionStartFarKinMinDiv10);
                });
            }
        }

        private static bool AreAllConnectedClientsSnapshotAcked()
        {
            if (Transport == null || !Transport.IsHost) return false;
            foreach (var p in GetEffectivePeers())
            {
                if (p.PlayerId == 1) continue;
                if (!_clientSnapshotAckPeers.Contains(p.PlayerId))
                    return false;
            }
            return true;
        }

        private static void TryCompleteHostSyncBarrier(bool? forcedStartPaused = null)
        {
            if (Transport == null || !Transport.IsHost) return;
            if (_hostWaitingOwnReload || !_clientSnapshotAckReceived || !AreAllConnectedClientsSnapshotAcked()) return;

            _hostSnapshotReloadPending = false;
            _awaitingClientSnapshotAck = false;
            _awaitingClientAckStartTicks = -1.0;
            _clientSnapshotAckReceived = false;
            _clientSnapshotAckPeers.Clear();
            ClearActiveSnapshotCache();

            ResetSyncTrackingState();

            bool lateJoinCompleted = _lateJoinInProgress;
            byte lateJoinPeerId = _lateJoinPeerId;
            bool startPaused = forcedStartPaused ?? (lateJoinCompleted && _lateJoinWasAlreadyPaused);
            _lateJoinInProgress = false;
            _lateJoinPeerId = 0;
            _lateJoinForcedPause = false;
            _lateJoinWasAlreadyPaused = false;

            EnterSyncedLevel(startPaused);

            if (lateJoinCompleted)
            {
                EnsureDisconnectAlertUpdated(broadcastToClients: true);
                byte joinedSlot = GetFactionSlotForTransportId(lateJoinPeerId);
                ModLogger.Info($"[LateJoin] P{joinedSlot} (Transport P{lateJoinPeerId}) completed snapshot load; paused={startPaused}.");
                GameBridge.ShowTopBanner($"P{joinedSlot} 已重连回到战局" + (startPaused ? "（保持暂停中）" : ""), Color.SpringGreen, 3000);
            }

            BroadcastSessionStartPacket(startPaused);
            int startTick = DXGame.Current?.IAIterationInt ?? 0;
            long idCounter = LockstepClock.CurrentSyncedEntityIdCounter;
            ModLogger.InfoImmediate($"[CoopSessionManager] Host+Client barrier satisfied; entered synced level and sent SessionStart at tick={startTick}, seed={CurrentSessionSeed}, inputDelay={InputDelayTicks}, physQuant={SyncedPhysicsPosQuantScale}/{SyncedPhysicsVelQuantScale}, preset={BalancePreset}, swarmOpt=(M5A={SyncedOptWaveMetering}@{SyncedWaveActiveCap},M5B={SyncedOptRoamerStagger},M6={SyncedOptFarKinematic}>={SyncedFarKinematicMinActive})!");
        }

        private static void ApplySessionStart(
            int startTick,
            int seed,
            long idCounter,
            byte hostDelay,
            byte protoFlags,
            ushort posQuant,
            ushort velQuant,
            CoopBalancePreset balancePreset = CoopBalancePreset.Balanced,
            byte parallelWorkers = 0,
            byte swarmOptFlags = 7,
            ushort waveCapDiv10 = 2500,
            ushort farKinMinDiv10 = 1000)
        {
            ResetSyncTrackingState();
            BalancePreset = balancePreset;
            if (parallelWorkers >= 1)
                TABCoopMod.Testing.TestHarnessConfig.SetParallelWorkersFromNetwork(parallelWorkers);
            _useCompactWireProtocol = (protoFlags & SessionStartProtoFlag_CompactBinary) != 0;
            SyncedAdaptivePhysicsIterations = (protoFlags & SessionStartProtoFlag_AdaptivePhysIter) != 0;
            SyncedZombieDormancy = (protoFlags & SessionStartProtoFlag_ZombieDormancy) != 0;
            SyncedBehaviourLod = (protoFlags & SessionStartProtoFlag_BehaviourLod) != 0;
            SyncedPhys1Bypass = (protoFlags & SessionStartProtoFlag_Phys1Bypass) != 0;
            SyncedOptWaveMetering = (swarmOptFlags & 1) != 0;
            SyncedOptFarKinematic = (swarmOptFlags & 2) != 0;
            SyncedOptRoamerStagger = (swarmOptFlags & 4) != 0;
            SyncedWaveActiveCap = Math.Max(4000, Math.Min(100000, (int)waveCapDiv10 * 10));
            SyncedFarKinematicMinActive = Math.Max(0, Math.Min(100000, (int)farKinMinDiv10 * 10));
            ApplySyncedResumeCountdownEnabled(
                (protoFlags & SessionStartProtoFlag_DisableResumeCountdown) == 0,
                showBanner: false,
                initiatorSlot: 1);
            SyncedPhysicsPosQuantScale = posQuant;
            SyncedPhysicsVelQuantScale = velQuant;
            bool startPaused = (protoFlags & SessionStartProtoFlag_StartPaused) != 0;
            InputDelayTicks = Math.Max(MinInputDelayTicks, Math.Min(MaxInputDelayTicks, (int)hostDelay));
            EnterSyncedLevel(startPaused);
            ModLogger.InfoImmediate($"[CoopSessionManager] Received SessionStart from Host (tick={startTick}, localTick={DXGame.Current?.IAIterationInt ?? 0}, seed={seed}, idCounter={idCounter}, inputDelay={InputDelayTicks}, compact={_useCompactWireProtocol}, physQuant={SyncedPhysicsPosQuantScale}/{SyncedPhysicsVelQuantScale}, swarmOpt=(M5A={SyncedOptWaveMetering}@{SyncedWaveActiveCap},M5B={SyncedOptRoamerStagger},M6={SyncedOptFarKinematic}>={SyncedFarKinematicMinActive}), mode={EffectiveResyncMode}). Unpausing in lockstep!");
        }

        private static void OnLocalCommandCaptured(NetCommand cmd)
        {
            if (IsGameplayInputLocked)
            {
                ModLogger.Warn($"[CoopSessionManager] Dropped local command {cmd?.Type} during sync barrier.");
                return;
            }

            if (!IsSessionActive || !IsInSyncedLevel)
            {
                // Single-player deterministic test mode: execute immediately
                CommandExecutor.Execute(cmd);
                return;
            }

            if (cmd != null && cmd.SenderPlayerId == 0)
                cmd.SenderPlayerId = LocalTransportPlayerId;

            if (cmd != null && cmd.TraceId == 0)
            {
                cmd.TraceId = ++_nextTraceSeq;
                if (cmd.TraceId == 0) cmd.TraceId = ++_nextTraceSeq;
                lock (_localCmdSentTs)
                {
                    if (_localCmdSentTs.Count > 512) _localCmdSentTs.Clear();
                    _localCmdSentTs[cmd.TraceId] = Stopwatch.GetTimestamp();
                }
            }

            if (Transport.IsHost)
            {
                lock (_hostTurnBuffer)
                {
                    if (!TryMergeIntoTailCommand(_hostTurnBuffer, cmd))
                        _hostTurnBuffer.Add(cmd);
                }
            }
            else
            {
                lock (_localOutgoingQueue)
                {
                    if (!TryMergeIntoTailCommand(_localOutgoingQueue, cmd))
                        _localOutgoingQueue.Add(cmd);
                }
                if (Transport != null && Transport.IsActive)
                    FlushOutgoingClientCommands();
            }
        }

        internal static void DispatchHostPhysicsIterationsSync(byte targetIterations)
        {
            if (!IsSessionActive || !IsInSyncedLevel || Transport == null || !Transport.IsHost || IsGameplayInputLocked)
                return;
            OnLocalCommandCaptured(new NetCommand
            {
                Type = NetCommandType.SyncPhysicsIterations,
                PlayerId = 1,
                MayorOptionIndex = targetIterations
            });
        }

        internal static void DispatchHostCommandCenterStateSync(ulong ccId, byte actionKind)
        {
            if (ccId == 0UL || actionKind == 0)
                return;
            if (!IsSessionActive || !IsInSyncedLevel || Transport == null || !Transport.IsHost || IsGameplayInputLocked)
                return;
            if (LockstepClock.LoadingLevel || GameBridge.IsLoadingSaveLevel())
                return;
            OnLocalCommandCaptured(new NetCommand
            {
                Type = NetCommandType.SyncCommandCenterState,
                PlayerId = 1,
                TargetEntityId = ccId,
                MayorOptionIndex = actionKind
            });
        }

        private static bool TryMergeIntoTailCommand(List<NetCommand> list, NetCommand incoming)
        {
            if (list == null || list.Count == 0 || incoming == null) return false;
            if (incoming.Type != NetCommandType.ExecuteCommand) return false;
            if (incoming.ExecutorEntityIds == null || incoming.ExecutorEntityIds.Length == 0) return false;

            var prev = list[list.Count - 1];
            if (prev == null || prev.Type != NetCommandType.ExecuteCommand) return false;
            if (prev.PlayerId != incoming.PlayerId
                || prev.EffectiveSenderPlayerId != incoming.EffectiveSenderPlayerId
                || prev.CommandId != incoming.CommandId
                || prev.IsShiftQueued != incoming.IsShiftQueued
                || prev.TargetEntityId != incoming.TargetEntityId
                || prev.TargetPosition != incoming.TargetPosition
                || prev.TargetSize != incoming.TargetSize
                || prev.TargetOrigin != incoming.TargetOrigin
                || prev.ExecutorEntityIds == null
                || prev.ExecutorEntityIds.Length == 0)
            {
                return false;
            }

            var merged = new List<ulong>(prev.ExecutorEntityIds.Length + incoming.ExecutorEntityIds.Length);
            merged.AddRange(prev.ExecutorEntityIds);
            for (int i = 0; i < incoming.ExecutorEntityIds.Length; i++)
            {
                ulong id = incoming.ExecutorEntityIds[i];
                if (!merged.Contains(id))
                    merged.Add(id);
            }
            prev.ExecutorEntityIds = merged.ToArray();
            return true;
        }

        /// <summary>
        /// Call once both peers are inside the same synced level. Installs the turn-input gate and
        /// lets the simulation run the first InputDelayTicks immediately while broadcasts catch up.
        /// </summary>
        public static void EnterSyncedLevel(bool startPaused = false)
        {
            if (!IsSessionActive) return;

            _clientWaitingSessionStartAfterAck = false;
            _hasSentSessionStartInLevel = false;
            _lastSnapshotAckSentTicks = -100000.0;
            UI.SnapshotProgressOverlay.Reset();
            UI.CoopLobbyWindow.ClearStaleWindowOnLevelEnter();
            SyncLocalFactionSlotFromRoster();

            _pendingTurnCommands.Clear();
            _hostSymmetricQueue.Clear();
            PauseSyncController.CancelCountdown();
            CommandInterceptor.ClearPendingLocalBuilds();
            _hostLastBroadcastSimTick = -1;
            _hostLastBroadcastTargetTick = -1;
            _gateWaitStartTicks = -1.0;
            _desyncDumped = false;
            _firstChecksumPosDumped = false;
            _networkGate = new TurnInputTickGate();
            LockstepClock.TickGate = _networkGate;

            if (Transport != null && Transport.IsHost)
                PrepareHostSessionStartConfig();
            if (SyncedPhysicsPosQuantScale > 0)
                LockstepClock.QuantizeAllDynamicBodiesBaseline(SyncedPhysicsPosQuantScale);

            int cur = DXGame.Current?.IAIterationInt ?? 0;
            int initialDelay = Math.Max(MinInputDelayTicks, Math.Min(MaxInputDelayTicks, InputDelayTicks));
            int initialReady = startPaused ? cur : (cur + initialDelay);
            _networkGate.MarkReady(initialReady);
            _hostLastBroadcastSimTick = cur;
            _hostLastBroadcastTargetTick = initialReady;
            _hostSealedPauseAtTick = -1;
            bool isFirstEntry = !_hasEnteredSyncedLevelInMatch;
            _hasEnteredSyncedLevelInMatch = true;
            IsInSyncedLevel = true;
            CommandInterceptor.IsInterceptionEnabled = true;
            if (!IsMultiFactionActive && EnableArchonStickyOwnerSync)
                SeedArchonTrackedPlayerUnitsAfterLoad();
            RoomPhase = LobbyRoomPhase.InGame;
            HostActionHint = string.Empty;
            if (Transport.IsHost)
            {
                SyncedAdaptivePhysicsIterations = TestHarnessConfig.AdaptivePhysicsIterations;
                SyncedZombieDormancy = !TestHarnessConfig.DisableZombieDormancy;
                SyncedBehaviourLod = !TestHarnessConfig.DisableBehaviourLod;
                SyncedPhys1Bypass = !TestHarnessConfig.DisablePhys1Bypass;
                SyncedPhysicsPosQuantScale = Math.Max(0, Math.Min(32768, TestHarnessConfig.PhysicsQuantScale));
                SyncedPhysicsVelQuantScale = Math.Max(0, Math.Min(32768, TestHarnessConfig.PhysicsVelQuantScale));
                BroadcastLobbyRoster();
            }
            LobbyStateChanged?.Invoke();

            // The save loader leaves DXGame.Paused/GameSpeed at 0; clear it so engine animations and
            // the fixed-step clock start running. Session pauses are tracked separately.
            LockstepClock.SetSessionPause(startPaused);
            LockstepClock.ResetHostTickPacing();
            AdaptivePhysicsStepPatch.Reset();
            if (DXGame.Current != null)
            {
                DXGame.Current.Paused = startPaused;
                if (DXGame.Current.GameSpeed <= 0.0) DXGame.Current.GameSpeed = 1.0;
                if (!DXGame.Current.InputEnabled)
                {
                    DXGame.Current.InputEnabled = true;
                    ModLogger.Info("[CoopSessionManager] Restored DXGame.InputEnabled=true on synced level entry.");
                }
            }
            if (GameBridge.CurrentGameSystem is DXSystem activeSys && !activeSys.Enabled)
            {
                activeSys.Enabled = true;
                ModLogger.Info("[CoopSessionManager] Re-enabled CurrentGameSystem on synced level entry.");
            }
            GameBridge.ClearWaitCursor();
            GameBridge.ClearLoadingFadeOverlay();

            if (IsMultiFactionActive)
            {
                FactionOwnershipTracker.InstallControlFilterIfNeeded();
                if (isFirstEntry)
                {
                    FactionOwnershipTracker.CenterLocalCameraOnOwnBase(selectCc: true);
                }
                else
                {
                    var myCc = FactionOwnershipTracker.GetPrimaryCommandCenterForPlayer(CommandInterceptor.LocalPlayerId);
                    if (myCc != null)
                        GameBridge.SetLevelSysCurrentCommandCenter(myCc);
                }
                if (FactionContextManager.IsInitialized)
                {
                    FactionContextManager.SyncRestingOwnerIfIdle();
                    FactionContextManager.RecalculateAllFactions();
                }
                Commands.CommandExecutor.RequestCommandPanelRefresh();
            }

            // Anchor resync cooldown AFTER level load/reload finishes so initial late-save load or
            // mid-game export/transfer/InitLevel time never eats up the cooldown window.
            _lastAutoResyncTicks = DXHelper_Environment.Ticks;
            ResetTieredResyncState();

            ModLogger.Info($"[CoopSessionManager] Entered synced level at tick {cur} (inputDelay={InputDelayTicks}, role={(Transport.IsHost ? "Host" : "Client")}).");
        }

        /// <summary>
        /// Executes every buffered turn command for ticks &lt;= nextSimTick, in ascending tick order.
        /// Called from the deterministic clock prefix at the moment a tick is allowed to advance.
        /// Must not touch local selection state (see CommandExecutor).
        /// </summary>
        public static void FlushDueTurnCommands(int nextSimTick)
        {
            while (true)
            {
                List<NetCommand> due = null;
                lock (_pendingTurnCommands)
                {
                    if (_pendingTurnCommands.Count == 0) return;
                    var first = _pendingTurnCommands.GetEnumerator();
                    if (!first.MoveNext() || first.Current.Key > nextSimTick) return;
                    due = first.Current.Value;
                    _pendingTurnCommands.Remove(first.Current.Key);
                }

                for (int i = 0; i < due.Count; i++)
                    RecordAndExecuteSingleTurnCommand(due[i], nextSimTick);
            }
        }

        /// <summary>
        /// While PausedBySession is active, simulation ticks do not advance, and Host may stamp
        /// pause-time turns at pauseTargetTick = Math.Max(cur, _hostLastBroadcastTargetTick)
        /// (which can exceed pausedTick + 1 when InputDelayTicks >= 2). Flush every authorized
        /// turn in ascending tick + FIFO batch order as long as PausedBySession remains true.
        /// If a command unpauses the session (SetPaused(false)), stop immediately and preserve
        /// any subsequent commands from future ticks for their scheduled simulation tick.
        /// </summary>
        public static void FlushPausedTurnCommands(int pausedTick)
        {
            while (LockstepClock.PausedBySession)
            {
                List<NetCommand> due = null;
                int dueTick = 0;
                lock (_pendingTurnCommands)
                {
                    if (_pendingTurnCommands.Count == 0) return;
                    var first = _pendingTurnCommands.GetEnumerator();
                    if (!first.MoveNext()) return;
                    dueTick = first.Current.Key;
                    if (_networkGate != null && !_networkGate.IsTickReady(dueTick))
                        return;
                    due = first.Current.Value;
                    _pendingTurnCommands.Remove(dueTick);
                }

                for (int i = 0; i < due.Count; i++)
                {
                    RecordAndExecuteSingleTurnCommand(due[i], pausedTick);
                    if (!LockstepClock.PausedBySession && i + 1 < due.Count && dueTick > pausedTick)
                    {
                        lock (_pendingTurnCommands)
                        {
                            var remain = due.GetRange(i + 1, due.Count - (i + 1));
                            if (_pendingTurnCommands.TryGetValue(dueTick, out var existing))
                                existing.InsertRange(0, remain);
                            else
                                _pendingTurnCommands[dueTick] = remain;
                        }
                        return;
                    }
                }
            }
        }

        private static void RecordAndExecuteSingleTurnCommand(NetCommand cmd, int simTick)
        {
            if (cmd != null && cmd.TraceId != 0 && Transport != null && cmd.PlayerId == CommandInterceptor.LocalPlayerId)
            {
                long sentTs = 0;
                bool found = false;
                lock (_localCmdSentTs)
                {
                    if (_localCmdSentTs.TryGetValue(cmd.TraceId, out sentTs))
                    {
                        _localCmdSentTs.Remove(cmd.TraceId);
                        found = true;
                    }
                }
                if (found && sentTs > 0)
                {
                    double e2eMs = (Stopwatch.GetTimestamp() - sentTs) * 1000.0 / Stopwatch.Frequency;
                    if (e2eMs >= 0.0 && e2eMs < 30000.0)
                    {
                        lock (_cmdE2ELatencySamplesMs)
                        {
                            if (_cmdE2ELatencySamplesMs.Count >= 256)
                                _cmdE2ELatencySamplesMs.RemoveAt(0);
                            _cmdE2ELatencySamplesMs.Add(e2eMs);
                        }
                    }
                }
            }
            RecordDeterministicCommandOwnership(cmd, simTick);
            CommandExecutor.Execute(cmd);
        }

        private static void RecordDeterministicCommandOwnership(NetCommand cmd, int simTick)
        {
            if (cmd == null || cmd.PlayerId == 0 || cmd.ExecutorEntityIds == null || cmd.ExecutorEntityIds.Length == 0)
                return;
            if (cmd.Type != NetCommandType.GroupMoveOrPatrol
                && cmd.Type != NetCommandType.ExecuteCommand
                && cmd.Type != NetCommandType.CancelCurrentOrder)
                return;

            var game = DXGame.Current;
            if (game == null) return;
            Type movableType = GameBridge.TypeCMovable;
            bool archonSticky = !IsMultiFactionActive && EnableArchonStickyOwnerSync;

            lock (_unitOwnershipSync)
            {
                if (archonSticky)
                {
                    if (_unitOwnership.Count > MaxArchonStickyOwnedUnits)
                    {
                        var dead = new List<ulong>();
                        foreach (var kv in _unitOwnership)
                        {
                            DXEntity cur = game.GetEntityByID(kv.Key);
                            if (cur == null || cur.Disposed)
                                dead.Add(kv.Key);
                        }
                        for (int i = 0; i < dead.Count; i++)
                        {
                            _unitOwnership.Remove(dead[i]);
                            _archonTrackedUnitIds.Remove(dead[i]);
                        }
                    }
                }
                else if (_unitOwnership.Count > 512)
                {
                    var stale = new List<ulong>();
                    foreach (var kv in _unitOwnership)
                    {
                        int age = simTick - kv.Value.LastOrderTick;
                        if (age < 0 || age > OwnershipLeaseTicks)
                            stale.Add(kv.Key);
                    }
                    for (int i = 0; i < stale.Count; i++)
                        _unitOwnership.Remove(stale[i]);
                }

                for (int i = 0; i < cmd.ExecutorEntityIds.Length; i++)
                {
                    ulong id = cmd.ExecutorEntityIds[i];
                    DXEntity e = game.GetEntityByID(id);
                    if (e == null || e.Disposed || e.PhysicalType != DXBodyType.Dynamic) continue;
                    if (!GameBridge.IsPlayerEntity(e)) continue;
                    if (movableType != null && !GameBridge.HasComponent(e, movableType)) continue;
                    _unitOwnership[id] = new UnitOwnershipEntry { PlayerId = cmd.PlayerId, LastOrderTick = simTick };
                    if (archonSticky)
                        _archonTrackedUnitIds.Add(id);
                }
            }
        }

        internal static void SeedArchonTrackedPlayerUnitsAfterLoad()
        {
            var game = DXGame.Current;
            if (game == null || IsMultiFactionActive || !EnableArchonStickyOwnerSync) return;

            var liveUnitIds = new List<ulong>(128);
            Type tHuman = GameBridge.TypeHuman;
            if (tHuman != null)
            {
                foreach (DXEntity e in game.EntitiesOfType(tHuman))
                {
                    if (e == null || e.Disposed || e.PhysicalType != DXBodyType.Dynamic) continue;
                    if (!GameBridge.IsPlayerEntity(e) || GameBridge.IsZombieType(e.GetType())) continue;
                    liveUnitIds.Add(e.ID);
                }
            }
            else
            {
                foreach (DXEntity e in game.Entities)
                {
                    if (e == null || e.Disposed || e.PhysicalType != DXBodyType.Dynamic) continue;
                    if (!GameBridge.IsPlayerEntity(e) || GameBridge.IsZombieType(e.GetType())) continue;
                    liveUnitIds.Add(e.ID);
                }
            }

            lock (_unitOwnershipSync)
            {
                _archonTrackedUnitIds.Clear();
                for (int i = 0; i < liveUnitIds.Count; i++)
                    _archonTrackedUnitIds.Add(liveUnitIds[i]);

                if (_unitOwnership.Count > 0)
                {
                    var deadOwners = new List<ulong>();
                    foreach (var kv in _unitOwnership)
                    {
                        DXEntity cur = game.GetEntityByID(kv.Key);
                        if (cur == null || cur.Disposed)
                            deadOwners.Add(kv.Key);
                    }
                    for (int i = 0; i < deadOwners.Count; i++)
                        _unitOwnership.Remove(deadOwners[i]);
                }
            }

            ModLogger.Info($"[ArchonStickyOwner] Seeded {liveUnitIds.Count} dynamic player units (stickyClaims={_unitOwnership.Count}).");
        }

        public static void RecordArchonSpawnedUnitOwner(DXEntity entity, byte explicitOwner)
        {
            if (entity == null || entity.Disposed || IsMultiFactionActive || !EnableArchonStickyOwnerSync)
                return;
            if (entity.PhysicalType != DXBodyType.Dynamic || !GameBridge.IsPlayerEntity(entity) || GameBridge.IsZombieType(entity.GetType()))
                return;

            int curTick = DXGame.Current?.IAIterationInt ?? 0;
            lock (_unitOwnershipSync)
            {
                _archonTrackedUnitIds.Add(entity.ID);
                if (explicitOwner >= 1 && explicitOwner <= CoopLimits.MaxPlayers && !_unitOwnership.ContainsKey(entity.ID))
                {
                    _unitOwnership[entity.ID] = new UnitOwnershipEntry
                    {
                        PlayerId = explicitOwner,
                        LastOrderTick = curTick
                    };
                }
            }
        }

        public static void RemoveArchonTrackedUnit(ulong entityId)
        {
            if (entityId == 0UL) return;
            lock (_unitOwnershipSync)
            {
                _archonTrackedUnitIds.Remove(entityId);
                _unitOwnership.Remove(entityId);
                _archonBuildingTrainer.Remove(entityId);
            }
        }

        public static void SetArchonBuildingTrainer(ulong buildingId, byte playerId)
        {
            if (buildingId == 0UL || playerId < 1 || playerId > CoopLimits.MaxPlayers) return;
            lock (_unitOwnershipSync)
            {
                if (_archonBuildingTrainer.Count > 1024)
                    _archonBuildingTrainer.Clear();
                _archonBuildingTrainer[buildingId] = playerId;
            }
        }

        public static byte GetArchonBuildingTrainer(ulong buildingId)
        {
            if (buildingId == 0UL) return 0;
            lock (_unitOwnershipSync)
                return _archonBuildingTrainer.TryGetValue(buildingId, out byte owner) ? owner : (byte)0;
        }

        public static void CopyArchonUnitRingOwners(List<KeyValuePair<ulong, byte>> dest)
        {
            if (dest == null) return;
            dest.Clear();
            if (IsMultiFactionActive || !EnableArchonStickyOwnerSync) return;
            lock (_unitOwnershipSync)
            {
                foreach (var kv in _unitOwnership)
                {
                    if (kv.Value.PlayerId >= 1 && kv.Value.PlayerId <= CoopLimits.MaxPlayers)
                        dest.Add(new KeyValuePair<ulong, byte>(kv.Key, kv.Value.PlayerId));
                }
            }
        }

        public static void FillArchonOwnersForEntities(List<DXEntity> entities, byte[] outOwners, int count)
        {
            if (entities == null || outOwners == null || count <= 0) return;
            if (IsMultiFactionActive || !EnableArchonStickyOwnerSync)
            {
                Array.Clear(outOwners, 0, Math.Min(count, outOwners.Length));
                return;
            }
            int n = Math.Min(count, Math.Min(entities.Count, outOwners.Length));
            lock (_unitOwnershipSync)
            {
                for (int i = 0; i < n; i++)
                {
                    var e = entities[i];
                    outOwners[i] = (e != null && _unitOwnership.TryGetValue(e.ID, out var entry) && entry.PlayerId >= 1 && entry.PlayerId <= CoopLimits.MaxPlayers)
                        ? entry.PlayerId
                        : (byte)0;
                }
            }
        }

        private static byte ResolveEffectiveControllerOwner(DXEntity entity, out int lastOrderTick)
        {
            lastOrderTick = -1;
            if (entity == null || entity.Disposed) return 0;
            if (IsMultiFactionActive)
                return FactionOwnershipTracker.GetOwner(entity);
            if (!EnableArchonStickyOwnerSync)
                return 1;

            byte sticky = 0;
            lock (_unitOwnershipSync)
            {
                if (_unitOwnership.TryGetValue(entity.ID, out var entry))
                {
                    sticky = entry.PlayerId;
                    lastOrderTick = entry.LastOrderTick;
                }
            }
            return (sticky >= 1 && sticky <= CoopLimits.MaxPlayers) ? sticky : (byte)1;
        }

        private static bool TryGetActiveUnitOwner(ulong entityId, int curTick, DXEntity entity, out byte ownerPlayerId)
        {
            ownerPlayerId = 0;
            if (entity == null || entity.Disposed) return false;

            UnitOwnershipEntry entry;
            lock (_unitOwnershipSync)
            {
                if (!_unitOwnership.TryGetValue(entityId, out entry))
                    return false;
            }

            if (!IsMultiFactionActive && EnableArchonStickyOwnerSync)
            {
                ownerPlayerId = entry.PlayerId;
                return ownerPlayerId > 0;
            }

            int age = curTick - entry.LastOrderTick;
            if (age < 0 || age > ActiveMoveOwnershipCapTicks)
            {
                lock (_unitOwnershipSync) _unitOwnership.Remove(entityId);
                return false;
            }

            if (age > OwnershipIdleGraceTicks
                && !GameBridge.IsEntityActivelyMoving(entity)
                && !GameBridge.HasActiveUnitMoveOrActionOrder(entity))
            {
                lock (_unitOwnershipSync) _unitOwnership.Remove(entityId);
                return false;
            }

            ownerPlayerId = entry.PlayerId;
            return ownerPlayerId > 0;
        }

        /// <summary>
        /// Returns true if any player issued a deterministic lockstep command to this unit at or after
        /// <paramref name="sampleTick"/>. An async alignment packet sampled at <paramref name="sampleTick"/>
        /// predates that command and must not rewind or overwrite the unit's post-command movement state.
        /// </summary>
        private static bool HasUnitOrderSinceTick(ulong entityId, int sampleTick, int liveSimTick)
        {
            UnitOwnershipEntry entry;
            lock (_unitOwnershipSync)
            {
                if (!_unitOwnership.TryGetValue(entityId, out entry))
                    return false;
            }

            if (IsMultiFactionActive || !EnableArchonStickyOwnerSync)
            {
                int liveAge = liveSimTick - entry.LastOrderTick;
                if (liveAge < 0 || liveAge > OwnershipLeaseTicks)
                    return false;
            }

            return entry.LastOrderTick >= sampleTick;
        }

        private static List<OwnedUnitPosSample> CollectClientOwnedActiveUnits(int curTick, List<StateHasher.EntityPosSample> dynamicPositions)
        {
            if (!EnableReverseUnitAlign || Transport == null || Transport.IsHost || !EnableAsyncPosAlign || dynamicPositions == null || dynamicPositions.Count == 0)
                return null;
            var game = DXGame.Current;
            if (game == null) return null;

            if (Transport == null || Transport.IsHost) return null;
            byte localPid = CommandInterceptor.LocalPlayerId;
            if (localPid < 1 || localPid > MaxFactionSlots) return null;

            Dictionary<ulong, UnitOwnershipEntry> ownedSnapshot = null;
            List<ulong> expired = null;

            lock (_unitOwnershipSync)
            {
                if (_unitOwnership.Count == 0) return null;
                foreach (var kv in _unitOwnership)
                {
                    int age = curTick - kv.Value.LastOrderTick;
                    if (age < 0 || age > ActiveMoveOwnershipCapTicks)
                    {
                        if (expired == null) expired = new List<ulong>();
                        expired.Add(kv.Key);
                        continue;
                    }
                    if (kv.Value.PlayerId != localPid) continue;

                    DXEntity e = game.GetEntityByID(kv.Key);
                    if (e == null || e.Disposed || e.PhysicalType != DXBodyType.Dynamic)
                    {
                        if (expired == null) expired = new List<ulong>();
                        expired.Add(kv.Key);
                        continue;
                    }
                    if (age > OwnershipIdleGraceTicks
                        && !GameBridge.IsEntityActivelyMoving(e)
                        && !GameBridge.HasActiveUnitMoveOrActionOrder(e))
                    {
                        if (expired == null) expired = new List<ulong>();
                        expired.Add(kv.Key);
                        continue;
                    }

                    if (ownedSnapshot == null) ownedSnapshot = new Dictionary<ulong, UnitOwnershipEntry>(16);
                    ownedSnapshot[kv.Key] = kv.Value;
                }

                if (expired != null)
                {
                    for (int i = 0; i < expired.Count; i++)
                        _unitOwnership.Remove(expired[i]);
                }
            }

            if (ownedSnapshot == null || ownedSnapshot.Count == 0)
                return null;

            var result = new List<OwnedUnitPosSample>(Math.Min(ownedSnapshot.Count, MaxReverseAlignUnitsPerReport));
            for (int i = 0; i < dynamicPositions.Count && result.Count < MaxReverseAlignUnitsPerReport; i++)
            {
                var s = dynamicPositions[i];
                if (!s.IsDynamic || !ownedSnapshot.ContainsKey(s.Id)) continue;
                result.Add(new OwnedUnitPosSample
                {
                    Id = s.Id,
                    X = s.X,
                    Y = s.Y
                });
            }

            return result.Count > 0 ? result : null;
        }

        private static void MonitorGateWait()
        {
            if (_clientOutOfOrderTurns.Count > 0)
                MaybeRequestMissingTurnGap();

            if (_levelEndedSynced || GameBridge.IsLevelEnded())
            {
                _gateWaitStartTicks = -1.0;
                return;
            }

            if (Transport != null && Transport.IsHost)
                PrepareHostSessionStartConfig();
            if (SyncedPhysicsPosQuantScale > 0)
                LockstepClock.QuantizeAllDynamicBodiesBaseline(SyncedPhysicsPosQuantScale);

            int cur = DXGame.Current?.IAIterationInt ?? 0;
            double now = DXHelper_Environment.Ticks;

            if (now <= _clientHostPauseKeepaliveUntilTicks)
            {
                _gateWaitStartTicks = -1.0;
                if (now - _gateLastWarnTicks >= 1500.0)
                {
                    _gateLastWarnTicks = now;
                    if (_clientHostInModalPause && !LockstepClock.PausedBySession && !PauseSyncController.CountdownActive)
                        GameBridge.ShowTopBanner("Host paused (dialog/pause open)...", Color.LightSkyBlue, 900);
                }
                return;
            }

            if (cur != _gateLastObservedTick)
            {
                _gateLastObservedTick = cur;
                _gateWaitStartTicks = -1.0;
            }

            if (_networkGate.IsTickReady(cur + 1))
            {
                _gateWaitStartTicks = -1.0;
                return;
            }

            if (_gateWaitStartTicks < 0.0)
            {
                _gateWaitStartTicks = now;
                return;
            }

            if (now - _gateWaitStartTicks >= GateTimeoutMs && now - _gateLastWarnTicks >= 1000.0)
            {
                _gateLastWarnTicks = now;
                double waited = (now - _gateWaitStartTicks) / 1000.0;
                ModLogger.Warn($"[CoopSessionManager] Tick gate waiting {waited:F1}s at tick {cur} ? packets from Host are delayed or lost.");
                if (waited >= GateTimeoutMs / 1000.0)
                    GameBridge.ShowTopBanner("Waiting for Host network...", Color.Orange, 1200);
            }
        }

        private static void ClearHostWaitStatus()
        {
            if (HostWaitStatusActive)
                ModLogger.Info("[HostWait] cleared.");
            HostWaitStatusActive = false;
            HostWaitStatusText = string.Empty;
        }

        /// <summary>
        /// Host-only stall indicator. If the host simulation tick stops advancing for 500ms,
        /// identify the slowest/last-known client and expose a short status string for the HUD.
        /// </summary>
        private static void UpdateHostWaitStatus()
        {
            if (Transport == null || !Transport.IsHost || !IsSessionActive || !IsInSyncedLevel
                || LockstepClock.LoadingLevel || GameBridge.IsGameLoading()
                || LockstepClock.PausedBySession
                || (DXGame.Current != null && (DXGame.Current.Paused || DXGame.Current.GameSpeed <= 0.1))
                || GameBridge.IsLevelEnded()
                || DXVision.GUI.DXModalScreen.IsInModal)
            {
                ClearHostWaitStatus();
                return;
            }

            if (Transport != null && Transport.IsHost)
                PrepareHostSessionStartConfig();
            if (SyncedPhysicsPosQuantScale > 0)
                LockstepClock.QuantizeAllDynamicBodiesBaseline(SyncedPhysicsPosQuantScale);

            int cur = DXGame.Current?.IAIterationInt ?? 0;
            double now = DXHelper_Environment.Ticks;
            if (cur != _hostWaitLastTick)
            {
                _hostWaitLastTick = cur;
                _hostWaitLastTickChangeTicks = now;
                ClearHostWaitStatus();
                return;
            }

            if (now - _hostWaitLastTickChangeTicks < 500.0)
            {
                ClearHostWaitStatus();
                return;
            }

            string text;
            if (TryGetSlowestClientLagInfo(out byte slowPid, out int netLagTicks, out int rawLagTicks, out double sampleAgeMs, out _, includeStale: true))
            {
                string peerLabel = FormatCompactPeerLabel(slowPid);
                int backpressureLagThreshold = DeterministicSandboxPatches.DiagAvgTickLogicMs > 30.0 ? 4 : 4;
                if (sampleAgeMs >= 1200.0)
                    text = $"等待 {peerLabel} 响应（{sampleAgeMs / 1000.0:F1}s 无上报）";
                else if (netLagTicks >= backpressureLagThreshold)
                    text = $"等待 {peerLabel} 算力（净落后 {netLagTicks}t / 总 {rawLagTicks}t）";
                else
                    text = "本机处理中...";
            }
            else
            {
                text = "等待客机响应...";
            }

            bool changed = !HostWaitStatusActive
                || !string.Equals(HostWaitStatusText, text, StringComparison.Ordinal);
            HostWaitStatusActive = true;
            HostWaitStatusText = text;

            // Use the game's native status banner (same slot as "Player X Paused Game")
            // and refresh it while the stall persists. It fades out naturally after resume.
            if (changed || now - _hostWaitLastBannerTicks >= 700.0)
            {
                _hostWaitLastBannerTicks = now;
                GameBridge.ShowTopBanner(text, Color.Gold, 1200);
                if (changed && now - _hostWaitLastLogTicks >= 1000.0)
                {
                    _hostWaitLastLogTicks = now;
                    ModLogger.Info($"[HostWait] {text} (tick={cur})");
                }
            }
        }

        /// <summary>Called from LevelLoadCompletePatch on the main thread after a level fully loads.</summary>
        public static void OnLevelLoadComplete()
        {
            if (!IsSessionActive) return;

            if (Transport.IsHost)
            {
                // Freeze immediately at 0 elapsed ticks until snapshot export and client handshake complete.
                LockstepClock.SetSessionPause(true);
                if (DXGame.Current != null) DXGame.Current.InputEnabled = false;
                if (_hostSnapshotReloadPending && _hostWaitingOwnReload)
                {
                    SyncLocalFactionSlotFromRoster();
                    FactionOwnershipTracker.TryLoadLevelMetadataFromScriptVariables();
                    if (FactionOwnershipTracker.IsInitialized)
                    {
                        FactionOwnershipTracker.EnsureUnownedPlayerEntitiesAssigned();
                        FactionContextManager.EnsureInitializedAfterRestore();
                        LockstepClock.NormalizeMovablesAndPhysicsState();
                        FactionOwnershipTracker.RefreshFallenCommandCentersAfterLoad();
                    }
                    CoopTechManager.RefreshSceneStateAfterLoad();
                    if (!string.IsNullOrWhiteSpace(HostOriginalSaveName)
                        && string.Equals(GameBridge.CurrentGameStateName, "coop_host_snapshot", StringComparison.OrdinalIgnoreCase))
                    {
                        GameBridge.CurrentGameStateName = HostOriginalSaveName;
                    }
                    RestoreLocalControlGroupsAfterMidGameReload();
                    _hostWaitingOwnReload = false;
                    ModLogger.InfoImmediate($"[CoopSessionManager] Host symmetric snapshot reload finished at tick={DXGame.Current?.IAIterationInt ?? 0} (clientAck={_clientSnapshotAckReceived}).");
                    byte[] savBytes = _pendingBroadcastSavBytes;
                    _pendingBroadcastSavBytes = null;
                    if (savBytes != null && Transport != null && Transport.IsHost)
                    {
                        string chkText = _pendingBroadcastChkText ?? string.Empty;
                        _pendingBroadcastChkText = null;
                        BroadcastSnapshotChunksToClients(savBytes, chkText, _pendingBroadcastSeed, _pendingBroadcastIdCounter);
                    }
                    else if (_awaitingClientSnapshotAck)
                    {
                        // Refresh timeout start after Host finishes its own parallel reload so Client gets the full ack window.
                        _awaitingClientAckStartTicks = DXHelper_Environment.Ticks;
                    }
                    TryCompleteHostSyncBarrier();
                    return;
                }
                if (!IsInSyncedLevel && !_hostSnapshotReloadPending)
                {
                    SyncLocalFactionSlotFromRoster();
                    string loadedSaveName = GameBridge.CurrentGameStateName;
                    if (!string.IsNullOrWhiteSpace(loadedSaveName)
                        && !string.Equals(loadedSaveName, "coop_host_snapshot", StringComparison.OrdinalIgnoreCase))
                    {
                        HostOriginalSaveName = loadedSaveName;
                    }

                    // Only preserve pending generated bases/origin if Host explicitly launched New Survival;
                    // Load Save and Custom Map never inherit pending generation state.
                    bool allowPendingGen = HostLaunchIntent == HostLaunchKind.NewSurvival;
                    HostLaunchIntent = HostLaunchKind.None;
                    FactionOwnershipTracker.Reset(preservePendingGeneration: allowPendingGen);
                    FactionContextManager.Reset();
                    WonderCrowdfundManager.Reset();

                    if (FactionOwnershipTracker.HasPendingCcOwners)
                    {
                        FactionOwnershipTracker.ConsumePendingModCreatedGeneration(out _, out var mfPreset);
                        ApplySyncedMultiFactionSettings(CoopGameMode.MultiFaction, DefeatRule);
                        ApplySyncedBalancePreset(mfPreset);
                        BroadcastLobbyRoster();
                    }
                    else if (FactionOwnershipTracker.ConsumePendingModCreatedGeneration(out _, out var archonPreset))
                    {
                        ApplySyncedMultiFactionSettings(CoopGameMode.Archon, MultiFactionDefeatRule.AllBasesLost);
                        ApplySyncedBalancePreset(archonPreset);
                        FactionOwnershipTracker.SaveOriginMetaToLevelScriptVariables();
                        SyncLocalFactionSlotFromRoster();
                        BroadcastLobbyRoster();
                    }
                    else if (FactionOwnershipTracker.TryLoadFromLevelScriptVariables())
                    {
                        RestoreRosterSlotsFromSavedBindings();
                        SyncLocalFactionSlotFromRoster();
                        FactionOwnershipTracker.EnsureUnownedPlayerEntitiesAssigned();
                        FactionContextManager.EnsureInitializedAfterRestore();
                        LockstepClock.NormalizeMovablesAndPhysicsState();
                        FactionOwnershipTracker.RefreshFallenCommandCentersAfterLoad();
                        BroadcastLobbyRoster();
                    }
                    else if (FactionOwnershipTracker.TryLoadOriginMetaFromScriptVariables(out _, out var savedArchonPreset))
                    {
                        ApplySyncedMultiFactionSettings(CoopGameMode.Archon, MultiFactionDefeatRule.AllBasesLost);
                        ApplySyncedBalancePreset(savedArchonPreset);
                        SyncLocalFactionSlotFromRoster();
                        BroadcastLobbyRoster();
                    }
                    else
                    {
                        // Non-Mod-created map (Vanilla singleplayer save, Custom Map .zxmap, Workshop map, Challenge):
                        // Ignore Lobby settings, default strictly to Archon + Vanilla rules, and never convert!
                        FactionOwnershipTracker.Reset(preservePendingGeneration: false);
                        ApplySyncedMultiFactionSettings(CoopGameMode.Archon, MultiFactionDefeatRule.AllBasesLost);
                        ApplySyncedBalancePreset(CoopBalancePreset.Vanilla);
                        SyncLocalFactionSlotFromRoster();
                        BroadcastLobbyRoster();
                        ModLogger.Info("[CoopSessionManager] Non-mod map/save loaded -> forced Archon mode & Vanilla rules (no multi-base conversion, no mod balance/wave alterations).");
                    }

                    CoopTechManager.RefreshSceneStateAfterLoad();
                    SetHostRoomPhase(LobbyRoomPhase.HostLoadingLevel, "正在同步关卡...");
                    RequestSnapshotBroadcast();
                }
                return;
            }

            if (!_awaitingSnapshotLoad) return;

            _awaitingSnapshotLoad = false;
            SyncLocalFactionSlotFromRoster();
            FactionOwnershipTracker.TryLoadLevelMetadataFromScriptVariables();
            if (FactionOwnershipTracker.IsInitialized)
            {
                FactionOwnershipTracker.EnsureUnownedPlayerEntitiesAssigned();
                FactionContextManager.EnsureInitializedAfterRestore();
                LockstepClock.NormalizeMovablesAndPhysicsState();
                FactionOwnershipTracker.RefreshFallenCommandCentersAfterLoad();
            }
            CoopTechManager.RefreshSceneStateAfterLoad();
            RestoreLocalControlGroupsAfterMidGameReload();
            IsInSyncedLevel = false;
            _clientWaitingSessionStartAfterAck = true;
            LockstepClock.SetSessionPause(true);
            if (DXGame.Current != null) DXGame.Current.InputEnabled = false;
            int clientTick = DXGame.Current?.IAIterationInt ?? 0;
            _lastSnapshotAckSentTicks = DXHelper_Environment.Ticks;
            Transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.SnapshotLoadedAck, w =>
            {
                w.Write(clientTick);
            });
            ModLogger.Info($"[CoopSessionManager] Client finished loading snapshot at tick={clientTick}; sent SnapshotLoadedAck and waiting for SessionStart. {GameBridge.GetHudDiagSummary()}");
            if (_deferredSessionStartPending)
            {
                _deferredSessionStartPending = false;
                ModLogger.Info($"[CoopSessionManager] Applying deferred SessionStart (tick={_deferredSessionStartTick}) now that local snapshot load is complete.");
                ApplySessionStart(
                    _deferredSessionStartTick,
                    _deferredSessionStartSeed,
                    _deferredSessionStartIdCounter,
                    _deferredSessionStartHostDelay,
                    _deferredSessionStartProtoFlags,
                    _deferredSessionStartPosQuant,
                    _deferredSessionStartVelQuant,
                    _deferredSessionStartBalancePreset,
                    _deferredSessionStartParallelWorkers,
                    _deferredSessionStartSwarmOptFlags,
                    _deferredSessionStartWaveCapDiv10,
                    _deferredSessionStartFarKinMinDiv10);
            }
        }

        internal static bool IsClientAwaitingSnapshotLoad => _awaitingSnapshotLoad;

        internal static void ClearInSyncedLevelForNewLoad()
        {
            IsInSyncedLevel = false;
            CommandInterceptor.IsInterceptionEnabled = false;
        }

        private static void OnExitedSyncedLevelToNonMainMenu()
        {
            ModLogger.Info("[CoopSessionManager] Left ZXSystemGameLevel without ReturnToMainMenu (e.g. Campaign World Map) -> clearing per-level sync state while preserving session.");
            IsInSyncedLevel = false;
            CommandInterceptor.IsInterceptionEnabled = false;
            CommandInterceptor.SuppressIndividualMoveExecution = false;
            CommandInterceptor.InQueueAutoAdvance = false;
            CommandExecutor.IsReplayingCommand = false;
            PauseSyncController.CancelCountdown();
            LockstepClock.SetSessionPause(false);
            UI.ManualSyncButton.Reset();
            UI.ResumeCountdownToggleButton.Reset();
            UI.AllyAlertToggleButton.Reset();
            RenderVisualInterpolationPatch.ExitVisualSceneUpdate(DXGame.Current);
            RenderVisualInterpolationPatch.Reset();
            ResetSyncTrackingState();
            Patches.CustomMapSyncManager.ResetForLevelBoundary(resetDefaultParams: true);
            AllyStates.Clear();
            _localOutgoingQueue.Clear();
            _hostTurnBuffer.Clear();
            _hostSymmetricQueue.Clear();
            _pendingTurnCommands.Clear();
            _hostLastBroadcastSimTick = -1;
            _hostLastBroadcastTargetTick = -1;
            _hostSealedPauseAtTick = -1;
            _peerLastSimTick.Clear();
            _peerLastSimTickWallMs.Clear();
            _hasEnteredSyncedLevelInMatch = false;
            _pendingResyncSelectionGroups = null;
            _networkGate = new TurnInputTickGate();
            LockstepClock.TickGate = null;
        }

        /// <summary>Records the snapshot seed so the post-load calibration uses the Host's seed.</summary>
        public static void RequestSnapshotCalibration(int seed, long entityIdCounter = 0)
        {
            _awaitingSnapshotLoad = true;
            LockstepClock.EnableDeterministicSandbox(seed);
            LockstepClock.RequestPostLoadCalibration(seed, entityIdCounter);
        }

        private static void TryHandlePendingSteamInvite()
        {
            if (GameBridge.CurrentLevelState != null || GameBridge.IsGameLoading()) return;
            string inviteLobbyId = SteamP2PTransport.ConsumePendingInviteLobbyId();
            if (string.IsNullOrEmpty(inviteLobbyId)) return;

            ModLogger.Info($"[CoopSessionManager] Auto-joining invited Steam Lobby {inviteLobbyId} on Main Menu...");
            try
            {
                JoinSession(false, inviteLobbyId);
                ShouldOpenLobbyOnMainMenu = true;
                CoopLobbyWindow.ShowLobbyWindow();
            }
            catch (Exception ex)
            {
                ModLogger.Error($"[CoopSessionManager] Failed to auto-join invited Steam Lobby {inviteLobbyId}", ex);
                StopSession();
            }
        }

        // ---- Client link watchdog / auto re-handshake (v0.2.26) ----
        // A client that lost its Steam lobby membership or stopped hearing from the Host on every path used to sit
        // forever in a dead lockstep gate ("everything is inoperable"). The watchdog re-handshakes with the Host
        // (re-entering the remembered lobby when needed); the Host answers through the normal late-join resync.
        private const double ClientHostSilenceMs = 15000.0;
        private const double ClientSelfLostSilenceMs = 5000.0;
        private static bool _clientReconnectActive;
        private static int _clientReconnectAttempts;
        private static double _clientReconnectStartTicks = -1.0;
        private static double _clientReconnectNextTicks = -1.0;

        private static void ResetClientReconnectState()
        {
            _clientReconnectActive = false;
            _clientReconnectAttempts = 0;
            _clientReconnectStartTicks = -1.0;
            _clientReconnectNextTicks = -1.0;
        }

        private static bool IsClientReconnectBenignRejectReason(string reason)
        {
            return !string.IsNullOrEmpty(reason)
                && (reason.Contains("正在同步") || reason.Contains("正在加载"));
        }

        private static void UpdateClientLinkWatchdog()
        {
            if (Transport == null || Transport.IsHost || !IsSessionActive)
            {
                if (_clientReconnectActive) ResetClientReconnectState();
                return;
            }

            var steam = UnwrapTransport() as SteamP2PTransport;
            if (steam == null) return;

            double now = DXHelper_Environment.Ticks;
            double rxAgeMs = steam.GetMsSinceLastRx(1);
            bool selfLost = steam.LocalLobbyMembershipLost;

            bool snapshotBusy = IsSnapshotReloadOrBarrierInProgress
                || _expectedChunks > 0
                || _incomingChunks.Count > 0
                || LockstepClock.LoadingLevel
                || GameBridge.IsGameLoading()
                || RoomPhase == LobbyRoomPhase.HostLoadingLevel;
            bool silentInLevel = IsInSyncedLevel && !snapshotBusy && !_levelEndedSynced && rxAgeMs >= ClientHostSilenceMs;
            bool selfLostSilent = selfLost && rxAgeMs >= ClientSelfLostSilenceMs;

            if (!silentInLevel && !selfLostSilent)
            {
                if (_clientReconnectActive && rxAgeMs < 3000.0)
                {
                    ModLogger.Info($"[ClientReconnect] Link recovered after {_clientReconnectAttempts} attempt(s), {(now - _clientReconnectStartTicks) / 1000.0:F1}s (selfLost={selfLost}).");
                    GameBridge.ShowTopBanner("与房主的连接已恢复", Color.SpringGreen, 3000);
                    ResetClientReconnectState();
                }
                return;
            }

            if (!_clientReconnectActive)
            {
                _clientReconnectActive = true;
                _clientReconnectAttempts = 0;
                _clientReconnectStartTicks = now;
                _clientReconnectNextTicks = now;
                ModLogger.Warn($"[ClientReconnect] Host link considered dead (rxAge={(rxAgeMs == double.MaxValue ? -1.0 : rxAgeMs):F0}ms, selfLobbyLost={selfLost}, inLevel={IsInSyncedLevel}); starting automatic re-handshake.");
            }

            if (now < _clientReconnectNextTicks) return;

            _clientReconnectAttempts++;
            bool sent = steam.TryReconnectToHost(out string note);
            double intervalMs = _clientReconnectAttempts <= 3 ? 3000.0 : (_clientReconnectAttempts <= 8 ? 6000.0 : 10000.0);
            _clientReconnectNextTicks = now + intervalMs;
            ModLogger.Info($"[ClientReconnect] Attempt #{_clientReconnectAttempts} sent={sent} ({note}); next in {intervalMs / 1000.0:F0}s.");
            if (_clientReconnectAttempts == 1 || _clientReconnectAttempts % 3 == 0)
                GameBridge.ShowTopBanner($"与房主连接中断，正在自动重连（第 {_clientReconnectAttempts} 次）...", Color.Orange, 3500);
        }

        private static bool FlushPendingJoinRejectNotice()
        {
            if (string.IsNullOrEmpty(_pendingJoinRejectReason)) return false;
            string rejectReason = _pendingJoinRejectReason;
            _pendingJoinRejectReason = null;
            ModLogger.Warn($"[CoopSessionManager] Join rejected by Host: {rejectReason}");
            StopSession(preserveRejectReason: false);
            if (GameBridge.CurrentLevelState == null)
            {
                UI.CoopLobbyWindow.NotifyEntryError(rejectReason);
                if (!TestHarnessConfig.Enabled && !TestHarnessConfig.ControlEnabled && !GameBridge.IsGameLoading())
                {
                    try { GameBridge.ShowAlertMessageBox("加入房间被拒绝", rejectReason); } catch { }
                }
            }
            else
            {
                GameBridge.ShowTopBanner(rejectReason, Color.OrangeRed, 5000);
            }
            return true;
        }

        public static void OnFrameTick()
        {
            var frameGame = DXGame.Current;
            if (frameGame == null || frameGame.Disposing)
                return;

            if (FlushPendingJoinRejectNotice())
                return;

            if (!TestHarnessConfig.Enabled && !TestHarnessConfig.ControlEnabled)
            {
                SteamP2PTransport.PumpSteamCallbacksIfNeeded(Transport);
                TryHandlePendingSteamInvite();
            }

            if (_pendingClientReturnToMainMenu)
            {
                _pendingClientReturnToMainMenu = false;
                if (GameBridge.CurrentLevelState != null)
                {
                    ModLogger.Info("[CoopSessionManager] Host returned to lobby -> returning Client to Main Menu...");
                    _suppressReturnNotice = true;
                    IsInSyncedLevel = false;
                    CommandInterceptor.IsInterceptionEnabled = false;
                    CommandInterceptor.ClearPendingLocalBuilds();
                    LockstepClock.SetSessionPause(false);
                    GameBridge.ReturnToMainMenu();
                    return;
                }
            }

            CoopLobbyWindow.Tick();
            UI.MultiFactionPanel.Tick();
            UI.ManualSyncButton.Tick();
            UI.ResumeCountdownToggleButton.Tick();
            UI.AllyAlertToggleButton.Tick();
            UI.DisconnectNoticeOverlay.Tick();
            if (UI.AllyOverlayRenderer.RingMode != UI.UnitRingUpdateMode.Option1)
                UI.AllyOverlayRenderer.UpdateUnitFactionRings();
            UI.PerfOverlayRenderer.Tick();
            UI.SnapshotProgressOverlay.Tick();

            if (!string.IsNullOrEmpty(_pendingVersionMismatchAlert)
                && !TestHarnessConfig.Enabled
                && !TestHarnessConfig.ControlEnabled
                && !GameBridge.IsGameLoading())
            {
                string alertMsg = _pendingVersionMismatchAlert;
                _pendingVersionMismatchAlert = null;
                try
                {
                    GameBridge.ShowAlertMessageBox("TABCoopMod 版本不一致警告", alertMsg);
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[CoopSessionManager] Failed to show version mismatch alert modal: {ex.Message}");
                }
            }

            if (!string.IsNullOrEmpty(_pendingSteamLobbyErrorAlert)
                && !TestHarnessConfig.Enabled
                && !TestHarnessConfig.ControlEnabled
                && !GameBridge.IsGameLoading())
            {
                string lobbyErrMsg = _pendingSteamLobbyErrorAlert;
                _pendingSteamLobbyErrorAlert = null;
                try
                {
                    GameBridge.ShowAlertMessageBox("Steam 大厅创建/加入失败", lobbyErrMsg);
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[CoopSessionManager] Failed to show Steam lobby error alert modal: {ex.Message}");
                }
            }

            if (!IsSessionActive || Transport == null) return;

            // Deferred, top-of-frame (shallow stack) work: export never runs inside the loader
            // postfix; client load never runs inside packet delivery.
            if (_pendingHostSnapshotExport)
            {
                _pendingHostSnapshotExport = false;
                BroadcastCurrentLevelSnapshot();
            }
            if (_pendingClientSnapshotLoadPath != null
                && GameBridge.CurrentGameSystem != null
                && !GameBridge.IsGameLoading()
                && (GameBridge.CurrentLevelState != null || !GameBridge.IsStartupFadeActive()))
            {
                string path = _pendingClientSnapshotLoadPath;
                _pendingClientSnapshotLoadPath = null;
                BeginClientSnapshotLoad(path);
            }

            Transport?.PollEvents();
            if (FlushPendingJoinRejectNotice())
                return;
            UpdateClientLinkWatchdog();
            ProbeNetworkRtt();

            // Keep the engine's loader fades advancing while the Client waits to enter the level.
            TickLoadingFade();
            PumpClientSnapshotMissingCheck();

            if (!IsSessionActive || Transport == null || DXGame.Current == null || DXGame.Current.Disposing)
                return;

            // Keep Host paused and hold turn broadcasts while waiting for Host reload + Client ack.
            if (Transport.IsHost && (_hostWaitingOwnReload || _awaitingClientSnapshotAck))
            {
                LockstepClock.SetSessionPause(true);
                if (DXGame.Current != null && DXGame.Current.InputEnabled) DXGame.Current.InputEnabled = false;
                double nowBarrier = DXHelper_Environment.Ticks;
                UpdateHostSnapshotBarrierProgress(nowBarrier);
                if (!_hostWaitingOwnReload && _awaitingClientAckStartTicks > 0.0
                    && nowBarrier - _awaitingClientAckStartTicks > SnapshotAckPostTransferTimeoutMs)
                {
                    HandleHostSnapshotAckTimeout();
                }
                else
                {
                    return;
                }
            }

            if (IsInSyncedLevel
                && GameBridge.CurrentLevelState == null
                && GameBridge.LevelSystemInstance == null
                && !LockstepClock.LoadingLevel
                && !GameBridge.IsGameLoading()
                && !IsSnapshotReloadOrBarrierInProgress)
            {
                OnExitedSyncedLevelToNonMainMenu();
                return;
            }

            if (!IsSessionActive || !IsInSyncedLevel || Transport == null || GameBridge.CurrentLevelState == null)
                return;

            DrainAsyncQueues();

            if (!IsSessionActive || !IsInSyncedLevel || Transport == null || GameBridge.CurrentLevelState == null)
                return;

            // 1. Flush Client outgoing commands to Host
            if (!Transport.IsHost)
                FlushOutgoingClientCommands();

            // 2. Host broadcasts TurnInputBroadcast while paused (session or engine/modal pause) or before
            //    first tick from OnFrameTick; during active sim turns are sealed in OnSimulationTickStarting.
            if (Transport.IsHost)
            {
                if (!_levelEndedSynced && GameBridge.IsLevelEnded())
                    NotifyHostLevelEnded(GameBridge.GetLevelEndStatus() == 1);

                var gx = DXGame.Current;
                bool hostEnginePaused = gx != null && gx.Paused;
                // A sealed SetPaused(true) that never took effect (cur already past its tick) must not
                // leave the gate starving: the tick-start emission is skipped while the gate is blocked.
                bool sealStale = _hostSealedPauseAtTick >= 0 && (gx?.IAIterationInt ?? 0) > _hostSealedPauseAtTick;
                if (!_levelEndedSynced && (hostEnginePaused || LockstepClock.PausedBySession || _hostLastBroadcastSimTick < 0 || sealStale))
                {
                    int cur = gx?.IAIterationInt ?? 0;
                    EmitHostTurns(cur);
                    if (hostEnginePaused || LockstepClock.PausedBySession)
                    {
                        double nowKeep = DXHelper_Environment.Ticks;
                        if (nowKeep - _hostLastPauseKeepaliveSentTicks >= 250.0 || nowKeep < _hostLastPauseKeepaliveSentTicks)
                        {
                            _hostLastPauseKeepaliveSentTicks = nowKeep;
                            bool inModal = GameBridge.IsAnyModalOpen();
                            Transport.Broadcast(SendChannel.ReliableCommand, PacketType.HostPauseKeepalive, w =>
                            {
                                w.Write(cur);
                                w.Write(inModal);
                                w.Write(LockstepClock.PausedBySession);
                            });
                        }
                    }
                }
            }
            else
            {
                MonitorGateWait();
            }

            if (Transport != null && Transport.IsHost)
                UpdateHostWaitStatus();

            LogPeriodicLatencyStats();

            // While paused (by session or local modal pause such as Mayor selection), UpdateGameLogic
            // is frozen, so flush any authorized turn commands stamped <= pausedTick on the main thread
            // so a peer's Mayor pick can close this machine's open Mayor modal immediately.
            bool isLocalEnginePaused = DXGame.Current != null && DXGame.Current.Paused;
            if ((LockstepClock.PausedBySession || isLocalEnginePaused)
                && !LockstepClock.LoadingLevel
                && !GameBridge.IsLevelEnded()
                && GameBridge.IsCurrentLevelSystemEnabled())
            {
                int pausedTick = DXGame.Current?.IAIterationInt ?? 0;
                if (LockstepClock.PausedBySession)
                {
                    LockstepClock.RunInDeterministicContext(() => FlushPausedTurnCommands(pausedTick));
                }
                else if (_networkGate == null || _networkGate.IsTickReady(pausedTick))
                {
                    LockstepClock.RunInDeterministicContext(() => FlushDueTurnCommands(pausedTick));
                }
            }

            // Deferred game-menu open: the menu request first applies a synchronized pause, then
            // opens the native menu on a later frame so the client never freezes alone.
            // Fallback after GameMenuPauseWaitTimeoutMs so Client is never locked out of ESC if Host stalls.
            if (_pendingOpenGameMenuAfterPause
                && !LockstepClock.LoadingLevel
                && !GameBridge.IsGameLoading()
                && !DXVision.GUI.DXModalScreen.IsInModal)
            {
                double nowMenuWait = DXHelper_Environment.Ticks;
                bool pauseSettled = LockstepClock.PausedBySession;
                bool timedOut = _pendingOpenGameMenuRequestedAtTicks > 0.0
                    && (nowMenuWait - _pendingOpenGameMenuRequestedAtTicks) >= GameMenuPauseWaitTimeoutMs;
                if (pauseSettled || timedOut)
                {
                    _pendingOpenGameMenuAfterPause = false;
                    _pendingOpenGameMenuRequestedAtTicks = -1.0;
                    _allowDirectGameMenuOpenOnce = true;
                    if (timedOut && !pauseSettled)
                        ModLogger.Warn("[CoopSessionManager] Pause sync timed out before opening game menu; falling back to local open.");
                    GameBridge.OpenLevelGameMenu();
                }
            }

            // Reconcile native game-menu Paused capture: if a peer unpaused the match while our
            // menu was open, native menu close restores Paused=true even though PausedBySession=false.
            if (_coopGameMenuModalOpened && !DXVision.GUI.DXModalScreen.IsInModal)
            {
                _coopGameMenuModalOpened = false;
                if (!LockstepClock.PausedBySession && DXGame.Current != null && DXGame.Current.Paused)
                {
                    DXGame.Current.Paused = false;
                    ModLogger.Info("[CoopSessionManager] Cleared stale native game-menu pause after peer resume.");
                }
            }

            // 3. Broadcast Ally Cursor & Camera Viewport at 20Hz when moving, 4Hz heartbeat when idle
            double nowTicks = DXHelper_Environment.Ticks;
            if (nowTicks - _lastCursorCamPacketMs >= 50.0 && DXScene.Current != null)
            {
                var camArea = DXScene.Current.CameraArea;
                var mouseWorldPos = GetLocalMouseWorldPos();
                bool movedEnough = Math.Abs(mouseWorldPos.X - _lastSentCursorWorldPos.X) >= 0.05f
                    || Math.Abs(mouseWorldPos.Y - _lastSentCursorWorldPos.Y) >= 0.05f
                    || Math.Abs(camArea.X - _lastSentCamArea.X) >= 0.05f
                    || Math.Abs(camArea.Y - _lastSentCamArea.Y) >= 0.05f
                    || Math.Abs(camArea.Width - _lastSentCamArea.Width) >= 0.05f
                    || Math.Abs(camArea.Height - _lastSentCamArea.Height) >= 0.05f;
                bool heartbeatDue = (nowTicks - _lastCursorCamPacketMs) >= 250.0 || nowTicks < _lastCursorCamPacketMs;

                if (movedEnough || heartbeatDue)
                {
                    _lastCursorCamPacketMs = nowTicks;
                    _lastCursorBroadcastTicks = nowTicks;
                    _lastSentCursorWorldPos = mouseWorldPos;
                    _lastSentCamArea = camArea;

                    int broadcastTick = DXGame.Current?.IAIterationInt ?? 0;
                    byte localTransportPid = LocalTransportPlayerId;
                    if (_useCompactWireProtocol)
                    {
                        Transport.Broadcast(SendChannel.UnreliableSequenced, PacketType.AllyCursorAndCamera, w =>
                        {
                            w.Write((byte)(localTransportPid | 0x80));
                            w.Write(QuantizeCursorCoord(mouseWorldPos.X));
                            w.Write(QuantizeCursorCoord(mouseWorldPos.Y));
                            w.Write(QuantizeCursorCoord(camArea.X));
                            w.Write(QuantizeCursorCoord(camArea.Y));
                            w.Write(QuantizeCursorCoord(camArea.Width));
                            w.Write(QuantizeCursorCoord(camArea.Height));
                            NetCommand.WriteVarUInt32(w, (uint)Math.Max(0, broadcastTick));
                        });
                    }
                    else
                    {
                        Transport.Broadcast(SendChannel.UnreliableSequenced, PacketType.AllyCursorAndCamera, w =>
                        {
                            w.Write(localTransportPid);
                            w.Write(mouseWorldPos.X);
                            w.Write(mouseWorldPos.Y);
                            w.Write(camArea.X);
                            w.Write(camArea.Y);
                            w.Write(camArea.Width);
                            w.Write(camArea.Height);
                            w.Write(broadcastTick);
                        });
                    }
                }
            }

            // 4. Initial StateHash baseline on session entry (per-tick epoch steps are driven
            //    sequentially by OnSimulationTickCompleted so multi-tick catchup never skips a tick).
            int entryTick = DXGame.Current?.IAIterationInt ?? 0;
            if (entryTick > 0 && _lastCheckedSimTick < 0)
                RunEpochHashAndChecksum(entryTick);
        }

        public static void NotifyHostLevelEnded(bool won)
        {
            if (!IsSessionActive || !IsInSyncedLevel || Transport == null || !Transport.IsHost)
                return;
            if (_levelEndedSynced)
                return;

            _levelEndedSynced = true;
            _clientHostPauseKeepaliveUntilTicks = -1.0;
            _clientHostInModalPause = false;
            LockstepClock.SetSessionPause(false);
            PauseSyncController.CancelCountdown();

            int tick = DXGame.Current?.IAIterationInt ?? 0;
            ModLogger.Info($"[CoopSessionManager] Host level ended (won={won}, tick={tick}) -> broadcasting PacketType.LevelEnded to clients.");
            Transport.Broadcast(SendChannel.ReliableCommand, PacketType.LevelEnded, w =>
            {
                w.Write(won);
                w.Write(tick);
            });
        }

        private static void OnClientLevelEndedReceived(bool won, int endTick)
        {
            if (_levelEndedSynced || GameBridge.IsLevelEnded())
                return;

            _levelEndedSynced = true;
            _clientHostPauseKeepaliveUntilTicks = -1.0;
            _clientHostInModalPause = false;
            _gateWaitStartTicks = -1.0;
            LockstepClock.SetSessionPause(false);
            PauseSyncController.CancelCountdown();

            ModLogger.Info($"[CoopSessionManager] Client received LevelEnded(won={won}, endTick={endTick}) from Host -> showing GameEnd modal.");
            IsReceivingRemoteLevelEnd = true;
            try
            {
                if (DXVision.GUI.DXModalScreen.IsInModal)
                    DXVision.GUI.DXModalScreen.CloseAll();
                GameBridge.ShowSyncedGameEnd(won);
            }
            finally
            {
                IsReceivingRemoteLevelEnd = false;
            }
        }

        /// <summary>
        /// Polls transport and flushes pending Client commands right before UpdateGameLogic chooses
        /// how many ticks to advance this frame, reducing Client->Host->Client input roundtrip lag.
        /// </summary>
        public static void PumpNetworkBeforeLogic()
        {
            if (!IsSessionActive || !IsInSyncedLevel || Transport == null) return;
            if (!Transport.IsHost)
                FlushOutgoingClientCommands();
            Transport.PollEvents();
            ProbeNetworkRtt();
        }

        /// <summary>
        /// Called synchronously right before a simulation tick starts advancing, so Host seals the
        /// turn at the exact tick boundary instead of 17ms early on a render frame.
        /// </summary>
        public static void OnSimulationTickStarting(int nextTick)
        {
            if (!IsSessionActive || !IsInSyncedLevel || Transport == null) return;
            if (Transport.IsHost)
                EmitHostTurns(nextTick);
        }

        /// <summary>
        /// Called synchronously after each single simulation tick finishes during UpdateGameLogic.
        /// Keeps incremental epoch hashing lockstep-aligned even when a slow render frame runs 2..8
        /// ticks to maintain 30Hz game speed.
        /// </summary>
        /// <summary>Lockstep ownership self-heal cadence (30Hz ticks); identical on every peer.</summary>
        private const int OwnershipAuditIntervalTicks = 30;

        public static void OnSimulationTickCompleted(int completedTick)
        {
            if (!IsSessionActive || !IsInSyncedLevel || Transport == null) return;

            if (Transport.IsHost && (LockstepClock.PausedBySession || Testing.DeterministicReplayVerifier.IsRunning))
                EmitHostTurns(completedTick);

            if (completedTick > 0)
            {
                if (IsMultiFactionActive)
                {
                    WonderCrowdfundManager.TickResearchProgress();
                    if ((completedTick % OwnershipAuditIntervalTicks) == 0
                        && !LockstepClock.LoadingLevel && !IsSnapshotReloadOrBarrierInProgress)
                    {
                        try { FactionOwnershipTracker.AuditAndHealUnownedEntities(completedTick); }
                        catch (Exception ex) { ModLogger.Warn($"[FactionOwnership] Ownership audit failed: {ex.Message}"); }
                    }
                }
                RunEpochHashAndChecksum(completedTick);
                if (Transport.IsHost)
                    FlushHostMidpointPacketsNow();
                if (IsSessionActive && IsInSyncedLevel && EnableAsyncPosAlign && !IsStrictMode
                    && !LockstepClock.LoadingLevel && !IsSnapshotReloadOrBarrierInProgress && !GameBridge.IsLevelEnded())
                {
                    if (EnableClientDirectZombieKill)
                        FlushPendingZombieKills();
                    if ((completedTick % FactionUnitPosSyncIntervalTicks) == 0)
                    {
                        if (IsControllerUnitPosSyncActive)
                            CaptureAndBroadcastMultiFactionUnitPositions(completedTick);
                        CaptureAndBroadcastHostBossFastSync(completedTick);
                    }
                }
            }
        }

        private static void FlushOutgoingClientCommands()
        {
            List<NetCommand> toSend = null;
            lock (_localOutgoingQueue)
            {
                if (_localOutgoingQueue.Count > 0)
                {
                    toSend = new List<NetCommand>(_localOutgoingQueue);
                    _localOutgoingQueue.Clear();
                }
            }

            if (toSend != null)
            {
                int clientTick = DXGame.Current?.IAIterationInt ?? 0;
                if (IsMultiFactionActive)
                {
                    bool localPaused = LockstepClock.PausedBySession || (DXGame.Current != null && DXGame.Current.Paused);
                    int symTick;
                    if (localPaused)
                    {
                        symTick = clientTick;
                    }
                    else
                    {
                        int symDelay = Math.Max(MinInputDelayTicks, Math.Min(MaxInputDelayTicks, InputDelayTicks));
                        int readyFloor = _networkGate != null ? _networkGate.ReadyThrough + 1 : clientTick + symDelay;
                        symTick = Math.Max(clientTick + symDelay, readyFloor);
                    }
                    foreach (var c in toSend)
                    {
                        if (localPaused || c.TargetSimTick < symTick)
                            c.TargetSimTick = symTick;
                    }
                    Transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.SymmetricTurnInput, w =>
                    {
                        w.Write((ushort)toSend.Count);
                        foreach (var c in toSend) c.WriteTo(w);
                        w.Write(clientTick);
                    });
                }
                else
                {
                    Transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.ClientInputReport, w =>
                    {
                        w.Write((ushort)toSend.Count);
                        foreach (var c in toSend) c.WriteTo(w);
                        w.Write(clientTick);
                    });
                }
            }
        }

        private static int CompareSymmetricTurnCommand(NetCommand a, NetCommand b)
        {
            if (ReferenceEquals(a, b)) return 0;
            if (a == null) return -1;
            if (b == null) return 1;
            int t = a.TargetSimTick.CompareTo(b.TargetSimTick);
            if (t != 0) return t;
            int s = a.EffectiveSenderPlayerId.CompareTo(b.EffectiveSenderPlayerId);
            if (s != 0) return s;
            int p = a.PlayerId.CompareTo(b.PlayerId);
            if (p != 0) return p;
            return a.TraceId.CompareTo(b.TraceId);
        }

        private static bool CanDrainAllSymmetricAtPausedTick(int curSim, int pauseBoundaryTick)
        {
            if (!LockstepClock.PausedBySession)
                return false;
            if (curSim > pauseBoundaryTick || _hostLastBroadcastTargetTick > pauseBoundaryTick)
                return false;

            foreach (var p in GetEffectivePeers())
            {
                if (p.PlayerId == 1) continue;
                if (_peerLastSimTick.TryGetValue(p.PlayerId, out int peerTick) && peerTick > pauseBoundaryTick)
                    return false;
            }
            return true;
        }

        /// <summary>
        /// During a deterministic Mayor selection modal (where both peers freeze at the exact Mayor
        /// trigger tick while PausedBySession == false), flush ONLY MayorVoteOrSelect commands at
        /// cur so both peers apply the pick and close OMayorSelectionWindow immediately, while keeping
        /// regular gameplay commands buffered until the modal closes.
        /// </summary>
        private static void BroadcastMayorModalTurnIfAny(int cur)
        {
            List<NetCommand> mayorCmds = null;
            lock (_hostTurnBuffer)
            {
                for (int i = 0; i < _hostTurnBuffer.Count; i++)
                {
                    var c = _hostTurnBuffer[i];
                    if (c != null && c.Type == NetCommandType.MayorVoteOrSelect)
                    {
                        (mayorCmds ?? (mayorCmds = new List<NetCommand>(2))).Add(c);
                        _hostTurnBuffer.RemoveAt(i--);
                    }
                }
            }

            if (IsMultiFactionActive)
            {
                lock (_hostSymmetricQueue)
                {
                    var emptyKeys = new List<int>();
                    foreach (var kv in _hostSymmetricQueue)
                    {
                        var list = kv.Value;
                        for (int i = 0; i < list.Count; i++)
                        {
                            var c = list[i];
                            if (c != null && c.Type == NetCommandType.MayorVoteOrSelect)
                            {
                                (mayorCmds ?? (mayorCmds = new List<NetCommand>(2))).Add(c);
                                list.RemoveAt(i--);
                            }
                        }
                        if (list.Count == 0)
                            emptyKeys.Add(kv.Key);
                    }
                    for (int i = 0; i < emptyKeys.Count; i++)
                        _hostSymmetricQueue.Remove(emptyKeys[i]);
                }
            }

            if (mayorCmds == null || mayorCmds.Count == 0)
                return;

            foreach (var c in mayorCmds) c.TargetSimTick = cur;
            if (IsMultiFactionActive && mayorCmds.Count > 1)
                mayorCmds.Sort(CompareSymmetricTurnCommand);

            lock (_pendingTurnCommands)
            {
                if (!_pendingTurnCommands.TryGetValue(cur, out var slot))
                    _pendingTurnCommands[cur] = slot = new List<NetCommand>();
                slot.AddRange(mayorCmds);
            }

            _networkGate.MarkReady(cur);

            EmitSerializedHostTurnBroadcast(cur, mayorCmds);
        }

        private static void EmitHostTurns(int cur)
        {
            if (!Transport.IsHost || _levelEndedSynced || GameBridge.IsLevelEnded()) return;

            bool sessionPaused = LockstepClock.PausedBySession;
            bool engineModalPaused = !sessionPaused && DXGame.Current != null && DXGame.Current.Paused;
            // Keep the seal alive through cur == sealedTick: OnSimulationTickStarting(T) runs BEFORE
            // FlushDueTurnCommands(T) executes the SetPaused(true) stamped at T, so clearing the seal
            // at cur == T would let this call broadcast fill turns up to T+delay. The host would then
            // pause with _hostLastBroadcastTargetTick > pausedTick+1 and the later SetPaused(false)
            // (stamped at that target tick) could never be flushed while paused -> resume deadlock.
            if (sessionPaused || (_hostSealedPauseAtTick >= 0 && cur > _hostSealedPauseAtTick))
                _hostSealedPauseAtTick = -1;

            if (engineModalPaused)
            {
                // Non-session engine/modal pause (e.g. Campaign mission briefing dialog at tick=0,
                // tutorial popup, or Mayor selection): Client already received ReadyThrough up to
                // _hostLastBroadcastTargetTick and may advance to ReadyThrough+1 if its local modal
                // closes earlier. Never stamp regular gameplay commands at cur < _hostLastBroadcastTargetTick;
                // hold them until Host exits the modal, except MayorVoteOrSelect when choosing a Mayor.
                if (GameBridge.IsChoosingMayor())
                    BroadcastMayorModalTurnIfAny(cur);
                return;
            }

            if (sessionPaused)
            {
                int pauseTargetTick = Math.Max(cur, _hostLastBroadcastTargetTick);
                bool canDrainAllSymAtPause = CanDrainAllSymmetricAtPausedTick(cur, pauseTargetTick);
                bool hasPausedTurn = false;
                lock (_hostTurnBuffer) hasPausedTurn = _hostTurnBuffer.Count > 0;
                if (!hasPausedTurn && IsMultiFactionActive)
                {
                    lock (_hostSymmetricQueue)
                    {
                        if (_hostSymmetricQueue.Count > 0)
                        {
                            if (canDrainAllSymAtPause)
                            {
                                hasPausedTurn = true;
                            }
                            else
                            {
                                foreach (var kv in _hostSymmetricQueue)
                                {
                                    if (kv.Key <= pauseTargetTick)
                                        hasPausedTurn = true;
                                    break;
                                }
                            }
                        }
                    }
                }
                if (!hasPausedTurn) return;
                if (pauseTargetTick > _hostLastBroadcastTargetTick)
                    _hostLastBroadcastTargetTick = pauseTargetTick;
                BroadcastHostTurn(pauseTargetTick, drainBuffer: true, drainAllSymmetricAtPause: canDrainAllSymAtPause);
                return;
            }

            // Once a SetPaused(true) turn has been broadcast at _hostSealedPauseAtTick, do not advance
            // _hostLastBroadcastTargetTick past _hostSealedPauseAtTick while cur steps up to it (1-2 ticks),
            // so both peers enter PausedBySession with cur == _hostLastBroadcastTargetTick.
            if (_hostSealedPauseAtTick >= 0 && cur <= _hostSealedPauseAtTick)
                return;

            bool hasTurn = false;
            lock (_hostTurnBuffer) hasTurn = _hostTurnBuffer.Count > 0;
            if (!hasTurn && IsMultiFactionActive)
            {
                lock (_hostSymmetricQueue)
                {
                    if (_hostSymmetricQueue.Count > 0)
                        hasTurn = true;
                }
            }

            if (cur <= _hostLastBroadcastSimTick && !hasTurn)
                return;
            if (cur > _hostLastBroadcastSimTick)
                _hostLastBroadcastSimTick = cur;

            int delay = Math.Max(MinInputDelayTicks, Math.Min(MaxInputDelayTicks, InputDelayTicks));
            int desiredTarget = cur + delay;
            if (!hasTurn && desiredTarget <= _hostLastBroadcastTargetTick)
                return;

            int targetTick = desiredTarget > _hostLastBroadcastTargetTick
                ? desiredTarget
                : _hostLastBroadcastTargetTick + 1;

            if (_hostLastBroadcastTargetTick >= 0)
            {
                for (int fillTick = _hostLastBroadcastTargetTick + 1; fillTick < targetTick; fillTick++)
                {
                    BroadcastHostTurn(fillTick, drainBuffer: false);
                }
            }
            if (targetTick > _hostLastBroadcastTargetTick)
                _hostLastBroadcastTargetTick = targetTick;

            BroadcastHostTurn(targetTick, drainBuffer: true);
        }

        private static void BroadcastHostTurn(int targetTick, bool drainBuffer, bool drainAllSymmetricAtPause = false)
        {
            List<NetCommand> turnCmds = null;
            if (drainBuffer)
            {
                lock (_hostTurnBuffer)
                {
                    if (_hostTurnBuffer.Count > 0)
                    {
                        turnCmds = new List<NetCommand>(_hostTurnBuffer);
                        _hostTurnBuffer.Clear();
                    }
                }
            }

            if (IsMultiFactionActive)
            {
                lock (_hostSymmetricQueue)
                {
                    if (_hostSymmetricQueue.Count > 0)
                    {
                        if (drainBuffer && drainAllSymmetricAtPause)
                        {
                            foreach (var kv in _hostSymmetricQueue)
                                (turnCmds ?? (turnCmds = new List<NetCommand>())).AddRange(kv.Value);
                            _hostSymmetricQueue.Clear();
                        }
                        else
                        {
                            var dueKeys = new List<int>();
                            foreach (var kv in _hostSymmetricQueue)
                            {
                                if (kv.Key <= targetTick)
                                {
                                    (turnCmds ?? (turnCmds = new List<NetCommand>())).AddRange(kv.Value);
                                    dueKeys.Add(kv.Key);
                                }
                            }
                            for (int i = 0; i < dueKeys.Count; i++)
                                _hostSymmetricQueue.Remove(dueKeys[i]);
                        }
                    }
                }
            }

            if (turnCmds != null)
            {
                foreach (var c in turnCmds) c.TargetSimTick = targetTick;
                if (IsMultiFactionActive && turnCmds.Count > 1)
                    turnCmds.Sort(CompareSymmetricTurnCommand);

                if (!LockstepClock.PausedBySession)
                {
                    bool? lastPauseCmd = null;
                    for (int i = 0; i < turnCmds.Count; i++)
                    {
                        var tc = turnCmds[i];
                        if (tc != null && tc.Type == NetCommandType.SetPaused)
                            lastPauseCmd = tc.TargetPausedState;
                    }
                    if (lastPauseCmd == true)
                        _hostSealedPauseAtTick = targetTick;
                    else if (lastPauseCmd == false)
                        _hostSealedPauseAtTick = -1;
                }

                // Append in broadcast batch order without re-sorting across earlier batches at the
                // same paused tick, so consecutive pause-time broadcasts execute in identical FIFO
                // order whether a peer drained them per-frame or caught up across multiple batches.
                lock (_pendingTurnCommands)
                {
                    if (!_pendingTurnCommands.TryGetValue(targetTick, out var slot))
                        _pendingTurnCommands[targetTick] = slot = new List<NetCommand>();
                    slot.AddRange(turnCmds);
                }
            }

            _networkGate.MarkReady(targetTick);

            EmitSerializedHostTurnBroadcast(targetTick, turnCmds);
        }

        private static void EmitSerializedHostTurnBroadcast(int targetTick, List<NetCommand> turnCmds)
        {
            int seq = ++_hostTurnSeq;
            byte[] payload;
            using (var ms = new MemoryStream(turnCmds != null ? (16 + turnCmds.Count * 32) : 16))
            using (var bw = new BinaryWriter(ms))
            {
                bw.Write(targetTick);
                bw.Write((ushort)(turnCmds?.Count ?? 0));
                if (turnCmds != null)
                {
                    for (int i = 0; i < turnCmds.Count; i++)
                        turnCmds[i].WriteTo(bw);
                }
                bw.Write(seq);
                bw.Flush();
                payload = ms.ToArray();
            }

            _hostTurnHistoryRing[seq % HostTurnHistoryRingSize] = new HostTurnHistorySlot
            {
                Seq = seq,
                Payload = payload
            };

            Transport.Broadcast(SendChannel.ReliableCommand, PacketType.TurnInputBroadcast, w =>
            {
                w.Write(payload, 0, payload.Length);
            });
        }

        private static void ApplyAuthorizedClientTurn(int targetTick, List<NetCommand> cmds)
        {
            if (cmds != null && cmds.Count > 0)
            {
                // Host already sorted each TurnInputBroadcast batch deterministically;
                // preserve FIFO batch arrival order across multiple pause-time broadcasts at targetTick.
                lock (_pendingTurnCommands)
                {
                    if (!_pendingTurnCommands.TryGetValue(targetTick, out var slot))
                        _pendingTurnCommands[targetTick] = slot = new List<NetCommand>();
                    slot.AddRange(cmds);
                }
            }

            _networkGate.MarkReady(targetTick);
            if (targetTick > _clientHostPausedTick)
                _clientHostPauseKeepaliveUntilTicks = -1.0;

            if (cmds != null && cmds.Exists(c => c.Type == NetCommandType.MayorVoteOrSelect))
            {
                Patches.MayorSyncPatch.NotifyRemoteMayorCommitted(GameBridge.GetLevelCollectionCount("MayorStates"));
                Patches.MayorSyncPatch.CloseActiveMayorWindow();
            }
        }

        private static void MaybeRequestMissingTurnGap(bool force = false)
        {
            if (Transport == null || Transport.IsHost || !IsSessionActive || !IsInSyncedLevel)
                return;
            if (_clientOutOfOrderTurns.Count == 0)
                return;

            double now = DXHelper_Environment.Ticks;
            if (!force && now >= _lastTurnGapRequestTicks && (now - _lastTurnGapRequestTicks) < 220.0)
                return;
            _lastTurnGapRequestTicks = now;

            int firstBufferedSeq = 0;
            foreach (var k in _clientOutOfOrderTurns.Keys)
            {
                firstBufferedSeq = k;
                break;
            }
            if (firstBufferedSeq <= _clientExpectedTurnSeq)
                return;

            int fromSeq = _clientExpectedTurnSeq;
            int toSeq = Math.Min(firstBufferedSeq - 1, fromSeq + 127);
            ModLogger.Warn($"[TurnGapRecovery] Requesting missing TurnInputBroadcast seq #{fromSeq}..#{toSeq} from Host (bufferedHead=#{firstBufferedSeq}).");
            Transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.TurnInputGapRequest, w =>
            {
                w.Write(fromSeq);
                w.Write(toSeq);
            });
        }

        public static double ComputeEstimatedActualDelayMs(double linkRttMs, int inputDelayTicks, int remoteClientCount)
        {
            if (linkRttMs < 0.0 || double.IsNaN(linkRttMs) || double.IsInfinity(linkRttMs))
                return -1.0;
            double inputDelayMs = Math.Max(MinInputDelayTicks, inputDelayTicks) * LockstepClock.MsPerLogicTick;
            double halfTickAlignMs = LockstepClock.MsPerLogicTick * 0.5;
            double multiPeerOverheadMs = remoteClientCount > 1 ? (remoteClientCount - 1) * 12.0 : 0.0;
            return linkRttMs + inputDelayMs + halfTickAlignMs + multiPeerOverheadMs;
        }

        public static double GetLocalEffectiveRttToHostMs()
        {
            if (!IsSessionActive || Transport == null) return -1.0;
            if (Transport.IsHost) return 0.0;
            if (IsFastLocalPath) return 0.0;
            if (Transport is ITransportDiagnostics diag && diag.TryGetPeerDiagnostics(1, out var pDiag) && pDiag.IsDirectUdp && pDiag.DirectRttMs > 0.0)
                return pDiag.DirectRttMs;
            if (LocalRttToHostMs >= 0.0)
                return LocalRttToHostMs;
            return CurrentSmoothedRttMs > 0.0 ? CurrentSmoothedRttMs : -1.0;
        }

        private static string FormatCompactPeerLabel(byte transportPid)
        {
            if (transportPid == 1) return "房主P1";
            byte slot = GetFactionSlotForTransportId(transportPid);
            string name = null;
            var peers = GetEffectivePeers();
            for (int i = 0; i < peers.Count; i++)
            {
                if (peers[i] != null && peers[i].PlayerId == transportPid)
                {
                    name = peers[i].PlayerName;
                    break;
                }
            }
            if (!string.IsNullOrEmpty(name))
            {
                int hashIdx = name.IndexOf('#');
                if (hashIdx > 0) name = name.Substring(0, hashIdx);
                name = name.Trim();
                if (name.Length > 5) name = name.Substring(0, 5);
                if (name.Length > 0)
                    return $"P{slot}({name})";
            }
            return $"P{slot}";
        }

        private static void ComputeHostRoomBottleneck(out byte bottleneckPid, out byte bottleneckKind)
        {
            bottleneckPid = 0;
            bottleneckKind = BottleneckKind_None;
            if (!IsSessionActive || !IsInSyncedLevel || Transport == null || !Transport.IsHost)
                return;
            if (LockstepClock.PausedBySession || (DXGame.Current != null && DXGame.Current.Paused))
                return;
            if (DeterministicSandboxPatches.SecondsSinceLastSimPauseOrLoad < 1.5)
                return;

            double gameSpeed = DXGame.Current?.GameSpeed ?? 1.0;
            double targetTps = 30.0 * Math.Max(0.1, gameSpeed);
            DeterministicSandboxPatches.GetPerfMetrics(out double hostMspt, out double hostTps);
            if (targetTps <= 0.1 || hostTps >= targetTps * 0.90)
                return;

            double tickBudgetMs = 1000.0 / Math.Max(1.0, targetTps);
            double hostFrameMs = DeterministicSandboxPatches.DiagAvgFrameMs;

            GetHostPaceAdjustment(out double paceMult, out int maxTicks);
            if ((paceMult > 1.04 || maxTicks == 0)
                && TryGetSlowestClientLagInfo(out byte slowPid, out int netLag, out _, out double sampleAgeMs, out double slowPeerMspt))
            {
                double peerRtt = IsFastLocalPath ? 0.0 : Math.Max(0.0, ResolveHostSidePeerRtt(slowPid, DXHelper_Environment.Ticks));
                if (sampleAgeMs >= 900.0 || (peerRtt >= 110.0 && netLag <= 3 && slowPeerMspt < tickBudgetMs * 0.78))
                {
                    bottleneckPid = slowPid;
                    bottleneckKind = BottleneckKind_Network;
                    return;
                }

                _peerSmoothedFrameMs.TryGetValue(slowPid, out double peerFrameMs);
                double peerMaxTicksPerFrame = gameSpeed > 1.05 ? Math.Max(2.0, Math.Ceiling(gameSpeed)) : 2.0;
                bottleneckPid = slowPid;
                bottleneckKind = (slowPeerMspt > 0.5 && slowPeerMspt < tickBudgetMs * 0.72 && (peerFrameMs / peerMaxTicksPerFrame) > tickBudgetMs * 1.08)
                    ? BottleneckKind_FrameRate
                    : BottleneckKind_Compute;
                return;
            }

            if (hostMspt >= tickBudgetMs * 0.80)
            {
                bottleneckPid = 1;
                bottleneckKind = BottleneckKind_Compute;
                return;
            }

            double hostMaxTicksPerFrame = gameSpeed > 1.05 ? Math.Max(2.0, Math.Ceiling(gameSpeed)) : 2.0;
            if ((hostFrameMs / hostMaxTicksPerFrame) > tickBudgetMs * 1.08 && hostMspt < tickBudgetMs * 0.78)
            {
                bottleneckPid = 1;
                bottleneckKind = BottleneckKind_FrameRate;
                return;
            }

            if (CurrentSmoothedRttMs >= 100.0)
            {
                bottleneckPid = 0;
                bottleneckKind = BottleneckKind_Network;
                return;
            }

            bottleneckPid = 1;
            bottleneckKind = BottleneckKind_Compute;
        }

        public static string ClassifyTpsBottleneck(double mspt, double tps, double targetTps, double avgFrameMs)
        {
            if (targetTps <= 0.1 || tps >= targetTps * 0.90)
                return string.Empty;
            if (DeterministicSandboxPatches.SecondsSinceLastSimPauseOrLoad < 1.5)
                return string.Empty;

            double tickBudgetMs = 1000.0 / Math.Max(1.0, targetTps);
            double localSpeed = DXGame.Current?.GameSpeed ?? 1.0;
            double localMaxTicksPerFrame = localSpeed > 1.05 ? Math.Max(2.0, Math.Ceiling(localSpeed)) : 2.0;

            if (!IsSessionActive || !IsInSyncedLevel || Transport == null)
            {
                if (mspt < tickBudgetMs * 0.72 && (avgFrameMs / localMaxTicksPerFrame) > tickBudgetMs * 1.08)
                    return "帧率限速";
                return "本机算力";
            }

            if (Transport.IsHost)
            {
                ComputeHostRoomBottleneck(out byte bPid, out byte bKind);
                if (bKind == BottleneckKind_None)
                    return string.Empty;
                if (bKind == BottleneckKind_Network)
                    return bPid > 1 ? $"网络:{FormatCompactPeerLabel(bPid)}" : "网络抖动";
                if (bPid == 1)
                    return bKind == BottleneckKind_FrameRate ? "本机帧率限速" : "本机算力";
                string pLabel = FormatCompactPeerLabel(bPid);
                return bKind == BottleneckKind_FrameRate ? $"受限:{pLabel}帧率" : $"受限:{pLabel}";
            }

            // Client side: check local overload first, then Host-reported room bottleneck, then network.
            if (mspt >= tickBudgetMs * 0.85)
                return "本机算力";

            if (_syncedRoomBottleneckKind != BottleneckKind_None)
            {
                byte bPid = _syncedRoomBottleneckPid;
                byte bKind = _syncedRoomBottleneckKind;
                if (bKind == BottleneckKind_Network)
                    return bPid == Transport.LocalPlayerId ? "本机网络抖动" : "网络抖动";
                if (bPid == Transport.LocalPlayerId)
                    return bKind == BottleneckKind_FrameRate ? "本机帧率限速" : "本机算力";
                if (bPid == 1)
                    return bKind == BottleneckKind_FrameRate ? "受限:房主帧率" : "受限:房主算力";
                if (bPid > 1)
                {
                    string allyLabel = FormatCompactPeerLabel(bPid);
                    return bKind == BottleneckKind_FrameRate ? $"受限:{allyLabel}帧率" : $"受限:{allyLabel}";
                }
            }

            if (mspt < tickBudgetMs * 0.72 && (avgFrameMs / localMaxTicksPerFrame) > tickBudgetMs * 1.12)
            {
                long gateBlockTs = Volatile.Read(ref DeterministicSandboxPatches.LastClientNetGateBlockTs);
                double sinceGateMs = gateBlockTs > 0L
                    ? (Stopwatch.GetTimestamp() - gateBlockTs) * 1000.0 / Stopwatch.Frequency
                    : 99999.0;
                if (sinceGateMs > 800.0)
                    return "本机帧率限速";
            }

            double localRtt = GetLocalEffectiveRttToHostMs();
            double roomRtt = Math.Max(localRtt, CurrentSmoothedRttMs);
            if (roomRtt >= 110.0)
                return "网络抖动";

            return "受限:房主/队友";
        }

        private static string ResolveHostSidePeerPath(byte peerId)
        {
            if (Transport is ITransportDiagnostics diag && diag.TryGetPeerDiagnostics(peerId, out var pDiag) && !string.IsNullOrEmpty(pDiag.PathSummary))
                return pDiag.PathSummary;
            return IsLocalLoopbackSession ? "Local Loopback (127.0.0.1)" : "Steam P2P";
        }

        private static double ResolveHostSidePeerRtt(byte peerId, double now)
        {
            if (Transport is ITransportDiagnostics diag && diag.TryGetPeerDiagnostics(peerId, out var pDiag)
                && pDiag.IsDirectUdp && pDiag.DirectRttMs > 0.0)
            {
                return pDiag.DirectRttMs;
            }
            if (_peerSmoothedRttMs.TryGetValue(peerId, out double rtt)
                && _peerRttSampleTicks.TryGetValue(peerId, out double sampleTs)
                && (now - sampleTs <= RttStalePeerMs || now < sampleTs))
            {
                return rtt;
            }
            return -1.0;
        }

        private static List<RoomPeerLinkSnapshot> RefreshHostPeerLinkSnapshots()
        {
            var peers = GetEffectivePeers();
            var remotePeers = new List<PeerInfo>(2);
            for (int i = 0; i < peers.Count; i++)
            {
                if (peers[i] != null && peers[i].PlayerId != 1)
                    remotePeers.Add(peers[i]);
            }
            remotePeers.Sort((a, b) => a.PlayerId.CompareTo(b.PlayerId));

            double now = DXHelper_Environment.Ticks;
            int clientCount = remotePeers.Count;
            var result = new List<RoomPeerLinkSnapshot>(clientCount);
            _syncedRoomPeerLinks.Clear();

            for (int i = 0; i < remotePeers.Count; i++)
            {
                var p = remotePeers[i];
                string path = ResolveHostSidePeerPath(p.PlayerId);
                string bulkPath = null;
                uint bulkKbps = 0;
                if (Transport is ITransportDiagnostics bDiag && bDiag.TryGetPeerDiagnostics(p.PlayerId, out var bpDiag))
                {
                    bulkPath = bpDiag.BulkPathSummary;
                    bulkKbps = bpDiag.BulkKbps;
                }
                double rawRtt = IsFastLocalPath ? 0.0 : ResolveHostSidePeerRtt(p.PlayerId, now);
                double est = ComputeEstimatedActualDelayMs(rawRtt, InputDelayTicks, clientCount);
                var snap = new RoomPeerLinkSnapshot
                {
                    PlayerId = p.PlayerId,
                    PlayerName = p.PlayerName ?? $"P{p.PlayerId}",
                    PathSummary = path,
                    BulkPathSummary = bulkPath,
                    BulkKbps = bulkKbps,
                    RawRttMs = rawRtt,
                    EstimatedActualDelayMs = est
                };
                _syncedRoomPeerLinks[p.PlayerId] = snap;
                result.Add(snap);
            }
            return result;
        }

        public static List<RoomPeerLinkSnapshot> GetRoomPeerConnectionSnapshots()
        {
            if (!IsSessionActive || Transport == null)
                return new List<RoomPeerLinkSnapshot>();

            if (Transport.IsHost)
                return RefreshHostPeerLinkSnapshots();

            var peers = GetEffectivePeers();
            var remotePeers = new List<PeerInfo>(2);
            for (int i = 0; i < peers.Count; i++)
            {
                if (peers[i] != null && peers[i].PlayerId != 1)
                    remotePeers.Add(peers[i]);
            }
            remotePeers.Sort((a, b) => a.PlayerId.CompareTo(b.PlayerId));

            int clientCount = remotePeers.Count;
            var result = new List<RoomPeerLinkSnapshot>(clientCount);
            byte localId = Transport.LocalPlayerId;
            for (int i = 0; i < remotePeers.Count; i++)
            {
                var p = remotePeers[i];
                _syncedRoomPeerLinks.TryGetValue(p.PlayerId, out var cached);

                string path = cached?.PathSummary;
                double rawRtt = cached != null ? cached.RawRttMs : -1.0;

                if (p.PlayerId == localId && Transport is ITransportDiagnostics diag && diag.TryGetPeerDiagnostics(1, out var localDiag))
                {
                    if (!string.IsNullOrEmpty(localDiag.PathSummary))
                        path = localDiag.PathSummary;
                    if (localDiag.IsDirectUdp && localDiag.DirectRttMs > 0.0)
                        rawRtt = localDiag.DirectRttMs;
                }
                if (string.IsNullOrEmpty(path))
                    path = IsLocalLoopbackSession ? "Local Loopback (127.0.0.1)" : "Steam Connecting";

                double est = ComputeEstimatedActualDelayMs(rawRtt, InputDelayTicks, clientCount);
                result.Add(new RoomPeerLinkSnapshot
                {
                    PlayerId = p.PlayerId,
                    PlayerName = p.PlayerName ?? $"P{p.PlayerId}",
                    PathSummary = path,
                    BulkPathSummary = cached?.BulkPathSummary,
                    BulkKbps = cached != null ? cached.BulkKbps : 0,
                    RawRttMs = rawRtt,
                    EstimatedActualDelayMs = est
                });
            }
            return result;
        }

        private static void ProbeNetworkRtt()
        {
            if (Transport == null || !Transport.IsHost || !HasJoinedClient) return;
            if (LockstepClock.LoadingLevel) return;
            bool inSyncedGame = IsInSyncedLevel && GameBridge.CurrentLevelState != null;
            bool inLobby = RoomPhase == LobbyRoomPhase.InLobby || RoomPhase == LobbyRoomPhase.HostSelectingMenu;
            if (!inSyncedGame && !inLobby) return;

            double now = DXHelper_Environment.Ticks;
            if (now - _lastRttProbeTicks < RttProbeIntervalMs && now >= _lastRttProbeTicks)
                return;

            _lastRttProbeTicks = now;
            uint seq = ++_rttPingSeq;
            long timestamp = Stopwatch.GetTimestamp();
            float hostSmoothedRtt = IsFastLocalPath ? 0f : (float)CurrentSmoothedRttMs;
            var linkSnapshots = RefreshHostPeerLinkSnapshots();
            ComputeHostRoomBottleneck(out byte roomBotPid, out byte roomBotKind);
            Transport.Broadcast(SendChannel.UnreliableSequenced, PacketType.RttPing, w =>
            {
                w.Write(seq);
                w.Write(timestamp);
                w.Write(hostSmoothedRtt);
                w.Write((byte)InputDelayTicks);
                w.Write((byte)linkSnapshots.Count);
                for (int i = 0; i < linkSnapshots.Count; i++)
                {
                    var s = linkSnapshots[i];
                    w.Write(s.PlayerId);
                    w.Write(s.PathSummary ?? string.Empty);
                    w.Write((float)s.RawRttMs);
                }
                w.Write((byte)linkSnapshots.Count);
                for (int i = 0; i < linkSnapshots.Count; i++)
                {
                    var s = linkSnapshots[i];
                    w.Write(s.PlayerId);
                    w.Write(s.BulkPathSummary ?? string.Empty);
                    w.Write(s.BulkKbps);
                }
                w.Write(roomBotPid);
                w.Write(roomBotKind);
            });
        }

        private static void UpdateAdaptiveInputDelay()
        {
            if (Transport == null || !Transport.IsHost) return;

            double now = DXHelper_Environment.Ticks;
            double maxMainRtt = -1.0;
            double maxEffectiveDelayRtt = -1.0;
            var diag = Transport as ITransportDiagnostics;

            foreach (var p in GetEffectivePeers())
            {
                if (p.PlayerId == 1) continue;
                double mainRtt = -1.0;
                if (_peerSmoothedRttMs.TryGetValue(p.PlayerId, out double rtt)
                    && _peerRttSampleTicks.TryGetValue(p.PlayerId, out double sampleTs)
                    && (now - sampleTs <= RttStalePeerMs || now < sampleTs))
                {
                    mainRtt = rtt;
                    if (rtt > maxMainRtt) maxMainRtt = rtt;
                }

                double peerDelayRtt = mainRtt;
                if (diag != null && diag.TryGetPeerDiagnostics(p.PlayerId, out var pDiag)
                    && pDiag.IsDirectUdp && pDiag.DirectRttMs > 0.0)
                {
                    // Keep sub-15ms physical LAN at 1 tick (ignoring single-frame PollEvents jitter <= 65ms),
                    // while still honoring genuine ReliableCommand/TCP congestion (> DirectRttMs + 65ms).
                    peerDelayRtt = pDiag.DirectRttMs <= 15.0
                        ? pDiag.DirectRttMs
                        : Math.Max(pDiag.DirectRttMs, mainRtt > 0.0 ? Math.Min(mainRtt, pDiag.DirectRttMs + 28.0) : pDiag.DirectRttMs);
                    if (mainRtt > pDiag.DirectRttMs + 65.0)
                        peerDelayRtt = Math.Max(peerDelayRtt, mainRtt - 35.0);
                }
                if (peerDelayRtt > maxEffectiveDelayRtt)
                    maxEffectiveDelayRtt = peerDelayRtt;
            }

            if (maxMainRtt < 0.0 && maxEffectiveDelayRtt < 0.0)
            {
                CurrentSmoothedRttMs = 0.0;
                return;
            }

            double effectiveDelayRtt = maxEffectiveDelayRtt >= 0.0 ? maxEffectiveDelayRtt : maxMainRtt;
            bool fastLocal = IsFastLocalPath;
            CurrentSmoothedRttMs = fastLocal
                ? 0.0
                : (maxMainRtt >= 0.0 ? maxMainRtt : effectiveDelayRtt);

            int cur = InputDelayTicks;
            int desired = cur;
            if (fastLocal) desired = MinInputDelayTicks;
            else if (effectiveDelayRtt > 145.0) desired = 4;
            else if (effectiveDelayRtt > 100.0) desired = (cur == 4 && effectiveDelayRtt >= 122.0) ? 4 : 3;
            else if (effectiveDelayRtt > 64.0) desired = (cur >= 3 && effectiveDelayRtt >= 82.0) ? 3 : 2;
            else if (cur == 2 && effectiveDelayRtt >= 50.0) desired = 2;
            else desired = 1;

            // Test-only override: loopback is always "fast local" (delay 1), so cross-machine
            // delays of 2..4 ticks cannot otherwise be exercised by automated runs.
            if (ForcedInputDelayTicks > 0) desired = ForcedInputDelayTicks;

            desired = Math.Max(MinInputDelayTicks, Math.Min(MaxInputDelayTicks, desired));
            if (desired == cur) return;
            if (now - _lastDelayAdjustTicks < DelayAdjustCooldownMs && now >= _lastDelayAdjustTicks)
                return;

            _lastDelayAdjustTicks = now;
            InputDelayTicks = desired;
            ModLogger.Info($"[AdaptiveDelay] InputDelayTicks {cur} -> {desired} (delayRtt={effectiveDelayRtt:F1}ms, mainRtt={CurrentSmoothedRttMs:F1}ms)");
        }

        private static void UpdatePeerSimTick(byte peerId, int simTick)
        {
            if (peerId == 0 || peerId == 1 || simTick < 0) return;
            if (_peerLastSimTick.TryGetValue(peerId, out int prevTick) && simTick < prevTick)
            {
                // Ignore stale out-of-order UDP RttPong samples, unless a snapshot reload reset tick downward.
                if (prevTick - simTick < 300) return;
            }
            _peerLastSimTick[peerId] = simTick;
            _peerLastSimTickWallMs[peerId] = DXHelper_Environment.Ticks;
        }

        private static bool TryGetSlowestClientLagInfo(
            out byte slowestPlayerId,
            out int maxNetLagTicks,
            out int maxRawLagTicks,
            out double slowestSampleAgeMs,
            out double slowestPeerMsptMs,
            bool includeStale = false)
        {
            slowestPlayerId = 0;
            maxNetLagTicks = 0;
            maxRawLagTicks = 0;
            slowestSampleAgeMs = double.MaxValue;
            slowestPeerMsptMs = 0.0;
            if (!IsSessionActive || !IsInSyncedLevel || Transport == null || !Transport.IsHost)
                return false;

            int hostTick = DXGame.Current?.IAIterationInt ?? 0;
            double now = DXHelper_Environment.Ticks;
            bool found = false;

            DeterministicSandboxPatches.GetPerfMetrics(out double hostMspt, out double hostTps);
            double gameSpeed = DXGame.Current?.GameSpeed ?? 1.0;
            double effTickMs = hostTps > 4.0
                ? (1000.0 / hostTps)
                : Math.Max(LockstepClock.MsPerLogicTick / Math.Max(0.1, gameSpeed), hostMspt);
            effTickMs = Math.Max(16.0, Math.Min(120.0, effTickMs));

            foreach (var p in GetEffectivePeers())
            {
                if (p.PlayerId == 1) continue;
                if (_peerLastSimTick.TryGetValue(p.PlayerId, out int peerTick)
                    && _peerLastSimTickWallMs.TryGetValue(p.PlayerId, out double sampleTs)
                    && now >= sampleTs)
                {
                    double ageMs = now - sampleTs;
                    if (!includeStale && ageMs > ClientLagStaleMs)
                        continue;

                    int rawLag = Math.Max(0, hostTick - peerTick);
                    double peerRttMs = IsFastLocalPath ? 0.0 : Math.Max(0.0, ResolveHostSidePeerRtt(p.PlayerId, now));
                    int transitTicks = (int)Math.Round((peerRttMs + Math.Min(ageMs, 65.0)) / effTickMs);
                    transitTicks = Math.Max(0, Math.Min(8, transitTicks));
                    int preSyncCushion = (EnableAsyncPosAlign && !IsStrictMode) ? Math.Min(4, InputDelayTicks + 1) : 0;
                    int netLag = Math.Max(0, rawLag - transitTicks - preSyncCushion);
                    _peerSmoothedMsptMs.TryGetValue(p.PlayerId, out double peerMspt);

                    bool isSlower = !found
                        || netLag > maxNetLagTicks
                        || (netLag == maxNetLagTicks && peerMspt > slowestPeerMsptMs + 1.0)
                        || (netLag == maxNetLagTicks && Math.Abs(peerMspt - slowestPeerMsptMs) <= 1.0 && rawLag > maxRawLagTicks);
                    if (isSlower)
                    {
                        slowestPlayerId = p.PlayerId;
                        maxNetLagTicks = netLag;
                        maxRawLagTicks = rawLag;
                        slowestSampleAgeMs = ageMs;
                        slowestPeerMsptMs = peerMspt;
                        found = true;
                    }
                }
            }
            return found;
        }

        /// <summary>
        /// Backpressure for Host tick pacing driven by net compute backlog (after subtracting normal
        /// per-peer RTT + report transit ticks) and smoothed Client MSPT rate matching, avoiding false
        /// slowdowns on Virtual LAN / WAN links and eliminating sawtooth 9t hard-stop stalls.
        /// </summary>
        internal static void GetHostPaceAdjustment(out double paceMultiplier, out int maxTicks)
        {
            paceMultiplier = 1.0;
            double gameSpeed = DXGame.Current?.GameSpeed ?? 1.0;
            int speedCeil = gameSpeed > 1.05 ? Math.Max(2, (int)Math.Ceiling(gameSpeed)) : 1;
            maxTicks = speedCeil > 1 ? Math.Min(16, speedCeil + 2) : 3;

            if (!IsSessionActive || !IsInSyncedLevel || Transport == null || !Transport.IsHost)
                return;
            if (LockstepClock.PausedBySession || _awaitingClientSnapshotAck || _hostWaitingOwnReload
                || Testing.DeterministicReplayVerifier.IsRunning)
                return;
            if (!TryGetSlowestClientLagInfo(out byte slowPid, out int netLagTicks, out _, out _, out double slowPeerMspt))
                return;

            double baseStepMs = LockstepClock.MsPerLogicTick / Math.Max(0.1, gameSpeed);
            bool slowTickRegime = DeterministicSandboxPatches.DiagAvgTickLogicMs > 30.0 || slowPeerMspt > 34.0;
            int holdNetLag = speedCeil > 1
                ? Math.Max(12, speedCeil * 4 + 4)
                : (slowTickRegime ? 14 : 11);

            if (netLagTicks >= holdNetLag)
            {
                maxTicks = 0;
                return;
            }

            int startBackpressureLag = speedCeil > 1 ? Math.Max(4, speedCeil * 2) : 3;
            if (netLagTicks >= startBackpressureLag)
            {
                // Decoupled simulation runs up to 2 ticks per render frame at 1x (smoothCap = 2) and more
                // during catchup; a 40ms MSPT Client running 2 ticks per 80ms frame retires 1 tick per 40ms,
                // NOT 1 tick per 80ms! Divide peerFrameMs by per-frame tick capacity so only genuine extreme
                // GPU render stalls (< 15 FPS with idle CPU) raise peerEffectiveStepMs above slowPeerMspt.
                double peerEffectiveStepMs = slowPeerMspt;
                double clientSmoothTicksPerFrame = speedCeil > 1 ? Math.Max(2.0, speedCeil) : 2.0;
                if (netLagTicks >= 5
                    && _peerSmoothedFrameMs.TryGetValue(slowPid, out double peerFrameMs)
                    && (peerFrameMs / clientSmoothTicksPerFrame) > peerEffectiveStepMs)
                {
                    double frameStepMs = peerFrameMs / clientSmoothTicksPerFrame;
                    peerEffectiveStepMs = Math.Min(frameStepMs, Math.Max(peerEffectiveStepMs, baseStepMs) * 1.45);
                }

                double peerRateMult = (peerEffectiveStepMs > baseStepMs && baseStepMs > 1.0)
                    ? Math.Min(2.25, (peerEffectiveStepMs * 1.02) / baseStepMs)
                    : 1.0;
                double baseRateMult = Math.Max(1.0, peerRateMult);
                double drainAdd = Math.Max(0, netLagTicks - startBackpressureLag) * 0.045;
                paceMultiplier = Math.Min(2.40, baseRateMult + drainAdd);
                // Keep maxTicks >= 2 at 1x while below near-hold threshold so Host's own 45~75ms physics/render
                // frames still retire owed paced ticks via ConsumeHostRealTimeTicks(paceMultiplier) without dropping TPS.
                maxTicks = speedCeil > 1
                    ? Math.Max(1, (speedCeil + 1) / 2)
                    : (netLagTicks >= holdNetLag - 2 ? 1 : 2);
            }
        }

        private static void LogPeriodicLatencyStats()
        {
            if (!IsSessionActive || !IsInSyncedLevel || Transport == null) return;
            double now = DXHelper_Environment.Ticks;
            if (now - _lastLatencyStatsLogTicks < 10000.0 && now >= _lastLatencyStatsLogTicks)
                return;
            _lastLatencyStatsLogTicks = now;

            double avgMs = 0.0, p95Ms = 0.0, maxMs = 0.0;
            int count;
            lock (_cmdE2ELatencySamplesMs)
            {
                count = _cmdE2ELatencySamplesMs.Count;
                if (count > 0)
                {
                    var copy = new List<double>(_cmdE2ELatencySamplesMs);
                    _cmdE2ELatencySamplesMs.Clear();
                    copy.Sort();
                    double sum = 0.0;
                    for (int i = 0; i < copy.Count; i++) sum += copy[i];
                    avgMs = sum / count;
                    int p95Idx = Math.Min(count - 1, (int)Math.Floor((count - 1) * 0.95));
                    p95Ms = copy[p95Idx];
                    maxMs = copy[count - 1];
                }
            }

            var diag = Transport as ITransportDiagnostics;
            string path = diag != null ? diag.ActivePathSummary : Transport.GetType().Name;
            double directRtt = diag != null ? diag.ActiveDirectRttMs : -1.0;
            string statsLine = diag != null ? diag.GetDebugStatsLine() : string.Empty;
            string role = Transport.IsHost ? "Host" : "Client";

            string lagPart = string.Empty;
            if (Transport.IsHost)
            {
                if (TryGetSlowestClientLagInfo(out byte slowPid, out int netLag, out int rawLag, out _, out double peerMspt))
                    lagPart = $" slow={FormatCompactPeerLabel(slowPid)} clientLag={netLag}t(raw={rawLag}t,mspt={peerMspt:F1}ms)";
            }
            else
            {
                int curTick = DXGame.Current?.IAIterationInt ?? 0;
                int cLag = Math.Max(0, _networkGate.ReadyThrough - curTick);
                lagPart = $" tickLag={cLag}t({cLag * 33.3:F0}ms)";
            }

            ModLogger.Info(
                $"[LatencyStats] role={role} path=\"{path}\" rtt={CurrentSmoothedRttMs:F1}ms directRtt={directRtt:F1}ms " +
                $"delay={InputDelayTicks}t({InputDelayTicks * 33.3:F0}ms){lagPart} cmdN={count} cmdAvg={avgMs:F1}ms cmdP95={p95Ms:F1}ms cmdMax={maxMs:F1}ms" +
                (string.IsNullOrEmpty(statsLine) ? string.Empty : $" | {statsLine}"));
        }

        private static void RunEpochHashAndChecksum(int curTick)
        {
            bool hasDigest = false;
            StateHasher.LevelStateSnapshotDigest digest = default;
            List<StateHasher.EntityPosSample> dynamicPositions = null;
            List<StateHasher.ProdQueueSample> prodQueues = null;

            if (_lastCheckedSimTick < 0)
            {
                dynamicPositions = new List<StateHasher.EntityPosSample>(2048);
                prodQueues = new List<StateHasher.ProdQueueSample>(16);
                digest = StateHasher.ComputeDigest(dynamicPositions, prodQueues);
                _epochHasher.Reset();
                hasDigest = true;
            }
            else if (_epochHasher.Step(curTick, out digest, out dynamicPositions, out prodQueues))
            {
                hasDigest = true;
            }

            if (!hasDigest) return;

            _lastCheckedSimTick = digest.SimTick;

            // Prune stale digests (keep ~40s of history) so dictionaries cannot grow unbounded.
            if (Transport.IsHost)
            {
                if (_hostTickDigests.Count > 0)
                {
                    var stale = new List<int>();
                    foreach (var k in _hostTickDigests.Keys)
                        if (k < curTick - 1200) stale.Add(k);
                    foreach (var k in stale) _hostTickDigests.Remove(k);
                }
                if (_clientTickDigests.Count > 0)
                {
                    var stale = new List<int>();
                    foreach (var k in _clientTickDigests.Keys)
                        if (k < curTick - 1200) stale.Add(k);
                    foreach (var k in stale) _clientTickDigests.Remove(k);
                }
            }

            CacheTickPositions(digest.SimTick, dynamicPositions, in digest, prodQueues);

            long idCounter = LockstepClock.CurrentSyncedEntityIdCounter;
            if (Transport.IsHost)
            {
                _hostTickDigests[digest.SimTick] = new TickDigestRecord { Digest = digest, Summary = null, SyncedIdCounter = idCounter, HasFullDetail = true };
                VerifyTickChecksum(digest.SimTick);
            }
            else
            {
                List<OwnedUnitPosSample> ownedUnits = CollectClientOwnedActiveUnits(digest.SimTick, dynamicPositions);
                _clientEpochDetails[digest.SimTick] = new ClientEpochDetailEntry { Digest = digest, OwnedUnits = ownedUnits };
                _clientEpochDetailOrder.Enqueue(digest.SimTick);
                while (_clientEpochDetailOrder.Count > ClientEpochDetailCacheLimit)
                    _clientEpochDetails.Remove(_clientEpochDetailOrder.Dequeue());

                Transport.SendToPeer(1, SendChannel.ReliableOrdered, PacketType.StateChecksumReport, w =>
                {
                    if (_useCompactWireProtocol)
                        WriteStage1DigestReport(w, in digest, ownedUnits, idCounter);
                    else
                        WriteDigestReport(w, in digest, FormatDigestSummary(in digest), ownedUnits, idCounter);
                });
            }
        }

        private static void WriteFactionUnitPosPayload(BinaryWriter w, byte authOwner, int gen, int tick, List<FactionUnitPosEntry> units)
        {
            w.Write(authOwner);
            w.Write(gen);
            w.Write(tick);
            ushort cnt = (ushort)(units != null ? Math.Min(units.Count, MaxFactionUnitsPerSync) : 0);
            w.Write(cnt);
            for (int i = 0; i < cnt; i++)
            {
                w.Write(units[i].Id);
                w.Write(units[i].X);
                w.Write(units[i].Y);
            }
        }

        private static void WriteClientZombieKillPayload(BinaryWriter w, int gen, byte senderSlot, List<ulong> ids)
        {
            w.Write(gen);
            w.Write(senderSlot);
            ushort cnt = (ushort)(ids != null ? ids.Count : 0);
            w.Write(cnt);
            for (int i = 0; i < cnt; i++)
                w.Write(ids[i]);
        }

        public static void OnSyncedEntityDied(DXEntity entity)
        {
            if (entity == null || Transport == null) return;
            if (!IsDirectZombieKillSyncActive)
                return;
            if (Transport.IsHost)
                return;
            if (LockstepClock.LoadingLevel || GameBridge.IsGameLoading() || IsSnapshotReloadOrBarrierInProgress
                || _levelEndedSynced || GameBridge.IsLevelEnded())
                return;

            ulong id = entity.ID;
            if (id == 0UL || (id & 0x8000000000000000UL) != 0UL)
                return;
            if (!GameBridge.IsZombieType(entity.GetType()))
                return;

            lock (_zombieKillSync)
            {
                if (_remotelyKilledZombieIdSet.Contains(id))
                    return;
                if (_pendingSentZombieKillSet.Add(id))
                    _pendingOutboundZombieKills.Add(id);
            }
        }

        private static void FlushPendingZombieKills()
        {
            if (Transport == null || Transport.IsHost) return;
            if (!IsDirectZombieKillSyncActive) return;

            List<ulong> batch = null;
            lock (_zombieKillSync)
            {
                if (_pendingOutboundZombieKills.Count == 0) return;
                int take = Math.Min(MaxDirectZombieKillBatch, _pendingOutboundZombieKills.Count);
                batch = new List<ulong>(take);
                for (int i = 0; i < take; i++)
                    batch.Add(_pendingOutboundZombieKills[i]);
                _pendingOutboundZombieKills.RemoveRange(0, take);
                if (_pendingOutboundZombieKills.Count == 0 && _pendingSentZombieKillSet.Count > 1024)
                    _pendingSentZombieKillSet.Clear();
            }

            if (batch == null || batch.Count == 0) return;
            byte senderSlot = CommandInterceptor.LocalPlayerId;
            if (senderSlot < 1 || senderSlot > MaxFactionSlots)
                senderSlot = GetFactionSlotForTransportId(Transport.LocalPlayerId);
            int gen = _asyncGeneration;
            Transport.SendToPeer(1, SendChannel.ReliableOrdered, PacketType.ClientZombieKill, w =>
            {
                WriteClientZombieKillPayload(w, gen, senderSlot, batch);
            });
        }

        private static void CopyTrackedControllerOwnersForUnitSync(DXGame game, List<KeyValuePair<ulong, byte>> dest)
        {
            dest.Clear();
            if (IsMultiFactionActive)
            {
                FactionOwnershipTracker.CopyTrackedOwners(dest);
                return;
            }

            lock (_unitOwnershipSync)
            {
                if (_archonTrackedUnitIds.Count == 0) return;
                List<ulong> dead = null;
                foreach (ulong id in _archonTrackedUnitIds)
                {
                    DXEntity cur = game.GetEntityByID(id);
                    if (cur == null || cur.Disposed)
                    {
                        (dead ?? (dead = new List<ulong>(8))).Add(id);
                        continue;
                    }
                    byte owner = 1;
                    if (_unitOwnership.TryGetValue(id, out var entry) && entry.PlayerId >= 1 && entry.PlayerId <= CoopLimits.MaxPlayers)
                        owner = entry.PlayerId;
                    dest.Add(new KeyValuePair<ulong, byte>(id, owner));
                }
                if (dead != null)
                {
                    for (int i = 0; i < dead.Count; i++)
                    {
                        _archonTrackedUnitIds.Remove(dead[i]);
                        _unitOwnership.Remove(dead[i]);
                    }
                }
            }
        }

        private static void CaptureAndBroadcastMultiFactionUnitPositions(int curTick)
        {
            if (!IsControllerUnitPosSyncActive || Transport == null)
                return;
            var game = DXGame.Current;
            if (game == null) return;

            CopyTrackedControllerOwnersForUnitSync(game, _scratchFactionOwners);
            int totalTracked = _scratchFactionOwners.Count;
            var snapshot = new Dictionary<ulong, PointF>(Math.Max(16, totalTracked));
            List<FactionUnitPosEntry> outbound = null;

            byte localPid = CommandInterceptor.LocalPlayerId;
            if (localPid < 1 || localPid > MaxFactionSlots)
                localPid = Transport.IsHost ? (byte)1 : GetFactionSlotForTransportId(Transport.LocalPlayerId);
            bool isPrimaryForFaction = IsPrimaryControllerForLocalFaction();
            bool canSendLocal = isPrimaryForFaction && (Transport.IsHost || !IsMultiFactionActive || !FactionOwnershipTracker.IsExiled(localPid));

            int startIdx = totalTracked > 0 ? (_controllerUnitSyncCursor % totalTracked) : 0;
            for (int n = 0; n < totalTracked; n++)
            {
                int idx = (startIdx + n) % totalTracked;
                var kv = _scratchFactionOwners[idx];
                DXEntity e = game.GetEntityByID(kv.Key);
                if (e == null || e.Disposed || e.PhysicalType != DXBodyType.Dynamic || GameBridge.IsZombieType(e.GetType()))
                    continue;

                float qx = LockstepClock.QuantizeCoord(e.Position.X);
                float qy = LockstepClock.QuantizeCoord(e.Position.Y);
                snapshot[kv.Key] = new PointF(qx, qy);

                if (!canSendLocal) continue;
                bool exiledInMf = IsMultiFactionActive && FactionOwnershipTracker.IsExiled(kv.Value);
                bool sendThisUnit = kv.Value == localPid
                    || (Transport.IsHost && kv.Value != 1 && !exiledInMf && !IsFactionSlotOnline(kv.Value));
                if (sendThisUnit && (outbound == null || outbound.Count < MaxFactionUnitsPerSync))
                {
                    (outbound ?? (outbound = new List<FactionUnitPosEntry>(64))).Add(new FactionUnitPosEntry
                    {
                        Id = kv.Key,
                        X = qx,
                        Y = qy
                    });
                    if (outbound.Count == MaxFactionUnitsPerSync)
                        _controllerUnitSyncCursor = (idx + 1) % totalTracked;
                }
            }
            if (outbound == null || outbound.Count < MaxFactionUnitsPerSync)
                _controllerUnitSyncCursor = 0;

            if (!_factionPosHistory.ContainsKey(curTick))
            {
                _factionPosHistoryOrder.Enqueue(curTick);
                while (_factionPosHistoryOrder.Count > FactionPosHistoryDepth)
                {
                    int oldTick = _factionPosHistoryOrder.Dequeue();
                    _factionPosHistory.Remove(oldTick);
                }
            }
            _factionPosHistory[curTick] = snapshot;

            if (outbound == null || outbound.Count == 0)
                return;

            int gen = _asyncGeneration;
            if (Transport.IsHost)
            {
                Transport.Broadcast(SendChannel.ReliableOrdered, PacketType.FactionUnitPosSync, w =>
                {
                    WriteFactionUnitPosPayload(w, localPid, gen, curTick, outbound);
                });
            }
            else
            {
                Transport.SendToPeer(1, SendChannel.ReliableOrdered, PacketType.FactionUnitPosSync, w =>
                {
                    WriteFactionUnitPosPayload(w, localPid, gen, curTick, outbound);
                });
            }
        }

        private static void CollectBossEntitiesOfType(DXGame game, Type bossType, Dictionary<ulong, PointF> histSnap, List<BossFastSyncEntry> hostOut)
        {
            if (bossType == null) return;
            IEnumerable<DXEntity> set;
            try { set = game.EntitiesOfType(bossType); }
            catch { return; }
            if (set == null) return;

            foreach (var e in set)
            {
                if (e == null || e.Disposed || (e.ID & 0x8000000000000000UL) != 0UL)
                    continue;
                float qx = LockstepClock.QuantizeCoord(e.Position.X);
                float qy = LockstepClock.QuantizeCoord(e.Position.Y);
                histSnap[e.ID] = new PointF(qx, qy);

                if (hostOut != null && hostOut.Count < MaxBossFastSyncEntries)
                {
                    int life = GameBridge.GetLifeValue(e);
                    GameBridge.GetZombieAggroSignature(e, out bool alerted);
                    GameBridge.GetEntityCombatAndMoveTargets(e, out ulong tgtId, out float mx, out float my);
                    hostOut.Add(new BossFastSyncEntry
                    {
                        Id = e.ID,
                        X = qx,
                        Y = qy,
                        Life = life,
                        IsAlerted = alerted,
                        TargetEntityId = tgtId,
                        MoveX = mx,
                        MoveY = my
                    });
                }
            }
        }

        private static void CaptureAndBroadcastHostBossFastSync(int curTick)
        {
            if (!EnableAsyncPosAlign || IsStrictMode || Transport == null)
                return;
            var game = DXGame.Current;
            if (game == null) return;

            bool isHost = Transport.IsHost;
            bool hasClients = isHost && Transport.ConnectedPeers != null && Transport.ConnectedPeers.Count > 1;
            var histSnap = new Dictionary<ulong, PointF>(8);
            List<BossFastSyncEntry> outbound = hasClients ? new List<BossFastSyncEntry>(8) : null;

            CollectBossEntitiesOfType(game, GameBridge.TypeZombieGiant, histSnap, outbound);
            CollectBossEntitiesOfType(game, GameBridge.TypeZombieMutant, histSnap, outbound);

            if (!_bossPosHistory.ContainsKey(curTick))
            {
                _bossPosHistoryOrder.Enqueue(curTick);
                while (_bossPosHistoryOrder.Count > FactionPosHistoryDepth)
                {
                    int oldTick = _bossPosHistoryOrder.Dequeue();
                    _bossPosHistory.Remove(oldTick);
                }
            }
            _bossPosHistory[curTick] = histSnap;

            if (!hasClients || outbound == null || outbound.Count == 0)
                return;

            outbound.Sort((a, b) => a.Id.CompareTo(b.Id));
            int gen = _asyncGeneration;
            Transport.Broadcast(SendChannel.ReliableOrdered, PacketType.HostBossFastSync, w =>
            {
                w.Write(gen);
                w.Write(curTick);
                w.Write((byte)outbound.Count);
                for (int i = 0; i < outbound.Count; i++)
                {
                    var b = outbound[i];
                    w.Write(b.Id);
                    w.Write(b.X);
                    w.Write(b.Y);
                    w.Write(b.Life);
                    byte flags = (byte)((b.IsAlerted ? 1 : 0)
                        | (b.TargetEntityId != 0UL ? 2 : 0)
                        | (!float.IsNaN(b.MoveX) && !float.IsNaN(b.MoveY) ? 4 : 0));
                    w.Write(flags);
                    if ((flags & 2) != 0) w.Write(b.TargetEntityId);
                    if ((flags & 4) != 0) { w.Write(b.MoveX); w.Write(b.MoveY); }
                }
            });
        }

        private static PointF GetLocalMouseWorldPos()
        {
            var levelSys = GameBridge.LevelSystemInstance;
            if (levelSys == null) return PointF.Empty;
            var field = AccessTools.Field(GameBridge.TypeZXSystemGameLevel, ObfuscatedSymbols.Field_LevelSys_MouseWorldPos);
            return field != null ? (PointF)field.GetValue(levelSys) : PointF.Empty;
        }

        /// <summary>
        /// Triggers a tactical ping locally and broadcasts it to all session peers.
        /// Pings are purely visual UI signals (not deterministic world mutations) so they travel over
        /// PacketType.TacticalPing immediately without consuming a lockstep command slot.
        /// </summary>
        private static bool IsPrimaryControllerForLocalFaction()
        {
            if (!IsMultiFactionActive || Transport == null) return true;
            byte myFaction = CommandInterceptor.LocalPlayerId;
            byte myTransport = Transport.LocalPlayerId;
            foreach (var p in GetEffectivePeers())
            {
                if (p != null && p.EffectiveFactionSlot == myFaction && p.PlayerId >= 1 && p.PlayerId < myTransport)
                    return false;
            }
            return true;
        }

        public static void SendTacticalPing(Point cell, string label = null)
        {
            byte transportPid = LocalTransportPlayerId;
            byte factionPid = CommandInterceptor.LocalPlayerId;
            string effectiveLabel = string.IsNullOrEmpty(label)
                ? (IsMultiFactionActive ? $"P{transportPid} (阵营{factionPid})" : $"Player {transportPid}")
                : label;

            AllyOverlayRenderer.TriggerMinimapAndGroundPing(transportPid, cell, effectiveLabel);

            if (!IsSessionActive || !IsInSyncedLevel || Transport == null) return;

            Transport.Broadcast(SendChannel.ReliableCommand, PacketType.TacticalPing, w =>
            {
                w.Write(transportPid);
                w.Write(cell.X);
                w.Write(cell.Y);
                w.Write(effectiveLabel);
            });
        }

        private static void OnPacketReceived(byte senderId, PacketType pktType, BinaryReader r)
        {
            switch (pktType)
            {
                case PacketType.LobbyRosterSync:
                {
                    if (Transport.IsHost) break;
                    var phase = (LobbyRoomPhase)r.ReadByte();
                    string hint = r.ReadString();
                    byte count = r.ReadByte();
                    _lobbyRoster.Clear();
                    for (int i = 0; i < count; i++)
                    {
                        byte pid = r.ReadByte();
                        _lobbyRoster.Add(new PeerInfo
                        {
                            PlayerId = pid,
                            FactionSlot = pid,
                            PlayerName = r.ReadString(),
                            SteamId64 = r.ReadUInt64(),
                            IsReady = r.ReadBoolean()
                        });
                    }
                    RoomPhase = phase;
                    HostActionHint = hint;
                    if (phase == LobbyRoomPhase.HostLoadingLevel)
                    {
                        if (_clientHostLoadingPhaseSinceTicks < 0.0)
                            _clientHostLoadingPhaseSinceTicks = DXHelper_Environment.Ticks;
                    }
                    else
                    {
                        _clientHostLoadingPhaseSinceTicks = -1.0;
                    }
                    if (r.BaseStream.Position < r.BaseStream.Length)
                    {
                        BalancePreset = (CoopBalancePreset)r.ReadByte();
                    }
                    if (r.BaseStream.Position < r.BaseStream.Length)
                    {
                        BalanceEnhancementPlayers = Math.Max(0, Math.Min(CoopLimits.MaxBalanceEnhancementPlayers, (int)r.ReadByte()));
                    }
                    if (r.BaseStream.Position < r.BaseStream.Length)
                    {
                        bool hasChaos = r.ReadBoolean();
                        if (hasChaos && r.BaseStream.Position + 13 <= r.BaseStream.Length)
                        {
                            bool chaosOn = r.ReadBoolean();
                            int lat = r.ReadInt32();
                            int jit = r.ReadInt32();
                            float loss = r.ReadSingle();
                            if (!TestHarnessConfig.HasChaos && IsLocalLoopbackSession)
                            {
                                LocalChaosEnabled = chaosOn;
                                LocalChaosLatencyMs = Math.Max(0, Math.Min(500, lat));
                                LocalChaosJitterMs = Math.Max(0, Math.Min(300, jit));
                                LocalChaosLossRate = Math.Round(Math.Max(0.0, Math.Min(0.30, (double)loss)), 3);
                                if (Transport is ChaosTransport chaos)
                                {
                                    chaos.UpdateConfig(BuildLocalChaosConfig());
                                }
                            }
                        }
                    }
                    if (r.BaseStream.Position + 2 <= r.BaseStream.Length)
                    {
                        GameMode = (CoopGameMode)r.ReadByte();
                        DefeatRule = (MultiFactionDefeatRule)r.ReadByte();
                    }
                    if (r.BaseStream.Position + 1 <= r.BaseStream.Length)
                    {
                        SpawnMode = (MultiFactionSpawnMode)r.ReadByte();
                    }
                    if (r.BaseStream.Position < r.BaseStream.Length)
                    {
                        byte slotCount = r.ReadByte();
                        for (int i = 0; i < slotCount && r.BaseStream.Position < r.BaseStream.Length; i++)
                        {
                            byte slot = r.ReadByte();
                            if (i < _lobbyRoster.Count && slot >= 1 && slot <= CoopLimits.MaxPlayers)
                                _lobbyRoster[i].FactionSlot = slot;
                        }
                    }
                    if (r.BaseStream.Position < r.BaseStream.Length)
                    {
                        ApplySyncedResumeCountdownEnabled(r.ReadBoolean(), showBanner: false, initiatorSlot: 1);
                    }
                    Transport.SyncPeers(_lobbyRoster);
                    SyncLocalFactionSlotFromRoster();
                    LobbyStateChanged?.Invoke();
                    break;
                }

                case PacketType.LobbySeatSwapRequest:
                {
                    if (!Transport.IsHost) break;
                    byte targetSlot = r.ReadByte();
                    ApplyHostSeatSwap(senderId, targetSlot);
                    break;
                }

                case PacketType.PeerDisconnectNotice:
                {
                    if (Transport.IsHost) break;
                    bool active = r.ReadBoolean();
                    byte dSlot = r.ReadByte();
                    string dName = r.ReadString();
                    HasDisconnectAlert = active;
                    DisconnectAlertSlot = dSlot;
                    DisconnectAlertPlayerName = dName ?? string.Empty;
                    DisconnectAlertDismissed = false;
                    if (active)
                        GameBridge.ShowTopBanner($"玩家 {dName} (P{dSlot}) 已断线（基地保留），等待房主暂停重连或保存退出", Color.OrangeRed, 5000);
                    else
                        UI.DisconnectNoticeOverlay.Reset();
                    break;
                }

                case PacketType.ClientReadyState:
                {
                    if (!Transport.IsHost) break;
                    bool ready = r.ReadBoolean();
                    RefreshLocalExternalModsConflict();
                    if (ready && (HasVersionMismatch || HasLocalExternalModsConflict))
                        ready = false;
                    foreach (var p in _lobbyRoster)
                    {
                        if (p.PlayerId == senderId)
                        {
                            p.IsReady = ready;
                            break;
                        }
                    }
                    BroadcastLobbyRoster();
                    LobbyStateChanged?.Invoke();
                    break;
                }

                case PacketType.LobbyHostNotice:
                {
                    if (Transport.IsHost) break;
                    var noticeType = (LobbyHostNoticeType)r.ReadByte();
                    if (noticeType == LobbyHostNoticeType.ReturnToLobby)
                    {
                        foreach (var p in _lobbyRoster)
                        {
                            if (p.PlayerId != 1) p.IsReady = false;
                        }
                        RoomPhase = LobbyRoomPhase.InLobby;
                        HostActionHint = string.Empty;
                        ShouldOpenLobbyOnMainMenu = true;
                        Transport.SyncPeers(_lobbyRoster);
                        if (GameBridge.CurrentLevelState != null)
                        {
                            _pendingClientReturnToMainMenu = true;
                        }
                        LobbyStateChanged?.Invoke();
                    }
                    break;
                }

                case PacketType.JoinRejected:
                {
                    if (Transport.IsHost) break;
                    string reason = r.BaseStream.Position < r.BaseStream.Length
                        ? r.ReadString()
                        : "房间已满（最多 3 人）";
                    if (_clientReconnectActive && IsClientReconnectBenignRejectReason(reason))
                    {
                        // Host is busy (syncing/loading) while we auto-reconnect: keep the session and retry later.
                        ModLogger.Info($"[ClientReconnect] Host asked to retry later ({reason}); keeping session and retrying.");
                        break;
                    }
                    _pendingJoinRejectReason = reason;
                    break;
                }

                case PacketType.SnapshotBegin:
                {
                    int newSaveBytes = r.ReadInt32();
                    int newExpectedChunks = r.ReadInt32();
                    string newCheckContent = r.ReadString();
                    int newRandomSeed = r.ReadInt32();
                    long newEntityIdCounter = r.ReadInt64();

                    bool isDuplicateOfAssembled = _expectedChunks <= 0
                        && _lastAssembledChunks > 0
                        && _lastAssembledSaveBytes == newSaveBytes
                        && _lastAssembledChunks == newExpectedChunks
                        && _lastAssembledSeed == newRandomSeed
                        && _lastAssembledIdCounter == newEntityIdCounter
                        && string.Equals(_lastAssembledCheckContent, newCheckContent ?? string.Empty, StringComparison.Ordinal)
                        && (_awaitingSnapshotLoad
                            || !string.IsNullOrEmpty(_pendingClientSnapshotLoadPath)
                            || _clientWaitingSessionStartAfterAck
                            || LockstepClock.LoadingLevel
                            || (IsInSyncedLevel && _lastAssembledAtTicks > 0.0 && DXHelper_Environment.Ticks - _lastAssembledAtTicks < 30000.0));
                    if (isDuplicateOfAssembled)
                    {
                        ModLogger.Info($"[CoopSessionManager] Ignored late duplicate SnapshotBegin ({newSaveBytes:N0} bytes, {newExpectedChunks} chunks, seed={newRandomSeed}) for already-assembled snapshot.");
                        break;
                    }

                    bool isDuplicateOfActive = _expectedChunks > 0
                        && _expectedSaveBytes == newSaveBytes
                        && _expectedChunks == newExpectedChunks
                        && _incomingRandomSeed == newRandomSeed
                        && _incomingEntityIdCounter == newEntityIdCounter;
                    if (_expectedChunks > 0 && !isDuplicateOfActive)
                    {
                        _incomingChunks.Clear();
                        _clientReceivedSnapshotBytes = 0;
                        _clientRxLastSampleBytes = 0;
                        _clientSmoothedRxBps = 0.0;
                    }
                    _expectedSaveBytes = newSaveBytes;
                    _expectedChunks = newExpectedChunks;
                    _incomingCheckContent = newCheckContent;
                    _incomingRandomSeed = newRandomSeed;
                    _incomingEntityIdCounter = newEntityIdCounter;
                    _firstUnheadedChunkRxTicks = -1.0;
                    _clientHostLoadingPhaseSinceTicks = -1.0;
                    _lastSnapshotRxTicks = DXHelper_Environment.Ticks;
                    _lastSnapshotChunkRequestTicks = _lastSnapshotRxTicks;
                    if (_clientRxLastSampleTicks < 0.0)
                    {
                        _clientRxLastSampleTicks = _lastSnapshotRxTicks;
                        _clientRxLastSampleBytes = _clientReceivedSnapshotBytes;
                    }
                    if (IsInSyncedLevel && GameBridge.CurrentLevelState != null)
                    {
                        CaptureLocalControlGroupsForMidGameReload();
                        IsInSyncedLevel = false;
                        CommandInterceptor.IsInterceptionEnabled = false;
                        LockstepClock.SetSessionPause(true);
                        if (DXGame.Current != null) DXGame.Current.InputEnabled = false;
                    }
                    ModLogger.Info($"[CoopSessionManager] Receiving Snapshot from Host ({_expectedSaveBytes:N0} bytes, {_expectedChunks} chunks, seed={_incomingRandomSeed}, idCounter={_incomingEntityIdCounter}); buffered={_incomingChunks.Count}.");
                    GameBridge.ShowTopBanner("Receiving Map Snapshot from Host...", Color.Cyan, 3000);
                    TryAssembleSnapshot();
                    break;
                }

                case PacketType.SnapshotChunk:
                {
                    int chunkIdx = r.ReadInt32();
                    int len = r.ReadInt32();
                    byte[] data = r.ReadBytes(len);
                    // Chunks may arrive before SnapshotBegin and out of order (ChaosTransport jitter
                    // reorders even ReliableOrdered). Buffer by index; assemble once complete.
                    if (chunkIdx >= 0)
                    {
                        if (_incomingChunks.TryGetValue(chunkIdx, out var prevChunk) && prevChunk != null)
                            _clientReceivedSnapshotBytes = Math.Max(0, _clientReceivedSnapshotBytes - prevChunk.Length);
                        _incomingChunks[chunkIdx] = data;
                        _clientReceivedSnapshotBytes += data.Length;
                        _lastSnapshotRxTicks = DXHelper_Environment.Ticks;
                        _clientHostLoadingPhaseSinceTicks = -1.0;
                        if (_expectedChunks <= 0 && _firstUnheadedChunkRxTicks < 0.0)
                            _firstUnheadedChunkRxTicks = _lastSnapshotRxTicks;
                        if (_clientRxLastSampleTicks < 0.0)
                        {
                            _clientRxLastSampleTicks = _lastSnapshotRxTicks;
                            _clientRxLastSampleBytes = _clientReceivedSnapshotBytes;
                        }
                    }
                    if (ModLogger.IsVerbose || chunkIdx == 0 || _incomingChunks.Count == _expectedChunks || (_incomingChunks.Count % 32) == 0)
                    {
                        ModLogger.Info($"[CoopSessionManager] Snapshot chunk {chunkIdx} received ({len:N0} bytes, buffered={_incomingChunks.Count}/{_expectedChunks}).");
                    }
                    TryAssembleSnapshot();
                    break;
                }

                case PacketType.SnapshotChunkRequest:
                {
                    if (!Transport.IsHost || _activeSnapshotSavBytes == null || _activeSnapshotTotalChunks <= 0) break;
                    if (_awaitingClientSnapshotAck)
                        _awaitingClientAckStartTicks = DXHelper_Environment.Ticks;
                    bool needBegin = r.ReadBoolean();
                    ushort reqCount = r.ReadUInt16();
                    var requested = new List<int>(Math.Min((int)reqCount, 64));
                    for (int i = 0; i < reqCount && r.BaseStream.Position + 4 <= r.BaseStream.Length; i++)
                    {
                        int idx = r.ReadInt32();
                        if (idx >= 0 && idx < _activeSnapshotTotalChunks && requested.Count < 64)
                            requested.Add(idx);
                    }
                    if (needBegin)
                    {
                        byte[] savCopy = _activeSnapshotSavBytes;
                        int total = _activeSnapshotTotalChunks;
                        string chk = _activeSnapshotCheckContent ?? string.Empty;
                        int seed = _activeSnapshotSeed;
                        long idc = _activeSnapshotIdCounter;
                        Transport.SendToPeer(senderId, SendChannel.ReliableOrdered, PacketType.SnapshotBegin, w =>
                        {
                            w.Write(savCopy.Length);
                            w.Write(total);
                            w.Write(chk);
                            w.Write(seed);
                            w.Write(idc);
                        });
                    }
                    for (int i = 0; i < requested.Count; i++)
                    {
                        int idx = requested[i];
                        int off = idx * ChunkSizeBytes;
                        int len = Math.Min(ChunkSizeBytes, _activeSnapshotSavBytes.Length - off);
                        if (len <= 0) continue;
                        byte[] savRef = _activeSnapshotSavBytes;
                        Transport.SendToPeer(senderId, SendChannel.ReliableOrdered, PacketType.SnapshotChunk, w =>
                        {
                            w.Write(idx);
                            w.Write(len);
                            w.Write(savRef, off, len);
                        });
                    }
                    ModLogger.Info($"[CoopSessionManager] Retransmitted {requested.Count} missing snapshot chunk(s) to Client({senderId}) (needBegin={needBegin}).");
                    break;
                }

                case PacketType.SnapshotLoadedAck:
                {
                    if (!Transport.IsHost) break;
                    int clientTick = r.ReadInt32();
                    if (IsInSyncedLevel && !IsSnapshotReloadOrBarrierInProgress && _hasSentSessionStartInLevel)
                    {
                        bool canReplayTurns = _hostTurnSeq == 0
                            || (_hostTurnSeq < HostTurnHistoryRingSize && _hostTurnHistoryRing[1 % HostTurnHistoryRingSize].Seq == 1);
                        if (canReplayTurns)
                        {
                            ModLogger.Warn($"[CoopSessionManager] Late SnapshotLoadedAck from Client({senderId}) after barrier completion: re-sending SessionStart + {_hostTurnSeq} turn(s).");
                            BroadcastSessionStartPacket(LockstepClock.PausedBySession, onlyPeerId: senderId);
                            for (int s = 1; s <= _hostTurnSeq; s++)
                            {
                                var slot = _hostTurnHistoryRing[s % HostTurnHistoryRingSize];
                                if (slot.Seq == s && slot.Payload != null)
                                {
                                    byte[] p = slot.Payload;
                                    Transport.SendToPeer(senderId, SendChannel.ReliableCommand, PacketType.TurnInputBroadcast, w => w.Write(p, 0, p.Length));
                                }
                            }
                        }
                        else if (!IsAnySnapshotSyncActive)
                        {
                            ModLogger.Warn($"[CoopSessionManager] Late SnapshotLoadedAck from Client({senderId}) exceeded turn history ({_hostTurnSeq}); triggering fresh snapshot broadcast.");
                            RequestSnapshotBroadcast();
                        }
                        break;
                    }
                    _clientSnapshotAckPeers.Add(senderId);
                    if (_awaitingClientSnapshotAck)
                        _awaitingClientAckStartTicks = DXHelper_Environment.Ticks;
                    bool allAcked = AreAllConnectedClientsSnapshotAcked();
                    if (allAcked)
                        _clientSnapshotAckReceived = true;
                    ModLogger.Info($"[CoopSessionManager] Received SnapshotLoadedAck from Client({senderId}) at tick={clientTick} (hostWaitingOwnReload={_hostWaitingOwnReload}, allAcked={allAcked}, ackedCount={_clientSnapshotAckPeers.Count}).");
                    if (allAcked)
                        TryCompleteHostSyncBarrier();
                    break;
                }

                case PacketType.SessionStart:
                {
                    if (Transport.IsHost) break;
                    int startTick = r.ReadInt32();
                    int seed = r.ReadInt32();
                    long idCounter = r.ReadInt64();
                    byte hostDelay = r.BaseStream.Position < r.BaseStream.Length ? r.ReadByte() : (byte)MinInputDelayTicks;
                    byte protoFlags = r.BaseStream.Position < r.BaseStream.Length ? r.ReadByte() : (byte)0;
                    ushort posQuant = r.BaseStream.Position + 2 <= r.BaseStream.Length ? r.ReadUInt16() : (ushort)256;
                    ushort velQuant = r.BaseStream.Position + 2 <= r.BaseStream.Length ? r.ReadUInt16() : (ushort)256;
                    CoopBalancePreset syncedPreset = BalancePreset;
                    if (r.BaseStream.Position < r.BaseStream.Length)
                    {
                        byte rawPreset = r.ReadByte();
                        if (rawPreset <= (byte)CoopBalancePreset.BalancedPlus)
                            syncedPreset = (CoopBalancePreset)rawPreset;
                    }
                    byte parallelWorkers = 0;
                    if (r.BaseStream.Position < r.BaseStream.Length)
                        parallelWorkers = r.ReadByte();
                    byte swarmOptFlags = r.BaseStream.Position < r.BaseStream.Length ? r.ReadByte() : (byte)7;
                    ushort waveCapDiv10 = r.BaseStream.Position + 2 <= r.BaseStream.Length ? r.ReadUInt16() : (ushort)2500;
                    ushort farKinMinDiv10 = r.BaseStream.Position + 2 <= r.BaseStream.Length ? r.ReadUInt16() : (ushort)1000;
                    if (_awaitingSnapshotLoad || LockstepClock.LoadingLevel || !string.IsNullOrEmpty(_pendingClientSnapshotLoadPath))
                    {
                        _deferredSessionStartPending = true;
                        _deferredSessionStartTick = startTick;
                        _deferredSessionStartSeed = seed;
                        _deferredSessionStartIdCounter = idCounter;
                        _deferredSessionStartHostDelay = hostDelay;
                        _deferredSessionStartProtoFlags = protoFlags;
                        _deferredSessionStartPosQuant = posQuant;
                        _deferredSessionStartVelQuant = velQuant;
                        _deferredSessionStartParallelWorkers = parallelWorkers;
                        _deferredSessionStartBalancePreset = syncedPreset;
                        _deferredSessionStartSwarmOptFlags = swarmOptFlags;
                        _deferredSessionStartWaveCapDiv10 = waveCapDiv10;
                        _deferredSessionStartFarKinMinDiv10 = farKinMinDiv10;
                        ModLogger.InfoImmediate($"[CoopSessionManager] Deferred SessionStart from Host (tick={startTick}, localTick={DXGame.Current?.IAIterationInt ?? 0}) while local snapshot load completes.");
                        break;
                    }
                    ApplySessionStart(startTick, seed, idCounter, hostDelay, protoFlags, posQuant, velQuant, syncedPreset, parallelWorkers, swarmOptFlags, waveCapDiv10, farKinMinDiv10);
                    break;
                }

                case PacketType.SymmetricTurnInput:
                {
                    if (!Transport.IsHost) break;
                    ushort count = r.ReadUInt16();
                    byte factionSlot = GetFactionSlotForTransportId(senderId);
                    var incomingCmds = count > 0 ? new List<NetCommand>(count) : null;
                    for (int i = 0; i < count; i++)
                    {
                        var cmd = NetCommand.ReadFrom(r);
                        cmd.PlayerId = factionSlot;
                        incomingCmds.Add(cmd);
                    }
                    if (r.BaseStream.Position + 4 <= r.BaseStream.Length)
                    {
                        int clientTick = r.ReadInt32();
                        UpdatePeerSimTick(senderId, clientTick);
                    }
                    if (incomingCmds != null && incomingCmds.Count > 0)
                    {
                        int curSim = DXGame.Current?.IAIterationInt ?? 0;
                        bool hostPaused = LockstepClock.PausedBySession || (DXGame.Current != null && DXGame.Current.Paused);
                        int pauseBoundaryTick = Math.Max(curSim, _hostLastBroadcastTargetTick);
                        bool canPlaceAtPauseBoundary = hostPaused && CanDrainAllSymmetricAtPausedTick(curSim, pauseBoundaryTick);
                        int minSafeTick = canPlaceAtPauseBoundary
                            ? pauseBoundaryTick
                            : Math.Max(_hostLastBroadcastTargetTick + 1, curSim + 1);
                        lock (_hostSymmetricQueue)
                        {
                            for (int i = 0; i < incomingCmds.Count; i++)
                            {
                                var cmd = incomingCmds[i];
                                int safeTick = canPlaceAtPauseBoundary
                                    ? pauseBoundaryTick
                                    : Math.Max(cmd.TargetSimTick, minSafeTick);
                                cmd.TargetSimTick = safeTick;
                                if (!_hostSymmetricQueue.TryGetValue(safeTick, out var bucket))
                                    _hostSymmetricQueue[safeTick] = bucket = new List<NetCommand>();
                                bucket.Add(cmd);
                            }
                        }
                    }
                    break;
                }

                case PacketType.ClientInputReport:
                {
                    if (!Transport.IsHost) break;
                    ushort count = r.ReadUInt16();
                    lock (_hostTurnBuffer)
                    {
                        for (int i = 0; i < count; i++)
                        {
                            var cmd = NetCommand.ReadFrom(r);
                            cmd.PlayerId = GetFactionSlotForTransportId(senderId);
                            _hostTurnBuffer.Add(cmd);
                        }
                    }
                    if (r.BaseStream.Position + 4 <= r.BaseStream.Length)
                    {
                        int clientTick = r.ReadInt32();
                        UpdatePeerSimTick(senderId, clientTick);
                    }
                    break;
                }

                case PacketType.TurnInputBroadcast:
                {
                    if (Transport.IsHost) break;
                    int targetTick = r.ReadInt32();
                    ushort count = r.ReadUInt16();
                    List<NetCommand> cmds = null;
                    for (int i = 0; i < count; i++)
                    {
                        var cmd = NetCommand.ReadFrom(r);
                        (cmds ?? (cmds = new List<NetCommand>())).Add(cmd);
                    }
                    int turnSeq = r.BaseStream.Position + 4 <= r.BaseStream.Length ? r.ReadInt32() : 0;

                    if (turnSeq <= 0)
                    {
                        ApplyAuthorizedClientTurn(targetTick, cmds);
                    }
                    else if (turnSeq == _clientExpectedTurnSeq)
                    {
                        ApplyAuthorizedClientTurn(targetTick, cmds);
                        _clientExpectedTurnSeq++;
                        while (_clientOutOfOrderTurns.TryGetValue(_clientExpectedTurnSeq, out var buffered))
                        {
                            _clientOutOfOrderTurns.Remove(_clientExpectedTurnSeq);
                            ApplyAuthorizedClientTurn(buffered.TargetTick, buffered.Cmds);
                            _clientExpectedTurnSeq++;
                        }
                    }
                    else if (turnSeq > _clientExpectedTurnSeq)
                    {
                        bool wasEmpty = _clientOutOfOrderTurns.Count == 0;
                        if (!_clientOutOfOrderTurns.ContainsKey(turnSeq) && _clientOutOfOrderTurns.Count < HostTurnHistoryRingSize)
                            _clientOutOfOrderTurns[turnSeq] = new BufferedTurnBroadcast { TargetTick = targetTick, Cmds = cmds };
                        MaybeRequestMissingTurnGap(force: wasEmpty);
                    }
                    break;
                }

                case PacketType.TurnInputGapRequest:
                {
                    if (!Transport.IsHost || !IsInSyncedLevel || IsSnapshotReloadOrBarrierInProgress) break;
                    int fromSeq = r.ReadInt32();
                    int toSeq = r.ReadInt32();
                    if (fromSeq < 1 || fromSeq > _hostTurnSeq || toSeq < fromSeq)
                        break;
                    toSeq = Math.Min(toSeq, Math.Min(_hostTurnSeq, fromSeq + 127));
                    var firstSlot = _hostTurnHistoryRing[fromSeq % HostTurnHistoryRingSize];
                    if (firstSlot.Seq != fromSeq || firstSlot.Payload == null)
                    {
                        ModLogger.Error($"[TurnGapRecovery] Client({senderId}) requested evicted turn #{fromSeq} (curHostSeq=#{_hostTurnSeq}) -> triggering L3 Auto-resync!");
                        if (EnableAutoResync && !IsAnySnapshotSyncActive)
                        {
                            _lastAutoResyncTicks = DXHelper_Environment.Ticks;
                            ResetTieredResyncState();
                            RequestSnapshotBroadcast();
                        }
                        break;
                    }
                    int replayed = 0;
                    for (int s = fromSeq; s <= toSeq; s++)
                    {
                        var slot = _hostTurnHistoryRing[s % HostTurnHistoryRingSize];
                        if (slot.Seq != s || slot.Payload == null) break;
                        byte[] p = slot.Payload;
                        Transport.SendToPeer(senderId, SendChannel.ReliableCommand, PacketType.TurnInputBroadcast, w => w.Write(p, 0, p.Length));
                        replayed++;
                    }
                    ModLogger.Info($"[TurnGapRecovery] Replayed {replayed} TurnInputBroadcast packet(s) (#{fromSeq}..#{fromSeq + replayed - 1}) to Client({senderId}).");
                    break;
                }

                case PacketType.HostPauseKeepalive:
                {
                    if (Transport.IsHost || _levelEndedSynced || GameBridge.IsLevelEnded()) break;
                    int hostTick = r.ReadInt32();
                    bool hostInModal = r.ReadBoolean();
                    bool hostSessionPaused = r.ReadBoolean();
                    _clientHostPausedTick = hostTick;
                    _clientHostInModalPause = hostInModal || hostSessionPaused;
                    _clientHostPauseKeepaliveUntilTicks = DXHelper_Environment.Ticks + 1500.0;
                    int curClientTick = DXGame.Current?.IAIterationInt ?? 0;
                    if (hostSessionPaused && !LockstepClock.PausedBySession && curClientTick < hostTick)
                    {
                        GameBridge.ShowTopBanner($"Pausing (syncing {hostTick - curClientTick}t)...", Color.LightSkyBlue, 600);
                    }
                    break;
                }

                case PacketType.LevelEnded:
                {
                    if (Transport.IsHost) break;
                    bool won = r.ReadBoolean();
                    int endTick = r.ReadInt32();
                    OnClientLevelEndedReceived(won, endTick);
                    break;
                }

                case PacketType.PauseSyncControl:
                {
                    var op = (PauseSyncControlOp)r.ReadByte();
                    switch (op)
                    {
                        case PauseSyncControlOp.SetCountdownEnabledRequest:
                        {
                            if (!Transport.IsHost) break;
                            bool desired = r.ReadBoolean();
                            byte initiatorSlot = GetFactionSlotForTransportId(senderId);
                            ApplyHostResumeCountdownSetting(desired, initiatorSlot);
                            break;
                        }
                        case PauseSyncControlOp.CountdownEnabledSync:
                        {
                            if (Transport.IsHost) break;
                            bool enabled = r.ReadBoolean();
                            byte initiatorSlot = r.BaseStream.Position < r.BaseStream.Length ? r.ReadByte() : (byte)1;
                            ApplySyncedResumeCountdownEnabled(enabled, showBanner: true, initiatorSlot: initiatorSlot);
                            break;
                        }
                        case PauseSyncControlOp.ResumeCountdownRequest:
                        {
                            if (!Transport.IsHost) break;
                            if (!IsInSyncedLevel || LockstepClock.LoadingLevel || GameBridge.IsGameLoading()
                                || GameBridge.IsLevelEnded() || IsGameplayInputLocked)
                                break;
                            byte initiatorSlot = GetFactionSlotForTransportId(senderId);
                            PauseSyncController.OnHostReceivedClientResumeRequest(initiatorSlot);
                            break;
                        }
                        case PauseSyncControlOp.CountdownStateSync:
                        {
                            if (Transport.IsHost) break;
                            bool active = r.ReadBoolean();
                            byte secs = r.ReadByte();
                            byte initiatorSlot = r.ReadByte();
                            PauseSyncController.ApplySyncedCountdownStateFromHost(active, secs, initiatorSlot);
                            break;
                        }
                    }
                    break;
                }

                case PacketType.StateChecksumReport:
                {
                    if (!Transport.IsHost || !IsInSyncedLevel || IsSnapshotReloadOrBarrierInProgress) break;
                    TickDigestRecord rec = _useCompactWireProtocol ? ReadStage1DigestReport(r) : ReadDigestReport(r);
                    int clientTick = rec.Digest.SimTick;
                    UpdatePeerSimTick(senderId, clientTick);
                    if (!_clientTickDigests.TryGetValue(clientTick, out var byPeer))
                        _clientTickDigests[clientTick] = byPeer = new Dictionary<byte, TickDigestRecord>();
                    byPeer[senderId] = rec;
                    if (EnableAsyncPosAlign && rec.OwnedUnits != null && rec.OwnedUnits.Count > 0)
                    {
                        _incomingReverseAlignQueue.Enqueue(new PendingReverseAlignApply
                        {
                            Generation = _asyncGeneration,
                            SenderPlayerId = senderId,
                            Tick = clientTick,
                            Units = rec.OwnedUnits
                        });
                    }
                    VerifyTickChecksum(clientTick);
                    break;
                }

                case PacketType.StateChecksumDetailRequest:
                {
                    if (Transport.IsHost || !IsInSyncedLevel || IsSnapshotReloadOrBarrierInProgress) break;
                    int reqTick = r.ReadInt32();
                    _clientEpochDetails.TryGetValue(reqTick, out var entry);
                    Transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.StateChecksumDetailResponse, w =>
                    {
                        WriteStage2DetailResponse(w, reqTick, entry);
                    });
                    break;
                }

                case PacketType.StateChecksumDetailResponse:
                {
                    if (!Transport.IsHost || !IsInSyncedLevel || IsSnapshotReloadOrBarrierInProgress) break;
                    MergeStage2DetailResponse(r, out int mergedTick, senderId);
                    VerifyTickChecksum(mergedTick);
                    break;
                }

                case PacketType.ManualResyncRequest:
                {
                    if (!Transport.IsHost || !IsInSyncedLevel || IsSnapshotReloadOrBarrierInProgress) break;
                    if (GameBridge.IsLevelEnded())
                    {
                        GameBridge.ShowTopBanner("本局已结束，无法手动同步", Color.Orange, 1600);
                        break;
                    }
                    if (IsAnySnapshotSyncActive)
                    {
                        GameBridge.ShowTopBanner("同步已在进行中...", Color.Gold, 1600);
                        break;
                    }

                    double nowReq = DXHelper_Environment.Ticks;
                    double peerLastReq = GetPeerTimestamp(_peerLastManualResyncRequestTicks, senderId);
                    if (nowReq - peerLastReq < ManualResyncCooldownMs && nowReq >= peerLastReq)
                    {
                        GameBridge.ShowTopBanner("手动同步冷却中，请稍候", Color.Gold, 1400);
                        break;
                    }
                    _peerLastManualResyncRequestTicks[senderId] = nowReq;
                    _lastAutoResyncTicks = nowReq;
                    ResetTieredResyncState();
                    ModLogger.WarnImmediate($"[CoopSessionManager] Manual resync requested by Client P{senderId}.");
                    GameBridge.ShowTopBanner($"P{senderId} 请求手动同步，正在导出快照...", Color.Cyan, 3000);
                    RequestSnapshotBroadcast();
                    break;
                }

                case PacketType.PosDriftSyncChunk:
                {
                    if (Transport.IsHost) break;
                    OnPosDriftSyncChunkReceived(r);
                    break;
                }

                case PacketType.ZombieMidpointSync:
                {
                    if (Transport.IsHost || !IsInSyncedLevel) break;
                    ZombieMidpointCanceller.OnClientPacketReceived(r);
                    break;
                }

                case PacketType.PosDriftStatsReport:
                {
                    if (!Transport.IsHost || !IsInSyncedLevel || IsSnapshotReloadOrBarrierInProgress) break;
                    int pTick = r.ReadInt32();
                    bool wasApplied = r.ReadBoolean();
                    int appliedCount = r.ReadInt32();
                    int comparedCount = r.ReadInt32();
                    int drifted001 = r.ReadInt32();
                    int drifted01 = r.ReadInt32();
                    int drifted1 = r.ReadInt32();
                    int drifted5 = r.ReadInt32();
                    float maxDelta = r.ReadSingle();
                    float rmsDelta = r.ReadSingle();
                    bool exceededThreshold = r.ReadBoolean();
                    string maxType = r.ReadString();
                    int lifeDiffCount = r.ReadInt32();
                    int lifeApplied = r.ReadInt32();
                    int killsApplied = r.ReadInt32();
                    int missingOnHost = r.ReadInt32();
                    int missingOnClient = r.ReadInt32();
                    bool hasExplicitAck = r.BaseStream.Position + 4 <= r.BaseStream.Length;
                    int explicitAckSeq = hasExplicitAck ? r.ReadInt32() : 0;

                    lock (_driftBaselineLock)
                    {
                        if (hasExplicitAck && explicitAckSeq < 0)
                        {
                            _hostAckedBaselineByPeer.Remove(senderId);
                            var rmAll = new List<int>();
                            foreach (var k in _hostPendingBaselinesBySeq.Keys)
                                if (_hostPendingBaselinesBySeq[k].PeerId == senderId) rmAll.Add(k);
                            for (int ri = 0; ri < rmAll.Count; ri++) _hostPendingBaselinesBySeq.Remove(rmAll[ri]);
                        }
                        else
                        {
                            int ackSeq = 0;
                            if (hasExplicitAck && explicitAckSeq > 0)
                            {
                                if (_hostPendingBaselinesBySeq.TryGetValue(explicitAckSeq, out var exact) && exact.PeerId == senderId)
                                    ackSeq = explicitAckSeq;
                            }
                            else
                            {
                                foreach (var kvp in _hostPendingBaselinesBySeq)
                                {
                                    if (kvp.Value.PeerId == senderId && kvp.Value.Tick == pTick && kvp.Value.Seq > ackSeq)
                                        ackSeq = kvp.Value.Seq;
                                }
                            }
                            if (ackSeq > 0 && _hostPendingBaselinesBySeq.TryGetValue(ackSeq, out var confirmed))
                            {
                                _hostAckedBaselineByPeer[senderId] = (confirmed.Seq, confirmed.Samples);
                                var rm = new List<int>();
                                foreach (var k in _hostPendingBaselinesBySeq.Keys)
                                    if (_hostPendingBaselinesBySeq[k].PeerId == senderId && k <= ackSeq) rm.Add(k);
                                for (int ri = 0; ri < rm.Count; ri++) _hostPendingBaselinesBySeq.Remove(rm[ri]);
                            }
                        }
                    }

                    List<ulong> favorKillIds = null;
                    List<ZombieFavorKeepFarFix> favorKeepFar = null;
                    int idTypeCollisions = 0;
                    int suspectedIdShiftCount = 0;
                    bool hasNearPlayerMetrics = false;
                    int nearPlayerCompared = 0;
                    int nearPlayerDrifted5 = 0;
                    int nearPlayerDrifted2 = 0;
                    float nearPlayerRms = 0f;
                    int missingNonZombieOnClient = 0;
                    byte unalignedBossCount = 0;
                    byte structInfAligned = 0;
                    if (r.BaseStream.Position + 2 <= r.BaseStream.Length)
                    {
                        ushort fkCount = r.ReadUInt16();
                        if (fkCount > 0)
                        {
                            int take = Math.Min((int)fkCount, MaxFavorKillsPerEpoch);
                            favorKillIds = new List<ulong>(take);
                            for (int fi = 0; fi < fkCount && r.BaseStream.Position + 8 <= r.BaseStream.Length; fi++)
                            {
                                ulong fid = r.ReadUInt64();
                                if (fi < MaxFavorKillsPerEpoch) favorKillIds.Add(fid);
                            }
                        }
                        if (r.BaseStream.Position + 2 <= r.BaseStream.Length)
                        {
                            ushort fpCount = r.ReadUInt16();
                            if (fpCount > 0)
                            {
                                favorKeepFar = new List<ZombieFavorKeepFarFix>(Math.Min((int)fpCount, MaxFavorKeepFarPerEpoch));
                                for (int fi = 0; fi < fpCount && r.BaseStream.Position + 16 <= r.BaseStream.Length; fi++)
                                {
                                    ulong pid = r.ReadUInt64();
                                    float px = r.ReadSingle();
                                    float py = r.ReadSingle();
                                    if (fi < MaxFavorKeepFarPerEpoch)
                                        favorKeepFar.Add(new ZombieFavorKeepFarFix { Id = pid, X = px, Y = py });
                                }
                            }
                        }
                        if (r.BaseStream.Position + 8 <= r.BaseStream.Length)
                        {
                            idTypeCollisions = r.ReadInt32();
                            suspectedIdShiftCount = r.ReadInt32();
                        }
                        if (r.BaseStream.Position + 17 <= r.BaseStream.Length)
                        {
                            hasNearPlayerMetrics = true;
                            nearPlayerCompared = r.ReadInt32();
                            nearPlayerDrifted5 = r.ReadInt32();
                            nearPlayerRms = r.ReadSingle();
                            missingNonZombieOnClient = r.ReadInt32();
                            unalignedBossCount = r.ReadByte();
                        }
                        if (r.BaseStream.Position < r.BaseStream.Length)
                        {
                            structInfAligned = r.ReadByte();
                        }
                        if (r.BaseStream.Position + 4 <= r.BaseStream.Length)
                        {
                            nearPlayerDrifted2 = r.ReadInt32();
                        }
                    }

                    // Baseline-only ACK/NACK reports (from cache-miss or corrupt-baseline skip) must not mutate streak counters.
                    if (hasExplicitAck && comparedCount == 0 && lifeDiffCount == 0 && missingOnClient == 0 && missingOnHost == 0
                        && !exceededThreshold && idTypeCollisions == 0 && suspectedIdShiftCount == 0 && structInfAligned == 0)
                        break;

                    // Disable only the player-favorable keep-far nudges; base-safety favor-kills must
                    // still be forwarded or the host keeps zombies the client never spawned (worse desync).
                    if (!Testing.TestHarnessConfig.EnableZombieFavorAlign)
                        favorKeepFar = null;
                    if ((favorKillIds != null && favorKillIds.Count > 0) || (favorKeepFar != null && favorKeepFar.Count > 0))
                    {
                        _incomingZombieFavorAlignQueue.Enqueue(new PendingZombieFavorAlign
                        {
                            Generation = _asyncGeneration,
                            Tick = pTick,
                            SenderPlayerId = senderId,
                            KillZombieIds = favorKillIds,
                            KeepFarFixes = favorKeepFar
                        });
                    }

                    var peerState = GetOrCreatePeerDesyncState(senderId);

                    // L1 vs L2/L3: deep-fog wilderness zombies (>32 cells from any player unit/building)
                    // are absorbed asynchronously; near-player drift uses un-diluted counts (>2.0 and >0.5 cells)
                    // so stationary non-drifted entities can never mask widespread combat divergence via RMS dilution.
                    bool widePosDrift;
                    if (!IsStrictMode && hasNearPlayerMetrics)
                    {
                        int minWideNearDrifted5 = Math.Max(64, nearPlayerCompared / 8);
                        widePosDrift = nearPlayerDrifted2 >= 40
                            || nearPlayerDrifted5 >= minWideNearDrifted5
                            || (nearPlayerRms >= 2.2f && nearPlayerDrifted5 >= 24);
                    }
                    else
                    {
                        int minWideDrifted5 = Math.Max(40, comparedCount / 100);
                        widePosDrift = rmsDelta >= 2.5f && drifted5 >= minWideDrifted5;
                    }
                    bool significantPosExceed = exceededThreshold && (drifted5 >= 10 || drifted1 >= 25);
                    bool countsAsPosExceed = IsStrictMode ? (significantPosExceed || widePosDrift) : widePosDrift;
                    if (countsAsPosExceed)
                        peerState.ConsecutivePosExceeded++;
                    else
                        peerState.ConsecutivePosExceeded = 0;

                    if (hasNearPlayerMetrics && nearPlayerDrifted2 >= 100)
                        peerState.ConsecutiveSevereNearPosDrift++;
                    else
                        peerState.ConsecutiveSevereNearPosDrift = 0;

                    bool substantiveMissingEntity = hasNearPlayerMetrics
                        ? (missingNonZombieOnClient >= 6 || missingOnClient >= 80 || missingOnHost >= 80)
                        : (missingOnClient >= 10 || missingOnHost >= 20);
                    if (substantiveMissingEntity)
                        peerState.ConsecutiveMissingOnClient++;
                    else
                        peerState.ConsecutiveMissingOnClient = 0;

                    if ((missingOnClient + missingOnHost) >= SevereParallelBattlefieldMissing)
                        peerState.ConsecutiveSevereMissingBattlefield++;
                    else
                        peerState.ConsecutiveSevereMissingBattlefield = 0;

                    if (unalignedBossCount > 0)
                        peerState.ConsecutiveUnalignedBoss++;
                    else
                        peerState.ConsecutiveUnalignedBoss = 0;

                    if (structInfAligned >= 2)
                        peerState.ConsecutiveInfectionCascade++;
                    else
                        peerState.ConsecutiveInfectionCascade = 0;

                    if (structInfAligned >= SevereInfectionL3PerEpoch)
                        peerState.ConsecutiveSevereInfectionCascade++;
                    else
                        peerState.ConsecutiveSevereInfectionCascade = 0;

                    int shiftCollisionMin = Math.Max(16, comparedCount / 80);
                    bool severeIdCollision = idTypeCollisions > MaxIsolatedTypeCollisions || suspectedIdShiftCount >= shiftCollisionMin;
                    if (severeIdCollision)
                    {
                        peerState.ConsecutiveIdCollisions++;
                        peerState.ConsecutiveMildIdCollisions = 0;
                    }
                    else
                    {
                        peerState.ConsecutiveIdCollisions = 0;
                        if (idTypeCollisions > 0)
                            peerState.ConsecutiveMildIdCollisions++;
                        else
                            peerState.ConsecutiveMildIdCollisions = 0;
                    }

                    peerState.LastClientMissingOnClient = missingOnClient;
                    peerState.LastClientMissingOnHost = missingOnHost;

                    double statsNow = DXHelper_Environment.Ticks;
                    bool notablePosDrift = killsApplied > 0 || lifeApplied > 0
                        || missingOnClient >= 5 || missingOnHost >= 5
                        || maxDelta >= 2.0f || exceededThreshold || severeIdCollision
                        || peerState.ConsecutiveMissingOnClient > 0 || peerState.ConsecutivePosExceeded > 0
                        || ModLogger.IsVerbose;
                    if (notablePosDrift || statsNow < _lastPosDriftStatsLogMs || (statsNow - _lastPosDriftStatsLogMs) >= PosAlignLogIntervalMs)
                    {
                        _lastPosDriftStatsLogMs = statsNow;
                        string idColSuffix = (idTypeCollisions > 0 || suspectedIdShiftCount > 0)
                            ? $" IdCol={idTypeCollisions}/{suspectedIdShiftCount}(s={peerState.ConsecutiveIdCollisions}/{peerState.ConsecutiveMildIdCollisions})"
                            : string.Empty;
                        string nearSuffix = hasNearPlayerMetrics
                            ? $" Near(d2={nearPlayerDrifted2},d5={nearPlayerDrifted5},rms={nearPlayerRms:F2},nonZMiss={missingNonZombieOnClient})"
                            : string.Empty;
                        ModLogger.Info(
                            $"[PosDriftStats] Client({senderId}) Tick={pTick} Applied={wasApplied}({appliedCount}/{comparedCount}) " +
                            $"Drifted(>0.001={drifted001}, >0.01={drifted01}, >0.1={drifted1}, >0.5={drifted5}) " +
                            $"MaxDelta={maxDelta:F4} RmsDelta={rmsDelta:F4} Type={maxType} Exceeded={exceededThreshold} Streak={peerState.ConsecutivePosExceeded} " +
                            $"LifeDiff={lifeDiffCount} LifeFix={lifeApplied} Kills={killsApplied} MissingOnHost={missingOnHost} MissingOnClient={missingOnClient} MissingStreak={peerState.ConsecutiveMissingOnClient}{idColSuffix}{nearSuffix}");
                    }

                    // L3: Severe table corruption, severe building infection cascade, or large-scale parallel battlefield penetrates cooldown.
                    bool triggerL3StatsResync = !IsStrictMode && (
                        peerState.ConsecutiveIdCollisions >= IdCollisionReloadStreak
                        || peerState.ConsecutiveSevereInfectionCascade >= InfectionCascadeReloadStreak
                        || (structInfAligned >= SevereInfectionCascadePerEpoch && peerState.ConsecutiveInfectionCascade >= 2)
                        || peerState.ConsecutiveSevereMissingBattlefield >= SevereParallelBattlefieldStreak
                        || peerState.ConsecutiveSevereNearPosDrift >= SevereNearPosL3Streak);

                    // L2: Bidirectional missing entities, moderate infection cascade, near-player drift, unaligned Boss, or sustained mild ID collision.
                    bool triggerMissingResync = !IsStrictMode && peerState.ConsecutiveMissingOnClient >= MissingEntityReloadStreak;
                    bool triggerInfectionCascadeResync = !IsStrictMode && peerState.ConsecutiveInfectionCascade >= InfectionCascadeReloadStreak;
                    bool triggerPosResync = IsStrictMode
                        ? (widePosDrift || peerState.ConsecutivePosExceeded >= 3)
                        : (peerState.ConsecutivePosExceeded >= WidePosReloadStreak);
                    bool triggerBossResync = !IsStrictMode && peerState.ConsecutiveUnalignedBoss >= 3;
                    bool triggerMildIdColResync = !IsStrictMode && peerState.ConsecutiveMildIdCollisions >= MildIdCollisionReloadStreak;

                    if (!IsAnySnapshotSyncActive)
                    {
                        double now = DXHelper_Environment.Ticks;
                        int liveAggro = _hostTickDigests.TryGetValue(pTick, out var hRecSwarm)
                            ? hRecSwarm.Digest.AggroZombieCount
                            : 0;
                        if (triggerL3StatsResync)
                        {
                            string l3Reason = peerState.ConsecutiveIdCollisions >= IdCollisionReloadStreak
                                ? $"IdCollision(typeCol={idTypeCollisions},shifted={suspectedIdShiftCount})"
                                : (peerState.ConsecutiveSevereInfectionCascade >= InfectionCascadeReloadStreak
                                    || (structInfAligned >= SevereInfectionCascadePerEpoch && peerState.ConsecutiveInfectionCascade >= 2))
                                    ? $"SevereInfectionCascade(inf={structInfAligned},streak={peerState.ConsecutiveInfectionCascade})"
                                    : peerState.ConsecutiveSevereMissingBattlefield >= SevereParallelBattlefieldStreak
                                        ? $"ParallelBattlefield(missC={missingOnClient},missH={missingOnHost})"
                                        : $"SevereNearPosDrift(nearD2={nearPlayerDrifted2})";
                            if (EnableAutoResync && (now - _lastAutoResyncTicks >= HardResyncSafetyFloorMs))
                            {
                                _lastAutoResyncTicks = now;
                                ResetTieredResyncState();
                                ModLogger.WarnImmediate($"[CoopSessionManager] L3 Hard Auto-resync triggered for Client({senderId}) at Tick {pTick}: {l3Reason}.");
                                RequestSnapshotBroadcast();
                            }
                            else if (!EnableAutoResync)
                            {
                                EmitManualResyncAdvisoryBanner($"l3:{l3Reason}");
                            }
                        }
                        else if (triggerMissingResync || triggerInfectionCascadeResync || triggerPosResync || triggerBossResync || triggerMildIdColResync)
                        {
                            double requiredCooldown = (triggerMissingResync || triggerInfectionCascadeResync || triggerMildIdColResync)
                                ? StructuralResyncCooldownMs
                                : AutoResyncCooldownMs;
                            bool deferSoftReload = (!IsStrictMode && IsHeavyActiveSwarmForReloadDeferral(liveAggro))
                                || !EnableAutoResync
                                || (now - _lastAutoResyncTicks < requiredCooldown);
                            if (deferSoftReload)
                            {
                                string tag = triggerBossResync
                                    ? $"unalignedBoss({senderId})"
                                    : triggerInfectionCascadeResync
                                        ? $"infectionCascade({senderId},inf={structInfAligned})"
                                        : triggerMildIdColResync
                                            ? $"mildIdCol({senderId},col={idTypeCollisions})"
                                            : (triggerMissingResync ? $"missingEntity({senderId},c={missingOnClient},h={missingOnHost})" : $"nearPlayerPosDrift({senderId},d2={nearPlayerDrifted2})");
                                EmitManualResyncAdvisoryBanner(tag);
                            }
                            else
                            {
                                _lastAutoResyncTicks = now;
                                ResetTieredResyncState();
                                if (triggerInfectionCascadeResync)
                                    ModLogger.WarnImmediate($"[CoopSessionManager] L2 Auto-resync triggered after InfectionCascade({senderId}) at Tick {pTick} (structInfAligned={structInfAligned}, streak={peerState.ConsecutiveInfectionCascade}).");
                                else if (triggerBossResync)
                                    ModLogger.WarnImmediate($"[CoopSessionManager] L2 Auto-resync triggered after UnalignedBoss({senderId}) at Tick {pTick} (bosses={unalignedBossCount}).");
                                else if (triggerMildIdColResync)
                                    ModLogger.WarnImmediate($"[CoopSessionManager] L2 Auto-resync triggered after MildIdCollision({senderId}) at Tick {pTick} (typeCol={idTypeCollisions}).");
                                else if (triggerMissingResync)
                                    ModLogger.WarnImmediate($"[CoopSessionManager] L2 Auto-resync triggered after MissingEntities({senderId}) at Tick {pTick} (MissingNonZ={missingNonZombieOnClient}, MissingOnClient={missingOnClient}, MissingOnHost={missingOnHost}).");
                                else
                                    ModLogger.WarnImmediate($"[CoopSessionManager] L2 Auto-resync triggered after PosDrift({senderId}) at Tick {pTick} (MaxDelta={maxDelta:F4}, NearD2={nearPlayerDrifted2}, NearD5={nearPlayerDrifted5}).");
                                RequestSnapshotBroadcast();
                            }
                        }
                    }
                    break;
                }

                case PacketType.AllyCursorAndCamera:
                {
                    byte hdr = r.ReadByte();
                    bool isCompact = (hdr & 0x80) != 0;
                    byte pid = (byte)(hdr & 0x7F);
                    if (pid == LocalTransportPlayerId) break;

                    PointF mouseWorld;
                    RectangleF camWorld;
                    int peerTick = 0;
                    bool hasPeerTick = false;
                    if (isCompact)
                    {
                        mouseWorld = new PointF(DequantizeCursorCoord(r.ReadUInt16()), DequantizeCursorCoord(r.ReadUInt16()));
                        camWorld = new RectangleF(
                            DequantizeCursorCoord(r.ReadUInt16()),
                            DequantizeCursorCoord(r.ReadUInt16()),
                            DequantizeCursorCoord(r.ReadUInt16()),
                            DequantizeCursorCoord(r.ReadUInt16()));
                        if (r.BaseStream.Position < r.BaseStream.Length)
                        {
                            peerTick = (int)NetCommand.ReadVarUInt32(r);
                            hasPeerTick = true;
                        }
                    }
                    else
                    {
                        mouseWorld = new PointF(r.ReadSingle(), r.ReadSingle());
                        camWorld = new RectangleF(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                        if (r.BaseStream.Position + 4 <= r.BaseStream.Length)
                        {
                            peerTick = r.ReadInt32();
                            hasPeerTick = true;
                        }
                    }

                    var state = new AllyVisualState
                    {
                        PlayerId = pid,
                        MouseWorldPosition = mouseWorld,
                        CameraWorldArea = camWorld,
                        LastUpdatedUtc = DateTime.UtcNow
                    };
                    AllyStates[pid] = state;

                    if (Transport.IsHost && hasPeerTick)
                        UpdatePeerSimTick(senderId, peerTick);

                    // If Host, relay to other clients in 3-player session
                    if (Transport.IsHost && Transport.ConnectedPeers.Count > 2)
                    {
                        Transport.Broadcast(SendChannel.UnreliableSequenced, PacketType.AllyCursorAndCamera, w =>
                        {
                            if (_useCompactWireProtocol)
                            {
                                w.Write((byte)(state.PlayerId | 0x80));
                                w.Write(QuantizeCursorCoord(state.MouseWorldPosition.X));
                                w.Write(QuantizeCursorCoord(state.MouseWorldPosition.Y));
                                w.Write(QuantizeCursorCoord(state.CameraWorldArea.X));
                                w.Write(QuantizeCursorCoord(state.CameraWorldArea.Y));
                                w.Write(QuantizeCursorCoord(state.CameraWorldArea.Width));
                                w.Write(QuantizeCursorCoord(state.CameraWorldArea.Height));
                            }
                            else
                            {
                                w.Write(state.PlayerId);
                                w.Write(state.MouseWorldPosition.X);
                                w.Write(state.MouseWorldPosition.Y);
                                w.Write(state.CameraWorldArea.X);
                                w.Write(state.CameraWorldArea.Y);
                                w.Write(state.CameraWorldArea.Width);
                                w.Write(state.CameraWorldArea.Height);
                            }
                        });
                    }
                    break;
                }

                case PacketType.FactionUnitPosSync:
                {
                    if (!IsControllerUnitPosSyncActive) break;
                    byte wireOwner = r.ReadByte();
                    int gen = r.ReadInt32();
                    int msgTick = r.ReadInt32();
                    ushort count = r.ReadUInt16();
                    if (gen != _asyncGeneration || count == 0 || count > MaxFactionUnitsPerSync) break;

                    var units = new List<FactionUnitPosEntry>(count);
                    for (int i = 0; i < count; i++)
                    {
                        units.Add(new FactionUnitPosEntry
                        {
                            Id = r.ReadUInt64(),
                            X = r.ReadSingle(),
                            Y = r.ReadSingle()
                        });
                    }

                    byte localPid = CommandInterceptor.LocalPlayerId;
                    int maxSlot = MaxFactionSlots;
                    if (Transport.IsHost)
                    {
                        byte senderSlot = GetFactionSlotForTransportId(senderId);
                        if (senderSlot < 1 || senderSlot > maxSlot) senderSlot = wireOwner;
                        if (senderSlot == localPid || (IsMultiFactionActive && FactionOwnershipTracker.IsExiled(senderSlot))) break;

                        _incomingFactionUnitPosQueue.Enqueue(new PendingFactionUnitPosSync
                        {
                            Generation = gen,
                            AuthoritativeOwner = senderSlot,
                            Tick = msgTick,
                            Units = units
                        });

                        var peers = Transport.ConnectedPeers;
                        if (peers != null)
                        {
                            for (int pi = 0; pi < peers.Count; pi++)
                            {
                                var p = peers[pi];
                                if (p == null || p.PlayerId <= 1 || p.PlayerId == senderId) continue;
                                Transport.SendToPeer(p.PlayerId, SendChannel.ReliableOrdered, PacketType.FactionUnitPosSync, w =>
                                {
                                    WriteFactionUnitPosPayload(w, senderSlot, gen, msgTick, units);
                                });
                            }
                        }
                    }
                    else
                    {
                        if (wireOwner != localPid && wireOwner >= 1 && wireOwner <= maxSlot)
                        {
                            _incomingFactionUnitPosQueue.Enqueue(new PendingFactionUnitPosSync
                            {
                                Generation = gen,
                                AuthoritativeOwner = wireOwner,
                                Tick = msgTick,
                                Units = units
                            });
                        }
                    }
                    break;
                }

                case PacketType.ClientZombieKill:
                {
                    if (!IsDirectZombieKillSyncActive) break;
                    int gen = r.ReadInt32();
                    byte wireSlot = r.ReadByte();
                    ushort count = r.ReadUInt16();
                    if (gen != _asyncGeneration || count == 0 || count > MaxDirectZombieKillBatch * 4) break;

                    var ids = new List<ulong>(count);
                    for (int i = 0; i < count; i++)
                        ids.Add(r.ReadUInt64());

                    if (Transport.IsHost)
                    {
                        byte senderSlot = GetFactionSlotForTransportId(senderId);
                        if (senderSlot < 1 || senderSlot > MaxFactionSlots) senderSlot = wireSlot;
                        _incomingClientZombieKillQueue.Enqueue(new PendingClientZombieKill
                        {
                            Generation = gen,
                            SenderSlot = senderSlot,
                            ZombieIds = ids
                        });

                        var peers = Transport.ConnectedPeers;
                        if (peers != null)
                        {
                            for (int pi = 0; pi < peers.Count; pi++)
                            {
                                var p = peers[pi];
                                if (p == null || p.PlayerId <= 1 || p.PlayerId == senderId) continue;
                                Transport.SendToPeer(p.PlayerId, SendChannel.ReliableOrdered, PacketType.ClientZombieKill, w =>
                                {
                                    WriteClientZombieKillPayload(w, gen, senderSlot, ids);
                                });
                            }
                        }
                    }
                    else
                    {
                        byte localPid = CommandInterceptor.LocalPlayerId;
                        if (wireSlot != localPid)
                        {
                            _incomingClientZombieKillQueue.Enqueue(new PendingClientZombieKill
                            {
                                Generation = gen,
                                SenderSlot = wireSlot,
                                ZombieIds = ids
                            });
                        }
                    }
                    break;
                }

                case PacketType.HostBossFastSync:
                {
                    if (Transport.IsHost || !EnableAsyncPosAlign || IsStrictMode) break;
                    int gen = r.ReadInt32();
                    int msgTick = r.ReadInt32();
                    byte count = r.ReadByte();
                    if (gen != _asyncGeneration || count == 0 || count > MaxBossFastSyncEntries) break;

                    var bosses = new List<BossFastSyncEntry>(count);
                    for (int i = 0; i < count; i++)
                    {
                        ulong id = r.ReadUInt64();
                        float x = r.ReadSingle();
                        float y = r.ReadSingle();
                        int life = r.ReadInt32();
                        byte flags = r.ReadByte();
                        ulong tgtId = (flags & 2) != 0 ? r.ReadUInt64() : 0UL;
                        float mx = float.NaN, my = float.NaN;
                        if ((flags & 4) != 0) { mx = r.ReadSingle(); my = r.ReadSingle(); }
                        bosses.Add(new BossFastSyncEntry
                        {
                            Id = id,
                            X = x,
                            Y = y,
                            Life = life,
                            IsAlerted = (flags & 1) != 0,
                            TargetEntityId = tgtId,
                            MoveX = mx,
                            MoveY = my
                        });
                    }
                    _incomingHostBossSyncQueue.Enqueue(new PendingHostBossFastSync
                    {
                        Generation = gen,
                        Tick = msgTick,
                        Bosses = bosses
                    });
                    break;
                }

                case PacketType.L2ManualResyncAdvisory:
                {
                    if (Transport.IsHost) break;
                    string reasonTag = r.ReadString();
                    ShowLocalL2ManualAdvisoryBanner(reasonTag, fromHostBroadcast: true);
                    break;
                }

                case PacketType.TacticalPing:
                {
                    byte pid = r.ReadByte();
                    int cellX = r.ReadInt32();
                    int cellY = r.ReadInt32();
                    string label = r.ReadString();
                    if (Transport != null && pid == CommandInterceptor.LocalPlayerId) break;

                    AllyOverlayRenderer.TriggerMinimapAndGroundPing(pid, new Point(cellX, cellY), label);

                    // If Host, relay to other clients in 3-player session
                    if (Transport != null && Transport.IsHost && Transport.ConnectedPeers.Count > 2)
                    {
                        Transport.Broadcast(SendChannel.ReliableCommand, PacketType.TacticalPing, w =>
                        {
                            w.Write(pid);
                            w.Write(cellX);
                            w.Write(cellY);
                            w.Write(label);
                        });
                    }
                    break;
                }

                case PacketType.RttPing:
                {
                    if (Transport == null || Transport.IsHost) break;
                    uint seq = r.ReadUInt32();
                    long hostTs = r.ReadInt64();
                    if (r.BaseStream.Position + 4 <= r.BaseStream.Length)
                    {
                        float hostRtt = r.ReadSingle();
                        if (hostRtt >= 0f && hostRtt < 5000f)
                            CurrentSmoothedRttMs = hostRtt;
                    }
                    if (r.BaseStream.Position + 2 <= r.BaseStream.Length)
                    {
                        byte hostInputDelay = r.ReadByte();
                        byte linkCount = r.ReadByte();
                        if (!IsInSyncedLevel && hostInputDelay >= MinInputDelayTicks && hostInputDelay <= MaxInputDelayTicks)
                            InputDelayTicks = hostInputDelay;

                        _syncedRoomPeerLinks.Clear();
                        for (int i = 0; i < linkCount && r.BaseStream.Position < r.BaseStream.Length; i++)
                        {
                            byte pid = r.ReadByte();
                            string path = r.ReadString();
                            float rawRtt = r.ReadSingle();
                            double est = ComputeEstimatedActualDelayMs(rawRtt, InputDelayTicks, linkCount);
                            _syncedRoomPeerLinks[pid] = new RoomPeerLinkSnapshot
                            {
                                PlayerId = pid,
                                PathSummary = path,
                                RawRttMs = rawRtt,
                                EstimatedActualDelayMs = est
                            };
                            if (pid == Transport.LocalPlayerId && rawRtt >= 0f && rawRtt < 5000f)
                            {
                                LocalRttToHostMs = rawRtt;
                                (UnwrapTransport() as SteamP2PTransport)?.NotifyPeerLiveRttSample(1, rawRtt);
                            }
                        }
                        if (r.BaseStream.Position < r.BaseStream.Length)
                        {
                            byte bulkCount = r.ReadByte();
                            for (int i = 0; i < bulkCount && r.BaseStream.Position < r.BaseStream.Length; i++)
                            {
                                byte pid = r.ReadByte();
                                string bulkPath = r.ReadString();
                                uint bulkKbps = r.ReadUInt32();
                                if (_syncedRoomPeerLinks.TryGetValue(pid, out var existing))
                                {
                                    existing.BulkPathSummary = bulkPath;
                                    existing.BulkKbps = bulkKbps;
                                }
                            }
                            if (r.BaseStream.Position + 2 <= r.BaseStream.Length)
                            {
                                _syncedRoomBottleneckPid = r.ReadByte();
                                _syncedRoomBottleneckKind = r.ReadByte();
                            }
                        }
                    }
                    DeterministicSandboxPatches.GetPerfMetrics(out double localMspt, out _);
                    double localFrameMs = DeterministicSandboxPatches.DiagAvgFrameMs;
                    ushort encMsptX10 = (ushort)Math.Min(60000, Math.Max(0, (int)Math.Round(localMspt * 10.0)));
                    ushort encFrameX10 = (ushort)Math.Min(60000, Math.Max(0, (int)Math.Round(localFrameMs * 10.0)));
                    Transport.SendToPeer(1, SendChannel.UnreliableSequenced, PacketType.RttPong, w =>
                    {
                        w.Write(seq);
                        w.Write(hostTs);
                        w.Write(DXGame.Current?.IAIterationInt ?? 0);
                        w.Write(encMsptX10);
                        w.Write(encFrameX10);
                    });
                    break;
                }

                case PacketType.RttPong:
                {
                    if (Transport == null || !Transport.IsHost) break;
                    uint seq = r.ReadUInt32();
                    long hostTs = r.ReadInt64();
                    if (r.BaseStream.Position + 4 <= r.BaseStream.Length)
                    {
                        int clientTick = r.ReadInt32();
                        UpdatePeerSimTick(senderId, clientTick);
                    }
                    if (r.BaseStream.Position + 4 <= r.BaseStream.Length)
                    {
                        double cMspt = r.ReadUInt16() * 0.1;
                        double cFrame = r.ReadUInt16() * 0.1;
                        if (cMspt >= 0.0 && cMspt <= 2000.0)
                        {
                            _peerSmoothedMsptMs[senderId] = _peerSmoothedMsptMs.TryGetValue(senderId, out double prevM) && prevM > 0.0
                                ? prevM * 0.70 + cMspt * 0.30
                                : cMspt;
                        }
                        if (cFrame >= 0.0 && cFrame <= 2000.0)
                        {
                            _peerSmoothedFrameMs[senderId] = _peerSmoothedFrameMs.TryGetValue(senderId, out double prevF) && prevF > 0.0
                                ? prevF * 0.70 + cFrame * 0.30
                                : cFrame;
                        }
                    }
                    double rttMs = (Stopwatch.GetTimestamp() - hostTs) * 1000.0 / Stopwatch.Frequency;
                    if (rttMs < 0.0 || rttMs > 2000.0 || double.IsNaN(rttMs) || double.IsInfinity(rttMs))
                        break;

                    double sample = Math.Min(rttMs, 1500.0);
                    if (!_peerSmoothedRttMs.TryGetValue(senderId, out double prev))
                    {
                        if (Transport is ITransportDiagnostics rttDiag
                            && rttDiag.TryGetPeerDiagnostics(senderId, out var rttPeerDiag)
                            && rttPeerDiag.IsDirectUdp && rttPeerDiag.DirectRttMs > 0.0)
                        {
                            prev = rttPeerDiag.DirectRttMs + 16.0;
                            double initAlpha = sample <= prev ? 0.40 : 0.18;
                            _peerSmoothedRttMs[senderId] = (1.0 - initAlpha) * prev + initAlpha * sample;
                        }
                        else
                        {
                            _peerSmoothedRttMs[senderId] = sample;
                        }
                    }
                    else
                    {
                        // Bias toward faster samples so occasional slow Client render frames don't inflate InputDelayTicks.
                        double alpha = sample <= prev ? 0.40 : 0.14;
                        _peerSmoothedRttMs[senderId] = (1.0 - alpha) * prev + alpha * sample;
                    }
                    (UnwrapTransport() as SteamP2PTransport)?.NotifyPeerLiveRttSample(senderId, sample);

                    _peerRttSampleTicks[senderId] = DXHelper_Environment.Ticks;
                    UpdateAdaptiveInputDelay();
                    break;
                }
            }
        }

        private static void CacheTickPositions(
            int tick,
            List<StateHasher.EntityPosSample> samples,
            in StateHasher.LevelStateSnapshotDigest digest,
            List<StateHasher.ProdQueueSample> prodQueues)
        {
            if (samples == null) return;
            _tickPosCache[tick] = samples;

            var snap = new EconSnapshot
            {
                Gold = digest.Gold,
                Wood = digest.Wood,
                Stone = digest.Stone,
                Iron = digest.Iron,
                Oil = digest.Oil
            };
            bool isMulti = IsMultiFactionActive && FactionContextManager.IsInitialized;
            if (isMulti)
                FactionContextManager.PushContext(1);
            try
            {
                if (GameBridge.ReadRawLevelEconomyState(out var raw))
                {
                    snap.FoodReserved = raw.FoodReserved;
                    snap.WorkersReserved = raw.WorkersReserved;
                    snap.EnergyReserved = raw.EnergyReserved;
                    snap.WoodProdRes = raw.WoodProdRes;
                    snap.StoneProdRes = raw.StoneProdRes;
                    snap.IronProdRes = raw.IronProdRes;
                    snap.OilProdRes = raw.OilProdRes;
                }
            }
            finally
            {
                if (isMulti)
                    FactionContextManager.PopContext();
            }

            if (isMulti)
            {
                FactionContextManager.FlushActiveOwnerFromLevelState();
                const int maxP = 3;
                var list = new List<FactionEconEntry>(maxP);
                for (byte p = 1; p <= maxP; p++)
                {
                    if (!FactionOwnershipTracker.IsSlotParticipating(p)) continue;
                    var ledger = FactionContextManager.GetLedger(p);
                    if (ledger == null) continue;
                    var le = ledger.Economy;
                    list.Add(new FactionEconEntry
                    {
                        PlayerId = p,
                        Gold = le.Gold,
                        Wood = le.Wood,
                        Stone = le.Stone,
                        Iron = le.Iron,
                        Oil = le.Oil,
                        FoodReserved = le.FoodReserved,
                        WorkersReserved = le.WorkersReserved,
                        EnergyReserved = le.EnergyReserved,
                        WoodProdRes = le.WoodProdRes,
                        StoneProdRes = le.StoneProdRes,
                        IronProdRes = le.IronProdRes,
                        OilProdRes = le.OilProdRes,
                        Techs = CaptureSortedTechEntries(ledger.OnlyOneExecutedCommands)
                    });
                }
                if (list.Count > 0)
                    snap.Factions = list.ToArray();
            }
            else
            {
                snap.Techs = CaptureSortedTechEntries(GameBridge.GetLevelOnlyOneCommandsDict());
            }

            if (CoopTechManager.IsFeatureEnabled)
            {
                snap.HasCoopTechState = true;
                snap.CoopTechPackedState = CoopTechManager.GetAuthorityDigestU64();
            }

            _tickEconCache[tick] = snap;
            if (prodQueues != null && prodQueues.Count > 0)
                _tickProdCache[tick] = prodQueues;
            else
                _tickProdCache.Remove(tick);

            _tickPosCacheOrder.Enqueue(tick);
            while (_tickPosCacheOrder.Count > 16)
            {
                int old = _tickPosCacheOrder.Dequeue();
                _tickPosCache.Remove(old);
                _tickEconCache.Remove(old);
                _tickProdCache.Remove(old);
            }
        }

        private static TechEntry[] CaptureSortedTechEntries(Dictionary<int, int> dict)
        {
            if (dict == null || dict.Count == 0) return null;
            List<TechEntry> list = null;
            foreach (var kv in dict)
            {
                if (kv.Key == 0 || kv.Value <= 0) continue;
                (list ?? (list = new List<TechEntry>(dict.Count))).Add(new TechEntry { CommandId = kv.Key, Count = kv.Value });
            }
            if (list == null || list.Count == 0) return null;
            if (list.Count > 1)
                list.Sort((a, b) => a.CommandId.CompareTo(b.CommandId));
            return list.ToArray();
        }

        private static void WriteTechEntries(BinaryWriter bw, TechEntry[] techs, bool compact)
        {
            int count = techs != null ? techs.Length : 0;
            if (compact)
                NetCommand.WriteVarUInt32(bw, (uint)count);
            else
                bw.Write(count);
            for (int i = 0; i < count; i++)
            {
                if (compact)
                {
                    NetCommand.WriteZigZagVarInt32(bw, techs[i].CommandId);
                    NetCommand.WriteZigZagVarInt32(bw, techs[i].Count);
                }
                else
                {
                    bw.Write(techs[i].CommandId);
                    bw.Write(techs[i].Count);
                }
            }
        }

        private static TechEntry[] ReadTechEntries(BinaryReader br, bool compact)
        {
            int count = compact ? (int)NetCommand.ReadVarUInt32(br) : br.ReadInt32();
            if (count <= 0) return null;
            if (count > 8192) throw new InvalidDataException($"Invalid PosDriftSync tech count={count}");
            var arr = new TechEntry[count];
            for (int i = 0; i < count; i++)
            {
                arr[i] = new TechEntry
                {
                    CommandId = compact ? NetCommand.ReadZigZagVarInt32(br) : br.ReadInt32(),
                    Count = compact ? NetCommand.ReadZigZagVarInt32(br) : br.ReadInt32()
                };
            }
            return arr;
        }

        private static void WriteCoopTechAsyncState(BinaryWriter bw, in EconSnapshot snap)
        {
            if (!snap.HasCoopTechState)
            {
                bw.Write((byte)0);
                return;
            }
            byte wf = (byte)(snap.CoopTechPackedState & 0x03UL);
            byte count = (byte)Math.Min(7, CoopLimits.MaxFactions);
            bw.Write((byte)(1 | (wf << 1) | (count << 3)));
            for (int p = 1; p <= count; p++)
                bw.Write((byte)((snap.CoopTechPackedState >> (p * 8)) & 0xFFUL));
        }

        private static void ReadCoopTechAsyncState(BinaryReader br, ref EconSnapshot snap)
        {
            byte flags = br.ReadByte();
            if ((flags & 1) == 0)
            {
                snap.HasCoopTechState = false;
                snap.CoopTechPackedState = 0UL;
                return;
            }
            snap.HasCoopTechState = true;
            ulong packed = (ulong)((flags >> 1) & 0x03);
            int count = (flags >> 3) & 0x1F;
            if (count == 0) count = 3; // legacy 3-slot wire compat
            for (int p = 1; p <= count; p++)
            {
                byte m = br.ReadByte();
                if (p <= 7)
                    packed |= ((ulong)m) << (p * 8);
            }
            snap.CoopTechPackedState = packed;
        }

        private static void AppendTechDiffs(byte pid, TechEntry[] hostTechs, TechEntry[] clientTechs, ref List<TechFixItem> fixes)
        {
            int hi = 0, ci = 0;
            int hLen = hostTechs != null ? hostTechs.Length : 0;
            int cLen = clientTechs != null ? clientTechs.Length : 0;
            while (hi < hLen || ci < cLen)
            {
                int hId = hi < hLen ? hostTechs[hi].CommandId : int.MaxValue;
                int cId = ci < cLen ? clientTechs[ci].CommandId : int.MaxValue;
                if (hId == cId)
                {
                    if (hostTechs[hi].Count != clientTechs[ci].Count)
                    {
                        (fixes ?? (fixes = new List<TechFixItem>(4))).Add(new TechFixItem
                        {
                            PlayerId = pid,
                            CommandId = hId,
                            ExpectedClientCount = clientTechs[ci].Count,
                            HostCount = hostTechs[hi].Count
                        });
                    }
                    hi++;
                    ci++;
                }
                else if (hId < cId)
                {
                    (fixes ?? (fixes = new List<TechFixItem>(4))).Add(new TechFixItem
                    {
                        PlayerId = pid,
                        CommandId = hId,
                        ExpectedClientCount = 0,
                        HostCount = hostTechs[hi].Count
                    });
                    hi++;
                }
                else
                {
                    (fixes ?? (fixes = new List<TechFixItem>(4))).Add(new TechFixItem
                    {
                        PlayerId = pid,
                        CommandId = cId,
                        ExpectedClientCount = clientTechs[ci].Count,
                        HostCount = 0
                    });
                    ci++;
                }
            }
        }

        private static void WriteStage1DigestReport(BinaryWriter w, in StateHasher.LevelStateSnapshotDigest d, List<OwnedUnitPosSample> ownedUnits, long idCounter)
        {
            NetCommand.WriteVarUInt32(w, (uint)Math.Max(0, d.SimTick));
            NetCommand.WriteVarUInt32(w, (uint)Math.Max(0, d.GameTimeMs));
            NetCommand.WriteVarUInt32(w, (uint)Math.Max(0, d.EntityCount));
            NetCommand.WriteVarUInt32(w, (uint)Math.Max(0, d.AggroZombieCount));
            NetCommand.WriteVarUInt32(w, (uint)Math.Max(0, d.ProjectileCount));
            NetCommand.WriteVarUInt32(w, (uint)Math.Max(0, d.QueuedOrderCount));
            w.Write(d.FullHash);
            w.Write(d.HardHash);
            w.Write(d.PosChecksum);
            w.Write(d.LifeChecksum);
            w.Write(d.CoarsePosChecksum);
            w.Write(ComputeDetailMixHash(in d, ownedUnits));
            w.Write(idCounter);
            NetCommand.WriteVarUInt32(w, (uint)Math.Max(0, d.NonZombieEntityCount));
            w.Write(d.CommandCenterStateHash);
        }

        private static TickDigestRecord ReadStage1DigestReport(BinaryReader r)
        {
            var d = new StateHasher.LevelStateSnapshotDigest
            {
                SimTick = (int)NetCommand.ReadVarUInt32(r),
                GameTimeMs = (int)NetCommand.ReadVarUInt32(r),
                EntityCount = (int)NetCommand.ReadVarUInt32(r),
                AggroZombieCount = (int)NetCommand.ReadVarUInt32(r),
                ProjectileCount = (int)NetCommand.ReadVarUInt32(r),
                QueuedOrderCount = (int)NetCommand.ReadVarUInt32(r),
                FullHash = r.ReadUInt64(),
                HardHash = r.ReadUInt64(),
                PosChecksum = r.ReadInt64(),
                LifeChecksum = r.ReadInt64(),
                CoarsePosChecksum = r.ReadInt64(),
            };
            ulong detailMix = r.ReadUInt64();
            long idCounter = r.ReadInt64();
            if (r.BaseStream.Position < r.BaseStream.Length)
            {
                d.NonZombieEntityCount = (int)NetCommand.ReadVarUInt32(r);
                if (r.BaseStream.Position + 8 <= r.BaseStream.Length)
                    d.CommandCenterStateHash = r.ReadUInt64();
            }
            return new TickDigestRecord
            {
                Digest = d,
                Summary = null,
                OwnedUnits = null,
                SyncedIdCounter = idCounter,
                HasFullDetail = false,
                DetailMixHash = detailMix
            };
        }

        private static void WriteStage2DetailResponse(BinaryWriter w, int tick, ClientEpochDetailEntry entry)
        {
            w.Write(tick);
            bool found = entry != null;
            w.Write(found);
            if (!found) return;

            var d = entry.Digest;
            NetCommand.WriteZigZagVarInt32(w, d.Gold);
            NetCommand.WriteZigZagVarInt32(w, d.Wood);
            NetCommand.WriteZigZagVarInt32(w, d.Stone);
            NetCommand.WriteZigZagVarInt32(w, d.Iron);
            NetCommand.WriteZigZagVarInt32(w, d.Oil);
            w.Write(d.ZombieAggroChecksum);
            w.Write(d.ProjectileChecksum);
            w.Write(d.ProductionChecksum);
            w.Write(d.ReservationChecksum);

            WriteBucketArray(w, d.PosBuckets);
            WriteBucketArray(w, d.LifeBuckets);
            WriteBucketArray(w, d.EntityBuckets);

            var owned = entry.OwnedUnits;
            int ownedCount = owned != null ? Math.Min(owned.Count, MaxReverseAlignUnitsPerReport) : 0;
            w.Write((ushort)ownedCount);
            for (int i = 0; i < ownedCount; i++)
            {
                w.Write(owned[i].Id);
                w.Write(owned[i].X);
                w.Write(owned[i].Y);
            }
        }

        private static void WriteBucketArray(BinaryWriter w, ulong[] arr)
        {
            int len = arr?.Length ?? 0;
            w.Write((ushort)len);
            for (int i = 0; i < len; i++)
                w.Write(arr[i]);
        }

        private static void MergeStage2DetailResponse(BinaryReader r, out int tick, byte senderId)
        {
            tick = r.ReadInt32();
            bool found = r.ReadBoolean();
            if (!_clientTickDigests.TryGetValue(tick, out var byPeer) || !byPeer.TryGetValue(senderId, out var rec))
                return;

            if (found)
            {
                rec.Digest.Gold = NetCommand.ReadZigZagVarInt32(r);
                rec.Digest.Wood = NetCommand.ReadZigZagVarInt32(r);
                rec.Digest.Stone = NetCommand.ReadZigZagVarInt32(r);
                rec.Digest.Iron = NetCommand.ReadZigZagVarInt32(r);
                rec.Digest.Oil = NetCommand.ReadZigZagVarInt32(r);
                rec.Digest.ZombieAggroChecksum = r.ReadInt64();
                rec.Digest.ProjectileChecksum = r.ReadInt64();
                rec.Digest.ProductionChecksum = r.ReadInt64();
                rec.Digest.ReservationChecksum = r.ReadInt64();
                rec.Digest.PosBuckets = ReadBucketArray(r);
                rec.Digest.LifeBuckets = ReadBucketArray(r);
                rec.Digest.EntityBuckets = ReadBucketArray(r);

                if (r.BaseStream.Position + 2 <= r.BaseStream.Length)
                {
                    ushort ownedCount = r.ReadUInt16();
                    if (ownedCount > 0 && r.BaseStream.Position + ownedCount * 16L <= r.BaseStream.Length)
                    {
                        var ownedUnits = new List<OwnedUnitPosSample>(ownedCount);
                        for (int i = 0; i < ownedCount; i++)
                        {
                            ownedUnits.Add(new OwnedUnitPosSample
                            {
                                Id = r.ReadUInt64(),
                                X = r.ReadSingle(),
                                Y = r.ReadSingle()
                            });
                        }
                        rec.OwnedUnits = ownedUnits;
                        if (EnableAsyncPosAlign)
                        {
                            _incomingReverseAlignQueue.Enqueue(new PendingReverseAlignApply
                            {
                                Generation = _asyncGeneration,
                                SenderPlayerId = senderId,
                                Tick = tick,
                                Units = ownedUnits
                            });
                        }
                    }
                }
                rec.DetailUnavailable = false;
                rec.HasFullDetail = true;
            }
            else
            {
                rec.DetailUnavailable = true;
                rec.HasFullDetail = false;
            }
        }

        private static void WriteDigestReport(BinaryWriter w, in StateHasher.LevelStateSnapshotDigest d, string summary, List<OwnedUnitPosSample> ownedUnits = null, long idCounter = 0L)
        {
            w.Write(d.SimTick);
            w.Write(d.GameTimeMs);
            w.Write(d.Gold);
            w.Write(d.Wood);
            w.Write(d.Stone);
            w.Write(d.Iron);
            w.Write(d.Oil);
            w.Write(d.EntityCount);
            w.Write(d.ProjectileCount);
            w.Write(d.QueuedOrderCount);
            w.Write(d.AggroZombieCount);
            w.Write(d.PosChecksum);
            w.Write(d.CoarsePosChecksum);
            w.Write(d.LifeChecksum);
            w.Write(d.ZombieAggroChecksum);
            w.Write(d.ProjectileChecksum);
            w.Write(d.ProductionChecksum);
            w.Write(d.ReservationChecksum);
            w.Write(d.HardHash);
            w.Write(d.FullHash);
            w.Write(summary ?? string.Empty);

            int bucketLen = d.PosBuckets?.Length ?? 0;
            w.Write((ushort)bucketLen);
            for (int i = 0; i < bucketLen; i++)
                w.Write(d.PosBuckets[i]);

            int lifeLen = d.LifeBuckets?.Length ?? 0;
            w.Write((ushort)lifeLen);
            for (int i = 0; i < lifeLen; i++)
                w.Write(d.LifeBuckets[i]);

            int entLen = d.EntityBuckets?.Length ?? 0;
            w.Write((ushort)entLen);
            for (int i = 0; i < entLen; i++)
                w.Write(d.EntityBuckets[i]);

            int ownedCount = ownedUnits != null ? Math.Min(ownedUnits.Count, MaxReverseAlignUnitsPerReport) : 0;
            w.Write((ushort)ownedCount);
            for (int i = 0; i < ownedCount; i++)
            {
                w.Write(ownedUnits[i].Id);
                w.Write(ownedUnits[i].X);
                w.Write(ownedUnits[i].Y);
            }
            w.Write(idCounter);
            w.Write(d.NonZombieEntityCount);
            w.Write(d.CommandCenterStateHash);
        }

        private static TickDigestRecord ReadDigestReport(BinaryReader r)
        {
            var d = new StateHasher.LevelStateSnapshotDigest
            {
                SimTick = r.ReadInt32(),
                GameTimeMs = r.ReadInt32(),
                Gold = r.ReadInt32(),
                Wood = r.ReadInt32(),
                Stone = r.ReadInt32(),
                Iron = r.ReadInt32(),
                Oil = r.ReadInt32(),
                EntityCount = r.ReadInt32(),
                ProjectileCount = r.ReadInt32(),
                QueuedOrderCount = r.ReadInt32(),
                AggroZombieCount = r.ReadInt32(),
                PosChecksum = r.ReadInt64(),
                CoarsePosChecksum = r.ReadInt64(),
                LifeChecksum = r.ReadInt64(),
                ZombieAggroChecksum = r.ReadInt64(),
                ProjectileChecksum = r.ReadInt64(),
                ProductionChecksum = r.ReadInt64(),
                ReservationChecksum = r.ReadInt64(),
                HardHash = r.ReadUInt64(),
                FullHash = r.ReadUInt64(),
            };
            string summary = r.BaseStream.Position < r.BaseStream.Length ? r.ReadString() : string.Empty;
            d.PosBuckets = ReadBucketArray(r);
            d.LifeBuckets = ReadBucketArray(r);
            d.EntityBuckets = ReadBucketArray(r);

            List<OwnedUnitPosSample> ownedUnits = null;
            if (r.BaseStream.Position + 2 <= r.BaseStream.Length)
            {
                ushort ownedCount = r.ReadUInt16();
                if (ownedCount > 0 && r.BaseStream.Position + ownedCount * 16L <= r.BaseStream.Length)
                {
                    ownedUnits = new List<OwnedUnitPosSample>(ownedCount);
                    for (int i = 0; i < ownedCount; i++)
                    {
                        ownedUnits.Add(new OwnedUnitPosSample
                        {
                            Id = r.ReadUInt64(),
                            X = r.ReadSingle(),
                            Y = r.ReadSingle()
                        });
                    }
                }
            }
            long idCounter = 0L;
            if (r.BaseStream.Position + 8 <= r.BaseStream.Length)
                idCounter = r.ReadInt64();
            if (r.BaseStream.Position + 12 <= r.BaseStream.Length)
            {
                d.NonZombieEntityCount = r.ReadInt32();
                d.CommandCenterStateHash = r.ReadUInt64();
            }
            return new TickDigestRecord { Digest = d, Summary = summary, OwnedUnits = ownedUnits, SyncedIdCounter = idCounter };
        }

        private static ulong[] ReadBucketArray(BinaryReader r)
        {
            if (r.BaseStream.Position + 2 > r.BaseStream.Length) return null;
            ushort bucketLen = r.ReadUInt16();
            if (bucketLen > 0 && r.BaseStream.Position + bucketLen * 8L <= r.BaseStream.Length)
            {
                var arr = new ulong[bucketLen];
                for (int i = 0; i < bucketLen; i++)
                    arr[i] = r.ReadUInt64();
                return arr;
            }
            return null;
        }

        private static ushort ComputeDiffBucketMask(
            in StateHasher.LevelStateSnapshotDigest host,
            in StateHasher.LevelStateSnapshotDigest client)
        {
            return DiffMask(host.PosBuckets, client.PosBuckets);
        }

        private static ushort ComputeLifeOrEntityDiffBucketMask(
            in StateHasher.LevelStateSnapshotDigest host,
            in StateHasher.LevelStateSnapshotDigest client)
        {
            return (ushort)(DiffMask(host.LifeBuckets, client.LifeBuckets)
                | DiffMask(host.EntityBuckets, client.EntityBuckets));
        }

        private static ushort DiffMask(ulong[] a, ulong[] b)
        {
            if (a == null || b == null ||
                a.Length != StateHasher.BucketCount ||
                b.Length != StateHasher.BucketCount)
            {
                return 0xFFFF;
            }

            ushort mask = 0;
            for (int i = 0; i < StateHasher.BucketCount; i++)
            {
                if (a[i] != b[i])
                    mask |= (ushort)(1 << i);
            }
            return mask;
        }

        private static void VerifyTickChecksum(int tick)
        {
            if (!_hostTickDigests.TryGetValue(tick, out TickDigestRecord hostRec)) return;
            if (!_clientTickDigests.TryGetValue(tick, out var byPeer) || byPeer.Count == 0) return;

            var host = hostRec.Digest;
            var resolvedPeers = new List<byte>();

            foreach (var kv in byPeer)
            {
                byte senderId = kv.Key;
                var client = kv.Value.Digest;
                var peerState = GetOrCreatePeerDesyncState(senderId);

                if (host.FullHash == client.FullHash)
                {
                    resolvedPeers.Add(senderId);
                    peerState.VerifiedChecksumCycles++;
                    peerState.ResetChecksumMatchStreaks();
                    double matchNow = DXHelper_Environment.Ticks;
                    bool stateRecovered = !string.Equals(_lastChecksumLogKind, "MATCH", StringComparison.Ordinal);
                    if (stateRecovered || ModLogger.IsVerbose || matchNow < _lastChecksumMatchLogMs || (matchNow - _lastChecksumMatchLogMs) >= ChecksumSummaryIntervalMs)
                    {
                        string suffix = _suppressedChecksumMatchCount > 0 ? $" (+{_suppressedChecksumMatchCount} consecutive MATCH)" : string.Empty;
                        _suppressedChecksumMatchCount = 0;
                        _lastChecksumLogKind = "MATCH";
                        _lastChecksumMatchLogMs = matchNow;
                        ModLogger.Info($"[StateChecksum] Tick {tick} MATCH (0x{host.FullHash:X16}) with Client({senderId}).{suffix}");
                    }
                    else
                    {
                        _suppressedChecksumMatchCount++;
                    }
                    continue;
                }

                // Stage 2 pull: if compact Stage 1 detected a hash difference and buckets/res detail
                // have not yet arrived, request full diagnostic + bucket payload before running triage.
                if (!kv.Value.HasFullDetail && !kv.Value.DetailUnavailable)
                {
                    double nowReq = DXHelper_Environment.Ticks;
                    if (!kv.Value.DetailRequested)
                    {
                        kv.Value.DetailRequested = true;
                        kv.Value.DetailRequestedAtMs = nowReq;
                        Transport.SendToPeer(senderId, SendChannel.ReliableCommand, PacketType.StateChecksumDetailRequest, w => w.Write(tick));
                        continue;
                    }
                    if (nowReq >= kv.Value.DetailRequestedAtMs && (nowReq - kv.Value.DetailRequestedAtMs) < 3000.0)
                        continue;
                }

                bool hasStage2Detail = kv.Value.HasFullDetail && !kv.Value.DetailUnavailable;
                resolvedPeers.Add(senderId);
                if (hasStage2Detail)
                    peerState.VerifiedChecksumCycles++;
                string hostSummary = hostRec.Summary ?? FormatDigestSummary(in host);
                string clientSummary = kv.Value.Summary ?? FormatDigestSummary(in client);

                bool idCounterDrifted = hostRec.SyncedIdCounter != 0L && kv.Value.SyncedIdCounter != 0L
                    && hostRec.SyncedIdCounter != kv.Value.SyncedIdCounter;
                long absIdCounterDelta = idCounterDrifted ? Math.Abs(hostRec.SyncedIdCounter - kv.Value.SyncedIdCounter) : 0L;
                if (idCounterDrifted)
                {
                    long idDelta = hostRec.SyncedIdCounter - kv.Value.SyncedIdCounter;
                    ModLogger.Warn($"[StateChecksum] ID COUNTER DRIFT at Tick {tick}: Host={hostRec.SyncedIdCounter}, Client({senderId})={kv.Value.SyncedIdCounter}, delta={idDelta}");
                    double healNow = DXHelper_Environment.Ticks;
                    if (!IsStrictMode
                        && IsSessionActive && IsInSyncedLevel && !IsGameplayInputLocked
                        && Math.Abs(idDelta) <= 8192L
                        && (healNow < _lastSyncedIdCounterHealTicks || (healNow - _lastSyncedIdCounterHealTicks) >= 4000.0))
                    {
                        long maxPeerCounter = Math.Max(hostRec.SyncedIdCounter, kv.Value.SyncedIdCounter);
                        foreach (var pkv in byPeer)
                        {
                            if (pkv.Value.SyncedIdCounter > maxPeerCounter)
                                maxPeerCounter = pkv.Value.SyncedIdCounter;
                        }
                        long targetCounter = Math.Max(LockstepClock.CurrentSyncedEntityIdCounter, maxPeerCounter) + 2048L;
                        if (targetCounter > 0L && (ulong)targetCounter < 0x3FFFFFFFFFFFFFFFUL - 1024UL)
                        {
                            _lastSyncedIdCounterHealTicks = healNow;
                            OnLocalCommandCaptured(new NetCommand
                            {
                                Type = NetCommandType.SyncEntityIdCounter,
                                PlayerId = 1,
                                TargetEntityId = (ulong)targetCounter
                            });
                        }
                    }
                }

                bool lifeDiff = host.LifeChecksum != client.LifeChecksum;
                bool aggroCountDiff = host.AggroZombieCount != client.AggroZombieCount;
                bool aggroDiff = hasStage2Detail
                    ? (host.ZombieAggroChecksum != client.ZombieAggroChecksum || aggroCountDiff)
                    : aggroCountDiff;
                bool entityDiff = host.EntityCount != client.EntityCount;
                bool timeDiff = host.GameTimeMs != client.GameTimeMs;
                bool resAmountDiff = hasStage2Detail && (host.Gold != client.Gold || host.Wood != client.Wood || host.Stone != client.Stone
                    || host.Iron != client.Iron || host.Oil != client.Oil);
                bool resvDiff = hasStage2Detail && host.ReservationChecksum != client.ReservationChecksum;
                bool prodDiff = hasStage2Detail && (host.ProductionChecksum != client.ProductionChecksum || host.QueuedOrderCount != client.QueuedOrderCount);
                bool econAsyncDiff = hasStage2Detail && (resAmountDiff || resvDiff || prodDiff);
                bool econCoreDiff = timeDiff || econAsyncDiff;
                bool econDiff = econCoreDiff;
                bool projDiff = hasStage2Detail
                    ? (host.ProjectileCount != client.ProjectileCount || host.ProjectileChecksum != client.ProjectileChecksum)
                    : (host.ProjectileCount != client.ProjectileCount);
                bool posDiff = host.PosChecksum != client.PosChecksum;
                bool coarsePosDiff = host.CoarsePosChecksum != client.CoarsePosChecksum;

                int entityTol = Math.Min(64, Math.Max(20, host.EntityCount / 300));
                int aggroTol = Math.Max(15, host.AggroZombieCount / 10);
                int absEntityDelta = Math.Abs(host.EntityCount - client.EntityCount);
                int absAggroDelta = Math.Abs(host.AggroZombieCount - client.AggroZombieCount);

                // In async_align mode, sub-tile solver nudges or minor combat timing can briefly
                // shift alerted zombie states within aggroTol without altering HP, entity counts,
                // coarse grid cells, or economy. Treat that as soft drift for async pos alignment
                // instead of stalling both players with a 6.5s full-game snapshot reload.
                bool softAggroDrift = !IsStrictMode
                    && aggroDiff && absAggroDelta <= aggroTol
                    && !lifeDiff && !entityDiff && !econDiff && !coarsePosDiff;

                bool hardCoreDiff = lifeDiff || entityDiff || econDiff || (aggroDiff && !softAggroDrift);
                bool majorStateDiff = econCoreDiff
                    || absEntityDelta > entityTol
                    || absAggroDelta > aggroTol;
                double now = DXHelper_Environment.Ticks;
                if (!hasStage2Detail && (now < _lastStage2FallbackLogMs || (now - _lastStage2FallbackLogMs) >= 10000.0))
                {
                    _lastStage2FallbackLogMs = now;
                    string modeReason = kv.Value.DetailUnavailable ? "unavailable(evicted)" : "timed out (>=3s)";
                    ModLogger.Warn($"[StateChecksum] Stage-2 detail {modeReason} for Client({senderId}) at Tick {tick}; evaluating Stage-1 fields only and skipping 0xFFFF PosDriftSync.");
                }

                // Tiered policy (async_align):
                //  - Pos / HP / aggro / projectile / small entity-count deltas are corrected continuously by
                //    host-authoritative AsyncPosAlign (positions + HP + host-side kills) with no pause.
                //  - Economy (resources, production, reservations, game time) is irreversible -> reload
                //    after a short persistent streak.
                //  - Entity-count delta beyond tolerance (spawns/deaths that cannot be corrected) -> reload
                //    only when sustained for ~30s.
                //  - Any residual divergence is realigned by a long-period reload (LongPeriodRealignMs).
                bool smallInFlightStockOnly = EnableAsyncPosAlign
                    && !resvDiff && !prodDiff
                    && Math.Abs(host.Gold - client.Gold) <= 500
                    && Math.Abs(host.Wood - client.Wood) <= 150
                    && Math.Abs(host.Stone - client.Stone) <= 150
                    && Math.Abs(host.Iron - client.Iron) <= 150
                    && Math.Abs(host.Oil - client.Oil) <= 150;
                bool unrecoverableAsyncEconDiff = hasStage2Detail
                    && (econAsyncDiff || (IsMultiFactionActive && host.HardHash != client.HardHash && resvDiff))
                    && !smallInFlightStockOnly;
                bool hasNonZombieCount = host.NonZombieEntityCount > 0 || client.NonZombieEntityCount > 0;
                int absNonZombieDelta = Math.Abs(host.NonZombieEntityCount - client.NonZombieEntityCount);
                const int nonZombieTol = 16;
                // L1: Pure wilderness zombie count differences are absorbed by AsyncSpawnAlign / straggler cleanup / favor-kill;
                // only genuine non-zombie (building/army/item) structural delta counts toward StructuralReloadStreak.
                bool structuralDiff = hasNonZombieCount ? (absNonZombieDelta > nonZombieTol) : (absEntityDelta > entityTol);
                bool ccStateDiff = host.CommandCenterStateHash != 0UL
                    && client.CommandCenterStateHash != 0UL
                    && host.CommandCenterStateHash != client.CommandCenterStateHash;
                bool rawEconNeed = hasStage2Detail && (resAmountDiff || resvDiff || (IsMultiFactionActive && host.HardHash != client.HardHash));
                if (hasStage2Detail)
                    peerState.ConsecutiveResDiffEpochs = rawEconNeed ? peerState.ConsecutiveResDiffEpochs + 1 : 0;
                bool longPeriodDue = false;
                if (!IsStrictMode)
                {
                    // Routine small SyncedIdCounter deltas (<= 8192) during async combat are continuously
                    // jumped over by SyncEntityIdCounter every 4s while spawner/projectile IDs live in disjoint
                    // subspaces; only count unhealable counter runaway toward a forced snapshot reload.
                    bool unhealableIdDrift = idCounterDrifted && (!EnableAsyncPosAlign || absIdCounterDelta > 8192L);
                    peerState.ConsecutiveEconMismatch = timeDiff ? peerState.ConsecutiveEconMismatch + 1 : 0;
                    peerState.ConsecutiveCcStateMismatch = ccStateDiff ? peerState.ConsecutiveCcStateMismatch + 1 : 0;
                    if (hasStage2Detail)
                        peerState.ConsecutiveAsyncEconMismatch = unrecoverableAsyncEconDiff ? peerState.ConsecutiveAsyncEconMismatch + 1 : 0;
                    peerState.ConsecutiveStructuralMismatch = structuralDiff ? peerState.ConsecutiveStructuralMismatch + 1 : 0;
                    bool severeStructuralDiff = hasNonZombieCount && absNonZombieDelta > SevereStructuralL3Delta;
                    peerState.ConsecutiveSevereStructuralMismatch = severeStructuralDiff ? peerState.ConsecutiveSevereStructuralMismatch + 1 : 0;
                    peerState.ConsecutiveIdCounterDrift = (unhealableIdDrift && (hardCoreDiff || coarsePosDiff))
                        ? peerState.ConsecutiveIdCounterDrift + 1
                        : 0;
                    bool substantiveDiff = timeDiff
                        || ccStateDiff
                        || (hasStage2Detail && peerState.ConsecutiveAsyncEconMismatch >= 3)
                        || structuralDiff
                        || peerState.ConsecutiveIdCounterDrift >= 3;
                    if (substantiveDiff)
                    {
                        if (peerState.DivergedSinceTicks < 0) peerState.DivergedSinceTicks = now;
                        longPeriodDue = now - peerState.DivergedSinceTicks >= LongPeriodRealignMs;
                    }
                    else
                    {
                        peerState.DivergedSinceTicks = -1.0;
                    }
                }
                bool hasConfirmedAsyncEconReload = hasStage2Detail && peerState.ConsecutiveAsyncEconMismatch >= AsyncEconFallbackStreak;
                bool earlyEconBypass = !IsStrictMode && !peerState.EconEarlyBypassUsed
                    && peerState.VerifiedChecksumCycles <= 3
                    && (peerState.ConsecutiveEconMismatch >= EconReloadStreak || hasConfirmedAsyncEconReload);
                bool l3HardReloadWanted = !IsStrictMode && (earlyEconBypass
                    || peerState.ConsecutiveCcStateMismatch >= CcStateReloadStreak
                    || peerState.ConsecutiveEconMismatch >= EconReloadStreak
                    || peerState.ConsecutiveIdCounterDrift >= IdDriftReloadStreak
                    || peerState.ConsecutiveSevereStructuralMismatch >= SevereStructuralL3Streak);
                bool l2SoftReloadWanted = !IsStrictMode && !l3HardReloadWanted && (
                    hasConfirmedAsyncEconReload
                    || peerState.ConsecutiveStructuralMismatch >= StructuralReloadStreak
                    || longPeriodDue);
                double softRequiredCooldown = peerState.ConsecutiveStructuralMismatch >= StructuralReloadStreak
                    ? StructuralResyncCooldownMs
                    : AutoResyncCooldownMs;
                bool l2DeferToManualAdvisory = l2SoftReloadWanted && (
                    IsHeavyActiveSwarmForReloadDeferral(host.AggroZombieCount)
                    || !EnableAutoResync
                    || (now - _lastAutoResyncTicks < softRequiredCooldown));
                if (l2DeferToManualAdvisory && !IsAnySnapshotSyncActive)
                {
                    string softTag = hasConfirmedAsyncEconReload ? $"asyncEcon({senderId})"
                        : peerState.ConsecutiveStructuralMismatch >= StructuralReloadStreak ? $"nonZombieStruct({senderId},d={absNonZombieDelta})"
                        : $"longPeriod({senderId})";
                    EmitManualResyncAdvisoryBanner(softTag);
                }

                bool cooldownElapsed = l3HardReloadWanted
                    ? (now - _lastAutoResyncTicks >= HardResyncSafetyFloorMs)
                    : (now - _lastAutoResyncTicks >= softRequiredCooldown);
                bool canReloadNow = EnableAutoResync && !IsAnySnapshotSyncActive
                    && !l2DeferToManualAdvisory
                    && cooldownElapsed;

                bool triggerHardDesync = IsStrictMode
                    ? (hardCoreDiff || projDiff)
                    : canReloadNow && (l3HardReloadWanted || l2SoftReloadWanted);

                if (triggerHardDesync)
                {
                    if (projDiff && !hardCoreDiff) peerState.ConsecutiveProjOnlyMismatch++;
                    else peerState.ConsecutiveProjOnlyMismatch = 0;
                    peerState.ConsecutiveHardMismatch = 0;

                    string reason = IsStrictMode ? "strict"
                        : peerState.ConsecutiveCcStateMismatch >= CcStateReloadStreak ? $"L3:ccState x{peerState.ConsecutiveCcStateMismatch}"
                        : peerState.ConsecutiveEconMismatch >= EconReloadStreak ? $"L3:time/econ x{peerState.ConsecutiveEconMismatch}"
                        : peerState.ConsecutiveIdCounterDrift >= IdDriftReloadStreak ? $"L3:idCounterDrift x{peerState.ConsecutiveIdCounterDrift}"
                        : peerState.ConsecutiveSevereStructuralMismatch >= SevereStructuralL3Streak ? $"L3:severeNonZombieDelta={absNonZombieDelta} x{peerState.ConsecutiveSevereStructuralMismatch}"
                        : peerState.ConsecutiveAsyncEconMismatch >= AsyncEconFallbackStreak ? $"L2:asyncEconFallback x{peerState.ConsecutiveAsyncEconMismatch}"
                        : peerState.ConsecutiveStructuralMismatch >= StructuralReloadStreak ? $"L2:nonZombieDelta={absNonZombieDelta}(entDelta={absEntityDelta}) x{peerState.ConsecutiveStructuralMismatch}"
                        : $"L2:long-period realign after {(now - peerState.DivergedSinceTicks) / 1000.0:F0}s";
                    ModLogger.Error($"[StateChecksum] HARD DESYNC DETECTED at Tick {tick} ({reason})! Life={lifeDiff} Aggro={aggroDiff} Entity={entityDiff} Econ={econDiff} Proj={projDiff} Pos={posDiff} (Host=0x{host.FullHash:X16}, Client({senderId})=0x{client.FullHash:X16})");
                    ModLogger.Error($"[StateChecksum]   Host   : {hostSummary ?? "(none)"}");
                    ModLogger.Error($"[StateChecksum]   Client : {clientSummary ?? "(none)"}");
                    if (!_desyncDumped)
                    {
                        _desyncDumped = true;
                        DumpHostEntitiesOnDesync(tick);
                    }
                    if (hasStage2Detail)
                        TrySendPosDriftSync(senderId, tick, applyLifeCorrection: false, applyPosCorrection: false, bucketMask: ComputeDiffBucketMask(in host, in client), includeStatic: false, idCounterDrifted: idCounterDrifted);
                    GameBridge.ShowTopBanner("State Drift Detected (see log)", Color.Orange, 2500);

                    if (EnableAutoResync && !IsAnySnapshotSyncActive && cooldownElapsed)
                    {
                        if (earlyEconBypass)
                        {
                            peerState.EconEarlyBypassUsed = true;
                            ModLogger.Warn($"[CoopSessionManager] Early-epoch Econ divergence (peer={senderId}, cycle={peerState.VerifiedChecksumCycles}): bypassing resync cooldown once.");
                        }
                        _lastAutoResyncTicks = now;
                        ResetTieredResyncState();
                        ModLogger.WarnImmediate($"[CoopSessionManager] Auto-resync triggered after HARD DESYNC at Tick {tick} (Peer={senderId}, Life={lifeDiff}, Aggro={aggroDiff}, Entity={entityDiff}, Econ={econDiff}, Proj={projDiff}).");
                        RequestSnapshotBroadcast();
                    }
                    continue;
                }

                double peerLastPosSyncMs = GetPeerTimestamp(_peerLastPosSyncSentTicks, senderId);
                double peerLastFullPosAlignMs = GetPeerTimestamp(_peerLastFullPosAlignSentTicks, senderId);

                if (hardCoreDiff)
                {
                    // Combat-level drift (HP / aggro / small entity delta): correct host-authoritatively
                    // in the background; the tiered policy above decides if a reload is ever needed.
                    // Decouple fast HP/kill sync (2s) from slow position realignments (8s).
                    peerState.ConsecutiveHardMismatch++;
                    peerState.ConsecutiveProjOnlyMismatch = 0;
                    bool firstTransient = !string.Equals(_lastChecksumLogKind, "TRANSIENT", StringComparison.Ordinal) || peerState.ConsecutiveHardMismatch == 1;
                    if (firstTransient || ModLogger.IsVerbose || (peerState.ConsecutiveHardMismatch % 5) == 0 || now < _lastChecksumTransientLogMs || (now - _lastChecksumTransientLogMs) >= 10000.0)
                    {
                        _lastChecksumLogKind = "TRANSIENT";
                        _lastChecksumTransientLogMs = now;
                        ModLogger.Warn($"[StateChecksum] TRANSIENT STATE DRIFT Client({senderId}) at Tick {tick} (Life={lifeDiff} Aggro={aggroDiff} Entity={entityDiff}(d={absEntityDelta}) Econ={econDiff} CoarseDiff={coarsePosDiff} streak={peerState.ConsecutiveHardMismatch} econStreak={peerState.ConsecutiveEconMismatch}/{peerState.ConsecutiveAsyncEconMismatch} entityStreak={peerState.ConsecutiveStructuralMismatch}).");
                        if (firstTransient || ModLogger.IsVerbose)
                        {
                            ModLogger.Info($"[StateChecksum]   Host   : {hostSummary ?? "(none)"}");
                            ModLogger.Info($"[StateChecksum]   Client : {clientSummary ?? "(none)"}");
                        }
                    }
                    // Require 2 consecutive checksum epochs and tick >= 60 before applying async resource deltas
                    // so a transient 1-epoch race or startup tick check can never double-deduct player Gold/resources.
                    bool needEcon = rawEconNeed && peerState.ConsecutiveResDiffEpochs >= 2 && tick >= 60 && !IsStrictMode;
                    bool needProd = prodDiff && !IsStrictMode;
                    // Never request ID-based structure destruction/rebuild or dynamic entity spawning while
                    // SyncedIdCounter is drifted between Host and Client: shifted IDs cause cross-type collisions.
                    bool needStructMeta = !idCounterDrifted && (entityDiff || (resvDiff && needEcon)) && !IsStrictMode;
                    bool needSpawnMeta = (entityDiff || peerState.LastClientMissingOnClient > 0) && !IsStrictMode;
                    bool needAnySync = posDiff || lifeDiff || entityDiff || needEcon || needProd || aggroDiff;
                    int awakeDyn = Math.Max(0, LockstepClock.SyncedDynamicBodyCount - ZombieSimulationLodManager.LastTickDormantZombieCount);
                    double effectivePosCooldownMs = awakeDyn > 18000
                        ? AsyncPosAlignCooldownMs * 1.5
                        : AsyncPosAlignCooldownMs;
                    double effectiveSoftCooldownMs = awakeDyn > 18000
                        ? AsyncSoftPosAlignCooldownMs * 1.75
                        : AsyncSoftPosAlignCooldownMs;
                    if (hasStage2Detail && needAnySync && (now - peerLastPosSyncMs >= effectivePosCooldownMs))
                    {
                        _peerLastPosSyncSentTicks[senderId] = now;
                        bool applyLife = EnableAsyncPosAlign || !IsStrictMode;
                        bool applyPos = applyLife && (posDiff || aggroDiff || entityDiff)
                            && (now - peerLastFullPosAlignMs >= effectiveSoftCooldownMs);
                        if (applyPos)
                            _peerLastFullPosAlignSentTicks[senderId] = now;
                        bool needTargetMeta = (EnableAsyncPosAlign || !IsStrictMode) && (applyPos || aggroDiff);
                        ushort lifeEntMask = (lifeDiff || entityDiff || resvDiff) ? ComputeLifeOrEntityDiffBucketMask(in host, in client) : (ushort)0;
                        ushort posMask = (posDiff && (applyPos || needTargetMeta)) ? ComputeDiffBucketMask(in host, in client) : (ushort)0;
                        ushort mask = (ushort)(lifeEntMask | posMask);
                        if (mask == 0 && (lifeDiff || entityDiff || resvDiff || aggroDiff)) mask = 0xFFFF;
                        TrySendPosDriftSync(
                            senderId,
                            tick,
                            applyLifeCorrection: applyLife,
                            applyPosCorrection: applyPos,
                            bucketMask: mask,
                            includeStatic: (lifeDiff || entityDiff || resvDiff),
                            applyEcon: needEcon,
                            applyProd: needProd,
                            includeStructMeta: needStructMeta,
                            includeTargetMeta: needTargetMeta,
                            includeSpawnMeta: needSpawnMeta,
                            idCounterDrifted: idCounterDrifted);
                    }
                    continue;
                }

                if (projDiff)
                {
                    // Projectiles are short-lived; their effect shows up as HP, which is corrected above.
                    peerState.ConsecutiveProjOnlyMismatch++;
                    peerState.ConsecutiveHardMismatch = 0;
                    if (peerState.ConsecutiveProjOnlyMismatch == 1 || ModLogger.IsVerbose || now < _lastChecksumSoftLogMs || (now - _lastChecksumSoftLogMs) >= ChecksumSummaryIntervalMs)
                    {
                        _lastChecksumLogKind = "PROJ";
                        _lastChecksumSoftLogMs = now;
                        ModLogger.Warn($"[StateChecksum] TRANSIENT PROJ DIFF Client({senderId}) at Tick {tick} (Life/Aggro/Entity/Econ MATCH; PosDiff={posDiff} CoarseDiff={coarsePosDiff}, streak={peerState.ConsecutiveProjOnlyMismatch}).");
                    }
                    if (hasStage2Detail && (posDiff || coarsePosDiff) && (now - peerLastFullPosAlignMs >= AsyncSoftPosAlignCooldownMs))
                    {
                        _peerLastFullPosAlignSentTicks[senderId] = now;
                        _peerLastPosSyncSentTicks[senderId] = now;
                        TrySendPosDriftSync(
                            senderId,
                            tick,
                            applyLifeCorrection: EnableAsyncPosAlign,
                            applyPosCorrection: EnableAsyncPosAlign,
                            bucketMask: ComputeDiffBucketMask(in host, in client),
                            includeStatic: false,
                            includeTargetMeta: false,
                            idCounterDrifted: idCounterDrifted);
                    }
                    continue;
                }

                // Pure position drift (or same-count sub-tile aggro oscillation): NO real combat/economy divergence!
                peerState.ConsecutiveProjOnlyMismatch = 0;
                peerState.ConsecutiveHardMismatch = 0;
                bool firstSoft = !string.Equals(_lastChecksumLogKind, "SOFT", StringComparison.Ordinal);
                if (firstSoft || ModLogger.IsVerbose || now < _lastChecksumSoftLogMs || (now - _lastChecksumSoftLogMs) >= ChecksumSummaryIntervalMs)
                {
                    string softSuffix = _suppressedChecksumSoftCount > 0 ? $" (+{_suppressedChecksumSoftCount} soft checks)" : string.Empty;
                    _suppressedChecksumSoftCount = 0;
                    _lastChecksumLogKind = "SOFT";
                    _lastChecksumSoftLogMs = now;
                    if (softAggroDrift)
                        ModLogger.Warn($"[StateChecksum] SOFT AGGRO/POS DRIFT Client({senderId}) at Tick {tick} (AggroCount={host.AggroZombieCount}/{client.AggroZombieCount}; Life/Entity/Proj/Econ/Coarse MATCH, mode={EffectiveResyncMode}).{softSuffix}");
                    else
                        ModLogger.Warn($"[StateChecksum] SOFT POS DRIFT Client({senderId}) at Tick {tick} (Life/Aggro/Entity/Proj/Econ MATCH! CoarseDiff={coarsePosDiff}, mode={EffectiveResyncMode}).{softSuffix}");
                    if (ModLogger.IsVerbose)
                    {
                        ModLogger.Info($"[StateChecksum]   Host   : {hostSummary ?? "(none)"}");
                        ModLogger.Info($"[StateChecksum]   Client : {clientSummary ?? "(none)"}");
                    }
                }
                else
                {
                    _suppressedChecksumSoftCount++;
                }

                if (IsStrictMode)
                {
                    if (hasStage2Detail && now - peerLastPosSyncMs >= 2000.0)
                    {
                        _peerLastPosSyncSentTicks[senderId] = now;
                        TrySendPosDriftSync(senderId, tick, applyLifeCorrection: false, applyPosCorrection: false, bucketMask: ComputeDiffBucketMask(in host, in client), includeStatic: false, idCounterDrifted: idCounterDrifted);
                    }
                    if (EnableAutoResync && !IsAnySnapshotSyncActive && (now - _lastAutoResyncTicks >= AutoResyncCooldownMs))
                    {
                        _lastAutoResyncTicks = now;
                        ModLogger.WarnImmediate($"[CoopSessionManager] Auto-resync triggered after DESYNC (strict pos, Client({senderId})) at Tick {tick}.");
                        RequestSnapshotBroadcast();
                    }
                }
                else
                {
                    peerState.ConsecutiveSubCoarsePosDrift = (!coarsePosDiff && !softAggroDrift)
                        ? peerState.ConsecutiveSubCoarsePosDrift + 1
                        : 0;

                    if (hasStage2Detail && (now - peerLastFullPosAlignMs >= AsyncSoftPosAlignCooldownMs))
                    {
                        _peerLastFullPosAlignSentTicks[senderId] = now;
                        _peerLastPosSyncSentTicks[senderId] = now;
                        TrySendPosDriftSync(
                            senderId,
                            tick,
                            applyLifeCorrection: EnableAsyncPosAlign,
                            applyPosCorrection: EnableAsyncPosAlign,
                            bucketMask: ComputeDiffBucketMask(in host, in client),
                            includeStatic: false,
                            includeTargetMeta: EnableAsyncPosAlign && (softAggroDrift || coarsePosDiff || peerState.ConsecutiveSubCoarsePosDrift >= 2),
                            idCounterDrifted: idCounterDrifted);
                    }
                }
            }

            foreach (var pid in resolvedPeers)
                byPeer.Remove(pid);
            if (byPeer.Count == 0)
                _clientTickDigests.Remove(tick);
        }

        private static bool IntArraysEqual(int[] a, int[] b)
        {
            int alen = a != null ? a.Length : 0;
            int blen = b != null ? b.Length : 0;
            if (alen != blen) return false;
            for (int i = 0; i < alen; i++)
            {
                if (a[i] != b[i]) return false;
            }
            return true;
        }

        private static void FlushHostMidpointPacketsNow()
        {
            if (Transport == null || !Transport.IsHost || !IsInSyncedLevel
                || Transport.ConnectedPeers == null || Transport.ConnectedPeers.Count <= 1)
                return;
            while (ZombieMidpointCanceller.TryDequeueHostOutgoingPacket(out byte[] midpointPayload))
            {
                try
                {
                    byte[] payloadCopy = midpointPayload;
                    Transport.Broadcast(SendChannel.UnreliableSequenced, PacketType.ZombieMidpointSync, w => w.Write(payloadCopy));
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[ZombieMidpoint] Host broadcast failed: {ex.Message}");
                }
            }
        }

        internal static int GetClientPreLogicPhysicsCushionTicks(int curTick)
        {
            if (!IsSessionActive || !IsInSyncedLevel || Transport == null || Transport.IsHost)
                return 0;
            if (!EnableAsyncPosAlign || IsStrictMode || Testing.DeterministicReplayVerifier.IsRunning)
                return 0;
            if (LockstepClock.PausedBySession || _levelEndedSynced || GameBridge.IsLevelEnded())
                return 0;
            if (_clientHostInModalPause && DXHelper_Environment.Ticks <= _clientHostPauseKeepaliveUntilTicks)
                return 0;

            lock (_pendingTurnCommands)
            {
                foreach (var kv in _pendingTurnCommands)
                {
                    if (kv.Key < curTick) continue;
                    var list = kv.Value;
                    if (list == null) continue;
                    for (int i = 0; i < list.Count; i++)
                    {
                        var c = list[i];
                        if (c != null && (c.Type == NetCommandType.SetPaused || c.Type == NetCommandType.MayorVoteOrSelect))
                            return 0;
                    }
                }
            }
            return Math.Min(4, Math.Max(1, InputDelayTicks + 1));
        }

        internal static bool IsLocallyControlledPlayerUnitForPreSync(DXEntity ent)
        {
            if (ent == null || GameBridge.IsZombieType(ent.GetType()))
                return false;
            byte localPid = CommandInterceptor.LocalPlayerId;
            if (IsControllerUnitPosSyncActive)
            {
                byte ctrlOwner = ResolveEffectiveControllerOwner(ent, out _);
                if (ctrlOwner == localPid || (ctrlOwner > 1 && IsFactionSlotOnline(ctrlOwner)))
                    return true;
            }
            int curTick = DXGame.Current?.IAIterationInt ?? 0;
            return TryGetActiveUnitOwner(ent.ID, curTick, ent, out byte ownerId) && ownerId == localPid;
        }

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
                            if (tf.PlayerId >= 1 && tf.PlayerId <= CoopLimits.MaxFactions && isMultiActive)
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
                        coopTechApplied = CoopTechManager.ApplyAuthoritativeStateFromPackedAsync(item.HostCoopTechPackedState);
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
                if (item.DynamicSpawns != null && item.DynamicSpawns.Count > 0 && game != null)
                {
                    for (int i = 0; i < item.DynamicSpawns.Count; i++)
                    {
                        var ds = item.DynamicSpawns[i];
                        if (game.GetEntityByID(ds.Id) != null) continue;
                        if (ds.TeamRaw != 0)
                        {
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
                        if (GameBridge.SpawnSyncedDynamicEntity(ds.Id, ds.TemplateId, ds.X, ds.Y, ds.Life, ds.TeamRaw, ds.TargetEntityId, ds.OwnerPlayerId))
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
                        var expiredIds = new List<ulong>();
                        foreach (var kv in _lastEntityPosCorrectedTick)
                        {
                            int age = item.Tick - kv.Value;
                            if (age < 0 || age >= EntityPosRealignCooldownTicks)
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
                        if (_lastEntityPosCorrectedTick.TryGetValue(d.Id, out int prevTick))
                        {
                            int elapsedTicks = item.Tick - prevTick;
                            int cooldownTicks = isZombie ? EntityPosRealignCooldownTicks : PlayerUnitPosRealignCooldownTicks;
                            if (elapsedTicks >= 0 && elapsedTicks < cooldownTicks)
                                continue;
                        }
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
                        if (!isZombie && IsControllerUnitPosSyncActive)
                        {
                            byte ctrlOwner = ResolveEffectiveControllerOwner(e, out _);
                            if (ctrlOwner == localPid || (ctrlOwner > 1 && IsFactionSlotOnline(ctrlOwner)))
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
                            && ownerId == localPid
                            && dist < SelfOwnedHostOverrideThreshold)
                        {
                            protectedSelfOwned++;
                            continue;
                        }

                        float minThreshold = GameBridge.GetEntityPositionSnapThreshold(e, out float damping);
                        if (dist < minThreshold) continue;
                        if (dist < 0.55f && damping < 0.90f)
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
                            bool hasCurDist = (targetNearPlayer || dist > MaxAsyncZombieSnapCells)
                                && defenseGrid.TryGetMinDistSqToPlayer(curPos.X, curPos.Y, out distSqC);

                            if (dist > MaxAsyncZombieSnapCells)
                            {
                                bool curInsideDefense = hasCurDist && distSqC <= PlayerDefenseCoarseGrid.MaxSafeRadiusSq;
                                bool hostMuchSaferOutside = !targetNearPlayer
                                    || (distSqH > distSqC && (Math.Sqrt(distSqH) - Math.Sqrt(distSqC)) >= 4.0);
                                bool safeWildernessRealign = idNotShifted && !targetNearPlayer && !curInsideDefense;
                                if ((!safeWildernessRealign && (!curInsideDefense || !hostMuchSaferOutside))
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
                                            _lastEntityPosCorrectedTick[e.ID] = item.Tick;
                                            if (favorKeepFarFixes == null)
                                                favorKeepFarFixes = new List<ZombieFavorKeepFarFix>(16);
                                            if (favorKeepFarFixes.Count < MaxFavorKeepFarPerEpoch)
                                                favorKeepFarFixes.Add(new ZombieFavorKeepFarFix { Id = e.ID, X = safeX, Y = safeY });
                                            favorFarKept++;
                                        }
                                        else if (!isBoss)
                                        {
                                            _lastEntityPosCorrectedTick[e.ID] = item.Tick;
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
                                                _lastEntityPosCorrectedTick[e.ID] = item.Tick;
                                                if (favorKeepFarFixes == null)
                                                    favorKeepFarFixes = new List<ZombieFavorKeepFarFix>(16);
                                                if (favorKeepFarFixes.Count < MaxFavorKeepFarPerEpoch)
                                                    favorKeepFarFixes.Add(new ZombieFavorKeepFarFix { Id = e.ID, X = safeX, Y = safeY });
                                                favorFarKept++;
                                            }
                                            else if (!isBoss && item.ApplyCorrection)
                                            {
                                                _lastEntityPosCorrectedTick[e.ID] = item.Tick;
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
                                }
                                else
                                {
                                    bool curIsSafer = !hasCurDist
                                        || (distSqC > distSqH
                                            && (Math.Sqrt(distSqC) - Math.Sqrt(distSqH)) >= PlayerDefenseCoarseGrid.MinFarAdvantageCells);
                                    if (curIsSafer)
                                    {
                                        if (PlayerDefenseCoarseGrid.IsZombieFallbackCellWalkable(curPos.X, curPos.Y, nCells))
                                        {
                                            float safeX = LockstepClock.QuantizeCoord(Math.Max(0.5f, Math.Min(maxCoord, curPos.X)));
                                            float safeY = LockstepClock.QuantizeCoord(Math.Max(0.5f, Math.Min(maxCoord, curPos.Y)));
                                            _lastEntityPosCorrectedTick[e.ID] = item.Tick;
                                            if (favorKeepFarFixes == null)
                                                favorKeepFarFixes = new List<ZombieFavorKeepFarFix>(16);
                                            if (favorKeepFarFixes.Count < MaxFavorKeepFarPerEpoch)
                                                favorKeepFarFixes.Add(new ZombieFavorKeepFarFix { Id = e.ID, X = safeX, Y = safeY });
                                            favorFarKept++;
                                        }
                                        else if (idNotShifted && item.ApplyCorrection && !GameBridge.IsBossZombieType(e.GetType()))
                                        {
                                            _lastEntityPosCorrectedTick[e.ID] = item.Tick;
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
                                }
                            }
                        }
                        else if (!GameBridge.TryFindSafeAsyncPlayerSnapTarget(e, ref nx, ref ny, nCells, e.Position.X, e.Position.Y, d.Dx, d.Dy))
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
                        if (!isZombie)
                            GameBridge.ResetMovablePathAfterAsyncTeleport(e, zeroVelocity: dist >= 1.5f);
                        if (isZombie && (dist > MaxAsyncNudgeCells
                            || e.Cell != prevCell
                            || (e.SceneObject != null && (!e.SceneObject.Visible || e.SceneObject.Opacity < 0.01f))))
                        {
                            GameBridge.RefreshEntityFogVisibility(e);
                        }
                        _lastEntityPosCorrectedTick[e.ID] = item.Tick;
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

                // Phase 3A: Align combat targets ONLY for non-snapped dynamic entities where Host holds
                // an active TargetEntityId != 0UL. Never overwrite CMovable.TargetPosition here (alignMoveTarget: false),
                // because Phase 2D left e.Position unsnapped (dist < minThreshold) and rewinding waypoints 15-40 ticks
                // into the past clears active paths and amplifies sub-threshold position drift.
                if (item.TargetFixes != null && item.TargetFixes.Count > 0 && game != null)
                {
                    foreach (var kv in item.TargetFixes)
                    {
                        if (targetAlignedIds != null && targetAlignedIds.Contains(kv.Key)) continue;
                        if (kv.Value.TargetEntityId == 0UL) continue;
                        if (item.CollidedIds != null && (item.CollidedIds.Contains(kv.Key) || item.CollidedIds.Contains(kv.Value.TargetEntityId)))
                            continue;
                        if (_lastEntityPosCorrectedTick.TryGetValue(kv.Key, out int prevCorrTick))
                        {
                            int elapsedTicks = item.Tick - prevCorrTick;
                            if (elapsedTicks >= 0 && elapsedTicks < EntityPosRealignCooldownTicks)
                                continue;
                        }

                        bool posDrifted = item.DriftedPosIds15 != null && item.DriftedPosIds15.Contains(kv.Key);
                        DXEntity e = game.GetEntityByID(kv.Key);
                        if (e == null || e.Disposed || e.PhysicalType != DXBodyType.Dynamic) continue;
                        if (!GameBridge.IsZombieType(e.GetType()))
                        {
                            if (HasUnitOrderSinceTick(e.ID, item.Tick, liveSimTick))
                                continue;
                            if (IsControllerUnitPosSyncActive)
                            {
                                byte ctrlOwner = ResolveEffectiveControllerOwner(e, out _);
                                if (ctrlOwner == localPid || (ctrlOwner > 1 && IsFactionSlotOnline(ctrlOwner)))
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

                int lifeApplied = 0, killsApplied = defenseZoneKillsApplied, stragglerKillsApplied = 0;
                if (item.ApplyCorrection && item.LifeFixes != null && game != null)
                {
                    for (int i = 0; i < item.LifeFixes.Count; i++)
                    {
                        var lf = item.LifeFixes[i];
                        bool isVerifiedZombieCleanup = lf.Kill && lf.Delta == 0 && lf.ExpectedTeamFilter == 2;
                        if (!isVerifiedZombieCleanup && item.CollidedIds != null && item.CollidedIds.Contains(lf.Id)) continue;
                        if (localDefenseKilledIds != null && localDefenseKilledIds.Contains(lf.Id)) continue;
                        DXEntity e = game.GetEntityByID(lf.Id);
                        if (e == null || e.Disposed) continue;
                        Type et = e.GetType();
                        // Missing-on-Host kills (Delta==0) are limited to zombies so an ID mismatch can
                        // never delete a player unit or building.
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
                }
                int unresolvedMissingOnHost = Math.Max(0, item.MissingOnHost - stragglerKillsApplied);

                DXEntity maxEnt = item.MaxDeltaEntityId != 0 ? game?.GetEntityByID(item.MaxDeltaEntityId) : null;
                string maxType = maxEnt != null ? maxEnt.GetType().Name : "None";
                if (!_driftOnsetLogged && item.MaxDelta >= 0.05f && maxEnt != null)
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
                    ushort fpCount = (ushort)(Testing.TestHarnessConfig.EnableZombieFavorAlign && favorKeepFarFixes != null ? Math.Min(MaxFavorKeepFarPerEpoch, favorKeepFarFixes.Count) : 0);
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

                if (Testing.TestHarnessConfig.EnableZombieFavorAlign && favor.KeepFarFixes != null && favor.KeepFarFixes.Count > 0)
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
                        float maxKeepFarDist = isBoss ? MaxWildernessZombieSnapCells : MaxAsyncZombieSnapCells;
                        bool canMoveOutward = targetWalkable
                            && dist >= MinAsyncPosSnapCells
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

                    if (_lastEntityPosCorrectedTick.TryGetValue(u.Id, out int prevTick))
                    {
                        int elapsed = curTick - prevTick;
                        if (elapsed >= 0 && elapsed < EntityPosRealignCooldownTicks)
                            continue;
                    }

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
                GameBridge.ResetMovablePathAfterAsyncTeleport(e, zeroVelocity: zeroVelocity);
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
                    MarkZombieKilledRemotely(e.ID);
                    GameBridge.TryCorrectLife(e, 0, forceKill: true);
                    continue;
                }

                int curLife = GameBridge.GetLifeValue(e);
                if (curLife > 0 && curLife != b.Life)
                    GameBridge.TryCorrectLife(e, b.Life - curLife, forceKill: false);

                float refX, refY;
                if (hasSameTickHist && localAtTick.TryGetValue(b.Id, out PointF histPt))
                {
                    refX = histPt.X;
                    refY = histPt.Y;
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
                if (b.IsAlerted != localAlerted || b.TargetEntityId != localTgtId || dist >= BossFastAlignDeadzoneCells)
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

                // Block >8-cell sudden teleports straight into the 18.5-cell defense zone, while allowing
                // continuous <=8-cell 0.5s tracking so Giants/Mutants hit identical wall cells on both peers.
                if (dist > MaxAsyncNudgeCells)
                {
                    if (defenseGrid == null)
                        defenseGrid = new PlayerDefenseCoarseGrid(game, nCells);
                    bool tgtNear = defenseGrid.TryGetMinDistSqToPlayer(nx, ny, out float dSqH)
                        && dSqH <= PlayerDefenseCoarseGrid.MaxSafeRadiusSq;
                    if (tgtNear)
                    {
                        bool curNear = defenseGrid.TryGetMinDistSqToPlayer(e.Position.X, e.Position.Y, out float dSqC)
                            && dSqC <= PlayerDefenseCoarseGrid.MaxSafeRadiusSq;
                        if (!curNear || dSqH < dSqC)
                            continue;
                    }
                    if (!PlayerDefenseCoarseGrid.IsZombieFallbackCellWalkable(nx, ny, nCells))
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
                if (dist > MaxAsyncNudgeCells || e.Cell != prevCell)
                    GameBridge.RefreshEntityFogVisibility(e);
                _lastEntityPosCorrectedTick[e.ID] = curTick;
                if (dist <= MaxAsyncNudgeCells)
                    RenderVisualInterpolationPatch.RecordVisualSnapOffset(e.ID, -actualDx, -actualDy);
            }
        }

        private static void DrainClientZombieKillQueue(int curGen)
        {
            if (!IsDirectZombieKillSyncActive)
            {
                while (_incomingClientZombieKillQueue.TryDequeue(out _)) { }
                return;
            }

            var game = DXGame.Current;
            if (game == null) return;

            int totalReceived = 0;
            int executedKills = 0;
            byte lastSender = 0;

            while (_incomingClientZombieKillQueue.TryDequeue(out var batch))
            {
                if (batch.Generation != curGen || batch.ZombieIds == null || batch.ZombieIds.Count == 0)
                    continue;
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
            if (localPid < 1 || localPid > MaxFactionSlots)
                localPid = GetFactionSlotForTransportId(Transport.LocalPlayerId);

            while (_incomingFactionUnitPosQueue.TryDequeue(out var msg))
            {
                if (msg.Generation != curGen || msg.AuthoritativeOwner == localPid || msg.Units == null || msg.Units.Count == 0)
                    continue;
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
                if (!hasSameTickHist && curTick - pkt.Tick > 3)
                    continue;

                int applied = 0;
                int unitCount = pkt.Units.Count;
                for (int i = 0; i < unitCount; i++)
                {
                    var u = pkt.Units[i];
                    DXEntity e = game.GetEntityByID(u.Id);
                    if (e == null || e.Disposed || e.PhysicalType != DXBodyType.Dynamic || GameBridge.IsZombieType(e.GetType()))
                        continue;

                    byte curOwner = ResolveEffectiveControllerOwner(e, out int lastOrderTick);
                    if (curOwner == localPid)
                        continue;
                    if (pkt.Tick < lastOrderTick)
                        continue;

                    bool hostCustodian = pkt.AuthoritativeOwner == 1
                        && curOwner != 1
                        && curOwner != localPid
                        && !IsFactionSlotOnline(curOwner);
                    if (curOwner != pkt.AuthoritativeOwner && !hostCustodian)
                        continue;

                    float refX, refY;
                    if (hasSameTickHist && localAtTick.TryGetValue(u.Id, out PointF histPt))
                    {
                        refX = histPt.X;
                        refY = histPt.Y;
                    }
                    else if (curTick - pkt.Tick <= 3)
                    {
                        refX = e.Position.X;
                        refY = e.Position.Y;
                    }
                    else
                    {
                        continue;
                    }

                    float dx = u.X - refX;
                    float dy = u.Y - refY;
                    float dist = (float)Math.Sqrt(dx * dx + dy * dy);
                    if (dist < FactionUnitAlignDeadzoneCells || dist > MaxUnshiftedPlayerUnitSnapCells)
                        continue;

                    float damping = dist < FactionUnitHardPathResetCells ? 0.65f : 1.0f;
                    bool needResetPath = dist >= FactionUnitHardPathResetCells;
                    if (!TryApplySafePlayerUnitSnap(e, dx, dy, dist, damping, nCells, maxCoord, resetPath: needResetPath, zeroVelocity: needResetPath))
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

        private static void TrySendPosDriftSync(
            byte targetPlayerId,
            int tick,
            bool applyLifeCorrection,
            bool applyPosCorrection,
            ushort bucketMask,
            bool includeStatic = true,
            bool applyEcon = false,
            bool applyProd = false,
            bool includeStructMeta = false,
            bool includeTargetMeta = false,
            bool includeSpawnMeta = false,
            bool idCounterDrifted = false)
        {
            if (Transport == null || !Transport.IsHost) return;
            if (!_tickPosCache.TryGetValue(tick, out var samples) || samples == null || samples.Count == 0)
                return;

            ushort effectiveMask = bucketMask == 0 ? (ushort)0xFFFF : bucketMask;
            int gen = _asyncGeneration;
            lock (_posSyncBuildInFlightPeers)
            {
                if (!_posSyncBuildInFlightPeers.Add(targetPlayerId))
                    return;
            }

            bool wantStatic = includeStatic || includeStructMeta;
            ulong hostGlobalMaxId = 0UL;
            List<ulong> infectedStructIds = null;
            List<StateHasher.EntityPosSample> filtered = new List<StateHasher.EntityPosSample>(
                effectiveMask == 0xFFFF ? samples.Count : (samples.Count / 4 + 16));
            for (int i = 0; i < samples.Count; i++)
            {
                var s = samples[i];
                if ((s.Id & 0xC000000000000000UL) == 0UL && s.Id > hostGlobalMaxId)
                    hostGlobalMaxId = s.Id;
                if (s.IsStructure && s.IsInfected)
                {
                    if (infectedStructIds == null) infectedStructIds = new List<ulong>(8);
                    infectedStructIds.Add(s.Id);
                }
                if (!wantStatic && !s.IsDynamic) continue;
                if (effectiveMask == 0xFFFF || (effectiveMask & (1 << (int)(s.Id & 0xFUL))) != 0)
                    filtered.Add(s);
            }
            if (infectedStructIds != null && infectedStructIds.Count > 1)
                infectedStructIds.Sort();

            EconSnapshot econSnap = default;
            bool hasEcon = applyEcon && _tickEconCache.TryGetValue(tick, out econSnap);
            bool hasProd = applyProd;
            StateHasher.ProdQueueSample[] prodSnap = null;
            if (hasProd)
            {
                prodSnap = _tickProdCache.TryGetValue(tick, out var pqList) && pqList != null
                    ? pqList.ToArray()
                    : Array.Empty<StateHasher.ProdQueueSample>();
            }

            if (filtered.Count == 0 && !hasEcon && !hasProd)
            {
                lock (_posSyncBuildInFlightPeers)
                    _posSyncBuildInFlightPeers.Remove(targetPlayerId);
                return;
            }

            Dictionary<ulong, StructSampleMeta> structMetaMap = null;
            Dictionary<ulong, DynamicTargetSample> targetMetaMap = null;
            Dictionary<ulong, DynamicSpawnMeta> spawnMetaMap = null;
            bool needMainLoopForMeta = includeStructMeta || includeSpawnMeta;
            bool needFallbackTargetScan = false;
            if (includeTargetMeta && !needMainLoopForMeta)
            {
                for (int i = 0; i < filtered.Count; i++)
                {
                    if (filtered[i].IsDynamic && !filtered[i].HasTargetMeta)
                    {
                        needFallbackTargetScan = true;
                        break;
                    }
                }
            }
            if (needMainLoopForMeta || needFallbackTargetScan)
            {
                var game = DXGame.Current;
                if (game != null)
                {
                    for (int i = 0; i < filtered.Count; i++)
                    {
                        var s = filtered[i];
                        bool wantStruct = includeStructMeta && s.IsStructure;
                        bool wantSpawn = includeSpawnMeta && s.IsDynamic
                            && (!idCounterDrifted || (s.Id & LockstepClock.SpawnerScopedGuidMask) == LockstepClock.SpawnerScopedGuidPrefix);
                        bool wantFallbackTarget = includeTargetMeta && s.IsDynamic && !s.HasTargetMeta;
                        if (!wantStruct && !wantSpawn && !wantFallbackTarget)
                            continue;

                        DXEntity ent = game.GetEntityByID(s.Id);
                        if (ent == null || ent.Disposed) continue;

                        if (wantStruct)
                        {
                            if (GameBridge.TryCaptureStructureMeta(ent, out ulong tplId, out int cx, out int cy, out byte w, out byte h, out float bf))
                            {
                                if (structMetaMap == null) structMetaMap = new Dictionary<ulong, StructSampleMeta>(32);
                                structMetaMap[s.Id] = new StructSampleMeta
                                {
                                    Id = s.Id,
                                    TemplateId = tplId,
                                    CellX = cx,
                                    CellY = cy,
                                    Width = w,
                                    Height = h,
                                    Life = s.Life,
                                    BuildFactor = bf,
                                    OwnerPlayerId = IsMultiFactionActive ? FactionOwnershipTracker.ResolveOrAssignOwner(ent) : (byte)0
                                };
                            }
                        }

                        if (wantFallbackTarget)
                        {
                            GameBridge.GetEntityCombatAndMoveTargets(ent, out ulong tgtId, out float mx, out float my);
                            if (tgtId != 0 || !float.IsNaN(mx) || !GameBridge.IsZombieType(ent.GetType()))
                            {
                                if (targetMetaMap == null) targetMetaMap = new Dictionary<ulong, DynamicTargetSample>(64);
                                targetMetaMap[s.Id] = new DynamicTargetSample
                                {
                                    Id = s.Id,
                                    TargetEntityId = tgtId,
                                    MoveX = mx,
                                    MoveY = my
                                };
                            }
                        }

                        if (wantSpawn)
                        {
                            if (GameBridge.TryCaptureDynamicSpawnMeta(ent, out ulong dTplId, out byte teamRaw, out ulong dTgtId))
                            {
                                if (spawnMetaMap == null) spawnMetaMap = new Dictionary<ulong, DynamicSpawnMeta>(64);
                                spawnMetaMap[s.Id] = new DynamicSpawnMeta
                                {
                                    Id = s.Id,
                                    TemplateId = dTplId,
                                    TeamRaw = teamRaw,
                                    TargetEntityId = dTgtId,
                                    OwnerPlayerId = IsMultiFactionActive && teamRaw == 0 ? FactionOwnershipTracker.ResolveOrAssignOwner(ent) : (byte)0
                                };
                            }
                        }
                    }
                }
            }

            bool hasStructMeta = includeStructMeta && structMetaMap != null && structMetaMap.Count > 0;
            bool hasSpawnMeta = includeSpawnMeta && spawnMetaMap != null && spawnMetaMap.Count > 0;
            bool useCompactV2 = _useCompactWireProtocol;
            int seq = ++_posSyncSeq;
            Task.Run(() =>
            {
                try
                {
                    if (gen != _asyncGeneration) return;

                    if (includeTargetMeta)
                    {
                        for (int i = 0; i < filtered.Count; i++)
                        {
                            var fs = filtered[i];
                            if (!fs.IsDynamic || !fs.HasTargetMeta) continue;
                            if (fs.TargetEntityId != 0UL || !float.IsNaN(fs.MoveX) || !fs.IsZombie)
                            {
                                if (targetMetaMap == null)
                                    targetMetaMap = new Dictionary<ulong, DynamicTargetSample>(64);
                                targetMetaMap[fs.Id] = new DynamicTargetSample
                                {
                                    Id = fs.Id,
                                    TargetEntityId = fs.TargetEntityId,
                                    MoveX = fs.MoveX,
                                    MoveY = fs.MoveY
                                };
                            }
                        }
                    }

                    bool hasTargetMeta = includeTargetMeta && targetMetaMap != null && targetMetaMap.Count > 0;
                    ushort sentMask = effectiveMask;
                    byte flags = (byte)(
                        (applyLifeCorrection ? 1 : 0)
                        | (applyPosCorrection ? 2 : 0)
                        | (wantStatic ? 4 : 0)
                        | (hasEcon ? 8 : 0)
                        | (hasProd ? 16 : 0)
                        | (hasStructMeta ? 32 : 0)
                        | (hasTargetMeta ? 64 : 0)
                        | (hasSpawnMeta ? 128 : 0));

                    byte[] compressed;
                    if (useCompactV2)
                    {
                        filtered.Sort((a, b) => a.Id.CompareTo(b.Id));
                        int baselineSeq = 0;
                        Dictionary<ulong, DriftBaselineEntry> baselineSamples = null;
                        lock (_driftBaselineLock)
                        {
                            if (_hostAckedBaselineByPeer.TryGetValue(targetPlayerId, out var acked) && acked.Seq > 0 && acked.Samples != null)
                            {
                                baselineSeq = acked.Seq;
                                baselineSamples = acked.Samples;
                            }
                        }
                        var nextBaseline = new Dictionary<ulong, DriftBaselineEntry>(filtered.Count);

                        int estCap = filtered.Count * 10 + 128
                            + (hasStructMeta ? structMetaMap.Count * 24 : 0)
                            + (hasTargetMeta ? targetMetaMap.Count * 16 : 0)
                            + (hasSpawnMeta ? spawnMetaMap.Count * 18 : 0);
                        using (var rawMs = new MemoryStream(estCap))
                        using (var bw = new BinaryWriter(rawMs))
                        {
                            bw.Write((ushort)0x0000); // v6 compact sentinel (sentMask is always non-zero)
                            bw.Write((byte)6);
                            bw.Write(sentMask);
                            bw.Write(flags);
                            bw.Write(seq);
                            bw.Write(baselineSeq);
                            NetCommand.WriteVarUInt64(bw, hostGlobalMaxId);
                            bw.Write((byte)(idCounterDrifted ? 1 : 0));
                            NetCommand.WriteVarUInt32(bw, (uint)filtered.Count);

                            ulong prevId = 0UL;
                            for (int i = 0; i < filtered.Count; i++)
                            {
                                var fs = filtered[i];
                                ulong id = fs.Id;
                                byte kind = EncodeSampleKind(in fs);
                                NetCommand.WriteVarUInt64(bw, id - prevId);
                                prevId = id;
                                nextBaseline[id] = new DriftBaselineEntry { X = fs.X, Y = fs.Y, Life = fs.Life, Kind = kind };

                                DynamicTargetSample tm = default;
                                StructSampleMeta sm = default;
                                DynamicSpawnMeta dsm = default;
                                bool hasT = hasTargetMeta && targetMetaMap.TryGetValue(id, out tm);
                                bool hasS = hasStructMeta && structMetaMap.TryGetValue(id, out sm);
                                bool hasD = hasSpawnMeta && spawnMetaMap.TryGetValue(id, out dsm);

                                if (baselineSamples != null && !hasT && !hasS && !hasD
                                    && baselineSamples.TryGetValue(id, out var prevS)
                                    && prevS.Kind == kind
                                    && prevS.Life == fs.Life
                                    && Math.Abs(prevS.X - fs.X) < 0.002f
                                    && Math.Abs(prevS.Y - fs.Y) < 0.002f)
                                {
                                    bw.Write((byte)0x01); // FlagUnchangedFromBaseline
                                    continue;
                                }

                                ulong packedXY = 0UL;
                                bool isPacked = TryPackPos5B(fs.X, fs.Y, out packedXY);
                                byte eFlags = (byte)((kind & 0x03) << 6); // bits 6..7 = 2-bit entity kind
                                if (fs.Life != 0) eFlags |= 0x02;
                                if (isPacked) eFlags |= 0x04;
                                if (hasT) eFlags |= 0x08;
                                if (hasS) eFlags |= 0x10;
                                if (hasD) eFlags |= 0x20;
                                bw.Write(eFlags);

                                if ((eFlags & 0x02) != 0) NetCommand.WriteZigZagVarInt32(bw, fs.Life);
                                if (isPacked)
                                    WritePacked5B(bw, packedXY);
                                else
                                {
                                    bw.Write(fs.X);
                                    bw.Write(fs.Y);
                                }

                                if (hasT)
                                {
                                    bool hasMove = !float.IsNaN(tm.MoveX) && !float.IsNaN(tm.MoveY);
                                    byte tf = (byte)((tm.TargetEntityId != 0UL ? 1 : 0) | (hasMove ? 2 : 0));
                                    bw.Write(tf);
                                    if ((tf & 1) != 0) bw.Write(tm.TargetEntityId);
                                    if ((tf & 2) != 0) { bw.Write(tm.MoveX); bw.Write(tm.MoveY); }
                                }
                                if (hasS)
                                {
                                    bw.Write(sm.TemplateId);
                                    NetCommand.WriteZigZagVarInt32(bw, sm.CellX);
                                    NetCommand.WriteZigZagVarInt32(bw, sm.CellY);
                                    bw.Write(sm.Width);
                                    bw.Write(sm.Height);
                                    bw.Write(sm.BuildFactor);
                                    bw.Write(sm.OwnerPlayerId);
                                }
                                if (hasD)
                                {
                                    bw.Write(dsm.TemplateId);
                                    bw.Write(dsm.TeamRaw);
                                    bw.Write(dsm.TargetEntityId);
                                    bw.Write(dsm.OwnerPlayerId);
                                }
                            }

                            if (hasEcon)
                            {
                                NetCommand.WriteZigZagVarInt32(bw, econSnap.Gold);
                                NetCommand.WriteZigZagVarInt32(bw, econSnap.Wood);
                                NetCommand.WriteZigZagVarInt32(bw, econSnap.Stone);
                                NetCommand.WriteZigZagVarInt32(bw, econSnap.Iron);
                                NetCommand.WriteZigZagVarInt32(bw, econSnap.Oil);
                                NetCommand.WriteZigZagVarInt32(bw, econSnap.FoodReserved);
                                NetCommand.WriteZigZagVarInt32(bw, econSnap.WorkersReserved);
                                NetCommand.WriteZigZagVarInt32(bw, econSnap.EnergyReserved);
                                NetCommand.WriteZigZagVarInt32(bw, econSnap.WoodProdRes);
                                NetCommand.WriteZigZagVarInt32(bw, econSnap.StoneProdRes);
                                NetCommand.WriteZigZagVarInt32(bw, econSnap.IronProdRes);
                                NetCommand.WriteZigZagVarInt32(bw, econSnap.OilProdRes);
                                WriteTechEntries(bw, econSnap.Techs, compact: true);
                                byte fCount = econSnap.Factions != null ? (byte)econSnap.Factions.Length : (byte)0;
                                bw.Write(fCount);
                                for (int fi = 0; fi < fCount; fi++)
                                {
                                    var fe = econSnap.Factions[fi];
                                    bw.Write(fe.PlayerId);
                                    NetCommand.WriteZigZagVarInt32(bw, fe.Gold);
                                    NetCommand.WriteZigZagVarInt32(bw, fe.Wood);
                                    NetCommand.WriteZigZagVarInt32(bw, fe.Stone);
                                    NetCommand.WriteZigZagVarInt32(bw, fe.Iron);
                                    NetCommand.WriteZigZagVarInt32(bw, fe.Oil);
                                    NetCommand.WriteZigZagVarInt32(bw, fe.FoodReserved);
                                    NetCommand.WriteZigZagVarInt32(bw, fe.WorkersReserved);
                                    NetCommand.WriteZigZagVarInt32(bw, fe.EnergyReserved);
                                    NetCommand.WriteZigZagVarInt32(bw, fe.WoodProdRes);
                                    NetCommand.WriteZigZagVarInt32(bw, fe.StoneProdRes);
                                    NetCommand.WriteZigZagVarInt32(bw, fe.IronProdRes);
                                    NetCommand.WriteZigZagVarInt32(bw, fe.OilProdRes);
                                    WriteTechEntries(bw, fe.Techs, compact: true);
                                }
                                WriteCoopTechAsyncState(bw, in econSnap);
                            }
                            if (hasProd)
                            {
                                int pCount = prodSnap != null ? prodSnap.Length : 0;
                                NetCommand.WriteVarUInt32(bw, (uint)pCount);
                                for (int i = 0; i < pCount; i++)
                                {
                                    var pq = prodSnap[i];
                                    bw.Write(pq.EntityId);
                                    int len = pq.CommandIds != null ? Math.Min(255, pq.CommandIds.Length) : 0;
                                    bw.Write((byte)len);
                                    for (int j = 0; j < len; j++)
                                        NetCommand.WriteZigZagVarInt32(bw, pq.CommandIds[j]);
                                }
                            }
                            int infCount = infectedStructIds != null ? infectedStructIds.Count : 0;
                            NetCommand.WriteVarUInt32(bw, (uint)infCount);
                            ulong prevInfId = 0UL;
                            for (int i = 0; i < infCount; i++)
                            {
                                ulong curInfId = infectedStructIds[i];
                                NetCommand.WriteVarUInt64(bw, curInfId - prevInfId);
                                prevInfId = curInfId;
                            }
                            bw.Flush();
                            byte[] rawBytes = rawMs.ToArray();
                            using (var outMs = new MemoryStream(Math.Max(64, rawBytes.Length / 3)))
                            {
                                using (var ds = new DeflateStream(outMs, CompressionLevel.Fastest, leaveOpen: true))
                                    ds.Write(rawBytes, 0, rawBytes.Length);
                                compressed = outMs.ToArray();
                            }
                        }

                        if (gen != _asyncGeneration) return;
                        lock (_driftBaselineLock)
                        {
                            _hostPendingBaselinesBySeq[seq] = new HostPendingBaseline
                            {
                                PeerId = targetPlayerId,
                                Tick = tick,
                                Seq = seq,
                                Samples = nextBaseline
                            };
                        }
                    }
                    else
                    {
                        int estCap = filtered.Count * 20 + 64
                            + (hasStructMeta ? structMetaMap.Count * 32 : 0)
                            + (hasTargetMeta ? targetMetaMap.Count * 24 : 0)
                            + (hasSpawnMeta ? spawnMetaMap.Count * 25 : 0);
                        using (var rawMs = new MemoryStream(estCap))
                        using (var bw = new BinaryWriter(rawMs))
                        {
                            bw.Write(sentMask);
                            bw.Write(flags);
                            bw.Write(filtered.Count);
                            for (int i = 0; i < filtered.Count; i++)
                            {
                                bw.Write(filtered[i].Id);
                                bw.Write(filtered[i].X);
                                bw.Write(filtered[i].Y);
                                bw.Write(filtered[i].Life);
                            }
                            if (hasEcon)
                            {
                                bw.Write(econSnap.Gold);
                                bw.Write(econSnap.Wood);
                                bw.Write(econSnap.Stone);
                                bw.Write(econSnap.Iron);
                                bw.Write(econSnap.Oil);
                                bw.Write(econSnap.FoodReserved);
                                bw.Write(econSnap.WorkersReserved);
                                bw.Write(econSnap.EnergyReserved);
                                bw.Write(econSnap.WoodProdRes);
                                bw.Write(econSnap.StoneProdRes);
                                bw.Write(econSnap.IronProdRes);
                                bw.Write(econSnap.OilProdRes);
                                WriteTechEntries(bw, econSnap.Techs, compact: false);
                                byte fCount = econSnap.Factions != null ? (byte)econSnap.Factions.Length : (byte)0;
                                bw.Write(fCount);
                                for (int fi = 0; fi < fCount; fi++)
                                {
                                    var fe = econSnap.Factions[fi];
                                    bw.Write(fe.PlayerId);
                                    bw.Write(fe.Gold);
                                    bw.Write(fe.Wood);
                                    bw.Write(fe.Stone);
                                    bw.Write(fe.Iron);
                                    bw.Write(fe.Oil);
                                    bw.Write(fe.FoodReserved);
                                    bw.Write(fe.WorkersReserved);
                                    bw.Write(fe.EnergyReserved);
                                    bw.Write(fe.WoodProdRes);
                                    bw.Write(fe.StoneProdRes);
                                    bw.Write(fe.IronProdRes);
                                    bw.Write(fe.OilProdRes);
                                    WriteTechEntries(bw, fe.Techs, compact: false);
                                }
                                WriteCoopTechAsyncState(bw, in econSnap);
                            }
                            if (hasProd)
                            {
                                int pCount = prodSnap != null ? prodSnap.Length : 0;
                                bw.Write(pCount);
                                for (int i = 0; i < pCount; i++)
                                {
                                    var pq = prodSnap[i];
                                    bw.Write(pq.EntityId);
                                    int len = pq.CommandIds != null ? Math.Min(255, pq.CommandIds.Length) : 0;
                                    bw.Write((byte)len);
                                    for (int j = 0; j < len; j++)
                                        bw.Write(pq.CommandIds[j]);
                                }
                            }
                            if (hasStructMeta)
                            {
                                bw.Write(structMetaMap.Count);
                                foreach (var sm in structMetaMap.Values)
                                {
                                    bw.Write(sm.Id);
                                    bw.Write(sm.TemplateId);
                                    bw.Write(sm.CellX);
                                    bw.Write(sm.CellY);
                                    bw.Write(sm.Width);
                                    bw.Write(sm.Height);
                                    bw.Write(sm.Life);
                                    bw.Write(sm.BuildFactor);
                                    bw.Write(sm.OwnerPlayerId);
                                }
                            }
                            if (hasTargetMeta)
                            {
                                bw.Write(targetMetaMap.Count);
                                foreach (var tm in targetMetaMap.Values)
                                {
                                    bw.Write(tm.Id);
                                    bw.Write(tm.TargetEntityId);
                                    bw.Write(tm.MoveX);
                                    bw.Write(tm.MoveY);
                                }
                            }
                            if (hasSpawnMeta)
                            {
                                bw.Write(spawnMetaMap.Count);
                                foreach (var dsm in spawnMetaMap.Values)
                                {
                                    bw.Write(dsm.Id);
                                    bw.Write(dsm.TemplateId);
                                    bw.Write(dsm.TeamRaw);
                                    bw.Write(dsm.TargetEntityId);
                                    bw.Write(dsm.OwnerPlayerId);
                                }
                            }
                            bw.Flush();
                            byte[] rawBytes = rawMs.ToArray();
                            using (var outMs = new MemoryStream(Math.Max(64, rawBytes.Length / 2)))
                            {
                                using (var ds = new DeflateStream(outMs, CompressionLevel.Fastest, leaveOpen: true))
                                    ds.Write(rawBytes, 0, rawBytes.Length);
                                compressed = outMs.ToArray();
                            }
                        }
                    }

                    if (gen != _asyncGeneration) return;

                    int totalLen = compressed.Length;
                    int totalChunks = Math.Max(1, (totalLen + ChunkSizeBytes - 1) / ChunkSizeBytes);
                    var chunks = new List<byte[]>(totalChunks);
                    for (int idx = 0; idx < totalChunks; idx++)
                    {
                        int offset = idx * ChunkSizeBytes;
                        int len = Math.Min(ChunkSizeBytes, totalLen - offset);
                        var chunk = new byte[len];
                        Buffer.BlockCopy(compressed, offset, chunk, 0, len);
                        chunks.Add(chunk);
                    }

                    _outgoingPosSyncQueue.Enqueue(new OutgoingPosSyncBatch
                    {
                        Generation = gen,
                        TargetPlayerId = targetPlayerId,
                        Seq = seq,
                        Tick = tick,
                        ApplyCorrection = applyLifeCorrection,
                        TotalCompressedLen = totalLen,
                        Chunks = chunks
                    });
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[AsyncPosAlign] Async compress failed: {ex.Message}");
                }
                finally
                {
                    lock (_posSyncBuildInFlightPeers)
                        _posSyncBuildInFlightPeers.Remove(targetPlayerId);
                }
            });
        }

        private static void OnPosDriftSyncChunkReceived(BinaryReader r)
        {
            int seq = r.ReadInt32();
            int tick = r.ReadInt32();
            bool applyCorrection = r.ReadBoolean();
            int totalChunks = r.ReadInt32();
            int chunkIdx = r.ReadInt32();
            int compressedTotalLen = r.ReadInt32();
            int len = r.ReadInt32();
            byte[] part = r.ReadBytes(len);

            if (!_posSyncIncoming.TryGetValue(seq, out var buf))
            {
                buf = new PosSyncReceiveBuffer
                {
                    SimTick = tick,
                    ApplyCorrection = applyCorrection,
                    TotalChunks = totalChunks,
                    CompressedTotalLen = compressedTotalLen
                };
                _posSyncIncoming[seq] = buf;
            }
            buf.Chunks[chunkIdx] = part;
            if (buf.Chunks.Count < buf.TotalChunks) return;

            _posSyncIncoming.Remove(seq);
            // Prune stale incomplete sequences if any
            if (_posSyncIncoming.Count > 4) _posSyncIncoming.Clear();

            byte[] compressed = new byte[buf.CompressedTotalLen];
            int offset = 0;
            for (int i = 0; i < buf.TotalChunks; i++)
            {
                if (!buf.Chunks.TryGetValue(i, out byte[] p)) return;
                Buffer.BlockCopy(p, 0, compressed, offset, p.Length);
                offset += p.Length;
            }

            bool hasClientPos = _tickPosCache.TryGetValue(buf.SimTick, out var clientSamples) && clientSamples != null;
            if (!hasClientPos)
                ModLogger.Warn($"[AsyncPosAlign] No cached client positions for Tick {buf.SimTick}; updating baseline only.");

            var clientSnapshot = hasClientPos ? clientSamples.ToArray() : Array.Empty<StateHasher.EntityPosSample>();
            EconSnapshot clientEcon = default;
            bool hasClientEcon = hasClientPos && _tickEconCache.TryGetValue(buf.SimTick, out clientEcon);
            StateHasher.ProdQueueSample[] clientProdSnap =
                hasClientPos && _tickProdCache.TryGetValue(buf.SimTick, out var clientProdList) && clientProdList != null
                    ? clientProdList.ToArray()
                    : Array.Empty<StateHasher.ProdQueueSample>();
            int gen = _asyncGeneration;
            int simTick = buf.SimTick;
            bool apply = buf.ApplyCorrection;

            Task.Run(() =>
            {
                try
                {
                    if (gen != _asyncGeneration) return;

                    int count;
                    ushort hostMask;
                    bool flagApplyLife;
                    bool flagApplyPos;
                    bool flagIncludeStatic;
                    bool flagHasEcon;
                    bool flagHasProd;
                    bool flagHasStructMeta;
                    bool flagHasTargetMeta;
                    bool flagHasSpawnMeta;
                    bool hasSampleKind = false;
                    bool hasInfectedSet = false;
                    bool hasTechPayload = false;
                    bool flagIdCounterDrifted = false;
                    ulong hostGlobalMaxId = 0UL;
                    int decodedChunkSeq = 0;
                    int baselineSeqUsed = 0;
                    int missingBaselineCount = 0;
                    List<StateHasher.EntityPosSample> hostSamples;
                    EconSnapshot hostEcon = default;
                    List<StateHasher.ProdQueueSample> hostProds = null;
                    List<StructSampleMeta> hostStructMetas = null;
                    HashSet<ulong> hostInfectedSet = null;
                    Dictionary<ulong, DynamicTargetSample> hostTargetMetas = null;
                    List<DynamicSpawnMeta> hostSpawnMetas = null;
                    using (var inMs = new MemoryStream(compressed))
                    using (var ds = new DeflateStream(inMs, CompressionMode.Decompress))
                    using (var br = new BinaryReader(ds))
                    {
                        ushort firstU16 = br.ReadUInt16();
                        if (firstU16 == 0)
                        {
                            byte ver = br.ReadByte();
                            if (ver < 2 || ver > 6) throw new InvalidDataException($"Unsupported PosDriftSync v{ver}");
                            hasSampleKind = ver >= 3;
                            hasInfectedSet = ver >= 5;
                            hasTechPayload = ver >= 6;
                            hostMask = br.ReadUInt16();
                            byte flags = br.ReadByte();
                            flagApplyLife = (flags & 1) != 0;
                            flagApplyPos = (flags & 2) != 0;
                            flagIncludeStatic = (flags & 4) != 0;
                            flagHasEcon = (flags & 8) != 0;
                            flagHasProd = (flags & 16) != 0;
                            flagHasStructMeta = (flags & 32) != 0;
                            flagHasTargetMeta = (flags & 64) != 0;
                            flagHasSpawnMeta = (flags & 128) != 0;
                            int chunkSeq = br.ReadInt32();
                            int baselineSeq = br.ReadInt32();
                            if (ver >= 4)
                            {
                                hostGlobalMaxId = NetCommand.ReadVarUInt64(br);
                                byte extFlags = br.ReadByte();
                                flagIdCounterDrifted = (extFlags & 1) != 0;
                            }
                            decodedChunkSeq = chunkSeq;
                            baselineSeqUsed = baselineSeq;
                            count = (int)NetCommand.ReadVarUInt32(br);

                            Dictionary<ulong, StateHasher.EntityPosSample> prevBase = null;
                            if (baselineSeq != 0)
                            {
                                lock (_driftBaselineLock)
                                {
                                    if (!_clientDriftBaselinesBySeq.TryGetValue(baselineSeq, out prevBase)
                                        && _clientPrevDriftSeq == baselineSeq && _clientPrevDriftSamples != null)
                                    {
                                        prevBase = _clientPrevDriftSamples;
                                    }
                                }
                            }

                            hostSamples = new List<StateHasher.EntityPosSample>(count);
                            var nextBase = new Dictionary<ulong, StateHasher.EntityPosSample>(count);
                            if (flagHasTargetMeta) hostTargetMetas = new Dictionary<ulong, DynamicTargetSample>(Math.Min(count, 256));
                            if (flagHasStructMeta) hostStructMetas = new List<StructSampleMeta>(32);
                            if (flagHasSpawnMeta) hostSpawnMetas = new List<DynamicSpawnMeta>(64);

                            ulong prevId = 0UL;
                            for (int i = 0; i < count; i++)
                            {
                                ulong id = prevId + NetCommand.ReadVarUInt64(br);
                                prevId = id;
                                byte eFlags = br.ReadByte();
                                StateHasher.EntityPosSample sample;
                                if ((eFlags & 0x01) != 0)
                                {
                                    if (prevBase != null && prevBase.TryGetValue(id, out var bs))
                                        sample = bs;
                                    else
                                    {
                                        // Never fabricate a zero (X=0, Y=0, Life=0) sample when baseline history is missing.
                                        missingBaselineCount++;
                                        continue;
                                    }
                                }
                                else
                                {
                                    int life = (eFlags & 0x02) != 0 ? NetCommand.ReadZigZagVarInt32(br) : 0;
                                    float sx, sy;
                                    if ((eFlags & 0x04) != 0)
                                        ReadPacked5B(br, out sx, out sy);
                                    else
                                    {
                                        sx = br.ReadSingle();
                                        sy = br.ReadSingle();
                                    }
                                    if (hasSampleKind)
                                    {
                                        byte kind = (byte)((eFlags >> 6) & 0x03);
                                        sample = new StateHasher.EntityPosSample
                                        {
                                            Id = id,
                                            X = sx,
                                            Y = sy,
                                            Life = life,
                                            IsDynamic = kind == SampleKindDynamicNonZombie || kind == SampleKindDynamicZombie,
                                            IsStructure = kind == SampleKindStructure,
                                            IsZombie = kind == SampleKindDynamicZombie
                                        };
                                    }
                                    else
                                    {
                                        sample = new StateHasher.EntityPosSample { Id = id, X = sx, Y = sy, Life = life };
                                    }

                                    if ((eFlags & 0x08) != 0)
                                    {
                                        byte tf = br.ReadByte();
                                        ulong tgtId = (tf & 1) != 0 ? br.ReadUInt64() : 0UL;
                                        float mx = float.NaN, my = float.NaN;
                                        if ((tf & 2) != 0) { mx = br.ReadSingle(); my = br.ReadSingle(); }
                                        if (hostTargetMetas == null) hostTargetMetas = new Dictionary<ulong, DynamicTargetSample>();
                                        hostTargetMetas[id] = new DynamicTargetSample { Id = id, TargetEntityId = tgtId, MoveX = mx, MoveY = my };
                                    }
                                    if ((eFlags & 0x10) != 0)
                                    {
                                        if (hostStructMetas == null) hostStructMetas = new List<StructSampleMeta>();
                                        hostStructMetas.Add(new StructSampleMeta
                                        {
                                            Id = id,
                                            TemplateId = br.ReadUInt64(),
                                            CellX = NetCommand.ReadZigZagVarInt32(br),
                                            CellY = NetCommand.ReadZigZagVarInt32(br),
                                            Width = br.ReadByte(),
                                            Height = br.ReadByte(),
                                            Life = life,
                                            BuildFactor = br.ReadSingle(),
                                            OwnerPlayerId = br.ReadByte()
                                        });
                                    }
                                    if ((eFlags & 0x20) != 0)
                                    {
                                        if (hostSpawnMetas == null) hostSpawnMetas = new List<DynamicSpawnMeta>();
                                        hostSpawnMetas.Add(new DynamicSpawnMeta
                                        {
                                            Id = id,
                                            TemplateId = br.ReadUInt64(),
                                            TeamRaw = br.ReadByte(),
                                            TargetEntityId = br.ReadUInt64(),
                                            OwnerPlayerId = br.ReadByte()
                                        });
                                    }
                                }
                                hostSamples.Add(sample);
                                nextBase[id] = sample;
                            }

                            lock (_driftBaselineLock)
                            {
                                if (missingBaselineCount == 0 && chunkSeq > 0)
                                {
                                    _clientPrevDriftSeq = chunkSeq;
                                    _clientPrevDriftSamples = nextBase;
                                    if (!_clientDriftBaselinesBySeq.ContainsKey(chunkSeq))
                                        _clientDriftBaselineOrder.Enqueue(chunkSeq);
                                    _clientDriftBaselinesBySeq[chunkSeq] = nextBase;
                                    while (_clientDriftBaselineOrder.Count > ClientDriftBaselineHistoryLimit)
                                    {
                                        int evictSeq = _clientDriftBaselineOrder.Dequeue();
                                        if (evictSeq != chunkSeq)
                                            _clientDriftBaselinesBySeq.Remove(evictSeq);
                                    }
                                }
                                else if (missingBaselineCount > 0)
                                {
                                    _clientPrevDriftSeq = 0;
                                    _clientPrevDriftSamples = null;
                                    _clientDriftBaselinesBySeq.Clear();
                                    _clientDriftBaselineOrder.Clear();
                                }
                            }

                            if (flagHasEcon)
                            {
                                hostEcon = new EconSnapshot
                                {
                                    Gold = NetCommand.ReadZigZagVarInt32(br),
                                    Wood = NetCommand.ReadZigZagVarInt32(br),
                                    Stone = NetCommand.ReadZigZagVarInt32(br),
                                    Iron = NetCommand.ReadZigZagVarInt32(br),
                                    Oil = NetCommand.ReadZigZagVarInt32(br),
                                    FoodReserved = NetCommand.ReadZigZagVarInt32(br),
                                    WorkersReserved = NetCommand.ReadZigZagVarInt32(br),
                                    EnergyReserved = NetCommand.ReadZigZagVarInt32(br),
                                    WoodProdRes = NetCommand.ReadZigZagVarInt32(br),
                                    StoneProdRes = NetCommand.ReadZigZagVarInt32(br),
                                    IronProdRes = NetCommand.ReadZigZagVarInt32(br),
                                    OilProdRes = NetCommand.ReadZigZagVarInt32(br),
                                    Techs = hasTechPayload ? ReadTechEntries(br, compact: true) : null
                                };
                                byte fCount = br.ReadByte();
                                if (fCount > 0)
                                {
                                    var fList = new FactionEconEntry[fCount];
                                    for (int fi = 0; fi < fCount; fi++)
                                    {
                                        fList[fi] = new FactionEconEntry
                                        {
                                            PlayerId = br.ReadByte(),
                                            Gold = NetCommand.ReadZigZagVarInt32(br),
                                            Wood = NetCommand.ReadZigZagVarInt32(br),
                                            Stone = NetCommand.ReadZigZagVarInt32(br),
                                            Iron = NetCommand.ReadZigZagVarInt32(br),
                                            Oil = NetCommand.ReadZigZagVarInt32(br),
                                            FoodReserved = NetCommand.ReadZigZagVarInt32(br),
                                            WorkersReserved = NetCommand.ReadZigZagVarInt32(br),
                                            EnergyReserved = NetCommand.ReadZigZagVarInt32(br),
                                            WoodProdRes = NetCommand.ReadZigZagVarInt32(br),
                                            StoneProdRes = NetCommand.ReadZigZagVarInt32(br),
                                            IronProdRes = NetCommand.ReadZigZagVarInt32(br),
                                            OilProdRes = NetCommand.ReadZigZagVarInt32(br),
                                            Techs = hasTechPayload ? ReadTechEntries(br, compact: true) : null
                                        };
                                    }
                                    hostEcon.Factions = fList;
                                }
                                if (hasTechPayload)
                                    ReadCoopTechAsyncState(br, ref hostEcon);
                            }
                            if (flagHasProd)
                            {
                                int pCount = (int)NetCommand.ReadVarUInt32(br);
                                hostProds = new List<StateHasher.ProdQueueSample>(pCount);
                                for (int i = 0; i < pCount; i++)
                                {
                                    ulong eid = br.ReadUInt64();
                                    int len = br.ReadByte();
                                    var cmdIds = len > 0 ? new int[len] : Array.Empty<int>();
                                    for (int j = 0; j < len; j++)
                                        cmdIds[j] = NetCommand.ReadZigZagVarInt32(br);
                                    hostProds.Add(new StateHasher.ProdQueueSample { EntityId = eid, CommandIds = cmdIds });
                                }
                            }
                            if (hasInfectedSet)
                            {
                                int infCount = (int)NetCommand.ReadVarUInt32(br);
                                if (infCount > 0)
                                {
                                    hostInfectedSet = new HashSet<ulong>();
                                    ulong prevInfId = 0UL;
                                    for (int i = 0; i < infCount; i++)
                                    {
                                        ulong curInfId = prevInfId + NetCommand.ReadVarUInt64(br);
                                        prevInfId = curInfId;
                                        hostInfectedSet.Add(curInfId);
                                    }
                                }
                            }
                        }
                        else
                        {
                            hostMask = firstU16;
                            byte flags = br.ReadByte();
                            flagApplyLife = (flags & 1) != 0;
                            flagApplyPos = (flags & 2) != 0;
                            flagIncludeStatic = (flags & 4) != 0;
                            flagHasEcon = (flags & 8) != 0;
                            flagHasProd = (flags & 16) != 0;
                            flagHasStructMeta = (flags & 32) != 0;
                            flagHasTargetMeta = (flags & 64) != 0;
                            flagHasSpawnMeta = (flags & 128) != 0;
                            count = br.ReadInt32();
                            hostSamples = new List<StateHasher.EntityPosSample>(count);
                            for (int i = 0; i < count; i++)
                            {
                                hostSamples.Add(new StateHasher.EntityPosSample
                                {
                                    Id = br.ReadUInt64(),
                                    X = br.ReadSingle(),
                                    Y = br.ReadSingle(),
                                    Life = br.ReadInt32()
                                });
                            }
                            if (flagHasEcon)
                            {
                                hostEcon = new EconSnapshot
                                {
                                    Gold = br.ReadInt32(),
                                    Wood = br.ReadInt32(),
                                    Stone = br.ReadInt32(),
                                    Iron = br.ReadInt32(),
                                    Oil = br.ReadInt32(),
                                    FoodReserved = br.ReadInt32(),
                                    WorkersReserved = br.ReadInt32(),
                                    EnergyReserved = br.ReadInt32(),
                                    WoodProdRes = br.ReadInt32(),
                                    StoneProdRes = br.ReadInt32(),
                                    IronProdRes = br.ReadInt32(),
                                    OilProdRes = br.ReadInt32(),
                                    Techs = ReadTechEntries(br, compact: false)
                                };
                                byte fCount = br.ReadByte();
                                if (fCount > 0)
                                {
                                    var fList = new FactionEconEntry[fCount];
                                    for (int fi = 0; fi < fCount; fi++)
                                    {
                                        fList[fi] = new FactionEconEntry
                                        {
                                            PlayerId = br.ReadByte(),
                                            Gold = br.ReadInt32(),
                                            Wood = br.ReadInt32(),
                                            Stone = br.ReadInt32(),
                                            Iron = br.ReadInt32(),
                                            Oil = br.ReadInt32(),
                                            FoodReserved = br.ReadInt32(),
                                            WorkersReserved = br.ReadInt32(),
                                            EnergyReserved = br.ReadInt32(),
                                            WoodProdRes = br.ReadInt32(),
                                            StoneProdRes = br.ReadInt32(),
                                            IronProdRes = br.ReadInt32(),
                                            OilProdRes = br.ReadInt32(),
                                            Techs = ReadTechEntries(br, compact: false)
                                        };
                                    }
                                    hostEcon.Factions = fList;
                                }
                                ReadCoopTechAsyncState(br, ref hostEcon);
                            }
                            if (flagHasProd)
                            {
                                int pCount = br.ReadInt32();
                                hostProds = new List<StateHasher.ProdQueueSample>(pCount);
                                for (int i = 0; i < pCount; i++)
                                {
                                    ulong eid = br.ReadUInt64();
                                    int len = br.ReadByte();
                                    var cmdIds = len > 0 ? new int[len] : Array.Empty<int>();
                                    for (int j = 0; j < len; j++)
                                        cmdIds[j] = br.ReadInt32();
                                    hostProds.Add(new StateHasher.ProdQueueSample { EntityId = eid, CommandIds = cmdIds });
                                }
                            }
                            if (flagHasStructMeta)
                            {
                                int sCount = br.ReadInt32();
                                hostStructMetas = new List<StructSampleMeta>(sCount);
                                for (int i = 0; i < sCount; i++)
                                {
                                    hostStructMetas.Add(new StructSampleMeta
                                    {
                                        Id = br.ReadUInt64(),
                                        TemplateId = br.ReadUInt64(),
                                        CellX = br.ReadInt32(),
                                        CellY = br.ReadInt32(),
                                        Width = br.ReadByte(),
                                        Height = br.ReadByte(),
                                        Life = br.ReadInt32(),
                                        BuildFactor = br.ReadSingle(),
                                        OwnerPlayerId = br.ReadByte()
                                    });
                                }
                            }
                            if (flagHasTargetMeta)
                            {
                                int tCount = br.ReadInt32();
                                hostTargetMetas = new Dictionary<ulong, DynamicTargetSample>(tCount);
                                for (int i = 0; i < tCount; i++)
                                {
                                    var tm = new DynamicTargetSample
                                    {
                                        Id = br.ReadUInt64(),
                                        TargetEntityId = br.ReadUInt64(),
                                        MoveX = br.ReadSingle(),
                                        MoveY = br.ReadSingle()
                                    };
                                    hostTargetMetas[tm.Id] = tm;
                                }
                            }
                            if (flagHasSpawnMeta)
                            {
                                int dCount = br.ReadInt32();
                                hostSpawnMetas = new List<DynamicSpawnMeta>(dCount);
                                for (int i = 0; i < dCount; i++)
                                {
                                    hostSpawnMetas.Add(new DynamicSpawnMeta
                                    {
                                        Id = br.ReadUInt64(),
                                        TemplateId = br.ReadUInt64(),
                                        TeamRaw = br.ReadByte(),
                                        TargetEntityId = br.ReadUInt64(),
                                        OwnerPlayerId = br.ReadByte()
                                    });
                                }
                            }
                        }
                    }

                    if (gen != _asyncGeneration) return;

                    if (missingBaselineCount > 0)
                    {
                        ModLogger.Warn($"[AsyncPosAlign] Missing baseline seq={baselineSeqUsed} at Tick {simTick} (missing={missingBaselineCount}/{count}); requesting full baseline.");
                        _incomingPosAlignQueue.Enqueue(new PendingPosAlignApply
                        {
                            Generation = gen,
                            Tick = simTick,
                            BaselineAckSeq = -1,
                            SkipApplyBaselineOnly = true
                        });
                        return;
                    }

                    if (!hasClientPos)
                    {
                        _incomingPosAlignQueue.Enqueue(new PendingPosAlignApply
                        {
                            Generation = gen,
                            Tick = simTick,
                            BaselineAckSeq = decodedChunkSeq,
                            SkipApplyBaselineOnly = true
                        });
                        return;
                    }

                    var clientMap = new Dictionary<ulong, StateHasher.EntityPosSample>(clientSnapshot.Length);
                    for (int i = 0; i < clientSnapshot.Length; i++)
                        clientMap[clientSnapshot[i].Id] = clientSnapshot[i];

                    HashSet<ulong> prevAliveZombies = null;
                    lock (_clientEpochZombieLock)
                    {
                        if (simTick > _clientLastEpochZombieTick)
                        {
                            if (_clientLastEpochAliveZombies.Count > 0)
                                prevAliveZombies = new HashSet<ulong>(_clientLastEpochAliveZombies);
                            _clientLastEpochAliveZombies.Clear();
                            for (int zi = 0; zi < clientSnapshot.Length; zi++)
                            {
                                if (clientSnapshot[zi].IsZombie && clientSnapshot[zi].Life > 0)
                                    _clientLastEpochAliveZombies.Add(clientSnapshot[zi].Id);
                            }
                            _clientLastEpochZombieTick = simTick;
                        }
                    }

                    bool effectiveApplyLife = apply && flagApplyLife;
                    int comparedCount = 0;
                    int drifted001 = 0, drifted01 = 0, drifted1 = 0, drifted5 = 0;
                    int nearPlayerCompared = 0, nearPlayerDrifted001 = 0, nearPlayerDrifted5 = 0, nearPlayerDrifted2 = 0;
                    int lifeDiffCount = 0, missingOnHost = 0, missingOnClient = 0, missingNonZombieOnClient = 0;
                    int idTypeCollisions = 0, suspectedIdShiftCount = 0;
                    float maxDelta = 0f, nearPlayerMaxDelta = 0f;
                    ulong maxDeltaId = 0;
                    ulong hostMaxId = hostGlobalMaxId;
                    double sumSq = 0.0;
                    double nearPlayerSumSq = 0.0;
                    // Coarse 8x8-cell player presence map (64x64 covers up to 512x512 world grids; radius 4 blocks = 32 cells)
                    var nearPlayerTileMask = new bool[64 * 64];
                    for (int ci = 0; ci < clientSnapshot.Length; ci++)
                    {
                        var pcs = clientSnapshot[ci];
                        if (pcs.IsZombie || pcs.Life <= 0 || (!pcs.IsStructure && !pcs.IsDynamic))
                            continue;
                        int bx = Math.Max(0, Math.Min(63, ((int)pcs.X) >> 3));
                        int by = Math.Max(0, Math.Min(63, ((int)pcs.Y) >> 3));
                        int minX = Math.Max(0, bx - 4), maxX = Math.Min(63, bx + 4);
                        int minY = Math.Max(0, by - 4), maxY = Math.Min(63, by + 4);
                        for (int ty = minY; ty <= maxY; ty++)
                        {
                            int row = ty << 6;
                            for (int tx = minX; tx <= maxX; tx++)
                                nearPlayerTileMask[row | tx] = true;
                        }
                    }
                    List<EntityDeltaFix> deltas = apply ? new List<EntityDeltaFix>(64) : null;
                    HashSet<ulong> driftedPosIds15 = (apply && flagHasTargetMeta) ? new HashSet<ulong>() : null;
                    HashSet<ulong> collidedIds = null;
                    List<EntityLifeFix> lifeFixes = effectiveApplyLife ? new List<EntityLifeFix>(64) : null;
                    List<StructInfectionFix> structInfectionFixes = null;
                    List<ulong> favorKillZombiesForHost = null;
                    HashSet<ulong> favorLocallyDeadZombieIds = null;
                    var hostIds = new HashSet<ulong>();
                    var hostSampleMap = (flagHasSpawnMeta || flagHasStructMeta)
                        ? new Dictionary<ulong, StateHasher.EntityPosSample>(hostSamples.Count)
                        : null;
                    HashSet<ulong> hostStructIdSet = null;
                    if (flagHasStructMeta && hostStructMetas != null && hostStructMetas.Count > 0)
                    {
                        hostStructIdSet = new HashSet<ulong>();
                        for (int i = 0; i < hostStructMetas.Count; i++)
                            hostStructIdSet.Add(hostStructMetas[i].Id);
                    }
                    Dictionary<ulong, byte> hostSpawnTeamMap = null;
                    if (flagHasSpawnMeta && hostSpawnMetas != null)
                    {
                        hostSpawnTeamMap = new Dictionary<ulong, byte>(hostSpawnMetas.Count);
                        for (int i = 0; i < hostSpawnMetas.Count; i++)
                            hostSpawnTeamMap[hostSpawnMetas[i].Id] = hostSpawnMetas[i].TeamRaw;
                    }

                    for (int i = 0; i < hostSamples.Count; i++)
                    {
                        var hs = hostSamples[i];
                        hostIds.Add(hs.Id);
                        if (hostSampleMap != null) hostSampleMap[hs.Id] = hs;
                        if ((hs.Id & 0xC000000000000000UL) == 0UL && hs.Id > hostMaxId) hostMaxId = hs.Id;
                        if (!clientMap.TryGetValue(hs.Id, out StateHasher.EntityPosSample cs))
                        {
                            // Dead zombie corpses (Life <= 0) remain PhysicalType == Dynamic for 6s while fading out;
                            // if Client already freed the corpse to DXEntityPool, do not count it as a missing entity.
                            if (hasSampleKind && hs.IsDynamic && hs.IsZombie && hs.Life <= 0)
                                continue;

                            bool isNonZombieHost = (hasSampleKind && !hs.IsZombie)
                                || (hostStructIdSet != null && hostStructIdSet.Contains(hs.Id))
                                || (hostSpawnTeamMap != null
                                    && hostSpawnTeamMap.TryGetValue(hs.Id, out byte ht)
                                    && ht == 0);
                            // Zombie alive on Client in previous epoch and now gone locally => killed by players on Client.
                            // Keep it dead locally and forward to Host rather than respawning it via DynamicSpawns.
                            if (effectiveApplyLife && !isNonZombieHost && hs.Life > 0
                                && prevAliveZombies != null && prevAliveZombies.Contains(hs.Id)
                                && (favorKillZombiesForHost == null || favorKillZombiesForHost.Count < MaxFavorKillsPerEpoch))
                            {
                                (favorKillZombiesForHost ?? (favorKillZombiesForHost = new List<ulong>(16))).Add(hs.Id);
                                (favorLocallyDeadZombieIds ?? (favorLocallyDeadZombieIds = new HashSet<ulong>())).Add(hs.Id);
                                continue;
                            }
                            missingOnClient++;
                            if (isNonZombieHost)
                                missingNonZombieOnClient++;
                            continue;
                        }

                        // Strong cross-type ID collision guard: Host static buildings / player units can never
                        // be matched against Client zombies (or vice versa) when DXGuid counters drift.
                        bool kindMismatch = false;
                        if (hasSampleKind)
                        {
                            kindMismatch = hs.IsDynamic != cs.IsDynamic
                                || hs.IsStructure != cs.IsStructure
                                || hs.IsZombie != cs.IsZombie;
                        }
                        else if (hostStructIdSet != null && hostStructIdSet.Contains(hs.Id) && !cs.IsStructure)
                        {
                            kindMismatch = true;
                        }

                        byte expTeamFilter = 0;
                        if (hasSampleKind)
                        {
                            if (hs.IsDynamic) expTeamFilter = hs.IsZombie ? (byte)2 : (byte)1;
                            else expTeamFilter = hs.IsStructure ? (byte)3 : (byte)4;
                        }
                        if (!kindMismatch && hostSpawnTeamMap != null && hostSpawnTeamMap.TryGetValue(hs.Id, out byte hTeamRaw))
                        {
                            bool hIsPlayer = hTeamRaw == 0;
                            if (hIsPlayer == cs.IsZombie)
                                kindMismatch = true;
                            else if (expTeamFilter == 0)
                                expTeamFilter = hIsPlayer ? (byte)1 : (byte)2;
                        }

                        if (kindMismatch)
                        {
                            idTypeCollisions++;
                            if (collidedIds == null) collidedIds = new HashSet<ulong>();
                            collidedIds.Add(hs.Id);
                            // Self-heal isolated zombie-vs-player ID collisions without touching player units/structures.
                            if (effectiveApplyLife && idTypeCollisions <= MaxIsolatedTypeCollisions && hasSampleKind)
                            {
                                if (cs.IsZombie && !hs.IsZombie && cs.Life > 0)
                                {
                                    lifeFixes.Add(new EntityLifeFix { Id = cs.Id, Delta = 0, Kill = true, ExpectedTeamFilter = 2 });
                                }
                                else if (hs.IsZombie && !cs.IsZombie && hs.Life > 0
                                    && (favorKillZombiesForHost == null || favorKillZombiesForHost.Count < MaxFavorKillsPerEpoch))
                                {
                                    (favorKillZombiesForHost ?? (favorKillZombiesForHost = new List<ulong>(16))).Add(hs.Id);
                                }
                            }
                            continue;
                        }

                        bool bothDynamic = cs.IsDynamic && (!hasSampleKind || hs.IsDynamic);
                        float dx = 0f, dy = 0f, dist = 0f;
                        bool idNotShifted = !flagIdCounterDrifted
                            || (hs.Id & LockstepClock.SpawnerScopedGuidMask) == LockstepClock.SpawnerScopedGuidPrefix;
                        float collisionCutoff = idNotShifted
                            ? (cs.IsZombie ? MaxWildernessZombieSnapCells : MaxUnshiftedPlayerUnitSnapCells)
                            : MaxIdCollisionDistCells;
                        if (bothDynamic)
                        {
                            dx = hs.X - cs.X;
                            dy = hs.Y - cs.Y;
                            dist = (float)Math.Sqrt(dx * dx + dy * dy);
                            // Same-kind dynamic entities separated beyond collisionCutoff indicate a
                            // DXGuid ID-shift across unrelated units/zombies: never teleport, overwrite HP, or retarget.
                            if (dist > collisionCutoff)
                            {
                                suspectedIdShiftCount++;
                                if (collidedIds == null) collidedIds = new HashSet<ulong>();
                                collidedIds.Add(hs.Id);
                                continue;
                            }
                        }

                        // Host-authoritative HP, except Zombie death/alive divergence favors Death on both peers.
                        if (hs.Life != cs.Life)
                        {
                            lifeDiffCount++;
                            if (effectiveApplyLife)
                            {
                                if (cs.IsZombie && cs.Life <= 0 && hs.Life > 0
                                    && (favorKillZombiesForHost == null || favorKillZombiesForHost.Count < MaxFavorKillsPerEpoch))
                                {
                                    (favorKillZombiesForHost ?? (favorKillZombiesForHost = new List<ulong>(16))).Add(hs.Id);
                                    (favorLocallyDeadZombieIds ?? (favorLocallyDeadZombieIds = new HashSet<ulong>())).Add(hs.Id);
                                }
                                else
                                {
                                    lifeFixes.Add(new EntityLifeFix { Id = hs.Id, Delta = hs.Life - cs.Life, Kill = hs.Life <= 0, ExpectedTeamFilter = expTeamFilter });
                                }
                            }
                        }

                        if (hasInfectedSet && cs.IsStructure)
                        {
                            bool hInf = hostInfectedSet != null && hostInfectedSet.Contains(hs.Id);
                            if (hInf != cs.IsInfected)
                            {
                                lifeDiffCount++;
                                if (effectiveApplyLife)
                                {
                                    if (structInfectionFixes == null)
                                        structInfectionFixes = new List<StructInfectionFix>(4);
                                    structInfectionFixes.Add(new StructInfectionFix { Id = hs.Id, TargetInfected = hInf });
                                }
                            }
                        }

                        if (!bothDynamic) continue;
                        comparedCount++;

                        bool isNearOrPlayer = !cs.IsZombie
                            || nearPlayerTileMask[(Math.Max(0, Math.Min(63, ((int)hs.Y) >> 3)) << 6) | Math.Max(0, Math.Min(63, ((int)hs.X) >> 3))]
                            || nearPlayerTileMask[(Math.Max(0, Math.Min(63, ((int)cs.Y) >> 3)) << 6) | Math.Max(0, Math.Min(63, ((int)cs.X) >> 3))];
                        if (isNearOrPlayer)
                            nearPlayerCompared++;

                        if (dist > 0.001f)
                        {
                            drifted001++;
                            sumSq += dist * dist;
                            if (isNearOrPlayer)
                            {
                                nearPlayerDrifted001++;
                                nearPlayerSumSq += dist * dist;
                            }
                        }
                        if (dist > 0.01f) drifted01++;
                        if (dist > 0.1f) drifted1++;
                        if (dist > 0.5f)
                        {
                            drifted5++;
                            if (isNearOrPlayer)
                            {
                                nearPlayerDrifted5++;
                                if (dist > 2.0f)
                                    nearPlayerDrifted2++;
                            }
                        }

                        if (dist > maxDelta)
                        {
                            maxDelta = dist;
                            maxDeltaId = hs.Id;
                        }
                        if (isNearOrPlayer && dist > nearPlayerMaxDelta)
                            nearPlayerMaxDelta = dist;

                        if (driftedPosIds15 != null && dist >= 0.15f)
                            driftedPosIds15.Add(hs.Id);
                        float maxAllowedSnap = cs.IsZombie
                            ? (idNotShifted ? MaxWildernessZombieSnapCells : MaxIdCollisionDistCells)
                            : (idNotShifted ? MaxUnshiftedPlayerUnitSnapCells : MaxAsyncNudgeCells);
                        if (apply && dist >= MinAsyncPosSnapCells && dist <= maxAllowedSnap)
                            deltas.Add(new EntityDeltaFix { Id = hs.Id, Dx = dx, Dy = dy });
                    }

                    int shiftTripMin = Math.Max(16, comparedCount / 80);
                    bool idCollisionTrip = idTypeCollisions > MaxIsolatedTypeCollisions || suspectedIdShiftCount >= shiftTripMin;
                    bool structCollisionTrip = idTypeCollisions > 0 || idCollisionTrip;

                    // Dynamic entities alive on the client (Life > 0) but absent on the Host at the same epoch tick,
                    // whose ID the Host has already allocated past (cs.Id <= hostMaxId), are host-killed stragglers.
                    // Dead zombie corpses (Life <= 0) remain Dynamic for 6s during fade-out and must be excluded so
                    // corpse pool-free timing differences never inflate missingOnHost or block straggler cleanup.
                    var missingOnHostZombieIds = (effectiveApplyLife && !idCollisionTrip) ? new List<ulong>(16) : null;
                    for (int i = 0; i < clientSnapshot.Length; i++)
                    {
                        var cs = clientSnapshot[i];
                        if (!cs.IsDynamic || cs.Life <= 0) continue;
                        if ((hostMask & (1 << (int)(cs.Id & 0xFUL))) == 0) continue;
                        if (hostIds.Contains(cs.Id)) continue;
                        if (!cs.IsZombie && cs.Id > hostMaxId) continue;
                        missingOnHost++;
                        if (cs.IsZombie)
                            missingOnHostZombieIds?.Add(cs.Id);
                    }
                    if (effectiveApplyLife && !idCollisionTrip && missingOnHostZombieIds != null && missingOnHostZombieIds.Count > 0)
                    {
                        // Never shut off straggler cleanup above 96 missing zombies: drain in deterministic
                        // capped batches every epoch (prioritizing collision-immune SpawnerScopedGuid zombies).
                        if (missingOnHostZombieIds.Count > 1)
                        {
                            missingOnHostZombieIds.Sort((a, b) =>
                            {
                                bool aScoped = (a & LockstepClock.SpawnerScopedGuidMask) == LockstepClock.SpawnerScopedGuidPrefix;
                                bool bScoped = (b & LockstepClock.SpawnerScopedGuidMask) == LockstepClock.SpawnerScopedGuidPrefix;
                                if (aScoped != bScoped) return aScoped ? -1 : 1;
                                return a.CompareTo(b);
                            });
                        }
                        int addedKills = 0;
                        for (int i = 0; i < missingOnHostZombieIds.Count && addedKills < MaxStragglerCleanupPerEpoch; i++)
                        {
                            ulong zid = missingOnHostZombieIds[i];
                            if (collidedIds != null && collidedIds.Contains(zid))
                                continue;
                            bool zScoped = (zid & LockstepClock.SpawnerScopedGuidMask) == LockstepClock.SpawnerScopedGuidPrefix;
                            if (flagIdCounterDrifted && !zScoped && zid > hostMaxId)
                                continue;
                            lifeFixes.Add(new EntityLifeFix { Id = zid, Delta = 0, Kill = true, ExpectedTeamFilter = 2 });
                            addedKills++;
                        }
                    }

                    // Phase 2A: Resource & reservation deltas (Archon + per-faction Multi-Faction ledgers)
                    bool applyEconCorrection = false;
                    int deltaGold = 0, deltaWood = 0, deltaStone = 0, deltaIron = 0, deltaOil = 0;
                    int deltaFoodRes = 0, deltaWorkRes = 0, deltaEngRes = 0;
                    int deltaWoodProdRes = 0, deltaStoneProdRes = 0, deltaIronProdRes = 0, deltaOilProdRes = 0;
                    FactionEconEntry[] mfDeltas = null;
                    List<TechFixItem> techFixes = null;
                    bool applyCoopTechAlign = false;
                    if (apply && flagHasEcon && hasClientEcon)
                    {
                        deltaGold = hostEcon.Gold - clientEcon.Gold;
                        deltaWood = hostEcon.Wood - clientEcon.Wood;
                        deltaStone = hostEcon.Stone - clientEcon.Stone;
                        deltaIron = hostEcon.Iron - clientEcon.Iron;
                        deltaOil = hostEcon.Oil - clientEcon.Oil;
                        deltaFoodRes = hostEcon.FoodReserved - clientEcon.FoodReserved;
                        deltaWorkRes = hostEcon.WorkersReserved - clientEcon.WorkersReserved;
                        deltaEngRes = hostEcon.EnergyReserved - clientEcon.EnergyReserved;
                        deltaWoodProdRes = hostEcon.WoodProdRes - clientEcon.WoodProdRes;
                        deltaStoneProdRes = hostEcon.StoneProdRes - clientEcon.StoneProdRes;
                        deltaIronProdRes = hostEcon.IronProdRes - clientEcon.IronProdRes;
                        deltaOilProdRes = hostEcon.OilProdRes - clientEcon.OilProdRes;
                        applyEconCorrection = deltaGold != 0 || deltaWood != 0 || deltaStone != 0 || deltaIron != 0 || deltaOil != 0
                            || deltaFoodRes != 0 || deltaWorkRes != 0 || deltaEngRes != 0
                            || deltaWoodProdRes != 0 || deltaStoneProdRes != 0 || deltaIronProdRes != 0 || deltaOilProdRes != 0;

                        if (hostEcon.Factions != null && clientEcon.Factions != null)
                        {
                            var fdList = new List<FactionEconEntry>(hostEcon.Factions.Length);
                            for (int fi = 0; fi < hostEcon.Factions.Length; fi++)
                            {
                                var hf = hostEcon.Factions[fi];
                                FactionEconEntry cf = default;
                                bool matched = false;
                                for (int ci = 0; ci < clientEcon.Factions.Length; ci++)
                                {
                                    if (clientEcon.Factions[ci].PlayerId == hf.PlayerId)
                                    {
                                        cf = clientEcon.Factions[ci];
                                        matched = true;
                                        break;
                                    }
                                }
                                if (!matched) continue;
                                AppendTechDiffs(hf.PlayerId, hf.Techs, cf.Techs, ref techFixes);
                                var d = new FactionEconEntry
                                {
                                    PlayerId = hf.PlayerId,
                                    Gold = hf.Gold - cf.Gold,
                                    Wood = hf.Wood - cf.Wood,
                                    Stone = hf.Stone - cf.Stone,
                                    Iron = hf.Iron - cf.Iron,
                                    Oil = hf.Oil - cf.Oil,
                                    // Reservations (Food/Workers/Energy/*ProdRes) are strictly derived from active
                                    // Structure CurrentCommand + OrdersQueued inside FactionContextManager.RecalculateAllFactions()
                                    // and synced via AsyncProdAlign; never inject raw reservation deltas here.
                                    FoodReserved = 0,
                                    WorkersReserved = 0,
                                    EnergyReserved = 0,
                                    WoodProdRes = 0,
                                    StoneProdRes = 0,
                                    IronProdRes = 0,
                                    OilProdRes = 0
                                };
                                if (d.Gold != 0 || d.Wood != 0 || d.Stone != 0 || d.Iron != 0 || d.Oil != 0
                                    || d.FoodReserved != 0 || d.WorkersReserved != 0 || d.EnergyReserved != 0
                                    || d.WoodProdRes != 0 || d.StoneProdRes != 0 || d.IronProdRes != 0 || d.OilProdRes != 0)
                                {
                                    fdList.Add(d);
                                    applyEconCorrection = true;
                                }
                            }
                            if (fdList.Count > 0)
                                mfDeltas = fdList.ToArray();
                        }
                        else if (hostEcon.Factions == null && clientEcon.Factions == null)
                        {
                            AppendTechDiffs(0, hostEcon.Techs, clientEcon.Techs, ref techFixes);
                        }

                        if (hostEcon.HasCoopTechState
                            && (!clientEcon.HasCoopTechState
                                || hostEcon.CoopTechPackedState != clientEcon.CoopTechPackedState))
                        {
                            applyCoopTechAlign = true;
                        }
                    }

                    // Phase 2B: Production queue fixes
                    List<ProdQueueFixItem> prodQueueFixes = null;
                    if (apply && flagHasProd)
                    {
                        var clientProdMap = new Dictionary<ulong, int[]>(clientProdSnap.Length);
                        for (int i = 0; i < clientProdSnap.Length; i++)
                            clientProdMap[clientProdSnap[i].EntityId] = clientProdSnap[i].CommandIds ?? Array.Empty<int>();
                        var hostProdMap = new Dictionary<ulong, int[]>(hostProds != null ? hostProds.Count : 0);
                        if (hostProds != null)
                        {
                            for (int i = 0; i < hostProds.Count; i++)
                            {
                                var hp = hostProds[i];
                                int[] hCmds = hp.CommandIds ?? Array.Empty<int>();
                                hostProdMap[hp.EntityId] = hCmds;
                                int[] cCmds = clientProdMap.TryGetValue(hp.EntityId, out var found) ? found : Array.Empty<int>();
                                if (!IntArraysEqual(hCmds, cCmds))
                                {
                                    if (prodQueueFixes == null) prodQueueFixes = new List<ProdQueueFixItem>(8);
                                    prodQueueFixes.Add(new ProdQueueFixItem
                                    {
                                        EntityId = hp.EntityId,
                                        ExpectedClientCommandIds = cCmds,
                                        HostCommandIds = hCmds
                                    });
                                }
                            }
                        }
                        foreach (var kvp in clientProdMap)
                        {
                            if (!hostProdMap.ContainsKey(kvp.Key))
                            {
                                if (prodQueueFixes == null) prodQueueFixes = new List<ProdQueueFixItem>(8);
                                prodQueueFixes.Add(new ProdQueueFixItem
                                {
                                    EntityId = kvp.Key,
                                    ExpectedClientCommandIds = kvp.Value,
                                    HostCommandIds = Array.Empty<int>()
                                });
                            }
                        }
                    }

                    // Phase 2C: Small static structure alignment (missing/extra <= 8)
                    // Suppressed whenever ID collisions/shifts are detected, and guarded by spatial proximity so
                    // an identical building with a shifted DXGuid is never destroyed or duplicated.
                    List<StructSampleMeta> structBuilds = null;
                    List<ulong> structDestroys = null;
                    if (apply && !structCollisionTrip && flagHasStructMeta && flagIncludeStatic && hostStructMetas != null)
                    {
                        bool structShiftDetected = false;
                        var missingStructs = new List<StructSampleMeta>(8);
                        for (int i = 0; i < hostStructMetas.Count; i++)
                        {
                            var sm = hostStructMetas[i];
                            if (clientMap.ContainsKey(sm.Id)) continue;

                            float hx = sm.CellX + sm.Width * 0.5f;
                            float hy = sm.CellY + sm.Height * 0.5f;
                            if (hostSampleMap != null && hostSampleMap.TryGetValue(sm.Id, out var hsm))
                            {
                                hx = hsm.X;
                                hy = hsm.Y;
                            }
                            bool existsNearbyOnClient = false;
                            for (int ci = 0; ci < clientSnapshot.Length; ci++)
                            {
                                var cs = clientSnapshot[ci];
                                if (!cs.IsStructure) continue;
                                float sdx = cs.X - hx;
                                float sdy = cs.Y - hy;
                                if (sdx * sdx + sdy * sdy <= 0.25f) // within 0.5 cells => exact same building cell under shifted ID (adjacent 1x1 walls are >= 1.0 cell apart)
                                {
                                    existsNearbyOnClient = true;
                                    break;
                                }
                            }
                            if (existsNearbyOnClient)
                            {
                                structShiftDetected = true;
                                idTypeCollisions++;
                                continue;
                            }
                            missingStructs.Add(sm);
                        }
                        var extraStructs = new List<ulong>(8);
                        for (int i = 0; i < clientSnapshot.Length; i++)
                        {
                            var cs = clientSnapshot[i];
                            if (!cs.IsStructure) continue;
                            if ((hostMask & (1 << (int)(cs.Id & 0xFUL))) == 0) continue;
                            if (hostIds.Contains(cs.Id)) continue;

                            bool existsNearbyOnHost = false;
                            for (int hi = 0; hi < hostStructMetas.Count; hi++)
                            {
                                var sm = hostStructMetas[hi];
                                float hx = sm.CellX + sm.Width * 0.5f;
                                float hy = sm.CellY + sm.Height * 0.5f;
                                if (hostSampleMap != null && hostSampleMap.TryGetValue(sm.Id, out var hsm))
                                {
                                    hx = hsm.X;
                                    hy = hsm.Y;
                                }
                                float sdx = cs.X - hx;
                                float sdy = cs.Y - hy;
                                if (sdx * sdx + sdy * sdy <= 0.25f)
                                {
                                    existsNearbyOnHost = true;
                                    break;
                                }
                            }
                            if (existsNearbyOnHost)
                            {
                                structShiftDetected = true;
                                idTypeCollisions++;
                                continue;
                            }
                            extraStructs.Add(cs.Id);
                        }
                        if (structShiftDetected)
                        {
                            // Isolated shifted structure IDs suppress Phase 2C struct builds/destroys via the else-if branch,
                            // while only sustained/widespread collisions trip the global idCollisionTrip breaker.
                            if (idTypeCollisions > MaxIsolatedTypeCollisions)
                                idCollisionTrip = true;
                        }
                        else if (missingStructs.Count <= 8 && extraStructs.Count <= 8)
                        {
                            if (missingStructs.Count > 0)
                            {
                                missingStructs.Sort((a, b) => a.Id.CompareTo(b.Id));
                                structBuilds = missingStructs;
                            }
                            if (extraStructs.Count > 0)
                            {
                                extraStructs.Sort();
                                structDestroys = extraStructs;
                            }
                        }
                    }

                    // Phase 3B: Capped dynamic entity spawns (up to 256 per epoch, non-zombies prioritized; never shuts off above 96)
                    List<DynamicSpawnSample> dynamicSpawns = null;
                    if (apply && !idCollisionTrip && flagHasSpawnMeta && hostSpawnMetas != null && hostSampleMap != null)
                    {
                        var pendingSpawns = new List<DynamicSpawnSample>(Math.Min(MaxDynamicSpawnsPerEpoch, hostSpawnMetas.Count));
                        for (int i = 0; i < hostSpawnMetas.Count; i++)
                        {
                            var dsm = hostSpawnMetas[i];
                            if (collidedIds != null && collidedIds.Contains(dsm.Id))
                                continue;
                            if ((flagIdCounterDrifted || idTypeCollisions > 0) && (dsm.Id & LockstepClock.SpawnerScopedGuidMask) != LockstepClock.SpawnerScopedGuidPrefix)
                                continue;
                            if (clientMap.ContainsKey(dsm.Id)) continue;
                            if (favorLocallyDeadZombieIds != null && favorLocallyDeadZombieIds.Contains(dsm.Id)) continue;
                            if (!hostSampleMap.TryGetValue(dsm.Id, out var hs)) continue;
                            pendingSpawns.Add(new DynamicSpawnSample
                            {
                                Id = dsm.Id,
                                TemplateId = dsm.TemplateId,
                                X = hs.X,
                                Y = hs.Y,
                                Life = hs.Life,
                                TeamRaw = dsm.TeamRaw,
                                TargetEntityId = dsm.TargetEntityId,
                                OwnerPlayerId = dsm.OwnerPlayerId
                            });
                        }
                        if (pendingSpawns.Count > 0)
                        {
                            pendingSpawns.Sort((a, b) =>
                            {
                                bool aPlayer = a.TeamRaw == 0;
                                bool bPlayer = b.TeamRaw == 0;
                                if (aPlayer != bPlayer) return aPlayer ? -1 : 1;
                                return a.Id.CompareTo(b.Id);
                            });
                            if (pendingSpawns.Count > MaxDynamicSpawnsPerEpoch)
                                pendingSpawns.RemoveRange(MaxDynamicSpawnsPerEpoch, pendingSpawns.Count - MaxDynamicSpawnsPerEpoch);
                            dynamicSpawns = pendingSpawns;
                        }
                    }

                    float rmsDelta = drifted001 > 0 ? (float)Math.Sqrt(sumSq / drifted001) : 0f;
                    float nearPlayerRms = nearPlayerDrifted001 > 0 ? (float)Math.Sqrt(nearPlayerSumSq / nearPlayerDrifted001) : 0f;
                    bool exceededThreshold = maxDelta >= MaxAsyncTeleportCells;
                    bool emergencyPosOverride = nearPlayerMaxDelta >= 3.5f || nearPlayerRms >= 1.2f || rmsDelta >= 1.2f;
                    bool effectiveApplyPos = apply && (flagApplyPos || emergencyPosOverride);
                    // Only suppress zombie favor-kills on confirmed ID-collision / cross-type shift;
                    // never suppress them merely because an unrelated wilderness zombie exceeded 8.0 cells.
                    if (idCollisionTrip || !effectiveApplyLife)
                        favorKillZombiesForHost = null;
                    if (idCollisionTrip)
                    {
                        ModLogger.Warn($"[AsyncPosAlign] Tick={simTick} ID-collision guard tripped (typeCol={idTypeCollisions}, shifted={suspectedIdShiftCount}): suppressed struct/spawn/kill patches.");
                    }

                    if (gen != _asyncGeneration) return;

                    _incomingPosAlignQueue.Enqueue(new PendingPosAlignApply
                    {
                        Generation = gen,
                        Tick = simTick,
                        ApplyCorrection = effectiveApplyLife,
                        ApplyPosCorrection = effectiveApplyPos,
                        ComparedCount = comparedCount,
                        Drifted001 = drifted001,
                        Drifted01 = drifted01,
                        Drifted1 = drifted1,
                        Drifted5 = drifted5,
                        MaxDelta = maxDelta,
                        RmsDelta = rmsDelta,
                        MaxDeltaEntityId = maxDeltaId,
                        HostMaxId = hostMaxId,
                        ExceededThreshold = exceededThreshold,
                        IdCounterDrifted = flagIdCounterDrifted,
                        HasTargetFixesPayload = apply && flagHasTargetMeta,
                        Deltas = effectiveApplyPos ? deltas : null,
                        LifeFixes = lifeFixes,
                        LifeDiffCount = lifeDiffCount,
                        MissingOnHost = missingOnHost,
                        MissingOnClient = missingOnClient,
                        MissingNonZombieOnClient = missingNonZombieOnClient,
                        NearPlayerCompared = nearPlayerCompared,
                        NearPlayerDrifted5 = nearPlayerDrifted5,
                        NearPlayerDrifted2 = nearPlayerDrifted2,
                        NearPlayerRms = nearPlayerRms,
                        ApplyEconCorrection = applyEconCorrection,
                        DeltaGold = deltaGold,
                        DeltaWood = deltaWood,
                        DeltaStone = deltaStone,
                        DeltaIron = deltaIron,
                        DeltaOil = deltaOil,
                        DeltaFoodRes = deltaFoodRes,
                        DeltaWorkRes = deltaWorkRes,
                        DeltaEngRes = deltaEngRes,
                        DeltaWoodProdRes = deltaWoodProdRes,
                        DeltaStoneProdRes = deltaStoneProdRes,
                        DeltaIronProdRes = deltaIronProdRes,
                        DeltaOilProdRes = deltaOilProdRes,
                        MultiFactionEconDeltas = mfDeltas,
                        TechFixes = techFixes,
                        ApplyCoopTechAlign = applyCoopTechAlign,
                        HostCoopTechPackedState = hostEcon.CoopTechPackedState,
                        ProdQueueFixes = prodQueueFixes,
                        StructBuilds = structBuilds,
                        StructDestroys = structDestroys,
                        StructInfectionFixes = structInfectionFixes,
                        TargetFixes = (apply && flagHasTargetMeta) ? hostTargetMetas : null,
                        DriftedPosIds15 = driftedPosIds15,
                        DynamicSpawns = dynamicSpawns,
                        FavorKillZombiesForHost = favorKillZombiesForHost,
                        IdTypeCollisions = idTypeCollisions,
                        SuspectedIdShiftCount = suspectedIdShiftCount,
                        CollidedIds = collidedIds,
                        BaselineAckSeq = decodedChunkSeq,
                        SkipApplyBaselineOnly = false
                    });
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[AsyncPosAlign] Async decompress/scan failed: {ex.Message}");
                }
            });
        }

        private static void DumpHostEntitiesOnDesync(int tick)
        {
            if (_firstChecksumPosDumped) return;
            _firstChecksumPosDumped = true;
            DumpPeerEntities(tick, "coop_desync_pos_host.txt");
        }

        private static void DumpPeerEntities(int tick, string fileName)
        {
            try
            {
                var game = DXGame.Current;
                if (game?.Entities == null) return;
                string savesDir = GameBridge.GetSavesDirectory();
                if (string.IsNullOrEmpty(savesDir)) return;
                string path = Path.Combine(savesDir, fileName);
                var sb = new System.Text.StringBuilder(1 << 18);
                sb.Append("# tick=").Append(tick).Append('\n');
                int count = 0;
                foreach (var e in game.Entities)
                {
                    if (e == null || e.Disposed) continue;
                    if ((e.ID & 0x8000000000000000UL) != 0) continue;
                    if (e.GetType() == typeof(DXEntity) || string.Equals(e.GetType().Name, "Raven", StringComparison.Ordinal) || GameBridge.IsColonistType(e.GetType())) continue;
                    var b = e.Body;
                    float bx = b != null ? b.PositionComputed.X : float.NaN;
                    float by = b != null ? b.PositionComputed.Y : float.NaN;
                    sb.Append(e.ID).Append('|')
                      .Append(e.Position.X.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)).Append('|')
                      .Append(e.Position.Y.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)).Append('|')
                      .Append(bx.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)).Append('|')
                      .Append(by.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)).Append('|')
                      .Append(e.GetType().Name).Append('\n');
                    count++;
                }
                File.WriteAllText(path, sb.ToString());
                ModLogger.Info($"[StateChecksum] Dumped {count} entity positions (tick {tick}) -> {path}");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[StateChecksum] DumpPeerEntities failed: {ex.Message}");
            }
        }

        private static void PumpClientSnapshotMissingCheck()
        {
            if (Transport == null || Transport.IsHost || !IsSessionActive) return;
            double now = DXHelper_Environment.Ticks;
            if (_clientWaitingSessionStartAfterAck && !IsInSyncedLevel)
            {
                if (_lastSnapshotAckSentTicks < 0.0 || now < _lastSnapshotAckSentTicks || (now - _lastSnapshotAckSentTicks) >= 2000.0)
                {
                    _lastSnapshotAckSentTicks = now;
                    int clientTick = DXGame.Current?.IAIterationInt ?? 0;
                    ModLogger.Info($"[CoopSessionManager] Re-sending SnapshotLoadedAck(tick={clientTick}) while waiting for SessionStart...");
                    Transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.SnapshotLoadedAck, w => w.Write(clientTick));
                }
                return;
            }
            if (_awaitingSnapshotLoad || _pendingClientSnapshotLoadPath != null) return;

            // Case 1: SnapshotChunks arrived (or Host announced HostLoadingLevel) without SnapshotBegin.
            if (_expectedChunks <= 0)
            {
                if (_incomingChunks.Count > 0)
                {
                    double unheadedElapsed = _firstUnheadedChunkRxTicks > 0.0 ? now - _firstUnheadedChunkRxTicks : 0.0;
                    double idleElapsed = _lastSnapshotRxTicks > 0.0 ? now - _lastSnapshotRxTicks : 0.0;
                    if (unheadedElapsed < 2000.0 && idleElapsed < 2000.0) return;
                    if (_lastSnapshotChunkRequestTicks > 0.0 && now - _lastSnapshotChunkRequestTicks < 2500.0) return;

                    _lastSnapshotChunkRequestTicks = now;
                    int maxIdx = -1;
                    foreach (var idx in _incomingChunks.Keys)
                    {
                        if (idx > maxIdx) maxIdx = idx;
                    }
                    var earlyMissing = new List<int>(64);
                    for (int i = 0; i < maxIdx && earlyMissing.Count < 64; i++)
                    {
                        if (!_incomingChunks.ContainsKey(i))
                            earlyMissing.Add(i);
                    }
                    ModLogger.Warn($"[CoopSessionManager] SnapshotBegin missing while {_incomingChunks.Count} chunk(s) buffered (maxIdx={maxIdx}); requesting SnapshotBegin + {earlyMissing.Count} gap chunk(s) from Host...");
                    Transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.SnapshotChunkRequest, w =>
                    {
                        w.Write(true);
                        w.Write((ushort)earlyMissing.Count);
                        for (int i = 0; i < earlyMissing.Count; i++)
                            w.Write(earlyMissing[i]);
                    });
                    return;
                }

                if (RoomPhase == LobbyRoomPhase.HostLoadingLevel
                    && _clientHostLoadingPhaseSinceTicks > 0.0
                    && now - _clientHostLoadingPhaseSinceTicks >= 12000.0
                    && (_lastSnapshotChunkRequestTicks <= 0.0 || now - _lastSnapshotChunkRequestTicks >= 5000.0))
                {
                    _lastSnapshotChunkRequestTicks = now;
                    ModLogger.Warn("[CoopSessionManager] No SnapshotBegin received 12s+ into HostLoadingLevel; probing Host for SnapshotBegin...");
                    Transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.SnapshotChunkRequest, w =>
                    {
                        w.Write(true);
                        w.Write((ushort)0);
                    });
                }
                return;
            }

            // Case 2: SnapshotBegin received; check for stalled missing SnapshotChunks.
            if (_incomingChunks.Count >= _expectedChunks) return;
            if (_lastSnapshotRxTicks <= 0.0 || now - _lastSnapshotRxTicks < 3000.0) return;
            if (_lastSnapshotChunkRequestTicks > 0.0 && now - _lastSnapshotChunkRequestTicks < 3000.0) return;

            _lastSnapshotChunkRequestTicks = now;
            var missing = new List<int>(64);
            for (int i = 0; i < _expectedChunks && missing.Count < 64; i++)
            {
                if (!_incomingChunks.ContainsKey(i))
                    missing.Add(i);
            }
            if (missing.Count == 0) return;

            ModLogger.Warn($"[CoopSessionManager] Snapshot stalled ({_incomingChunks.Count}/{_expectedChunks}); requesting {missing.Count} missing chunk(s) from Host...");
            Transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.SnapshotChunkRequest, w =>
            {
                w.Write(false);
                w.Write((ushort)missing.Count);
                for (int i = 0; i < missing.Count; i++)
                    w.Write(missing[i]);
            });
        }

        private static void TryAssembleSnapshot()
        {
            if (_expectedChunks <= 0 || _incomingChunks.Count < _expectedChunks) return;

            for (int i = 0; i < _expectedChunks; i++)
                if (!_incomingChunks.ContainsKey(i)) return;

            int total = 0;
            for (int i = 0; i < _expectedChunks; i++) total += _incomingChunks[i].Length;
            byte[] savBytes = new byte[total];
            int offset = 0;
            for (int i = 0; i < _expectedChunks; i++)
            {
                byte[] part = _incomingChunks[i];
                Buffer.BlockCopy(part, 0, savBytes, offset, part.Length);
                offset += part.Length;
            }
            _lastAssembledSaveBytes = _expectedSaveBytes > 0 ? _expectedSaveBytes : total;
            _lastAssembledChunks = _expectedChunks;
            _lastAssembledCheckContent = _incomingCheckContent ?? string.Empty;
            _lastAssembledSeed = _incomingRandomSeed;
            _lastAssembledIdCounter = _incomingEntityIdCounter;
            _lastAssembledAtTicks = DXHelper_Environment.Ticks;
            _incomingChunks.Clear();
            _expectedChunks = 0;
            _expectedSaveBytes = 0;
            _clientReceivedSnapshotBytes = 0;
            _clientRxLastSampleBytes = 0;
            _clientRxLastSampleTicks = -1.0;
            _clientSmoothedRxBps = 0.0;
            _lastSnapshotRxTicks = -1.0;
            _lastSnapshotChunkRequestTicks = -1.0;
            _firstUnheadedChunkRxTicks = -1.0;
            _clientHostLoadingPhaseSinceTicks = -1.0;

            ApplyReceivedSnapshotOnClient(savBytes, _incomingCheckContent, _incomingRandomSeed, _incomingEntityIdCounter);
        }

        private static void ApplyReceivedSnapshotOnClient(byte[] savBytes, string chkContent, int randomSeed,
            long hostEntityIdCounter)
        {
            try
            {
                string savesDir = GameBridge.GetSavesDirectory();
                // Reuse the Host's exact file stem: the engine's .zxcheck sidecar appears to be bound
                // to the save name (renaming it made ReadSaveFile fail with "error while loading").
                string clientSaveName = "coop_host_snapshot";
                string savPath = Path.Combine(savesDir, clientSaveName + ".zxsav");
                string chkPath = Path.Combine(savesDir, clientSaveName + ".zxcheck");

                WriteSnapshotFileSharedSafe(savPath, savBytes);
                // ZXGame validates saves via Path.ChangeExtension(path, ".zxcheck") and the sidecar
                // is bound to the save name, hence we reuse the Host's file stem above.
                WriteSnapshotTextSharedSafe(chkPath, chkContent);

                ModLogger.Info($"[CoopSessionManager] Saved received snapshot to {savPath} ({savBytes.Length:N0} bytes, check={chkContent.Length} chars). Deferring load to next frame...");

                // Defer: this runs inside network packet delivery. Loading here re-enters the engine
                // and previously blew the main-thread stack under Chaos.
                _incomingRandomSeed = randomSeed;
                _incomingEntityIdCounter = hostEntityIdCounter;
                _pendingClientSnapshotLoadPath = savPath;
            }
            catch (Exception ex)
            {
                ModLogger.Error("[CoopSessionManager] Failed to apply received snapshot on Client", ex);
            }
        }

        private static bool SnapshotFileMatches(string path, byte[] expected)
        {
            if (!File.Exists(path)) return false;
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Length != expected.Length) return false;
                    byte[] buffer = new byte[81920];
                    int offset = 0;
                    while (offset < expected.Length)
                    {
                        int toRead = Math.Min(buffer.Length, expected.Length - offset);
                        int read = fs.Read(buffer, 0, toRead);
                        if (read <= 0) return false;
                        for (int i = 0; i < read; i++)
                        {
                            if (buffer[i] != expected[offset + i])
                                return false;
                        }
                        offset += read;
                    }
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        private static void WriteSnapshotFileSharedSafe(string path, byte[] data)
        {
            const int maxAttempts = 120;
            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                if (SnapshotFileMatches(path, data))
                    return;

                try
                {
                    using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
                    {
                        fs.Write(data, 0, data.Length);
                        fs.Flush();
                    }
                    return;
                }
                catch (IOException) when (attempt < maxAttempts - 1)
                {
                    Thread.Sleep(25);
                }
            }
        }

        private static void WriteSnapshotTextSharedSafe(string path, string content)
        {
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(content ?? string.Empty);
            WriteSnapshotFileSharedSafe(path, bytes);
        }

        /// <summary>Client-side snapshot load, executed from OnFrameTick before packet polling.</summary>
        private static void BeginClientSnapshotLoad(string savPath)
        {
            try
            {
                UI.CoopLobbyWindow.ClearStaleWindowOnLevelEnter();
                CaptureLocalControlGroupsForMidGameReload();
                if (_pendingResyncSelectionGroups == null)
                {
                    // Initial join or reconnect from main menu: clear all 9 control-group slots
                    // so Host control groups baked into coop_host_snapshot.zxsav are never inherited.
                    _pendingResyncSelectionGroups = new ulong[9][];
                }
                _deferredSessionStartPending = false;
                IsInSyncedLevel = false;
                LockstepClock.SetSessionPause(true);
                if (DXGame.Current != null)
                {
                    Determinism.DeterministicSandboxPatches.FlushPendingAsyncTick(DXGame.Current);
                    Determinism.DeterministicSandboxPatches.ResetAsyncTickState();
                    DXGame.Current.InputEnabled = false;
                }
                ResetSyncTrackingState();

                if (!GameBridge.IsSaveLoadable(savPath))
                {
                    ModLogger.Error($"[CoopSessionManager] ZXGame rejected the received snapshot as unloadable: {savPath}");
                    GameBridge.ShowTopBanner("Received snapshot failed the save-file validity check", Color.OrangeRed, 4000);
                    return;
                }

                // Enable the deterministic sandbox and defer ID calibration to the loader completion
                // postfix — the level is not restored when LoadSaveFileAndEnter returns.
                RequestSnapshotCalibration(_incomingRandomSeed, _incomingEntityIdCounter);
                GameBridge.PrepareForProgrammaticLoad();

                ModLogger.Info($"[CoopSessionManager] Client calling LoadSaveFileAndEnter('{savPath}')...");
                GameBridge.LoadSaveFileAndEnter(savPath);
                ModLogger.Info("[CoopSessionManager] Client LoadSaveFileAndEnter returned; driving loader fades.");

                _kickingLoadFade = true;
                _loadFadeKickFrames = 0;
                _loadFadeKickStartTicks = -1.0;
            }
            catch (Exception ex)
            {
                ModLogger.Error("[CoopSessionManager] Client snapshot load threw", ex);
            }
        }

        /// <summary>
        /// Advances the engine's black loading-fade animation while the Client waits to enter the
        /// level. LoadGameAndEnter gates the real load behind a DXAnimation chain that never runs if
        /// the background window's scene does not advance it.
        /// </summary>
        public static void NotifyExternalLoadStarted()
        {
            _kickingLoadFade = true;
            _loadFadeKickFrames = 0;
            _loadFadeKickStartTicks = -1.0;
        }

        private static void TickLoadingFade()
        {
            if (!_kickingLoadFade) return;

            if (!_awaitingSnapshotLoad && !_hostWaitingOwnReload && !LockstepClock.LoadingLevel
                && !GameBridge.IsGameLoading() && !GameBridge.IsLoadingFadeInScene())
            {
                _kickingLoadFade = false;
                return;
            }

            double now = DXHelper_Environment.Ticks;
            if (_loadFadeKickStartTicks < 0.0) _loadFadeKickStartTicks = now;
            else if (now - _loadFadeKickStartTicks >= LoadFadeTimeoutMs)
            {
                _kickingLoadFade = false;
                ModLogger.Error("[CoopSessionManager] Client snapshot load did not complete within 30s of driving the loader fades.");
                return;
            }

            GameBridge.KickLoadingFade(700.0);

            ++_loadFadeKickFrames;
            if (ModLogger.IsVerbose ? (_loadFadeKickFrames % 60) == 0 : (_loadFadeKickFrames >= 300 && (_loadFadeKickFrames % 300) == 0))
                ModLogger.Info($"[LoadFade] frames={_loadFadeKickFrames} awaited={_awaitingSnapshotLoad} loading={LockstepClock.LoadingLevel} zxLoading={GameBridge.IsGameLoading()} tick={DXGame.Current?.IAIterationInt ?? -1}");
        }
    }

    /// <summary>
    /// Hooks ZXGame.OnStartFrame and ZXSystemGameLevel.#=zmTU4kueQctVr (InitLevel)
    /// to drive CoopSessionManager every frame and auto-sync when Host enters a level.
    /// </summary>
    [HarmonyPatch]
    public static class SessionLifecyclePatches
    {
        [HarmonyPatch(typeof(DXGame), "StartFrame")]
        [HarmonyPostfix]
        public static void DXGame_StartFrame_Postfix()
        {
            CoopSessionManager.OnFrameTick();
        }

        [HarmonyPatch]
        public static class Patch_LevelSys_InitLevel
        {
            public static System.Reflection.MethodBase TargetMethod()
            {
                return AccessTools.Method(GameBridge.TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_InitLevel);
            }

            [HarmonyPrefix]
            public static void Prefix()
            {
                if (CoopSessionManager.IsSessionActive)
                {
                    bool isSnapshotLoad = (!CoopSessionManager.Transport.IsHost && CoopSessionManager.IsClientAwaitingSnapshotLoad)
                        || CoopSessionManager.IsHostSnapshotReloadPending
                        || Determinism.LockstepClock.PendingSnapshotEntityIdCounter != 0;
                    if (isSnapshotLoad)
                        Determinism.LockstepClock.LoadingLevel = true;
                    else
                        CoopSessionManager.ClearInSyncedLevelForNewLoad();
                }
                if (Determinism.LockstepClock.IsDeterministicModeActive)
                    Determinism.LockstepClock.ResetSyncedRandomStreamsForInitLevel();
            }

            [HarmonyPostfix]
            public static void Postfix()
            {
                if (!CoopSessionManager.IsSessionActive) return;

                if (CoopSessionManager.Transport.IsHost)
                {
                    // Snapshot export is triggered from CoopSessionManager.OnLevelLoadComplete, not
                    // here: InitLevel fires while the save is still deserializing.
                    ModLogger.Info("[SessionLifecyclePatches] Host level initialized; snapshot will be sent after load completes.");
                }
                else
                {
                    // Do NOT calibrate here: InitLevel runs on the loader's background thread and
                    // the level is not fully restored yet (see LevelLoadCompletePatch).
                    ModLogger.Info("[SessionLifecyclePatches] Client InitLevel fired; waiting for loader completion.");
                }
            }
        }
    }
}
