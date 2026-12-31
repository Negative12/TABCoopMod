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
using TABCoopMod.Localization;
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
        InGame = 4,
        InCampaignHub = 5
    }

    public enum HostLaunchKind : byte
    {
        None = 0,
        NewSurvival = 1,
        LoadSave = 2,
        CustomMap = 3,
        NewCampaign = 4
    }

    public enum LobbyHostNoticeType : byte
    {
        PhaseChanged = 1,
        ReturnToLobby = 2,
        HostEnteringCampaignHub = 3,
        HostExitingCampaignToLobby = 4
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
             || CustomLevelAssetSync.IsHostPreflightBlocking
             || GameBridge.CurrentLevelState != null);
        public static bool IsGameplayInputLocked => IsInSyncBarrier;
        public static int CurrentSessionSeed { get; private set; } = SyncSeed;
        public static LobbyRoomPhase RoomPhase { get; private set; } = LobbyRoomPhase.Idle;
        public static CoopBalancePreset BalancePreset { get; private set; } = CoopBalancePreset.Balanced;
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
        public const int MaxBossFastSyncEntries = 255;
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
        public const float IdleSelfOwnedOverrideThreshold = ReverseAlignMinThreshold; // Gently converge idle self-owned units
        public const int MaxReverseAlignUnitsPerReport = 64;
        private const int MaxFavorKillsPerEpoch = 1024;
        private const int MaxFavorKeepFarPerEpoch = 768;
        public const float ZombiePathClearSnapCells = 1.20f;
        public const float EngagedFavorMinOutwardCells = 1.25f;
        public const float ContactWallFavorMinOutwardCells = 0.50f;
        public const float ContactWallRadiusSq = 3.5f * 3.5f;
        private const int CrossWallBlockedFavorKillStreak = 2;
        public const float CrossWallBlockedFavorKillMinCells = 2.5f;

        /// <summary>
        /// Decides whether Client should defer an in-defense-zone zombie nudge to Host favorKeepFar
        /// rather than nudging Client's copy toward Host. Paired symmetrically with
        /// <see cref="ComputeHostFavorMinOutwardDist"/> so there is zero deadlock band where Client
        /// refuses to move inward while Host refuses to pull outward.
        /// </summary>
        internal static bool ShouldClientDeferDefenseNudgeToFavorFar(
            bool hasCurDist,
            float dist,
            float distSqC,
            float distSqH)
        {
            if (!hasCurDist)
                return true;
            if (distSqC <= distSqH)
                return false;
            float radAdv = (float)(Math.Sqrt(distSqC) - Math.Sqrt(distSqH));
            if (distSqH < ContactWallRadiusSq)
                return radAdv >= PlayerDefenseCoarseGrid.MinFarAdvantageCells;
            return dist >= EngagedFavorMinOutwardCells && radAdv >= 0.75f;
        }

        internal static float ComputeHostFavorMinOutwardDist(
            bool isBoss,
            bool isEngagedOrDamaged,
            float hostCurDistSq)
        {
            if (isBoss || !isEngagedOrDamaged)
                return MinAsyncPosSnapCells;
            if (hostCurDistSq < ContactWallRadiusSq)
                return ContactWallFavorMinOutwardCells;
            return EngagedFavorMinOutwardCells;
        }
        private const int MaxIsolatedTypeCollisions = 8;

        // Multi-Faction & Archon controller-authoritative unit sync & unverified direct client zombie kills
        public static bool EnableMultiFactionOwnerUnitAlign = true;
        public static bool EnableArchonStickyOwnerSync = true;
        public static bool EnableClientDirectZombieKill = true;
        public const int FactionUnitPosSyncIntervalTicks = 15; // 0.5s at 30Hz
        public const int FactionPosHistoryDepth = 16;          // 240 ticks (8s) same-tick history
        public const float FactionUnitAlignDeadzoneCells = 0.35f;
        public const float FactionUnitHardPathResetCells = 1.00f;

        /// <summary>
        /// Computes deterministic alignment parameters for controller-authoritative MF snaps.
        /// Always resets the local CMovable path list when snapping so units never steer back onto
        /// an outdated branch, and avoids half-nudges when stationary since pkt.Tick.
        /// </summary>
        internal static void ComputeFactionUnitSnapParams(
            float dist,
            float moveSinceTickSq,
            out float damping,
            out bool resetPath,
            out bool zeroVelocity)
        {
            resetPath = dist >= FactionUnitAlignDeadzoneCells;
            zeroVelocity = dist >= FactionUnitHardPathResetCells;
            if (dist >= FactionUnitHardPathResetCells)
                damping = 1.0f;
            else if (moveSinceTickSq <= 0.04f)
                damping = 1.0f;
            else
                damping = 0.85f;
        }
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
        public static SubModSyncRiskTier HighestLocalExternalModRiskTier { get; private set; }
        public static string LocalExternalModsSummary { get; private set; } = string.Empty;
        public static string LocalExternalModsConfirmedSummary { get; private set; } = string.Empty;
        public static string LocalExternalModsWarningDetail { get; private set; } = string.Empty;
        public static string LocalClientSafeModsSummary { get; private set; } = string.Empty;
        private static readonly Dictionary<byte, RuntimeEnvFingerprint> _peerEnvProfiles =
            new Dictionary<byte, RuntimeEnvFingerprint>();
        private static string _localSyncModsSignature = string.Empty;
        private static string _confirmedSyncModsSignature = string.Empty;
        public static bool HasUnconfirmedSyncAffectingMods =>
            HasLocalExternalModsConflict
            && !string.IsNullOrEmpty(_localSyncModsSignature)
            && !string.Equals(_confirmedSyncModsSignature, _localSyncModsSignature, StringComparison.Ordinal);
        public static bool HasConfirmedSyncAffectingMods =>
            HasLocalExternalModsConflict
            && !string.IsNullOrEmpty(_localSyncModsSignature)
            && string.Equals(_confirmedSyncModsSignature, _localSyncModsSignature, StringComparison.Ordinal);
        public static bool HasHighRiskLocalExternalMods =>
            HasLocalExternalModsConflict && HighestLocalExternalModRiskTier == SubModSyncRiskTier.TierC_HighRiskDll;
        private static readonly HashSet<string> _versionMismatchAlertedKeys = new HashSet<string>();
        private static string _pendingVersionMismatchAlert;
        private static bool _externalModsBannerLogged;
        private static double _lastExternalModsAuditTicks = -100000.0;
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
        private const int SevereNearPosL3Streak = 4;         // >=100 near-player entities >2.0 cells x4 -> L3 hard reload (normal play)
        private const int HeavySwarmSevereNearPosL3Streak = 6; // ~12s sustained during heavy active swarm
        // Pure-lockstep fallback policy when async alignment is disabled (DeterministicPhysicsWorld active
        // without async_align_force). With zero async HP/pos/econ patches in flight, persistent combat,
        // economy, or ID-counter mismatches cannot self-heal and must escalate to an L3 reload cleanly.
        private const int PureLockstepCombatReloadStreak = 3;    // ~6s unbroken combat/HP/entity/aggro divergence
        private const int PureLockstepEconReloadStreak = 2;      // ~4s unbroken resource/reservation/production divergence
        private const int PureLockstepIdDriftReloadStreak = 3;   // ~6s unbroken SyncedIdCounter drift
        private const int PureLockstepCoarsePosReloadStreak = 4; // ~8s unbroken coarse-grid cell divergence
        private const int HeavySwarmAwakeDynamicThreshold = 12000;
        private const int HeavySwarmAggroThreshold = 2500;
        private const double HardResyncSafetyFloorMs = 20000.0;
        private const double HeavySwarmSevereNearPosL3CooldownMs = 120000.0;
        private const double StructuralResyncCooldownMs = 120000.0;
        private const double LongPeriodRealignMs = 300000.0; // 5 min continuous non-zombie substantive divergence
        private const double ManualResyncAdvisoryIntervalMs = 45000.0;
        private static double _lastManualResyncAdvisoryTicks = -100000.0;

        internal static bool EvaluateWideNearPosDrift(
            int nearPlayerCompared,
            int nearPlayerDrifted5,
            int nearPlayerDrifted2,
            float nearPlayerRms,
            int lifeDiffCount,
            int missingNonZombieOnClient)
        {
            int minNearD2 = Math.Max(60, nearPlayerCompared / 40);
            if (nearPlayerDrifted2 >= minNearD2)
                return true;
            if (missingNonZombieOnClient >= 3 && nearPlayerDrifted2 >= 25)
                return true;

            // Absorb pure 0.5..2.0 cell micro-drift (zero combat/HP impact) asynchronously instead of
            // triggering an L2 full-level reload.
            int minWideNearDrifted5 = Math.Max(128, nearPlayerCompared / 5);
            if (nearPlayerDrifted5 >= minWideNearDrifted5 && (nearPlayerRms >= 1.15f || lifeDiffCount >= 16))
                return true;

            return nearPlayerRms >= 2.2f && nearPlayerDrifted5 >= 32;
        }

        internal static int ComputeSevereNearPosL3Threshold(int nearPlayerCompared, int missingNonZombieOnClient, bool isHeavySwarm)
        {
            if (!isHeavySwarm)
                return 100;
            if (missingNonZombieOnClient >= 6)
                return 150;
            return Math.Max(300, nearPlayerCompared / 15);
        }

        internal static int ComputeSevereNearPosL3RequiredStreak(bool isHeavySwarm)
        {
            return isHeavySwarm ? HeavySwarmSevereNearPosL3Streak : SevereNearPosL3Streak;
        }

        internal static double ComputeL3ResyncCooldownMs(bool isPurePosOnlyL3, bool isHeavySwarm)
        {
            return (isPurePosOnlyL3 && isHeavySwarm)
                ? HeavySwarmSevereNearPosL3CooldownMs
                : HardResyncSafetyFloorMs;
        }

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
            GameBridge.ShowTopBanner(Loc.T("sync.drift_advisory"), Color.Gold, 4000);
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
            public int ConsecutivePureLockstepCombatMismatch;
            public int ConsecutivePureLockstepCoarsePosMismatch;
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
                ConsecutivePureLockstepCombatMismatch = 0;
                ConsecutivePureLockstepCoarsePosMismatch = 0;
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
                ConsecutivePureLockstepCombatMismatch = 0;
                ConsecutivePureLockstepCoarsePosMismatch = 0;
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
        private static readonly Dictionary<ulong, int> _crossWallBlockedStreak = new Dictionary<ulong, int>();
        private static bool _desyncDumped;

        internal static bool IsElapsedWithinCooldown(int prevTick, int curTick, int cooldownTicks)
        {
            int elapsed = curTick - prevTick;
            return elapsed >= 0 && elapsed < cooldownTicks;
        }

        private static bool IsEntityWithinPosRealignCooldown(ulong entityId, int curTick, int cooldownTicks)
        {
            return _lastEntityPosCorrectedTick.TryGetValue(entityId, out int prevTick)
                && IsElapsedWithinCooldown(prevTick, curTick, cooldownTicks);
        }

        private static string EffectiveResyncMode =>
            string.IsNullOrEmpty(TestHarnessConfig.ResyncMode) ? "async_align" : TestHarnessConfig.ResyncMode.ToLowerInvariant();
        internal static bool IsStrictMode => EffectiveResyncMode == "strict";
        /// <summary>
        /// Enables legacy render-frame soft-alignment / fast-sync systems (AsyncPosAlign, HostBossFastSync,
        /// FactionUnitPosSync, ClientZombieKill, WorldSpawnScheduler, MidpointCanceller, PreLogicCushion).
        /// Automatically disabled while DeterministicPhysicsWorld is active (unless explicitly forced via
        /// TABCOOP_RESYNC_MODE=async_align_force) so asynchronous render-frame velocity/path wipes cannot
        /// inject secondary divergence into the bit-exact fixed-point simulation.
        /// </summary>
        internal static bool EnableAsyncPosAlign =>
            string.Equals(EffectiveResyncMode, "async_align_force", StringComparison.Ordinal)
            || (string.Equals(EffectiveResyncMode, "async_align", StringComparison.Ordinal)
                && !Determinism.DeterministicPhysics.DeterministicPhysicsWorld.IsActive);

        /// <summary>
        /// Evaluates whether persistent divergence under pure-lockstep mode (async alignment disabled,
        /// non-strict) has become unhealable and must escalate directly to an L3 snapshot reload.
        /// </summary>
        internal static bool EvaluatePureLockstepL3Reload(
            bool pureLockstepNoAsync,
            int consecutiveCombatMismatch,
            int consecutiveAsyncEconMismatch,
            int consecutiveIdCounterDrift,
            out string reason,
            int consecutiveCoarsePosMismatch = 0)
        {
            if (!pureLockstepNoAsync)
            {
                reason = null;
                return false;
            }
            if (consecutiveAsyncEconMismatch >= PureLockstepEconReloadStreak)
            {
                reason = $"L3:lockstepEcon x{consecutiveAsyncEconMismatch}";
                return true;
            }
            if (consecutiveIdCounterDrift >= PureLockstepIdDriftReloadStreak)
            {
                reason = $"L3:lockstepIdDrift x{consecutiveIdCounterDrift}";
                return true;
            }
            if (consecutiveCombatMismatch >= PureLockstepCombatReloadStreak)
            {
                reason = $"L3:lockstepCombat x{consecutiveCombatMismatch}";
                return true;
            }
            if (consecutiveCoarsePosMismatch >= PureLockstepCoarsePosReloadStreak)
            {
                reason = $"L3:lockstepCoarsePos x{consecutiveCoarsePosMismatch}";
                return true;
            }
            reason = null;
            return false;
        }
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
        private static CoopGameMode _lastSentSessionStartGameMode;
        private static MultiFactionSpawnMode _lastSentSessionStartSpawnMode;
        private static MultiFactionDefeatRule _lastSentSessionStartDefeatRule;
        private static bool _lastSentSessionStartIsModCreated;
        private static byte _lastSentSessionStartSlotMask;
        private static ulong _lastSentSessionStartConfigDigest;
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
        private static CoopBalancePreset _deferredSessionStartBalancePreset;
        private static byte _deferredSessionStartSwarmOptFlags;
        private static ushort _deferredSessionStartWaveCapDiv10;
        private static ushort _deferredSessionStartFarKinMinDiv10;
        private static CoopGameMode _deferredSessionStartGameMode;
        private static MultiFactionSpawnMode _deferredSessionStartSpawnMode;
        private static MultiFactionDefeatRule _deferredSessionStartDefeatRule;
        private static bool _deferredSessionStartIsModCreated;
        private static byte _deferredSessionStartSlotMask;
        private static ulong _deferredSessionStartConfigDigest;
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
            || _clientSnapshotWriteInFlight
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
            || _clientSnapshotWriteInFlight
            || _hostSnapshotReloadPending
            || _hostWaitingOwnReload
            || _awaitingSnapshotLoad
            || _lateJoinInProgress;

        // Deferred work: never export/load from inside a deep engine callback (LevelLoadComplete
        // postfix / network PollEvents). Doing the ZIP save from that stack exhausted the 1 MB main
        // thread stack (0xc00000fd) and re-entered the session callbacks.
        private static bool _pendingHostSnapshotExport;
        private static string _pendingClientSnapshotLoadPath;
        private static string _activeHostTempSnapshotPath;
        private static string _activeClientTempSnapshotPath;
        private static byte[] _pendingBroadcastSavBytes;
        private static string _pendingBroadcastChkText;
        private static int _pendingBroadcastSeed;
        private static long _pendingBroadcastIdCounter;
        private static string _pendingBroadcastStem = string.Empty;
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
        private static string _incomingSnapshotStem = string.Empty;
        private static int _incomingRandomSeed = 1337;
        private static long _incomingEntityIdCounter;
        private static double _lastSnapshotRxTicks = -1.0;
        private static double _lastSnapshotChunkRequestTicks = -1.0;
        private static double _firstUnheadedChunkRxTicks = -1.0;
        private static double _clientHostLoadingPhaseSinceTicks = -1.0;
        private static int _clientSnapshotStallStreak;
        private static int _clientLastStallChunkCount = -1;
        private static bool _clientSnapshotRecoveryActive;
        private static bool _clientSnapshotMadeRecoveryProgress;
        private static long _lastReturnedToLobbySwTs;
        private const double LobbyBandwidthProbeSettleMs = 4000.0;

        internal static bool IsLobbySettledForBandwidthProbe
        {
            get
            {
                if (IsInSyncedLevel || IsSnapshotReloadOrBarrierInProgress)
                    return false;
                long returnedTs = System.Threading.Interlocked.Read(ref _lastReturnedToLobbySwTs);
                if (returnedTs <= 0)
                    return true;
                double elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - returnedTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                return elapsedMs >= LobbyBandwidthProbeSettleMs * Testing.TestHarnessConfig.TimeoutScale;
            }
        }

        internal static void MarkReturningToLobbyForProbeSettle()
        {
            System.Threading.Interlocked.Exchange(ref _lastReturnedToLobbySwTs, System.Diagnostics.Stopwatch.GetTimestamp());
        }
        private static int _clientReceivedSnapshotBytes;
        private static int _clientRxLastSampleBytes;
        private static double _clientRxLastSampleTicks = -1.0;
        private static double _clientSmoothedRxBps;
        private static bool _clientWaitingSessionStartAfterAck;
        private static int _lastAssembledSaveBytes;
        private static int _lastAssembledChunks;
        private static string _lastAssembledCheckContent = string.Empty;
        private static string _lastAssembledSnapshotStem = string.Empty;
        private static int _lastAssembledSeed;
        private static long _lastAssembledIdCounter;
        private static double _lastAssembledAtTicks = -1.0;
        private static int _hostSnapshotTokenSeq;
        private static int _activeSnapshotToken;
        private static int _incomingSnapshotToken;
        private static int _lastAssembledSnapshotToken;
        private static int _clientWritingSnapshotToken;
        private static int _clientLoadingSnapshotToken;
        private static int _clientSnapshotWriteGen;
        private static volatile bool _clientSnapshotWriteInFlight;
        private static double _lastClientSnapshotStatusSentTicks = -100000.0;

        internal enum SnapshotClientStatus : byte
        {
            None = 0,
            Receiving = 1,
            TransferComplete = 2,
            LoadingLevel = 3,
            Failed = 4
        }

        private sealed class HostPeerSnapshotStatus
        {
            public int Token;
            public SnapshotClientStatus Status;
            public int ReceivedChunks;
            public int ExpectedChunks;
            public double StageStartTicks;
            public string ErrorDetail = string.Empty;
        }

        private struct ClientSnapshotWriteResult
        {
            public int Gen;
            public int Token;
            public string SavPath;
            public int Seed;
            public long IdCounter;
            public bool Success;
            public string Error;
        }

        private static readonly ConcurrentQueue<ClientSnapshotWriteResult> _clientSnapshotWriteResults =
            new ConcurrentQueue<ClientSnapshotWriteResult>();

        private static double SnapshotAckPostTransferTimeoutMs => 90000.0 * Testing.TestHarnessConfig.TimeoutScale;
        private static double SnapshotAckAbsoluteMaxTimeoutMs => 240000.0 * Testing.TestHarnessConfig.TimeoutScale;
        private static double _hostSnapshotBarrierAbsoluteStartTicks = -1.0;
        private static int _snapshotTxTotalBytes;
        private static readonly Dictionary<byte, long> _hostPeerLastPendingBytes = new Dictionary<byte, long>();
        private static readonly Dictionary<byte, long> _hostPeerMinPendingBytes = new Dictionary<byte, long>();
        private static readonly Dictionary<byte, double> _hostPeerTxRateBps = new Dictionary<byte, double>();
        private static readonly Dictionary<byte, double> _hostPeerLastRateSampleTicks = new Dictionary<byte, double>();
        private static readonly Dictionary<byte, HostPeerSnapshotStatus> _hostPeerSnapshotStatus = new Dictionary<byte, HostPeerSnapshotStatus>();
        private static readonly HashSet<byte> _hostPeerInitialTxDone = new HashSet<byte>();
        private static readonly HashSet<byte> _hostPeerRetransmitting = new HashSet<byte>();
        private static readonly Dictionary<ulong, double> _hostSnapshotChunkOrderedSentTicks = new Dictionary<ulong, double>();
        private static readonly Dictionary<byte, double> _hostSnapshotBeginOrderedSentTicks = new Dictionary<byte, double>();

        public static bool IsClientReceivingSnapshot =>
            IsSessionActive && Transport != null && !Transport.IsHost && (_expectedChunks > 0 || _incomingChunks.Count > 0);

        private static byte[] _activeSnapshotSavBytes;
        private static int _activeSnapshotTotalChunks;
        private static string _activeSnapshotCheckContent = string.Empty;
        private static string _activeSnapshotFileStem = string.Empty;
        private static int _activeSnapshotSeed;
        private static long _activeSnapshotIdCounter;

        private static void CleanupHostTempSnapshotPath()
        {
            string p = _activeHostTempSnapshotPath;
            _activeHostTempSnapshotPath = null;
            if (!string.IsNullOrEmpty(p))
                GameBridge.ReleaseAndDeleteTempSnapshot(p);
        }

        private static void CleanupClientTempSnapshotPath(string expectedPath = null)
        {
            string p;
            if (!string.IsNullOrEmpty(expectedPath)
                && !string.Equals(_activeClientTempSnapshotPath, expectedPath, StringComparison.OrdinalIgnoreCase))
            {
                p = expectedPath;
            }
            else
            {
                p = _activeClientTempSnapshotPath;
                _activeClientTempSnapshotPath = null;
            }
            if (!string.IsNullOrEmpty(p))
                GameBridge.ReleaseAndDeleteTempSnapshot(p);
        }

        private static void CleanupActiveLevelTempSnapshotPaths()
        {
            CleanupHostTempSnapshotPath();
            CleanupClientTempSnapshotPath();
            string pending = _pendingClientSnapshotLoadPath;
            _pendingClientSnapshotLoadPath = null;
            if (!string.IsNullOrEmpty(pending))
                GameBridge.ReleaseAndDeleteTempSnapshot(pending);
        }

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
            public byte CoopTechWonderFlags;
            public byte CoopTechMask1, CoopTechMask2, CoopTechMask3;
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
            public bool AttackCommandCenter;
            public bool IsVeteran;
            public int Experience;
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
            public int KillTick;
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

            public const uint ZombieSolidTerrainAndWallMask = 0x7901u; // Geography | OutsideMap | Wall | Door | Building | Lava
            public const uint ZombieSolidStructureMask = 0x3800u;      // Wall | Door | Building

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

            public static bool IsZombieSnapSegmentClear(
                float startX,
                float startY,
                float endX,
                float endY,
                int nCells,
                uint blockMask = ZombieSolidTerrainAndWallMask)
            {
                return IsZombieSnapSegmentClear(
                    startX, startY, endX, endY, nCells, blockMask,
                    (x, y, mask) => DXWorldGrid.ExistCell(x, y) && DXWorldGrid.IsCellAvailable(x, y, mask));
            }

            internal static bool IsZombieSnapSegmentClear(
                float startX,
                float startY,
                float endX,
                float endY,
                int nCells,
                uint blockMask,
                Func<int, int, uint, bool> isCellAvailable)
            {
                if (isCellAvailable == null || nCells <= 1)
                    return false;
                if (float.IsNaN(startX) || float.IsInfinity(startX)
                    || float.IsNaN(startY) || float.IsInfinity(startY)
                    || float.IsNaN(endX) || float.IsInfinity(endX)
                    || float.IsNaN(endY) || float.IsInfinity(endY))
                {
                    return false;
                }
                if (startX < 0f || startY < 0f || endX < 0f || endY < 0f
                    || startX >= nCells || startY >= nCells || endX >= nCells || endY >= nCells)
                {
                    return false;
                }

                int x = (int)Math.Floor(startX);
                int y = (int)Math.Floor(startY);
                int ex = (int)Math.Floor(endX);
                int ey = (int)Math.Floor(endY);
                if (x == ex && y == ey)
                    return true;

                // Supercover Amanatides-Woo DDA: skip the start cell (zombie may graze a wall edge)
                // and require every entered cell plus diagonal-corner flank cells to be clear of blockMask.
                double dx = (double)endX - startX;
                double dy = (double)endY - startY;
                int stepX = dx > 0.0 ? 1 : (dx < 0.0 ? -1 : 0);
                int stepY = dy > 0.0 ? 1 : (dy < 0.0 ? -1 : 0);
                double tDeltaX = stepX != 0 ? Math.Abs(1.0 / dx) : 1e30;
                double tDeltaY = stepY != 0 ? Math.Abs(1.0 / dy) : 1e30;
                double tMaxX = stepX > 0 ? ((x + 1.0 - startX) * tDeltaX) : (stepX < 0 ? ((startX - x) * tDeltaX) : 1e30);
                double tMaxY = stepY > 0 ? ((y + 1.0 - startY) * tDeltaY) : (stepY < 0 ? ((startY - y) * tDeltaY) : 1e30);

                int maxSteps = Math.Abs(ex - x) + Math.Abs(ey - y) + 4;
                while ((x != ex || y != ey) && maxSteps-- > 0)
                {
                    if (x != ex && y != ey)
                    {
                        double diff = tMaxX - tMaxY;
                        if (Math.Abs(diff) < 1e-5)
                        {
                            int nx = x + stepX;
                            int ny = y + stepY;
                            if ((uint)nx >= (uint)nCells || (uint)ny >= (uint)nCells)
                                return false;
                            if (!isCellAvailable(nx, y, blockMask) || !isCellAvailable(x, ny, blockMask))
                                return false;
                            x = nx;
                            y = ny;
                            tMaxX += tDeltaX;
                            tMaxY += tDeltaY;
                        }
                        else if (diff < 0.0)
                        {
                            x += stepX;
                            tMaxX += tDeltaX;
                        }
                        else
                        {
                            y += stepY;
                            tMaxY += tDeltaY;
                        }
                    }
                    else if (x != ex)
                    {
                        x += stepX;
                        tMaxX += tDeltaX;
                    }
                    else
                    {
                        y += stepY;
                        tMaxY += tDeltaY;
                    }

                    if ((uint)x >= (uint)nCells || (uint)y >= (uint)nCells || !isCellAvailable(x, y, blockMask))
                        return false;
                }

                return x == ex && y == ey;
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
            public bool AttackCommandCenter;
            public bool IsVeteran;
            public int Experience;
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
            public byte HostCoopTechWonderFlags, HostCoopTechMask1, HostCoopTechMask2, HostCoopTechMask3;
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

        public static readonly ConcurrentDictionary<byte, AllyVisualState> AllyStates = new ConcurrentDictionary<byte, AllyVisualState>();
        private static readonly StateHasher.IncrementalEpochHasher _epochHasher = new StateHasher.IncrementalEpochHasher();
        private static readonly ConcurrentQueue<OutgoingPosSyncBatch> _outgoingPosSyncQueue =
            new ConcurrentQueue<OutgoingPosSyncBatch>();
        private static readonly ConcurrentQueue<PendingPosAlignApply> _incomingPosAlignQueue =
            new ConcurrentQueue<PendingPosAlignApply>();
        private static readonly ConcurrentQueue<PendingReverseAlignApply> _incomingReverseAlignQueue =
            new ConcurrentQueue<PendingReverseAlignApply>();
        private static readonly ConcurrentQueue<PendingZombieFavorAlign> _incomingZombieFavorAlignQueue =
            new ConcurrentQueue<PendingZombieFavorAlign>();
        private struct BossHistEntry
        {
            public PointF Pos;
            public int Life;
            public bool IsAlerted;
            public ulong TargetEntityId;
        }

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

        private struct PendingWorldTriggerNotify
        {
            public int Generation;
            public Patches.WorldTriggerNotifyKind Kind;
            public ulong EntityId;
            public short CellX;
            public short CellY;
        }

        private const double LocalZombieKillTombstoneTtlMs = 15000.0;
        private const int MaxLocalZombieKillTombstones = 4096;
        private static readonly ConcurrentQueue<PendingWorldTriggerNotify> _incomingWorldTriggerQueue =
            new ConcurrentQueue<PendingWorldTriggerNotify>();
        private static readonly Dictionary<ulong, double> _localZombieKillTombstoneMs =
            new Dictionary<ulong, double>(512);
        private static readonly Queue<ulong> _localZombieKillTombstoneOrder = new Queue<ulong>(512);
        private static int _lastExecutedTurnCmdTick = -1;
        private static int _executedTurnCmdOrdinal;

        private static readonly ConcurrentQueue<PendingFactionUnitPosSync> _incomingFactionUnitPosQueue =
            new ConcurrentQueue<PendingFactionUnitPosSync>();
        private static readonly ConcurrentQueue<PendingHostBossFastSync> _incomingHostBossSyncQueue =
            new ConcurrentQueue<PendingHostBossFastSync>();
        private static readonly ConcurrentQueue<PendingClientZombieKill> _incomingClientZombieKillQueue =
            new ConcurrentQueue<PendingClientZombieKill>();
        private static readonly List<PendingClientZombieKill> _deferredClientZombieKills =
            new List<PendingClientZombieKill>(32);
        private static readonly Dictionary<byte, PendingFactionUnitPosSync> _deferredFactionUnitPosByOwner =
            new Dictionary<byte, PendingFactionUnitPosSync>();
        private static PendingHostBossFastSync _deferredHostBossSync;
        private static readonly Dictionary<int, Dictionary<ulong, PointF>> _factionPosHistory =
            new Dictionary<int, Dictionary<ulong, PointF>>();
        private static readonly Queue<int> _factionPosHistoryOrder = new Queue<int>();
        private static readonly Dictionary<int, Dictionary<ulong, BossHistEntry>> _bossPosHistory =
            new Dictionary<int, Dictionary<ulong, BossHistEntry>>();
        private static readonly Queue<int> _bossPosHistoryOrder = new Queue<int>();
        private static readonly Stack<Dictionary<ulong, BossHistEntry>> _bossHistPool =
            new Stack<Dictionary<ulong, BossHistEntry>>(16);
        private static readonly Dictionary<ulong, BossHistEntry> _hostLastBroadcastBossState =
            new Dictionary<ulong, BossHistEntry>(128);
        private static readonly List<BossFastSyncEntry> _hostBossOutboundScratch =
            new List<BossFastSyncEntry>(128);
        private static readonly Dictionary<ulong, int> _lastFactionPosSyncedTick = new Dictionary<ulong, int>();
        private static readonly List<KeyValuePair<ulong, byte>> _scratchFactionOwners =
            new List<KeyValuePair<ulong, byte>>(256);
        private static readonly object _zombieKillSync = new object();
        private static readonly List<ulong> _pendingOutboundZombieKills = new List<ulong>(64);
        private static int _pendingOutboundZombieKillTick;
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
        private static volatile int _syncedBarrierEpochTick = -1;
        private static readonly int[] _lastPeerFactionUnitPosRecvTick = new int[] { -100000, -100000, -100000, -100000 };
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
        private const byte SessionStartProtoFlag_DetPhysics = 1 << 7;
        private const byte SessionStartSwarmFlag_ExpParLogic = 1 << 3;
        private const byte SessionStartSwarmFlag_ExpZone0FourColor = 1 << 4;
        private const byte SessionStartSwarmFlag_M4Precomp = 1 << 5;
        private static bool _useCompactWireProtocol;
        public static bool SyncedAdaptivePhysicsIterations { get; private set; }
        public static bool SyncedDeterministicPhysics { get; private set; }
        /// <summary>Host-controlled lobby toggle for experimental fixed-point physics override (synced via LobbyRosterSync &amp; SessionStart).</summary>
        public static bool ExperimentalPhysicsOverride { get; private set; }
        public static bool IsExperimentalPhysicsLockedByEnv => TestHarnessConfig.HasDeterministicPhysicsEnv;
        public static bool SyncedExperimentalParallelLogic { get; private set; }
        public static bool SyncedExpZone0FourColor { get; private set; } = true;
        public static bool SyncedOptHumanWatchPrecomp { get; private set; } = true;
        /// <summary>Host-controlled lobby toggle for experimental two-phase parallel logic executor (synced via LobbyRosterSync &amp; SessionStart).</summary>
        public static bool ExperimentalParallelLogic { get; private set; }
        public static bool IsExperimentalParallelLogicLockedByEnv => TestHarnessConfig.HasExperimentalParallelLogicEnv;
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
            _syncedBarrierEpochTick = -1;
            for (int i = 0; i < _lastPeerFactionUnitPosRecvTick.Length; i++)
                _lastPeerFactionUnitPosRecvTick[i] = -100000;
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
            _crossWallBlockedStreak.Clear();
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
            OneSixTwoZeroZeroManager.ResetRuntimeState();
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
            while (_incomingWorldTriggerQueue.TryDequeue(out _)) { }
            _deferredClientZombieKills.Clear();
            _deferredFactionUnitPosByOwner.Clear();
            _deferredHostBossSync = null;
            _factionPosHistory.Clear();
            _factionPosHistoryOrder.Clear();
            _bossPosHistory.Clear();
            _bossPosHistoryOrder.Clear();
            _bossHistPool.Clear();
            _hostLastBroadcastBossState.Clear();
            _hostBossOutboundScratch.Clear();
            _lastFactionPosSyncedTick.Clear();
            _lastDirectZombieKillLogMs = -100000.0;
            _lastFactionUnitPosLogMs = -100000.0;
            _lastExecutedTurnCmdTick = -1;
            _executedTurnCmdOrdinal = 0;
            lock (_zombieKillSync)
            {
                _pendingOutboundZombieKills.Clear();
                _pendingOutboundZombieKillTick = 0;
                _pendingSentZombieKillSet.Clear();
                _remotelyKilledZombieIdSet.Clear();
                _remotelyKilledZombieIdOrder.Clear();
                _localZombieKillTombstoneMs.Clear();
                _localZombieKillTombstoneOrder.Clear();
            }
            Patches.WorldSpawnScheduler.ResetSessionState();
            Patches.Patch_PickableItem_Consume_Context.ResetPickupDispatchDedup();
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
    }
}
