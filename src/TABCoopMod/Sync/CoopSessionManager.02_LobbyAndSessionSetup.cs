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
    public static partial class CoopSessionManager
    {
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

        public static bool AreLobbySettingsLocked =>
            IsSessionActive && (IsInSyncedLevel || RoomPhase != LobbyRoomPhase.InLobby);

        public static bool CanHostStartGame =>
            IsSessionActive
            && Transport.IsHost
            && RoomPhase == LobbyRoomPhase.InLobby
            && AreAllClientsReady
            && !HasVersionMismatch
            && !HasUnconfirmedSyncAffectingMods;

        /// <summary>
        /// True when Host can click Start buttons (either immediately ready, or ready pending explicit
        /// Tier B/C script-mod risk confirmation popup when both peers' digests already match).
        /// </summary>
        public static bool CanHostAttemptStart =>
            IsSessionActive
            && Transport.IsHost
            && RoomPhase == LobbyRoomPhase.InLobby
            && AreAllClientsReady
            && !HasVersionMismatch;

        /// <summary>
        /// Records explicit user confirmation for the exact currently active set of Tier B/C
        /// sync-affecting DLL sub-mods in this co-op session (all peers still must match digests).
        /// </summary>
        public static void ConfirmLocalExternalSyncModsForSession()
        {
            if (ModLoaderCompat.IsModLoaderRuntime)
                RefreshLocalExternalModsConflict();
            if (!HasLocalExternalModsConflict || string.IsNullOrEmpty(_localSyncModsSignature))
                return;
            _confirmedSyncModsSignature = _localSyncModsSignature;
            ModLogger.Warn($"[CoopSessionManager] User explicitly acknowledged risk and allowed dual-peer aligned script sub-mod(s): {_confirmedSyncModsSignature}");
            LobbyStateChanged?.Invoke();
        }

        public static void RefreshLocalExternalModsConflictIfDue()
        {
            if (!ModLoaderCompat.IsModLoaderRuntime)
            {
                RefreshLocalExternalModsConflict();
                return;
            }
            double now = DXHelper_Environment.Ticks;
            if (now >= _lastExternalModsAuditTicks && (now - _lastExternalModsAuditTicks) < 2000.0)
                return;
            RefreshLocalExternalModsConflict();
        }

        /// <summary>
        /// Re-evaluates active third-party TABModLoader sub-mods via two-stage static sync auditing:
        /// pure ClientSafe QoL sub-mods are allowed automatically, while SyncAffecting sub-mods lock ready/start.
        /// </summary>
        public static void RefreshLocalExternalModsConflict()
        {
            _lastExternalModsAuditTicks = DXHelper_Environment.Ticks;
            if (!ModLoaderCompat.IsModLoaderRuntime)
            {
                HasLocalExternalModsConflict = false;
                HighestLocalExternalModRiskTier = SubModSyncRiskTier.None;
                LocalExternalModsSummary = string.Empty;
                LocalExternalModsConfirmedSummary = string.Empty;
                LocalExternalModsWarningDetail = string.Empty;
                LocalClientSafeModsSummary = string.Empty;
                _localSyncModsSignature = string.Empty;
                _confirmedSyncModsSignature = string.Empty;
                UpdateLocalPeerEnvProfile();
                return;
            }

            var audits = ModLoaderCompat.GetActiveExternalModAudits();
            var syncMods = new List<SubModAuditRecord>();
            var safeNames = new List<string>();
            SubModSyncRiskTier highestTier = SubModSyncRiskTier.None;
            for (int i = 0; i < audits.Count; i++)
            {
                if (audits[i].Safety == SubModSyncSafety.SyncAffecting)
                {
                    syncMods.Add(audits[i]);
                    if (audits[i].RiskTier > highestTier)
                        highestTier = audits[i].RiskTier;
                }
                else
                {
                    safeNames.Add(audits[i].Name);
                }
            }

            bool hasConflict = syncMods.Count > 0;
            bool hasTierC = highestTier == SubModSyncRiskTier.TierC_HighRiskDll;
            string nextSig = ModLoaderCompat.ComputeSyncModsSignature(syncMods);
            if (!hasConflict || !string.Equals(_localSyncModsSignature, nextSig, StringComparison.Ordinal))
            {
                // Active Tier B/C mod set changed or cleared -> require fresh explicit confirmation.
                if (!string.Equals(_confirmedSyncModsSignature, nextSig, StringComparison.Ordinal))
                    _confirmedSyncModsSignature = string.Empty;
            }

            string nextSummary = string.Empty;
            string nextConfirmedSummary = string.Empty;
            string nextWarningDetail = string.Empty;
            if (hasConflict)
            {
                string confirmedKey = hasTierC ? "sess.ext_mod_confirmed_c" : "sess.ext_mod_confirmed";
                if (syncMods.Count == 1)
                {
                    nextSummary = Loc.F(hasTierC ? "sess.ext_mod_one_c" : "sess.ext_mod_one", syncMods[0].Name, syncMods[0].Reason);
                    nextConfirmedSummary = Loc.F(confirmedKey, syncMods[0].Name);
                }
                else if (syncMods.Count <= 3)
                {
                    var names = new List<string>(syncMods.Count);
                    for (int i = 0; i < syncMods.Count; i++) names.Add(syncMods[i].Name);
                    string joined = string.Join(Loc.T("sess.list_sep"), names);
                    nextSummary = Loc.F(hasTierC ? "sess.ext_mod_few_c" : "sess.ext_mod_few", joined);
                    nextConfirmedSummary = Loc.F(confirmedKey, joined);
                }
                else
                {
                    nextSummary = Loc.F(hasTierC ? "sess.ext_mod_many_c" : "sess.ext_mod_many", syncMods[0].Name, syncMods[1].Name, syncMods.Count);
                    nextConfirmedSummary = Loc.F(confirmedKey, $"{syncMods[0].Name}, {syncMods[1].Name} (+{syncMods.Count - 2})");
                }

                const int maxDetailMods = 4;
                int shownCount = Math.Min(syncMods.Count, maxDetailMods);
                var lines = new List<string>(shownCount + 1);
                for (int i = 0; i < shownCount; i++)
                {
                    var m = syncMods[i];
                    string tierTag = m.RiskTier == SubModSyncRiskTier.TierB_LogicDll
                        ? Loc.T("audit.tier_b_tag")
                        : Loc.T("audit.tier_c_tag");
                    string shortDig = !string.IsNullOrEmpty(m.ContentDigestHex) && m.ContentDigestHex.Length >= 8
                        ? m.ContentDigestHex.Substring(0, 8)
                        : (m.ContentDigestHex ?? "0");
                    lines.Add($"• {m.Name} v{m.Version} (#{shortDig}) [{tierTag}]\n{m.Reason}");
                }
                if (syncMods.Count > maxDetailMods)
                    lines.Add(Loc.F("sess.ext_mod_more", syncMods.Count - maxDetailMods));
                nextWarningDetail = Loc.F("sess.ext_mod_dlg_body", string.Join("\n", lines));
            }

            string nextSafeSummary = string.Empty;
            if (safeNames.Count > 0)
            {
                string safePreview = safeNames.Count <= 3
                    ? string.Join(Loc.T("sess.list_sep"), safeNames)
                    : Loc.F("sess.safe_mods_many", safeNames[0], safeNames[1], safeNames.Count);
                nextSafeSummary = Loc.F("sess.safe_mods", safePreview);
            }

            bool changed = HasLocalExternalModsConflict != hasConflict
                || HighestLocalExternalModRiskTier != highestTier
                || !string.Equals(_localSyncModsSignature, nextSig, StringComparison.Ordinal)
                || !string.Equals(LocalExternalModsSummary, nextSummary, StringComparison.Ordinal)
                || !string.Equals(LocalClientSafeModsSummary, nextSafeSummary, StringComparison.Ordinal);
            HasLocalExternalModsConflict = hasConflict;
            HighestLocalExternalModRiskTier = highestTier;
            _localSyncModsSignature = nextSig;
            LocalExternalModsSummary = nextSummary;
            LocalExternalModsConfirmedSummary = nextConfirmedSummary;
            LocalExternalModsWarningDetail = nextWarningDetail;
            LocalClientSafeModsSummary = nextSafeSummary;
            UpdateLocalPeerEnvProfile();

            if (hasConflict && !_externalModsBannerLogged)
            {
                _externalModsBannerLogged = true;
                var detailList = new List<string>(syncMods.Count);
                for (int i = 0; i < syncMods.Count; i++)
                    detailList.Add($"{syncMods[i].Name} [{syncMods[i].RiskTier}: {syncMods[i].Reason}]");
                ModLogger.Warn($"[CoopSessionManager] Uncertified Tier B/C script sub-mods active (require dual-peer digest match + user confirmation): {string.Join("; ", detailList)}");
            }
            else if (!hasConflict && _externalModsBannerLogged)
            {
                _externalModsBannerLogged = false;
                ModLogger.Info("[CoopSessionManager] No uncertified Tier B/C ModLoader sub-mods active.");
            }

            if (changed && IsSessionActive && Transport != null)
            {
                if (Transport.IsHost)
                {
                    if (UnwrapTransport(Transport) is SteamP2PTransport steam)
                        steam.RefreshLobbyVersionMetadata();
                    BroadcastLobbyRoster();
                }
                else
                {
                    SendLocalRuntimeEnvReport();
                    if (HasUnconfirmedSyncAffectingMods && LocalPeer != null && LocalPeer.IsReady)
                        SetLocalReady(false);
                }
                LobbyStateChanged?.Invoke();
            }
        }

        private static RuntimeEnvFingerprint CaptureLocalRuntimeEnv()
        {
            bool hasTierB = false;
            bool hasTierC = false;
            bool hasCertified = false;
            if (ModLoaderCompat.IsModLoaderRuntime)
            {
                var audits = ModLoaderCompat.GetActiveExternalModAudits();
                for (int i = 0; i < audits.Count; i++)
                {
                    var a = audits[i];
                    if (a.Safety == SubModSyncSafety.SyncAffecting)
                    {
                        if (a.RiskTier == SubModSyncRiskTier.TierB_LogicDll) hasTierB = true;
                        else hasTierC = true;
                    }
                    else if (a.Safety == SubModSyncSafety.CertifiedSynced)
                    {
                        hasCertified = true;
                    }
                }
            }
            return RuntimeSyncEnvProbe.CaptureLocalFingerprint(
                ModLoaderCompat.IsModLoaderRuntime,
                hasTierB,
                hasTierC,
                hasCertified);
        }

        private static void UpdateLocalPeerEnvProfile()
        {
            if (!IsSessionActive || Transport == null) return;
            byte localId = Transport.IsHost ? (byte)1 : Transport.LocalPlayerId;
            if (localId == 0) return;
            _peerEnvProfiles[localId] = CaptureLocalRuntimeEnv();
        }

        public static void SendLocalRuntimeEnvReport()
        {
            if (!IsSessionActive || Transport == null || Transport.IsHost) return;
            byte localId = Transport.LocalPlayerId;
            var fp = CaptureLocalRuntimeEnv();
            if (localId != 0) _peerEnvProfiles[localId] = fp;
            Transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.PeerRuntimeEnvReport, w => fp.Write(w));
        }

        public static IReadOnlyDictionary<byte, RuntimeEnvFingerprint> GetPeerEnvProfilesSnapshot()
        {
            UpdateLocalPeerEnvProfile();
            return new Dictionary<byte, RuntimeEnvFingerprint>(_peerEnvProfiles);
        }

        public static RoomSyncRiskReport GetRoomSyncRiskReport()
        {
            UpdateLocalPeerEnvProfile();
            IReadOnlyList<SubModAuditRecord> localAudits = ModLoaderCompat.IsModLoaderRuntime
                ? ModLoaderCompat.GetActiveExternalModAudits()
                : (IReadOnlyList<SubModAuditRecord>)Array.Empty<SubModAuditRecord>();
            return RuntimeSyncEnvProbe.EvaluateRoomRisk(
                GetEffectivePeers(),
                _peerEnvProfiles,
                ExperimentalPhysicsOverride,
                ExperimentalParallelLogic,
                HasVersionMismatch,
                VersionMismatchSummary,
                HasUnconfirmedSyncAffectingMods,
                HasConfirmedSyncAffectingMods,
                localAudits);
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
            if (!ready && (IsInSyncedLevel || RoomPhase == LobbyRoomPhase.HostLoadingLevel))
            {
                ModLogger.Info("[CoopSessionManager] Ignored SetLocalReady(false) while Host is loading synced level.");
                return;
            }
            byte localId = Transport.LocalPlayerId;
            if (localId == 0) return;

            RefreshLocalExternalModsConflict();
            if (ready && (HasVersionMismatch || HasUnconfirmedSyncAffectingMods))
            {
                ModLogger.Warn("[CoopSessionManager] Refusing SetLocalReady(true) due to version/environment mismatch or unconfirmed script sub-mods.");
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
            SendLocalRuntimeEnvReport();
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

        /// <summary>
        /// Restores a Host's stale HostSelectingMenu phase back to InLobby when the Host is
        /// back on the Main Menu with no active level, loading/fade transition, campaign
        /// hub/cutscene, or blocking singleplayer modal. Prevents permanent lockup if the lobby
        /// is reopened manually before CoopLobbyWindow's auto-reopen timer fires.
        /// </summary>
        public static bool TryRecoverHostSelectingMenuToLobby(
            bool isInLevelOrLoading,
            bool isInCampaignHubOrCutscene,
            bool isAnyNonLobbyModalOpen,
            bool isOnMainMenu)
        {
            if (!IsSessionActive || Transport == null || !Transport.IsHost)
                return false;
            if (RoomPhase != LobbyRoomPhase.HostSelectingMenu)
                return false;
            if (IsInSyncedLevel || IsInSyncBarrier || isInLevelOrLoading || isInCampaignHubOrCutscene || isAnyNonLobbyModalOpen || !isOnMainMenu)
                return false;

            ModLogger.Info("[CoopSessionManager] Recovered HostSelectingMenu -> InLobby on lobby return.");
            SetHostRoomPhase(LobbyRoomPhase.InLobby, string.Empty);
            return true;
        }

        public static bool TryRecoverHostSelectingMenuToLobby(bool isLobbyModalTopmost = false)
        {
            bool loadingOrLevel = LockstepClock.LoadingLevel
                || GameBridge.IsGameLoading()
                || GameBridge.IsStartupFadeActive()
                || GameBridge.CurrentLevelState != null;
            bool campaignBusy = GameBridge.IsInCampaignHub || CampaignHubSyncManager.HostInCutscene;
            bool nonLobbyModalOpen = isLobbyModalTopmost ? false : GameBridge.IsAnyModalOpen();
            bool onMainMenu = GameBridge.IsOnMainMenu();
            return TryRecoverHostSelectingMenuToLobby(loadingOrLevel, campaignBusy, nonLobbyModalOpen, onMainMenu);
        }

        public static void SetBalancePreset(CoopBalancePreset preset)
        {
            if (!IsSessionActive || !Transport.IsHost || AreLobbySettingsLocked) return;
            preset = CoopBalanceManager.NormalizePresetForCurrentEnvironment(preset);
            if (BalancePreset == preset) return;
            BalancePreset = preset;
            ModLogger.Info($"[CoopSessionManager] BalancePreset changed to {preset}.");
            BroadcastLobbyRoster();
            LobbyStateChanged?.Invoke();
        }

        public static void ToggleBalancePreset()
        {
            if (!IsSessionActive || !Transport.IsHost) return;
            if (OneSixTwoZeroZeroManager.IsEnvironmentActive)
            {
                SetBalancePreset(BalancePreset == CoopBalancePreset.Vanilla
                    ? CoopBalancePreset.Balanced
                    : CoopBalancePreset.Vanilla);
                return;
            }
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

        public static void SetGameMode(CoopGameMode mode)
        {
            if (!IsSessionActive || !Transport.IsHost || AreLobbySettingsLocked) return;
            if (GameMode == mode) return;
            GameMode = mode;
            ModLogger.Info($"[CoopSessionManager] GameMode changed to {mode}.");
            BroadcastLobbyRoster();
            LobbyStateChanged?.Invoke();
        }

        public static void ToggleGameMode()
        {
            if (!IsSessionActive || !Transport.IsHost) return;
            SetGameMode(GameMode == CoopGameMode.Archon ? CoopGameMode.MultiFaction : CoopGameMode.Archon);
        }

        public static void SetDefeatRule(MultiFactionDefeatRule rule)
        {
            if (!IsSessionActive || !Transport.IsHost || AreLobbySettingsLocked) return;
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
            if (!IsSessionActive || !Transport.IsHost || AreLobbySettingsLocked) return;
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

        public static void SetExperimentalPhysicsOverride(bool enabled)
        {
            if (!IsSessionActive || !Transport.IsHost || AreLobbySettingsLocked || IsExperimentalPhysicsLockedByEnv) return;
            if (ExperimentalPhysicsOverride == enabled) return;
            ExperimentalPhysicsOverride = enabled;
            SyncedDeterministicPhysics = enabled;
            LocalPreferencesStore.SetExperimentalPhysicsOverride(enabled, persist: !TestHarnessConfig.Enabled);
            ModLogger.Info($"[CoopSessionManager] ExperimentalPhysicsOverride changed to {enabled}.");
            BroadcastLobbyRoster();
            LobbyStateChanged?.Invoke();
        }

        public static void ToggleExperimentalPhysicsOverride()
        {
            if (!IsSessionActive || !Transport.IsHost || AreLobbySettingsLocked || IsExperimentalPhysicsLockedByEnv) return;
            SetExperimentalPhysicsOverride(!ExperimentalPhysicsOverride);
        }

        internal static void ApplySyncedExperimentalPhysicsOverride(bool enabled)
        {
            ExperimentalPhysicsOverride = enabled;
            SyncedDeterministicPhysics = enabled;
        }

        public static void SetExperimentalParallelLogic(bool enabled)
        {
            if (!IsSessionActive || !Transport.IsHost || AreLobbySettingsLocked || IsExperimentalParallelLogicLockedByEnv) return;
            if (ExperimentalParallelLogic == enabled) return;
            ExperimentalParallelLogic = enabled;
            SyncedExperimentalParallelLogic = enabled;
            LocalPreferencesStore.SetExperimentalParallelLogic(enabled, persist: !TestHarnessConfig.Enabled);
            ModLogger.Info($"[CoopSessionManager] ExperimentalParallelLogic changed to {enabled}.");
            BroadcastLobbyRoster();
            LobbyStateChanged?.Invoke();
        }

        public static void ToggleExperimentalParallelLogic()
        {
            if (!IsSessionActive || !Transport.IsHost || AreLobbySettingsLocked || IsExperimentalParallelLogicLockedByEnv) return;
            SetExperimentalParallelLogic(!ExperimentalParallelLogic);
        }

        internal static void ApplySyncedExperimentalParallelLogic(bool enabled)
        {
            ExperimentalParallelLogic = enabled;
            SyncedExperimentalParallelLogic = enabled;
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
            string who = initiatorSlot >= 1 && initiatorSlot <= 3 ? $"P{initiatorSlot}" : Loc.Pick("玩家", "Player");
            string msg = enabled
                ? Loc.F("sync.countdown_on", who)
                : Loc.F("sync.countdown_off", who);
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
                w.Write(ExperimentalPhysicsOverride);
                w.Write(ExperimentalParallelLogic);

                // Optional tail: per-peer runtime environment & math-CRT fingerprints (backward-compatible)
                _peerEnvProfiles[1] = CaptureLocalRuntimeEnv();
                var envEntries = new List<KeyValuePair<byte, RuntimeEnvFingerprint>>(_peerEnvProfiles.Count);
                foreach (var kv in _peerEnvProfiles)
                    envEntries.Add(kv);
                w.Write((byte)Math.Min(envEntries.Count, 8));
                for (int i = 0; i < envEntries.Count && i < 8; i++)
                {
                    w.Write(envEntries[i].Key);
                    envEntries[i].Value.Write(w);
                }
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

        public static byte GetOccupiedFactionSlotsMask()
        {
            byte mask = 0;
            foreach (byte s in GetOccupiedFactionSlotsSorted())
            {
                if (s >= 1 && s <= 3)
                    mask |= (byte)(1 << (s - 1));
            }
            return mask;
        }

        public static byte[] GetOccupiedFactionSlotsSorted()
        {
            var set = new SortedSet<byte>();
            if (IsSessionActive)
            {
                foreach (var p in GetEffectivePeers())
                {
                    if (p == null) continue;
                    byte s = p.EffectiveFactionSlot;
                    if (s >= 1 && s <= 3) set.Add(s);
                }
            }
            if (set.Count == 0)
            {
                byte fallback = (byte)(CommandInterceptor.LocalPlayerId >= 1 && CommandInterceptor.LocalPlayerId <= 3 ? CommandInterceptor.LocalPlayerId : 1);
                set.Add(fallback);
            }
            var arr = new byte[set.Count];
            set.CopyTo(arr);
            return arr;
        }

        private static void SyncLocalFactionSlotFromRoster()
        {
            if (Transport == null || Transport.LocalPlayerId == 0)
            {
                CommandInterceptor.LocalPlayerId = 1;
                return;
            }
            byte slot = GetFactionSlotForTransportId(Transport.LocalPlayerId);
            if (slot < 1 || slot > 3) slot = Transport.LocalPlayerId;
            if (CommandInterceptor.LocalPlayerId != slot)
            {
                CommandInterceptor.LocalPlayerId = slot;
                ModLogger.Info($"[CoopSessionManager] Local FactionSlot bound to P{slot} (TransportPlayerId={Transport.LocalPlayerId}).");
            }
            if (IsMultiFactionActive && FactionContextManager.IsInitialized)
            {
                FactionContextManager.SyncRestingOwnerIfIdle();
            }
        }

        private static byte AllocateFreeFactionSlotForJoiningPeer(PeerInfo peer, byte? preferredSlot = null)
        {
            var used = new HashSet<byte>();
            for (int i = 0; i < _lobbyRoster.Count; i++)
            {
                var p = _lobbyRoster[i];
                if (p == null || (peer != null && p.PlayerId == peer.PlayerId)) continue;
                used.Add(p.EffectiveFactionSlot);
            }

            if (preferredSlot.HasValue && preferredSlot.Value >= 1 && preferredSlot.Value <= 3 && !used.Contains(preferredSlot.Value))
                return preferredSlot.Value;
            if (peer != null
                && FactionOwnershipTracker.IsInitialized
                && FactionOwnershipTracker.TryResolveSavedSlotForPeer(peer.SteamId64, peer.PlayerName, used, out byte savedSlot))
            {
                return savedSlot;
            }
            if (peer != null && peer.FactionSlot >= 1 && peer.FactionSlot <= 3 && !used.Contains(peer.FactionSlot))
                return peer.FactionSlot;
            if (peer != null && peer.PlayerId >= 1 && peer.PlayerId <= 3 && !used.Contains(peer.PlayerId))
                return peer.PlayerId;

            for (byte s = 1; s <= 3; s++)
            {
                if (!used.Contains(s)) return s;
            }
            return peer != null && peer.PlayerId >= 1 ? peer.PlayerId : (byte)1;
        }

        private static void RestoreRosterSlotsFromSavedBindings()
        {
            if (_lobbyRoster.Count == 0 || !FactionOwnershipTracker.HasSavedSlotBindings)
                return;

            var assignedSlots = new HashSet<byte>();
            var assignedByPeerId = new Dictionary<byte, byte>();

            // Pass 1: exact SteamId64 matches
            for (int i = 0; i < _lobbyRoster.Count; i++)
            {
                var p = _lobbyRoster[i];
                if (p == null || p.SteamId64 == 0UL) continue;
                if (FactionOwnershipTracker.TryResolveSavedSlotForPeer(p.SteamId64, null, assignedSlots, out byte slot))
                {
                    assignedSlots.Add(slot);
                    assignedByPeerId[p.PlayerId] = slot;
                }
            }

            // Pass 2: unique PlayerName fallback (LAN / Loopback / renamed or offline SteamId=0)
            for (int i = 0; i < _lobbyRoster.Count; i++)
            {
                var p = _lobbyRoster[i];
                if (p == null || assignedByPeerId.ContainsKey(p.PlayerId)) continue;
                if (FactionOwnershipTracker.TryResolveSavedSlotForPeer(p.SteamId64, p.PlayerName, assignedSlots, out byte slot))
                {
                    assignedSlots.Add(slot);
                    assignedByPeerId[p.PlayerId] = slot;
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

                byte fallback = 0;
                if (p.EffectiveFactionSlot >= 1 && p.EffectiveFactionSlot <= 3
                    && !assignedSlots.Contains(p.EffectiveFactionSlot)
                    && FactionOwnershipTracker.IsSlotParticipating(p.EffectiveFactionSlot))
                {
                    fallback = p.EffectiveFactionSlot;
                }
                if (fallback == 0 && participating != null)
                {
                    for (int k = 0; k < participating.Length; k++)
                    {
                        byte cand = participating[k];
                        if (!assignedSlots.Contains(cand) && !FactionOwnershipTracker.IsExiled(cand))
                        {
                            fallback = cand;
                            break;
                        }
                    }
                    if (fallback == 0)
                    {
                        for (int k = 0; k < participating.Length; k++)
                        {
                            byte cand = participating[k];
                            if (!assignedSlots.Contains(cand))
                            {
                                fallback = cand;
                                break;
                            }
                        }
                    }
                }
                if (fallback == 0)
                {
                    for (byte s = 1; s <= 3; s++)
                    {
                        if (!assignedSlots.Contains(s))
                        {
                            fallback = s;
                            break;
                        }
                    }
                }
                if (fallback != 0)
                {
                    assignedSlots.Add(fallback);
                    p.FactionSlot = fallback;
                }
            }

            SyncLocalFactionSlotFromRoster();
            FactionOwnershipTracker.CaptureCurrentLobbySlotBindings(clearExisting: false);
            ModLogger.Info($"[CoopSessionManager] Restored {assignedByPeerId.Count} player seat binding(s) from Multi-Faction save.");
        }

        public static void RequestSeatSwap(byte targetSlot)
        {
            if (targetSlot < 1 || targetSlot > 3) return;
            if (!IsSessionActive || Transport == null || AreLobbySettingsLocked)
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

        private static void ApplyHostSeatSwap(byte requesterTransportId, byte targetSlot)
        {
            if (!IsSessionActive || Transport == null || !Transport.IsHost) return;
            if (AreLobbySettingsLocked || targetSlot < 1 || targetSlot > 3) return;

            var requester = _lobbyRoster.Find(p => p.PlayerId == requesterTransportId);
            if (requester == null) return;
            byte oldSlot = requester.EffectiveFactionSlot;
            if (oldSlot == targetSlot) return;

            var occupant = _lobbyRoster.Find(p => p.PlayerId != requesterTransportId && p.EffectiveFactionSlot == targetSlot);
            if (occupant != null)
                occupant.FactionSlot = oldSlot;
            requester.FactionSlot = targetSlot;

            ModLogger.Info($"[CoopSessionManager] Lobby seat swap: Transport P{requesterTransportId} ({requester.PlayerName}) P{oldSlot} -> P{targetSlot}" +
                (occupant != null ? $" (swapped with Transport P{occupant.PlayerId})" : " (empty slot)"));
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
                    nextPaused ? Loc.T("sync.pause_wait_rejoin") : Loc.T("sync.resumed"),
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

        public static void StartHostSession(bool useLoopback, int lanPort = 0)
        {
            StopSession();
            int seed = RollNewGameSeed();
            LockstepClock.EnableDeterministicSandbox(seed);
            LockstepClock.RequestPostLoadCalibration(seed, markLoading: false);
            LockstepClock.ResetBehaviourRandom(seed);

            LocalTcpLoopbackTransport.HostRoomPhaseProvider = () => (byte)RoomPhase;
            LocalTcpLoopbackTransport.HostGameModeProvider = () => (byte)GameMode;
            Transport = lanPort > 0
                ? (INetworkTransport)CreateLanTransport(host: true, port: lanPort)
                : CreateTransport(useLoopback);
            BindTransportEvents();
            Transport.StartHost(3);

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
            ExperimentalPhysicsOverride = TestHarnessConfig.HasDeterministicPhysicsEnv
                ? TestHarnessConfig.DeterministicPhysics
                : LocalPreferencesStore.ExperimentalPhysicsOverride;
            SyncedDeterministicPhysics = ExperimentalPhysicsOverride;
            ExperimentalParallelLogic = TestHarnessConfig.HasExperimentalParallelLogicEnv
                ? TestHarnessConfig.ExperimentalParallelLogic
                : LocalPreferencesStore.ExperimentalParallelLogic;
            SyncedExperimentalParallelLogic = ExperimentalParallelLogic;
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
            // Optimistic default matching graduated Host defaults until first LobbyRosterSync / SessionStart arrives.
            ExperimentalPhysicsOverride = true;
            SyncedDeterministicPhysics = true;
            ExperimentalParallelLogic = true;
            SyncedExperimentalParallelLogic = true;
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
            if (Transport != null)
            {
                Transport.Dispose();
                Transport = null;
            }
            RoomPhase = LobbyRoomPhase.Idle;
            HostLaunchIntent = HostLaunchKind.None;
            BalancePreset = CoopBalancePreset.Balanced;
            GameMode = CoopGameMode.Archon;
            DefeatRule = MultiFactionDefeatRule.AllBasesLost;
            SpawnMode = MultiFactionSpawnMode.Separated;
            ResumeCountdownEnabled = true;
            ExperimentalPhysicsOverride = false;
            SyncedDeterministicPhysics = false;
            ExperimentalParallelLogic = false;
            SyncedExperimentalParallelLogic = false;
            FactionOwnershipTracker.Reset();
            HostActionHint = string.Empty;
            HasVersionMismatch = false;
            VersionMismatchSummary = string.Empty;
            _versionMismatchAlertedKeys.Clear();
            _pendingVersionMismatchAlert = null;
            _externalModsBannerLogged = false;
            _lastExternalModsAuditTicks = -100000.0;
            _confirmedSyncModsSignature = string.Empty;
            RefreshLocalExternalModsConflict();
            SteamLobbyError = string.Empty;
            _pendingSteamLobbyErrorAlert = null;
            ShouldOpenLobbyOnMainMenu = false;
            _pendingClientReturnToMainMenu = false;
            _suppressReturnNotice = false;
            _lobbyRoster.Clear();
            _peerEnvProfiles.Clear();
            LocalTcpLoopbackTransport.HostRoomPhaseProvider = null;
            LocalTcpLoopbackTransport.HostGameModeProvider = null;
            ResetSyncTrackingState();
            LockstepClock.DisableDeterministicSandbox();
            try
            {
                if (Determinism.DeterministicPhysics.DeterministicPhysicsWorld.IsActive)
                    Determinism.DeterministicPhysics.DeterministicPhysicsWorld.EnsureBackendMatchesPolicy();
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[CoopSessionManager] StopSession physics backend restore failed: {ex.Message}");
            }
            AllyStates.Clear();
            _localOutgoingQueue.Clear();
            _hostTurnBuffer.Clear();
            _hostSymmetricQueue.Clear();
            _pendingTurnCommands.Clear();
            CommandInterceptor.ClearPendingLocalBuilds();
            UI.MultiFactionPanel.Reset();
            UI.ManualSyncButton.Reset();
            UI.CoopQuickMenuPanel.Reset();
            UI.ResumeCountdownToggleButton.Reset();
            UI.AllyAlertToggleButton.Reset();
            UI.PerfOverlayRenderer.Reset();
            UI.SnapshotProgressOverlay.Reset();
            AI.TacticalAdjutantManager.Reset();
            UI.TacticalAdjutantPanel.Reset();
            ClearDisconnectAlertAndReservations();
            _pendingOpenGameMenuAfterPause = false;
            _pendingOpenGameMenuRequestedAtTicks = -1.0;
            _allowDirectGameMenuOpenOnce = false;
            _coopGameMenuModalOpened = false;
            CampaignHubSyncManager.Reset();
            CustomLevelRuntimeManager.Reset();
            CustomMapAnalyzer.Reset();
            CustomLevelAssetSync.Reset();
            CoopSharedInnStore.Reset();
            OneSixTwoZeroZeroManager.ResetSessionState();
            CleanupActiveLevelTempSnapshotPaths();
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
            _hostSnapshotBarrierAbsoluteStartTicks = -1.0;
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
            _crossWallBlockedStreak.Clear();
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
            _hostSnapshotTokenSeq = 0;
            _incomingSnapshotToken = 0;
            _lastAssembledSnapshotToken = 0;
            CancelPendingClientSnapshotWrite();
            _lastClientSnapshotStatusSentTicks = -100000.0;
            _lastSnapshotRxTicks = -1.0;
            _lastSnapshotChunkRequestTicks = -1.0;
            _firstUnheadedChunkRxTicks = -1.0;
            _clientHostLoadingPhaseSinceTicks = -1.0;
            _clientSnapshotStallStreak = 0;
            _clientLastStallChunkCount = -1;
            _clientSnapshotRecoveryActive = false;
            _clientSnapshotMadeRecoveryProgress = false;
            System.Threading.Interlocked.Exchange(ref _lastReturnedToLobbySwTs, 0);
            ClearActiveSnapshotCache();
            _peerSmoothedMsptMs.Clear();
            _peerSmoothedFrameMs.Clear();
            _syncedRoomBottleneckPid = 0;
            _syncedRoomBottleneckKind = BottleneckKind_None;
            _networkGate = new TurnInputTickGate();
            DXGame.LastGameTimeIAUpdate = 0.0;
            DXPhysicWorld.LastGameTimeUpdatePhysics = 0.0;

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
            MarkReturningToLobbyForProbeSettle();
            try { Transport?.OnReturningToLobby(); } catch { }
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
            AllyStates.Clear();
            _localOutgoingQueue.Clear();
            _hostTurnBuffer.Clear();
            _hostSymmetricQueue.Clear();
            _pendingTurnCommands.Clear();
            CommandInterceptor.ClearPendingLocalBuilds();
            UI.MultiFactionPanel.Reset();
            UI.ManualSyncButton.Reset();
            UI.CoopQuickMenuPanel.Reset();
            UI.ResumeCountdownToggleButton.Reset();
            UI.AllyAlertToggleButton.Reset();
            UI.PerfOverlayRenderer.Reset();
            UI.SnapshotProgressOverlay.Reset();
            AI.TacticalAdjutantManager.Reset();
            UI.TacticalAdjutantPanel.Reset();
            ClearDisconnectAlertAndReservations();
            _pendingOpenGameMenuAfterPause = false;
            _pendingOpenGameMenuRequestedAtTicks = -1.0;
            _allowDirectGameMenuOpenOnce = false;
            _coopGameMenuModalOpened = false;
            CampaignHubSyncManager.Reset();
            CustomLevelRuntimeManager.Reset();
            CustomMapAnalyzer.Reset();
            CustomLevelAssetSync.Reset();
            CoopSharedInnStore.Reset();
            OneSixTwoZeroZeroManager.ResetSessionState();
            CleanupActiveLevelTempSnapshotPaths();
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
            _hostSnapshotBarrierAbsoluteStartTicks = -1.0;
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
            _hostSnapshotTokenSeq = 0;
            _incomingSnapshotToken = 0;
            _lastAssembledSnapshotToken = 0;
            CancelPendingClientSnapshotWrite();
            _lastClientSnapshotStatusSentTicks = -100000.0;
            _lastSnapshotRxTicks = -1.0;
            _lastSnapshotChunkRequestTicks = -1.0;
            _firstUnheadedChunkRxTicks = -1.0;
            _clientHostLoadingPhaseSinceTicks = -1.0;
            _clientSnapshotStallStreak = 0;
            _clientLastStallChunkCount = -1;
            _clientSnapshotRecoveryActive = false;
            _clientSnapshotMadeRecoveryProgress = false;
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
            CampaignHubSyncManager.Reset();
            CustomLevelRuntimeManager.Reset();
            CustomMapAnalyzer.Reset();
            CustomLevelAssetSync.Reset();
            CoopSharedInnStore.Reset();
            OneSixTwoZeroZeroManager.ResetSessionState();
            CleanupActiveLevelTempSnapshotPaths();
            LobbyStateChanged?.Invoke();
        }

        internal static void OnEnteredCampaignHubOnHost()
        {
            if (!IsSessionActive || Transport == null || !Transport.IsHost) return;
            if (IsInSyncedLevel)
                OnExitedSyncedLevelToNonMainMenu();

            _hostSnapshotReloadPending = false;
            _hostWaitingOwnReload = false;
            _awaitingClientSnapshotAck = false;
            _awaitingClientAckStartTicks = -1.0;
            _pendingHostSnapshotExport = false;
            _hasSentSessionStartInLevel = false;
            _deferredSessionStartPending = false;
            _levelEndedSynced = false;
            PauseSyncController.CancelCountdown(broadcastToPeers: false);
            LockstepClock.SetSessionPause(false);
            ClearActiveSnapshotCache();

            RoomPhase = LobbyRoomPhase.InCampaignHub;
            HostActionHint = Loc.Wire("hint.host_in_campaign_map");
            BroadcastLobbyRoster();
            LobbyStateChanged?.Invoke();
        }

        internal static void OnClientPrepareForCampaignHubLoad()
        {
            if (!IsSessionActive || Transport == null || Transport.IsHost) return;
            if (IsInSyncedLevel)
                OnExitedSyncedLevelToNonMainMenu();

            _awaitingSnapshotLoad = false;
            _pendingClientSnapshotLoadPath = null;
            _clientWaitingSessionStartAfterAck = false;
            _deferredSessionStartPending = false;
            _hasSentSessionStartInLevel = false;
            _clientHostLoadingPhaseSinceTicks = -1.0;
            _incomingChunks.Clear();
            _expectedChunks = 0;
            _expectedSaveBytes = 0;
            _clientReceivedSnapshotBytes = 0;
            _incomingSnapshotToken = 0;
            _lastAssembledSnapshotToken = 0;
            CancelPendingClientSnapshotWrite();
            _lastClientSnapshotStatusSentTicks = -100000.0;
            _clientSnapshotStallStreak = 0;
            _clientLastStallChunkCount = -1;
            _clientSnapshotRecoveryActive = false;
            _clientSnapshotMadeRecoveryProgress = false;
            _levelEndedSynced = false;
            PauseSyncController.CancelCountdown(broadcastToPeers: false);
            LockstepClock.SetSessionPause(false);
            ClearActiveSnapshotCache();

            RoomPhase = LobbyRoomPhase.InCampaignHub;
            HostActionHint = Loc.Wire("hint.host_in_campaign_map");
        }

        internal static void NotifyClientReceivedCampaignHubSnapshot()
        {
            RoomPhase = LobbyRoomPhase.InCampaignHub;
            HostActionHint = Loc.Wire("hint.host_in_campaign_map");
            LobbyStateChanged?.Invoke();
        }

        private static INetworkTransport CreateLanTransport(bool host, int port)
        {
            string localDisplay = ResolveLanDisplayName();
            INetworkTransport transport = new LocalTcpLoopbackTransport
            {
                IsLanMode = true,
                HostDisplayName = host ? localDisplay : string.Empty,
                LocalDisplayName = localDisplay,
                BindAddress = host ? "0.0.0.0" : "127.0.0.1",
                ListenPort = (host && port > 0 && port <= 65535) ? port : LocalTcpLoopbackTransport.DefaultPort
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

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static string ResolveLanDisplayName()
        {
            try
            {
                if (Steamworks.SteamAPI.IsSteamRunning())
                {
                    string persona = Steamworks.SteamFriends.GetPersonaName();
                    if (!string.IsNullOrWhiteSpace(persona))
                        return persona.Trim();
                }
            }
            catch { }
            return !string.IsNullOrWhiteSpace(Environment.UserName) ? Environment.UserName.Trim() : "Player";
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
                        GameBridge.ShowTopBanner(Loc.F("sync.peer_rejoining", peer.EffectiveFactionSlot, peer.PlayerName), Color.Cyan, 4000);
                        RequestSnapshotBroadcast();
                    }
                    else
                    {
                        if (peer != null)
                            UpsertHostLobbyPeer(peer, ready: peer.PlayerId == 1 || peer.IsReady);
                        GameBridge.ShowTopBanner(Loc.F("sync.peer_connected", peer?.PlayerName ?? string.Empty), Color.SpringGreen, 3000);
                        BroadcastLobbyRoster();
                    }
                }
                else
                {
                    GameBridge.ShowTopBanner(Loc.F("sync.peer_connected", peer?.PlayerName ?? string.Empty), Color.SpringGreen, 3000);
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
                    SendLocalRuntimeEnvReport();
                }
                LobbyStateChanged?.Invoke();
            };

            Transport.OnPeerDisconnected += playerId =>
            {
                var deadPeer = _lobbyRoster.Find(p => p.PlayerId == playerId);
                byte deadSlot = deadPeer?.EffectiveFactionSlot ?? playerId;
                string deadName = !string.IsNullOrEmpty(deadPeer?.PlayerName) ? deadPeer.PlayerName : $"Player {deadSlot}";
                ulong deadSteamId = deadPeer?.SteamId64 ?? 0UL;

                AllyStates.TryRemove(deadSlot, out _);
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
                _hostPeerSnapshotStatus.Remove(playerId);
                _hostPeerInitialTxDone.Remove(playerId);
                _hostPeerRetransmitting.Remove(playerId);
                CustomLevelAssetSync.OnPeerDisconnected(playerId);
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
                _peerEnvProfiles.Remove(playerId);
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
                        GameBridge.ShowTopBanner(Loc.F("sync.peer_dc_host_mf", deadName, deadSlot), Color.OrangeRed, 6000);
                    }
                    else
                    {
                        GameBridge.ShowTopBanner(Loc.F("sync.peer_dc_short", deadSlot), Color.OrangeRed, 3000);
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
                            GameBridge.ShowTopBanner(Loc.T("sync.host_dc"), Color.OrangeRed, 3500);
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
                            GameBridge.ShowTopBanner(Loc.F("sync.peer_dc_client_mf", deadName, deadSlot), Color.OrangeRed, 5000);
                        }
                        else
                        {
                            GameBridge.ShowTopBanner(Loc.F("sync.peer_dc_short", deadSlot), Color.OrangeRed, 3000);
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
                steamTransport.OnPeerBulkStreamDropped += OnTransportPeerBulkStreamDropped;
            }
        }

        private static void OnTransportPeerBulkStreamDropped(byte peerId, long droppedBulkBytes)
        {
            if (Transport == null || !Transport.IsHost || !IsSessionActive || peerId <= 1)
                return;
            if (!_awaitingClientSnapshotAck || _activeSnapshotSavBytes == null)
                return;

            _hostSnapshotBeginOrderedSentTicks.Remove(peerId);
            if (_hostSnapshotChunkOrderedSentTicks.Count > 0)
            {
                var toRemove = new List<ulong>(64);
                foreach (var kv in _hostSnapshotChunkOrderedSentTicks)
                {
                    if ((byte)(kv.Key >> 32) == peerId)
                        toRemove.Add(kv.Key);
                }
                for (int i = 0; i < toRemove.Count; i++)
                    _hostSnapshotChunkOrderedSentTicks.Remove(toRemove[i]);
            }
            _hostPeerLastPendingBytes[peerId] = 0;
            ModLogger.Warn($"[CoopSessionManager] Bulk stream reset for Client({peerId}) (dropped={droppedBulkBytes:N0}B); cleared Host snapshot retransmit cooldown for immediate failover recovery.");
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
                ? (Transport != null && Transport.IsHost ? Loc.T("sess.peer_client") : Loc.T("sess.peer_host"))
                : peerName;
            string localDisp = ModLoaderCompat.FormatVersionTagDisplay(localVer);
            string remoteDisp = ModLoaderCompat.FormatVersionTagDisplay(remoteVer);
            bool envOnly = ModLoaderCompat.IsEnvironmentOnlyMismatch(localVer, remoteVer);

            HasVersionMismatch = true;
            VersionMismatchSummary = envOnly
                ? Loc.F("sess.env_mismatch_sum", localDisp, peerLabel, remoteDisp)
                : Loc.F("sess.ver_mismatch_sum", localDisp, peerLabel, remoteDisp);

            if (Transport != null && !Transport.IsHost && LocalPeer != null && LocalPeer.IsReady)
            {
                SetLocalReady(false);
            }

            string key = $"{peerLabel}|{localVer}|{remoteVer}";
            if (_versionMismatchAlertedKeys.Add(key))
            {
                ModLogger.Warn($"[CoopSessionManager] {VersionMismatchSummary}");
                _pendingVersionMismatchAlert = envOnly
                    ? Loc.F("sess.env_mismatch_detail", localDisp, peerLabel, remoteDisp)
                    : Loc.F("sess.ver_mismatch_detail", localDisp, peerLabel, remoteDisp);
                GameBridge.ShowTopBanner(Loc.F("sess.mismatch_banner", localDisp, remoteDisp), Color.OrangeRed, 5000);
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

            if (GameMode == CoopGameMode.MultiFaction)
                return FactionOwnershipTracker.PickReconnectFactionSlot(peer.SteamId64, occupied, peer.PlayerName);

            for (byte s = 2; s <= 3; s++)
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
                RejectLateJoin(peer, Loc.Wire("reject.host_loading"));
                return false;
            }

            string reason = null;
            byte resolvedSlot = 0;
            if (LockstepClock.LoadingLevel || GameBridge.IsGameLoading())
                reason = Loc.Wire("reject.host_loading");
            else if (GameBridge.IsLevelEnded())
                reason = Loc.Wire("reject.level_ended");
            else if (_pendingHostSnapshotExport || _awaitingClientSnapshotAck
                || _hostSnapshotReloadPending || _hostWaitingOwnReload || _lateJoinInProgress)
                reason = Loc.Wire("reject.host_syncing");
            else
            {
                int otherClientCount = 0;
                foreach (var p in GetEffectivePeers())
                {
                    if (p != null && p.PlayerId != 1 && p.PlayerId != peer.PlayerId)
                        otherClientCount++;
                }
                if (otherClientCount >= 2)
                {
                    reason = Loc.Wire("reject.room_full");
                }
                else
                {
                    resolvedSlot = ResolveReconnectingFactionSlot(peer);
                    if (resolvedSlot == 0)
                        reason = GameMode == CoopGameMode.MultiFaction
                            ? Loc.Wire("reject.no_mf_slot")
                            : Loc.Wire("reject.no_slot");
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
            string localReason = Loc.FromWire(reason);
            ModLogger.Warn($"[LateJoin] Rejected P{peer.PlayerId}: {localReason}");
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
            GameBridge.ShowTopBanner(localReason, Color.OrangeRed, 3500);
        }

        /// <summary>Re-evaluates locally formatted lobby strings after an in-lobby language switch.</summary>
        public static void RefreshLobbyLocalizedState()
        {
            RefreshLocalExternalModsConflict();
        }
    }
}
