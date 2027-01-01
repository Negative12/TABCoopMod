using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using DXVision;
using TABCoopMod.Commands;
using TABCoopMod.Core;
using TABCoopMod.Patches;
using TABCoopMod.Sync;
using TABCoopMod.UI;

namespace TABCoopMod.Testing
{
    /// <summary>
    /// In-process JSON control channel for automated testing (MCP server connects over loopback TCP).
    /// Requests are queued from the socket thread and executed on the game's main/render thread from
    /// StartFrame, because issuing a command mutates live game state and is not thread-safe.
    ///
    /// Protocol (newline-delimited JSON, one request/response per line):
    ///   request : {"id":123,"tool":"move_units","args":{"ids":[...],"x":10,"y":20}}
    ///   response: {"id":123,"ok":true,"result":{...}}  or  {"id":123,"ok":false,"error":"..."}
    /// All game commands go through CommandExecutor/NetCommand so they follow the same path as the
    /// multiplayer replay (never touches local CSelectable).
    /// </summary>
    public static class ControlServer
    {
        private const int MaxListEntities = 5000;

        private sealed class PendingRequest
        {
            public string RequestJson;
            public string ResponseJson;
            public ManualResetEventSlim Done;
            public long Id;
            public string Tool;
            public Dictionary<string, object> Args;
            public int DeferFrames;
            public Func<object> NextStage;
        }

        private static readonly ConcurrentQueue<PendingRequest> _queue = new ConcurrentQueue<PendingRequest>();
        private static readonly List<PendingRequest> _deferredPending = new List<PendingRequest>(8);
        private static readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };

        private static TcpListener _listener;
        private static Thread _acceptThread;
        private static volatile bool _running;
        private static int _port;
        private static PendingRequest _activePending;
        private static Point? _syntheticMousePos;
        private static long _observedSceneRightClickCount;

        /// <summary>
        /// When true in HeadlessNoRender + SoloDeterministicMode, UpdateGameLogic advances strictly
        /// by <see cref="PendingStepTicks"/> at raw CPU max speed (bypassing wall-clock throttling)
        /// and pauses deterministically at 0 for synchronous RL Gym step_ticks calls.
        /// </summary>
        internal static volatile bool SyncStepMode;
        internal static volatile int PendingStepTicks;

        public static bool IsRunning => _running;
        public static int Port => _port;

        internal static Point? SyntheticMousePosition
        {
            get => _syntheticMousePos;
            set
            {
                _syntheticMousePos = value;
                if (value.HasValue && DXInputState.Current?.Mouse != null)
                    DXInputState.Current.Mouse.Position = value.Value;
            }
        }

        internal static void NotifySceneRightClick()
        {
            Interlocked.Increment(ref _observedSceneRightClickCount);
        }

        /// <summary>Called every render frame from StartFrame. Starts the listener once and drains requests.</summary>
        public static void Tick()
        {
            int port = TestHarnessConfig.ControlPort;
            if (port <= 0) return;
            if (!_running) Start(port);
            ScreenshotService.Tick();
            Drain();
        }

        private static void Start(int port)
        {
            try
            {
                _port = port;
                _listener = new TcpListener(IPAddress.Loopback, port);
                _listener.Start();
                _running = true;
                _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "TABCoopControlAccept" };
                _acceptThread.Start();
                ModLogger.Info($"[ControlServer] listening on 127.0.0.1:{port}");
            }
            catch (Exception ex)
            {
                ModLogger.Error($"[ControlServer] failed to start on port {port}", ex);
                _running = false;
            }
        }

        private static void Stop()
        {
            _running = false;
            try { _listener?.Stop(); } catch { }
            _listener = null;
        }

        private static void AcceptLoop()
        {
            while (_running)
            {
                TcpClient client;
                try { client = _listener.AcceptTcpClient(); }
                catch { if (!_running) break; else continue; }

                var t = new Thread(() => ClientLoop(client)) { IsBackground = true, Name = "TABCoopControlClient" };
                t.Start();
            }
        }

        private static void ClientLoop(TcpClient client)
        {
            try
            {
                client.NoDelay = true;
                using (client)
                using (var stream = client.GetStream())
                using (var reader = new StreamReader(stream, new UTF8Encoding(false)))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true })
                {
                    string line;
                    while (_running && (line = reader.ReadLine()) != null)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;

                        var pending = new PendingRequest { RequestJson = line, Done = new ManualResetEventSlim(false) };
                        _queue.Enqueue(pending);
                        int waitMs = (line.IndexOf("start_survival_gen", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                      line.IndexOf("start_custom_level", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                      line.IndexOf("load_arena_save", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                      line.IndexOf("prune_arena", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                      line.IndexOf("capture_panorama", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                      line.IndexOf("trigger_final_swarm", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                      line.IndexOf("test_vlan_multipath", StringComparison.OrdinalIgnoreCase) >= 0)
                            ? 120000
                            : 10000;
                        if (!pending.Done.Wait(waitMs))
                        {
                            writer.WriteLine(ErrorResponse(0, "timeout waiting for game main thread (is the game paused/loading?)"));
                            continue;
                        }
                        writer.WriteLine(pending.ResponseJson ?? ErrorResponse(0, "no response"));
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[ControlServer] client loop ended: {ex.Message}");
            }
        }

        private static void Drain()
        {
            if (_deferredPending.Count > 0)
            {
                var ready = new List<PendingRequest>(_deferredPending.Count);
                for (int i = 0; i < _deferredPending.Count; i++)
                {
                    var def = _deferredPending[i];
                    if (--def.DeferFrames <= 0)
                    {
                        ready.Add(def);
                        _deferredPending.RemoveAt(i--);
                    }
                }

                for (int i = 0; i < ready.Count; i++)
                {
                    var def = ready[i];
                    var stage = def.NextStage;
                    def.NextStage = null;
                    _activePending = def;
                    try
                    {
                        object res = stage?.Invoke();
                        if (def.NextStage != null && def.DeferFrames > 0)
                        {
                            _deferredPending.Add(def);
                            continue;
                        }
                        AttachScreenshot(def.Tool, def.Args, res);
                        def.ResponseJson = OkResponse(def.Id, res);
                    }
                    catch (Exception ex)
                    {
                        ModLogger.Warn($"[ControlServer] deferred tool '{def.Tool}' failed: {ex.Message}");
                        def.ResponseJson = ErrorResponse(def.Id, ex.Message);
                    }
                    finally
                    {
                        _activePending = null;
                    }
                    def.Done.Set();
                }
            }

            while (_queue.TryDequeue(out var pending))
            {
                Determinism.DeterministicSandboxPatches.FlushPendingAsyncTick(DXGame.Current);
                _activePending = pending;
                bool deferred = false;
                try
                {
                    pending.ResponseJson = HandleRequest(pending);
                    if (pending.NextStage != null && pending.DeferFrames > 0)
                    {
                        _deferredPending.Add(pending);
                        deferred = true;
                    }
                }
                catch (Exception ex)
                {
                    ModLogger.Error("[ControlServer] handler failed", ex);
                    pending.ResponseJson = ErrorResponse(0, ex.Message);
                }
                finally
                {
                    _activePending = null;
                    if (!deferred) pending.Done.Set();
                }
            }
        }

        private static void ScheduleDeferredStage(int frames, Func<object> nextStage)
        {
            if (_activePending == null)
                throw new InvalidOperationException("ScheduleDeferredStage called outside active request");
            _activePending.DeferFrames = Math.Max(1, frames);
            _activePending.NextStage = nextStage;
        }

        // ====================================================================
        // Request dispatch (runs on the game main thread)
        // ====================================================================

        private static string HandleRequest(PendingRequest pending)
        {
            long id = 0;
            string tool = null;
            try
            {
                Dictionary<string, object> req = _json.Deserialize<Dictionary<string, object>>(pending.RequestJson);
                if (req == null) return ErrorResponse(0, "empty request");

                id = GetLong(req, "id", 0);
                tool = GetStr(req, "tool");
                var args = req.TryGetValue("args", out object a) ? a as Dictionary<string, object> : null;
                if (args == null) args = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

                pending.Id = id;
                pending.Tool = tool;
                pending.Args = args;

                object result = Dispatch(tool, args);
                if (pending.NextStage != null && pending.DeferFrames > 0)
                    return null;

                AttachScreenshot(tool, args, result);
                return OkResponse(id, result);
            }
            catch (Exception ex)
            {
                pending.NextStage = null;
                pending.DeferFrames = 0;
                Exception root = ex is System.Reflection.TargetInvocationException tie && tie.InnerException != null
                    ? tie.InnerException
                    : ex;
                ModLogger.Warn($"[ControlServer] tool '{tool}' failed: {root.GetType().Name}: {root.Message}\n{root.StackTrace}");
                return ErrorResponse(id, $"{root.GetType().Name}: {root.Message}");
            }
        }

        private static object Dispatch(string tool, Dictionary<string, object> args)
        {
            switch ((tool ?? string.Empty).ToLowerInvariant())
            {
                case "ping": return Ping();
                case "get_state":
                case "game_state": return GetState();
                case "list_entities": return ListEntities(args);
                case "move_units": return MoveUnits(args);
                case "place_building": return PlaceBuilding(args);
                case "train_unit": return TrainUnit(args);
                case "cancel_current_order": return CancelCurrent(args);
                case "cancel_queued_order": return CancelQueued(args);
                case "set_paused": return SetPaused(args);
                case "set_game_speed": return SetGameSpeed(args);
                case "request_pause": return RequestPauseTool(args);
                case "set_resume_countdown": return SetResumeCountdownTool(args);
                case "set_ally_alerts_muted": return SetAllyAlertsMutedTool(args);
                case "list_mayors": return ListMayors(args);
                case "mayor_select": return SelectMayor(args);
                case "issue_command": return IssueRawCommand(args);
                case "screenshot": return TakeScreenshot(args);
                case "start_recording":
                    return ScreenshotService.StartRecording(
                        GetStr(args, "dir"),
                        GetInt(args, "width", 1440),
                        GetInt(args, "height", 900),
                        GetInt(args, "fps", 30));
                case "stop_recording":
                    return ScreenshotService.StopRecording();
                case "get_camera": return GetCamera();
                case "set_camera": return SetCamera(args);
                case "reveal_map": return RevealMap(args);
                case "open_lobby":
                    CoopLobbyWindow.ShowLobbyWindow();
                    return new Dictionary<string, object> { ["opened"] = true };
                case "lobby_state":
                    return GetLobbyState();
                case "lobby_action":
                    return RunLobbyAction(args);
                case "start_survival_gen":
                    return StartSurvivalGen(args);
                case "start_custom_level":
                    return StartCustomLevelTool(args);
                case "get_custom_popup_state":
                    return Sync.CustomLevelRuntimeManager.GetActivePopupSnapshot();
                case "submit_custom_popup_choice":
                    return SubmitCustomPopupChoiceTool(args);
                case "capture_panorama":
                    return CapturePanoramaTool(args);
                case "map_metrics":
                    return GameBridge.CollectCurrentMapMetrics();
                case "export_ai_map_snapshot":
                    return GameBridge.ExportAiMapBinarySnapshot(GetStr(args, "path"));
                case "faction_state":
                    return GetFactionState();
                case "wonder_status":
                    return GetWonderStatus();
                case "transfer_resource":
                    return DispatchTransferResource(args);
                case "wonder_contribute":
                    return DispatchWonderCrowdfund(args, withdraw: false);
                case "wonder_withdraw":
                    return DispatchWonderCrowdfund(args, withdraw: true);
                case "toggle_mf_panel":
                    return ToggleMfPanel(args);
                case "test_grant_resources":
                    return TestGrantResources(args);
                case "find_build_spot":
                    return FindBuildSpot(args);
                case "set_cc_invuln":
                    return SetCcInvulnTool(args);
                case "trigger_final_swarm":
                    return TriggerFinalSwarmTool();
                case "save_game":
                    return SaveGameTool(args);
                case "get_inn_slots":
                    return GetInnSlotsInfo(args);
                case "invoke_inn_slot":
                    return InvokeInnSlot(args);
                case "force_place_building":
                    return ForcePlaceBuilding(args);
                case "probe_wonder_build":
                    return ProbeWonderBuildTool(args);
                case "generate_workshop_level":
                    return GameBridge.GenerateWorkshopPlaceholderLevel(GetStr(args, "path"));
                case "generate_author_sdk_examples":
                    return AuthorSdkExampleMapGenerator.GenerateAllExamples(GetStr(args, "outputRoot"));
                case "verify_custom_level":
                    return GameBridge.VerifyCustomLevelAndPasswordGuard(GetStr(args, "path"));
                case "coop_tech_diag":
                    return CoopTechDiagTool(args);
                case "ring_bench":
                    return RingBenchTool(args);
                case "test_vlan_multipath":
                    return TestVlanMultipathTool();
                case "swarm_opt_config":
                    return SwarmOptConfigTool(args);
                case "set_show_all_meters":
                    return new Dictionary<string, object>
                    {
                        ["ok"] = GameBridge.TrySetShowAllHealthBarsForTest(GetBool(args, "show", false))
                    };
                case "meter_diag":
                {
                    ulong eid = GetULong(args, "entityId", 0);
                    var ent = eid != 0UL ? DXGame.Current?.GetEntityByID(eid) : null;
                    return GameBridge.InspectEntityMeterDiagnostic(ent);
                }
                case "tower_garrison":
                    return ExecuteTowerGarrisonTool(args);
                case "tower_ungarrison":
                    return ExecuteTowerUngarrisonTool(args);
                case "get_tower_slots":
                    return GetTowerSlotsTool(args);
                case "list_missions":
                    return new Dictionary<string, object>
                    {
                        ["ok"] = true,
                        ["missions"] = GameBridge.ListCampaignMissions()
                    };
                case "start_campaign":
                    return StartCampaignTool(args);
                case "campaign_hub_action":
                    return CampaignHubActionTool(args);
                case "empire_slots":
                    return GetEmpireSlotsInfo();
                case "invoke_empire_slot":
                    return InvokeEmpireSlot(args);
                case "start_swarm_wave":
                {
                    bool invoked = GameBridge.TryInvokeStartSwarmWaveButton();
                    return new Dictionary<string, object> { ["ok"] = invoked, ["inSwarmDeploy"] = GameBridge.IsCampaignSwarmDeploymentMode() };
                }
                case "test_dwelling_train_guard":
                    return TestDwellingTrainGuardTool(args);
                case "batch_upgrade_probe":
                    return BatchUpgradeProbeTool(args);
                case "build_probe":
                    return BuildProbeTool(args);
                case "test_stall_turns":
                    return TestStallTurnsTool(args);
                case "test_spawn_units":
                    return TestSpawnUnitsTool(args);
                case "test_prepare_mf_fortress":
                    return TestPrepareMfFortressTool(args);
                case "economy_state":
                    return EconomyStateTool();
                case "map_layout_probe":
                    return GameBridge.CollectLayoutProbeData();
                case "ui_select_entities":
                    return SelectEntitiesTool(args);
                case "ui_hover":
                    return RunWorldCursorInteraction(args, performRightClick: false);
                case "ui_right_click_entity":
                    return RunWorldCursorInteraction(args, performRightClick: true);
                case "ai_live_obs":
                    return AiLiveObsTool(args);
                case "ai_place_wall_line":
                    return AiPlaceWallLineTool(args);
                case "ai_place_trap_patch":
                    return AiPlaceTrapPatchTool(args);
                case "ai_dump_rules":
                    return AiDumpRulesTool(args);
                case "ai_local_grid_48":
                    return AiLocalGrid48Tool(args);
                case "adjutant_control":
                    return AdjutantControlTool(args);
                case "prune_arena":
                    return PruneArenaTool(args);
                case "load_arena_save":
                    return LoadArenaSaveTool(args);
                case "step_ticks":
                    return StepTicksTool(args);
                case "audit_zombies":
                    return AuditZombiesTool(args);
                default: throw new InvalidOperationException($"unknown tool '{tool}'");
            }
        }

        // ====================================================================
        // Tools
        // ====================================================================

        private static object Ping()
        {
            return new Dictionary<string, object>
            {
                ["pong"] = true,
                ["tick"] = CurrentTick(),
                ["port"] = _port
            };
        }

        private static object GetState()
        {
            var game = DXGame.Current;
            object ls = GameBridge.CurrentLevelState;

            int entityCount = 0, playerCount = 0;
            if (game?.Entities != null)
            {
                foreach (var e in game.Entities)
                {
                    if (e == null || e.Disposed) continue;
                    if ((e.ID & 0x8000000000000000UL) != 0) continue;
                    entityCount++;
                    if (GameBridge.IsPlayerEntity(e)) playerCount++;
                }
            }

            object gameMode = GameBridge.GetGameStateProperty("GameMode");
            object inCampaign = GameBridge.GetGameStateProperty("InCampaign");
            object difficulty = GameBridge.GetGameStateProperty("Difficulty");
            object survivalParams = GameBridge.GetGameStateProperty("SurvivalModeParams");
            var curSys = GameBridge.CurrentGameSystem as DXSystem;

            GameBridge.GetLevelStateCommandCenterExtras(out int ccExtraWorkers, out int ccExtraFood);
            Determinism.DeterministicSandboxPatches.GetPerfMetrics(out double perfMspt, out double perfTps);
            bool pausedNow = Determinism.LockstepClock.PausedBySession || (game?.Paused ?? false);
            double targetTps = pausedNow ? 0.0 : 30.0 * Math.Max(0.1, game?.GameSpeed ?? 1.0);
            string bottleneck = pausedNow
                ? string.Empty
                : Sync.CoopSessionManager.ClassifyTpsBottleneck(
                    perfMspt, perfTps, targetTps, Determinism.DeterministicSandboxPatches.DiagAvgFrameMs);

            int gameMs = game?.GameTimeInt ?? 0;
            int daysToWin = 0;
            if (survivalParams != null)
            {
                try
                {
                    object dv = HarmonyLib.AccessTools.Property(survivalParams.GetType(), "NDaysToWin")?.GetValue(survivalParams);
                    if (dv != null) daysToWin = Convert.ToInt32(dv);
                }
                catch { }
            }

            GameBridge.GetCampaignEmpirePointsInfo(out int empTotal, out int empUsed, out int empRem);
            DXEntity outpostEnt = GameBridge.GetOutpostEntity();
            // Vanilla ZXLevelState divides GameTimeInt by 1.4f -> 84,000 ms/day, 3,500 ms/hour!
            int gameSecState = (int)(gameMs / 1400.0);
            int colDayState = gameSecState / 60;
            int colHourState = gameSecState * 24 / 60 - colDayState * 24;
            return new Dictionary<string, object>
            {
                ["tick"] = game?.IAIterationInt ?? 0,
                ["gameTimeMs"] = gameMs,
                ["colonyDay"] = colDayState,
                ["colonyHour"] = colHourState,
                ["colonyHours"] = Math.Round(gameMs / 3500.0, 2),
                ["survivalDaysToWin"] = daysToWin,
                ["paused"] = game?.Paused ?? false,
                ["pausedBySession"] = Determinism.LockstepClock.PausedBySession,
                ["inputEnabled"] = game?.InputEnabled ?? false,
                ["focused"] = game?.Focused ?? false,
                ["visible"] = game?.Visible ?? false,
                ["systemEnabled"] = curSys?.Enabled ?? false,
                ["inModal"] = DXVision.GUI.DXModalScreen.IsInModal,
                ["fadeInScene"] = GameBridge.IsLoadingFadeInScene(),
                ["avgFrameMs"] = Math.Round(Determinism.DeterministicSandboxPatches.DiagAvgFrameMs, 1),
                ["avgLogicMs"] = Math.Round(Determinism.DeterministicSandboxPatches.DiagAvgTickLogicMs, 1),
                ["avgPhysMs"] = Math.Round(Determinism.DeterministicSandboxPatches.DiagAvgPhysicsMs, 1),
                ["mspt"] = Math.Round(perfMspt, 1),
                ["tps"] = Math.Round(perfTps, 1),
                ["tpsBottleneck"] = bottleneck,
                ["localRttToHostMs"] = Math.Round(Sync.CoopSessionManager.GetLocalEffectiveRttToHostMs(), 1),
                ["lastWantedTicks"] = Determinism.DeterministicSandboxPatches.DiagLastWantedTicks,
                ["lastRanTicks"] = Determinism.DeterministicSandboxPatches.DiagLastRanTicks,
                ["cursorLocked"] = game?.CursorLocked ?? false,
                ["gameSpeed"] = game?.GameSpeed ?? 0,
                ["countdownActive"] = PauseSyncController.CountdownActive,
                ["countdownSecondsRemaining"] = PauseSyncController.SecondsRemaining,
                ["resumeCountdownEnabled"] = Sync.CoopSessionManager.ResumeCountdownEnabled,
                ["allyAlertsMuted"] = LocalPreferencesStore.MuteAllyAlerts,
                ["suppressedAllyAttackAlerts"] = LocalPreferencesStore.SuppressedAttackAlerts,
                ["suppressedAllyInfectedAlerts"] = LocalPreferencesStore.SuppressedInfectedAlerts,
                ["suppressedAllyCompletionAlerts"] = LocalPreferencesStore.SuppressedCompletionAlerts,
                ["suppressedAllyDeathVoices"] = LocalPreferencesStore.SuppressedDeathVoices,
                ["suppressedAllyMinimapBlinks"] = LocalPreferencesStore.SuppressedMinimapBlinks,
                ["mayorCount"] = GameBridge.GetLevelCollectionCount("MayorStates"),
                ["levelLoaded"] = ls != null,
                ["endStatus"] = GameBridge.GetLevelEndStatus(),
                ["levelEnded"] = GameBridge.IsLevelEnded(),
                ["gameMode"] = gameMode?.ToString(),
                ["inCampaign"] = inCampaign is bool ic && ic,
                ["inSwarmDeploy"] = GameBridge.IsCampaignSwarmDeploymentMode(),
                ["empirePoints"] = empTotal,
                ["empirePointsUsed"] = empUsed,
                ["empirePointsRemaining"] = empRem,
                ["outpostId"] = outpostEnt?.ID ?? 0UL,
                ["difficulty"] = difficulty?.ToString(),
                ["survivalMode"] = survivalParams != null,
                ["survivalNCells"] = survivalParams != null ? GameBridge.GetRandomParamsNCells(survivalParams) : 0,
                ["levelNCells"] = DXLevel.Current?.NCells ?? 0,
                ["commandCenterExtraWorkers"] = ccExtraWorkers,
                ["commandCenterExtraFood"] = ccExtraFood,
                ["balancePreset"] = Sync.CoopSessionManager.BalancePreset.ToString(),
                ["effectiveBalancePreset"] = Patches.MultiWaveSwarmContext.ResolveEffectiveBalancePreset().ToString(),
                ["isModCreatedLevel"] = Sync.FactionOwnershipTracker.IsModCreatedLevel,
                ["coopGameMode"] = Sync.CoopSessionManager.GameMode.ToString(),
                ["defeatRule"] = Sync.CoopSessionManager.DefeatRule.ToString(),
                ["spawnMode"] = Sync.FactionOwnershipTracker.ActiveSpawnMode.ToString(),
                ["mutationTendency"] = Sync.FactionOwnershipTracker.ActiveMutationTendency.ToString(),
                ["trackedOwners"] = Sync.FactionOwnershipTracker.TrackedEntityCount,
                ["aliveCommandCenters"] = Sync.FactionOwnershipTracker.CountAliveCommandCenters(),
                ["localPlayerExiled"] = Sync.FactionOwnershipTracker.IsExiled(Patches.CommandInterceptor.LocalPlayerId),
                ["hudDiag"] = GameBridge.GetHudDiagSummary(),
                ["gold"] = GameBridge.GetLevelInt("Gold"),
                ["wood"] = GameBridge.GetLevelInt("Wood"),
                ["stone"] = GameBridge.GetLevelInt("Stone"),
                ["iron"] = GameBridge.GetLevelInt("Iron"),
                ["oil"] = GameBridge.GetLevelInt("Oil"),
                ["entityCount"] = entityCount,
                ["playerEntityCount"] = playerCount
            };
        }

        private static object ListEntities(Dictionary<string, object> args)
        {
            string typeContains = GetStr(args, "typeContains");
            bool onlyPlayer = GetBool(args, "onlyPlayer", false);
            bool movable = GetBool(args, "movable", false);
            bool includeProjectiles = GetBool(args, "includeProjectiles", false);
            bool hasNear = args != null && args.ContainsKey("nearX") && args.ContainsKey("nearY");
            float nearX = hasNear ? GetFloat(args, "nearX") : 0f;
            float nearY = hasNear ? GetFloat(args, "nearY") : 0f;
            int limit = GetInt(args, "limit", 50);
            if (limit <= 0 || limit > MaxListEntities) limit = MaxListEntities;

            var list = new List<Dictionary<string, object>>();
            var game = DXGame.Current;
            if (game?.Entities != null)
            {
                Type movableType = movable ? GameBridge.TypeCMovable : null;

                // Sorted by distance when nearX/nearY are provided, otherwise by ID for stable diffs.
                var matched = new List<DXEntity>();
                foreach (var e in game.Entities)
                {
                    if (e == null || e.Disposed) continue;
                    if ((e.ID & 0x8000000000000000UL) != 0) continue;
                    string tn = e.GetType().Name;
                    bool isProj = tn.IndexOf("Projectile", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  tn.IndexOf("Proyectile", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!includeProjectiles && isProj) continue;
                    if (onlyPlayer && !GameBridge.IsPlayerEntity(e)) continue;
                    if (!string.IsNullOrEmpty(typeContains) && tn.IndexOf(typeContains, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (movableType != null && !GameBridge.HasComponent(e, movableType)) continue;
                    matched.Add(e);
                }
                if (hasNear)
                {
                    matched.Sort((a, b) =>
                    {
                        double dax = a.Position.X - nearX;
                        double day = a.Position.Y - nearY;
                        double dbx = b.Position.X - nearX;
                        double dby = b.Position.Y - nearY;
                        int cmp = (dax * dax + day * day).CompareTo(dbx * dbx + dby * dby);
                        return cmp != 0 ? cmp : a.ID.CompareTo(b.ID);
                    });
                }
                else
                {
                    matched.Sort((a, b) => a.ID.CompareTo(b.ID));
                }

                int count = 0;
                foreach (var e in matched)
                {
                    if (count++ >= limit) break;
                    list.Add(new Dictionary<string, object>
                    {
                        // IDs are 64-bit and exceed JS safe-integer range → always render as strings.
                        ["id"] = e.ID.ToString(CultureInfo.InvariantCulture),
                        ["type"] = e.GetType().Name,
                        ["x"] = Math.Round(e.Position.X, 2),
                        ["y"] = Math.Round(e.Position.Y, 2),
                        ["hp"] = GameBridge.GetLifeValue(e),
                        ["player"] = GameBridge.IsPlayerEntity(e),
                        ["owner"] = Sync.FactionOwnershipTracker.GetOwner(e.ID),
                        ["movable"] = GameBridge.HasComponent(e, GameBridge.TypeCMovable),
                        ["enabled"] = GameBridge.IsEntityEnabled(e)
                    });
                }
            }

            return new Dictionary<string, object> { ["count"] = list.Count, ["entities"] = list };
        }

        private static object MoveUnits(Dictionary<string, object> args)
        {
            ulong[] ids = GetULongArray(args, "ids");
            if (ids.Length == 0) throw new ArgumentException("ids is required");
            float x = GetFloat(args, "x");
            float y = GetFloat(args, "y");

            Type travelType = GameBridge.GameAssembly?.GetType("ZX.Commands.Travel");
            object travel = travelType != null ? GameBridge.GetCommandGeneric(travelType) : null;
            if (travel == null) throw new InvalidOperationException("Travel command singleton unresolved");

            var cmd = new NetCommand
            {
                Type = NetCommandType.GroupMoveOrPatrol,
                PlayerId = CommandInterceptor.LocalPlayerId,
                CommandId = GameBridge.GetCommandId(travel),
                ExecutorEntityIds = ids,
                TargetPosition = new PointF(x, y),
                IsShiftQueued = GetBool(args, "shift", false)
            };
            CommandInterceptor.Dispatch(cmd);
            return new Dictionary<string, object> { ["dispatched"] = true, ["command"] = cmd.ToString() };
        }

        private static object PlaceBuilding(Dictionary<string, object> args)
        {
            string typeName = GetStr(args, "buildingType") ?? "ZX.Entities.TentHouse";
            float x = GetFloat(args, "x");
            float y = GetFloat(args, "y");
            float w = GetFloat(args, "sizeW", 0f);
            float h = GetFloat(args, "sizeH", 0f);
            if (w <= 0f || h <= 0f)
            {
                Type btSize = GameBridge.GameAssembly?.GetType(typeName);
                DXEntity tmplSize = btSize != null ? (DXGame.Current?.GetEntityFromType(btSize) as DXEntity) : null;
                if (tmplSize != null && tmplSize.CellSize.Width > 0 && tmplSize.CellSize.Height > 0)
                {
                    if (w <= 0f) w = tmplSize.CellSize.Width;
                    if (h <= 0f) h = tmplSize.CellSize.Height;
                }
                else
                {
                    if (w <= 0f) w = 1f;
                    if (h <= 0f) h = 1f;
                }
            }

            ulong builderId = GetULong(args, "builderId", 0);
            var ids = builderId != 0UL ? new[] { builderId } : Array.Empty<ulong>();

            var cmd = new NetCommand
            {
                Type = NetCommandType.PlaceBuilding,
                PlayerId = CommandInterceptor.LocalPlayerId,
                BuildingTypeName = typeName,
                ExecutorEntityIds = ids,
                TargetPosition = new PointF(x, y),
                TargetSize = new SizeF(w, h),
                TargetOrigin = new PointF(x, y),
                IsBonusBuilding = GetBool(args, "isBonus", false),
                InstantBuild = GetBool(args, "instant", false),
                IsShiftQueued = GetBool(args, "shift", false)
            };
            CommandInterceptor.Dispatch(cmd);
            return new Dictionary<string, object> { ["dispatched"] = true, ["command"] = cmd.ToString() };
        }

        private static object TrainUnit(Dictionary<string, object> args)
        {
            ulong barracksId = GetULong(args, "barracksId", 0);
            if (barracksId == 0UL) throw new ArgumentException("barracksId is required");
            string unitType = GetStr(args, "unitType") ?? "ZX.Entities.Ranger";

            Type ut = GameBridge.GameAssembly?.GetType(unitType);
            if (ut == null) throw new ArgumentException($"unknown unit type '{unitType}'");

            object trainCmd = GameBridge.GetTrainCommandForType(ut);
            if (trainCmd == null) throw new InvalidOperationException($"no Train command for '{unitType}'");

            DXEntity barracksEnt = DXGame.Current?.GetEntityByID(barracksId);
            if (barracksEnt == null || barracksEnt.Disposed || !GameBridge.CanExecuteCommandOnEntity(trainCmd, barracksEnt))
                return new Dictionary<string, object> { ["dispatched"] = false, ["reason"] = "cannot_execute" };

            var cmd = new NetCommand
            {
                Type = NetCommandType.ExecuteCommand,
                PlayerId = CommandInterceptor.LocalPlayerId,
                CommandId = GameBridge.GetCommandId(trainCmd),
                ExecutorEntityIds = new[] { barracksId }
            };
            CommandInterceptor.Dispatch(cmd);
            return new Dictionary<string, object> { ["dispatched"] = true, ["command"] = cmd.ToString() };
        }

        private static object CancelCurrent(Dictionary<string, object> args)
        {
            ulong[] ids = GetULongArray(args, "ids");
            if (ids.Length == 0) throw new ArgumentException("ids is required");

            var cmd = new NetCommand { Type = NetCommandType.CancelCurrentOrder, PlayerId = CommandInterceptor.LocalPlayerId, ExecutorEntityIds = ids };
            CommandInterceptor.Dispatch(cmd);
            return new Dictionary<string, object> { ["dispatched"] = true, ["command"] = cmd.ToString() };
        }

        private static object CancelQueued(Dictionary<string, object> args)
        {
            ulong[] ids = GetULongArray(args, "ids");
            if (ids.Length == 0) throw new ArgumentException("ids is required");

            var cmd = new NetCommand
            {
                Type = NetCommandType.CancelQueuedOrder,
                PlayerId = CommandInterceptor.LocalPlayerId,
                ExecutorEntityIds = ids,
                QueueSlotIndex = (byte)GetInt(args, "slot", 0)
            };
            CommandInterceptor.Dispatch(cmd);
            return new Dictionary<string, object> { ["dispatched"] = true, ["command"] = cmd.ToString() };
        }

        private static object SetPaused(Dictionary<string, object> args)
        {
            bool paused = GetBool(args, "paused", true);
            var cmd = new NetCommand { Type = NetCommandType.SetPaused, PlayerId = CommandInterceptor.LocalPlayerId, TargetPausedState = paused };
            CommandInterceptor.Dispatch(cmd);
            return new Dictionary<string, object> { ["dispatched"] = true, ["paused"] = DXGame.Current?.Paused ?? false };
        }

        private static object IssueRawCommand(Dictionary<string, object> args)
        {
            int cmdId = GetInt(args, "commandId", 0);
            if (cmdId == 0)
            {
                string cmdName = GetStr(args, "commandName");
                if (!string.IsNullOrEmpty(cmdName))
                {
                    Type cmdType = GameBridge.FindCommandTypeByName(cmdName);
                    object inst = cmdType != null ? GameBridge.GetCommandInstanceByType(cmdType) : null;
                    if (inst != null)
                        cmdId = GameBridge.GetCommandId(inst);
                    else
                        return new Dictionary<string, object> { ["dispatched"] = false, ["error"] = $"unknown commandName '{cmdName}'" };
                }
            }
            var cmdTypeEnum = (NetCommandType)GetInt(args, "type", 1);
            if (cmdTypeEnum == NetCommandType.ExecuteCommand && cmdId == 0)
                return new Dictionary<string, object> { ["dispatched"] = false, ["error"] = "commandId or commandName required" };
            var cmd = new NetCommand
            {
                Type = cmdTypeEnum,
                PlayerId = (byte)GetInt(args, "playerId", CommandInterceptor.LocalPlayerId),
                CommandId = cmdId,
                BuildingTypeName = GetStr(args, "buildingType") ?? string.Empty,
                ExecutorEntityIds = GetULongArray(args, "ids"),
                TargetEntityId = GetULong(args, "targetEntityId", 0),
                TargetPosition = new PointF(GetFloat(args, "x"), GetFloat(args, "y")),
                TargetSize = new SizeF(GetFloat(args, "sizeW", 0f), GetFloat(args, "sizeH", 0f)),
                TargetOrigin = new PointF(GetFloat(args, "originX"), GetFloat(args, "originY")),
                IsShiftQueued = GetBool(args, "shift", false),
                QueueSlotIndex = (byte)GetInt(args, "slot", 0),
                TargetPausedState = GetBool(args, "paused", false)
            };
            CommandInterceptor.Dispatch(cmd);
            return new Dictionary<string, object> { ["dispatched"] = true, ["command"] = cmd.ToString() };
        }

        private static object TakeScreenshot(Dictionary<string, object> args)
        {
            string tag = GetStr(args, "tag") ?? "manual";
            string path = ScreenshotService.CaptureNow(tag);
            return new Dictionary<string, object>
            {
                ["saved"] = path != null,
                ["path"] = path ?? string.Empty
            };
        }

        private static object GetCamera()
        {
            var c = CameraProbe.Capture();
            float wx = 0f, wy = 0f;
            if (c.Valid)
            {
                var wpt = DXWorldGrid.WorldPointFromScenePoint(new PointF(c.X + c.W / 2f, c.Y + c.H / 2f));
                wx = wpt.X;
                wy = wpt.Y;
            }
            return new Dictionary<string, object>
            {
                ["valid"] = c.Valid,
                ["worldX"] = wx,
                ["worldY"] = wy,
                ["x"] = c.X,
                ["y"] = c.Y,
                ["w"] = c.W,
                ["h"] = c.H,
                ["screenW"] = c.ScreenW,
                ["screenH"] = c.ScreenH,
                ["windowW"] = c.WindowW,
                ["windowH"] = c.WindowH
            };
        }

        private static object SetCamera(Dictionary<string, object> args)
        {
            var scene = DXScene.Current;
            if (scene == null) throw new InvalidOperationException("no active scene");

            RectangleF cur = scene.CameraArea;
            float w = GetFloat(args, "w", cur.Width > 0f ? cur.Width : 0f);
            float h = GetFloat(args, "h", 0f);
            float zoom = GetFloat(args, "zoom", 1f);
            if (zoom > 0f && Math.Abs(zoom - 1f) > 1e-4f) { w /= zoom; h /= zoom; }

            // x/y and entity positions are WORLD-grid coordinates; GameBridge.SetCameraWorld converts
            // them to isometric scene space before centering the camera.
            float wx, wy;
            ulong eid = GetULong(args, "entityId", 0);
            if (eid != 0UL)
            {
                var ent = DXGame.Current?.GetEntityByID(eid);
                if (ent == null) throw new ArgumentException($"entity {eid} not found");
                wx = ent.Position.X; wy = ent.Position.Y;
            }
            else
            {
                var worldCenter = DXWorldGrid.WorldPointFromScenePoint(
                    new PointF(cur.X + cur.Width / 2f, cur.Y + cur.Height / 2f));
                wx = GetFloat(args, "x", worldCenter.X);
                wy = GetFloat(args, "y", worldCenter.Y);
            }

            if (!GameBridge.SetCameraWorld(new PointF(wx, wy), w, h))
                throw new InvalidOperationException("failed to set camera");

            RectangleF applied = scene.CameraArea;
            return new Dictionary<string, object>
            {
                ["worldX"] = wx, ["worldY"] = wy,
                ["x"] = applied.X, ["y"] = applied.Y, ["w"] = applied.Width, ["h"] = applied.Height,
                ["centerX"] = applied.X + applied.Width / 2f,
                ["centerY"] = applied.Y + applied.Height / 2f
            };
        }

        private static object RequestPauseTool(Dictionary<string, object> args)
        {
            bool paused = GetBool(args, "paused", true);
            PauseSyncController.RequestPause(paused);
            return new Dictionary<string, object>
            {
                ["requested"] = paused,
                ["countdownActive"] = PauseSyncController.CountdownActive,
                ["secondsRemaining"] = PauseSyncController.SecondsRemaining,
                ["resumeCountdownEnabled"] = Sync.CoopSessionManager.ResumeCountdownEnabled,
                ["paused"] = DXGame.Current?.Paused ?? false
            };
        }

        private static object SetResumeCountdownTool(Dictionary<string, object> args)
        {
            if (args != null && args.ContainsKey("enabled"))
                Sync.CoopSessionManager.SetResumeCountdownEnabled(GetBool(args, "enabled", true));
            else
                Sync.CoopSessionManager.ToggleResumeCountdown();
            return new Dictionary<string, object>
            {
                ["resumeCountdownEnabled"] = Sync.CoopSessionManager.ResumeCountdownEnabled,
                ["countdownActive"] = PauseSyncController.CountdownActive
            };
        }

        private static object SetAllyAlertsMutedTool(Dictionary<string, object> args)
        {
            if (args != null && args.ContainsKey("muted"))
                LocalPreferencesStore.SetMuteAllyAlerts(GetBool(args, "muted", true));
            else
                LocalPreferencesStore.ToggleMuteAllyAlerts();
            return new Dictionary<string, object>
            {
                ["allyAlertsMuted"] = LocalPreferencesStore.MuteAllyAlerts,
                ["suppressedAllyAttackAlerts"] = LocalPreferencesStore.SuppressedAttackAlerts,
                ["suppressedAllyInfectedAlerts"] = LocalPreferencesStore.SuppressedInfectedAlerts,
                ["suppressedAllyCompletionAlerts"] = LocalPreferencesStore.SuppressedCompletionAlerts,
                ["suppressedAllyDeathVoices"] = LocalPreferencesStore.SuppressedDeathVoices,
                ["suppressedAllyMinimapBlinks"] = LocalPreferencesStore.SuppressedMinimapBlinks
            };
        }

        private static object ListMayors(Dictionary<string, object> args)
        {
            int level = GetInt(args, "level", 0);
            var list = GameBridge.GetMayorList(level);
            return new Dictionary<string, object> { ["count"] = list.Count, ["mayors"] = list };
        }

        private static object SelectMayor(Dictionary<string, object> args)
        {
            string id = GetStr(args, "mayorId");
            if (string.IsNullOrEmpty(id)) throw new ArgumentException("mayorId is required");

            bool forceMayor = GetBool(args, "force", false);
            if (!forceMayor)
            {
                if (!Patches.MayorSyncPatch.IsActiveMayorWindowOpen())
                {
                    return new Dictionary<string, object>
                    {
                        ["dispatched"] = false,
                        ["error"] = "no active mayor modal open",
                        ["mayorId"] = id
                    };
                }
                var offeredIds = Patches.MayorSyncPatch.GetActiveOfferedMayorIds();
                if (offeredIds == null || offeredIds.Count == 0)
                {
                    return new Dictionary<string, object>
                    {
                        ["dispatched"] = false,
                        ["error"] = "active offered mayor ids unresolved",
                        ["mayorId"] = id
                    };
                }
                if (!offeredIds.Contains(id))
                {
                    return new Dictionary<string, object>
                    {
                        ["dispatched"] = false,
                        ["error"] = "mayorId not in active offered candidates",
                        ["mayorId"] = id
                    };
                }
            }

            int curTick = DXGame.Current?.IAIterationInt ?? 0;
            int currentCount = GameBridge.GetLevelCollectionCount("MayorStates");
            int nextTier = Math.Min(4, Math.Max(1, currentCount + 1));
            if (CommandInterceptor.IsInterceptionEnabled
                && !Patches.MayorSyncPatch.TryBeginLocalMayorDispatch(nextTier, curTick))
            {
                return new Dictionary<string, object>
                {
                    ["dispatched"] = false,
                    ["duplicateSuppressed"] = true,
                    ["mayorId"] = id,
                    ["mayorCount"] = currentCount
                };
            }

            var cmd = new NetCommand { Type = NetCommandType.MayorVoteOrSelect, PlayerId = CommandInterceptor.LocalPlayerId, MayorId = id };
            CommandInterceptor.Dispatch(cmd);
            return new Dictionary<string, object>
            {
                ["dispatched"] = true,
                ["mayorId"] = id,
                ["mayorCount"] = currentCount
            };
        }

        private static object SetGameSpeed(Dictionary<string, object> args)
        {
            float speed = GetFloat(args, "speed", 1f);
            float maxSpeed = TestHarnessConfig.HeadlessNoRender ? 60f : 20f;
            speed = Math.Max(0f, Math.Min(maxSpeed, speed));
            var cmd = new NetCommand { Type = NetCommandType.SetGameSpeed, PlayerId = CommandInterceptor.LocalPlayerId, GameSpeed = speed };
            CommandInterceptor.Dispatch(cmd);
            return new Dictionary<string, object>
            {
                ["dispatched"] = true,
                ["gameSpeed"] = DXGame.Current?.GameSpeed ?? 0
            };
        }

        private static object RevealMap(Dictionary<string, object> args)
        {
            bool reveal = GetBool(args, "enabled", true);
            bool ok = GameBridge.RevealAll(reveal);
            return new Dictionary<string, object>
            {
                ["reveal"] = reveal,
                ["applied"] = ok
            };
        }

        private static void AttachScreenshot(string tool, Dictionary<string, object> args, object result)
        {
            if (!(result is Dictionary<string, object> dict)) return;
            if (!TestHarnessConfig.AutoShot) return;
            if (!GetBool(args, "screenshot", true)) return; // per-call opt-out
            if (!IsMutatingTool(tool)) return;

            // Deferred capture: the file appears a couple of frames after the operation is applied.
            dict["screenshot"] = ScreenshotService.RequestAfterFrames(tool);
        }

        private static bool IsMutatingTool(string tool)
        {
            switch ((tool ?? string.Empty).ToLowerInvariant())
            {
                case "move_units":
                case "place_building":
                case "force_place_building":
                case "train_unit":
                case "cancel_current_order":
                case "cancel_queued_order":
                case "set_paused":
                case "set_game_speed":
                case "request_pause":
                case "mayor_select":
                case "issue_command":
                case "set_camera":
                case "reveal_map":
                    return true;
                default:
                    return false;
            }
        }

        private static object GetLobbyState()
        {
            var peers = new List<Dictionary<string, object>>();
            foreach (var p in Sync.CoopSessionManager.GetEffectivePeers())
            {
                peers.Add(new Dictionary<string, object>
                {
                    ["id"] = p.PlayerId,
                    ["factionSlot"] = p.EffectiveFactionSlot,
                    ["name"] = p.PlayerName,
                    ["ready"] = p.IsReady
                });
            }

            var peerLinks = new List<Dictionary<string, object>>();
            foreach (var link in Sync.CoopSessionManager.GetRoomPeerConnectionSnapshots())
            {
                peerLinks.Add(new Dictionary<string, object>
                {
                    ["playerId"] = link.PlayerId,
                    ["playerName"] = link.PlayerName,
                    ["pathSummary"] = link.PathSummary,
                    ["rawRttMs"] = Math.Round(link.RawRttMs, 1),
                    ["estimatedActualDelayMs"] = Math.Round(link.EstimatedActualDelayMs, 1)
                });
            }

            return new Dictionary<string, object>
            {
                ["onMainMenu"] = GameBridge.IsOnMainMenu(),
                ["mainMenuReady"] = GameBridge.IsMainMenuReadyForInput(),
                ["inLevel"] = GameBridge.CurrentLevelState != null,
                ["inCampaignHub"] = GameBridge.IsInCampaignHub,
                ["campaignHubSection"] = GameBridge.GetCampaignHubSection(),
                ["campaignHubConfig"] = BuildCampaignHubConfigDict(),
                ["hostInCutscene"] = Sync.CampaignHubSyncManager.HostInCutscene,
                ["clientAwaitingReturn"] = Sync.CampaignHubSyncManager.ClientAwaitingHostReturnFromMission,
                ["loading"] = GameBridge.IsGameLoading(),
                ["anyModalOpen"] = GameBridge.IsAnyModalOpen(),
                ["modalHasEditBox"] = DXVision.GUI.DXModalScreen.IsInModal && HasModalEditBox(DXVision.GUI.DXModalScreen.CurrentModalObject),
                ["lobbyWindowOpen"] = CoopLobbyWindow.IsOpen,
                ["sessionActive"] = Sync.CoopSessionManager.IsSessionActive,
                ["isHost"] = Sync.CoopSessionManager.Transport?.IsHost ?? false,
                ["localPlayerId"] = Sync.CoopSessionManager.Transport?.LocalPlayerId ?? 0,
                ["localFactionSlot"] = Patches.CommandInterceptor.LocalPlayerId,
                ["hasDisconnectAlert"] = Sync.CoopSessionManager.HasDisconnectAlert,
                ["disconnectAlertSlot"] = Sync.CoopSessionManager.DisconnectAlertSlot,
                ["disconnectAlertName"] = Sync.CoopSessionManager.DisconnectAlertPlayerName,
                ["disconnectAlertVisible"] = UI.DisconnectNoticeOverlay.IsVisible,
                ["roomPhase"] = Sync.CoopSessionManager.RoomPhase.ToString(),
                ["settingsLocked"] = Sync.CoopSessionManager.AreLobbySettingsLocked,
                ["canStart"] = Sync.CoopSessionManager.CanHostStartGame,
                ["canAttemptStart"] = Sync.CoopSessionManager.CanHostAttemptStart,
                ["handshakeVersionTag"] = ModInfo.HandshakeVersionTag,
                ["hasVersionMismatch"] = Sync.CoopSessionManager.HasVersionMismatch,
                ["versionMismatchSummary"] = Sync.CoopSessionManager.VersionMismatchSummary ?? "",
                ["hasExternalModsConflict"] = Sync.CoopSessionManager.HasLocalExternalModsConflict,
                ["hasUnconfirmedSyncMods"] = Sync.CoopSessionManager.HasUnconfirmedSyncAffectingMods,
                ["hasConfirmedSyncMods"] = Sync.CoopSessionManager.HasConfirmedSyncAffectingMods,
                ["externalModsSummary"] = Sync.CoopSessionManager.LocalExternalModsSummary ?? "",
                ["externalModsWarningDetail"] = Sync.CoopSessionManager.LocalExternalModsWarningDetail ?? "",
                ["highestExternalModRiskTier"] = Sync.CoopSessionManager.HighestLocalExternalModRiskTier.ToString(),
                ["roomRisk"] = BuildRoomRiskDto(),
                ["balancePreset"] = Sync.CoopSessionManager.BalancePreset.ToString(),
                ["effectiveBalancePreset"] = Patches.MultiWaveSwarmContext.ResolveEffectiveBalancePreset().ToString(),
                ["isModCreatedLevel"] = Sync.FactionOwnershipTracker.IsModCreatedLevel,
                ["coopGameMode"] = Sync.CoopSessionManager.GameMode.ToString(),
                ["defeatRule"] = Sync.CoopSessionManager.DefeatRule.ToString(),
                ["spawnMode"] = Sync.CoopSessionManager.SpawnMode.ToString(),
                ["experimentalPhysicsOverride"] = Sync.CoopSessionManager.ExperimentalPhysicsOverride,
                ["experimentalParallelLogic"] = Sync.CoopSessionManager.ExperimentalParallelLogic,
                ["detPhysicsActive"] = Determinism.DeterministicPhysics.DeterministicPhysicsWorld.IsActive,
                ["sessionSeed"] = Sync.CoopSessionManager.CurrentSessionSeed,
                ["survivalGenBusy"] = GameBridge.SurvivalGenInProgress,
                ["survivalGenOk"] = GameBridge.SurvivalGenLastOk,
                ["survivalGenError"] = GameBridge.SurvivalGenLastError ?? "",
                ["isLocalLoopback"] = Sync.CoopSessionManager.IsLocalLoopbackSession,
                ["discoveredRoomCount"] = UI.CoopLobbyWindow.GetLastDiscoverySnapshot()?.Rooms?.Count ?? 0,
                ["chaosEnabled"] = Sync.CoopSessionManager.LocalChaosEnabled,
                ["chaosLatencyMs"] = Sync.CoopSessionManager.LocalChaosLatencyMs,
                ["chaosJitterMs"] = Sync.CoopSessionManager.LocalChaosJitterMs,
                ["chaosLossRate"] = Sync.CoopSessionManager.LocalChaosLossRate,
                ["smoothedRttMs"] = Sync.CoopSessionManager.CurrentSmoothedRttMs,
                ["inputDelayTicks"] = Sync.CoopSessionManager.InputDelayTicks,
                ["peerLinks"] = peerLinks,
                ["peers"] = peers
            };
        }

        private static Dictionary<string, object> BuildRoomRiskDto()
        {
            var r = Sync.CoopSessionManager.GetRoomSyncRiskReport();
            var envs = Sync.CoopSessionManager.GetPeerEnvProfilesSnapshot();
            var peerEnvList = new List<Dictionary<string, object>>();
            foreach (var kv in envs)
            {
                peerEnvList.Add(new Dictionary<string, object>
                {
                    ["playerId"] = kv.Key,
                    ["platform"] = kv.Value.PlatformKind.ToString(),
                    ["fma3"] = kv.Value.Fma3Enabled,
                    ["modLoader"] = kv.Value.IsModLoader,
                    ["hasTierB"] = kv.Value.HasTierBMod,
                    ["hasTierC"] = kv.Value.HasTierCMod,
                    ["coreMathHash"] = $"0x{kv.Value.CoreMathHash:X16}",
                    ["transMathHash"] = $"0x{kv.Value.TransMathHash:X16}",
                    ["tag"] = kv.Value.FormatShortTag()
                });
            }
            return new Dictionary<string, object>
            {
                ["level"] = r.Level.ToString(),
                ["badge"] = r.LevelBadge ?? "",
                ["headline"] = r.Headline ?? "",
                ["summary"] = r.CompactSummary ?? "",
                ["bannerNotice"] = r.BannerNotice ?? "",
                ["fullDetail"] = r.FullDetailText ?? "",
                ["hasCrossPlatform"] = r.HasCrossPlatform,
                ["hasCoreMathMismatch"] = r.HasCoreMathMismatch,
                ["hasTransMathMismatch"] = r.HasTransMathMismatch,
                ["hasTierBMod"] = r.HasTierBMod,
                ["hasTierCMod"] = r.HasTierCMod,
                ["peerEnvs"] = peerEnvList
            };
        }

        private static object RunLobbyAction(Dictionary<string, object> args)
        {
            string act = GetStr(args, "action") ?? "";
            switch (act.ToLowerInvariant())
            {
                case "close_top_modal":
                    var modal = DXVision.GUI.DXModalScreen.CurrentModalObject;
                    if (modal != null) GameBridge.CloseZXWindow(modal);
                    return new Dictionary<string, object> { ["ok"] = modal != null };
                case "refresh_ext_mods":
                    Sync.CoopSessionManager.RefreshLocalExternalModsConflict();
                    return new Dictionary<string, object>
                    {
                        ["ok"] = true,
                        ["handshakeVersionTag"] = ModInfo.HandshakeVersionTag,
                        ["hasConflict"] = Sync.CoopSessionManager.HasLocalExternalModsConflict,
                        ["hasUnconfirmed"] = Sync.CoopSessionManager.HasUnconfirmedSyncAffectingMods
                    };
                case "confirm_ext_mods":
                    Sync.CoopSessionManager.ConfirmLocalExternalSyncModsForSession();
                    return new Dictionary<string, object>
                    {
                        ["ok"] = true,
                        ["confirmed"] = Sync.CoopSessionManager.HasConfirmedSyncAffectingMods,
                        ["hasUnconfirmed"] = Sync.CoopSessionManager.HasUnconfirmedSyncAffectingMods
                    };
                case "show_risk_details":
                    return new Dictionary<string, object>
                    {
                        ["ok"] = UI.CoopLobbyWindow.InvokeTestAction("show_risk_details")
                    };
                case "toggle_exp_physics":
                case "toggle_physics_override":
                    return new Dictionary<string, object>
                    {
                        ["ok"] = UI.CoopLobbyWindow.InvokeTestAction("toggle_physics_override"),
                        ["experimentalPhysicsOverride"] = Sync.CoopSessionManager.ExperimentalPhysicsOverride
                    };
                case "toggle_parallel_logic":
                    return new Dictionary<string, object>
                    {
                        ["ok"] = UI.CoopLobbyWindow.InvokeTestAction("toggle_parallel_logic"),
                        ["experimentalParallelLogic"] = Sync.CoopSessionManager.ExperimentalParallelLogic
                    };
                case "disconnect_pause":
                    Sync.CoopSessionManager.TogglePauseForDisconnectWait();
                    return new Dictionary<string, object>
                    {
                        ["ok"] = true,
                        ["paused"] = Determinism.LockstepClock.PausedBySession || (DXGame.Current?.Paused ?? false)
                    };
                case "disconnect_save_exit":
                    return new Dictionary<string, object>
                    {
                        ["ok"] = Sync.CoopSessionManager.HostSaveAndExitFromAlert(GetStr(args, "saveName"))
                    };
                case "disconnect_dismiss":
                    Sync.CoopSessionManager.DismissDisconnectAlert();
                    return new Dictionary<string, object> { ["ok"] = true };
                case "test_select":
                    return SelectEntitiesTool(args);
                case "ui_place_building":
                {
                    string bTypeName = GetStr(args, "buildingType") ?? "ZX.Entities.TentHouse";
                    Type bType = GameBridge.GameAssembly?.GetType(bTypeName);
                    ulong builderId = GetULong(args, "builderId", 0);
                    DXEntity builder = builderId != 0UL ? DXGame.Current?.GetEntityByID(builderId) : null;
                    if (builder == null)
                    {
                        builder = Sync.CoopSessionManager.IsMultiFactionActive
                            ? Sync.FactionOwnershipTracker.GetPrimaryCommandCenterForPlayer(Patches.CommandInterceptor.LocalPlayerId)
                            : GameBridge.GetCommandCenterEntity() as DXEntity;
                    }
                    float x = GetFloat(args, "x", 0f);
                    float y = GetFloat(args, "y", 0f);
                    float sw = GetFloat(args, "sizeW", 2f);
                    float sh = GetFloat(args, "sizeH", 2f);
                    object buildCmd = bType != null ? GameBridge.GetBuildCommandForType(bType) : null;
                    if (bType == null || buildCmd == null || builder == null)
                    {
                        return new Dictionary<string, object>
                        {
                            ["ok"] = false,
                            ["error"] = "missing buildCmd or builder"
                        };
                    }
                    // Route through real Build.#=zfmgzkuw= with IsReplayingCommand == false so Patch_ZXCommand_Execute
                    // runs the exact local player interception, ghost creation, cost pre-deduction, and NetCommand dispatch.
                    object target = GameBridge.CreateCommandTarget(
                        new PointF(x, y),
                        new SizeF(sw, sh),
                        new PointF(x - sw * 0.5f, y - sh * 0.5f),
                        0UL);
                    GameBridge.ExecuteCommandOnEntity(buildCmd, builder, target);
                    return new Dictionary<string, object>
                    {
                        ["ok"] = true,
                        ["pendingGhosts"] = AllyOverlayRenderer.PendingBuildGhostCount,
                        ["tick"] = CurrentTick()
                    };
                }
                case "ui_cancel_building":
                {
                    ulong eid = GetULong(args, "entityId", 0);
                    DXEntity ent = eid != 0UL ? DXGame.Current?.GetEntityByID(eid) : null;
                    Type tUndo = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_UndoBuilding);
                    object undoCmd = tUndo != null ? GameBridge.GetCommandGeneric(tUndo) : null;
                    if (ent == null || ent.Disposed || undoCmd == null)
                    {
                        return new Dictionary<string, object>
                        {
                            ["ok"] = false,
                            ["error"] = "entity or UndoBuilding command missing",
                            ["pendingGhosts"] = AllyOverlayRenderer.PendingBuildGhostCount
                        };
                    }
                    bool canSelect = Sync.FactionOwnershipTracker.CanLocalPlayerSelect(ent);
                    bool canControl = Sync.FactionOwnershipTracker.CanPlayerControl(Patches.CommandInterceptor.LocalPlayerId, ent);
                    bool canExecUndo = GameBridge.CanExecuteCommandOnEntity(undoCmd, ent);
                    float sceneOpacity = ent.SceneObject != null ? ent.SceneObject.Opacity : -1f;
                    bool pixelPickMatched = false;
                    if (ent.SceneObject != null && DXScene.Current != null)
                    {
                        Rectangle rPx = Rectangle.Round(ent.SceneObject.PixelArea);
                        Point centerPx = new Point(rPx.X + rPx.Width / 2, rPx.Y + rPx.Height / 2);
                        var hits = DXScene.Current.VisibleObjectsFromPixel(centerPx);
                        if (hits != null)
                        {
                            for (int i = 0; i < hits.Count; i++)
                            {
                                var h = hits[i];
                                if (h == null) continue;
                                if (ReferenceEquals(h.Entity, ent)
                                    || ReferenceEquals(h.Tag, ent)
                                    || (h.Parent != null && ReferenceEquals(h.Parent.Entity, ent) && h.Parent.Opacity > 0.3f))
                                {
                                    pixelPickMatched = true;
                                    break;
                                }
                            }
                        }
                    }

                    bool dispatched = false;
                    if (canSelect && canControl && canExecUndo)
                    {
                        GameBridge.SelectOnlyEntity(ent);
                        object emptyTarget = GameBridge.CreateCommandTarget(PointF.Empty, SizeF.Empty, PointF.Empty, 0UL);
                        GameBridge.ExecuteCommandOnEntity(undoCmd, ent, emptyTarget);
                        dispatched = true;
                    }
                    return new Dictionary<string, object>
                    {
                        ["ok"] = dispatched,
                        ["canSelect"] = canSelect,
                        ["canControl"] = canControl,
                        ["canExecUndo"] = canExecUndo,
                        ["sceneOpacity"] = sceneOpacity,
                        ["pixelPickMatched"] = pixelPickMatched,
                        ["pendingGhosts"] = AllyOverlayRenderer.PendingBuildGhostCount
                    };
                }
                case "pending_ghosts":
                {
                    return new Dictionary<string, object>
                    {
                        ["count"] = AllyOverlayRenderer.PendingBuildGhostCount
                    };
                }
                case "test_kill_entity":
                {
                    ulong eid = GetULong(args, "entityId", 0);
                    var ent = eid != 0UL ? DXGame.Current?.GetEntityByID(eid) : null;
                    bool killed = ent != null && GameBridge.TryCorrectLife(ent, 0, forceKill: true);
                    return new Dictionary<string, object> { ["ok"] = killed };
                }
                case "test_infect_entity":
                {
                    ulong eid = GetULong(args, "entityId", 0);
                    var ent = eid != 0UL ? DXGame.Current?.GetEntityByID(eid) : null;
                    if (ent != null
                        && Sync.CoopSessionManager.IsMultiFactionActive
                        && Sync.CoopSessionManager.IsSessionActive
                        && Sync.CoopSessionManager.IsInSyncedLevel
                        && Sync.CoopSessionManager.Transport != null
                        && Sync.CoopSessionManager.Transport.IsHost
                        && Sync.CoopSessionManager.DefeatRule == Sync.MultiFactionDefeatRule.AllBasesLost
                        && GameBridge.IsCommandCenter(ent)
                        && GameBridge.GetAllCommandCenters(aliveOnly: true).Count > 1)
                    {
                        Sync.CoopSessionManager.DispatchHostCommandCenterStateSync(ent.ID, 1);
                        return new Dictionary<string, object>
                        {
                            ["ok"] = true,
                            ["scheduled"] = true,
                            ["isInfected"] = GameBridge.IsBuildingInfected(ent),
                            ["aliveCommandCenters"] = Sync.FactionOwnershipTracker.CountAliveCommandCenters()
                        };
                    }
                    bool infected = ent != null && GameBridge.TryInfectBuildingForTest(ent);
                    return new Dictionary<string, object>
                    {
                        ["ok"] = infected,
                        ["isInfected"] = ent != null && GameBridge.IsBuildingInfected(ent),
                        ["aliveCommandCenters"] = Sync.FactionOwnershipTracker.CountAliveCommandCenters()
                    };
                }
                case "inspect_entity":
                {
                    ulong eid = GetULong(args, "entityId", 0);
                    var ent = eid != 0UL ? DXGame.Current?.GetEntityByID(eid) : null;
                    return GameBridge.InspectEntityCommandsDiagnostic(ent);
                }
                case "request_resync":
                {
                    bool okResync = Sync.CoopSessionManager.RequestManualResync();
                    return new Dictionary<string, object> { ["ok"] = okResync };
                }
                case "test_make_neutral_joinable":
                {
                    ulong eid = GetULong(args, "entityId", 0);
                    var ent = eid != 0UL ? DXGame.Current?.GetEntityByID(eid) : null;
                    Type tNj = GameBridge.GameAssembly?.GetType("ZX.Components.CNeutralJoinable");
                    if (ent == null || tNj == null)
                        return new Dictionary<string, object> { ["ok"] = false };
                    Sync.FactionOwnershipTracker.RemoveEntity(ent.ID);
                    GameBridge.SetEntityTeamAndRelation(ent, ZX.ZXTeamType.NeutralJoinable, ZX.ZXRelationshipType.Neutral);
                    if (!GameBridge.HasComponent(ent, tNj))
                    {
                        var comp = Activator.CreateInstance(tNj) as DXComponent;
                        if (comp != null) ent.AddComponent(comp);
                    }
                    if (Sync.FactionContextManager.IsInitialized)
                        Sync.FactionContextManager.RecalculateAllFactions();
                    return new Dictionary<string, object> { ["ok"] = true, ["owner"] = (int)Sync.FactionOwnershipTracker.GetOwner(ent.ID) };
                }
                case "test_swarm_audit":
                {
                    bool triggerLive = GetBool(args, "triggerLive", false);
                    bool fullSchedule = GetBool(args, "fullSchedule", false);
                    return Patches.MultiWaveSwarmContext.RunSwarmAudit(triggerLive, fullSchedule);
                }
                case "confirm_modal":
                {
                    var topModal = DXVision.GUI.DXModalScreen.CurrentModalObject;
                    bool hasEdit = HasModalEditBox(topModal);
                    string inputText = GetStr(args, "inputText");
                    if (!string.IsNullOrEmpty(inputText) && topModal != null)
                        SetModalEditBoxText(topModal, inputText);

                    DXVision.GUI.DXButton confirmBtn = FindRightmostEnabledButton(topModal);
                    ModLogger.Info($"[ControlServer] confirm_modal: topModal={topModal?.GetType().Name ?? "null"} hasEdit={hasEdit} inputText='{inputText ?? ""}' btn={(confirmBtn != null ? confirmBtn.X + "," + confirmBtn.Y : "null")}");
                    if (confirmBtn != null)
                    {
                        confirmBtn.Activate();
                        return new Dictionary<string, object> { ["ok"] = true, ["hasEdit"] = hasEdit, ["x"] = confirmBtn.X, ["y"] = confirmBtn.Y };
                    }
                    return new Dictionary<string, object> { ["ok"] = false, ["error"] = "no enabled confirm button found on modal" };
                }
                case "kick_fade":
                    GameBridge.KickLoadingFade(700.0);
                    return new Dictionary<string, object> { ["ok"] = true };
                case "return_to_menu":
                    bool r = GameBridge.ReturnToMainMenu();
                    return new Dictionary<string, object> { ["ok"] = r };
                case "trigger_game_end":
                    bool won = GetBool(args, "won", false);
                    bool endOk = GameBridge.TriggerGameEnd(won);
                    return new Dictionary<string, object> { ["ok"] = endOk, ["won"] = won, ["endStatus"] = GameBridge.GetLevelEndStatus() };
                case "trigger_mayor_popup":
                    bool popOk = GameBridge.TriggerMayorPopup();
                    return new Dictionary<string, object> { ["ok"] = popOk, ["inModal"] = DXVision.GUI.DXModalScreen.IsInModal };
                case "show_selected_mayors":
                    bool smOk = GameBridge.TriggerSelectedMayorsWindow();
                    return new Dictionary<string, object> { ["ok"] = smOk, ["inModal"] = DXVision.GUI.DXModalScreen.IsInModal };
                case "load_save":
                    if (!Sync.CoopSessionManager.CanHostStartGame)
                        return new Dictionary<string, object> { ["ok"] = false, ["error"] = "cannot start before clients are ready" };
                    string save = GetStr(args, "save") ?? "1_Backup";
                    ModLogger.InfoImmediate($"[ControlServer] load_save('{save}') requested (inModal={DXVision.GUI.DXModalScreen.IsInModal}, lobbyOpen={CoopLobbyWindow.IsOpen}).");
                    CoopLobbyWindow.ForceHideWithoutStopping();
                    DXVision.GUI.DXModalScreen.CloseAll();
                    Sync.CoopSessionManager.SetHostLaunchIntent(Sync.HostLaunchKind.LoadSave);
                    Sync.CoopSessionManager.SetHostRoomPhase(Sync.LobbyRoomPhase.HostLoadingLevel, "房主正在加载存档...");
                    GameBridge.PrepareForProgrammaticLoad();
                    GameBridge.LoadSaveFileAndEnter(save);
                    Sync.CoopSessionManager.NotifyExternalLoadStarted();
                    GameBridge.KickLoadingFade(700.0);
                    return new Dictionary<string, object> { ["ok"] = true, ["save"] = save };
                case "probe":
                    var res = Networking.LocalTcpLoopbackTransport.ProbeLocalHost();
                    return new Dictionary<string, object>
                    {
                        ["online"] = res.IsOnline,
                        ["players"] = res.PlayerCount,
                        ["max"] = res.MaxPlayers,
                        ["phase"] = res.RoomPhase,
                        ["hostName"] = res.HostName
                    };
                case "discover_rooms":
                {
                    var disc = Networking.LanRoomDiscovery.DiscoverRooms();
                    var list = new List<Dictionary<string, object>>();
                    for (int i = 0; i < disc.Rooms.Count; i++)
                    {
                        var rm = disc.Rooms[i];
                        list.Add(new Dictionary<string, object>
                        {
                            ["source"] = rm.Source.ToString(),
                            ["target"] = rm.ConnectTarget,
                            ["hostName"] = rm.HostName,
                            ["players"] = rm.PlayerCount,
                            ["max"] = rm.MaxPlayers,
                            ["phase"] = rm.RoomPhase,
                            ["gameMode"] = rm.GameMode,
                            ["isLanMode"] = rm.IsLanMode,
                            ["versionMatched"] = rm.VersionMatched,
                            ["joinable"] = rm.IsJoinable,
                            ["rttMs"] = Math.Round(rm.RttMs, 1)
                        });
                    }
                    return new Dictionary<string, object>
                    {
                        ["ok"] = true,
                        ["count"] = list.Count,
                        ["savedProbed"] = disc.SavedEndpointsProbed,
                        ["elapsedMs"] = Math.Round(disc.ElapsedMs, 1),
                        ["rooms"] = list
                    };
                }
                case "set_chaos":
                    Sync.CoopSessionManager.SetLocalChaosSettings(
                        GetBool(args, "enabled", Sync.CoopSessionManager.LocalChaosEnabled),
                        GetInt(args, "latencyMs", Sync.CoopSessionManager.LocalChaosLatencyMs),
                        GetInt(args, "jitterMs", Sync.CoopSessionManager.LocalChaosJitterMs),
                        GetFloat(args, "lossRate", (float)Sync.CoopSessionManager.LocalChaosLossRate));
                    return new Dictionary<string, object>
                    {
                        ["ok"] = true,
                        ["enabled"] = Sync.CoopSessionManager.LocalChaosEnabled,
                        ["latencyMs"] = Sync.CoopSessionManager.LocalChaosLatencyMs,
                        ["jitterMs"] = Sync.CoopSessionManager.LocalChaosJitterMs,
                        ["lossRate"] = Sync.CoopSessionManager.LocalChaosLossRate
                    };
                case "bonus_slots":
                    return GetBonusSlotsInfo();
                case "invoke_bonus_slot":
                    return InvokeBonusSlot(args);
                default:
                    bool ok = CoopLobbyWindow.InvokeTestAction(act);
                    return new Dictionary<string, object> { ["ok"] = ok, ["action"] = act };
            }
        }

        private static object StartSurvivalGen(Dictionary<string, object> args)
        {
            int seed = GetInt(args, "seed", 12345);
            string theme = GetStr(args, "theme") ?? "BR";
            float factorPop = GetFloat(args, "factorPop", 1.0f);
            float factorDuration = GetFloat(args, "factorDuration", 1.0f);
            string mode = (GetStr(args, "mode") ?? "vanilla").ToLowerInvariant();

            Sync.CoopBalancePreset preset = Sync.CoopBalancePreset.Vanilla;
            int playerCount = 1;
            bool? multiFaction = args != null && args.ContainsKey("multiFaction") ? (bool?)GetBool(args, "multiFaction", false) : null;
            if (mode == "coop2p")
            {
                preset = Sync.CoopBalancePreset.Balanced;
                playerCount = 2;
            }
            else if (mode == "coop3p")
            {
                preset = Sync.CoopBalancePreset.Balanced;
                playerCount = 3;
            }
            else if (mode == "coop2p_plus")
            {
                preset = Sync.CoopBalancePreset.BalancedPlus;
                playerCount = 2;
            }
            else if (mode == "coop3p_plus")
            {
                preset = Sync.CoopBalancePreset.BalancedPlus;
                playerCount = 3;
            }
            else if (mode == "mf2p")
            {
                preset = Sync.CoopBalancePreset.Balanced;
                playerCount = 2;
                multiFaction = true;
            }
            else if (mode == "mf3p")
            {
                preset = Sync.CoopBalancePreset.Balanced;
                playerCount = 3;
                multiFaction = true;
            }
            else if (mode == "mf2p_plus")
            {
                preset = Sync.CoopBalancePreset.BalancedPlus;
                playerCount = 2;
                multiFaction = true;
            }
            else if (mode == "mf3p_plus")
            {
                preset = Sync.CoopBalancePreset.BalancedPlus;
                playerCount = 3;
                multiFaction = true;
            }
            else if (mode == "mf2p_vanilla")
            {
                preset = Sync.CoopBalancePreset.Vanilla;
                playerCount = 2;
                multiFaction = true;
            }
            else if (mode == "mf3p_vanilla")
            {
                preset = Sync.CoopBalancePreset.Vanilla;
                playerCount = 3;
                multiFaction = true;
            }

            string rawPreset = GetStr(args, "balancePreset");
            if (!string.IsNullOrEmpty(rawPreset))
            {
                if (string.Equals(rawPreset, "BalancedPlus", StringComparison.OrdinalIgnoreCase) || string.Equals(rawPreset, "plus", StringComparison.OrdinalIgnoreCase))
                    preset = Sync.CoopBalancePreset.BalancedPlus;
                else if (string.Equals(rawPreset, "Vanilla", StringComparison.OrdinalIgnoreCase))
                    preset = Sync.CoopBalancePreset.Vanilla;
                else if (string.Equals(rawPreset, "Balanced", StringComparison.OrdinalIgnoreCase))
                    preset = Sync.CoopBalancePreset.Balanced;
            }

            Sync.MultiFactionSpawnMode? spawnMode = null;
            string rawSpawn = GetStr(args, "spawnMode");
            if (!string.IsNullOrEmpty(rawSpawn))
            {
                if (string.Equals(rawSpawn, "clustered", StringComparison.OrdinalIgnoreCase))
                    spawnMode = Sync.MultiFactionSpawnMode.Clustered;
                else if (string.Equals(rawSpawn, "separated", StringComparison.OrdinalIgnoreCase))
                    spawnMode = Sync.MultiFactionSpawnMode.Separated;
            }

            bool started = GameBridge.StartSurvivalAsync(seed, theme, factorPop, factorDuration, preset, playerCount, multiFaction, spawnMode);
            return new Dictionary<string, object>
            {
                ["ok"] = started,
                ["started"] = started,
                ["mode"] = mode,
                ["spawnMode"] = spawnMode?.ToString() ?? Sync.CoopSessionManager.SpawnMode.ToString()
            };
        }

        private static object StartCustomLevelTool(Dictionary<string, object> args)
        {
            string path = GetStr(args, "path");
            int seed = GetInt(args, "seed", 12345);
            string theme = GetStr(args, "theme") ?? "BR";
            bool started = GameBridge.StartCustomLevelAsync(path, seed, theme);
            return new Dictionary<string, object>
            {
                ["ok"] = started,
                ["started"] = started,
                ["path"] = path ?? string.Empty
            };
        }

        private static object SubmitCustomPopupChoiceTool(Dictionary<string, object> args)
        {
            int optionIndex = GetInt(args, "optionIndex", 0);
            bool isCancel = GetBool(args, "isCancel", false);
            bool ok = Sync.CustomLevelRuntimeManager.TrySubmitActivePopupChoice((byte)Math.Max(0, Math.Min(255, optionIndex)), isCancel);
            return new Dictionary<string, object>
            {
                ["ok"] = ok,
                ["optionIndex"] = optionIndex,
                ["isCancel"] = isCancel
            };
        }

        private static object StartCampaignTool(Dictionary<string, object> args)
        {
            if (Sync.CoopSessionManager.IsSessionActive && !Sync.CoopSessionManager.CanHostStartGame)
                return new Dictionary<string, object> { ["ok"] = false, ["error"] = "cannot start before clients are ready" };

            string mission = GetStr(args, "mission") ?? string.Empty;
            bool unlockAllResearch = GetBool(args, "unlockAllResearch", false);

            if (Sync.CoopSessionManager.IsSessionActive)
            {
                CoopLobbyWindow.ForceHideWithoutStopping();
                DXVision.GUI.DXModalScreen.CloseAll();
            }

            bool started = GameBridge.StartCampaignMissionAsync(mission, unlockAllResearch);
            if (started)
            {
                Sync.CoopSessionManager.NotifyExternalLoadStarted();
                GameBridge.KickLoadingFade(700.0);
            }

            return new Dictionary<string, object>
            {
                ["ok"] = started,
                ["started"] = started,
                ["missionQuery"] = mission,
                ["missionId"] = GameBridge.CampaignStartMissionId ?? string.Empty,
                ["missionName"] = GameBridge.CampaignStartMissionName ?? string.Empty,
                ["error"] = GameBridge.CampaignStartLastError ?? string.Empty
            };
        }

        private static Dictionary<string, object> BuildCampaignHubConfigDict()
        {
            if (!GameBridge.TryCaptureCampaignConfig(out var cfg) || cfg == null)
                return null;
            return new Dictionary<string, object>
            {
                ["campaignId"] = cfg.CampaignId,
                ["userName"] = cfg.UserName,
                ["difficulty"] = cfg.DefaultDifficultyType,
                ["heroId"] = cfg.IDHero,
                ["isHeroChosen"] = cfg.IsHeroChosen,
                ["empirePoints"] = cfg.EmpirePoints,
                ["researchPoints"] = cfg.ResearchPoints,
                ["heroPerksAvailable"] = cfg.HeroPerksAvailable,
                ["lastMissionId"] = cfg.IDLastMissionPlayed,
                ["techUnlocked"] = cfg.IDResearchUnlocked,
                ["perksTaken"] = cfg.HeroPerksTaken
            };
        }

        private static object CampaignHubActionTool(Dictionary<string, object> args)
        {
            string op = (GetStr(args, "op") ?? "").ToLowerInvariant();
            switch (op)
            {
                case "enter_test_hub":
                {
                    int rp = GetInt(args, "researchPoints", 200);
                    bool unlockAll = GetBool(args, "unlockAllResearch", false);
                    string completeMissions = GetStr(args, "completeMissions");
                    bool ok = GameBridge.EnterTestCampaignHubAsync(rp, unlockAll, completeMissions);
                    return new Dictionary<string, object> { ["ok"] = ok };
                }
                case "set_section":
                {
                    int sec = GetInt(args, "section", 0);
                    bool ok = GameBridge.SetCampaignHubSection(sec);
                    return new Dictionary<string, object> { ["ok"] = ok, ["section"] = GameBridge.GetCampaignHubSection() };
                }
                case "buy_research":
                {
                    string rid = GetStr(args, "researchId");
                    bool ok = GameBridge.TryBuyOrRefundResearch(rid, refund: false);
                    return new Dictionary<string, object> { ["ok"] = ok, ["config"] = BuildCampaignHubConfigDict() };
                }
                case "refund_research":
                {
                    string rid = GetStr(args, "researchId");
                    bool ok = GameBridge.TryBuyOrRefundResearch(rid, refund: true);
                    return new Dictionary<string, object> { ["ok"] = ok, ["config"] = BuildCampaignHubConfigDict() };
                }
                case "set_difficulty":
                {
                    int diff = GetInt(args, "difficulty", 1);
                    bool ok = GameBridge.TrySetCampaignDifficulty(diff);
                    return new Dictionary<string, object> { ["ok"] = ok, ["config"] = BuildCampaignHubConfigDict() };
                }
                case "open_mission_modal":
                {
                    string mid = GetStr(args, "missionId");
                    var wnd = GameBridge.OpenMirroredMissionBriefingWindow(mid);
                    return new Dictionary<string, object> { ["ok"] = wnd != null, ["missionId"] = mid };
                }
                case "launch_mission":
                {
                    string q = GetStr(args, "mission") ?? string.Empty;
                    bool ok = GameBridge.LaunchMissionFromCampaignHub(q);
                    return new Dictionary<string, object> { ["ok"] = ok, ["mission"] = q };
                }
                case "exit_level_to_hub":
                {
                    bool save = GetBool(args, "save", true);
                    bool ok = GameBridge.ExitLevelToCampaignHub(save);
                    return new Dictionary<string, object> { ["ok"] = ok };
                }
                case "skip_overlay_state":
                {
                    var buttons = UI.CampaignHubMissionSkipOverlay.GetOverlaySnapshot();
                    return new Dictionary<string, object> { ["ok"] = true, ["buttons"] = buttons };
                }
                case "click_skip_button":
                {
                    string mid = GetStr(args, "missionId");
                    bool ok = UI.CampaignHubMissionSkipOverlay.TryActivateButton(mid);
                    return new Dictionary<string, object>
                    {
                        ["ok"] = ok,
                        ["missionId"] = mid,
                        ["inModal"] = GameBridge.IsAnyModalOpen()
                    };
                }
                case "skip_mission":
                {
                    string mid = GetStr(args, "missionId");
                    bool ok = GameBridge.SkipCampaignMission(mid, refreshUi: true);
                    return new Dictionary<string, object>
                    {
                        ["ok"] = ok,
                        ["missionId"] = mid,
                        ["config"] = BuildCampaignHubConfigDict()
                    };
                }
                case "return_to_main_menu":
                {
                    bool ok = GameBridge.ReturnToMainMenu();
                    return new Dictionary<string, object> { ["ok"] = ok };
                }
                default:
                    return new Dictionary<string, object> { ["ok"] = false, ["error"] = $"unknown op '{op}'" };
            }
        }

        private static object CapturePanoramaTool(Dictionary<string, object> args)
        {
            string path = GetStr(args, "path");
            if (string.IsNullOrEmpty(path))
                return new Dictionary<string, object> { ["ok"] = false, ["error"] = "path is required" };
            int res = GetInt(args, "resolution", 2048);
            bool reveal = GetBool(args, "reveal", true);

            bool ok = GameBridge.CaptureMapPanorama(path, res, reveal);
            return new Dictionary<string, object>
            {
                ["ok"] = ok,
                ["path"] = path,
                ["resolution"] = res
            };
        }

        private static object GetBonusSlotsInfo()
        {
            var cc = GameBridge.GetCommandCenterEntity();
            var slots = new List<Dictionary<string, object>>();
            var cmds = GameBridge.GetAvailableCommandsForEntity(cc);
            if (cmds != null)
            {
                foreach (object cmd in cmds)
                {
                    if (!GameBridge.TryGetEntityBonusInfo(cmd, out int slot, out Type entType, out bool isStructure, out _))
                        continue;
                    if (entType == null) continue;
                    int count = GameBridge.GetBonusEntityCount(entType, out _);
                    slots.Add(new Dictionary<string, object>
                    {
                        ["slot"] = slot,
                        ["entityType"] = entType.FullName,
                        ["isStructure"] = isStructure,
                        ["count"] = count
                    });
                }
            }
            return new Dictionary<string, object>
            {
                ["ok"] = cc != null,
                ["ccId"] = cc?.ID ?? 0UL,
                ["slots"] = slots
            };
        }

        private static object InvokeBonusSlot(Dictionary<string, object> args)
        {
            int targetSlot = GetInt(args, "slot", 1);
            var cc = GameBridge.GetCommandCenterEntity();
            if (cc == null)
                return new Dictionary<string, object> { ["ok"] = false, ["error"] = "CommandCenter not found" };

            var cmds = GameBridge.GetAvailableCommandsForEntity(cc);
            object matched = null;
            if (cmds != null)
            {
                foreach (object cmd in cmds)
                {
                    if (GameBridge.TryGetEntityBonusInfo(cmd, out int slot, out _, out _, out _) && slot == targetSlot)
                    {
                        matched = cmd;
                        break;
                    }
                }
            }
            if (matched == null)
                return new Dictionary<string, object> { ["ok"] = false, ["error"] = $"Bonus slot {targetSlot} not found" };

            float x = GetFloat(args, "x", 0f);
            float y = GetFloat(args, "y", 0f);
            float w = GetFloat(args, "sizeW", 0f);
            float h = GetFloat(args, "sizeH", 0f);
            object cmdTarget = GameBridge.CreateCommandTarget(
                (x != 0f || y != 0f) ? new PointF(x, y) : PointF.Empty,
                (w > 0f && h > 0f) ? new SizeF(w, h) : SizeF.Empty,
                (x != 0f || y != 0f) ? new PointF(x, y) : PointF.Empty,
                0UL);

            // Invokes ZXCommand.Execute cleanly through Harmony Patch_ZXCommand_Execute just like a real UI click.
            GameBridge.ExecuteCommandOnEntity(matched, cc, cmdTarget);
            GameBridge.TryGetEntityBonusInfo(matched, out _, out Type entType, out bool isStructure, out _);
            return new Dictionary<string, object>
            {
                ["ok"] = entType != null,
                ["slot"] = targetSlot,
                ["entityType"] = entType?.FullName ?? string.Empty,
                ["isStructure"] = isStructure
            };
        }

        private static object GetEmpireSlotsInfo()
        {
            var outpost = GameBridge.GetOutpostEntity();
            GameBridge.GetCampaignEmpirePointsInfo(out int empTotal, out int empUsed, out int empRem);
            var slots = new List<Dictionary<string, object>>();
            var cmds = outpost != null ? GameBridge.GetAvailableCommandsForEntity(outpost) : null;
            if (cmds != null)
            {
                foreach (object cmd in cmds)
                {
                    if (!GameBridge.TryGetContractEmpireInfo(cmd, out bool isArmy, out int slot, out Type entType, out bool isStructure, out var tpl, out int empCost))
                        continue;
                    if (slot <= 0 || entType == null) continue;
                    bool canExec = GameBridge.CanExecuteCommandOnEntity(cmd, outpost);
                    Size cellSz = tpl?.Entity?.CellSize ?? Size.Empty;
                    slots.Add(new Dictionary<string, object>
                    {
                        ["isArmy"] = isArmy,
                        ["slot"] = slot,
                        ["entityType"] = entType.FullName,
                        ["isStructure"] = isStructure,
                        ["cellW"] = Math.Max(1, cellSz.Width),
                        ["cellH"] = Math.Max(1, cellSz.Height),
                        ["empirePointsCost"] = empCost,
                        ["canExecute"] = canExec
                    });
                }
            }
            return new Dictionary<string, object>
            {
                ["ok"] = outpost != null,
                ["outpostId"] = outpost?.ID ?? 0UL,
                ["outpostX"] = outpost?.Position.X ?? 0f,
                ["outpostY"] = outpost?.Position.Y ?? 0f,
                ["inSwarmDeploy"] = GameBridge.IsCampaignSwarmDeploymentMode(),
                ["empirePoints"] = empTotal,
                ["empirePointsUsed"] = empUsed,
                ["empirePointsRemaining"] = empRem,
                ["slots"] = slots
            };
        }

        private static object InvokeEmpireSlot(Dictionary<string, object> args)
        {
            bool wantArmy = GetBool(args, "isArmy", true);
            int targetSlot = GetInt(args, "slot", 1);
            var outpost = GameBridge.GetOutpostEntity();
            if (outpost == null)
                return new Dictionary<string, object> { ["ok"] = false, ["error"] = "Outpost not found" };

            object matched = null;
            Type matchedType = null;
            bool matchedIsStructure = false;
            int matchedCost = 0;
            Size matchedCellSize = Size.Empty;
            var cmds = GameBridge.GetAvailableCommandsForEntity(outpost);
            if (cmds != null)
            {
                foreach (object cmd in cmds)
                {
                    if (!GameBridge.TryGetContractEmpireInfo(cmd, out bool isArmy, out int slot, out Type entType, out bool isStructure, out var tpl, out int empCost))
                        continue;
                    if (isArmy == wantArmy && slot == targetSlot)
                    {
                        matched = cmd;
                        matchedType = entType;
                        matchedIsStructure = isStructure;
                        matchedCost = empCost;
                        matchedCellSize = tpl?.Entity?.CellSize ?? Size.Empty;
                        break;
                    }
                }
            }
            if (matched == null)
                return new Dictionary<string, object> { ["ok"] = false, ["error"] = $"Empire slot isArmy={wantArmy}, slot={targetSlot} not found" };

            float defW = matchedIsStructure ? Math.Max(1, matchedCellSize.Width) : 0f;
            float defH = matchedIsStructure ? Math.Max(1, matchedCellSize.Height) : 0f;
            float x = GetFloat(args, "x", outpost.Position.X + 4f);
            float y = GetFloat(args, "y", outpost.Position.Y);
            float w = GetFloat(args, "sizeW", defW);
            float h = GetFloat(args, "sizeH", defH);
            object cmdTarget = GameBridge.CreateCommandTarget(
                new PointF(x, y),
                (w > 0f && h > 0f) ? new SizeF(w, h) : SizeF.Empty,
                new PointF(x, y),
                0UL);

            bool canPlace = matchedIsStructure
                ? GameBridge.CanPlaceBuildingAtTarget(matchedType, new PointF(x, y), new SizeF(w, h), new PointF(x, y), CommandInterceptor.LocalPlayerId)
                : GameBridge.CanPlaceEntityAtCenterTarget(matchedType, new PointF(x, y), new PointF(x, y));

            // Execute through Harmony Patch_ZXCommand_Execute identically to UI clicks.
            GameBridge.ExecuteCommandOnEntity(matched, outpost, cmdTarget);
            return new Dictionary<string, object>
            {
                ["ok"] = matchedType != null && canPlace,
                ["canPlace"] = canPlace,
                ["isArmy"] = wantArmy,
                ["slot"] = targetSlot,
                ["entityType"] = matchedType?.FullName ?? string.Empty,
                ["isStructure"] = matchedIsStructure,
                ["empirePointsCost"] = matchedCost
            };
        }

        private static DXEntity ResolveTargetInn(Dictionary<string, object> args)
        {
            ulong innId = GetULong(args, "innId", 0UL);
            if (innId != 0UL)
            {
                var ent = DXGame.Current?.GetEntityByID(innId);
                return GameBridge.IsTheInnEntity(ent) ? ent : null;
            }
            foreach (var ent in GameBridge.GetPlayerEntities())
            {
                if (!GameBridge.IsTheInnEntity(ent)) continue;
                if (Sync.CoopSessionManager.IsMultiFactionActive
                    && !Sync.FactionOwnershipTracker.CanPlayerControl(CommandInterceptor.LocalPlayerId, ent))
                    continue;
                return ent;
            }
            return null;
        }

        private static object GetInnSlotsInfo(Dictionary<string, object> args)
        {
            DXEntity inn = ResolveTargetInn(args);
            var slots = new List<Dictionary<string, object>>();
            int mercCount = inn != null ? GameBridge.GetTheInnMercenaryCount(inn) : -1;
            if (inn != null)
            {
                var cmds = GameBridge.GetAvailableCommandsForEntity(inn);
                if (cmds != null)
                {
                    foreach (object cmd in cmds)
                    {
                        if (!GameBridge.TryGetContractMercenaryInfo(cmd, inn, out int slot, out Type entType, out _, out _))
                            continue;
                        if (slot <= 0 || entType == null) continue;
                        bool canExec = GameBridge.CanExecuteCommandOnEntity(cmd, inn);
                        slots.Add(new Dictionary<string, object>
                        {
                            ["slot"] = slot,
                            ["entityType"] = entType.FullName,
                            ["canExecute"] = canExec
                        });
                    }
                }
            }
            return new Dictionary<string, object>
            {
                ["ok"] = inn != null,
                ["innId"] = inn?.ID ?? 0UL,
                ["mercCount"] = mercCount,
                ["slots"] = slots
            };
        }

        private static object InvokeInnSlot(Dictionary<string, object> args)
        {
            int targetSlot = GetInt(args, "slot", 1);
            DXEntity inn = ResolveTargetInn(args);
            if (inn == null)
                return new Dictionary<string, object> { ["ok"] = false, ["error"] = "TheInn not found" };

            var cmds = GameBridge.GetAvailableCommandsForEntity(inn);
            object matched = null;
            if (cmds != null)
            {
                foreach (object cmd in cmds)
                {
                    if (GameBridge.TryGetContractMercenaryInfo(cmd, inn, out int slot, out _, out _, out _) && slot == targetSlot)
                    {
                        matched = cmd;
                        break;
                    }
                }
            }
            if (matched == null)
                return new Dictionary<string, object> { ["ok"] = false, ["error"] = $"Mercenary slot {targetSlot} not found" };

            GameBridge.TryGetContractMercenaryInfo(matched, inn, out _, out Type entType, out _, out int mercCount);
            object cmdTarget = GameBridge.CreateCommandTarget(PointF.Empty, SizeF.Empty, PointF.Empty, 0UL);
            // Invokes ZXCommand.Execute cleanly through Harmony Patch_ZXCommand_Execute just like a real UI click.
            GameBridge.ExecuteCommandOnEntity(matched, inn, cmdTarget);
            return new Dictionary<string, object>
            {
                ["ok"] = entType != null,
                ["innId"] = inn.ID,
                ["slot"] = targetSlot,
                ["mercCountBefore"] = mercCount,
                ["entityType"] = entType?.FullName ?? string.Empty
            };
        }

        private static bool HasModalEditBox(DXVision.DXObject root)
        {
            if (root == null) return false;
            var stack = new Stack<DXVision.DXObject>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (cur == null) continue;
                if (cur is DXVision.DXEditBoxObject) return true;
                foreach (var child in cur.Children)
                {
                    if (child != null) stack.Push(child);
                }
            }
            return false;
        }

        private static void SetModalEditBoxText(DXVision.DXObject root, string text)
        {
            if (root == null) return;
            var stack = new Stack<DXVision.DXObject>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (cur == null) continue;
                if (cur is DXVision.DXEditBoxObject editBox)
                {
                    editBox.Text = text;
                }
                foreach (var child in cur.Children)
                {
                    if (child != null) stack.Push(child);
                }
            }
        }

        private static DXVision.GUI.DXButton FindRightmostEnabledButton(DXVision.DXObject root)
        {
            if (root == null) return null;
            DXVision.GUI.DXButton best = null;
            var stack = new Stack<DXVision.DXObject>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (cur == null || !cur.Visible) continue;
                if (cur is DXVision.GUI.DXButton btn && btn.Enabled)
                {
                    // Prefer the bottom-right confirmation button (higher Y, then higher X).
                    if (best == null || btn.Y > best.Y + 5f || (Math.Abs(btn.Y - best.Y) <= 5f && btn.X > best.X))
                        best = btn;
                }
                foreach (var child in cur.Children)
                {
                    if (child != null) stack.Push(child);
                }
            }
            return best;
        }

        private static int CurrentTick() => DXGame.Current?.IAIterationInt ?? 0;

        // ====================================================================
        // JSON helpers
        // ====================================================================

        private static object GetFactionState()
        {
            FactionContextManager.FlushActiveOwnerFromLevelState();
            var players = new List<Dictionary<string, object>>();
            for (byte pid = 1; pid <= 3; pid++)
            {
                if (!Sync.FactionOwnershipTracker.IsSlotParticipating(pid)) continue;
                var l = FactionContextManager.GetLedger(pid);
                if (l == null) continue;
                var e = l.Economy;
                int bonusEntityTotal = 0;
                foreach (var kv in l.BonusEntityTemplates)
                {
                    if (kv.Value > 0) bonusEntityTotal += kv.Value;
                }
                int onlyOneRefSum = 0;
                var onlyOneList = new List<string>();
                foreach (var kv in l.OnlyOneExecutedCommands)
                {
                    if (kv.Value <= 0) continue;
                    onlyOneRefSum += kv.Value;
                    object cmdObj = GameBridge.GetCommandById(kv.Key);
                    string cName = cmdObj != null ? cmdObj.GetType().FullName : kv.Key.ToString(CultureInfo.InvariantCulture);
                    onlyOneList.Add($"{cName}:{kv.Value}");
                }
                onlyOneList.Sort(StringComparer.Ordinal);
                players.Add(new Dictionary<string, object>
                {
                    ["playerId"] = pid,
                    ["exiled"] = FactionOwnershipTracker.IsExiled(pid),
                    ["gold"] = e.Gold,
                    ["goldByCc"] = e.GoldByCc,
                    ["goldProd"] = e.GoldProd,
                    ["wood"] = e.Wood,
                    ["stone"] = e.Stone,
                    ["iron"] = e.Iron,
                    ["oil"] = e.Oil,
                    ["storage"] = e.ResourceStorage,
                    ["oilProd"] = e.OilProd,
                    ["oilProdRes"] = e.OilProdRes,
                    ["foodSupply"] = e.FoodSupply,
                    ["foodNeeded"] = e.FoodNeeded,
                    ["foodFree"] = e.FoodSupply - e.FoodNeeded,
                    ["workersSupply"] = e.WorkersSupply,
                    ["workersNeeded"] = e.WorkersNeeded,
                    ["workersFree"] = e.WorkersSupply - e.WorkersNeeded,
                    ["energySupply"] = e.EnergySupply,
                    ["energyNeeded"] = e.EnergyNeeded,
                    ["energyFree"] = e.EnergySupply - e.EnergyNeeded,
                    ["ownEnergySupply"] = l.OwnEnergySupply,
                    ["ownEnergyNeeded"] = l.OwnEnergyNeeded,
                    ["nMarkets"] = e.NMarkets,
                    ["showFullMap"] = l.ShowFullMap,
                    ["onlyOneCmdCount"] = onlyOneList.Count,
                    ["onlyOneCmdRefSum"] = onlyOneRefSum,
                    ["onlyOneCmds"] = onlyOneList,
                    ["bonusEntityTotal"] = bonusEntityTotal
                });
            }

            return new Dictionary<string, object>
            {
                ["isMultiFaction"] = CoopSessionManager.IsMultiFactionActive,
                ["initialized"] = FactionContextManager.IsInitialized,
                ["localPlayerId"] = CommandInterceptor.LocalPlayerId,
                ["hasAnyAliveMarket"] = FactionContextManager.HasAnyAliveMarket(),
                ["zeroTransferFeeActive"] = FactionContextManager.ZeroTransferFeeActive,
                ["sharedEnergyGridActive"] = FactionContextManager.SharedEnergyGridActive,
                ["sharedEnergySupply"] = FactionContextManager.SharedEnergySupply,
                ["sharedEnergyNeeded"] = FactionContextManager.SharedEnergyNeeded,
                ["economyHash"] = $"0x{FactionContextManager.ComputeEconomyHash():X16}",
                ["players"] = players
            };
        }

        private static object GetWonderStatus()
        {
            var wonders = new List<Dictionary<string, object>>();
            for (int i = 0; i < 3; i++)
            {
                var k = (FunctionalWonderType)i;
                var st = WonderCrowdfundManager.GetState(k);
                if (st == null) continue;
                wonders.Add(new Dictionary<string, object>
                {
                    ["kind"] = k.ToString(),
                    ["phase"] = st.Phase.ToString(),
                    ["requiredWorkshop"] = WonderCrowdfundManager.GetRequiredWorkshopDisplayNameEn(k),
                    ["hasRequiredWorkshop"] = WonderCrowdfundManager.HasRequiredWorkshopBuilt(k),
                    ["researchUnlocked"] = st.ResearchUnlocked,
                    ["researchTicksElapsed"] = st.ResearchTicksElapsed,
                    ["researchTicksTotal"] = st.ResearchTicksTotal,
                    ["researchRemainingSeconds"] = st.ResearchRemainingSeconds,
                    ["builderPlayerId"] = st.BuilderPlayerId,
                    ["buildingEntityId"] = st.BuildingEntityId,
                    ["researchTarget"] = BundleToDict(st.ResearchTarget),
                    ["researchContributed"] = BundleToDict(st.ResearchContributed),
                    ["buildTarget"] = BundleToDict(st.BuildTarget),
                    ["buildContributed"] = BundleToDict(st.BuildContributed)
                });
            }
            return new Dictionary<string, object>
            {
                ["initialized"] = WonderCrowdfundManager.IsInitialized,
                ["playerCount"] = WonderCrowdfundManager.PlayerCount,
                ["scaledSpireEnergy"] = WonderCrowdfundManager.GetScaledSpireEnergy(800),
                ["wonderHash"] = $"0x{WonderCrowdfundManager.ComputeHash():X16}",
                ["wonders"] = wonders
            };
        }

        private static object ProbeWonderBuildTool(Dictionary<string, object> args)
        {
            string typeName = GetStr(args, "buildingType") ?? "ZX.Entities.TheSpire";
            int cellX = GetInt(args, "x", 0);
            int cellY = GetInt(args, "y", 0);
            ulong ccId = GetULong(args, "executorId", 0UL);
            DXEntity cc = ccId != 0UL ? DXGame.Current?.GetEntityByID(ccId) : null;
            if (cc == null)
            {
                byte pid = (byte)GetInt(args, "playerId", Sync.FactionOwnershipTracker.IsInitialized ? Sync.FactionOwnershipTracker.LocalPlayerId : 1);
                cc = Sync.FactionOwnershipTracker.IsInitialized
                    ? Sync.FactionOwnershipTracker.GetPrimaryCommandCenterForPlayer(pid)
                    : GameBridge.GetCommandCenterEntity();
            }
            Type bt = GameBridge.GameAssembly?.GetType(typeName);
            GameBridge.ProbeWonderBuildAtCell(bt, cc, cellX, cellY, out var res);
            return res;
        }

        private static Dictionary<string, object> BundleToDict(WonderCrowdfundManager.CostBundle b)
        {
            return new Dictionary<string, object>
            {
                ["gold"] = b.Gold,
                ["wood"] = b.Wood,
                ["stone"] = b.Stone,
                ["iron"] = b.Iron,
                ["oil"] = b.Oil
            };
        }

        private static ResourceTransferKind ParseResourceKind(string raw)
        {
            if (Enum.TryParse<ResourceTransferKind>(raw ?? "Gold", true, out var k))
                return k;
            return ResourceTransferKind.Gold;
        }

        private static FunctionalWonderType ParseWonderKind(string raw)
        {
            if (Enum.TryParse<FunctionalWonderType>(raw ?? "Telescope", true, out var w))
                return w;
            return FunctionalWonderType.Telescope;
        }

        private static object DispatchTransferResource(Dictionary<string, object> args)
        {
            byte toPlayer = (byte)GetInt(args, "toPlayer", 2);
            var res = ParseResourceKind(GetStr(args, "resource"));
            int amount = GetInt(args, "amount", 100);
            CommandInterceptor.Dispatch(new NetCommand
            {
                Type = NetCommandType.TransferResource,
                PlayerId = CommandInterceptor.LocalPlayerId,
                MayorOptionIndex = toPlayer,
                QueueSlotIndex = (byte)res,
                CommandId = amount
            });
            return new Dictionary<string, object> { ["dispatched"] = true, ["toPlayer"] = toPlayer, ["resource"] = res.ToString(), ["amount"] = amount };
        }

        private static object DispatchWonderCrowdfund(Dictionary<string, object> args, bool withdraw)
        {
            var wonder = ParseWonderKind(GetStr(args, "wonder"));
            var res = ParseResourceKind(GetStr(args, "resource"));
            int amount = GetInt(args, "amount", 100);
            CommandInterceptor.Dispatch(new NetCommand
            {
                Type = withdraw ? NetCommandType.WonderWithdraw : NetCommandType.WonderContribute,
                PlayerId = CommandInterceptor.LocalPlayerId,
                MayorOptionIndex = (byte)wonder,
                QueueSlotIndex = (byte)res,
                CommandId = amount
            });
            return new Dictionary<string, object> { ["dispatched"] = true, ["withdraw"] = withdraw, ["wonder"] = wonder.ToString(), ["resource"] = res.ToString(), ["amount"] = amount };
        }

        private static object ToggleMfPanel(Dictionary<string, object> args)
        {
            bool open = GetBool(args, "open", !MultiFactionPanel.IsOpen);
            int? tab = args != null && args.ContainsKey("tab") ? (int?)GetInt(args, "tab", 0) : null;
            FunctionalWonderType? wonder = args != null && args.ContainsKey("wonder") ? (FunctionalWonderType?)ParseWonderKind(GetStr(args, "wonder")) : null;
            MultiFactionPanel.SetOpen(open, tab, wonder);
            return new Dictionary<string, object> { ["isOpen"] = MultiFactionPanel.IsOpen, ["tab"] = MultiFactionPanel.ActiveTab, ["wonder"] = MultiFactionPanel.SelectedWonder.ToString() };
        }

        private static object TestGrantResources(Dictionary<string, object> args)
        {
            byte pid = (byte)GetInt(args, "playerId", CommandInterceptor.LocalPlayerId);
            int g = GetInt(args, "gold", 0);
            int w = GetInt(args, "wood", 0);
            int s = GetInt(args, "stone", 0);
            int i = GetInt(args, "iron", 0);
            int o = GetInt(args, "oil", 0);
            int extraStorage = GetInt(args, "extraStorage", 0);
            int extraWorkers = GetInt(args, "extraWorkers", 0);
            int extraFood = GetInt(args, "extraFood", 0);
            int extraEnergy = GetInt(args, "extraEnergy", 0);
            int extraColonists = GetInt(args, "extraColonists", 0);
            if (FactionContextManager.IsInitialized)
            {
                FactionContextManager.AdjustResourcesForTesting(pid, g, w, s, i, o, extraStorage, extraWorkers, extraColonists, extraFood, extraEnergy);
            }
            else if (GameBridge.ReadRawLevelEconomyState(out _))
            {
                if (extraWorkers != 0 || extraFood != 0 || extraEnergy != 0)
                {
                    GameBridge.AddLevelStateCommandCenterExtras(extraWorkers, extraFood, extraEnergy);
                    if (GameBridge.TypeCommandCenter != null && DXGame.Current != null)
                    {
                        foreach (var cc in DXGame.Current.EntitiesOfType(GameBridge.TypeCommandCenter))
                            GameBridge.CallBuildingRecalculateNear(cc);
                    }
                    GameBridge.RecalcLevelStateResources();
                }
                if (GameBridge.ReadRawLevelEconomyState(out var raw))
                {
                    if (extraStorage != 0) raw.ResourceStorage = Math.Max(50, raw.ResourceStorage + extraStorage);
                    if (extraColonists != 0) raw.Colonists += extraColonists;
                    raw.Gold = Math.Max(0, Math.Min(Math.Max(50, raw.ResourceStorage) * 40, raw.Gold + g));
                    raw.Wood = Math.Max(0, Math.Min(Math.Max(50, raw.ResourceStorage), raw.Wood + w));
                    raw.Stone = Math.Max(0, Math.Min(Math.Max(50, raw.ResourceStorage), raw.Stone + s));
                    raw.Iron = Math.Max(0, Math.Min(Math.Max(50, raw.ResourceStorage), raw.Iron + i));
                    raw.Oil = Math.Max(0, Math.Min(Math.Max(50, raw.ResourceStorage), raw.Oil + o));
                    GameBridge.WriteRawLevelEconomyState(in raw);
                }
            }
            return GetFactionState();
        }

        private static DXGame _cachedResCalcGame;
        private static object _cachedResCalcSystem;
        private static MethodInfo _cachedCalcYieldMethod;
        private static PropertyInfo _cachedCostWoodProp;
        private static PropertyInfo _cachedCostFoodProp;
        private static PropertyInfo _cachedCostStoneProp;
        private static PropertyInfo _cachedCostIronProp;
        private static PropertyInfo _cachedCostOilProp;

        private static bool TryComputeWoodYield(Rectangle rect, DXEntity templateEntity, out int woodYield)
        {
            return TryComputeResourceYield(rect, templateEntity, out woodYield, out _);
        }

        private static bool TryComputeResourceYield(Rectangle rect, DXEntity templateEntity, out int woodYield, out int foodYield)
        {
            return TryComputeFullResourceYield(rect, templateEntity, out woodYield, out foodYield, out _, out _, out _);
        }

        private static bool TryComputeFullResourceYield(
            Rectangle rect,
            DXEntity templateEntity,
            out int woodYield,
            out int foodYield,
            out int stoneYield,
            out int ironYield,
            out int oilYield)
        {
            woodYield = 0;
            foodYield = 0;
            stoneYield = 0;
            ironYield = 0;
            oilYield = 0;
            DXGame game = DXGame.Current;
            if (game == null || templateEntity == null) return false;
            try
            {
                if (!object.ReferenceEquals(_cachedResCalcGame, game) || _cachedResCalcSystem == null || _cachedCalcYieldMethod == null)
                {
                    _cachedResCalcGame = game;
                    _cachedResCalcSystem = null;
                    _cachedCalcYieldMethod = null;
                    _cachedCostWoodProp = null;
                    _cachedCostFoodProp = null;
                    _cachedCostStoneProp = null;
                    _cachedCostIronProp = null;
                    _cachedCostOilProp = null;
                    foreach (DXSystem sys in game.Systems)
                    {
                        if (sys == null) continue;
                        foreach (MethodInfo m in sys.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
                        {
                            if (m.ReturnType == null || m.ReturnType.Name != "ZXResourcesCost") continue;
                            ParameterInfo[] ps = m.GetParameters();
                            if (ps.Length == 2 && ps[0].ParameterType == typeof(Rectangle) && typeof(DXEntity).IsAssignableFrom(ps[1].ParameterType))
                            {
                                _cachedResCalcSystem = sys;
                                _cachedCalcYieldMethod = m;
                                _cachedCostWoodProp = m.ReturnType.GetProperty("Wood", BindingFlags.Public | BindingFlags.Instance);
                                _cachedCostFoodProp = m.ReturnType.GetProperty("Food", BindingFlags.Public | BindingFlags.Instance);
                                _cachedCostStoneProp = m.ReturnType.GetProperty("Stone", BindingFlags.Public | BindingFlags.Instance);
                                _cachedCostIronProp = m.ReturnType.GetProperty("Iron", BindingFlags.Public | BindingFlags.Instance);
                                _cachedCostOilProp = m.ReturnType.GetProperty("Oil", BindingFlags.Public | BindingFlags.Instance);
                                break;
                            }
                        }
                        if (_cachedCalcYieldMethod != null) break;
                    }
                }
                if (_cachedResCalcSystem == null || _cachedCalcYieldMethod == null)
                    return false;
                object costObj = _cachedCalcYieldMethod.Invoke(_cachedResCalcSystem, new object[] { rect, templateEntity });
                if (costObj == null) return false;
                if (_cachedCostWoodProp != null) woodYield = (int)_cachedCostWoodProp.GetValue(costObj, null);
                if (_cachedCostFoodProp != null) foodYield = (int)_cachedCostFoodProp.GetValue(costObj, null);
                if (_cachedCostStoneProp != null) stoneYield = (int)_cachedCostStoneProp.GetValue(costObj, null);
                if (_cachedCostIronProp != null) ironYield = (int)_cachedCostIronProp.GetValue(costObj, null);
                if (_cachedCostOilProp != null) oilYield = (int)_cachedCostOilProp.GetValue(costObj, null);
                return _cachedCostWoodProp != null || _cachedCostFoodProp != null || _cachedCostStoneProp != null;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryFindNearestWoodTarget(float cx, float cy, int maxR, int[] expArr, int nCells, bool fullReveal, out int treeX, out int treeY)
        {
            treeX = 0;
            treeY = 0;
            Type sawmillType = GameBridge.GameAssembly?.GetType("ZX.Entities.Sawmill");
            DXEntity sawmillTmpl = sawmillType != null ? (DXGame.Current?.GetEntityFromType(sawmillType) as DXEntity) : null;
            if (sawmillTmpl == null) return false;
            var size = new SizeF(Math.Max(1, sawmillTmpl.CellSize.Width), Math.Max(1, sawmillTmpl.CellSize.Height));
            for (int r = 4; r <= maxR; r += 2)
            {
                for (int dx = -r; dx <= r; dx += 2)
                {
                    for (int dy = -r; dy <= r; dy += 2)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) < r - 1) continue;
                        int ix = (int)cx + dx;
                        int iy = (int)cy + dy;
                        if (ix < 0 || iy < 0 || ix >= nCells || iy >= nCells) continue;
                        if (!fullReveal)
                        {
                            int eIdx = iy * nCells + ix;
                            if (expArr == null || eIdx < 0 || eIdx >= expArr.Length || expArr[eIdx] == -16777216)
                                continue;
                        }
                        if (!DXWorldGrid.ExistCell(ix, iy)) continue;
                        var pt = new PointF(ix, iy);
                        Rectangle rect = GameBridge.ResolveBuildCellArea(sawmillTmpl, pt, size, pt);
                        if (rect.Width > 0 && rect.Height > 0 && TryComputeWoodYield(rect, sawmillTmpl, out int wy) && wy >= 4)
                        {
                            treeX = ix;
                            treeY = iy;
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        private static object FindBuildSpot(Dictionary<string, object> args)
        {
            string typeName = GetStr(args, "buildingType") ?? "ZX.Entities.TentHouse";
            float cx = GetFloat(args, "cx");
            float cy = GetFloat(args, "cy");
            int w = GetInt(args, "sizeW", 3);
            int h = GetInt(args, "sizeH", 3);
            int maxR = Math.Max(4, Math.Min(64, GetInt(args, "maxRadius", 28)));
            int minR = Math.Max(0, Math.Min(maxR, GetInt(args, "minRadius", 4)));
            bool isSawmill = string.Equals(typeName, "ZX.Entities.Sawmill", StringComparison.Ordinal);
            int minWood = GetInt(args, "minWood", isSawmill ? 4 : 0);
            int minFood = GetInt(args, "minFood", 0);
            int idealFood = GetInt(args, "idealFood", Math.Max(minFood, 48));
            int minStone = GetInt(args, "minStone", 0);
            int minIron = GetInt(args, "minIron", 0);
            int minOil = GetInt(args, "minOil", 0);
            bool houseGrid = GetBool(args, "houseGrid", false);
            bool towardWood = GetBool(args, "towardWood", false);
            float minEnemyClearance = Math.Max(0f, GetFloat(args, "minEnemyClearance", 0f));
            bool preferSafeInner = GetBool(args, "preferSafeInner", false);

            Type bt = GameBridge.GameAssembly?.GetType(typeName);
            if (bt == null) throw new ArgumentException($"unknown building type '{typeName}'");

            DXEntity tmpl = DXGame.Current?.GetEntityFromType(bt) as DXEntity;
            if (tmpl != null && tmpl.CellSize.Width > 0 && tmpl.CellSize.Height > 0)
            {
                w = tmpl.CellSize.Width;
                h = tmpl.CellSize.Height;
            }
            var size = new SizeF(w, h);

            // Fog-honest live enemy positions & explored grid for safe building clearance & wood targeting
            var gameCur = DXGame.Current;
            var levelCur = DXLevel.Current;
            int nCellsCur = levelCur != null ? Math.Max(64, levelCur.NCells) : 256;
            bool fullRevealCur = GameBridge.IsFullMapRevealed();
            int[] expArr = null;
            if (!fullRevealCur)
            {
                object mlCur = GameBridge.GetMapLayersInstance();
                if (mlCur != null)
                {
                    try
                    {
                        var fExpCur = HarmonyLib.AccessTools.Field(mlCur.GetType(), ObfuscatedSymbols.Field_MapLayers_ExploredCells);
                        expArr = fExpCur?.GetValue(mlCur) as int[];
                    }
                    catch { }
                }
            }

            List<PointF> exploredThreats = null;
            float minEnemyClearSq = minEnemyClearance * minEnemyClearance;
            if (minEnemyClearance > 0f || preferSafeInner)
            {
                exploredThreats = new List<PointF>(128);
                Type tZom = GameBridge.GameAssembly?.GetType("ZX.Entities.Zombie");
                if (gameCur?.Entities != null && tZom != null)
                {
                    foreach (var ent in gameCur.Entities)
                    {
                        if (ent == null || ent.Disposed) continue;
                        if ((ent.ID & 0x8000000000000000UL) != 0) continue;
                        if (!tZom.IsInstanceOfType(ent)) continue;
                        if (GameBridge.GetLifeValue(ent) <= 0) continue;
                        int ex = Math.Max(0, Math.Min(nCellsCur - 1, ent.CellX));
                        int ey = Math.Max(0, Math.Min(nCellsCur - 1, ent.CellY));
                        int eIdx = ey * nCellsCur + ex;
                        if (!fullRevealCur && (expArr == null || eIdx < 0 || eIdx >= expArr.Length || expArr[eIdx] == -16777216))
                            continue;
                        exploredThreats.Add(ent.Position);
                    }
                }
            }

            int targetTreeX = 0, targetTreeY = 0;
            bool hasWoodGoal = towardWood && TryFindNearestWoodTarget(cx, cy, Math.Max(maxR, 56), expArr, nCellsCur, fullRevealCur, out targetTreeX, out targetTreeY);
            bool isOilPlatform = string.Equals(typeName, "ZX.Entities.OilPlatform", StringComparison.Ordinal);
            bool isGateBuild = typeName.IndexOf("Gate", StringComparison.OrdinalIgnoreCase) >= 0;
            bool isTrapBuild = typeName.IndexOf("Trap", StringComparison.OrdinalIgnoreCase) >= 0;
            bool foundAny = false;
            PointF bestPt = PointF.Empty;
            int bestWood = int.MinValue;
            int bestFood = int.MinValue;
            int bestMineral = int.MinValue;
            double bestDistSq = double.MaxValue;
            double bestSafeScore = double.NegativeInfinity;
            int safeSearchStopR = int.MaxValue;
            bool hasFallbackPt = false;
            PointF fallbackPt = PointF.Empty;
            double fallbackBestClearSq = -1.0;

            for (int r = minR; r <= maxR; r++)
            {
                if (preferSafeInner && foundAny && r > safeSearchStopR)
                    break;
                int step = r <= 32 ? 1 : 2;
                for (int dx = -r; dx <= r; dx += step)
                {
                    for (int dy = -r; dy <= r; dy += step)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r) continue;
                        int ix = (int)cx + dx;
                        int iy = (int)cy + dy;
                        int chkX = (w == 1) ? (ix - 1) : ix;
                        int chkY = (h == 1) ? (iy - 1) : iy;
                        if (!DXWorldGrid.ExistCell(chkX, chkY))
                            continue;
                        if (isOilPlatform)
                        {
                            // OilPlatform builds ON OilSource geography cells (bit 1u) -> mask 14336u!
                            if (!DXWorldGrid.IsCellAvailable(chkX, chkY, 14336u))
                                continue;
                        }
                        else if (isTrapBuild)
                        {
                            if (!DXWorldGrid.IsCellAvailable(chkX, chkY))
                                continue;
                        }
                        else if (!isGateBuild)
                        {
                            // Non-trap buildings can overwrite Traps; let CanPlaceBuildingAtTarget enforce full vanilla legality.
                            if (!DXWorldGrid.IsCellAvailable(chkX, chkY, 6145u))
                                continue;
                        }

                        float nearestEnemySq = float.MaxValue;
                        if (exploredThreats != null && exploredThreats.Count > 0)
                        {
                            for (int ti = 0; ti < exploredThreats.Count; ti++)
                            {
                                float tx = exploredThreats[ti].X - ix;
                                float ty = exploredThreats[ti].Y - iy;
                                float d2 = tx * tx + ty * ty;
                                if (d2 < nearestEnemySq) nearestEnemySq = d2;
                            }
                            if (minEnemyClearance > 0f && nearestEnemySq < minEnemyClearSq)
                                continue;
                        }

                        var pt = new PointF(ix, iy);
                        if (!GameBridge.CanPlaceBuildingAtTarget(bt, pt, size, pt))
                            continue;

                        if (minWood > 0 && tmpl != null)
                        {
                            Rectangle rect = GameBridge.ResolveBuildCellArea(tmpl, pt, size, pt);
                            if (rect.Width > 0 && rect.Height > 0 && TryComputeWoodYield(rect, tmpl, out int wy))
                            {
                                if (wy > bestWood)
                                {
                                    bestWood = wy;
                                    bestPt = pt;
                                    foundAny = wy >= minWood;
                                }
                                if (wy >= Math.Max(minWood, 8))
                                {
                                    return new Dictionary<string, object>
                                    {
                                        ["found"] = true,
                                        ["x"] = pt.X,
                                        ["y"] = pt.Y,
                                        ["sizeW"] = w,
                                        ["sizeH"] = h,
                                        ["woodYield"] = wy
                                    };
                                }
                            }
                            continue;
                        }

                        if (minFood > 0 && tmpl != null)
                        {
                            Rectangle rect = GameBridge.ResolveBuildCellArea(tmpl, pt, size, pt);
                            if (rect.Width > 0 && rect.Height > 0 && TryComputeResourceYield(rect, tmpl, out _, out int fy))
                            {
                                if (fy > bestFood)
                                {
                                    bestFood = fy;
                                    bestPt = pt;
                                    if (fy >= minFood) foundAny = true;
                                }
                                if (fy >= idealFood)
                                {
                                    return new Dictionary<string, object>
                                    {
                                        ["found"] = true,
                                        ["x"] = pt.X,
                                        ["y"] = pt.Y,
                                        ["sizeW"] = w,
                                        ["sizeH"] = h,
                                        ["foodYield"] = fy
                                    };
                                }
                            }
                            continue;
                        }

                        if ((minStone > 0 || minIron > 0 || minOil > 0) && tmpl != null)
                        {
                            Rectangle rect = GameBridge.ResolveBuildCellArea(tmpl, pt, size, pt);
                            if (rect.Width > 0 && rect.Height > 0
                                && TryComputeFullResourceYield(rect, tmpl, out _, out _, out int sy, out int iy2, out int oy))
                            {
                                int mv = minOil > 0 ? oy : (minIron > 0 ? iy2 : sy);
                                int req = minOil > 0 ? minOil : (minIron > 0 ? minIron : minStone);
                                if (mv > bestMineral)
                                {
                                    bestMineral = mv;
                                    bestPt = pt;
                                    if (mv >= req) foundAny = true;
                                }
                                if (mv >= Math.Max(req, minOil > 0 ? 10 : 4))
                                {
                                    return new Dictionary<string, object>
                                    {
                                        ["found"] = true,
                                        ["x"] = pt.X,
                                        ["y"] = pt.Y,
                                        ["sizeW"] = w,
                                        ["sizeH"] = h,
                                        ["stoneYield"] = sy,
                                        ["ironYield"] = iy2,
                                        ["oilYield"] = oy
                                    };
                                }
                            }
                            continue;
                        }

                        if (hasWoodGoal)
                        {
                            double d2 = (double)(ix - targetTreeX) * (ix - targetTreeX) + (double)(iy - targetTreeY) * (iy - targetTreeY);
                            if (d2 < bestDistSq)
                            {
                                bestDistSq = d2;
                                bestPt = pt;
                                foundAny = true;
                            }
                            continue;
                        }

                        if (houseGrid)
                        {
                            // Keep 1-cell street corridors between 2x2 housing blocks so troops never trap themselves.
                            if ((ix % 5) == 0 || (iy % 5) == 0)
                            {
                                if (!hasFallbackPt || nearestEnemySq > fallbackBestClearSq)
                                {
                                    hasFallbackPt = true;
                                    fallbackPt = pt;
                                    fallbackBestClearSq = nearestEnemySq;
                                }
                                continue;
                            }
                        }

                        if (preferSafeInner)
                        {
                            double eDist = nearestEnemySq < 1e10f ? Math.Min(26.0, Math.Sqrt(nearestEnemySq)) : 26.0;
                            double cDist = Math.Sqrt((double)dx * dx + (double)dy * dy);
                            double score = eDist - 0.85 * cDist;
                            if (!foundAny)
                                safeSearchStopR = Math.Min(maxR, r + 3);
                            if (score > bestSafeScore)
                            {
                                bestSafeScore = score;
                                bestPt = pt;
                                foundAny = true;
                            }
                            continue;
                        }

                        return new Dictionary<string, object>
                        {
                            ["found"] = true,
                            ["x"] = pt.X,
                            ["y"] = pt.Y,
                            ["sizeW"] = w,
                            ["sizeH"] = h
                        };
                    }
                }
            }

            if (foundAny)
            {
                var res = new Dictionary<string, object>
                {
                    ["found"] = true,
                    ["x"] = bestPt.X,
                    ["y"] = bestPt.Y,
                    ["sizeW"] = w,
                    ["sizeH"] = h
                };
                if (bestWood > int.MinValue) res["woodYield"] = bestWood;
                if (bestFood > int.MinValue) res["foodYield"] = bestFood;
                if (bestMineral > int.MinValue) res["mineralYield"] = bestMineral;
                return res;
            }

            if (hasFallbackPt)
            {
                return new Dictionary<string, object>
                {
                    ["found"] = true,
                    ["x"] = fallbackPt.X,
                    ["y"] = fallbackPt.Y,
                    ["sizeW"] = w,
                    ["sizeH"] = h
                };
            }

            return new Dictionary<string, object> { ["found"] = false };
        }

        private static string OkResponse(long id, object result)
        {
            var payload = new Dictionary<string, object> { ["id"] = id, ["ok"] = true, ["result"] = result };
            return _json.Serialize(payload);
        }

        private static object SetCcInvulnTool(Dictionary<string, object> args)
        {
            bool enabled = GetBool(args, "enabled", true);
            bool persist = GetBool(args, "persistInSave", true);
            int ccCount = GameBridge.SetCommandCenterInvulnerableFlag(enabled, persist);
            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["invulnerable"] = CommandCenterInvulnerability.IsActive,
                ["persistedInSave"] = persist && GameBridge.ReadCommandCenterInvulnerableFlagFromScriptVars(),
                ["ccCount"] = ccCount
            };
        }

        private static object TriggerFinalSwarmTool()
        {
            if (Sync.CoopSessionManager.IsInSyncedLevel)
            {
                CommandInterceptor.Dispatch(new NetCommand
                {
                    Type = NetCommandType.TestTriggerFinalSwarm,
                    PlayerId = CommandInterceptor.LocalPlayerId,
                    TargetSimTick = CurrentTick()
                });
                return new Dictionary<string, object>
                {
                    ["ok"] = true,
                    ["mode"] = "lockstep_synced",
                    ["dispatchedTick"] = CurrentTick()
                };
            }

            int triggered = 0;
            int reqs = 0;
            int units = 0;
            if (Determinism.LockstepClock.IsDeterministicModeActive)
            {
                Determinism.LockstepClock.RunInDeterministicContext(() =>
                    triggered = GameBridge.TriggerFinalSwarmEvents(out reqs, out units));
            }
            else
            {
                triggered = GameBridge.TriggerFinalSwarmEvents(out reqs, out units);
            }
            return new Dictionary<string, object>
            {
                ["ok"] = triggered > 0,
                ["mode"] = "direct",
                ["triggeredEvents"] = triggered,
                ["queuedRequests"] = reqs,
                ["queuedUnits"] = units
            };
        }

        private static object ForcePlaceBuilding(Dictionary<string, object> args)
        {
            string typeName = GetStr(args, "buildingType") ?? "ZX.Entities.TheInn";
            if (GameBridge.GameAssembly?.GetType(typeName) == null)
                throw new ArgumentException($"unknown building type '{typeName}'");

            float x = GetFloat(args, "x");
            float y = GetFloat(args, "y");
            float w = GetFloat(args, "sizeW", 0f);
            float h = GetFloat(args, "sizeH", 0f);
            if (w <= 0f || h <= 0f)
            {
                Type btF = GameBridge.GameAssembly?.GetType(typeName);
                DXEntity tmplF = btF != null ? (DXGame.Current?.GetEntityFromType(btF) as DXEntity) : null;
                if (tmplF != null && tmplF.CellSize.Width > 0 && tmplF.CellSize.Height > 0)
                {
                    if (w <= 0f) w = tmplF.CellSize.Width;
                    if (h <= 0f) h = tmplF.CellSize.Height;
                }
                else
                {
                    if (w <= 0f) w = 3f;
                    if (h <= 0f) h = 3f;
                }
            }
            ulong builderId = GetULong(args, "builderId", 0);
            var ids = builderId != 0UL ? new[] { builderId } : Array.Empty<ulong>();
            byte pid = (byte)GetInt(args, "playerId", CommandInterceptor.LocalPlayerId);
            bool fastInn = GetBool(args, "fastInn", true);

            var cmd = new NetCommand
            {
                Type = NetCommandType.TestForcePlaceBuilding,
                PlayerId = pid,
                BuildingTypeName = typeName,
                ExecutorEntityIds = ids,
                TargetPosition = new PointF(x, y),
                TargetSize = new SizeF(w, h),
                TargetOrigin = new PointF(x, y),
                InstantBuild = fastInn
            };
            CommandInterceptor.Dispatch(cmd);
            return new Dictionary<string, object> { ["dispatched"] = true, ["command"] = cmd.ToString() };
        }

        private static object SaveGameTool(Dictionary<string, object> args)
        {
            string name = GetStr(args, "name") ?? "bench_save";
            foreach (char ch in Path.GetInvalidFileNameChars())
                name = name.Replace(ch, '_');
            if (name.EndsWith(".zxsav", StringComparison.OrdinalIgnoreCase))
                name = name.Substring(0, name.Length - 6);

            string savesDir = GameBridge.GetSavesDirectory();
            if (string.IsNullOrEmpty(savesDir))
                throw new InvalidOperationException("Saves directory unavailable");
            if (!Directory.Exists(savesDir))
                Directory.CreateDirectory(savesDir);

            string fullPath = Path.Combine(savesDir, name + ".zxsav");
            if (Sync.FactionOwnershipTracker.IsInitialized && Sync.FactionOwnershipTracker.ActivePlayerCount >= 2)
                Sync.FactionOwnershipTracker.SaveToLevelScriptVariables();
            else if (Sync.FactionOwnershipTracker.IsModCreatedLevel)
                Sync.FactionOwnershipTracker.SaveOriginMetaToLevelScriptVariables();

            GameBridge.WriteSaveFile(fullPath);
            long size = File.Exists(fullPath) ? new FileInfo(fullPath).Length : 0L;
            return new Dictionary<string, object>
            {
                ["ok"] = size > 0,
                ["path"] = fullPath,
                ["sizeBytes"] = size
            };
        }

        private static object CoopTechDiagTool(Dictionary<string, object> args)
        {
            var res = new Dictionary<string, object>
            {
                ["featureEnabled"] = Sync.CoopTechManager.IsFeatureEnabled,
                ["isModCreatedLevel"] = Sync.FactionOwnershipTracker.IsModCreatedLevel,
                ["isMultiFaction"] = Sync.CoopSessionManager.IsMultiFactionActive,
                ["balancePreset"] = Patches.MultiWaveSwarmContext.ResolveEffectiveBalancePreset().ToString(),
                ["academyEverCompleted"] = Sync.CoopTechManager.AcademyEverCompleted,
                ["spireEverCompleted"] = Sync.CoopTechManager.SpireEverCompleted,
                ["p1GridMobility"] = Sync.CoopTechManager.HasTech(1, Sync.CoopTechKind.GridMobility),
                ["p1ShockSuppression"] = Sync.CoopTechManager.HasTech(1, Sync.CoopTechKind.ShockSuppression),
                ["p1MechOilEfficiency"] = Sync.CoopTechManager.HasTech(1, Sync.CoopTechKind.MechOilEfficiency),
                ["p1AcidResistantCoating"] = Sync.CoopTechManager.HasTech(1, Sync.CoopTechKind.AcidResistantCoating),
                ["p2GridMobility"] = Sync.CoopTechManager.HasTech(2, Sync.CoopTechKind.GridMobility),
                ["p2ShockSuppression"] = Sync.CoopTechManager.HasTech(2, Sync.CoopTechKind.ShockSuppression),
                ["p2MechOilEfficiency"] = Sync.CoopTechManager.HasTech(2, Sync.CoopTechKind.MechOilEfficiency),
                ["p2AcidResistantCoating"] = Sync.CoopTechManager.HasTech(2, Sync.CoopTechKind.AcidResistantCoating),
                ["oilProd"] = GameBridge.GetLevelStateOilProduction(),
                ["oilProdRes"] = GameBridge.GetLevelStateOilProductionReserved(),
                ["hash"] = Sync.CoopTechManager.ComputeHash().ToString("X16")
            };

            var game = DXGame.Current;
            if (game == null) return res;

            ulong inspectId = GetULong(args, "inspectBuildingId", 0UL);
            if (inspectId != 0UL)
            {
                var ent = game.GetEntityByID(inspectId);
                if (ent != null)
                {
                    var cmds = new List<Dictionary<string, object>>();
                    object cmdable = GameBridge.GetCommandableObject(ent);
                    if (cmdable != null)
                    {
                        var mBuild = HarmonyLib.AccessTools.Method(GameBridge.TypeCCommandable, ObfuscatedSymbols.Method_CCommandable_BuildAvailableCmds, new[] { GameBridge.TypeZXEntity });
                        var mVis = HarmonyLib.AccessTools.Method(GameBridge.TypeZXCommand, ObfuscatedSymbols.Method_ZXCommand_IsVisible, new[] { GameBridge.TypeZXEntity });
                        var mCan = HarmonyLib.AccessTools.Method(GameBridge.TypeZXCommand, ObfuscatedSymbols.Method_ZXCommand_CanExecute, new[] { GameBridge.TypeZXEntity });
                        var mTitle = HarmonyLib.AccessTools.Method(GameBridge.TypeZXCommand, ObfuscatedSymbols.Method_ZXCommand_GetTitle, new[] { GameBridge.TypeZXEntity });
                        var mHelp = HarmonyLib.AccessTools.Method(GameBridge.TypeZXCommand, ObfuscatedSymbols.Method_ZXCommand_GetHelp, new[] { GameBridge.TypeZXEntity });
                        if (mBuild?.Invoke(cmdable, new object[] { ent }) is IList list)
                        {
                            for (int i = 0; i < list.Count; i++)
                            {
                                object c = list[i];
                                if (c == null) continue;
                                int cid = GameBridge.GetCommandId(c);
                                bool vis = mVis != null && (bool)mVis.Invoke(c, new object[] { ent });
                                bool can = vis && mCan != null && (bool)mCan.Invoke(c, new object[] { ent });
                                string title = mTitle?.Invoke(c, new object[] { ent }) as string ?? c.GetType().Name;
                                int pos = GameBridge.GetCommandPanelPosition(c);
                                string err = null;
                                if (vis && mHelp != null)
                                {
                                    object help = mHelp.Invoke(c, new object[] { ent });
                                    if (help != null)
                                        err = help.GetType().GetProperty("Error")?.GetValue(help, null) as string;
                                }
                                cmds.Add(new Dictionary<string, object>
                                {
                                    ["id"] = cid,
                                    ["hexId"] = "0x" + cid.ToString("X"),
                                    ["type"] = c.GetType().Name,
                                    ["isCustomTech"] = Sync.CoopTechManager.IsCustomTechCommandId(cid),
                                    ["title"] = title,
                                    ["panelPosition"] = pos,
                                    ["visible"] = vis,
                                    ["canExecute"] = can,
                                    ["error"] = err ?? string.Empty
                                });
                            }
                        }
                    }
                    res["buildingCommands"] = cmds;
                }
            }

            ulong speedEntId = GetULong(args, "probeUnitId", 0UL);
            if (speedEntId != 0UL)
            {
                var ent = game.GetEntityByID(speedEntId);
                if (ent != null)
                {
                    object mov = GameBridge.TypeCMovable != null ? GameBridge.FindComponent(ent, GameBridge.TypeCMovable) : null;
                    float spd = 0f;
                    if (mov != null)
                    {
                        var mSpd = HarmonyLib.AccessTools.Method(GameBridge.TypeCMovable, ObfuscatedSymbols.Method_CMovable_ComputeSpeed, Type.EmptyTypes);
                        if (mSpd != null) spd = (float)mSpd.Invoke(mov, null);
                    }
                    res["unitType"] = ent.GetType().Name;
                    res["unitCellX"] = ent.CellX;
                    res["unitCellY"] = ent.CellY;
                    res["unitInDetEnergyGrid"] = Sync.CoopTechManager.IsCellInDeterministicEnergyGrid(ent.CellX, ent.CellY);
                    res["unitComputedSpeed"] = spd;
                    res["unitLife"] = GameBridge.GetLifeValue(ent);
                }
            }

            // Optional controlled test probes (must be called identically on Host & Client when paused if lockstep continues)
            ulong venomTargetId = GetULong(args, "testVenomTargetId", 0UL);
            int venomRawDmg = GetInt(args, "testVenomDamage", 0);
            if (venomTargetId != 0UL && venomRawDmg > 0)
            {
                var target = game.GetEntityByID(venomTargetId);
                if (target != null)
                {
                    object lifeComp = GameBridge.TypeCLife != null ? GameBridge.FindComponent(target, GameBridge.TypeCLife) : null;
                    var fPendingDelta = lifeComp != null
                        ? GameBridge.TypeCLife.GetField(ObfuscatedSymbols.Field_CLife_PendingDelta, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                        : null;
                    int pendingBefore = fPendingDelta != null ? (int)fPendingDelta.GetValue(lifeComp) : 0;
                    int before = GameBridge.GetLifeValue(target) + pendingBefore;
                    Type tDmgType = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXDamageType);
                    var mApply = lifeComp != null && tDmgType != null
                        ? HarmonyLib.AccessTools.Method(GameBridge.TypeCLife, ObfuscatedSymbols.Method_CLife_ApplyDamage, new[] { typeof(int), typeof(bool), tDmgType })
                        : null;
                    if (mApply != null)
                        mApply.Invoke(lifeComp, new object[] { venomRawDmg, false, ZX.ZXDamageType.ZombieVenom });
                    int pendingAfter = fPendingDelta != null ? (int)fPendingDelta.GetValue(lifeComp) : 0;
                    int after = GameBridge.GetLifeValue(target) + pendingAfter;
                    res["venomLifeBefore"] = before;
                    res["venomLifeAfter"] = after;
                    res["venomActualDamage"] = before - after;
                }
            }

            ulong shockTowerId = GetULong(args, "testShockTowerId", 0UL);
            ulong shockTargetId = GetULong(args, "testShockTargetId", 0UL);
            if (shockTowerId != 0UL && shockTargetId != 0UL)
            {
                var tower = game.GetEntityByID(shockTowerId);
                var z = game.GetEntityByID(shockTargetId);
                if (tower != null && z != null)
                {
                    Sync.CoopTechManager.ApplyShockSlowAtk(tower, z);
                    int curTick = game.IAIterationInt;
                    bool active = Sync.CoopTechManager.IsShockSlowAtkActive(z.ID, curTick);
                    res["shockDebuffActive"] = active;
                    res["shockTargetType"] = z.GetType().Name;
                }
            }

            if (GetBool(args, "testTrigger8h", false))
            {
                if (Sync.CoopSessionManager.IsMultiFactionActive && Sync.FactionContextManager.IsInitialized)
                {
                    byte pid = (byte)GetInt(args, "playerId", 1);
                    Sync.FactionContextManager.Execute8HourStepForPlayer(pid);
                }
                else
                {
                    var m8h = GameBridge.LevelStateType != null
                        ? HarmonyLib.AccessTools.Method(GameBridge.LevelStateType, ObfuscatedSymbols.Method_LevelState_8hStep, new[] { typeof(int) })
                        : null;
                    object ls = GameBridge.CurrentLevelState;
                    if (m8h != null && ls != null)
                        m8h.Invoke(ls, new object[] { 0 });
                }
                GameBridge.ReadRawLevelEconomyState(out var after8h);
                res["oilAfter8h"] = after8h.Oil;
                res["oilProdAfter8h"] = after8h.OilProd;
            }

            // Probe vanilla ZombieVenom attack damage & attack cycle for Doc 25 baseline audit
            if (GetBool(args, "dumpVenomAttack", false))
            {
                var allCmds = GameBridge.GetAllGameCommandsList();
                var venomInfo = new List<string>();
                if (allCmds != null)
                {
                    foreach (object c in allCmds)
                    {
                        if (c == null) continue;
                        string n = c.GetType().Name;
                        if (n.IndexOf("Venom", StringComparison.OrdinalIgnoreCase) >= 0
                            || n.IndexOf("Zombie", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            int cyc = GameBridge.TryGetCommandAttackCycleMs(c);
                            object dp = HarmonyLib.AccessTools.Method(GameBridge.TypeZXCommand, ObfuscatedSymbols.Method_ZXEntity_GetDefaultParams, Type.EmptyTypes)?.Invoke(c, null);
                            int dmg = 0;
                            if (dp != null)
                            {
                                var pDmg = dp.GetType().GetProperty("AttackDamage");
                                if (pDmg != null) dmg = Convert.ToInt32(pDmg.GetValue(dp, null));
                            }
                            venomInfo.Add($"{n}(dmg={dmg},cycleMs={cyc})");
                        }
                    }
                }
                res["zombieAttackCmds"] = venomInfo;
            }

            return res;
        }

        private static string ErrorResponse(long id, string message)
        {
            var payload = new Dictionary<string, object> { ["id"] = id, ["ok"] = false, ["error"] = message ?? "unknown error" };
            return _json.Serialize(payload);
        }

        private static object RingBenchTool(Dictionary<string, object> args)
        {
            string action = (GetStr(args, "action") ?? "stats").Trim().ToLowerInvariant();
            switch (action)
            {
                case "init_ownership":
                    return RingBench.PrepareOwnershipForSolo();
                case "setup":
                    int count = GetInt(args, "unitCount", 2000);
                    int fakeBld = GetInt(args, "fakeBuildings", 0);
                    float camW = GetFloat(args, "camWidth", 72f);
                    float clearR = GetFloat(args, "clearRadius", 65f);
                    bool protect = GetBool(args, "protectBenchUnits", true);
                    return RingBench.Setup(count, fakeBld, camW, clearR, protect);
                case "config":
                    string mode = GetStr(args, "mode");
                    int cap = GetInt(args, "ringCap", -1);
                    bool reset = GetBool(args, "resetStats", true);
                    return RingBench.Configure(mode, cap, reset);
                case "stats":
                    return RingBench.GetStats();
                default:
                    throw new ArgumentException($"Unknown ring_bench action '{action}'");
            }
        }

        private static object SwarmOptConfigTool(Dictionary<string, object> args)
        {
            string preset = GetStr(args, "preset");
            if (!string.IsNullOrWhiteSpace(preset))
            {
                TestHarnessConfig.ApplyRuntimeSwarmOptPreset(preset);
            }

            bool? m1 = args != null && args.ContainsKey("m1") ? (bool?)GetBool(args, "m1", TestHarnessConfig.OptPhys1uReject) : null;
            bool? m2 = args != null && args.ContainsKey("m2") ? (bool?)GetBool(args, "m2", TestHarnessConfig.OptPhysBridgePar) : null;
            bool? m3 = args != null && args.ContainsKey("m3") ? (bool?)GetBool(args, "m3", TestHarnessConfig.OptFlatMarch) : null;
            bool? m4 = args != null && args.ContainsKey("m4") ? (bool?)GetBool(args, "m4", TestHarnessConfig.OptHumanWatchPar) : null;
            bool? m4Pre = args != null && args.ContainsKey("m4Precomp") ? (bool?)GetBool(args, "m4Precomp", TestHarnessConfig.OptHumanWatchPrecomp) : null;
            bool? m5 = args != null && args.ContainsKey("m5") ? (bool?)GetBool(args, "m5", TestHarnessConfig.OptWaveMetering) : null;
            bool? m5Stag = args != null && args.ContainsKey("m5RoamerStagger") ? (bool?)GetBool(args, "m5RoamerStagger", TestHarnessConfig.OptRoamerStagger) : null;
            bool? m6 = args != null && args.ContainsKey("m6") ? (bool?)GetBool(args, "m6", TestHarnessConfig.OptFarKinematic) : null;
            int? cap = args != null && args.ContainsKey("waveActiveCap") ? (int?)GetInt(args, "waveActiveCap", TestHarnessConfig.WaveActiveCap) : null;
            int? farKinMin = args != null && args.ContainsKey("farKinematicMinActive") ? (int?)GetInt(args, "farKinematicMinActive", TestHarnessConfig.FarKinematicMinActive) : null;

            if (m1.HasValue || m2.HasValue || m3.HasValue || m4.HasValue || m4Pre.HasValue || m5.HasValue || m5Stag.HasValue || m6.HasValue || cap.HasValue || farKinMin.HasValue)
            {
                TestHarnessConfig.ApplyRuntimeSwarmOptOverrides(m1, m2, m3, m4, m5, m6, cap, m4Pre, m5Stag, farKinMin);
            }

            if ((GetBool(args, "flushKinematic", false) || !Determinism.SwarmAlgorithmicOptManager.OptFarKinematicActive)
                && !Determinism.LockstepClock.InPhysicsStep)
            {
                Determinism.SwarmAlgorithmicOptManager.FlushAllKinematicBodiesToPhysics();
                Determinism.ZombieSimulationLodManager.FlushAllDormantBucketsAndRestoreMasks();
            }

            if (GetBool(args, "resetCounters", false))
            {
                Determinism.SwarmAlgorithmicOptManager.ResetPerfCounters();
            }

            return Determinism.SwarmAlgorithmicOptManager.CollectDiagnostics();
        }

        private static string GetStr(Dictionary<string, object> d, string key)
        {
            if (d == null || !d.TryGetValue(key, out object v) || v == null) return null;
            return Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        private static bool GetBool(Dictionary<string, object> d, string key, bool fallback)
        {
            if (d == null || !d.TryGetValue(key, out object v) || v == null) return fallback;
            try { return Convert.ToBoolean(v, CultureInfo.InvariantCulture); } catch { return fallback; }
        }

        private static int GetInt(Dictionary<string, object> d, string key, int fallback)
        {
            if (d == null || !d.TryGetValue(key, out object v) || v == null) return fallback;
            try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); } catch { return fallback; }
        }

        private static long GetLong(Dictionary<string, object> d, string key, long fallback)
        {
            if (d == null || !d.TryGetValue(key, out object v) || v == null) return fallback;
            try { return Convert.ToInt64(v, CultureInfo.InvariantCulture); } catch { return fallback; }
        }

        private static float GetFloat(Dictionary<string, object> d, string key, float fallback = 0f)
        {
            if (d == null || !d.TryGetValue(key, out object v) || v == null) return fallback;
            try { return Convert.ToSingle(v, CultureInfo.InvariantCulture); } catch { return fallback; }
        }

        private static ulong GetULong(Dictionary<string, object> d, string key, ulong fallback)
        {
            if (d == null || !d.TryGetValue(key, out object v) || v == null) return fallback;
            try { return Convert.ToUInt64(v, CultureInfo.InvariantCulture); } catch { return fallback; }
        }

        private static ulong[] GetULongArray(Dictionary<string, object> d, string key)
        {
            if (d == null || !d.TryGetValue(key, out object v) || v == null)
                return Array.Empty<ulong>();

            if (v is IEnumerable en && !(v is string))
            {
                var list = new List<ulong>();
                foreach (object item in en)
                {
                    if (item == null) continue;
                    try { list.Add(Convert.ToUInt64(item, CultureInfo.InvariantCulture)); } catch { }
                }
                return list.ToArray();
            }

            try { return new[] { Convert.ToUInt64(v, CultureInfo.InvariantCulture) }; } catch { return Array.Empty<ulong>(); }
        }

        private static object TestVlanMultipathTool()
        {
            var seqTx = new Networking.MultipathCmdSequencer("SelfTestTx");
            var seqRx = new Networking.MultipathCmdSequencer("SelfTestRx");
            var deliveredOrder = new List<int>();

            void Feed(byte pathTag, byte[] env)
            {
                using (var ms = new MemoryStream(env, false))
                using (var br = new BinaryReader(ms))
                {
                    seqRx.ReceiveEnvelope(1, pathTag, br, (_, pktType, r) =>
                    {
                        if (pktType == Networking.PacketType.TurnInputBroadcast)
                            deliveredOrder.Add(r.ReadInt32());
                    });
                }
            }

            // 1. Out-of-order + duplicate + failover replay verification (50 commands)
            var envs = new List<byte[]>(50);
            for (int i = 1; i <= 50; i++)
            {
                byte[] inner = BitConverter.GetBytes(i);
                envs.Add(seqTx.WrapOutbound(2, Networking.PacketType.TurnInputBroadcast, inner, out _));
            }

            // Deliver out-of-order on secondary (#3, #2, #1), then duplicates on primary (#1, #2, #3)
            Feed(1, envs[2]);
            Feed(1, envs[1]);
            int countBeforeHead = deliveredOrder.Count; // Must be 0 (strict FIFO hold!)
            Feed(1, envs[0]);
            int countAfterHead = deliveredOrder.Count;  // Must be 3 ([1,2,3] flushed in order!)
            Feed(0, envs[0]);
            Feed(0, envs[1]);
            Feed(0, envs[2]);

            // Deliver #4..#35 mixed, skip #36..#40 (simulating dead TCP kernel buffer), deliver #41..#50 on secondary,
            // then replay tail via GetRecentEnvelopesForFailover!
            for (int i = 3; i < 35; i++)
            {
                Feed((byte)(i % 2), envs[i]);
                Feed((byte)(1 - (i % 2)), envs[i]);
            }
            for (int i = 40; i < 50; i++)
                Feed(1, envs[i]);

            int countDuringDeadTcpGap = deliveredOrder.Count; // Must be 35 (41..50 held waiting for 36..40!)
            var replayTail = seqTx.GetRecentEnvelopesForFailover(2);
            for (int i = 0; i < replayTail.Count; i++)
                Feed(2, replayTail[i]);

            bool strictFifoExact = deliveredOrder.Count == 50 && countBeforeHead == 0 && countAfterHead == 3 && countDuringDeadTcpGap == 35;
            for (int i = 0; i < deliveredOrder.Count && strictFifoExact; i++)
            {
                if (deliveredOrder[i] != i + 1)
                    strictFifoExact = false;
            }

            // 2. Real OS Socket LanTcpUpgradeManager (VirtualLan) 3-strike backoff, circuit-breaker & Direct coexistence
            const ulong hostSteam = 76561198000000001UL;
            const ulong clientSteam = 76561198000000002UL;
            bool holdDirectWhenVlan = true;
            double cd1Ms = 0, cd2Ms = 0, cd3Ms = 0;
            bool cbAfter1 = false, cbAfter2 = false, cbAfter3 = false;
            bool reconnectedWhileCircuitBroken = false;

            using (var hostLan = new Networking.LanTcpUpgradeManager(isHost: true))
            using (var clientLan = new Networking.LanTcpUpgradeManager(isHost: false))
            {
                hostLan.SetLocalIdentity(1, hostSteam);
                clientLan.SetLocalIdentity(2, clientSteam);
                hostLan.ValidateRemotePeerFunc = (claimed, sid) => sid == clientSteam ? (byte)2 : (byte)0;
                clientLan.ValidateRemotePeerFunc = (claimed, sid) => sid == hostSteam ? (byte)1 : (byte)0;
                hostLan.PeerCutoverNeeded = pid => hostLan.EnableTxAfterBarrier(pid);
                clientLan.PeerCutoverNeeded = pid => clientLan.EnableTxAfterBarrier(pid);

                var hostVlanCands = new List<Networking.DirectEndpointCandidate>
                {
                    new Networking.DirectEndpointCandidate
                    {
                        Kind = Networking.DirectCandidateKind.VirtualLan,
                        Address = IPAddress.Loopback,
                        Port = hostLan.ListenPort
                    }
                };
                var clientVlanCands = new List<Networking.DirectEndpointCandidate>
                {
                    new Networking.DirectEndpointCandidate
                    {
                        Kind = Networking.DirectCandidateKind.VirtualLan,
                        Address = IPAddress.Loopback,
                        Port = clientLan.ListenPort
                    }
                };

                // Connect #1
                clientLan.SetRemotePeerCandidates(1, hostLan.SessionToken, hostVlanCands);
                hostLan.SetRemotePeerCandidates(2, hostLan.SessionToken, clientVlanCands);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 2500 && (!hostLan.IsPeerActive(2) || !clientLan.IsPeerActive(1)))
                {
                    hostLan.PollHealthAndRetries();
                    clientLan.PollHealthAndRetries();
                    Thread.Sleep(25);
                }

                holdDirectWhenVlan = hostLan.ShouldHoldDirectCutover(2);

                // Strike 1 demotion
                hostLan.DemotePeerSession(2, "test-strike-1");
                hostLan.TryGetPeerDiagnosticCounters(2, out _, out cbAfter1, out cd1Ms);

                // Re-establish on client->host to test Strike 2 & Strike 3 escalation + inbound circuit-breaker rejection
                clientLan.DemotePeerSession(1, "reset-client-1");
                // Fast-forward: simulate Strike 2 & Strike 3 via inbound reconnect before Host CB trips
                using (var rawProbe2 = new TcpClient())
                {
                    // Strike 2: connect inbound while CB is still false (strikes == 1)
                    clientLan.SetRemotePeerCandidates(1, hostLan.SessionToken, hostVlanCands);
                }
                // Wait or directly verify DemotePeerSession escalation on a fresh session
                using (var tcpIn2 = new TcpClient(AddressFamily.InterNetwork))
                {
                    tcpIn2.Connect(IPAddress.Loopback, hostLan.ListenPort);
                    SendRawLanTcpHandshake(tcpIn2.GetStream(), hostLan.SessionToken, 2, clientSteam, Networking.DirectCandidateKind.VirtualLan);
                    Thread.Sleep(60);
                    hostLan.DemotePeerSession(2, "test-strike-2");
                    hostLan.TryGetPeerDiagnosticCounters(2, out _, out cbAfter2, out cd2Ms);
                }
                using (var tcpIn3 = new TcpClient(AddressFamily.InterNetwork))
                {
                    tcpIn3.Connect(IPAddress.Loopback, hostLan.ListenPort);
                    SendRawLanTcpHandshake(tcpIn3.GetStream(), hostLan.SessionToken, 2, clientSteam, Networking.DirectCandidateKind.VirtualLan);
                    Thread.Sleep(60);
                    hostLan.DemotePeerSession(2, "test-strike-3");
                    hostLan.TryGetPeerDiagnosticCounters(2, out _, out cbAfter3, out cd3Ms);
                }

                // Attempt inbound VirtualLan commit while circuit-breaker is tripped -> MUST be rejected!
                using (var tcpBlocked = new TcpClient(AddressFamily.InterNetwork))
                {
                    tcpBlocked.Connect(IPAddress.Loopback, hostLan.ListenPort);
                    reconnectedWhileCircuitBroken = SendRawLanTcpHandshake(
                        tcpBlocked.GetStream(),
                        hostLan.SessionToken,
                        2,
                        clientSteam,
                        Networking.DirectCandidateKind.VirtualLan);
                }
            }

            return new Dictionary<string, object>
            {
                ["strictFifoExact"] = strictFifoExact,
                ["deliveredCount"] = deliveredOrder.Count,
                ["countBeforeHead"] = countBeforeHead,
                ["countAfterHead"] = countAfterHead,
                ["countDuringDeadTcpGap"] = countDuringDeadTcpGap,
                ["holdDirectWhenVlan"] = holdDirectWhenVlan,
                ["cd1Ms"] = Math.Round(cd1Ms, 0),
                ["cd2Ms"] = Math.Round(cd2Ms, 0),
                ["cd3Ms"] = Math.Round(cd3Ms, 0),
                ["cbAfter1"] = cbAfter1,
                ["cbAfter2"] = cbAfter2,
                ["cbAfter3"] = cbAfter3,
                ["reconnectedWhileCircuitBroken"] = reconnectedWhileCircuitBroken
            };
        }

        private static bool SendRawLanTcpHandshake(
            NetworkStream ns,
            ulong sessionToken,
            byte localPid,
            ulong localSteamId,
            Networking.DirectCandidateKind kind)
        {
            ns.ReadTimeout = 800;
            ns.WriteTimeout = 800;
            byte[] probe = new byte[26];
            probe[0] = 0x54; probe[1] = 0x42; probe[2] = 0x4C; probe[3] = 0x50; // 'TBLP'
            Buffer.BlockCopy(BitConverter.GetBytes(sessionToken), 0, probe, 4, 8);
            probe[12] = localPid;
            probe[13] = 1;
            Buffer.BlockCopy(BitConverter.GetBytes(localSteamId), 0, probe, 14, 8);
            probe[22] = (byte)kind;
            probe[23] = 0; // clientInitiated
            ns.Write(probe, 0, probe.Length);
            ns.Flush();

            byte[] ack = new byte[16];
            int r = 0;
            while (r < 16)
            {
                int n = ns.Read(ack, r, 16 - r);
                if (n <= 0) return false;
                r += n;
            }
            if (ack[13] != 1) return false;

            byte[] commit = new byte[8];
            commit[0] = 0x54; commit[1] = 0x42; commit[2] = 0x4C; commit[3] = 0x43; // 'TBLC'
            commit[4] = (byte)kind;
            ns.Write(commit, 0, commit.Length);
            ns.Flush();

            byte[] commitAck = new byte[8];
            r = 0;
            while (r < 8)
            {
                int n = ns.Read(commitAck, r, 8 - r);
                if (n <= 0) return false;
                r += n;
            }
            return commitAck[4] == 1;
        }

        private static object ExecuteTowerGarrisonTool(Dictionary<string, object> args)
        {
            bool onePerEmpty = GetBool(args, "onePerEmpty", false);
            bool shift = GetBool(args, "shift", false);
            bool ignoreRadiusForPair = GetBool(args, "ignoreRadiusForPair", true);
            float? radius = args != null && args.ContainsKey("radius") ? (float?)GetFloat(args, "radius") : null;
            ulong[] unitIds = args != null && args.ContainsKey("unitIds") ? GetULongArray(args, "unitIds") : null;
            ulong[] towerIds = args != null && args.ContainsKey("towerIds") ? GetULongArray(args, "towerIds") : null;

            var res = TowerGarrisonManager.ExecuteAutoGarrison(onePerEmpty, shift, radius, unitIds, towerIds, ignoreRadiusForPair);
            var assignedUnitIds = new List<string>();
            if (res.AssignedUnitIds != null)
            {
                for (int i = 0; i < res.AssignedUnitIds.Count; i++)
                    assignedUnitIds.Add(res.AssignedUnitIds[i].ToString(CultureInfo.InvariantCulture));
            }
            return new Dictionary<string, object>
            {
                ["handled"] = res.Handled,
                ["mode"] = res.Mode ?? "none",
                ["assignedOwnTowers"] = res.AssignedOwnTowers,
                ["assignedAllyTowers"] = res.AssignedAllyTowers,
                ["totalAssigned"] = res.TotalAssigned,
                ["commandsDispatched"] = res.CommandsDispatched,
                ["assignedUnitIds"] = assignedUnitIds
            };
        }

        private static object ExecuteTowerUngarrisonTool(Dictionary<string, object> args)
        {
            float? radius = args != null && args.ContainsKey("radius") ? (float?)GetFloat(args, "radius") : null;
            ulong[] towerIds = args != null && args.ContainsKey("towerIds") ? GetULongArray(args, "towerIds") : null;
            PointF? center = (args != null && args.ContainsKey("x") && args.ContainsKey("y"))
                ? (PointF?)new PointF(GetFloat(args, "x"), GetFloat(args, "y"))
                : null;

            var res = TowerGarrisonManager.ExecuteAutoUngarrison(radius, towerIds, center);
            return new Dictionary<string, object>
            {
                ["handled"] = res.Handled,
                ["scope"] = res.Scope ?? "none",
                ["extractedFromOwnTowers"] = res.ExtractedFromOwnTowers,
                ["extractedFromAllyTowers"] = res.ExtractedFromAllyTowers,
                ["totalExtracted"] = res.TotalExtracted,
                ["commandsDispatched"] = res.CommandsDispatched
            };
        }

        private static object GetTowerSlotsTool(Dictionary<string, object> args)
        {
            ulong towerId = GetULong(args, "towerId", 0);
            if (towerId == 0UL) throw new ArgumentException("towerId is required");

            var tower = DXGame.Current?.GetEntityByID(towerId);
            if (tower == null || tower.Disposed)
                return new Dictionary<string, object> { ["found"] = false, ["towerId"] = towerId };

            if (!GameBridge.TryGetUnitsHolderInfo(tower, out _, out int totalSlots, out int usedSlots))
                return new Dictionary<string, object> { ["found"] = true, ["isUnitsHolder"] = false, ["towerId"] = towerId };

            var slots = new List<Dictionary<string, object>>(totalSlots);
            for (int i = 0; i < totalSlots; i++)
            {
                DXEntity u = GameBridge.GetUnitsHolderSlotEntity(tower, i);
                slots.Add(new Dictionary<string, object>
                {
                    ["slot"] = i,
                    ["occupied"] = u != null && !u.Disposed,
                    ["unitId"] = (u != null && !u.Disposed) ? u.ID : 0UL,
                    ["unitType"] = (u != null && !u.Disposed) ? u.GetType().Name : string.Empty,
                    ["unitOwner"] = (u != null && !u.Disposed && CoopSessionManager.IsMultiFactionActive)
                        ? (int)FactionOwnershipTracker.PeekOwnerReadOnly(u)
                        : 0
                });
            }

            return new Dictionary<string, object>
            {
                ["found"] = true,
                ["isUnitsHolder"] = true,
                ["towerId"] = towerId,
                ["towerType"] = tower.GetType().Name,
                ["towerOwner"] = CoopSessionManager.IsMultiFactionActive ? (int)FactionOwnershipTracker.PeekOwnerReadOnly(tower) : 0,
                ["totalSlots"] = totalSlots,
                ["usedSlots"] = usedSlots,
                ["slots"] = slots
            };
        }

        private static object TestDwellingTrainGuardTool(Dictionary<string, object> args)
        {
            string action = (GetStr(args, "action") ?? "inspect").Trim().ToLowerInvariant();
            var game = DXGame.Current;
            var level = DXLevel.Current;
            Type tDwelling = GameBridge.GameAssembly?.GetType("ZX.Entities.Dwelling");
            Type tLoco = GameBridge.TypeLocomotive;
            Type tCarriage = GameBridge.GameAssembly?.GetType("ZX.Entities.TrainCarriage");
            if (game == null || level == null || tDwelling == null || tLoco == null || tCarriage == null)
                return new Dictionary<string, object> { ["ok"] = false, ["error"] = "game/types unavailable" };

            if (action == "setup")
            {
                DXEntity targetDwelling = null;
                foreach (var d in game.EntitiesOfType(tDwelling))
                {
                    if (d != null && !d.Disposed && GameBridge.IsEntityEnabled(d))
                    {
                        targetDwelling = d;
                        break;
                    }
                }
                if (targetDwelling == null)
                    return new Dictionary<string, object> { ["ok"] = false, ["error"] = "no enabled Dwelling found" };

                DXEntityTemplate locoTmpl = null;
                DXEntityTemplate carTmpl = null;
                var proj = DXProject.Current;
                if (proj?.EntityTemplates != null)
                {
                    foreach (var tmpl in proj.EntityTemplates.Values)
                    {
                        if (tmpl?.Entity == null) continue;
                        Type et = tmpl.Entity.GetType();
                        if (locoTmpl == null && tLoco.IsAssignableFrom(et))
                            locoTmpl = tmpl;
                        else if (carTmpl == null && tCarriage.IsAssignableFrom(et) && !tLoco.IsAssignableFrom(et))
                            carTmpl = tmpl;
                    }
                }
                if (locoTmpl == null || carTmpl == null)
                {
                    foreach (var proto in game.EntitiesOfTemplates)
                    {
                        if (proto?.Template == null) continue;
                        Type et = proto.GetType();
                        if (locoTmpl == null && tLoco.IsAssignableFrom(et))
                            locoTmpl = proto.Template;
                        else if (carTmpl == null && tCarriage.IsAssignableFrom(et) && !tLoco.IsAssignableFrom(et))
                            carTmpl = proto.Template;
                    }
                }
                if (locoTmpl == null || carTmpl == null)
                    return new Dictionary<string, object> { ["ok"] = false, ["error"] = "locomotive/carriage template not found" };

                if (!GameBridge.SetLevelExtensionColonistsFromTrainForTest(true))
                    return new Dictionary<string, object> { ["ok"] = false, ["error"] = "failed setting ColonistsFromTrain=true" };

                float nCells = Math.Max(64f, level.NCells);
                var locoPos = new PointF(Math.Max(10f, targetDwelling.Position.X - 30f), Math.Max(10f, targetDwelling.Position.Y - 30f));
                var carPos = new PointF(Math.Min(nCells - 10f, targetDwelling.Position.X + 30f), Math.Min(nCells - 10f, targetDwelling.Position.Y + 30f));

                DXEntity loco = level.CreateEntity(locoTmpl, locoPos);
                if (loco == null)
                    return new Dictionary<string, object> { ["ok"] = false, ["error"] = "CreateEntity(Locomotive) returned null" };

                if (loco.Template != null && loco.Template.LevelZ_Offset != 0)
                {
                    loco.LevelZ_Offset = -loco.Template.LevelZ_Offset;
                    if (loco.SceneObject != null) loco.SceneObject.Z = loco.GetZ();
                }

                object carriagesObj = GameBridge.GetLocomotiveCarriagesForTest(loco);
                PropertyInfo pEntities = carriagesObj?.GetType().GetProperty("Entities", BindingFlags.Public | BindingFlags.Instance);
                IList carriageList = pEntities?.GetValue(carriagesObj) as IList;
                if (carriageList == null)
                    return new Dictionary<string, object> { ["ok"] = false, ["error"] = "Locomotive.Carriages.Entities unavailable" };

                var carIds = new List<string>(3);
                int minCarZ = int.MaxValue;
                for (int i = 0; i < 3; i++)
                {
                    var pt = new PointF(carPos.X + i * 2f, carPos.Y + i * 2f);
                    DXEntity car = level.CreateEntity(carTmpl, pt);
                    if (car == null) continue;
                    if (car.Template != null && car.Template.LevelZ_Offset != 0)
                    {
                        car.LevelZ_Offset = -car.Template.LevelZ_Offset;
                        if (car.SceneObject != null) car.SceneObject.Z = car.GetZ();
                    }
                    carriageList.Add(car);
                    carIds.Add(car.ID.ToString(CultureInfo.InvariantCulture));
                    int cz = car.SceneObject != null ? car.SceneObject.Z : car.GetZ();
                    if (cz < minCarZ) minCarZ = cz;
                }

                // Ensure Building.OnSceneAdded enters Dwelling.GetColonistStartPosition on reload.
                try
                {
                    if (GameBridge.TypeBuilding?.GetProperty("RefColonists")?.GetValue(targetDwelling) is IList refCols)
                        refCols.Clear();
                }
                catch { }

                int locoZ = loco.SceneObject != null ? loco.SceneObject.Z : loco.GetZ();
                int dwZ = targetDwelling.SceneObject != null ? targetDwelling.SceneObject.Z : targetDwelling.GetZ();
                return new Dictionary<string, object>
                {
                    ["ok"] = carIds.Count == 3 && locoZ < dwZ && dwZ < minCarZ,
                    ["dwellingId"] = targetDwelling.ID.ToString(CultureInfo.InvariantCulture),
                    ["dwellingType"] = targetDwelling.GetType().Name,
                    ["dwellingZ"] = dwZ,
                    ["locoId"] = loco.ID.ToString(CultureInfo.InvariantCulture),
                    ["locoZ"] = locoZ,
                    ["carriageIds"] = carIds,
                    ["carriageMinZ"] = minCarZ
                };
            }

            if (action == "inspect")
            {
                GameBridge.IsColonistsFromTrainSafeToCheck(out bool colonistsFromTrain);
                bool ready = GameBridge.AreAllLocomotiveCarriagesReadyForDwellingSpawn(out int unreadyLocos);

                int locoCount = 0;
                int totalCarriages = 0;
                int nullCarriages = 0;
                var carriageAreas = new List<RectangleF>();
                foreach (var loco in game.EntitiesOfType(tLoco))
                {
                    if (loco == null || loco.Disposed) continue;
                    locoCount++;
                    object carriagesObj = GameBridge.GetLocomotiveCarriagesForTest(loco);
                    IList entList = carriagesObj?.GetType().GetProperty("Entities", BindingFlags.Public | BindingFlags.Instance)?.GetValue(carriagesObj) as IList;
                    if (entList != null)
                    {
                        for (int i = 0; i < entList.Count; i++)
                        {
                            totalCarriages++;
                            if (entList[i] is DXEntity ce && !ce.Disposed)
                                carriageAreas.Add(ce.Area);
                            else
                                nullCarriages++;
                        }
                    }
                }

                bool spawnCallOk = false;
                bool spawnInCarriage = false;
                PointF spawnPt = PointF.Empty;
                MethodInfo mStartPos = HarmonyLib.AccessTools.Method(tDwelling, ObfuscatedSymbols.Method_Dwelling_GetColonistStartPos, Type.EmptyTypes);
                DXEntity sampleDwelling = null;
                foreach (var d in game.EntitiesOfType(tDwelling))
                {
                    if (d != null && !d.Disposed) { sampleDwelling = d; break; }
                }
                if (sampleDwelling != null && mStartPos != null)
                {
                    spawnPt = (PointF)mStartPos.Invoke(sampleDwelling, null);
                    spawnCallOk = true;
                    for (int i = 0; i < carriageAreas.Count; i++)
                    {
                        if (carriageAreas[i].Contains(spawnPt))
                        {
                            spawnInCarriage = true;
                            break;
                        }
                    }
                }

                return new Dictionary<string, object>
                {
                    ["ok"] = colonistsFromTrain && ready && locoCount >= 1 && totalCarriages == 3 && nullCarriages == 0 && spawnCallOk && spawnInCarriage,
                    ["colonistsFromTrain"] = colonistsFromTrain,
                    ["carriagesReady"] = ready,
                    ["unreadyLocos"] = unreadyLocos,
                    ["locoCount"] = locoCount,
                    ["totalCarriages"] = totalCarriages,
                    ["nullCarriages"] = nullCarriages,
                    ["spawnCallOk"] = spawnCallOk,
                    ["spawnInCarriage"] = spawnInCarriage,
                    ["spawnX"] = Math.Round(spawnPt.X, 2),
                    ["spawnY"] = Math.Round(spawnPt.Y, 2)
                };
            }

            if (action == "probe")
            {
                bool cftSafe = GameBridge.IsColonistsFromTrainSafeToCheck(out bool colonistsFromTrain);
                bool ready = GameBridge.AreAllLocomotiveCarriagesReadyForDwellingSpawn(out int unreadyLocos);

                var dwellingList = new List<Dictionary<string, object>>();
                int dwellingCount = 0;
                foreach (var d in game.EntitiesOfType(tDwelling))
                {
                    if (d == null || d.Disposed) continue;
                    dwellingCount++;
                    if (dwellingList.Count < 16)
                    {
                        bool enabled = GameBridge.IsEntityEnabled(d);
                        bool colAvail = false;
                        int refColCount = -1;
                        try { colAvail = (bool)(tDwelling.GetProperty("ColonistsAvailable")?.GetValue(d) ?? false); } catch { }
                        try
                        {
                            if (GameBridge.TypeBuilding?.GetProperty("RefColonists")?.GetValue(d) is IList refCols)
                                refColCount = refCols.Count;
                        }
                        catch { }
                        dwellingList.Add(new Dictionary<string, object>
                        {
                            ["id"] = d.ID.ToString(CultureInfo.InvariantCulture),
                            ["type"] = d.GetType().Name,
                            ["z"] = d.SceneObject != null ? d.SceneObject.Z : d.GetZ(),
                            ["drawingLayer"] = d.Template?.DrawingLayer.ToString() ?? string.Empty,
                            ["tmplLevelZ"] = d.Template?.LevelZ.ToString() ?? string.Empty,
                            ["tmplLevelZOffset"] = d.Template?.LevelZ_Offset ?? 0,
                            ["entLevelZOffset"] = d.LevelZ_Offset,
                            ["enabled"] = enabled,
                            ["colonistsAvailable"] = colAvail,
                            ["refColonistsCount"] = refColCount
                        });
                    }
                }

                var locoList = new List<Dictionary<string, object>>();
                foreach (var loco in game.EntitiesOfType(tLoco))
                {
                    if (loco == null || loco.Disposed) continue;
                    object carriagesObj = GameBridge.GetLocomotiveCarriagesForTest(loco);
                    var carInfoList = new List<Dictionary<string, object>>();
                    IList entList = carriagesObj?.GetType().GetProperty("Entities", BindingFlags.Public | BindingFlags.Instance)?.GetValue(carriagesObj) as IList;
                    if (entList != null)
                    {
                        for (int i = 0; i < entList.Count; i++)
                        {
                            if (entList[i] is DXEntity ce && !ce.Disposed)
                            {
                                carInfoList.Add(new Dictionary<string, object>
                                {
                                    ["id"] = ce.ID.ToString(CultureInfo.InvariantCulture),
                                    ["type"] = ce.GetType().Name,
                                    ["z"] = ce.SceneObject != null ? ce.SceneObject.Z : ce.GetZ(),
                                    ["drawingLayer"] = ce.Template?.DrawingLayer.ToString() ?? string.Empty,
                                    ["tmplLevelZOffset"] = ce.Template?.LevelZ_Offset ?? 0
                                });
                            }
                            else
                            {
                                carInfoList.Add(new Dictionary<string, object> { ["nullEntry"] = true });
                            }
                        }
                    }

                    bool started = false;
                    string idLine = string.Empty;
                    try
                    {
                        started = (bool)(tLoco.GetProperty("Started")?.GetValue(loco) ?? false);
                        idLine = tLoco.GetProperty("IDLine")?.GetValue(loco) as string ?? string.Empty;
                    }
                    catch { }

                    locoList.Add(new Dictionary<string, object>
                    {
                        ["id"] = loco.ID.ToString(CultureInfo.InvariantCulture),
                        ["z"] = loco.SceneObject != null ? loco.SceneObject.Z : loco.GetZ(),
                        ["drawingLayer"] = loco.Template?.DrawingLayer.ToString() ?? string.Empty,
                        ["tmplLevelZ"] = loco.Template?.LevelZ.ToString() ?? string.Empty,
                        ["tmplLevelZOffset"] = loco.Template?.LevelZ_Offset ?? 0,
                        ["entLevelZOffset"] = loco.LevelZ_Offset,
                        ["started"] = started,
                        ["idLine"] = idLine,
                        ["carriages"] = carInfoList
                    });
                }

                float colonyHours = -1f;
                var nextEvents = new List<Dictionary<string, object>>();
                object ls = GameBridge.CurrentLevelState;
                if (ls != null)
                {
                    try { colonyHours = Convert.ToSingle(ls.GetType().GetProperty("ColonyHours")?.GetValue(ls) ?? -1f); } catch { }
                    if (ls.GetType().GetProperty("LevelEvents")?.GetValue(ls) is IEnumerable evs)
                    {
                        foreach (object ev in evs)
                        {
                            if (ev == null) continue;
                            if (nextEvents.Count >= 12) break;
                            string evId = string.Empty;
                            float startH = -1f;
                            try
                            {
                                evId = ev.GetType().GetProperty("ID")?.GetValue(ev) as string ?? string.Empty;
                                startH = Convert.ToSingle(ev.GetType().GetProperty("StartTimeH")?.GetValue(ev) ?? -1f);
                            }
                            catch { }
                            nextEvents.Add(new Dictionary<string, object>
                            {
                                ["id"] = evId,
                                ["startTimeH"] = startH
                            });
                        }
                    }
                }

                return new Dictionary<string, object>
                {
                    ["ok"] = true,
                    ["campaignStartInProgress"] = GameBridge.CampaignStartInProgress,
                    ["campaignStartOk"] = GameBridge.CampaignStartLastOk,
                    ["campaignStartError"] = GameBridge.CampaignStartLastError ?? string.Empty,
                    ["missionId"] = GameBridge.CampaignStartMissionId ?? string.Empty,
                    ["missionName"] = GameBridge.CampaignStartMissionName ?? string.Empty,
                    ["cftSafe"] = cftSafe,
                    ["colonistsFromTrain"] = colonistsFromTrain,
                    ["carriagesReady"] = ready,
                    ["unreadyLocos"] = unreadyLocos,
                    ["colonyHours"] = colonyHours,
                    ["dwellingCount"] = dwellingCount,
                    ["dwellings"] = dwellingList,
                    ["locoCount"] = locoList.Count,
                    ["locomotives"] = locoList,
                    ["levelEvents"] = nextEvents
                };
            }

            throw new ArgumentException($"Unknown test_dwelling_train_guard action '{action}'");
        }

        private static object BatchUpgradeProbeTool(Dictionary<string, object> args)
        {
            string action = (GetStr(args, "action") ?? "inspect").ToLowerInvariant();
            string filterType = GetStr(args, "buildingType") ?? string.Empty;
            var game = DXGame.Current;
            if (game == null || GameBridge.CurrentLevelState == null)
                throw new InvalidOperationException("No active level loaded");

            if (TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive
                && TABCoopMod.Sync.FactionContextManager.IsInitialized)
            {
                TABCoopMod.Sync.FactionContextManager.SyncRestingOwnerIfIdle();
            }

            if (action == "batch_upgrade")
            {
                ulong[] ids = GetULongArray(args, "ids");
                if (ids == null || ids.Length == 0)
                    throw new ArgumentException("ids is required for batch_upgrade");

                GameBridge.ReadRawLevelEconomyState(out var ecoBefore);
                int attempted = 0;
                int skippedNotUpgradeable = 0;
                int capturedDelta = 0;
                var attemptedIds = new List<string>();
                var capturedIds = new List<string>();
                object cmdTarget = GameBridge.CreateCommandTarget(PointF.Empty, SizeF.Empty, PointF.Empty, 0UL);
                Action<NetCommand> captureHook = cmd =>
                {
                    capturedDelta++;
                    if (cmd?.ExecutorEntityIds != null)
                    {
                        foreach (ulong cid in cmd.ExecutorEntityIds)
                            capturedIds.Add(cid.ToString(CultureInfo.InvariantCulture));
                    }
                };

                CommandInterceptor.OnLocalCommandCaptured += captureHook;
                try
                {
                    foreach (ulong id in ids)
                    {
                        DXEntity ent = game.GetEntityByID(id);
                        if (ent == null || ent.Disposed)
                        {
                            skippedNotUpgradeable++;
                            continue;
                        }

                        object upgradeCmd = FindUpgradeCommand(ent);
                        if (upgradeCmd == null || !GameBridge.CanExecuteCommandOnEntity(upgradeCmd, ent))
                        {
                            skippedNotUpgradeable++;
                            continue;
                        }

                        // Mirrors ZXSystemGameLevel.#=zN0jTYBQMVgRf per-selected-entity loop.
                        attempted++;
                        attemptedIds.Add(id.ToString(CultureInfo.InvariantCulture));
                        GameBridge.ExecuteCommandOnEntity(upgradeCmd, ent, cmdTarget);
                    }
                }
                finally
                {
                    CommandInterceptor.OnLocalCommandCaptured -= captureHook;
                }

                return new Dictionary<string, object>
                {
                    ["ok"] = true,
                    ["attempted"] = attempted,
                    ["skippedNotUpgradeable"] = skippedNotUpgradeable,
                    ["capturedDelta"] = capturedDelta,
                    ["capturedIds"] = capturedIds,
                    ["attemptedIds"] = attemptedIds,
                    ["pendingCountAfterLoop"] = Patch_ZXCommand_Execute.PendingLedgerCountForTest,
                    ["economyBefore"] = EconomyToDict(ecoBefore)
                };
            }

            GameBridge.ReadRawLevelEconomyState(out var eco);
            var candidates = new List<Dictionary<string, object>>();
            var sorted = new List<DXEntity>();
            if (game.Entities != null)
            {
                foreach (var e in game.Entities)
                {
                    if (e == null || e.Disposed || !GameBridge.IsPlayerEntity(e)) continue;
                    if (!TABCoopMod.Sync.FactionOwnershipTracker.CanPlayerControl(CommandInterceptor.LocalPlayerId, e)) continue;
                    if (!string.IsNullOrEmpty(filterType)
                        && !string.Equals(e.GetType().Name, filterType, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(e.GetType().FullName, filterType, StringComparison.OrdinalIgnoreCase))
                        continue;
                    sorted.Add(e);
                }
            }
            sorted.Sort((a, b) => a.ID.CompareTo(b.ID));

            foreach (var e in sorted)
            {
                object upgradeCmd = FindUpgradeCommand(e);
                if (upgradeCmd == null) continue;
                bool canExec = GameBridge.CanExecuteCommandOnEntity(upgradeCmd, e);
                GameBridge.TryGetCommandResourceCost(upgradeCmd, e, out var cost);
                candidates.Add(new Dictionary<string, object>
                {
                    ["id"] = e.ID.ToString(CultureInfo.InvariantCulture),
                    ["type"] = e.GetType().Name,
                    ["canExecute"] = canExec,
                    ["costGold"] = cost.Gold,
                    ["costWood"] = cost.Wood,
                    ["costStone"] = cost.Stone,
                    ["costIron"] = cost.Iron,
                    ["costOil"] = cost.Oil,
                    ["costEnergy"] = cost.Energy
                });
            }

            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["economy"] = EconomyToDict(eco),
                ["candidateCount"] = candidates.Count,
                ["candidates"] = candidates
            };
        }

        private static object FindUpgradeCommand(DXEntity entity)
        {
            if (entity == null || GameBridge.TypeUpgrade == null) return null;
            var cmds = GameBridge.GetAvailableCommandsForEntity(entity);
            if (cmds == null) return null;
            foreach (object cmd in cmds)
            {
                if (cmd != null && GameBridge.TypeUpgrade.IsInstanceOfType(cmd))
                    return cmd;
            }
            return null;
        }

        private static Dictionary<string, object> EconomyToDict(GameBridge.RawLevelEconomyState eco)
        {
            return new Dictionary<string, object>
            {
                ["gold"] = eco.Gold,
                ["wood"] = eco.Wood,
                ["stone"] = eco.Stone,
                ["iron"] = eco.Iron,
                ["oil"] = eco.Oil,
                ["colonists"] = eco.Colonists,
                ["energyFree"] = eco.EnergySupply - eco.EnergyNeeded,
                ["foodFree"] = eco.FoodSupply - eco.FoodNeeded,
                ["workersFree"] = eco.WorkersSupply - eco.WorkersNeeded
            };
        }

        private static object TestStallTurnsTool(Dictionary<string, object> args)
        {
            double durationMs = Math.Max(0.0, Math.Min(30000.0, GetFloat(args, "durationMs", 0f)));
            double nowMs = DXHelper_Environment.Ticks;
            TestHarnessConfig.StallTurnsUntilMs = durationMs > 0.0 ? nowMs + durationMs : 0.0;
            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["durationMs"] = durationMs,
                ["untilMs"] = TestHarnessConfig.StallTurnsUntilMs,
                ["tick"] = CurrentTick()
            };
        }

        private static object BuildProbeTool(Dictionary<string, object> args)
        {
            string typeName = GetStr(args, "buildingType") ?? "ZX.Entities.WallWood";
            int requestedCount = Math.Max(1, Math.Min(100, GetInt(args, "count", 10)));
            int maxR = Math.Max(4, Math.Min(48, GetInt(args, "maxRadius", 32)));
            var game = DXGame.Current;
            if (game == null || GameBridge.CurrentLevelState == null)
                throw new InvalidOperationException("No active level loaded");

            if (TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive
                && TABCoopMod.Sync.FactionContextManager.IsInitialized)
            {
                TABCoopMod.Sync.FactionContextManager.SyncRestingOwnerIfIdle();
            }

            Type bt = GameBridge.GameAssembly?.GetType(typeName);
            if (bt == null) throw new ArgumentException($"unknown building type '{typeName}'");
            object buildCmd = GameBridge.GetBuildCommandForType(bt);
            if (buildCmd == null) throw new InvalidOperationException($"no Build command for '{typeName}'");

            byte playerId = CommandInterceptor.LocalPlayerId;
            DXEntity cc = TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive
                ? TABCoopMod.Sync.FactionOwnershipTracker.GetPrimaryCommandCenterForPlayer(playerId)
                : GameBridge.GetCommandCenterEntity();
            if (cc == null || cc.Disposed)
                throw new InvalidOperationException("CommandCenter not found");

            DXEntity tmpl = game.GetEntityFromType(bt) as DXEntity;
            int w = (tmpl != null && tmpl.CellSize.Width > 0) ? tmpl.CellSize.Width : 1;
            int h = (tmpl != null && tmpl.CellSize.Height > 0) ? tmpl.CellSize.Height : 1;
            var size = new SizeF(w, h);
            bool isOilProbe = string.Equals(typeName, "ZX.Entities.OilPlatform", StringComparison.Ordinal);
            bool isGateProbe = typeName.IndexOf("Gate", StringComparison.OrdinalIgnoreCase) >= 0;
            bool isTrapProbe = typeName.IndexOf("Trap", StringComparison.OrdinalIgnoreCase) >= 0;

            GameBridge.TryGetCommandResourceCost(buildCmd, cc, out var unitCost);
            GameBridge.ReadRawLevelEconomyState(out var ecoBefore);

            int cx = cc.Cell.X;
            int cy = cc.Cell.Y;
            var picked = new List<(PointF Pt, Rectangle Area)>();
            for (int r = 4; r <= maxR && picked.Count < requestedCount; r++)
            {
                for (int dx = -r; dx <= r && picked.Count < requestedCount; dx++)
                {
                    for (int dy = -r; dy <= r && picked.Count < requestedCount; dy++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r) continue;
                        int ix = cx + dx;
                        int iy = cy + dy;
                        int chkX = (w == 1) ? (ix - 1) : ix;
                        int chkY = (h == 1) ? (iy - 1) : iy;
                        if (!DXWorldGrid.ExistCell(chkX, chkY))
                            continue;
                        if (isOilProbe)
                        {
                            if (!DXWorldGrid.IsCellAvailable(chkX, chkY, 14336u)) continue;
                        }
                        else if (isTrapProbe)
                        {
                            if (!DXWorldGrid.IsCellAvailable(chkX, chkY)) continue;
                        }
                        else if (!isGateProbe && !DXWorldGrid.IsCellAvailable(chkX, chkY, 6145u))
                        {
                            continue;
                        }
                        var pt = new PointF(ix, iy);
                        if (!GameBridge.CanPlaceBuildingAtTarget(bt, pt, size, pt, playerId))
                            continue;
                        Rectangle rect = GameBridge.ResolveBuildCellArea(tmpl, pt, size, pt);
                        bool overlaps = false;
                        for (int k = 0; k < picked.Count; k++)
                        {
                            if (!rect.IsEmpty && picked[k].Area.IntersectsWith(rect))
                            {
                                overlaps = true;
                                break;
                            }
                        }
                        if (!overlaps)
                            picked.Add((pt, rect));
                    }
                }
            }

            int attempted = 0;
            int capturedDelta = 0;
            Action<NetCommand> captureHook = _ => capturedDelta++;
            CommandInterceptor.OnLocalCommandCaptured += captureHook;
            try
            {
                for (int i = 0; i < picked.Count; i++)
                {
                    attempted++;
                    object target = GameBridge.CreateCommandTarget(picked[i].Pt, size, picked[i].Pt, 0UL);
                    GameBridge.ExecuteCommandOnEntity(buildCmd, cc, target);
                }
            }
            finally
            {
                CommandInterceptor.OnLocalCommandCaptured -= captureHook;
            }

            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["buildingType"] = typeName,
                ["spotsFound"] = picked.Count,
                ["attempted"] = attempted,
                ["capturedDelta"] = capturedDelta,
                ["pendingCountAfterLoop"] = Patch_ZXCommand_Execute.PendingLedgerCountForTest,
                ["unitCostGold"] = unitCost.Gold,
                ["unitCostWood"] = unitCost.Wood,
                ["unitCostStone"] = unitCost.Stone,
                ["unitCostEnergy"] = unitCost.Energy,
                ["economyBefore"] = EconomyToDict(ecoBefore)
            };
        }

        private static object TestSpawnUnitsTool(Dictionary<string, object> args)
        {
            string unitType = GetStr(args, "unitType") ?? "ZX.Entities.Sniper";
            if (GameBridge.GameAssembly?.GetType(unitType) == null)
                throw new ArgumentException($"unknown unit type '{unitType}'");

            int count = Math.Max(1, Math.Min(2000, GetInt(args, "count", 50)));
            byte pid = (byte)GetInt(args, "playerId", CommandInterceptor.LocalPlayerId);
            int minR = Math.Max(0, GetInt(args, "minRadius", 4));
            int maxR = Math.Max(minR + 1, Math.Min(96, GetInt(args, "maxRadius", 38)));

            float x = GetFloat(args, "x", 0f);
            float y = GetFloat(args, "y", 0f);
            if (x <= 1f || y <= 1f)
            {
                DXEntity cc = Sync.CoopSessionManager.IsMultiFactionActive
                    ? Sync.FactionOwnershipTracker.GetPrimaryCommandCenterForPlayer(pid)
                    : GameBridge.GetCommandCenterEntity();
                if (cc == null || cc.Disposed)
                    throw new InvalidOperationException("CommandCenter not found and no x/y provided");
                x = cc.Position.X;
                y = cc.Position.Y;
            }

            var cmd = new NetCommand
            {
                Type = NetCommandType.TestSpawnUnits,
                PlayerId = pid,
                CommandId = count,
                BuildingTypeName = unitType,
                TargetPosition = new PointF(x, y),
                TargetSize = new SizeF(minR, maxR)
            };
            CommandInterceptor.Dispatch(cmd);
            return new Dictionary<string, object>
            {
                ["dispatched"] = true,
                ["unitType"] = unitType,
                ["count"] = count,
                ["playerId"] = pid,
                ["x"] = x,
                ["y"] = y,
                ["command"] = cmd.ToString()
            };
        }

        private static object TestPrepareMfFortressTool(Dictionary<string, object> args)
        {
            var game = DXGame.Current;
            if (game == null || game.Entities == null)
                throw new InvalidOperationException("No active level");

            float clearRadius = GetFloat(args, "clearRadius", 50f);
            int titanCount = Math.Max(0, Math.Min(200, GetInt(args, "titans", 20)));
            int sniperCount = Math.Max(0, Math.Min(1000, GetInt(args, "snipers", 400)));

            var ccs = GameBridge.GetAllCommandCenters(aliveOnly: true);
            if (ccs == null || ccs.Count == 0)
                throw new InvalidOperationException("No alive CommandCenter found");

            // Map each alive CC to its owner playerId (sorted deterministically by slot)
            var bases = new List<(byte PlayerId, DXEntity Cc)>();
            for (int i = 0; i < ccs.Count; i++)
            {
                var cc = ccs[i];
                if (cc == null || cc.Disposed) continue;
                byte owner = Sync.CoopSessionManager.IsMultiFactionActive
                    ? Sync.FactionOwnershipTracker.GetOwner(cc.ID)
                    : (byte)1;
                if (owner == 0) owner = (byte)(i + 1);
                bases.Add((owner, cc));
            }
            bases.Sort((a, b) => a.PlayerId.CompareTo(b.PlayerId));

            int clearedZombies = 0;
            var perBaseStats = new List<Dictionary<string, object>>();

            Determinism.LockstepClock.RunInDeterministicContext(() =>
            {
                Determinism.SwarmAlgorithmicOptManager.FlushAllKinematicBodiesToPhysics();
                Determinism.ZombieSimulationLodManager.FlushAllDormantBucketsAndRestoreMasks();

                // 1. Delete ALL zombies within clearRadius of any player base
                float r2 = clearRadius * clearRadius;
                var toDispose = new List<DXEntity>(2048);
                foreach (DXEntity e in game.Entities)
                {
                    if (e == null || e.Disposed || !GameBridge.IsZombieType(e.GetType())) continue;
                    var pos = e.Position;
                    for (int b = 0; b < bases.Count; b++)
                    {
                        var cp = bases[b].Cc.Position;
                        float dx = pos.X - cp.X;
                        float dy = pos.Y - cp.Y;
                        if (dx * dx + dy * dy <= r2)
                        {
                            toDispose.Add(e);
                            break;
                        }
                    }
                }
                for (int i = 0; i < toDispose.Count; i++)
                {
                    var e = toDispose[i];
                    if (e == null || e.Disposed) continue;
                    try { if (e.InScene) e.RemoveFromScene(); } catch { }
                    try { if (!e.Disposed) { e.Dispose(); clearedZombies++; } } catch { }
                }
                GameBridge.FlushStartFramePostMethods();
                GameBridge.FlushPhysicsPostMethods();
                Determinism.ActiveUpdateEntityManager.Invalidate();
                Determinism.ZombieWatcherCoarseGrid.Invalidate();
                Determinism.TargetOccupancyGrid.Invalidate();

                // 2. For each base, grant ample resources/workers/food/energy headroom, construct a dense
                //    defensive & economic fortress, and spawn Titans + Snipers around the CC.
                var buildPlan = new (string TypeName, int TargetCount, int MinR, int MaxR, int Step)[]
                {
                    ("ZX.Entities.EnergyWoodTower",    10,  7, 17, 4),
                    ("ZX.Entities.PowerPlant",          5,  7, 17, 4),
                    ("ZX.Entities.EnergyWoodTower",    14, 17, 29, 5),
                    ("ZX.Entities.EnergyWoodTower",    14, 29, 39, 5),
                    ("ZX.Entities.MillIron",            6,  8, 22, 4),
                    ("ZX.Entities.AdvancedFarm",        6,  8, 26, 4),
                    ("ZX.Entities.StoneHouse",         24,  7, 24, 3),
                    ("ZX.Entities.CottageHouse",       16,  8, 26, 3),
                    ("ZX.Entities.SoldiersCenter",      3, 10, 24, 4),
                    ("ZX.Entities.AdvancedUnitCenter",  2, 10, 24, 4),
                    ("ZX.Entities.Foundry",             2, 10, 24, 4),
                    ("ZX.Entities.WareHouse",           2, 12, 26, 4),
                    ("ZX.Entities.Bank",                1,  9, 20, 4),
                    ("ZX.Entities.Market",              1,  9, 20, 4),
                    ("ZX.Entities.RadarTower",          2, 14, 28, 5),
                    ("ZX.Entities.Executor",           16, 18, 38, 4),
                    ("ZX.Entities.ShockingTower",      14, 18, 38, 4),
                    ("ZX.Entities.Ballista",           12, 16, 38, 4),
                    ("ZX.Entities.WatchTowerStone",    10, 16, 36, 4),
                    ("ZX.Entities.WallStone",          80, 24, 40, 2)
                };

                foreach (var bInfo in bases)
                {
                    byte pid = bInfo.PlayerId;
                    DXEntity cc = bInfo.Cc;
                    float cx = cc.Position.X;
                    float cy = cc.Position.Y;

                    if (Sync.CoopSessionManager.IsMultiFactionActive && Sync.FactionContextManager.IsInitialized)
                    {
                        Sync.FactionContextManager.AdjustResourcesForTesting(
                            pid, 250000, 2000, 2000, 2000, 2000, 5000, 2500, 0, 2500, 2500);
                    }

                    int bldPlaced = 0;
                    var byType = new Dictionary<string, int>();
                    byte prevOwner = Patches.FactionSpawnContext.ActiveSpawningOwner;
                    if (Sync.CoopSessionManager.IsMultiFactionActive)
                        Patches.FactionSpawnContext.ActiveSpawningOwner = pid;
                    try
                    {
                        bool swapped = Sync.CoopSessionManager.IsMultiFactionActive;
                        if (swapped) Sync.FactionContextManager.PushContext(pid);
                        try
                        {
                            for (int pi = 0; pi < buildPlan.Length; pi++)
                            {
                                var spec = buildPlan[pi];
                                Type bt = GameBridge.GameAssembly?.GetType(spec.TypeName);
                                if (bt == null) continue;
                                DXEntityTemplate tpl = GameBridge.GetEntityTemplateByType(bt);
                                DXEntity tmpl = tpl?.Entity;
                                if (tmpl == null)
                                {
                                    ModLogger.Warn($"[Fortress] Skipping {spec.TypeName}: no template in current level.");
                                    continue;
                                }
                                float w = tmpl.CellSize.Width > 0 ? tmpl.CellSize.Width : 2f;
                                float h = tmpl.CellSize.Height > 0 ? tmpl.CellSize.Height : 2f;
                                int placedThisType = 0;
                                int minR = spec.MinR, maxR = spec.MaxR, step = Math.Max(1, spec.Step);
                                bool loggedErr = false;

                                // Spiral ring scan around CC for deterministic, non-overlapping placement
                                for (int r = minR; r <= maxR && placedThisType < spec.TargetCount; r += step)
                                {
                                    int circum = Math.Max(8, (int)(2.0 * Math.PI * r / Math.Max(2, step)));
                                    for (int a = 0; a < circum && placedThisType < spec.TargetCount; a++)
                                    {
                                        double ang = (2.0 * Math.PI * a) / circum + (pi * 0.31);
                                        int gx = (int)Math.Round(cx + Math.Cos(ang) * r);
                                        int gy = (int)Math.Round(cy + Math.Sin(ang) * r);
                                        if (gx < 8 || gy < 8 || gx > DXWorldGrid.NCells - 10 || gy > DXWorldGrid.NCells - 10)
                                            continue;
                                        var pt = new PointF(gx + (w * 0.5f), gy + (h * 0.5f));
                                        var sz = new SizeF(w, h);
                                        if (!GameBridge.CanPlaceBuildingAtTarget(bt, pt, sz, pt, pid, checkWholeBuildingRules: false))
                                            continue;

                                        object target = CommandExecutor.BuildCommandTarget(new NetCommand
                                        {
                                            TargetPosition = pt,
                                            TargetSize = sz,
                                            TargetOrigin = pt
                                        });

                                        try
                                        {
                                            object placed = GameBridge.PlaceBuilding(cc, target, bt, isBonus: false, instant: true, template: null);
                                            if (placed is DXEntity placedEnt && !placedEnt.Disposed)
                                            {
                                                if (Sync.CoopSessionManager.IsMultiFactionActive)
                                                    Sync.FactionOwnershipTracker.SetOwner(placedEnt.ID, pid);
                                                placedThisType++;
                                                bldPlaced++;
                                            }
                                        }
                                        catch (Exception pex)
                                        {
                                            if (!loggedErr)
                                            {
                                                loggedErr = true;
                                                Exception inner = pex is System.Reflection.TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : pex;
                                                ModLogger.Warn($"[Fortress] PlaceBuilding({spec.TypeName}) failed at ({gx},{gy}): {inner.GetType().Name}: {inner.Message}");
                                            }
                                        }
                                    }
                                }
                                GameBridge.FlushStartFramePostMethods();
                                if (spec.TypeName == "ZX.Entities.EnergyWoodTower")
                                    GameBridge.RebuildEnergyGridNow();

                                string shortName = spec.TypeName.Replace("ZX.Entities.", "");
                                byType.TryGetValue(shortName, out int curCnt);
                                byType[shortName] = curCnt + placedThisType;
                            }
                        }
                        finally
                        {
                            if (swapped) Sync.FactionContextManager.PopContext();
                        }
                    }
                    finally
                    {
                        Patches.FactionSpawnContext.ActiveSpawningOwner = prevOwner;
                    }

                    int spawnedTitans = titanCount > 0
                        ? GameBridge.SpawnUnitsDeterministic("ZX.Entities.Titan", titanCount, cx, cy, 5, 44, pid)
                        : 0;
                    int spawnedSnipers = sniperCount > 0
                        ? GameBridge.SpawnUnitsDeterministic("ZX.Entities.Sniper", sniperCount, cx, cy, 5, 46, pid)
                        : 0;
                    GameBridge.FlushStartFramePostMethods();
                    GameBridge.FlushPhysicsPostMethods();

                    perBaseStats.Add(new Dictionary<string, object>
                    {
                        ["playerId"] = pid,
                        ["ccX"] = Math.Round(cx, 1),
                        ["ccY"] = Math.Round(cy, 1),
                        ["buildingsPlaced"] = bldPlaced,
                        ["buildingsByType"] = byType,
                        ["titansSpawned"] = spawnedTitans,
                        ["snipersSpawned"] = spawnedSnipers
                    });
                }

                GameBridge.RebuildEnergyGridNow();
                if (Sync.CoopSessionManager.IsMultiFactionActive)
                    Sync.FactionContextManager.RecalculateAllFactions();
                Determinism.ActiveUpdateEntityManager.Invalidate();
                Determinism.ZombieWatcherCoarseGrid.Invalidate();
                Determinism.TargetOccupancyGrid.Invalidate();
            });

            int totalZombies = 0;
            int totalEntities = 0;
            foreach (DXEntity e in game.Entities)
            {
                if (e == null || e.Disposed) continue;
                totalEntities++;
                if (GameBridge.IsZombieType(e.GetType())) totalZombies++;
            }

            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["baseCount"] = bases.Count,
                ["clearedZombies"] = clearedZombies,
                ["remainingZombies"] = totalZombies,
                ["totalEntities"] = totalEntities,
                ["bases"] = perBaseStats
            };
        }

        private static object EconomyStateTool()
        {
            if (!GameBridge.ReadRawLevelEconomyState(out var eco))
                return new Dictionary<string, object> { ["ok"] = false };

            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["gold"] = eco.Gold,
                ["goldProd"] = eco.GoldProd,
                ["goldByCc"] = eco.GoldByCc,
                ["armyGold"] = eco.ArmyGold,
                ["structGold"] = eco.StructGold,
                ["wood"] = eco.Wood,
                ["stone"] = eco.Stone,
                ["iron"] = eco.Iron,
                ["oil"] = eco.Oil,
                ["woodProd"] = eco.WoodProd,
                ["stoneProd"] = eco.StoneProd,
                ["ironProd"] = eco.IronProd,
                ["oilProd"] = eco.OilProd,
                ["storage"] = eco.ResourceStorage,
                ["colonists"] = eco.Colonists,
                ["maxColonists"] = eco.MaxColonists,
                ["foodSupply"] = eco.FoodSupply,
                ["foodNeeded"] = eco.FoodNeeded,
                ["foodFree"] = eco.FoodSupply - eco.FoodNeeded,
                ["workersSupply"] = eco.WorkersSupply,
                ["workersNeeded"] = eco.WorkersNeeded,
                ["workersFree"] = eco.WorkersSupply - eco.WorkersNeeded,
                ["energySupply"] = eco.EnergySupply,
                ["energyNeeded"] = eco.EnergyNeeded,
                ["energyFree"] = eco.EnergySupply - eco.EnergyNeeded,
                ["negGoldTurns"] = eco.NegGoldTurns,
                ["negFoodTurns"] = eco.NegFoodTurns,
                ["nMarkets"] = eco.NMarkets
            };
        }

        private static object SelectEntitiesTool(Dictionary<string, object> args)
        {
            ulong[] reqIds = GetULongArray(args, "entityIds");
            if (reqIds.Length == 0)
                reqIds = GetULongArray(args, "ids");
            if (reqIds.Length == 0)
            {
                ulong singleId = GetULong(args, "entityId", 0);
                if (singleId != 0UL) reqIds = new[] { singleId };
            }

            if (reqIds.Length == 0)
            {
                GameBridge.UnselectAllEntities();
                return new Dictionary<string, object>
                {
                    ["ok"] = true,
                    ["selectedCount"] = 0,
                    ["selectedIds"] = Array.Empty<ulong>()
                };
            }

            var resolved = new List<DXEntity>(reqIds.Length);
            for (int i = 0; i < reqIds.Length; i++)
            {
                var e = DXGame.Current?.GetEntityByID(reqIds[i]);
                if (e != null && !e.Disposed)
                    resolved.Add(e);
            }
            if (resolved.Count == 0)
                return new Dictionary<string, object> { ["ok"] = false, ["selectedCount"] = 0 };

            GameBridge.SelectEntities(resolved);
            var selIds = GameBridge.GetSelectedPlayerEntityIds();
            DXEntity firstEnt = resolved[0];
            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["requestedCount"] = reqIds.Length,
                ["resolvedCount"] = resolved.Count,
                ["canSelect"] = Sync.FactionOwnershipTracker.CanLocalPlayerSelect(firstEnt),
                ["canControl"] = Sync.FactionOwnershipTracker.CanPlayerControl(CommandInterceptor.LocalPlayerId, firstEnt),
                ["selectedCount"] = selIds.Length,
                ["selectedIds"] = selIds,
                ["isEntitySelected"] = GameBridge.IsEntitySelected(firstEnt),
                ["pendingGhosts"] = AllyOverlayRenderer.PendingBuildGhostCount
            };
        }

        private static object RunWorldCursorInteraction(Dictionary<string, object> args, bool performRightClick)
        {
            bool clear = GetBool(args, "clear", false);
            if (clear && !performRightClick)
            {
                SyntheticMousePosition = null;
                return new Dictionary<string, object> { ["ok"] = true, ["cleared"] = true };
            }

            ulong entityId = GetULong(args, "entityId", 0UL);
            bool hasXY = args.ContainsKey("x") && args.ContainsKey("y");
            float worldX = GetFloat(args, "x", 0f);
            float worldY = GetFloat(args, "y", 0f);
            if (entityId == 0UL && !hasXY)
                throw new ArgumentException("entityId or x/y is required");

            DXEntity targetEnt = entityId != 0UL ? DXGame.Current?.GetEntityByID(entityId) : null;
            if (entityId != 0UL && (targetEnt == null || targetEnt.Disposed))
                throw new InvalidOperationException($"entity {entityId} not found or disposed");

            PointF worldPos = targetEnt != null ? targetEnt.Position : new PointF(worldX, worldY);
            bool centerCamera = GetBool(args, "centerCamera", true);
            bool forceCenter = GetBool(args, "forceCenter", false);
            bool keepHover = GetBool(args, "keepHover", !performRightClick);
            bool useDirectMethod = GetBool(args, "useDirectMethod", false);

            bool movedCamera = false;
            if (centerCamera)
            {
                bool needsCenter = forceCenter
                    || !GameBridge.TryWorldToViewerPixel(worldPos, out Point initPx)
                    || !GameBridge.IsSafeWorldViewerPixel(initPx);
                if (needsCenter)
                {
                    if (!GameBridge.SetCameraWorld(worldPos))
                        throw new InvalidOperationException("failed to center camera on target");
                    movedCamera = true;
                }
            }

            Point chosenPx = Point.Empty;
            string strategy = "none";
            int retryAttempt = 0;

            void ArmCursorStage(int skipMatches)
            {
                DXEntity ent = entityId != 0UL ? DXGame.Current?.GetEntityByID(entityId) : null;
                if (entityId != 0UL && (ent == null || ent.Disposed))
                    throw new InvalidOperationException($"entity {entityId} disappeared before hover");

                PointF curWorld = ent != null ? ent.Position : worldPos;
                bool okPx = ent != null
                    ? GameBridge.TryFindEntityHoverPixel(ent, out chosenPx, out strategy, skipMatches)
                    : GameBridge.TryWorldToViewerPixel(curWorld, out chosenPx);
                if (!okPx)
                    throw new InvalidOperationException("failed to project target world coordinate to viewer pixel");
                if (ent == null)
                    strategy = "world_pos";

                SyntheticMousePosition = chosenPx;
            }

            object FinalizeStage()
            {
                var res = GameBridge.GetMouseHoverDiagnostics(chosenPx);
                ulong hoveredId = res.TryGetValue("mouseEntityId", out object hid) && hid is ulong u ? u : 0UL;
                string visHit = res.TryGetValue("visibleObjectHit", out object vh) ? vh as string : "null";

                // If a floating top-level HUD/HP bar (e.g., OEntityMeter) occluded VisibleObjectFromMouse
                // during RenderScene, step to the next candidate pixel on the target entity and wait 2 frames.
                if (performRightClick && !useDirectMethod && string.Equals(visHit, "null", StringComparison.Ordinal) && retryAttempt < 4)
                {
                    retryAttempt++;
                    ArmCursorStage(retryAttempt);
                    ScheduleDeferredStage(2, FinalizeStage);
                    return null;
                }

                res["pixelStrategy"] = strategy;
                res["retryCount"] = retryAttempt;
                res["cameraCentered"] = movedCamera;
                res["targetEntityId"] = entityId;
                res["matchedTarget"] = entityId == 0UL || hoveredId == entityId;

                if (!performRightClick)
                {
                    res["ok"] = entityId == 0UL || hoveredId == entityId;
                    if (!keepHover)
                        SyntheticMousePosition = null;
                    return res;
                }

                long hookBefore = Interlocked.Read(ref _observedSceneRightClickCount);
                ulong[] selBefore = GameBridge.GetSelectedPlayerEntityIds();
                bool dispatched = GameBridge.SimulateSceneRightClick(chosenPx, useDirectMethod, out string invokedVia, out string clickError);
                long hookAfter = Interlocked.Read(ref _observedSceneRightClickCount);

                if (!keepHover)
                    SyntheticMousePosition = null;

                res["ok"] = dispatched && (useDirectMethod || hookAfter > hookBefore);
                res["invokedVia"] = invokedVia;
                res["rightClickHookFired"] = hookAfter > hookBefore;
                res["hookCountDelta"] = hookAfter - hookBefore;
                res["selectedBeforeCount"] = selBefore?.Length ?? 0;
                res["selectedBeforeIds"] = selBefore ?? Array.Empty<ulong>();
                res["tick"] = CurrentTick();
                if (!string.IsNullOrEmpty(clickError))
                    res["error"] = clickError;
                return res;
            }

            if (movedCamera)
            {
                // Frame 0->1: let DXScene update matrices and PixelArea after camera move;
                // Frame 1->3: arm synthetic cursor and let DXScene + ZXSystemGameLevel run two hover cycles.
                ScheduleDeferredStage(1, () =>
                {
                    ArmCursorStage(0);
                    ScheduleDeferredStage(2, FinalizeStage);
                    return null;
                });
            }
            else
            {
                ArmCursorStage(0);
                ScheduleDeferredStage(2, FinalizeStage);
            }
            return null;
        }

        private static readonly string[] AiTrackedBuildingTypes = new[]
        {
            "ZX.Entities.TentHouse",
            "ZX.Entities.CottageHouse",
            "ZX.Entities.StoneHouse",
            "ZX.Entities.EnergyWoodTower",
            "ZX.Entities.MillWood",
            "ZX.Entities.PowerPlant",
            "ZX.Entities.HunterCottage",
            "ZX.Entities.FishermanCottage",
            "ZX.Entities.Farm",
            "ZX.Entities.AdvancedFarm",
            "ZX.Entities.Sawmill",
            "ZX.Entities.Quarry",
            "ZX.Entities.OilPlatform",
            "ZX.Entities.WareHouse",
            "ZX.Entities.Market",
            "ZX.Entities.Bank",
            "ZX.Entities.WoodWorkshop",
            "ZX.Entities.StoneWorkshop",
            "ZX.Entities.Foundry",
            "ZX.Entities.SoldiersCenter",
            "ZX.Entities.AdvancedUnitCenter",
            "ZX.Entities.WallWood",
            "ZX.Entities.GateWood",
            "ZX.Entities.WallStone",
            "ZX.Entities.GateStone",
            "ZX.Entities.Ballista",
            "ZX.Entities.ShockingTower",
            "ZX.Entities.Executor",
            "ZX.Entities.LookoutTower",
            "ZX.Entities.RadarTower",
            "ZX.Entities.WatchTowerWood",
            "ZX.Entities.WatchTowerStone",
            "ZX.Entities.TrapStakes",
            "ZX.Entities.TrapBlades"
        };

        private static Dictionary<string, object> BuildHonestUiWaveAlert(object ls, double curHours)
        {
            int nextSwarmDay = -1;
            bool countdownActive = false;
            double countdownHoursLeft = -1.0;
            bool isFinalSwarm = false;
            bool isAllDirections = false;
            var announcedDirs = new List<string>(4);
            double vecX = 0.0, vecY = 0.0;
            var minimapSkulls = new List<Dictionary<string, object>>(4);

            try
            {
                IList events = GameBridge.GetCurrentLevelEvents();
                if (events != null)
                {
                    int curDay = Math.Max(0, (int)(curHours / 24.0));
                    foreach (object ev in events)
                    {
                        if (ev == null) continue;
                        var et = ev.GetType();
                        bool showCd = (bool)(HarmonyLib.AccessTools.Property(et, "ShowCountdown")?.GetValue(ev) ?? false);
                        if (!showCd) continue;

                        bool finished = (bool)(HarmonyLib.AccessTools.Property(et, "Finished")?.GetValue(ev) ?? false);
                        bool showNext = (bool)(HarmonyLib.AccessTools.Property(et, "ShowAsNextSwarm")?.GetValue(ev) ?? false);
                        int startH = Convert.ToInt32(HarmonyLib.AccessTools.Property(et, "StartTimeH")?.GetValue(ev) ?? 0);
                        int repH = Convert.ToInt32(HarmonyLib.AccessTools.Property(et, "RepeatTimeH")?.GetValue(ev) ?? 0);
                        int nTrig = Convert.ToInt32(HarmonyLib.AccessTools.Property(et, "NTimesTriggered")?.GetValue(ev) ?? 0);
                        int trigH = startH + nTrig * repH;

                        // 1. Official top-right HUD widget ("Next Swarm: Day X") — strictly day only, NEVER direction!
                        if (showNext && !finished)
                        {
                            int trigDay = trigH / 24;
                            if (trigDay >= curDay && (nextSwarmDay < 0 || trigDay < nextSwarmDay))
                                nextSwarmDay = trigDay;
                        }

                        // 2. Official countdown warning banner — ONLY when IsCurrentlyBeingNotified == true!
                        //    If multiple events are notifying simultaneously, pick the soonest (tie-break to FinalSwarm).
                        bool beingNotified = (bool)(HarmonyLib.AccessTools.Property(et, "IsCurrentlyBeingNotified")?.GetValue(ev) ?? false);
                        if (beingNotified)
                        {
                            double candHrsLeft = Math.Max(0.0, trigH - curHours);
                            bool candFinal = (bool)(HarmonyLib.AccessTools.Property(et, "FinalSwarm")?.GetValue(ev) ?? false);
                            bool replaceCur = !countdownActive
                                || candHrsLeft < countdownHoursLeft - 0.01
                                || (Math.Abs(candHrsLeft - countdownHoursLeft) <= 0.01 && candFinal && !isFinalSwarm);
                            if (replaceCur)
                            {
                                countdownActive = true;
                                countdownHoursLeft = candHrsLeft;
                                isFinalSwarm = candFinal;
                                isAllDirections = false;
                                announcedDirs.Clear();
                                vecX = 0.0;
                                vecY = 0.0;

                                var idGens = HarmonyLib.AccessTools.Property(et, "CurrentIDGenerators")?.GetValue(ev) as IList;
                                if (idGens != null)
                                {
                                    foreach (object g in idGens)
                                    {
                                        string dn = (g?.ToString() ?? string.Empty).Trim().ToUpperInvariant();
                                        if (!string.IsNullOrEmpty(dn) && !announcedDirs.Contains(dn))
                                            announcedDirs.Add(dn);
                                    }
                                }
                                if (announcedDirs.Count == 0)
                                {
                                    var curGens = HarmonyLib.AccessTools.Property(et, "CurrentUnitGenerators")?.GetValue(ev) as IList;
                                    if (curGens != null)
                                    {
                                        foreach (object g in curGens)
                                        {
                                            string dn = (GameBridge.GetUnitGeneratorName(g) ?? string.Empty).Trim().ToUpperInvariant();
                                            if (!string.IsNullOrEmpty(dn) && !announcedDirs.Contains(dn))
                                                announcedDirs.Add(dn);
                                        }
                                    }
                                }

                                foreach (string dn in announcedDirs)
                                {
                                    double dx = 0.0, dy = 0.0;
                                    if (dn.Contains("N")) dy -= 1.0;
                                    if (dn.Contains("S")) dy += 1.0;
                                    if (dn.Contains("E")) dx += 1.0;
                                    if (dn.Contains("W")) dx -= 1.0;
                                    double len = Math.Sqrt(dx * dx + dy * dy);
                                    if (len > 1e-6)
                                    {
                                        vecX += dx / len;
                                        vecY += dy / len;
                                    }
                                }
                                double vLen = Math.Sqrt(vecX * vecX + vecY * vecY);
                                if (isFinalSwarm || announcedDirs.Count >= 3)
                                {
                                    isAllDirections = true;
                                    vecX = 0.0;
                                    vecY = 0.0;
                                }
                                else if (vLen >= 0.1)
                                {
                                    vecX /= vLen;
                                    vecY /= vLen;
                                }
                                else
                                {
                                    vecX = 0.0;
                                    vecY = 0.0;
                                }
                            }
                        }
                    }
                }
            }
            catch { }

            // 3. Official Minimap red-skull swarm indicators (ZXLevelState.MiniMapIndicators)
            try
            {
                var indicators = ls != null
                    ? HarmonyLib.AccessTools.Property(ls.GetType(), "MiniMapIndicators")?.GetValue(ls) as IList
                    : null;
                if (indicators != null)
                {
                    foreach (object ind in indicators)
                    {
                        if (ind == null) continue;
                        string tn = ind.GetType().Name;
                        if (!string.Equals(tn, "ZXMiniMapIndicatorInfectedSwarn", StringComparison.Ordinal)
                            && !string.Equals(tn, "ZXMiniMapIndicatorInfectedSwarm", StringComparison.Ordinal))
                            continue;
                        var it = ind.GetType();
                        bool isFin = (bool)(HarmonyLib.AccessTools.Property(it, "IsFinished")?.GetValue(ind) ?? false);
                        if (isFin) continue;
                        object cellObj = HarmonyLib.AccessTools.Property(it, "Cell")?.GetValue(ind);
                        if (!(cellObj is Point cell) || cell == Point.Empty) continue;
                        bool genFin = (bool)(HarmonyLib.AccessTools.Property(it, "UnitsGenerationFinished")?.GetValue(ind) ?? false);
                        minimapSkulls.Add(new Dictionary<string, object>
                        {
                            ["x"] = cell.X,
                            ["y"] = cell.Y,
                            ["genFinished"] = genFin
                        });
                    }
                }
            }
            catch { }

            return new Dictionary<string, object>
            {
                ["nextSwarmDay"] = nextSwarmDay,
                ["countdownActive"] = countdownActive,
                ["countdownHoursLeft"] = Math.Round(countdownHoursLeft, 2),
                ["isFinalSwarm"] = isFinalSwarm,
                ["isAllDirections"] = isAllDirections,
                ["announcedDirs"] = announcedDirs,
                ["announcedVec"] = new[] { Math.Round(vecX, 4), Math.Round(vecY, 4) },
                ["minimapSkulls"] = minimapSkulls
            };
        }

        private static readonly ConcurrentDictionary<Type, string> _aiObsTypeNameCache = new ConcurrentDictionary<Type, string>();
        private static readonly ConcurrentDictionary<Type, int> _aiObsZombieKindCache = new ConcurrentDictionary<Type, int>();

        private static string GetCachedAiObsTypeName(Type t)
        {
            if (t == null) return string.Empty;
            return _aiObsTypeNameCache.GetOrAdd(t, tp => tp.Name);
        }

        private static int GetCachedAiObsZombieKind(Type t)
        {
            if (t == null) return 0;
            return _aiObsZombieKindCache.GetOrAdd(t, tp =>
            {
                string tn = tp.Name;
                if (tn.Contains("Mutant")) return 6;
                if (tn.Contains("Giant")) return 7;
                if (tn.StartsWith("ZombieWeak", StringComparison.Ordinal)) return 0;
                if (tn.StartsWith("ZombieMedium", StringComparison.Ordinal) || tn.StartsWith("ZombieWorker", StringComparison.Ordinal)) return 1;
                if (tn.StartsWith("ZombieDressed", StringComparison.Ordinal)) return 2;
                if (tn.StartsWith("ZombieStrong", StringComparison.Ordinal)) return 3;
                if (tn == "ZombieVenom") return 4;
                if (tn == "ZombieHarpy") return 5;
                return 0;
            });
        }

        private static object AiLiveObsTool(Dictionary<string, object> args)
        {
            var game = DXGame.Current;
            object ls = GameBridge.CurrentLevelState;
            var level = DXLevel.Current;
            if (game == null || ls == null || level == null)
                return new Dictionary<string, object> { ["ok"] = false, ["error"] = "no active level" };

            int nCells = Math.Max(64, level.NCells);
            int gameMs = game.GameTimeInt;
            object survivalParams = GameBridge.GetGameStateProperty("SurvivalModeParams");
            int daysToWin = 100;
            string themeStr = string.Empty;
            if (survivalParams != null)
            {
                try
                {
                    object dv = HarmonyLib.AccessTools.Property(survivalParams.GetType(), "NDaysToWin")?.GetValue(survivalParams);
                    if (dv != null) daysToWin = Math.Max(20, Convert.ToInt32(dv));
                }
                catch { }
                try
                {
                    themeStr = HarmonyLib.AccessTools.Property(survivalParams.GetType(), "ThemeType")?.GetValue(survivalParams)?.ToString() ?? string.Empty;
                }
                catch { }
            }
            float themeNoiseMul = string.Equals(themeStr, "AL", StringComparison.OrdinalIgnoreCase)
                ? 0.5f
                : (string.Equals(themeStr, "DS", StringComparison.OrdinalIgnoreCase) ? 1.3f : 1.0f);
            float themeWatchMul = string.Equals(themeStr, "DS", StringComparison.OrdinalIgnoreCase) ? 1.1f : 1.0f;

            GameBridge.ReadRawLevelEconomyState(out var eco);
            Determinism.DeterministicSandboxPatches.GetPerfMetrics(out double perfMspt, out double perfTps);

            // 1. Fog-honest 32x32 coarse grids (Explored %, Live Bright Watched %, Energy %, LayerActivity peak noise)
            const int G = 32;
            const int ShadowUnwatchedArgb = -1610612736; // Color.FromArgb(160, Color.Black).ToArgb()
            int[] explored32 = new int[G * G];
            int[] watched32 = new int[G * G];
            int[] energy32 = new int[G * G];
            int[] noise32 = new int[G * G];
            int[] exploredArr = null;
            int[] visibleArr = null;
            uint[,] energyGrid = null;
            int[,] activityGrid = null;

            object ml = GameBridge.GetMapLayersInstance();
            if (ml != null)
            {
                try
                {
                    var fExp = HarmonyLib.AccessTools.Field(ml.GetType(), ObfuscatedSymbols.Field_MapLayers_ExploredCells);
                    exploredArr = fExp?.GetValue(ml) as int[];
                }
                catch { }
                try
                {
                    var fVis = HarmonyLib.AccessTools.Field(ml.GetType(), ObfuscatedSymbols.Field_MapLayers_VisibleCells);
                    visibleArr = fVis?.GetValue(ml) as int[];
                }
                catch { }
                try { energyGrid = GameBridge.GetMapLayersEnergyGrid(ml); } catch { }
            }
            try
            {
                activityGrid = HarmonyLib.AccessTools.Property(ls.GetType(), "LayerActivity")?.GetValue(ls) as int[,];
            }
            catch { }

            int engW = energyGrid != null ? energyGrid.GetLength(0) : 0;
            int engH = energyGrid != null ? energyGrid.GetLength(1) : 0;
            int actW = activityGrid != null ? activityGrid.GetLength(0) : 0;
            int actH = activityGrid != null ? activityGrid.GetLength(1) : 0;
            bool fullRevealGrid = GameBridge.IsFullMapRevealed();

            for (int gy = 0; gy < G; gy++)
            {
                int y0 = gy * nCells / G;
                int y1 = Math.Max(y0 + 1, (gy + 1) * nCells / G);
                for (int gx = 0; gx < G; gx++)
                {
                    int x0 = gx * nCells / G;
                    int x1 = Math.Max(x0 + 1, (gx + 1) * nCells / G);
                    int tot = 0, expCnt = 0, watCnt = 0, engCnt = 0, maxAct = 0;
                    int step = Math.Max(1, (x1 - x0) / 4);
                    for (int y = y0; y < y1; y += step)
                    {
                        for (int x = x0; x < x1; x += step)
                        {
                            tot++;
                            int eIdx = y * nCells + x;
                            bool cellExp = fullRevealGrid || (exploredArr != null && eIdx >= 0 && eIdx < exploredArr.Length && exploredArr[eIdx] != -16777216);
                            if (cellExp)
                            {
                                expCnt++;
                                if (fullRevealGrid || (visibleArr != null && eIdx < visibleArr.Length && visibleArr[eIdx] != ShadowUnwatchedArgb))
                                    watCnt++;
                            }
                            if (energyGrid != null && x < engW && y < engH && energyGrid[x, y] > 0u)
                                engCnt++;
                            int ax = x >> 2;
                            int ay = y >> 2;
                            if (activityGrid != null && ax < actW && ay < actH)
                            {
                                int av = activityGrid[ax, ay];
                                if (av > maxAct) maxAct = av;
                            }
                        }
                    }
                    int idx = gy * G + gx;
                    explored32[idx] = tot > 0 ? (expCnt * 100 / tot) : 0;
                    watched32[idx] = tot > 0 ? (watCnt * 100 / tot) : 0;
                    energy32[idx] = tot > 0 ? (engCnt * 100 / tot) : 0;
                    noise32[idx] = maxAct;
                }
            }

            // 2. Player entities, available tech/upgrades, and strictly Fog-Explored enemy & pickup sightings
            var playerEnts = new List<object[]>(256);
            var visibleEnemies = new List<object[]>(256);
            var visiblePickups = new List<object[]>(32);
            var techCmds = new List<Dictionary<string, object>>(24);
            var upgradeableHouses = new List<Dictionary<string, object>>(64);
            int trainQueueCount = 0;
            DXEntity primaryCc = null;

            // Narrow blurred perimeter/acoustic intuition halo (for Micro & Placement ONLY; zero pinpoint fog sniping,
            // zero Macro map-hack): tracks vulnerable buildings, combat units, and narrow-band unwatched/unexplored threats.
            var vulnBldgIds = new List<string>(128);
            var vulnBldgX = new List<float>(128);
            var vulnBldgY = new List<float>(128);
            float colMinX = 1e9f, colMaxX = -1e9f, colMinY = 1e9f, colMaxY = -1e9f;
            var combatUnitIds = new List<string>(64);
            var combatUnitX = new List<float>(64);
            var combatUnitY = new List<float>(64);
            var combatUnitShotAct = new List<float>(64);
            var combatUnitAmbAct = new List<int>(64);
            var veteranUnitIds = new List<string>(32);
            float unitMinX = 1e9f, unitMaxX = -1e9f, unitMinY = 1e9f, unitMaxY = -1e9f;
            var haloUnexpX = new List<float>(256);
            var haloUnexpY = new List<float>(256);
            var haloUnexpZt = new List<int>(256);
            var haloUnexpAsleep = new List<bool>(256);
            var bldgApproachMinSq = new Dictionary<int, float>(16);

            Type typeStructure = GameBridge.TypeStructure ?? GameBridge.GameAssembly?.GetType("ZX.Entities.Structure");
            Type typeUnit = GameBridge.GameAssembly?.GetType("ZX.Entities.Unit");
            Type typeZombie = GameBridge.GameAssembly?.GetType("ZX.Entities.Zombie");
            Type typeTechCmd = GameBridge.GameAssembly?.GetType("ZX.Commands.Technology");
            Type typeNest = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CInfectionNest);
            Type typePickable = GameBridge.GameAssembly?.GetType("ZX.Entities.PickableItem");
            PropertyInfo propLifeDamage = null;
            bool fullRevealObs = fullRevealGrid;

            int ReadEntityHpPct(DXEntity ent, int curHp)
            {
                int pct = 100;
                try
                {
                    object lifeObj = GameBridge.GetLifeObject(ent);
                    if (lifeObj != null)
                    {
                        if (propLifeDamage == null)
                            propLifeDamage = lifeObj.GetType().GetProperty("Damage", BindingFlags.Public | BindingFlags.Instance);
                        if (propLifeDamage != null)
                        {
                            int dmg = Math.Max(0, Convert.ToInt32(propLifeDamage.GetValue(lifeObj)));
                            int maxHp = curHp + dmg;
                            if (maxHp > 0)
                                pct = Math.Max(1, Math.Min(100, (curHp * 100) / maxHp));
                        }
                    }
                }
                catch { }
                return pct;
            }

            void CollectPlayerEntity(DXEntity e, bool isStructure)
            {
                string tn = GetCachedAiObsTypeName(e.GetType());
                bool enabled = GameBridge.IsEntityEnabled(e);
                int hp = GameBridge.GetLifeValue(e);
                if (primaryCc == null && string.Equals(tn, "CommandCenter", StringComparison.Ordinal))
                    primaryCc = e;

                float px = e.Position.X;
                float py = e.Position.Y;
                string idStr = e.ID.ToString(CultureInfo.InvariantCulture);
                if (isStructure)
                {
                    if (px < colMinX) colMinX = px;
                    if (px > colMaxX) colMaxX = px;
                    if (py < colMinY) colMinY = py;
                    if (py > colMaxY) colMaxY = py;
                    bool isNonVuln = tn == "WallWood" || tn == "WallStone" || tn == "GateWood" || tn == "GateStone"
                        || tn == "TrapStakes" || tn == "TrapBlades"
                        || tn == "RadarTower" || tn == "LookoutTower" || tn == "WatchTowerWood" || tn == "WatchTowerStone";
                    if (!isNonVuln)
                    {
                        vulnBldgIds.Add(idStr);
                        vulnBldgX.Add(px);
                        vulnBldgY.Add(py);
                    }
                }
                else
                {
                    if (px < unitMinX) unitMinX = px;
                    if (px > unitMaxX) unitMaxX = px;
                    if (py < unitMinY) unitMinY = py;
                    if (py > unitMaxY) unitMaxY = py;
                    combatUnitIds.Add(idStr);
                    combatUnitX.Add(px);
                    combatUnitY.Add(py);
                }

                int unitAct = 0;
                if (activityGrid != null && actW > 0 && actH > 0)
                {
                    int uax = e.CellX >> 2;
                    int uay = e.CellY >> 2;
                    int x0 = Math.Max(0, uax - 1);
                    int x1 = Math.Min(actW - 1, uax + 1);
                    int y0 = Math.Max(0, uay - 1);
                    int y1 = Math.Min(actH - 1, uay + 1);
                    for (int ax = x0; ax <= x1; ax++)
                    {
                        for (int ay = y0; ay <= y1; ay++)
                        {
                            int av = activityGrid[ax, ay];
                            if (av > unitAct) unitAct = av;
                        }
                    }
                }

                if (!isStructure)
                {
                    float sAct = 1f;
                    if (tn == "SoldierRegular") sAct = 30f;
                    else if (tn == "Sniper") sAct = 25f;
                    else if (tn == "Thanatos") sAct = 500f;
                    else if (tn == "Titan") sAct = 20f;
                    else if (tn == "Lucifer") sAct = 10f;
                    combatUnitShotAct.Add(sAct);
                    combatUnitAmbAct.Add(unitAct);
                    if (GameBridge.GetHumanIsVeteran(e))
                        veteranUnitIds.Add(idStr);
                }

                playerEnts.Add(new object[]
                {
                    idStr,
                    tn,
                    Math.Round(px, 1),
                    Math.Round(py, 1),
                    hp,
                    enabled ? 1 : 0,
                    unitAct
                });

                if (enabled && (tn == "SoldiersCenter" || tn == "AdvancedUnitCenter"))
                {
                    try
                    {
                        var qIds = GameBridge.ReadOrdersQueuedCommandIds(e);
                        if (qIds != null) trainQueueCount += qIds.Length;
                        object cmdable = GameBridge.GetCommandableObject(e);
                        if (cmdable != null && GameBridge.GetCurrentCommandObject(cmdable) != null)
                            trainQueueCount += 1;
                    }
                    catch { }
                }

                if (enabled && typeTechCmd != null
                    && (tn == "WoodWorkshop" || tn == "StoneWorkshop" || tn == "Foundry"))
                {
                    var avail = GameBridge.GetAvailableCommandsForEntity(e);
                    if (avail != null)
                    {
                        foreach (object cmd in avail)
                        {
                            if (cmd == null || !typeTechCmd.IsInstanceOfType(cmd)) continue;
                            bool canEx = GameBridge.CanExecuteCommandOnEntity(cmd, e);
                            GameBridge.TryGetCommandResourceCost(cmd, e, out var cost);
                            techCmds.Add(new Dictionary<string, object>
                            {
                                ["buildingId"] = e.ID.ToString(CultureInfo.InvariantCulture),
                                ["buildingType"] = tn,
                                ["cmdName"] = cmd.GetType().FullName,
                                ["canExecute"] = canEx,
                                ["costGold"] = cost.Gold
                            });
                        }
                    }
                }

                if (enabled && (tn == "TentHouse" || tn == "CottageHouse"))
                {
                    object upgCmd = FindUpgradeCommand(e);
                    if (upgCmd != null && GameBridge.CanExecuteCommandOnEntity(upgCmd, e))
                    {
                        upgradeableHouses.Add(new Dictionary<string, object>
                        {
                            ["id"] = e.ID.ToString(CultureInfo.InvariantCulture),
                            ["type"] = tn,
                            ["x"] = Math.Round(e.Position.X, 1),
                            ["y"] = Math.Round(e.Position.Y, 1)
                        });
                    }
                }
            }

            // Query indexed per-type HashSets (Structures, Units, PickableItems) instead of scanning 40k+ static trees/rocks!
            if (typeStructure != null && game.EntitiesOfType(typeStructure) is IEnumerable<DXEntity> structsObs)
            {
                foreach (var e in structsObs)
                {
                    if (e == null || e.Disposed || (e.ID & 0x8000000000000000UL) != 0) continue;
                    if (GameBridge.IsPlayerEntity(e))
                    {
                        CollectPlayerEntity(e, isStructure: true);
                        continue;
                    }
                    int ex = Math.Max(0, Math.Min(nCells - 1, e.CellX));
                    int ey = Math.Max(0, Math.Min(nCells - 1, e.CellY));
                    int eCellIdx = ey * nCells + ex;
                    bool isExplored = fullRevealObs || (exploredArr != null && eCellIdx >= 0 && eCellIdx < exploredArr.Length && exploredArr[eCellIdx] != -16777216);
                    if (typeNest != null && e.Components != null && e.Components.Exists(c => c != null && typeNest.IsInstanceOfType(c)))
                    {
                        int nHp = GameBridge.GetLifeValue(e);
                        if (nHp <= 0) continue;
                        if (isExplored)
                        {
                            bool isWatched = fullRevealObs || (visibleArr != null && eCellIdx >= 0 && eCellIdx < visibleArr.Length && visibleArr[eCellIdx] != ShadowUnwatchedArgb);
                            visibleEnemies.Add(new object[]
                            {
                                8,
                                Math.Round(e.Position.X, 2),
                                Math.Round(e.Position.Y, 2),
                                isWatched ? 1 : 0,
                                ReadEntityHpPct(e, nHp),
                                e.ID.ToString(CultureInfo.InvariantCulture),
                                "0"
                            });
                        }
                        else if (vulnBldgIds.Count > 0
                            && e.Position.X >= colMinX - 30f && e.Position.X <= colMaxX + 30f
                            && e.Position.Y >= colMinY - 30f && e.Position.Y <= colMaxY + 30f)
                        {
                            haloUnexpX.Add(e.Position.X);
                            haloUnexpY.Add(e.Position.Y);
                            haloUnexpZt.Add(8);
                            haloUnexpAsleep.Add(true);
                        }
                    }
                }
            }

            if (typeUnit != null && game.EntitiesOfType(typeUnit) is IEnumerable<DXEntity> unitsObs)
            {
                // First pass collects player combat units so unit AABB is exact before narrow-halo zombie check
                var allZombieEnts = new List<DXEntity>(256);
                foreach (var e in unitsObs)
                {
                    if (e == null || e.Disposed || (e.ID & 0x8000000000000000UL) != 0) continue;
                    if (typeZombie != null && typeZombie.IsInstanceOfType(e))
                    {
                        allZombieEnts.Add(e);
                    }
                    else if (GameBridge.IsPlayerEntity(e))
                    {
                        CollectPlayerEntity(e, isStructure: false);
                    }
                }

                float haloMinX = Math.Min(colMinX - 16f, unitMinX - 27f);
                float haloMaxX = Math.Max(colMaxX + 16f, unitMaxX + 27f);
                float haloMinY = Math.Min(colMinY - 16f, unitMinY - 27f);
                float haloMaxY = Math.Max(colMaxY + 16f, unitMaxY + 27f);
                bool hasColAabb = vulnBldgIds.Count > 0;
                bool hasHaloAabb = hasColAabb || combatUnitIds.Count > 0;

                for (int zi = 0; zi < allZombieEnts.Count; zi++)
                {
                    var e = allZombieEnts[zi];
                    int ex = Math.Max(0, Math.Min(nCells - 1, e.CellX));
                    int ey = Math.Max(0, Math.Min(nCells - 1, e.CellY));
                    int eCellIdx = ey * nCells + ex;
                    bool isExplored = fullRevealObs || (exploredArr != null && eCellIdx >= 0 && eCellIdx < exploredArr.Length && exploredArr[eCellIdx] != -16777216);
                    float zx = e.Position.X;
                    float zy = e.Position.Y;
                    bool inHaloAabb = hasHaloAabb && zx >= haloMinX && zx <= haloMaxX && zy >= haloMinY && zy <= haloMaxY;
                    if (!isExplored && !inHaloAabb) continue;

                    int zHp = GameBridge.GetLifeValue(e);
                    if (zHp <= 0) continue;
                    bool isWatched = isExplored && (fullRevealObs || (visibleArr != null && eCellIdx >= 0 && eCellIdx < visibleArr.Length && visibleArr[eCellIdx] != ShadowUnwatchedArgb));
                    int zt = GetCachedAiObsZombieKind(e.GetType());
                    ulong zTargetId = 0UL;
                    float zMoveX = float.NaN, zMoveY = float.NaN;
                    bool targetFetched = false;
                    if (isExplored)
                    {
                        if (isWatched)
                        {
                            GameBridge.GetEntityCombatAndMoveTargets(e, out zTargetId, out zMoveX, out zMoveY);
                            targetFetched = true;
                        }
                        visibleEnemies.Add(new object[]
                        {
                            zt,
                            Math.Round(zx, 2),
                            Math.Round(zy, 2),
                            isWatched ? 1 : 0,
                            ReadEntityHpPct(e, zHp),
                            e.ID.ToString(CultureInfo.InvariantCulture),
                            zTargetId.ToString(CultureInfo.InvariantCulture)
                        });
                    }
                    else if (inHaloAabb)
                    {
                        GameBridge.GetEntityCombatAndMoveTargets(e, out zTargetId, out zMoveX, out zMoveY);
                        targetFetched = true;
                        bool zMoving = !float.IsNaN(zMoveX) && !float.IsNaN(zMoveY)
                            && ((zMoveX - zx) * (zMoveX - zx) + (zMoveY - zy) * (zMoveY - zy)) > 0.0625f;
                        haloUnexpX.Add(zx);
                        haloUnexpY.Add(zy);
                        haloUnexpZt.Add(zt);
                        haloUnexpAsleep.Add(zTargetId == 0UL && !zMoving);
                    }

                    // Narrow 4..8.5c approaching-threat perimeter warning for unwatched mobile zombies ONLY (zero sleeper alarms!)
                    if (!isWatched && hasColAabb
                        && zx >= colMinX - 8.6f && zx <= colMaxX + 8.6f
                        && zy >= colMinY - 8.6f && zy <= colMaxY + 8.6f)
                    {
                        int nearBi = -1;
                        float nearDSq = 72.25f; // 8.5^2
                        for (int bi = 0; bi < vulnBldgIds.Count; bi++)
                        {
                            float dx = vulnBldgX[bi] - zx;
                            float dy = vulnBldgY[bi] - zy;
                            float dsq = dx * dx + dy * dy;
                            if (dsq < nearDSq)
                            {
                                nearDSq = dsq;
                                nearBi = bi;
                            }
                        }
                        if (nearBi >= 0)
                        {
                            if (!targetFetched)
                                GameBridge.GetEntityCombatAndMoveTargets(e, out zTargetId, out zMoveX, out zMoveY);
                            bool approaching = zTargetId > 0UL;
                            if (!approaching && !float.IsNaN(zMoveX) && !float.IsNaN(zMoveY))
                            {
                                float mvDx = zMoveX - zx;
                                float mvDy = zMoveY - zy;
                                if ((mvDx * mvDx + mvDy * mvDy) > 0.0625f)
                                {
                                    float bDx = vulnBldgX[nearBi] - zx;
                                    float bDy = vulnBldgY[nearBi] - zy;
                                    approaching = (mvDx * bDx + mvDy * bDy) > 0f;
                                }
                            }
                            if (approaching)
                            {
                                if (!bldgApproachMinSq.TryGetValue(nearBi, out float prevSq) || nearDSq < prevSq)
                                    bldgApproachMinSq[nearBi] = nearDSq;
                            }
                        }
                    }
                }
            }

            // Build narrow blurred senseHalo (aggregated scalars & 4x4 coarse buckets only — zero pinpoint coords!)
            var bldgApproachOut = new Dictionary<string, double>(bldgApproachMinSq.Count);
            foreach (var kv in bldgApproachMinSq)
                bldgApproachOut[vulnBldgIds[kv.Key]] = Math.Round(Math.Sqrt(kv.Value), 2);

            var unitAcousticOut = new Dictionary<string, double[]>(combatUnitIds.Count);
            var unitAcousticWakesOut = new Dictionary<string, double[]>(combatUnitIds.Count);
            var outerHeatBuckets = new Dictionary<int, float>(32);
            if (haloUnexpX.Count > 0)
            {
                // Exact vanilla ZXRules hearing table by zt (0=Weak,1=Med/Wkr,2=Dressed,3=Strong,4=Venom,5=Harpy,6=Mutant,7=Giant[deaf],8=Nest)
                // WatchRange*4*themeWatchMul capped at approved narrow-blurred 26c boundary; DoomBuilding ActAware = 5.0 (vanilla).
                float[] hearRLut = { 20f, 24f, 24f, 20f, 26f, 26f, 26f, 0f, 26f };
                float[] alphaLut = { 2.0f, 3.0f, 3.0f, 3.0f, 4.0f, 8.0f, 10.0f, 0.0f, 5.0f };
                float[] riskWLut = { 1.0f, 1.5f, 1.5f, 1.5f, 1.5f, 1.5f, 5.0f, 0.0f, 5.0f };
                // Unified BTK weights matching `map_schema.py` (`ZOMBIE_BTK_WEIGHTS` + Mutant 65 / Giant 150 / Nest 45)
                float[] btkWLut = { 1.0f, 1.6f, 1.8f, 6.0f, 3.0f, 3.0f, 65.0f, 150.0f, 45.0f };

                for (int ui = 0; ui < combatUnitIds.Count; ui++)
                {
                    float ux = combatUnitX[ui];
                    float uy = combatUnitY[ui];
                    double laCur = (double)combatUnitAmbAct[ui];
                    double laNext = laCur + (double)combatUnitShotAct[ui];
                    double normC = 0.0;
                    double nestC = 0.0;
                    double normWakes = 0.0;
                    double nestWakes = 0.0;
                    for (int hi = 0; hi < haloUnexpX.Count; hi++)
                    {
                        if (!haloUnexpAsleep[hi]) continue;
                        int zt = haloUnexpZt[hi];
                        if (zt < 0 || zt > 8) zt = 0;
                        float al = alphaLut[zt];
                        if (al <= 0f) continue;
                        float dx = haloUnexpX[hi] - ux;
                        float dy = haloUnexpY[hi] - uy;
                        float d2 = dx * dx + dy * dy;
                        float hr = Math.Min(26f, hearRLut[zt] * themeWatchMul);
                        if (d2 > hr * hr) continue;
                        double d2Safe = Math.Max(1.0, (double)d2);
                        double baseK = (20.0 * al) / (100.0 * d2Safe);
                        double term = riskWLut[zt] * baseK;
                        double effK = baseK * (zt == 8 ? 1.0 : (double)themeNoiseMul);
                        double pCur = Math.Min(1.0, laCur * effK);
                        double pNext = Math.Min(1.0, laNext * effK);
                        double dpWake = Math.Max(0.0, pNext - pCur) * riskWLut[zt];
                        if (zt == 8)
                        {
                            nestC += term;
                            nestWakes += dpWake;
                        }
                        else
                        {
                            normC += term;
                            normWakes += dpWake;
                        }
                    }
                    if (normC > 1e-5 || nestC > 1e-5)
                        unitAcousticOut[combatUnitIds[ui]] = new[] { Math.Round(normC, 5), Math.Round(nestC, 5) };
                    if (normWakes > 1e-5 || nestWakes > 1e-5)
                        unitAcousticWakesOut[combatUnitIds[ui]] = new[] { Math.Round(normWakes, 5), Math.Round(nestWakes, 5) };
                }

                // Blurred 4x4 outer danger buckets strictly within 14.5c of any colony structure (for Placement z_heat halo)
                if (vulnBldgIds.Count > 0)
                {
                    for (int hi = 0; hi < haloUnexpX.Count; hi++)
                    {
                        float hx = haloUnexpX[hi];
                        float hy = haloUnexpY[hi];
                        if (hx < colMinX - 14.6f || hx > colMaxX + 14.6f || hy < colMinY - 14.6f || hy > colMaxY + 14.6f)
                            continue;
                        bool nearB = false;
                        for (int bi = 0; bi < vulnBldgIds.Count; bi++)
                        {
                            float dx = vulnBldgX[bi] - hx;
                            float dy = vulnBldgY[bi] - hy;
                            if (dx * dx + dy * dy <= 210.25f) // 14.5^2
                            {
                                nearB = true;
                                break;
                            }
                        }
                        if (!nearB) continue;
                        int zt = haloUnexpZt[hi];
                        if (zt < 0 || zt > 8) zt = 0;
                        int bx4 = Math.Max(0, Math.Min((nCells - 1) >> 2, ((int)hx) >> 2));
                        int by4 = Math.Max(0, Math.Min((nCells - 1) >> 2, ((int)hy) >> 2));
                        int key = (by4 << 10) | bx4;
                        outerHeatBuckets.TryGetValue(key, out float prevH);
                        outerHeatBuckets[key] = prevH + btkWLut[zt];
                    }
                }
            }
            var colonyOuterHeatOut = new List<double[]>(outerHeatBuckets.Count);
            foreach (var kv in outerHeatBuckets)
            {
                int bx4 = kv.Key & 1023;
                int by4 = kv.Key >> 10;
                colonyOuterHeatOut.Add(new[] { (double)(bx4 * 4 + 2), (double)(by4 * 4 + 2), Math.Round(kv.Value, 2) });
            }

            if (typePickable != null && game.EntitiesOfType(typePickable) is IEnumerable<DXEntity> picksObs)
            {
                foreach (var e in picksObs)
                {
                    if (e == null || e.Disposed || (e.ID & 0x8000000000000000UL) != 0) continue;
                    int ex = Math.Max(0, Math.Min(nCells - 1, e.CellX));
                    int ey = Math.Max(0, Math.Min(nCells - 1, e.CellY));
                    int eCellIdx = ey * nCells + ex;
                    bool isExplored = fullRevealObs || (exploredArr != null && eCellIdx >= 0 && eCellIdx < exploredArr.Length && exploredArr[eCellIdx] != -16777216);
                    if (!isExplored) continue;
                    visiblePickups.Add(new object[] { GetCachedAiObsTypeName(e.GetType()), ex, ey });
                }
            }

            // 3. Native build unlock & affordability table on CommandCenter
            var buildCmdsReady = new Dictionary<string, bool>(AiTrackedBuildingTypes.Length);
            if (primaryCc != null)
            {
                foreach (string bName in AiTrackedBuildingTypes)
                {
                    Type bt = GameBridge.GameAssembly?.GetType(bName);
                    object bCmd = bt != null ? GameBridge.GetBuildCommandForType(bt) : null;
                    bool ok = bCmd != null && GameBridge.CanExecuteCommandOnEntity(bCmd, primaryCc);
                    buildCmdsReady[bName] = ok;
                }
            }

            var executedTechs = new List<string>(24);
            try
            {
                var onlyOne = GameBridge.GetLevelOnlyOneCommandsDict();
                if (onlyOne != null)
                {
                    foreach (var kv in onlyOne)
                    {
                        if (kv.Value <= 0) continue;
                        object cmd = GameBridge.GetCommandById(kv.Key);
                        if (cmd != null)
                            executedTechs.Add(cmd.GetType().FullName);
                    }
                }
            }
            catch { }

            bool mayorOpen = Patches.MayorSyncPatch.IsActiveMayorWindowOpen();
            int mayorCount = GameBridge.GetLevelCollectionCount("MayorStates");
            List<Dictionary<string, object>> mayorCandidates = null;
            bool mayorOfferedResolved = false;
            if (mayorOpen)
            {
                int tier = Math.Max(1, Math.Min(4, mayorCount + 1));
                var allTier = GameBridge.GetMayorList(tier);
                var offeredIds = Patches.MayorSyncPatch.GetActiveOfferedMayorIds();
                if (offeredIds != null && offeredIds.Count > 0 && allTier != null)
                {
                    mayorCandidates = new List<Dictionary<string, object>>(2);
                    foreach (string oid in offeredIds)
                    {
                        var hit = allTier.Find(m => m != null && m.TryGetValue("id", out var iv) && string.Equals(iv?.ToString(), oid, StringComparison.Ordinal));
                        if (hit != null) mayorCandidates.Add(hit);
                    }
                    mayorOfferedResolved = mayorCandidates.Count == offeredIds.Count;
                }
            }

            // Vanilla ZXLevelState time scaling: 1.4f divisor -> 84,000 ms/day, 3,500 ms/hour!
            int gameSecObs = (int)(gameMs / 1400.0);
            int colDayObs = gameSecObs / 60;
            int colHourObs = gameSecObs * 24 / 60 - colDayObs * 24;
            double colHoursExact = gameMs / 3500.0;

            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["tick"] = game.IAIterationInt,
                ["gameTimeMs"] = gameMs,
                ["colonyDay"] = colDayObs,
                ["colonyHour"] = colHourObs,
                ["colonyHours"] = Math.Round(colHoursExact, 2),
                ["survivalDaysToWin"] = daysToWin,
                ["theme"] = themeStr,
                ["nCells"] = nCells,
                ["paused"] = game.Paused,
                ["gameSpeed"] = game.GameSpeed,
                ["tps"] = Math.Round(perfTps, 1),
                ["mspt"] = Math.Round(perfMspt, 1),
                ["levelEnded"] = GameBridge.IsLevelEnded(),
                ["endStatus"] = GameBridge.GetLevelEndStatus(),
                ["mayorCount"] = mayorCount,
                ["mayorWindowOpen"] = mayorOpen,
                ["mayorOfferedResolved"] = mayorOfferedResolved,
                ["mayorCandidates"] = mayorCandidates,
                ["economy"] = new Dictionary<string, object>
                {
                    ["gold"] = eco.Gold,
                    ["goldProd"] = eco.GoldProd,
                    ["goldByCc"] = eco.GoldByCc,
                    ["armyGold"] = eco.ArmyGold,
                    ["structGold"] = eco.StructGold,
                    ["wood"] = eco.Wood,
                    ["stone"] = eco.Stone,
                    ["iron"] = eco.Iron,
                    ["oil"] = eco.Oil,
                    ["woodProd"] = eco.WoodProd,
                    ["stoneProd"] = eco.StoneProd,
                    ["ironProd"] = eco.IronProd,
                    ["oilProd"] = eco.OilProd,
                    ["storage"] = eco.ResourceStorage,
                    ["colonists"] = eco.Colonists,
                    ["maxColonists"] = eco.MaxColonists,
                    ["foodFree"] = eco.FoodSupply - eco.FoodNeeded,
                    ["workersFree"] = eco.WorkersSupply - eco.WorkersNeeded,
                    ["energyFree"] = eco.EnergySupply - eco.EnergyNeeded,
                    ["nMarkets"] = eco.NMarkets
                },
                ["explored32"] = explored32,
                ["watched32"] = watched32,
                ["energy32"] = energy32,
                ["noise32"] = noise32,
                ["playerEntities"] = playerEnts,
                ["veteranUnitIds"] = veteranUnitIds,
                ["visibleEnemies"] = visibleEnemies,
                ["senseHalo"] = new Dictionary<string, object>
                {
                    ["bldgApproach"] = bldgApproachOut,
                    ["unitAcousticCoeff"] = unitAcousticOut,
                    ["unitAcousticExpectedWakes"] = unitAcousticWakesOut,
                    ["colonyOuterHeat"] = colonyOuterHeatOut
                },
                ["pickups"] = visiblePickups,
                ["trainQueueCount"] = trainQueueCount,
                ["buildCmdsReady"] = buildCmdsReady,
                ["techCmds"] = techCmds,
                ["executedTechs"] = executedTechs,
                ["upgradeableHouses"] = upgradeableHouses,
                ["waveAlert"] = BuildHonestUiWaveAlert(ls, colHoursExact)
            };
        }

        private static object AiPlaceWallLineTool(Dictionary<string, object> args)
        {
            string wallType = GetStr(args, "wallType") ?? "ZX.Entities.WallWood";
            string gateType = GetStr(args, "gateType") ?? "";
            int x1 = (int)Math.Round(GetFloat(args, "x1", 0f));
            int y1 = (int)Math.Round(GetFloat(args, "y1", 0f));
            int x2 = (int)Math.Round(GetFloat(args, "x2", 0f));
            int y2 = (int)Math.Round(GetFloat(args, "y2", 0f));
            int maxWalls = Math.Max(1, Math.Min(24, GetInt(args, "maxWalls", 12)));
            ulong builderId = GetULong(args, "builderId", 0);
            var ids = builderId != 0UL ? new[] { builderId } : Array.Empty<ulong>();

            Type wt = GameBridge.GameAssembly?.GetType(wallType);
            if (wt == null) throw new ArgumentException($"unknown wallType '{wallType}'");
            Type gt = !string.IsNullOrEmpty(gateType) ? GameBridge.GameAssembly?.GetType(gateType) : null;
            byte wallOwner = CommandInterceptor.LocalPlayerId;
            object wallBuildCmd = GameBridge.GetBuildCommandForType(wt);
            DXEntity wallBuilderEnt = builderId != 0UL
                ? DXGame.Current?.GetEntityByID(builderId)
                : (TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive
                    ? TABCoopMod.Sync.FactionOwnershipTracker.GetPrimaryCommandCenterForPlayer(wallOwner)
                    : GameBridge.GetCommandCenterEntity());
            if (wallBuildCmd != null && wallBuilderEnt != null && !GameBridge.CanExecuteCommandOnEntity(wallBuildCmd, wallBuilderEnt))
            {
                return new Dictionary<string, object>
                {
                    ["ok"] = false,
                    ["placedWalls"] = 0,
                    ["placedGate"] = false,
                    ["error"] = "wall build command unavailable or unaffordable"
                };
            }

            // Build 4-connected orthogonal wall path (never diagonal-only, respecting vanilla DisableDiagonalBuilding!)
            int dx = Math.Abs(x2 - x1), dy = Math.Abs(y2 - y1);
            int sx = x1 < x2 ? 1 : -1, sy = y1 < y2 ? 1 : -1;
            int err = dx - dy;
            var pts = new List<Point>(48);
            int cx = x1, cy = y1;
            for (int step = 0; step < 48; step++)
            {
                pts.Add(new Point(cx, cy));
                if (cx == x2 && cy == y2) break;
                int e2 = 2 * err;
                bool moveX = e2 > -dy;
                bool moveY = e2 < dx;
                if (moveX && moveY)
                {
                    // Insert orthogonal corner step so diagonal wall lines stay 4-connected with zero zombie gaps!
                    err -= dy;
                    cx += sx;
                    pts.Add(new Point(cx, cy));
                    err += dx;
                    cy += sy;
                }
                else if (moveX)
                {
                    err -= dy;
                    cx += sx;
                }
                else if (moveY)
                {
                    err += dx;
                    cy += sy;
                }
            }

            int placedWalls = 0;
            bool placedGate = false;
            int midIdx = pts.Count / 2;
            var size1 = new SizeF(1f, 1f);
            Rectangle gateRect = Rectangle.Empty;

            if (gt != null && pts.Count >= 4)
            {
                DXEntity gTmpl = DXGame.Current?.GetEntityFromType(gt) as DXEntity;
                float gw = gTmpl != null && gTmpl.CellSize.Width > 0 ? gTmpl.CellSize.Width : 3f;
                float gh = gTmpl != null && gTmpl.CellSize.Height > 0 ? gTmpl.CellSize.Height : 1f;
                // Rotate vertical gate (1x3) when wall runs vertically (dy > dx) so gate aligns flush with wall!
                SizeF gSize = dy > dx ? new SizeF(Math.Min(gw, gh), Math.Max(gw, gh)) : new SizeF(Math.Max(gw, gh), Math.Min(gw, gh));
                var gp = new PointF(pts[midIdx].X, pts[midIdx].Y);
                Rectangle candGateRect = gTmpl != null ? GameBridge.ResolveBuildCellArea(gTmpl, gp, gSize, gp) : Rectangle.Empty;
                bool gateCellsExist = !candGateRect.IsEmpty
                    && DXWorldGrid.ExistCell(candGateRect.Left, candGateRect.Top)
                    && DXWorldGrid.ExistCell(candGateRect.Right - 1, candGateRect.Bottom - 1);
                object gateBuildCmd = GameBridge.GetBuildCommandForType(gt);
                bool gateCmdOk = gateBuildCmd == null || wallBuilderEnt == null || GameBridge.CanExecuteCommandOnEntity(gateBuildCmd, wallBuilderEnt);
                if (gateCellsExist && gateCmdOk && GameBridge.CanPlaceBuildingAtTarget(gt, gp, gSize, gp, wallOwner))
                {
                    CommandInterceptor.Dispatch(new NetCommand
                    {
                        Type = NetCommandType.PlaceBuilding,
                        PlayerId = CommandInterceptor.LocalPlayerId,
                        BuildingTypeName = gateType,
                        ExecutorEntityIds = ids,
                        TargetPosition = gp,
                        TargetSize = gSize,
                        TargetOrigin = gp
                    });
                    placedGate = true;
                    gateRect = candGateRect;
                }
            }

            for (int i = 0; i < pts.Count && placedWalls < maxWalls; i++)
            {
                int px = pts[i].X, py = pts[i].Y;
                int occX = px - 1, occY = py - 1;
                if (placedGate && !gateRect.IsEmpty && gateRect.Contains(occX, occY)) continue;
                // ResolveBuildCellArea(1x1) truncates (px - 0.5, py - 0.5) -> actual occupied cell is (px - 1, py - 1)!
                // Use mask 6145u so walls can legally overwrite Traps (matching FindBuildSpot & AiLocalGrid48Tool).
                if (!DXWorldGrid.ExistCell(occX, occY) || !DXWorldGrid.IsCellAvailable(occX, occY, 6145u)) continue;
                var pt = new PointF(px, py);
                if (!GameBridge.CanPlaceBuildingAtTarget(wt, pt, size1, pt, wallOwner)) continue;

                CommandInterceptor.Dispatch(new NetCommand
                {
                    Type = NetCommandType.PlaceBuilding,
                    PlayerId = CommandInterceptor.LocalPlayerId,
                    BuildingTypeName = wallType,
                    ExecutorEntityIds = ids,
                    TargetPosition = pt,
                    TargetSize = size1,
                    TargetOrigin = pt
                });
                placedWalls++;
            }

            return new Dictionary<string, object>
            {
                ["ok"] = placedWalls > 0 || placedGate,
                ["placedWalls"] = placedWalls,
                ["placedGate"] = placedGate,
                ["linePoints"] = pts.Count
            };
        }

        private static object AiPlaceTrapPatchTool(Dictionary<string, object> args)
        {
            string trapType = GetStr(args, "trapType") ?? "ZX.Entities.TrapStakes";
            int cx = (int)Math.Round(GetFloat(args, "x", 0f));
            int cy = (int)Math.Round(GetFloat(args, "y", 0f));
            int width = Math.Max(1, Math.Min(6, GetInt(args, "width", 4)));
            int height = Math.Max(1, Math.Min(6, GetInt(args, "height", 3)));
            int maxTraps = Math.Max(1, Math.Min(16, GetInt(args, "maxTraps", 12)));
            ulong builderId = GetULong(args, "builderId", 0);
            var ids = builderId != 0UL ? new[] { builderId } : Array.Empty<ulong>();

            Type tt = GameBridge.GameAssembly?.GetType(trapType);
            if (tt == null) throw new ArgumentException($"unknown trapType '{trapType}'");

            // Verify tech unlock & real per-trap cost via native Build command on builder (respects mayor/theme discounts!)
            byte trapOwner = CommandInterceptor.LocalPlayerId;
            object trapBuildCmd = GameBridge.GetBuildCommandForType(tt);
            DXEntity trapBuilderEnt = builderId != 0UL
                ? DXGame.Current?.GetEntityByID(builderId)
                : (TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive
                    ? TABCoopMod.Sync.FactionOwnershipTracker.GetPrimaryCommandCenterForPlayer(trapOwner)
                    : GameBridge.GetCommandCenterEntity());
            if (trapBuildCmd != null && trapBuilderEnt != null && !GameBridge.CanExecuteCommandOnEntity(trapBuildCmd, trapBuilderEnt))
            {
                return new Dictionary<string, object>
                {
                    ["ok"] = false,
                    ["placedTraps"] = 0,
                    ["error"] = "trap build command unavailable or unaffordable"
                };
            }

            GameBridge.ReadRawLevelEconomyState(out var eco);
            int unitGold = trapType.IndexOf("TrapBlades", StringComparison.OrdinalIgnoreCase) >= 0 ? 100 : 30;
            int unitWood = trapType.IndexOf("TrapBlades", StringComparison.OrdinalIgnoreCase) >= 0 ? 0 : 3;
            int unitStone = 0;
            int unitIron = trapType.IndexOf("TrapBlades", StringComparison.OrdinalIgnoreCase) >= 0 ? 3 : 0;
            int unitOil = 0;
            if (trapBuildCmd != null && trapBuilderEnt != null && GameBridge.TryGetCommandResourceCost(trapBuildCmd, trapBuilderEnt, out var tCost))
            {
                unitGold = tCost.Gold;
                unitWood = tCost.Wood;
                unitStone = tCost.Stone;
                unitIron = tCost.Iron;
                unitOil = tCost.Oil;
            }
            int afford = maxTraps;
            if (unitGold > 0) afford = Math.Min(afford, Math.Max(0, eco.Gold / unitGold));
            if (unitWood > 0) afford = Math.Min(afford, Math.Max(0, eco.Wood / unitWood));
            if (unitStone > 0) afford = Math.Min(afford, Math.Max(0, eco.Stone / unitStone));
            if (unitIron > 0) afford = Math.Min(afford, Math.Max(0, eco.Iron / unitIron));
            if (unitOil > 0) afford = Math.Min(afford, Math.Max(0, eco.Oil / unitOil));
            if (afford <= 0)
            {
                return new Dictionary<string, object>
                {
                    ["ok"] = false,
                    ["placedTraps"] = 0,
                    ["error"] = "insufficient resources"
                };
            }

            // Build candidate cells sorted outward from (cx, cy), preferring exact compact width x height carpet
            var cands = new List<(int x, int y, int d2)>(64);
            int xMinCore = -(width / 2);
            int xMaxCore = xMinCore + width - 1;
            int yMinCore = -(height / 2);
            int yMaxCore = yMinCore + height - 1;
            for (int dy = yMinCore - 1; dy <= yMaxCore + 1; dy++)
            {
                for (int dx = xMinCore - 1; dx <= xMaxCore + 1; dx++)
                {
                    bool inCore = dx >= xMinCore && dx <= xMaxCore && dy >= yMinCore && dy <= yMaxCore;
                    int d2 = dx * dx + dy * dy + (inCore ? 0 : 100);
                    cands.Add((cx + dx, cy + dy, d2));
                }
            }
            cands.Sort((a, b) => a.d2.CompareTo(b.d2));

            int placedTraps = 0;
            var size1 = new SizeF(1f, 1f);
            for (int i = 0; i < cands.Count && placedTraps < afford; i++)
            {
                int px = cands[i].x, py = cands[i].y;
                // ResolveBuildCellArea(1x1) truncates (px - 0.5, py - 0.5) -> actual occupied cell is (px - 1, py - 1)!
                if (!DXWorldGrid.ExistCell(px - 1, py - 1) || !DXWorldGrid.IsCellAvailable(px - 1, py - 1)) continue;
                var pt = new PointF(px, py);
                if (!GameBridge.CanPlaceBuildingAtTarget(tt, pt, size1, pt, trapOwner)) continue;

                CommandInterceptor.Dispatch(new NetCommand
                {
                    Type = NetCommandType.PlaceBuilding,
                    PlayerId = CommandInterceptor.LocalPlayerId,
                    BuildingTypeName = trapType,
                    ExecutorEntityIds = ids,
                    TargetPosition = pt,
                    TargetSize = size1,
                    TargetOrigin = pt
                });
                placedTraps++;
            }

            return new Dictionary<string, object>
            {
                ["ok"] = placedTraps > 0,
                ["placedTraps"] = placedTraps,
                ["affordableCap"] = afford
            };
        }

        private static List<object> SerializeParamMods(object modsObj, BindingFlags bf)
        {
            var list = new List<object>();
            if (!(modsObj is IEnumerable mods)) return list;
            foreach (object mod in mods)
            {
                if (mod == null) continue;
                var mt = mod.GetType();
                var mrow = new Dictionary<string, object>();
                foreach (string pn in new[] { "ParametersType", "TemplateName", "TemplateType", "Parameter", "Operator", "Value" })
                {
                    var p = mt.GetProperty(pn, bf);
                    if (p == null || !p.CanRead) continue;
                    object v = p.GetValue(mod);
                    if (v == null) continue;
                    if (v is Type ty) mrow[pn] = ty.Name;
                    else if (v.GetType().IsEnum) mrow[pn] = v.ToString();
                    else mrow[pn] = v;
                }
                if (mrow.Count > 0) list.Add(mrow);
            }
            return list;
        }

        private static object DumpObjectProps(object obj, string[] propNames, BindingFlags bf)
        {
            var row = new Dictionary<string, object>();
            if (obj == null) return row;
            var ot = obj.GetType();
            foreach (string pName in propNames)
            {
                var prop = ot.GetProperty(pName, bf);
                if (prop == null || !prop.CanRead) continue;
                try
                {
                    object val = prop.GetValue(obj);
                    if (val == null) continue;
                    if (val is Type ty) row[pName] = ty.Name;
                    else if (val.GetType().IsEnum) row[pName] = val.ToString();
                    else if (val is float fv) row[pName] = (float.IsNaN(fv) || float.IsInfinity(fv)) ? 0.0 : Math.Round(fv, 5);
                    else if (val is double dv) row[pName] = (double.IsNaN(dv) || double.IsInfinity(dv)) ? 0.0 : Math.Round(dv, 5);
                    else if (val is int || val is long || val is bool || val is string || val is byte || val is short) row[pName] = val;
                }
                catch { }
            }
            return row;
        }

        private static object AiDumpRulesTool(Dictionary<string, object> args)
        {
            var game = DXGame.Current;
            var asm = GameBridge.GameAssembly;
            if (game == null || asm == null)
                return new Dictionary<string, object> { ["ok"] = false, ["error"] = "no active game" };

            var bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            var sf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

            // Dual-runtime reflection via ObfuscatedSymbols (works on both vanilla v1.0.14.29 and TABModLoader)
            var mGetEntityParams = game.GetType().GetMethod(ObfuscatedSymbols.Method_ZXGame_GetEntityName, bf, null, new[] { typeof(Type) }, null);
            var cmdBaseType = asm.GetType("ZX.Commands.ZXCommand");
            MethodInfo mCmdGetGeneric = null;
            if (cmdBaseType != null)
            {
                foreach (var mi in cmdBaseType.GetMethods(sf))
                {
                    if (mi.Name == ObfuscatedSymbols.Method_ZXCommand_GetGeneric && mi.IsGenericMethodDefinition && mi.GetParameters().Length == 0)
                    {
                        mCmdGetGeneric = mi;
                        break;
                    }
                }
            }
            var mCmdGetByName = cmdBaseType?.GetMethod(ObfuscatedSymbols.Method_ZXCommand_GetByName, sf, null, new[] { typeof(string) }, null);
            var mCmdGetParams = cmdBaseType?.GetMethod(ObfuscatedSymbols.Method_ZXEntity_GetDefaultParams, bf, null, Type.EmptyTypes, null);

            string[] entityNames = new[]
            {
                "ZX.Entities.CommandCenter",
                "ZX.Entities.TentHouse", "ZX.Entities.CottageHouse", "ZX.Entities.StoneHouse",
                "ZX.Entities.EnergyWoodTower", "ZX.Entities.MillWood", "ZX.Entities.MillIron", "ZX.Entities.PowerPlant",
                "ZX.Entities.HunterCottage", "ZX.Entities.FishermanCottage", "ZX.Entities.Farm", "ZX.Entities.AdvancedFarm",
                "ZX.Entities.Sawmill", "ZX.Entities.Quarry", "ZX.Entities.AdvancedQuarry", "ZX.Entities.OilPlatform",
                "ZX.Entities.WareHouse", "ZX.Entities.Market", "ZX.Entities.Bank", "ZX.Entities.TheInn",
                "ZX.Entities.WoodWorkshop", "ZX.Entities.StoneWorkshop", "ZX.Entities.Foundry",
                "ZX.Entities.SoldiersCenter", "ZX.Entities.AdvancedUnitCenter",
                "ZX.Entities.WallWood", "ZX.Entities.GateWood", "ZX.Entities.WallStone", "ZX.Entities.GateStone",
                "ZX.Entities.WatchTowerWood", "ZX.Entities.WatchTowerStone", "ZX.Entities.TrapStakes", "ZX.Entities.TrapBlades",
                "ZX.Entities.Ballista", "ZX.Entities.ShockingTower", "ZX.Entities.Executor", "ZX.Entities.MachineGun",
                "ZX.Entities.LookoutTower", "ZX.Entities.RadarTower",
                "ZX.Entities.TheGreatTelescope", "ZX.Entities.TheAcademy", "ZX.Entities.TheSpire",
                "ZX.Entities.TheTransmutator", "ZX.Entities.TheCrystalPalace", "ZX.Entities.TheVictorious",
                "ZX.Entities.Ranger", "ZX.Entities.SoldierRegular", "ZX.Entities.Sniper",
                "ZX.Entities.Lucifer", "ZX.Entities.Thanatos", "ZX.Entities.Titan",
                "ZX.Entities.ZombieWeakA", "ZX.Entities.ZombieWeakB", "ZX.Entities.ZombieWeakC",
                "ZX.Entities.ZombieWorkerA", "ZX.Entities.ZombieWorkerB",
                "ZX.Entities.ZombieMediumA", "ZX.Entities.ZombieMediumB",
                "ZX.Entities.ZombieDressedA", "ZX.Entities.ZombieStrongA",
                "ZX.Entities.ZombieVenom", "ZX.Entities.ZombieHarpy", "ZX.Entities.ZombieGiant", "ZX.Entities.ZombieMutant",
                "ZX.Entities.DoomBuildingSmall", "ZX.Entities.DoomBuildingMedium", "ZX.Entities.DoomBuildingLarge"
            };

            string[] entProps = new[]
            {
                "Colonists", "WorkersSupply", "WorkersNeeded", "FoodSupply", "FoodNeeded",
                "EnergySupply", "EnergyNeeded", "GoldCost", "WoodCost", "StoneCost", "IronCost", "OilCost",
                "GoldGen", "WoodGen", "StoneGen", "IronGen", "OilGen", "GoldGenPerColonist",
                "ResourcesStorage", "ResourcesGenerationTimeFactor", "ResourceCollectionType",
                "ResourceCollectionRadius", "ResourceCollectionCellValue",
                "FactorProductionNearBuildings", "FactorGoldNearBuildings", "FactorFoodNeedNearBuildings",
                "AffectedByEnhancerBuildings", "CanEnhanceNearBuildings", "ConvertResourcesIntoGold",
                "EnergyTransferRadius", "WatchRange", "BuildingTimeFactor", "BuildingTime", "FactorResourcesReturn",
                "MaxInstances", "MinColonistsRequisite", "ScorePoints",
                "Life", "Armor", "DeffensesLife", "LifeRegenFactor", "WalkSpeed", "RunSpeed", "ActivityAwarenessFactor",
                "MinRoamingDistance", "MaxRoamingDistance", "EntityWatchInterval", "Level",
                "Power", "ExperienceNeededToVeteran", "NHumansInside", "CanAvoidOverkill", "TerrainSpeedPercentage", "ExtraUnitsWhenInfected",
                "VenomDamageFactor", "FireDamageFactor",
                "DisableWithoutEnergy", "BuildingMargin", "SameBuildingMargin", "IgnoreBuildingsMargin",
                "InfectionNestSize", "InfectionNestMaxUnits",
                "UpgradeTo", "BuildingRequisite", "CommandRequisite", "MakeSoldiersVeteran", "ShowFullMap"
            };

            string[] cmdProps = new[]
            {
                "GoldCost", "WoodCost", "StoneCost", "IronCost", "OilCost",
                "BuildingTimeFactor", "BuildingTime", "BuildingRequisite", "CommandRequisite",
                "OnlyOneExecution", "Order", "Damage", "ActionRange", "MinTargetDistance", "EffectRadius",
                "MinFactorDamageInArea", "DamageType", "Activity", "ProyectileSpeed",
                "TimeLoad", "TimeAction", "TimeUnload", "TimePreAction", "TimePostAction", "TimeFactorAction"
            };

            var entities = new Dictionary<string, object>();
            foreach (string fullName in entityNames)
            {
                Type t = asm.GetType(fullName);
                if (t == null) continue;
                var row = new Dictionary<string, object>();
                try
                {
                    if (game.GetEntityFromType(t) is DXEntity tmplEnt && tmplEnt.CellSize.Width > 0 && tmplEnt.CellSize.Height > 0)
                        row["cellSize"] = new[] { tmplEnt.CellSize.Width, tmplEnt.CellSize.Height };
                }
                catch { }
                if (GameBridge.TryGetEntityResourcesCost(t, out int g, out int w, out int s, out int ir, out int o, out int f, out int wk, out int e))
                {
                    row["cost"] = new Dictionary<string, object>
                    {
                        ["gold"] = g, ["wood"] = w, ["stone"] = s, ["iron"] = ir, ["oil"] = o,
                        ["food"] = f, ["workers"] = wk, ["energy"] = e
                    };
                }
                try
                {
                    object dp = mGetEntityParams?.Invoke(game, new object[] { t });
                    if (dp != null)
                    {
                        row["params"] = DumpObjectProps(dp, entProps, bf);
                        var atk = new Dictionary<string, object>();
                        foreach (string atkName in new[] { "AttackCommandBasic", "AttackCommandVeteran", "ExtraAttackCommand" })
                        {
                            object ac = dp.GetType().GetProperty(atkName, bf)?.GetValue(dp);
                            if (ac is Type acType)
                            {
                                object resolved = null;
                                if (mCmdGetGeneric != null) resolved = mCmdGetGeneric.MakeGenericMethod(acType).Invoke(null, null);
                                if (resolved == null && mCmdGetByName != null) resolved = mCmdGetByName.Invoke(null, new object[] { acType.Name });
                                ac = resolved;
                            }
                            else if (ac is string acStr && mCmdGetByName != null)
                            {
                                ac = mCmdGetByName.Invoke(null, new object[] { acStr });
                            }
                            object adp = ac != null ? mCmdGetParams?.Invoke(ac, null) : null;
                            if (adp != null) atk[atkName] = DumpObjectProps(adp, cmdProps, bf);
                        }
                        if (atk.Count > 0) row["attacks"] = atk;
                    }
                }
                catch { }
                entities[t.Name] = row;
            }

            string[] techNames = new[]
            {
                "ZX.Commands.TechFarms", "ZX.Commands.TechWoodHouse", "ZX.Commands.TechWareHouse", "ZX.Commands.TechMarket",
                "ZX.Commands.TechSniper", "ZX.Commands.TechBallista", "ZX.Commands.TechLookoutTower",
                "ZX.Commands.TechStoneWorkshop", "ZX.Commands.TechPowerPlant", "ZX.Commands.TechStoneHouse",
                "ZX.Commands.TechBank", "ZX.Commands.TechStoneWall", "ZX.Commands.TechShockingTower", "ZX.Commands.TechRadarTower",
                "ZX.Commands.TechFoundry", "ZX.Commands.TechOilPlatform", "ZX.Commands.TechAdvancedUnitCenter",
                "ZX.Commands.TechAdvancedFarm", "ZX.Commands.TechAdvancedQuarry", "ZX.Commands.TechIronMill",
                "ZX.Commands.TechThanatos", "ZX.Commands.TechTitan",
                "ZX.Commands.TechExecutor", "ZX.Commands.TechMachineGun", "ZX.Commands.TechTrapStakes", "ZX.Commands.TechTrapBlades",
                "ZX.Commands.TechWatchTowerWood", "ZX.Commands.TechWatchTowerStone", "ZX.Commands.TechTheInn",
                "ZX.Commands.TechTheGreatTelescope", "ZX.Commands.TechTheSoldierAcademy", "ZX.Commands.TechTheElectricSpire",
                "ZX.Commands.TechTheCrystalPalace", "ZX.Commands.TechTheTransmutator", "ZX.Commands.TechTheVictorious"
            };
            var techs = new Dictionary<string, object>();
            foreach (string tn in techNames)
            {
                Type tt = asm.GetType(tn);
                if (tt == null || mCmdGetParams == null) continue;
                try
                {
                    object cmd = null;
                    if (mCmdGetGeneric != null && mCmdGetGeneric.IsGenericMethodDefinition)
                        cmd = mCmdGetGeneric.MakeGenericMethod(tt).Invoke(null, null);
                    if (cmd == null && mCmdGetByName != null)
                        cmd = mCmdGetByName.Invoke(null, new object[] { tt.Name });
                    object dp = cmd != null ? mCmdGetParams.Invoke(cmd, null) : null;
                    if (dp != null)
                    {
                        var trow = (Dictionary<string, object>)DumpObjectProps(dp, cmdProps, bf);
                        // Exact vanilla `ZX.Commands.Technology.#=zzwd2afLmAtDw` override: round(1.4 * BuildingTimeFactor * 50) seconds!
                        if (trow.TryGetValue("BuildingTimeFactor", out object btfObj) && btfObj != null)
                        {
                            float btf = Convert.ToSingle(btfObj, CultureInfo.InvariantCulture);
                            int techSec = (int)Math.Round(1.4f * btf * 50f);
                            trow["BuildingTime"] = techSec;
                            trow["ResearchTimeSeconds"] = techSec;
                            trow["ResearchTimeHours"] = Math.Round(techSec / 3.5, 4);
                        }
                        techs[tt.Name] = trow;
                    }
                }
                catch { }
            }

            // Dump all 4-tier ZXMayor entries (including Gender for exact 1-Male + 1-Female vanilla draw!)
            var mayors = new List<object>();
            try
            {
                var mayorType = asm.GetType("ZX.ZXMayor");
                var reg = mayorType?.GetField(ObfuscatedSymbols.Field_ZXMayor_Registry, sf)?.GetValue(null) as IDictionary;
                if (reg != null)
                {
                    string[] mProps = new[] { "ID", "Level", "Gender", "Active", "Custom", "ExtraGold", "ExtraWood", "ExtraStone", "ExtraIron", "ExtraOil", "IDBonusTechnologies", "IDBonusEntities" };
                    foreach (DictionaryEntry de in reg)
                    {
                        object mv = de.Value;
                        if (mv == null) continue;
                        var mrow = (Dictionary<string, object>)DumpObjectProps(mv, mProps, bf);
                        var mods = SerializeParamMods(mv.GetType().GetProperty("Mods", bf)?.GetValue(mv), bf);
                        if (mods.Count > 0) mrow["Mods"] = mods;
                        mayors.Add(mrow);
                    }
                }
            }
            catch { }

            // Dump all 6 ZXMapTheme ScoreFactors, food factors & parameter modifiers
            var themes = new Dictionary<string, object>();
            try
            {
                var themeType = asm.GetType("ZX.GameSystems.ZXMapTheme");
                var mAllThemes = themeType?.GetMethod(ObfuscatedSymbols.Method_ZXMapTheme_GetThemes, sf, null, Type.EmptyTypes, null);
                var dict = mAllThemes?.Invoke(null, null) as IDictionary;
                if (dict != null)
                {
                    string[] tProps = new[] { "IDTheme", "ScoreFactor", "EarthFoodFactor", "GrassFoodFactor", "TreesFoodFactor", "InfectionNestsFactor", "MinScoreFactorToUnlock" };
                    foreach (DictionaryEntry de in dict)
                    {
                        object tv = de.Value;
                        if (tv == null) continue;
                        var trow = (Dictionary<string, object>)DumpObjectProps(tv, tProps, bf);
                        var mods = SerializeParamMods(tv.GetType().GetProperty("Mods", bf)?.GetValue(tv), bf);
                        if (mods.Count > 0) trow["Mods"] = mods;
                        themes[de.Key.ToString()] = trow;
                    }
                }
            }
            catch { }

            // Live upgrade delta costs (`ZXResourcesCost.operator -`: max(0, target - source))
            var upgradePairs = new[]
            {
                new[] { "TentHouse", "CottageHouse" },
                new[] { "CottageHouse", "StoneHouse" },
                new[] { "MillWood", "MillIron" },
                new[] { "Farm", "AdvancedFarm" },
                new[] { "Quarry", "AdvancedQuarry" },
                new[] { "WallWood", "WallStone" },
                new[] { "GateWood", "GateStone" }
            };
            var upgrades = new Dictionary<string, object>();
            foreach (var pair in upgradePairs)
            {
                if (entities.TryGetValue(pair[0], out object sObj) && entities.TryGetValue(pair[1], out object tObj)
                    && sObj is Dictionary<string, object> sDict && tObj is Dictionary<string, object> tDict
                    && sDict.TryGetValue("cost", out object scObj) && tDict.TryGetValue("cost", out object tcObj)
                    && scObj is Dictionary<string, object> sc && tcObj is Dictionary<string, object> tc)
                {
                    var urow = new Dictionary<string, object>();
                    foreach (var kv in tc)
                    {
                        int sv = sc.TryGetValue(kv.Key, out object svObj) ? Convert.ToInt32(svObj) : 0;
                        int tv = Convert.ToInt32(kv.Value);
                        urow[kv.Key] = Math.Max(0, tv - sv);
                    }
                    upgrades[pair[0] + "_to_" + pair[1]] = urow;
                }
            }

            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["generation_interval_ms"] = 28000,
                ["building_time_formula"] = "round(1.4 * BuildingTimeFactor * 20) seconds",
                ["tech_time_formula"] = "round(1.4 * BuildingTimeFactor * 50) seconds",
                ["entities"] = entities,
                ["techs"] = techs,
                ["upgrades"] = upgrades,
                ["mayors_count"] = mayors.Count,
                ["mayors"] = mayors,
                ["themes"] = themes,
                ["has_entity_params_method"] = mGetEntityParams != null,
                ["has_cmd_params_method"] = mCmdGetParams != null
            };
        }

        /// <summary>
        /// Fog-honest 48x48 local grid probe centered at `(cx, cy)` for `SpatialPlacementUNet`.
        /// Unexplored cells are strictly zeroed/masked (`terrain=255, objects=0, oil=0, legal=0`),
        /// and `legal` + `yield` use the exact vanilla `CanPlaceBuildingAtTarget` and
        /// `TryComputeFullResourceYield` helpers on powered available cells only.
        /// </summary>
        private static object AiLocalGrid48Tool(Dictionary<string, object> args)
        {
            const int S = 48;
            const int Half = 24;
            var game = DXGame.Current;
            var level = DXLevel.Current;
            if (game == null || level == null
                || !GameBridge.TryGetGeneratedLevelContext(level, out _, out _, out var layerTerrain, out var layerObj, out int gN, out _)
                || layerTerrain == null || layerObj == null || gN <= 0)
            {
                return new Dictionary<string, object> { ["ok"] = false, ["error"] = "no active level layers" };
            }

            string typeName = GetStr(args, "buildingType") ?? "ZX.Entities.TentHouse";
            int cxI = (int)Math.Round(GetFloat(args, "cx"));
            int cyI = (int)Math.Round(GetFloat(args, "cy"));
            int x0 = cxI - Half;
            int y0 = cyI - Half;
            int maxR = Math.Max(4, Math.Min(Half, GetInt(args, "maxRadius", Half)));
            float minEnemyClearance = Math.Max(0f, GetFloat(args, "minEnemyClearance", 0f));
            float minEnemyClearSq = minEnemyClearance * minEnemyClearance;
            int minWood = GetInt(args, "minWood", 0);
            int minFood = GetInt(args, "minFood", 0);
            int minStone = GetInt(args, "minStone", 0);
            int minIron = GetInt(args, "minIron", 0);
            int minOil = GetInt(args, "minOil", 0);
            string yieldKind = (GetStr(args, "yieldKind") ?? "auto").ToLowerInvariant();

            Type bt = GameBridge.GameAssembly?.GetType(typeName);
            if (bt == null)
                return new Dictionary<string, object> { ["ok"] = false, ["error"] = $"unknown building type '{typeName}'" };

            int w = 2, h = 2;
            DXEntity tmpl = game.GetEntityFromType(bt) as DXEntity;
            if (tmpl != null && tmpl.CellSize.Width > 0 && tmpl.CellSize.Height > 0)
            {
                w = tmpl.CellSize.Width;
                h = tmpl.CellSize.Height;
            }
            var size = new SizeF(w, h);

            if (yieldKind == "auto")
            {
                if (minWood > 0 || typeName.EndsWith(".Sawmill", StringComparison.Ordinal)) yieldKind = "wood";
                else if (minFood > 0 || typeName.EndsWith(".Farm", StringComparison.Ordinal)
                    || typeName.EndsWith(".AdvancedFarm", StringComparison.Ordinal)
                    || typeName.EndsWith(".HunterCottage", StringComparison.Ordinal)
                    || typeName.EndsWith(".FishermanCottage", StringComparison.Ordinal)) yieldKind = "food";
                else if (minIron > 0) yieldKind = "iron";
                else if (minStone > 0) yieldKind = "stone";
                else if (typeName.EndsWith(".Quarry", StringComparison.Ordinal)
                    || typeName.EndsWith(".AdvancedQuarry", StringComparison.Ordinal)) yieldKind = "mineral";
                else if (minOil > 0 || typeName.EndsWith(".OilPlatform", StringComparison.Ordinal)) yieldKind = "oil";
                else yieldKind = "none";
            }
            bool needYield = tmpl != null && yieldKind != "none";

            int nCells = Math.Max(64, level.NCells);
            bool fullRevealGrid = GameBridge.IsFullMapRevealed();
            const int ShadowUnwatchedArgb = -1610612736; // Color.FromArgb(160, Color.Black).ToArgb()
            int[] expArr = null;
            int[] visArr = null;
            uint[,] energyGrid = null;
            object ml = GameBridge.GetMapLayersInstance();
            if (ml != null)
            {
                if (!fullRevealGrid)
                {
                    try
                    {
                        var fExp = HarmonyLib.AccessTools.Field(ml.GetType(), ObfuscatedSymbols.Field_MapLayers_ExploredCells);
                        expArr = fExp?.GetValue(ml) as int[];
                    }
                    catch { }
                    try
                    {
                        var fVis = HarmonyLib.AccessTools.Field(ml.GetType(), ObfuscatedSymbols.Field_MapLayers_VisibleCells);
                        visArr = fVis?.GetValue(ml) as int[];
                    }
                    catch { }
                }
                try { energyGrid = GameBridge.GetMapLayersEnergyGrid(ml); } catch { }
            }
            bool isOilGrid = string.Equals(typeName, "ZX.Entities.OilPlatform", StringComparison.Ordinal);
            bool isGateGrid = typeName.IndexOf("Gate", StringComparison.OrdinalIgnoreCase) >= 0;
            bool isTrapGrid = typeName.IndexOf("Trap", StringComparison.OrdinalIgnoreCase) >= 0;
            int engW = energyGrid != null ? energyGrid.GetLength(0) : 0;
            int engH = energyGrid != null ? energyGrid.GetLength(1) : 0;

            byte[] terrain = new byte[S * S];
            byte[] objects = new byte[S * S];
            byte[] flags = new byte[S * S];
            byte[] yieldBuf = new byte[S * S];
            byte[] oilBuf = new byte[S * S];
            for (int i = 0; i < S * S; i++) terrain[i] = 255;

            // Collect fog-honest explored OilSources (in-window) and living Zombies (for clearance + outer 8-dir threat)
            double[] outerDir = new double[8];
            var exploredThreats = minEnemyClearance > 0f ? new List<PointF>(128) : null;
            Type tZom = GameBridge.GameAssembly?.GetType("ZX.Entities.Zombie");
            if (game.Entities != null)
            {
                foreach (var ent in game.Entities)
                {
                    if (ent == null || ent.Disposed) continue;
                    if ((ent.ID & 0x8000000000000000UL) != 0) continue;
                    int ex = ent.CellX;
                    int ey = ent.CellY;
                    if (ex < 0 || ey < 0 || ex >= nCells || ey >= nCells) continue;
                    int eIdx = ey * nCells + ex;
                    if (!fullRevealGrid && (expArr == null || eIdx < 0 || eIdx >= expArr.Length || expArr[eIdx] == -16777216))
                        continue;

                    string tn = ent.GetType().Name;
                    if (tn == "OilSource")
                    {
                        int lx = ex - x0;
                        int ly = ey - y0;
                        if (lx >= 0 && lx < S && ly >= 0 && ly < S)
                            oilBuf[ly * S + lx] = 1;
                        continue;
                    }
                    if (tZom != null && tZom.IsInstanceOfType(ent) && GameBridge.GetLifeValue(ent) > 0)
                    {
                        float ddx = ent.Position.X - cxI;
                        float ddy = ent.Position.Y - cyI;
                        float rrSq = ddx * ddx + ddy * ddy;
                        if (exploredThreats != null && rrSq <= (Half + minEnemyClearance + 4f) * (Half + minEnemyClearance + 4f))
                            exploredThreats.Add(ent.Position);
                        if (rrSq >= 22f * 22f && rrSq <= 72f * 72f)
                        {
                            double ang = Math.Atan2(ddy, ddx);
                            int sec = ((int)Math.Floor((ang + Math.PI / 8.0) / (Math.PI / 4.0))) & 7;
                            // Unified BTK weights matching `map_schema.py` (`ZOMBIE_BTK_WEIGHTS` + Mutant 65 / Giant 150)
                            double wt = 1.6;
                            if (tn.IndexOf("Giant", StringComparison.OrdinalIgnoreCase) >= 0) wt = 150.0;
                            else if (tn.IndexOf("Mutant", StringComparison.OrdinalIgnoreCase) >= 0) wt = 65.0;
                            else if (tn.StartsWith("ZombieStrong", StringComparison.Ordinal) || tn.IndexOf("Chubby", StringComparison.OrdinalIgnoreCase) >= 0) wt = 6.0;
                            else if (tn.IndexOf("Venom", StringComparison.OrdinalIgnoreCase) >= 0 || tn.IndexOf("Harpy", StringComparison.OrdinalIgnoreCase) >= 0) wt = 3.0;
                            else if (tn.StartsWith("ZombieDressed", StringComparison.Ordinal)) wt = 1.8;
                            else if (tn.StartsWith("ZombieWeak", StringComparison.Ordinal)) wt = 1.0;
                            outerDir[sec] += wt;
                        }
                    }
                }
            }
            for (int k = 0; k < 8; k++)
                outerDir[k] = Math.Round(Math.Tanh(outerDir[k] / 180.0), 4);

            int legalCount = 0;
            for (int ly = 0; ly < S; ly++)
            {
                int wy = y0 + ly;
                if (wy < 0 || wy >= gN || wy >= nCells) continue;
                int rowOff = ly * S;
                int expRow = wy * nCells;
                int absDy = Math.Abs(wy - cyI);
                for (int lx = 0; lx < S; lx++)
                {
                    int wx = x0 + lx;
                    if (wx < 0 || wx >= gN || wx >= nCells) continue;
                    int eIdx = expRow + wx;
                    bool cellExp = fullRevealGrid || (expArr != null && eIdx >= 0 && eIdx < expArr.Length && expArr[eIdx] != -16777216);

                    // For 1x1 structures (Wall/Trap/Hunter/Fisherman/Tesla/Towers), ResolveBuildCellArea truncates
                    // (wx - 0.5, wy - 0.5) -> (wx - 1, wy - 1). Decouple chkExp from cellExp so legal 1x1 cells on
                    // the SE fog edge are still probed while keeping unexplored terrain strictly fog-honest (255)!
                    int chkX = (w == 1) ? (wx - 1) : wx;
                    int chkY = (h == 1) ? (wy - 1) : wy;
                    bool chkExp = (chkX == wx && chkY == wy)
                        ? cellExp
                        : (chkX >= 0 && chkY >= 0 && chkX < nCells && chkY < nCells
                           && (fullRevealGrid || (expArr != null && (chkY * nCells + chkX) < expArr.Length && expArr[chkY * nCells + chkX] != -16777216)));
                    if (!cellExp && !chkExp) continue;

                    int oIdx = rowOff + lx;
                    byte fl = 0;
                    bool cellPlay = false;
                    bool cellEng = false;
                    if (cellExp)
                    {
                        int tv = (int)layerTerrain[wx, wy];
                        terrain[oIdx] = tv < 0 ? (byte)255 : (byte)tv;
                        objects[oIdx] = (byte)(int)layerObj[wx, wy];

                        cellPlay = level.IsCellInPlayableArea(new Point(wx, wy));
                        cellEng = energyGrid != null && wx < engW && wy < engH && energyGrid[wx, wy] > 0u;
                        bool cellWat = fullRevealGrid || (visArr != null && eIdx >= 0 && eIdx < visArr.Length && visArr[eIdx] != ShadowUnwatchedArgb);
                        fl = 1;
                        if (cellPlay) fl |= 2;
                        if (cellEng) fl |= 4;
                        if (cellWat) fl |= 16;
                    }

                    bool chkPlay = (chkX == wx && chkY == wy)
                        ? cellPlay
                        : (chkX >= 0 && chkY >= 0 && chkX < gN && chkY < gN && level.IsCellInPlayableArea(new Point(chkX, chkY)));
                    bool chkEng = (chkX == wx && chkY == wy)
                        ? cellEng
                        : (energyGrid != null && chkX >= 0 && chkY >= 0 && chkX < engW && chkY < engH && energyGrid[chkX, chkY] > 0u);

                    bool availOk = chkExp && DXWorldGrid.ExistCell(chkX, chkY) && (
                        isOilGrid
                            ? DXWorldGrid.IsCellAvailable(chkX, chkY, 14336u)
                            : (isTrapGrid
                                ? DXWorldGrid.IsCellAvailable(chkX, chkY)
                                : (isGateGrid || DXWorldGrid.IsCellAvailable(chkX, chkY, 6145u))));

                    if (chkPlay && chkEng && absDy <= maxR && Math.Abs(wx - cxI) <= maxR && availOk)
                    {
                        bool clearOk = true;
                        if (exploredThreats != null)
                        {
                            for (int ti = 0; ti < exploredThreats.Count; ti++)
                            {
                                float tx = exploredThreats[ti].X - wx;
                                float ty = exploredThreats[ti].Y - wy;
                                if (tx * tx + ty * ty < minEnemyClearSq)
                                {
                                    clearOk = false;
                                    break;
                                }
                            }
                        }

                        if (clearOk)
                        {
                            var pt = new PointF(wx, wy);
                            if (GameBridge.CanPlaceBuildingAtTarget(bt, pt, size, pt))
                            {
                                bool yieldOk = true;
                                byte yByte = 0;
                                if (needYield)
                                {
                                    Rectangle rect = GameBridge.ResolveBuildCellArea(tmpl, pt, size, pt);
                                    if (rect.Width > 0 && rect.Height > 0
                                        && TryComputeFullResourceYield(rect, tmpl, out int wyld, out int fyld, out int syld, out int iyld, out int oyld))
                                    {
                                        int val = 0;
                                        switch (yieldKind)
                                        {
                                            case "wood": val = wyld; yieldOk = wyld >= Math.Max(minWood, 1); break;
                                            case "food": val = fyld; yieldOk = fyld >= Math.Max(minFood, 1); break;
                                            case "stone": val = syld; yieldOk = syld >= Math.Max(minStone, 1); break;
                                            case "iron": val = iyld; yieldOk = iyld >= Math.Max(minIron, 1); break;
                                            case "mineral": val = Math.Max(syld, iyld); yieldOk = val >= 1; break;
                                            case "oil": val = oyld; yieldOk = oyld >= Math.Max(minOil, 1); break;
                                        }
                                        yByte = (byte)Math.Max(0, Math.Min(255, val));
                                    }
                                    else
                                    {
                                        yieldOk = false;
                                    }
                                }

                                if (yieldOk)
                                {
                                    fl |= 8;
                                    yieldBuf[oIdx] = yByte;
                                    legalCount++;
                                }
                            }
                        }
                    }
                    flags[oIdx] = fl;
                }
            }

            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["x0"] = x0,
                ["y0"] = y0,
                ["sizeW"] = w,
                ["sizeH"] = h,
                ["gridN"] = gN,
                ["legalCount"] = legalCount,
                ["terrainB64"] = Convert.ToBase64String(terrain),
                ["objectsB64"] = Convert.ToBase64String(objects),
                ["flagsB64"] = Convert.ToBase64String(flags),
                ["yieldB64"] = Convert.ToBase64String(yieldBuf),
                ["oilB64"] = Convert.ToBase64String(oilBuf),
                ["outerDir"] = outerDir,
            };
        }

        private static object AdjutantControlTool(Dictionary<string, object> args)
        {
            string op = (GetStr(args, "op") ?? "status").Trim().ToLowerInvariant();
            int squadId = GetInt(args, "squadId", AI.TacticalAdjutantManager.SelectedSquadId);

            switch (op)
            {
                case "toggle_quick_menu":
                    UI.CoopQuickMenuPanel.Toggle();
                    break;
                case "open_quick_menu":
                    UI.CoopQuickMenuPanel.SetOpen(true);
                    break;
                case "close_quick_menu":
                    UI.CoopQuickMenuPanel.Close();
                    break;
                case "toggle_drawer":
                    UI.TacticalAdjutantPanel.ToggleDrawer();
                    break;
                case "toggle_help":
                    if (!UI.TacticalAdjutantPanel.IsDrawerOpen)
                        UI.TacticalAdjutantPanel.ToggleDrawer();
                    typeof(UI.TacticalAdjutantPanel).GetProperty("IsHelpOpen", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                        ?.SetValue(null, !UI.TacticalAdjutantPanel.IsHelpOpen, null);
                    if (args != null && args.ContainsKey("tab"))
                    {
                        typeof(UI.TacticalAdjutantPanel).GetProperty("ActiveHelpTab", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                            ?.SetValue(null, Math.Max(0, Math.Min(2, GetInt(args, "tab", 0))), null);
                    }
                    break;
                case "create_squad":
                {
                    string modeStr = (GetStr(args, "mode") ?? "semi").ToLowerInvariant();
                    var m = modeStr == "local" ? AI.AdjutantSquadMode.LocalAssist : AI.AdjutantSquadMode.SemiAuto;
                    AI.TacticalAdjutantManager.CreateSquadFromSelection(m);
                    break;
                }
                case "cycle_mode":
                    AI.TacticalAdjutantManager.CycleSquadMode(squadId);
                    break;
                case "toggle_noise":
                    AI.TacticalAdjutantManager.ToggleSquadWeaponsFree(squadId);
                    break;
                case "set_sector":
                    AI.TacticalAdjutantManager.AssignSquadSector(
                        squadId,
                        new PointF(GetFloat(args, "x", 128f), GetFloat(args, "y", 128f)),
                        GetFloat(args, "radius", AI.TacticalAdjutantManager.DefaultSectorRadius));
                    break;
                case "silence_retreat":
                    AI.TacticalAdjutantManager.TriggerSilenceRetreat(squadId);
                    break;
                case "disband":
                    AI.TacticalAdjutantManager.DisbandSquad(squadId);
                    break;
            }

            AI.TacticalAdjutantManager.GetSummaryCounts(out int running, out int empty, out int totalUnits);
            var squadList = new List<Dictionary<string, object>>();
            foreach (var sq in AI.TacticalAdjutantManager.Squads)
            {
                squadList.Add(new Dictionary<string, object>
                {
                    ["id"] = sq.Id,
                    ["name"] = sq.GetDisplayName(),
                    ["mode"] = sq.Mode.ToString(),
                    ["weaponsFree"] = sq.WeaponsFree,
                    ["hasSector"] = sq.HasCustomSector,
                    ["sectorRadius"] = sq.SectorRadius,
                    ["autoAccept"] = sq.AutoAcceptNewUnits,
                    ["softCap"] = sq.SoftCap,
                    ["unitCount"] = sq.UnitIds.Count
                });
            }

            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["available"] = AI.TacticalAdjutantManager.IsAvailableInCurrentLevel(),
                ["drawerOpen"] = UI.TacticalAdjutantPanel.IsDrawerOpen,
                ["helpOpen"] = UI.TacticalAdjutantPanel.IsHelpOpen,
                ["masterPaused"] = AI.TacticalAdjutantManager.MasterPaused,
                ["runningSquads"] = running,
                ["emptyActiveSquads"] = empty,
                ["totalManagedUnits"] = totalUnits,
                ["squads"] = squadList
            };
        }

        private static int CountAliveZombiesFast(DXGame game)
        {
            if (game == null) return 0;
            Type typeZombie = GameBridge.GameAssembly?.GetType("ZX.Entities.Zombie");
            if (typeZombie == null) return 0;
            int cnt = 0;
            if (game.EntitiesOfType(typeZombie) is IEnumerable<DXEntity> zombies)
            {
                foreach (var e in zombies)
                {
                    if (e == null || e.Disposed || (e.ID & 0x8000000000000000UL) != 0) continue;
                    if (GameBridge.GetLifeValue(e) > 0) cnt++;
                }
            }
            return cnt;
        }

        private static object PruneArenaTool(Dictionary<string, object> args)
        {
            var game = DXGame.Current;
            var ls = GameBridge.CurrentLevelState;
            if (game == null || ls == null)
                throw new InvalidOperationException("No active level loaded");

            SyncStepMode = false;
            PendingStepTicks = 0;
            Determinism.SwarmAlgorithmicOptManager.FlushAllKinematicBodiesToPhysics();
            Determinism.ZombieSimulationLodManager.FlushAllDormantBucketsAndRestoreMasks();

            float radius = GetFloat(args, "radius", 45.0f);
            bool removeNests = GetBool(args, "removeDoomVillages", false);
            string savePath = GetStr(args, "savePath");

            // Locate primary CommandCenter as default arena origin
            float cx = GetFloat(args, "centerX", -1f);
            float cy = GetFloat(args, "centerY", -1f);
            if (cx < 0f || cy < 0f)
            {
                Type typeStruct = GameBridge.GameAssembly?.GetType("ZX.Entities.Structure");
                if (typeStruct != null && game.EntitiesOfType(typeStruct) is IEnumerable<DXEntity> structs)
                {
                    foreach (var e in structs)
                    {
                        if (e == null || e.Disposed || !GameBridge.IsPlayerEntity(e)) continue;
                        if (string.Equals(GetCachedAiObsTypeName(e.GetType()), "CommandCenter", StringComparison.Ordinal))
                        {
                            cx = e.Position.X;
                            cy = e.Position.Y;
                            break;
                        }
                    }
                }
            }
            if (cx < 0f || cy < 0f)
                throw new InvalidOperationException("CommandCenter not found and centerX/centerY omitted");

            float r2 = radius * radius;
            var toRemove = new List<DXEntity>(4096);
            int keptZombies = 0;
            Type typeZombie = GameBridge.GameAssembly?.GetType("ZX.Entities.Zombie");
            if (typeZombie != null && game.EntitiesOfType(typeZombie) is IEnumerable<DXEntity> zombies)
            {
                foreach (var e in zombies)
                {
                    if (e == null || e.Disposed || (e.ID & 0x8000000000000000UL) != 0) continue;
                    float dx = e.Position.X - cx;
                    float dy = e.Position.Y - cy;
                    if (dx * dx + dy * dy > r2)
                        toRemove.Add(e);
                    else if (GameBridge.GetLifeValue(e) > 0)
                        keptZombies++;
                }
            }

            int prunedNests = 0;
            if (removeNests)
            {
                Type typeStruct = GameBridge.GameAssembly?.GetType("ZX.Entities.Structure");
                Type typeNest = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CInfectionNest);
                if (typeStruct != null && typeNest != null && game.EntitiesOfType(typeStruct) is IEnumerable<DXEntity> structs)
                {
                    foreach (var e in structs)
                    {
                        if (e == null || e.Disposed || GameBridge.IsPlayerEntity(e)) continue;
                        if (e.Components != null && e.Components.Exists(c => c != null && typeNest.IsInstanceOfType(c)))
                        {
                            float dx = e.Position.X - cx;
                            float dy = e.Position.Y - cy;
                            if (dx * dx + dy * dy > r2)
                            {
                                toRemove.Add(e);
                                prunedNests++;
                            }
                        }
                    }
                }
            }

            int prunedTotal = 0;
            for (int i = 0; i < toRemove.Count; i++)
            {
                var e = toRemove[i];
                if (e == null || e.Disposed) continue;
                try { if (e.InScene) e.RemoveFromScene(); } catch { }
                try { e.Dispose(); } catch { }
                prunedTotal++;
            }

            Determinism.ActiveUpdateEntityManager.Invalidate();
            Determinism.ZombieWatcherCoarseGrid.Invalidate();
            Determinism.TargetOccupancyGrid.Invalidate();

            long saveSize = 0L;
            if (!string.IsNullOrWhiteSpace(savePath))
            {
                string dir = Path.GetDirectoryName(savePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
                GameBridge.WriteSaveFile(savePath);
                if (File.Exists(savePath))
                    saveSize = new FileInfo(savePath).Length;
            }

            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["cx"] = Math.Round(cx, 2),
                ["cy"] = Math.Round(cy, 2),
                ["radius"] = radius,
                ["prunedZombies"] = prunedTotal - prunedNests,
                ["prunedNests"] = prunedNests,
                ["keptZombies"] = keptZombies,
                ["savePath"] = savePath ?? string.Empty,
                ["saveSizeBytes"] = saveSize
            };
        }

        private static object LoadArenaSaveTool(Dictionary<string, object> args)
        {
            string path = GetStr(args, "path");
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                throw new InvalidOperationException($"Arena save not found: '{path}'");

            bool enterSyncStep = GetBool(args, "enterSyncStep", true);
            bool includeObs = GetBool(args, "includeObs", true);
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();

            SyncStepMode = false;
            PendingStepTicks = 0;

            // ZXGame.LoadGameAndEnter resolves relative/non-Saves paths inside SavesDirectory;
            // stage _tabcoop_arena_* files with their exact filename (preserving .zxcheck binding) into SavesDirectory.
            string loadPath = path;
            string savesDir = GameBridge.GetSavesDirectory();
            string srcDir = Path.GetDirectoryName(path) ?? string.Empty;
            if (!string.IsNullOrEmpty(savesDir) && !string.Equals(Path.GetFullPath(srcDir).TrimEnd('\\'), Path.GetFullPath(savesDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(savesDir)) Directory.CreateDirectory(savesDir);
                string dstSav = Path.Combine(savesDir, Path.GetFileName(path));
                File.Copy(path, dstSav, overwrite: true);
                string srcChk = Path.ChangeExtension(path, ".zxcheck");
                if (File.Exists(srcChk))
                    File.Copy(srcChk, Path.ChangeExtension(dstSav, ".zxcheck"), overwrite: true);
                loadPath = dstSav;
            }

            if (!GameBridge.IsSaveLoadable(loadPath))
                throw new InvalidOperationException($"ZXGame rejected arena save as unloadable (check .zxcheck): '{loadPath}'");
            object prevLs = GameBridge.CurrentLevelState;
            GameBridge.PrepareForProgrammaticLoad();
            GameBridge.LoadSaveFileAndEnter(loadPath);
            CoopSessionManager.NotifyExternalLoadStarted();
            GameBridge.KickLoadingFade(700.0);

            int polls = 0;
            Func<object> waitLoaded = null;
            waitLoaded = () =>
            {
                polls++;
                GameBridge.KickLoadingFade(700.0);
                var g = DXGame.Current;
                object curLs = GameBridge.CurrentLevelState;
                bool isNewLevel = curLs != null && (prevLs == null || !ReferenceEquals(curLs, prevLs));
                bool ready = g != null
                    && isNewLevel
                    && !GameBridge.IsGameLoading()
                    && !GameBridge.IsLoadingFadeInScene();
                if (!ready && polls < 2400)
                {
                    ScheduleDeferredStage(1, waitLoaded);
                    return null;
                }
                if (!ready)
                    throw new InvalidOperationException($"Timed out loading arena save '{loadPath}' (polls={polls}, hasLs={curLs != null}, isNew={isNewLevel}, isLoading={GameBridge.IsGameLoading()}, fadeInScene={GameBridge.IsLoadingFadeInScene()})");

                if (enterSyncStep && TestHarnessConfig.HeadlessNoRender)
                {
                    SyncStepMode = true;
                    PendingStepTicks = 0;
                    g.Paused = false;
                }

                double loadMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                var res = new Dictionary<string, object>
                {
                    ["ok"] = true,
                    ["path"] = path,
                    ["tick"] = g.IAIterationInt,
                    ["loadWallMs"] = Math.Round(loadMs, 1),
                    ["zombiesAlive"] = CountAliveZombiesFast(g),
                    ["syncStepMode"] = SyncStepMode
                };
                if (includeObs)
                    res["obs"] = AiLiveObsTool(args);
                return res;
            };

            ScheduleDeferredStage(1, waitLoaded);
            return null;
        }

        private static object StepTicksTool(Dictionary<string, object> args)
        {
            var game = DXGame.Current;
            if (game == null || GameBridge.CurrentLevelState == null)
                throw new InvalidOperationException("No active level loaded");

            int ticks = GetInt(args, "ticks", 12);
            bool includeObs = GetBool(args, "includeObs", true);
            if (ticks < 0)
            {
                SyncStepMode = false;
                PendingStepTicks = 0;
                return new Dictionary<string, object> { ["ok"] = true, ["syncStepMode"] = false, ["tick"] = game.IAIterationInt };
            }

            if (!TestHarnessConfig.HeadlessNoRender)
                throw new InvalidOperationException("step_ticks requires HeadlessNoRender mode");

            // Optional atomic pre-step command batch (eliminates multi-RPC frame round-trip latency in Gym loop!)
            if (args != null && args.TryGetValue("commands", out object rawCmds) && rawCmds is IEnumerable cmdList)
            {
                foreach (object item in cmdList)
                {
                    if (!(item is Dictionary<string, object> cd)) continue;
                    string cTool = GetStr(cd, "tool");
                    var cArgs = cd.TryGetValue("args", out object ca) ? ca as Dictionary<string, object> : null;
                    if (string.IsNullOrEmpty(cTool)) continue;
                    try
                    {
                        if (string.Equals(cTool, "move_units", StringComparison.OrdinalIgnoreCase))
                            MoveUnits(cArgs ?? new Dictionary<string, object>());
                        else if (string.Equals(cTool, "issue_command", StringComparison.OrdinalIgnoreCase))
                            IssueRawCommand(cArgs ?? new Dictionary<string, object>());
                    }
                    catch { }
                }
            }

            SyncStepMode = true;
            game.Paused = false;
            if (ticks == 0)
            {
                PendingStepTicks = 0;
                var res0 = new Dictionary<string, object>
                {
                    ["ok"] = true,
                    ["startTick"] = game.IAIterationInt,
                    ["endTick"] = game.IAIterationInt,
                    ["ticksRan"] = 0,
                    ["stepWallMs"] = 0.0,
                    ["zombiesAlive"] = CountAliveZombiesFast(game)
                };
                if (includeObs) res0["obs"] = AiLiveObsTool(args);
                return res0;
            }

            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            int startTick = game.IAIterationInt;
            PendingStepTicks = ticks;
            int waitFrames = 0;

            Func<object> waitStepped = null;
            waitStepped = () =>
            {
                waitFrames++;
                var g = DXGame.Current;
                bool done = g == null || GameBridge.IsLevelEnded() || PendingStepTicks <= 0 || g.IAIterationInt >= startTick + ticks || waitFrames >= 64;
                if (!done)
                {
                    ScheduleDeferredStage(1, waitStepped);
                    return null;
                }
                PendingStepTicks = 0;
                double stepMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                int endTick = g != null ? g.IAIterationInt : startTick;
                var res = new Dictionary<string, object>
                {
                    ["ok"] = true,
                    ["startTick"] = startTick,
                    ["endTick"] = endTick,
                    ["ticksRan"] = Math.Max(0, endTick - startTick),
                    ["stepWallMs"] = Math.Round(stepMs, 2),
                    ["zombiesAlive"] = CountAliveZombiesFast(g)
                };
                if (includeObs && g != null && GameBridge.CurrentLevelState != null)
                    res["obs"] = AiLiveObsTool(args);
                return res;
            };

            ScheduleDeferredStage(1, waitStepped);
            return null;
        }

        private static object AuditZombiesTool(Dictionary<string, object> args)
        {
            var game = DXGame.Current;
            if (game == null)
                return new Dictionary<string, object> { ["ok"] = false, ["error"] = "no DXGame" };

            int maxSamples = GetInt(args, "maxSamples", 20);
            if (maxSamples < 1) maxSamples = 1;
            if (maxSamples > 100) maxSamples = 100;

            object mapLayers = Determinism.HumanUnitDeathDiag.GetCurrentMapLayersSafe();
            bool showFull = GameBridge.GetLevelStateShowFullMap();
            bool hideEnemies = GameBridge.IsHideEnemiesIfNotWatched();
            var tZombie = GameBridge.TypeZombie;
            var tHuman = GameBridge.TypeHuman;

            var humanPositions = new List<PointF>(16);
            var humanSamples = new List<Dictionary<string, object>>(16);
            int oobHumanCount = 0;

            if (tHuman != null && game.EntitiesOfType(tHuman) is HashSet<DXEntity> humans)
            {
                foreach (DXEntity h in humans)
                {
                    if (h == null || h.Disposed || (h.ID & 0x8000000000000000UL) != 0UL) continue;
                    bool alive = GameBridge.IsEntityAlive(h);
                    Point cell = h.Cell;
                    bool existCell = DXWorldGrid.ExistCell(cell);
                    if (!existCell) oobHumanCount++;
                    if (alive) humanPositions.Add(h.Position);
                    var hso = h.SceneObject;
                    humanSamples.Add(new Dictionary<string, object>
                    {
                        ["id"] = h.ID,
                        ["type"] = h.GetType().Name,
                        ["owner"] = FactionOwnershipTracker.GetOwner(h.ID),
                        ["alive"] = alive,
                        ["life"] = GameBridge.GetLifeValue(h),
                        ["x"] = Math.Round(h.Position.X, 2),
                        ["y"] = Math.Round(h.Position.Y, 2),
                        ["cx"] = cell.X,
                        ["cy"] = cell.Y,
                        ["existCell"] = existCell,
                        ["vis"] = hso != null && hso.Visible,
                        ["opac"] = hso != null ? Math.Round(hso.Opacity, 3) : -1.0,
                        ["skip"] = hso != null && hso.SkipRenderingInNextFrame,
                        ["inScene"] = h.InScene && hso?.Scene != null
                    });
                }
            }

            int totalZ = 0, watchedZ = 0, invisWatched = 0, fadingWatched = 0, skipWatched = 0;
            int notInSceneWatched = 0, posBodyMismatch = 0, nearPlayerParked = 0, oobZ = 0;
            int dormCount = 0, kinCount = 0, offMapCount = 0;
            var samples = new List<Dictionary<string, object>>();

            if (tZombie != null && game.EntitiesOfType(tZombie) is HashSet<DXEntity> zombies)
            {
                foreach (DXEntity z in zombies)
                {
                    if (z == null || z.Disposed || (z.ID & 0x8000000000000000UL) != 0UL) continue;
                    if (!GameBridge.IsEntityAlive(z)) continue;
                    totalZ++;

                    Point cell = z.Cell;
                    bool existCell = DXWorldGrid.ExistCell(cell);
                    if (!existCell) oobZ++;

                    bool watched = mapLayers == null || Determinism.DeterministicFogWatchHelpers.IsCellWatchedForVisibility(mapLayers, cell);
                    bool dorm = Determinism.ZombieSimulationLodManager.IsEntityInDormantBucket(z);
                    bool kin = Determinism.SwarmAlgorithmicOptManager.IsKinematicBodyParked(z);
                    bool offMap = Determinism.ZombieSimulationLodManager.IsDormantBodyParkedOffMap(z);
                    if (dorm) dormCount++;
                    if (kin) kinCount++;
                    if (offMap) offMapCount++;

                    var so = z.SceneObject;
                    bool vis = so != null && so.Visible;
                    float opac = so != null ? so.Opacity : -1f;
                    bool skip = so != null && so.SkipRenderingInNextFrame;
                    bool inSc = z.InScene && so?.Scene != null;
                    PointF zp = z.Position;
                    PointF bp = z.Body != null && z.Body.Handle != IntPtr.Zero ? z.Body.PhysicPosition : zp;
                    float pbDist = (float)Math.Sqrt((bp.X - zp.X) * (bp.X - zp.X) + (bp.Y - zp.Y) * (bp.Y - zp.Y));
                    bool mismatch = !kin && !offMap && z.Body != null && z.Body.Handle != IntPtr.Zero && pbDist > 1.5f;
                    if (mismatch) posBodyMismatch++;

                    float minHumanDist = float.MaxValue;
                    for (int i = 0; i < humanPositions.Count; i++)
                    {
                        float dx = humanPositions[i].X - zp.X;
                        float dy = humanPositions[i].Y - zp.Y;
                        float d = (float)Math.Sqrt(dx * dx + dy * dy);
                        if (d < minHumanDist) minHumanDist = d;
                    }
                    bool badNearPark = (dorm || kin || offMap) && minHumanDist <= 12f;
                    if (badNearPark) nearPlayerParked++;

                    bool addSample = false;
                    string reason = null;
                    if (watched)
                    {
                        watchedZ++;
                        if (!vis || opac < 0.05f) { invisWatched++; addSample = true; reason = "invisWatched"; }
                        else if (opac < 0.99f) { fadingWatched++; if (minHumanDist <= 14f) { addSample = true; reason = "fadingNearHuman"; } }
                        if (skip) { skipWatched++; addSample = true; reason = reason ?? "skipRenderWatched"; }
                        if (!inSc) { notInSceneWatched++; addSample = true; reason = reason ?? "notInSceneWatched"; }
                    }
                    if (!existCell) { addSample = true; reason = reason ?? "oobCell"; }
                    if (mismatch) { addSample = true; reason = reason ?? "posBodyMismatch"; }
                    if (badNearPark) { addSample = true; reason = reason ?? "nearPlayerParked"; }

                    if (addSample && samples.Count < maxSamples)
                    {
                        samples.Add(new Dictionary<string, object>
                        {
                            ["reason"] = reason,
                            ["id"] = z.ID,
                            ["type"] = z.GetType().Name,
                            ["x"] = Math.Round(zp.X, 2),
                            ["y"] = Math.Round(zp.Y, 2),
                            ["cx"] = cell.X,
                            ["cy"] = cell.Y,
                            ["bx"] = Math.Round(bp.X, 2),
                            ["by"] = Math.Round(bp.Y, 2),
                            ["pbDist"] = Math.Round(pbDist, 2),
                            ["minHumanDist"] = minHumanDist < 9999f ? Math.Round(minHumanDist, 2) : -1.0,
                            ["watched"] = watched,
                            ["vis"] = vis,
                            ["opac"] = Math.Round(opac, 3),
                            ["skip"] = skip,
                            ["inScene"] = inSc,
                            ["enabled"] = GameBridge.IsEntityEnabled(z),
                            ["dormant"] = dorm,
                            ["kinParked"] = kin,
                            ["offMap"] = offMap
                        });
                    }
                }
            }

            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["tick"] = game.IAIterationInt,
                ["showFullMap"] = showFull,
                ["hideEnemiesIfNotWatched"] = hideEnemies,
                ["m6Engaged"] = Determinism.SwarmAlgorithmicOptManager.IsFarKinematicEngaged,
                ["totalZombies"] = totalZ,
                ["watchedZombies"] = watchedZ,
                ["dormantZombies"] = dormCount,
                ["kinParkedZombies"] = kinCount,
                ["offMapZombies"] = offMapCount,
                ["invisibleWatchedCount"] = invisWatched,
                ["fadingWatchedCount"] = fadingWatched,
                ["skipRenderWatchedCount"] = skipWatched,
                ["notInSceneWatchedCount"] = notInSceneWatched,
                ["posBodyMismatchCount"] = posBodyMismatch,
                ["nearPlayerParkedCount"] = nearPlayerParked,
                ["oobZombieCount"] = oobZ,
                ["oobHumanCount"] = oobHumanCount,
                ["inlineFogFixCount"] = Determinism.ZombieSimulationLodManager.InlineFogVisibleFixCount,
                ["humanDeathLogCount"] = Determinism.HumanUnitDeathDiag.DeathLogCount,
                ["humanDeathAlertCount"] = Determinism.HumanUnitDeathDiag.AlertLogCount,
                ["humanHitCount"] = Determinism.HumanUnitDeathDiag.TotalHitCount,
                ["humans"] = humanSamples,
                ["anomalies"] = samples
            };
        }
    }
}
