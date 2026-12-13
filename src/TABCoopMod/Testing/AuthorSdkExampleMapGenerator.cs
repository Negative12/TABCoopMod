using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using DXVision;
using HarmonyLib;
using TABCoopMod.Core;
using TABCoopMod.Sync;
using ZX;

namespace TABCoopMod.Testing
{
    /// <summary>
    /// Generates the two real binary Author SDK v1 example maps (.TABProject + .TABLevel + Strings.csv)
    /// into a standalone workspace folder using genuine DXProject.Current templates and engine serialization.
    /// </summary>
    public static class AuthorSdkExampleMapGenerator
    {
        private static readonly Guid Demo1Guid = new Guid("7a2c0b10-4b88-4f10-9a11-746162736431");
        private static readonly Guid Demo2Guid = new Guid("7a2c0b10-4b88-4f10-9a22-746162736432");

        public static Dictionary<string, object> GenerateAllExamples(string outputRoot)
        {
            if (GameBridge.TypeZXModFileCustomLevel == null || GameBridge.GameAssembly == null)
                throw new InvalidOperationException("GameBridge custom-level bindings are not initialized.");

            if (string.IsNullOrWhiteSpace(outputRoot))
            {
                outputRoot = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TABCoop_MapAuthor_SDK_v1"));
            }
            else
            {
                outputRoot = Path.GetFullPath(outputRoot);
            }

            Directory.CreateDirectory(outputRoot);

            var demo1Info = GenerateDemo1RandomRulesMap(outputRoot);
            var demo2Info = GenerateDemo2PresetMultiBaseMap(outputRoot);

            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["outputRoot"] = outputRoot,
                ["demo1"] = demo1Info,
                ["demo2"] = demo2Info
            };
        }

        // ====================================================================
        // Example Map 1: Random-Rule Map + Mode Selection + Alignment Comm Demo
        // ====================================================================

        private static Dictionary<string, object> GenerateDemo1RandomRulesMap(string outputRoot)
        {
            const string folderName = "01_RandomRules_ModeSelect_CommDemo";
            const string fileBase = "TABCoop_SDK_Demo1_RandomRules";

            string baseDir = Path.Combine(outputRoot, folderName);
            string projectDir = Path.Combine(baseDir, "Projects", fileBase);
            string levelDir = Path.Combine(baseDir, "CustomLevels", fileBase);
            Directory.CreateDirectory(projectDir);
            Directory.CreateDirectory(levelDir);

            string tabProjectPath = Path.Combine(projectDir, fileBase + ".TABProject");
            string tabLevelPath = Path.Combine(levelDir, fileBase + ".TABLevel");

            string stringsCsv = BuildDemo1StringsCsv();
            WriteUtf8BomFile(Path.Combine(projectDir, "Strings.csv"), stringsCsv);
            WriteUtf8BomFile(Path.Combine(levelDir, "Strings.csv"), stringsCsv);

            object modLevel = Activator.CreateInstance(GameBridge.TypeZXModFileCustomLevel, nonPublic: true);
            SetProp(modLevel, "ID", Demo1Guid);
            SetProp(modLevel, "ProjectAuthorName", "TABCoop SDK Demo");
            SetProp(modLevel, "ProjectName", "@LevelName");
            SetProp(modLevel, "ProjectDescription", "@LevelDescription");

            // Enum values: TDifficulty.Challenging (100), TInfectedPopulation.Medium (100)
            SetEnumIntProp(modLevel, "Difficulty", 100);
            SetEnumIntProp(modLevel, "InfectedPopulation", 100);

            DXLevel level = GetProp<DXLevel>(modLevel, "Level");
            if (level == null || level.Extension == null)
                throw new InvalidOperationException("Failed creating Demo1 ZXModFileCustomLevel.");

            EnsureAllEntityIdsNonZero(level);
            object ext = level.Extension;

            SetProp(ext, "Title", "@LevelName");
            SetProp(ext, "Description", "@LevelDescription");
            SetProp(ext, "ForceRandomGeneration", true);
            SetProp(ext, "AllowMayors", true);
            SetProp(ext, "GoalColonists", (int?)300);
            SetProp(ext, "GoalSurviveLastSwarm", (bool?)true);

            // 1. UserVariables: TABCoopConfig + runtime probes + PerPlayerVar + Shared variable
            IList userVars = GetProp<IList>(ext, "UserVariables");
            if (userVars != null)
            {
                userVars.Clear();
                userVars.Add(CreateUserVariable(
                    "TABCoopConfig",
                    isBoolean: false,
                    initialValueString: "0",
                    commentsText: "allowMultiFaction=true; waveScale2P=1.0; waveScale3P=1.0; startGridMobility=0; goalColonistsScale=1.0"));
                userVars.Add(CreateUserVariable(
                    "TABCoopActive",
                    isBoolean: true,
                    initialValueString: "false",
                    commentsText: "Runtime probe: true when running inside TABCoopMod multiplayer session."));
                userVars.Add(CreateUserVariable(
                    "TABCoopMultiFaction",
                    isBoolean: true,
                    initialValueString: "false",
                    commentsText: "Runtime probe: true when Multi-Faction (Independent Base) mode is active; false in Archon / Singleplayer."));
                userVars.Add(CreateUserVariable(
                    "TABCoopPlayerCount",
                    isBoolean: false,
                    initialValueString: "1",
                    commentsText: "Runtime probe: current player count (1..3)."));
                userVars.Add(CreateUserVariable(
                    "TABCoopInvokerPid",
                    isBoolean: false,
                    initialValueString: "1",
                    commentsText: "Runtime probe: player slot (1..3) invoking CustomCommandCenterCommand."));
                userVars.Add(CreateUserVariable(
                    "PlayerSupplyChoice",
                    isBoolean: false,
                    initialValueString: "0",
                    commentsText: "Registered via Log(\"TABCOOP:PerPlayerVar(PlayerSupplyChoice)\") for independent per-player tracking."));
                userVars.Add(CreateUserVariable(
                    "TeamDoctrineId",
                    isBoolean: false,
                    initialValueString: "0",
                    commentsText: "Global variable updated via SharedVote and aligned across all peers."));
            }

            string soldierSymbol = ResolveCodeVarSymbol("SoldierRegular", "Soldier");

            // 2. ScriptOnGameStart: register PerPlayerVar + show mode-aware probe welcome window
            object startScript = GetProp<object>(ext, "ScriptOnGameStart");
            if (startScript != null)
            {
                var startActions = new List<object>
                {
                    CreateGenericCodeAction(
                        condCode: null,
                        srcCode: "Log(\"TABCOOP:PerPlayerVar(PlayerSupplyChoice)\");"),
                    CreateShowWindowAction(
                        condCode: "!TABCoopActive",
                        title: "@WelcomeTitle",
                        text: "@WelcomeSingle"),
                    CreateShowWindowAction(
                        condCode: "TABCoopActive & !TABCoopMultiFaction",
                        title: "@WelcomeTitle",
                        text: "@WelcomeArchon"),
                    CreateShowWindowAction(
                        condCode: "TABCoopActive & TABCoopMultiFaction",
                        title: "@WelcomeTitle",
                        text: "@WelcomeMultiFaction")
                };
                SetActionChildren(GetProp<object>(startScript, "RootAction"), startActions, null);
            }

            // 3. LevelEvents: early 6H (PerPlayer) + 12H (SharedVote) + minimal neutral survival loop
            IList levelEvents = GetProp<IList>(ext, "LevelEvents");
            if (levelEvents != null)
            {
                levelEvents.Clear();

                // Event 1 (6H): PerPlayer independent choice & PerPlayerVar isolation
                object evPerPlayer = CreateLevelEvent(
                    id: 1001,
                    name: "SDK_Demo_PerPlayer_SupplyChoice",
                    gameTime: "6H",
                    repeatTime: null,
                    maxReps: 0,
                    generators: null,
                    attackCc: false,
                    autoNotify: false,
                    notifyAdvance: null,
                    showCountdown: false,
                    showMinimap: false,
                    showAsNextSwarm: false);
                var perPlayerScript = GetProp<object>(evPerPlayer, "Script");
                if (perPlayerScript != null)
                {
                    object setModeAct = CreateGenericCodeAction(null, "Log(\"TABCOOP:NextChoiceMode(PerPlayer)\");");

                    DXEntityTemplate rangerTpl = GameBridge.GetEntityTemplateByType(GameBridge.GameAssembly.GetType("ZX.Entities.Ranger"));
                    object optA = CreateGiveResourcesAction(
                        showWindow: false,
                        gold: 200,
                        wood: 10,
                        stone: 0,
                        iron: 0,
                        oil: 0,
                        food: 0,
                        energy: 0,
                        workers: 0,
                        srcCode: "PlayerSupplyChoice = 1; Log(\"TABCOOP:Banner(Local Supply A: +200 Gold, +10 Wood)\");");

                    object optB = CreateGiveBonusEntitiesAction(
                        showWindow: false,
                        template: rangerTpl,
                        quantity: 2,
                        srcCode: "PlayerSupplyChoice = 2; Log(\"TABCOOP:Banner(Local Supply B: +2 Rangers)\");");

                    object choosePerPlayer = CreateChooseOptionAction(
                        title: "@PerPlayerTitle",
                        text: "@PerPlayerText",
                        options: new List<(string Label, object Action)>
                        {
                            ("@PerPlayerOptA", optA),
                            ("@PerPlayerOptB", optB)
                        });

                    SetActionChildren(
                        GetProp<object>(perPlayerScript, "RootAction"),
                        new List<object> { setModeAct, choosePerPlayer },
                        null);
                }
                levelEvents.Add(evPerPlayer);

                // Event 2 (12H): SharedVote team-wide rule alignment & ApplyRules + TABCOOP: broadcast
                object evSharedVote = CreateLevelEvent(
                    id: 1002,
                    name: "SDK_Demo_SharedVote_RuleAlignment",
                    gameTime: "12H",
                    repeatTime: null,
                    maxReps: 0,
                    generators: null,
                    attackCc: false,
                    autoNotify: false,
                    notifyAdvance: null,
                    showCountdown: false,
                    showMinimap: false,
                    showAsNextSwarm: false);
                var sharedScript = GetProp<object>(evSharedVote, "Script");
                if (sharedScript != null)
                {
                    object setModeAct = CreateGenericCodeAction(null, "Log(\"TABCOOP:NextChoiceMode(SharedVote)\");");

                    object optSharedA = CreateGenericCodeAction(
                        condCode: null,
                        srcCode: "TeamDoctrineId = 1; ApplyRules(\"WallWood Life +20%; GateWood Life +20%;\"); Log(\"TABCOOP:GiveStone(ALL, 10)\"); Log(\"TABCOOP:Banner(Shared Doctrine 1: Wood Walls +20% HP & +10 Stone All)\");");

                    object optSharedB = CreateGenericCodeAction(
                        condCode: null,
                        srcCode: $"TeamDoctrineId = 2; Log(\"TABCOOP:GiveGold(ALL, 150)\"); Log(\"TABCOOP:GiveBonus(ALL, {soldierSymbol}, 1)\"); Log(\"TABCOOP:Banner(Shared Doctrine 2: +150 Gold & +1 Soldier All)\");");

                    object chooseShared = CreateChooseOptionAction(
                        title: "@SharedVoteTitle",
                        text: "@SharedVoteText",
                        options: new List<(string Label, object Action)>
                        {
                            ("@SharedVoteOptA", optSharedA),
                            ("@SharedVoteOptB", optSharedB)
                        });

                    SetActionChildren(
                        GetProp<object>(sharedScript, "RootAction"),
                        new List<object> { setModeAct, chooseShared },
                        null);
                }
                levelEvents.Add(evSharedVote);

                // Event 3 (10D): Minimal neutral periodic wave loop (no balance scaling)
                object evPeriodic = CreateLevelEvent(
                    id: 1003,
                    name: "SDK_Neutral_Periodic_Wave",
                    gameTime: "10D",
                    repeatTime: "10D",
                    maxReps: 3,
                    generators: "N | S | E | W",
                    attackCc: true,
                    autoNotify: true,
                    notifyAdvance: "12H",
                    showCountdown: true,
                    showMinimap: true,
                    showAsNextSwarm: true,
                    message: "@WavePeriodicMsg",
                    entityTypes: new[] { "ZombieWeakA 12-16" });
                levelEvents.Add(evPeriodic);

                // Event 4 (45D): Neutral Final Swarm
                object evFinal = CreateLevelEvent(
                    id: 1004,
                    name: "SDK_Neutral_Final_Swarm",
                    gameTime: "45D",
                    repeatTime: null,
                    maxReps: 1,
                    generators: "N & S & E & W",
                    attackCc: true,
                    autoNotify: true,
                    notifyAdvance: "1D",
                    showCountdown: true,
                    showMinimap: true,
                    showAsNextSwarm: true,
                    isFinalSwarm: true,
                    allInfectedToCc: true,
                    showAllMap: true,
                    message: "@WaveFinalMsg",
                    entityTypes: new[] { "ZombieMediumA 30-40" });
                levelEvents.Add(evFinal);

                // Event 5 (50D): Victory
                object evWon = CreateLevelEvent(
                    id: 1005,
                    name: "SDK_Neutral_Victory",
                    gameTime: "50D",
                    repeatTime: null,
                    maxReps: 1,
                    generators: null,
                    attackCc: false,
                    autoNotify: false,
                    notifyAdvance: null,
                    showCountdown: false,
                    showMinimap: false,
                    showAsNextSwarm: false,
                    gameWon: true);
                levelEvents.Add(evWon);
            }

            // 4. CustomCommandCenterCommand: uses TABCoopInvokerPid & Log("TABCOOP:GiveWood(INVOKER, 10)")
            object customCmdInfo = GetProp<object>(ext, "CustomCommandCenterCommand");
            if (customCmdInfo != null)
            {
                SetProp(customCmdInfo, "ID", "TABCOOP_SDK_SUPPLY_REQ");
                SetProp(customCmdInfo, "Name", "@CmdName");
                SetProp(customCmdInfo, "Description", "@CmdDesc");
                SetProp(customCmdInfo, "CounterExpression_ZXCode", "PlayerSupplyChoice");
                SetCustomCommandCostGold(customCmdInfo, 50);

                object cmdScript = GetProp<object>(customCmdInfo, "Script");
                if (cmdScript != null)
                {
                    var cmdActions = new List<object>
                    {
                        CreateGenericCodeAction(
                            condCode: "TABCoopActive",
                            srcCode: "Log(\"TABCOOP:GiveWood(INVOKER, 10)\"); Log(\"TABCOOP:Banner(P{TABCoopInvokerPid} invoked CC cmd: +10 Wood | Choice={PlayerSupplyChoice} Doctrine={TeamDoctrineId})\");"),
                        CreateGiveResourcesAction(
                            showWindow: false,
                            gold: 0,
                            wood: 10,
                            stone: 0,
                            iron: 0,
                            oil: 0,
                            food: 0,
                            energy: 0,
                            workers: 0,
                            condCode: "!TABCoopActive")
                    };
                    SetActionChildren(GetProp<object>(cmdScript, "RootAction"), cmdActions, null);
                }
            }

            using (Bitmap preview = CreateSdkPreviewBitmap(
                "Author SDK Demo 1",
                "Random Rules · Mode Choice & Comm",
                "Allow Archon / Multi-Faction · PerPlayer & SharedVote",
                Color.FromArgb(48, 168, 224)))
            {
                SetProp(modLevel, "PreviewImage", preview);
                GameBridge.WriteCustomLevelAndProjectFiles(modLevel, Demo1Guid, tabLevelPath, tabProjectPath);
            }

            var verify = GameBridge.VerifyProjectAndLevelDeserialization(tabLevelPath, tabProjectPath);
            var profile = CustomMapAnalyzer.AnalyzeLevelAndExtension(level, ext, Demo1Guid, fileBase, 100, 100);
            verify["analyzedForceRandom"] = profile.ForceRandomGeneration;
            verify["analyzedAllowMultiFaction"] = profile.AllowMultiFactionRandomGen;
            verify["analyzedHandCraftedMF"] = profile.HasHandCraftedMultiFactionPlaceholders;
            verify["tabLevelPath"] = tabLevelPath;
            verify["tabProjectPath"] = tabProjectPath;
            return verify;
        }

        // ====================================================================
        // Example Map 2: Fixed-Terrain Preset Multi-Base Multiplayer Demo
        // ====================================================================

        private static Dictionary<string, object> GenerateDemo2PresetMultiBaseMap(string outputRoot)
        {
            const string folderName = "02_PresetMultiBase_FixedMap_Demo";
            const string fileBase = "TABCoop_SDK_Demo2_PresetMultiBase";

            string baseDir = Path.Combine(outputRoot, folderName);
            string projectDir = Path.Combine(baseDir, "Projects", fileBase);
            string levelDir = Path.Combine(baseDir, "CustomLevels", fileBase);
            Directory.CreateDirectory(projectDir);
            Directory.CreateDirectory(levelDir);

            string tabProjectPath = Path.Combine(projectDir, fileBase + ".TABProject");
            string tabLevelPath = Path.Combine(levelDir, fileBase + ".TABLevel");

            string stringsCsv = BuildDemo2StringsCsv();
            WriteUtf8BomFile(Path.Combine(projectDir, "Strings.csv"), stringsCsv);
            WriteUtf8BomFile(Path.Combine(levelDir, "Strings.csv"), stringsCsv);

            object modLevel = Activator.CreateInstance(GameBridge.TypeZXModFileCustomLevel, nonPublic: true);
            SetProp(modLevel, "ID", Demo2Guid);
            SetProp(modLevel, "ProjectAuthorName", "TABCoop SDK Demo");
            SetProp(modLevel, "ProjectName", "@LevelName");
            SetProp(modLevel, "ProjectDescription", "@LevelDescription");
            SetEnumIntProp(modLevel, "Difficulty", 100);
            SetEnumIntProp(modLevel, "InfectedPopulation", 100);

            DXLevel level = GetProp<DXLevel>(modLevel, "Level");
            if (level == null || level.Extension == null)
                throw new InvalidOperationException("Failed creating Demo2 ZXModFileCustomLevel.");

            object ext = level.Extension;
            SetProp(ext, "Title", "@LevelName");
            SetProp(ext, "Description", "@LevelDescription");
            SetProp(ext, "ForceRandomGeneration", false);
            SetProp(ext, "AllowMayors", true);
            SetProp(ext, "GoalColonists", (int?)300);
            SetProp(ext, "GoalSurviveLastSwarm", (bool?)true);

            // Ensure DXWorldGrid matches 256x256 before inspecting PlayableArea or baking MapDrawer layers
            DXWorldGrid.Create(level.NCells, 0, 0, usePathFinding: false);

            // Base spots arranged inside the 256x256 playable diamond
            Point p1Cc = new Point(92, 160);
            Point p2Cc = new Point(160, 92);
            Point p3Cc = new Point(96, 96);

            // Spawn generator cells positioned outward from each base, clamped strictly inside PlayableArea
            Point sp1 = ClampCellToSafePlayable(level, 66, 184, 8f);
            Point sp2 = ClampCellToSafePlayable(level, 184, 66, 8f);
            Point sp3 = ClampCellToSafePlayable(level, 72, 72, 8f);

            // 1. Clear default template entities and place CommandCenter (P1) + TABCOOP_CC_P2/P3 + TABCOOP_OWNER_P1..P3
            level.Entities.Clear();

            Type tCc = GameBridge.TypeCommandCenter;
            Type tTent = GameBridge.GameAssembly.GetType("ZX.Entities.TentHouse");
            Type tTower = GameBridge.GameAssembly.GetType("ZX.Entities.WatchTowerWood");
            Type tRanger = GameBridge.GameAssembly.GetType("ZX.Entities.Ranger");

            DXEntityTemplate tplCc = GameBridge.GetEntityTemplateByType(tCc);
            DXEntityTemplate tplTent = GameBridge.GetEntityTemplateByType(tTent);
            DXEntityTemplate tplTower = GameBridge.GetEntityTemplateByType(tTower);
            DXEntityTemplate tplRanger = GameBridge.GetEntityTemplateByType(tRanger);
            DXEntityTemplate tplUnitGen = FindUnitGeneratorTemplate();

            if (tplCc == null || tplTent == null || tplTower == null || tplRanger == null || tplUnitGen == null)
                throw new InvalidOperationException("Missing required entity templates for Demo2 fixed map.");

            // P1 primary CommandCenter (vanilla requires 1 CommandCenter in fixed maps)
            DXEntity cc1 = CreateAndAddEntity(level, tplCc, p1Cc, nameId: null);
            // P2 & P3 CommandCenter placeholders (upgraded at load time to real CCs for occupied slots)
            CreateAndAddEntity(level, tplTent, p2Cc, nameId: "TABCOOP_CC_P2");
            CreateAndAddEntity(level, tplTent, p3Cc, nameId: "TABCOOP_CC_P3");

            // Starter buildings & units explicitly bound to P1 / P2 / P3 via TABCOOP_OWNER_P1..P3
            var basePoints = new[]
            {
                (Slot: (byte)1, Cc: p1Cc),
                (Slot: (byte)2, Cc: p2Cc),
                (Slot: (byte)3, Cc: p3Cc)
            };

            foreach (var b in basePoints)
            {
                string ownerTag = $"TABCOOP_OWNER_P{b.Slot}";
                CreateAndAddEntity(level, tplTent, new Point(b.Cc.X - 6, b.Cc.Y - 4), ownerTag);
                CreateAndAddEntity(level, tplTent, new Point(b.Cc.X - 6, b.Cc.Y - 1), ownerTag);
                CreateAndAddEntity(level, tplTower, new Point(b.Cc.X + 5, b.Cc.Y + 4), ownerTag);

                CreateAndAddEntity(level, tplRanger, new Point(b.Cc.X + 3, b.Cc.Y - 4), ownerTag);
                CreateAndAddEntity(level, tplRanger, new Point(b.Cc.X + 4, b.Cc.Y - 4), ownerTag);
                CreateAndAddEntity(level, tplRanger, new Point(b.Cc.X + 3, b.Cc.Y - 5), ownerTag);
                CreateAndAddEntity(level, tplRanger, new Point(b.Cc.X + 4, b.Cc.Y - 5), ownerTag);
            }

            // 2. Add vanilla N / S / E / W edge generators (for Final Swarm) + SPAWN_P1 / SPAWN_P2 / SPAWN_P3
            AddStandardEdgeGenerators(level);
            AddTaggedBaseUnitGenerator(level, tplUnitGen, "A", "SPAWN_P1", sp1);
            AddTaggedBaseUnitGenerator(level, tplUnitGen, "B", "SPAWN_P2", sp2);
            AddTaggedBaseUnitGenerator(level, tplUnitGen, "C", "SPAWN_P3", sp3);

            // 3. Paint fixed terrain, corridors, woods, ores, and outer zombie buffer and bake into level.Entities
            PaintPresetMultiBaseTerrain(level, ext, new[] { p1Cc, p2Cc, p3Cc }, new[] { sp1, sp2, sp3 });

            EnsureAllEntityIdsNonZero(level);

            // 4. UserVariables: forceMultiFaction=true + neutral 1.0 wave scaling + probes
            IList userVars = GetProp<IList>(ext, "UserVariables");
            if (userVars != null)
            {
                userVars.Clear();
                userVars.Add(CreateUserVariable(
                    "TABCoopConfig",
                    isBoolean: false,
                    initialValueString: "0",
                    commentsText: "forceMultiFaction=true; waveScale2P=1.0; waveScale3P=1.0; startGridMobility=0; goalColonistsScale=1.0"));
                userVars.Add(CreateUserVariable("TABCoopActive", true, "false", "Runtime probe: Co-op active."));
                userVars.Add(CreateUserVariable("TABCoopMultiFaction", true, "false", "Runtime probe: Multi-Faction active."));
                userVars.Add(CreateUserVariable("TABCoopPlayerCount", false, "1", "Runtime probe: active players (1..3)."));
            }

            // 5. ScriptOnGameStart: show active preset multi-base status
            object startScript = GetProp<object>(ext, "ScriptOnGameStart");
            if (startScript != null)
            {
                var startActions = new List<object>
                {
                    CreateShowWindowAction("!TABCoopActive", "@WelcomeTitle", "@WelcomeSingle"),
                    CreateShowWindowAction("TABCoopActive", "@WelcomeTitle", "@WelcomeCoop")
                };
                SetActionChildren(GetProp<object>(startScript, "RootAction"), startActions, null);
            }

            // 6. LevelEvents: periodic routed wave using SPAWN_P1..P3 + final swarm + victory
            IList levelEvents = GetProp<IList>(ext, "LevelEvents");
            if (levelEvents != null)
            {
                levelEvents.Clear();

                object evRouted = CreateLevelEvent(
                    id: 2001,
                    name: "SDK_PerBase_Routed_Swarm",
                    gameTime: "8D",
                    repeatTime: "8D",
                    maxReps: 3,
                    generators: "A | B | C",
                    attackCc: true,
                    autoNotify: true,
                    notifyAdvance: "12H",
                    showCountdown: true,
                    showMinimap: true,
                    showAsNextSwarm: true,
                    message: "@WavePerBaseMsg",
                    entityTypes: new[] { "ZombieWeakA 10-14" });
                levelEvents.Add(evRouted);

                object evFinal = CreateLevelEvent(
                    id: 2002,
                    name: "SDK_PresetMF_Final_Swarm",
                    gameTime: "40D",
                    repeatTime: null,
                    maxReps: 1,
                    generators: "N & S & E & W",
                    attackCc: true,
                    autoNotify: true,
                    notifyAdvance: "1D",
                    showCountdown: true,
                    showMinimap: true,
                    showAsNextSwarm: true,
                    isFinalSwarm: true,
                    allInfectedToCc: true,
                    showAllMap: true,
                    message: "@WaveFinalMsg",
                    entityTypes: new[] { "ZombieMediumA 25-35" });
                levelEvents.Add(evFinal);

                object evWon = CreateLevelEvent(
                    id: 2003,
                    name: "SDK_PresetMF_Victory",
                    gameTime: "45D",
                    repeatTime: null,
                    maxReps: 1,
                    generators: null,
                    attackCc: false,
                    autoNotify: false,
                    notifyAdvance: null,
                    showCountdown: false,
                    showMinimap: false,
                    showAsNextSwarm: false,
                    gameWon: true);
                levelEvents.Add(evWon);
            }

            using (Bitmap preview = CreateSdkPreviewBitmap(
                "Author SDK Demo 2",
                "Preset Multi-Base Fixed Map",
                "TABCOOP_CC_P2/P3 · OWNER_P1..3 · SPAWN_P1..3",
                Color.FromArgb(66, 214, 128)))
            {
                SetProp(modLevel, "PreviewImage", preview);
                GameBridge.WriteCustomLevelAndProjectFiles(modLevel, Demo2Guid, tabLevelPath, tabProjectPath);
            }

            var verify = GameBridge.VerifyProjectAndLevelDeserialization(tabLevelPath, tabProjectPath);
            var profile = CustomMapAnalyzer.AnalyzeLevelAndExtension(level, ext, Demo2Guid, fileBase, 100, 100);
            verify["analyzedForceRandom"] = profile.ForceRandomGeneration;
            verify["analyzedForceMultiFaction"] = profile.ForceMultiFaction;
            verify["analyzedHandCraftedMF"] = profile.HasHandCraftedMultiFactionPlaceholders;
            verify["tabLevelPath"] = tabLevelPath;
            verify["tabProjectPath"] = tabProjectPath;
            return verify;
        }

        // ====================================================================
        // Terrain & Entity Helpers (Demo 2)
        // ====================================================================

        private static void PaintPresetMultiBaseTerrain(DXLevel level, object ext, Point[] bases, Point[] spawns)
        {
            object mapDrawer = GetProp<object>(ext, "MapDrawer");
            if (mapDrawer == null) return;

            var layerTerrain = GetProp<DXGridLayerEnum<ZXMapLayerTerrainType>>(mapDrawer, "LayerTerrain");
            var layerObjects = GetProp<DXGridLayerEnum<ZXMapLayerObjectType>>(mapDrawer, "LayerObjects");
            var layerZombies = GetProp<DXGridLayerEnum<ZXMapLayerZombies>>(mapDrawer, "LayerZombies");

            int n = level.NCells;
            layerTerrain?.Fill(ZXMapLayerTerrainType.Earth);
            layerObjects?.Fill(ZXMapLayerObjectType.None);
            layerZombies?.Fill(ZXMapLayerZombies.None);

            // Subtle grass clearings around each base and corridors connecting P1-P3-P2-P1
            if (layerTerrain != null)
            {
                for (int i = 0; i < bases.Length; i++)
                {
                    PaintCircleTerrain(layerTerrain, n, bases[i].X, bases[i].Y, 13, ZXMapLayerTerrainType.Grass);
                    PaintCircleTerrain(layerTerrain, n, bases[i].X, bases[i].Y, 7, ZXMapLayerTerrainType.Earth);
                }

                CarveCorridorTerrain(layerTerrain, n, bases[0], bases[2], 3, ZXMapLayerTerrainType.Grass);
                CarveCorridorTerrain(layerTerrain, n, bases[2], bases[1], 3, ZXMapLayerTerrainType.Grass);
                CarveCorridorTerrain(layerTerrain, n, bases[0], bases[1], 3, ZXMapLayerTerrainType.Grass);
            }

            // Symmetric wood/stone/iron starter clusters around each base (outside starter structures & CC footprint)
            if (layerObjects != null)
            {
                for (int i = 0; i < bases.Length; i++)
                {
                    Point c = bases[i];
                    // Tree grove north-west of base
                    PaintRectObject(layerObjects, n, c.X - 11, c.Y + 4, c.X - 8, c.Y + 9, ZXMapLayerObjectType.Tree);
                    // Stone vein south-east of base
                    PaintRectObject(layerObjects, n, c.X + 8, c.Y - 4, c.X + 9, c.Y - 2, ZXMapLayerObjectType.MineralStone);
                    // Iron vein east-north of base
                    PaintRectObject(layerObjects, n, c.X + 8, c.Y + 6, c.X + 9, c.Y + 7, ZXMapLayerObjectType.MineralIron);
                }

                // Clear spawn pads explicitly
                for (int i = 0; i < spawns.Length; i++)
                    PaintRectObject(layerObjects, n, spawns[i].X - 4, spawns[i].Y - 4, spawns[i].X + 4, spawns[i].Y + 4, ZXMapLayerObjectType.None);
            }

            // Light outer zombie buffer well outside safe radius (>= 34 cells from any base & >= 5 from spawns)
            if (layerZombies != null)
            {
                RectangleF playable = level.PlayableArea;
                for (int x = 14; x < n - 14; x += 6)
                {
                    for (int y = 14; y < n - 14; y += 6)
                    {
                        if (!playable.IsEmpty && !playable.Contains(DXWorldGrid.ScenePointFromWorldCell(x, y, n)))
                            continue;
                        if (layerObjects != null && layerObjects[x, y] != ZXMapLayerObjectType.None)
                            continue;

                        bool tooCloseToBase = false;
                        for (int b = 0; b < bases.Length; b++)
                        {
                            int dx = x - bases[b].X;
                            int dy = y - bases[b].Y;
                            if (dx * dx + dy * dy < 34 * 34)
                            {
                                tooCloseToBase = true;
                                break;
                            }
                        }
                        if (tooCloseToBase) continue;

                        layerZombies[x, y] = ZXMapLayerZombies.Weak1;
                    }
                }
            }

            // Bake MapDrawer into DXLevel map layers
            AccessTools.Method(ext.GetType(), "UpdateLevel", Type.EmptyTypes)?.Invoke(ext, null);
        }

        private static void PaintCircleTerrain(DXGridLayerEnum<ZXMapLayerTerrainType> layer, int n, int cx, int cy, int r, ZXMapLayerTerrainType val)
        {
            int r2 = r * r;
            for (int x = Math.Max(0, cx - r); x <= Math.Min(n - 1, cx + r); x++)
            {
                for (int y = Math.Max(0, cy - r); y <= Math.Min(n - 1, cy + r); y++)
                {
                    int dx = x - cx;
                    int dy = y - cy;
                    if (dx * dx + dy * dy <= r2)
                        layer[x, y] = val;
                }
            }
        }

        private static void CarveCorridorTerrain(DXGridLayerEnum<ZXMapLayerTerrainType> layer, int n, Point a, Point b, int halfWidth, ZXMapLayerTerrainType val)
        {
            int steps = Math.Max(1, Math.Max(Math.Abs(b.X - a.X), Math.Abs(b.Y - a.Y)));
            for (int s = 0; s <= steps; s++)
            {
                int cx = (int)Math.Round(a.X + (b.X - a.X) * (s / (double)steps));
                int cy = (int)Math.Round(a.Y + (b.Y - a.Y) * (s / (double)steps));
                PaintCircleTerrain(layer, n, cx, cy, halfWidth, val);
            }
        }

        private static void PaintRectObject(DXGridLayerEnum<ZXMapLayerObjectType> layer, int n, int x0, int y0, int x1, int y1, ZXMapLayerObjectType val)
        {
            for (int x = Math.Max(1, x0); x <= Math.Min(n - 2, x1); x++)
            {
                for (int y = Math.Max(1, y0); y <= Math.Min(n - 2, y1); y++)
                {
                    layer[x, y] = val;
                }
            }
        }

        private static Point ClampCellToSafePlayable(DXLevel level, int desiredX, int desiredY, float sceneMargin)
        {
            RectangleF playable = level.PlayableArea;
            if (playable.IsEmpty)
                return new Point(desiredX, desiredY);

            RectangleF safe = playable;
            safe.Inflate(-sceneMargin, -sceneMargin);
            int n = level.NCells;

            if (safe.Contains(DXWorldGrid.ScenePointFromWorldCell(desiredX, desiredY, n)))
                return new Point(desiredX, desiredY);

            // Walk inward toward map center (n/2, n/2) until strictly inside safe playable area
            int cx = n / 2;
            int cy = n / 2;
            for (int t = 1; t <= 100; t++)
            {
                float alpha = t / 100f;
                int tx = (int)Math.Round(desiredX + (cx - desiredX) * alpha);
                int ty = (int)Math.Round(desiredY + (cy - desiredY) * alpha);
                if (safe.Contains(DXWorldGrid.ScenePointFromWorldCell(tx, ty, n)))
                    return new Point(tx, ty);
            }
            return new Point(cx, cy);
        }

        private static DXEntityTemplate FindUnitGeneratorTemplate()
        {
            Type cugType = GameBridge.GameAssembly.GetType(ObfuscatedSymbols.Type_CUnitGenerator);
            if (cugType == null || DXProject.Current?.EntityTemplates == null)
                return null;

            foreach (DXEntityTemplate tpl in DXProject.Current.EntityTemplates.Values)
            {
                if (tpl?.Entity != null && GameBridge.FindComponent(tpl.Entity, cugType) != null)
                    return tpl;
            }
            return null;
        }

        private static void AddStandardEdgeGenerators(DXLevel level)
        {
            Type mapGenType = GameBridge.GameAssembly.GetType(ObfuscatedSymbols.Type_MapGenerator);
            if (mapGenType == null) return;

            MethodInfo mCreateEdgeGens = null;
            foreach (MethodInfo m in mapGenType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            {
                var ps = m.GetParameters();
                if (ps.Length == 1 && ps[0].ParameterType == typeof(DXLevel) && typeof(IList).IsAssignableFrom(m.ReturnType))
                {
                    mCreateEdgeGens = m;
                    break;
                }
            }

            if (mCreateEdgeGens?.Invoke(null, new object[] { level }) is IEnumerable gens)
            {
                foreach (object gObj in gens)
                {
                    if (gObj is DXEntity ent)
                    {
                        if (ent.ID == 0UL) ent.ID = DXGuid.New();
                        level.Entities.Add(ent);
                    }
                }
            }
        }

        private static DXEntity AddTaggedBaseUnitGenerator(DXLevel level, DXEntityTemplate genTemplate, string generatorId, string spawnNameId, Point worldCell)
        {
            DXEntity genEnt = genTemplate.CreateInstance();
            genEnt.ID = DXGuid.New();

            if (genTemplate.DrawingLayer != DXEntityTemplate.TypeOfDrawingLayer.Object)
            {
                genEnt.Size = new SizeF(6f, 6f);
                genEnt.Position = DXWorldGrid.ScenePointFromWorldCell(worldCell.X, worldCell.Y, level.NCells);
            }
            else
            {
                genEnt.CellArea = new Rectangle(worldCell.X - 3, worldCell.Y - 3, 6, 6);
            }

            Type cugType = GameBridge.GameAssembly.GetType(ObfuscatedSymbols.Type_CUnitGenerator);
            DXComponent cug = GameBridge.FindComponent(genEnt, cugType);
            if (cug != null)
            {
                object cfg = AccessTools.Property(cugType, "Configuration")?.GetValue(cug, null);
                if (cfg != null)
                    AccessTools.Property(cfg.GetType(), "Name")?.SetValue(cfg, generatorId, null);
            }

            AttachNameId(genEnt, spawnNameId);
            level.Entities.Add(genEnt);
            return genEnt;
        }

        private static DXEntity CreateAndAddEntity(DXLevel level, DXEntityTemplate template, Point cell, string nameId)
        {
            DXEntity ent = template.CreateInstance(cell);
            if (ent.ID == 0UL)
                ent.ID = DXGuid.New();
            if (!string.IsNullOrEmpty(nameId))
                AttachNameId(ent, nameId);
            level.Entities.Add(ent);
            return ent;
        }

        private static void AttachNameId(DXEntity ent, string nameId)
        {
            if (ent == null || string.IsNullOrEmpty(nameId) || GameBridge.TypeCNameID == null)
                return;

            DXComponent comp = GameBridge.FindComponent(ent, GameBridge.TypeCNameID);
            if (comp == null)
            {
                comp = (DXComponent)Activator.CreateInstance(GameBridge.TypeCNameID);
                ent.AddComponent(comp);
            }
            SetProp(comp, "NameID", nameId);
        }

        private static void EnsureAllEntityIdsNonZero(DXLevel level)
        {
            if (level?.Entities == null) return;
            for (int i = 0; i < level.Entities.Count; i++)
            {
                if (level.Entities[i] != null && level.Entities[i].ID == 0UL)
                    level.Entities[i].ID = DXGuid.New();
            }
        }

        // ====================================================================
        // Reflection Builders for ZXUserVariable, ZXLevelEvent, ZXAction_*
        // ====================================================================

        private static object CreateUserVariable(string name, bool isBoolean, string initialValueString, string commentsText)
        {
            object uv = Activator.CreateInstance(GameBridge.TypeZXUserVariable, nonPublic: true);
            SetProp(uv, "Name", name);
            SetEnumIntProp(uv, "Type", isBoolean ? 1 : 0);
            SetProp(uv, "InitialValueString", initialValueString ?? (isBoolean ? "false" : "0"));
            SetProp(uv, "CommentsText", commentsText ?? string.Empty);
            return uv;
        }

        private static object CreateGenericCodeAction(string condCode, string srcCode)
        {
            object act = Activator.CreateInstance(GameBridge.TypeZXActionGenericCode, nonPublic: true);
            if (!string.IsNullOrEmpty(condCode)) SetProp(act, "Condition_ZXCode", condCode);
            if (!string.IsNullOrEmpty(srcCode)) SetProp(act, "Source_ZXCode", srcCode);
            return act;
        }

        private static object CreateShowWindowAction(string condCode, string title, string text)
        {
            object act = Activator.CreateInstance(GameBridge.TypeZXActionShowWindow, nonPublic: true);
            if (!string.IsNullOrEmpty(condCode)) SetProp(act, "Condition_ZXCode", condCode);
            SetProp(act, "WindowMessage", CreateWindowMessage(title, text));
            return act;
        }

        private static object CreateGiveResourcesAction(
            bool showWindow,
            int gold, int wood, int stone, int iron, int oil,
            int food, int energy, int workers,
            string srcCode = null,
            string condCode = null)
        {
            object act = Activator.CreateInstance(GameBridge.TypeZXActionGiveResources, nonPublic: true);
            SetProp(act, "ShowWindow", showWindow);
            SetProp(act, "AddExcedingAsPickableResources", true);
            if (!string.IsNullOrEmpty(condCode)) SetProp(act, "Condition_ZXCode", condCode);
            if (!string.IsNullOrEmpty(srcCode)) SetProp(act, "Source_ZXCode", srcCode);

            object pack = GetProp<object>(act, "ResourcesPack");
            if (pack != null)
            {
                SetProp(pack, "Gold", gold);
                SetProp(pack, "Wood", wood);
                SetProp(pack, "Stone", stone);
                SetProp(pack, "Iron", iron);
                SetProp(pack, "Oil", oil);
                SetProp(pack, "Food", food);
                SetProp(pack, "Energy", energy);
                SetProp(pack, "Workers", workers);
            }
            return act;
        }

        private static object CreateGiveBonusEntitiesAction(bool showWindow, DXEntityTemplate template, ushort quantity, string srcCode = null)
        {
            object act = Activator.CreateInstance(GameBridge.TypeZXActionGiveEntitiesAsBonus, nonPublic: true);
            SetProp(act, "ShowWindow", showWindow);
            if (!string.IsNullOrEmpty(srcCode)) SetProp(act, "Source_ZXCode", srcCode);

            object pack = GetProp<object>(act, "EntityBonusPack");
            if (pack != null && template != null && quantity > 0)
            {
                object b1 = GetProp<object>(pack, "Bonus1");
                if (b1 != null)
                {
                    SetProp(b1, "Template", template);
                    SetProp(b1, "Quantity", quantity);
                }
            }
            return act;
        }

        private static object CreateChooseOptionAction(string title, string text, List<(string Label, object Action)> options)
        {
            object act = Activator.CreateInstance(GameBridge.TypeZXActionChooseOption, nonPublic: true);
            SetProp(act, "WindowMessage", CreateWindowMessage(title, text));

            Type dataType = GameBridge.TypeZXActionChooseOption.GetNestedType("ActionData", BindingFlags.Public | BindingFlags.NonPublic);
            var childActions = new List<object>(options.Count);
            var extraData = new List<object>(options.Count);

            for (int i = 0; i < options.Count; i++)
            {
                childActions.Add(options[i].Action);
                object d = Activator.CreateInstance(dataType, nonPublic: true);
                SetProp(d, "Option", options[i].Label);
                extraData.Add(d);
            }

            SetActionChildren(act, childActions, extraData);
            return act;
        }

        private static void SetActionChildren(object parentAction, IList<object> children, IList<object> extraData)
        {
            if (parentAction == null) return;
            Type typedListType = typeof(List<>).MakeGenericType(GameBridge.TypeZXAction);
            IList typedChildren = (IList)Activator.CreateInstance(typedListType);
            foreach (object c in children)
                typedChildren.Add(c);

            SetProp(parentAction, "Actions", typedChildren);
            if (extraData != null)
                SetProp(parentAction, "ExtraDataForChildActions", extraData.ToList());
        }

        private static object CreateWindowMessage(string title, string text)
        {
            object wm = Activator.CreateInstance(GameBridge.TypeZXWindowMessage, nonPublic: true);
            SetProp(wm, "Title", title);
            SetProp(wm, "Text", text);
            return wm;
        }

        private static object CreateLevelEvent(
            int id,
            string name,
            string gameTime,
            string repeatTime,
            int maxReps,
            string generators,
            bool attackCc,
            bool autoNotify,
            string notifyAdvance,
            bool showCountdown,
            bool showMinimap,
            bool showAsNextSwarm,
            bool isFinalSwarm = false,
            bool allInfectedToCc = false,
            bool showAllMap = false,
            bool gameWon = false,
            string message = null,
            string[] entityTypes = null)
        {
            Type evType = GameBridge.GameAssembly.GetType(ObfuscatedSymbols.Type_ZXLevelEvent);
            object ev = Activator.CreateInstance(evType, nonPublic: true);
            SetProp(ev, "ID", id);
            SetProp(ev, "Name", name);
            SetProp(ev, "Random", new DXRandom(id * 7919 + 17));
            SetProp(ev, "GameTime", gameTime);
            if (!string.IsNullOrEmpty(repeatTime)) SetProp(ev, "RepeatTime", repeatTime);
            SetProp(ev, "MaxRepetitions", maxReps);
            if (!string.IsNullOrEmpty(generators)) SetProp(ev, "Generators", generators);
            SetProp(ev, "AttackCommandCenter", attackCc);
            SetProp(ev, "AutoNotifyPlayer", autoNotify);
            if (!string.IsNullOrEmpty(notifyAdvance)) SetProp(ev, "TimeToNotifyInAdvance", notifyAdvance);
            SetProp(ev, "ShowCountdown", showCountdown);
            SetProp(ev, "ShowMiniMapIndicator", showMinimap);
            SetProp(ev, "ShowAsNextSwarm", showAsNextSwarm);
            SetProp(ev, "FinalSwarm", isFinalSwarm);
            SetProp(ev, "AllInfectedToCommandCenter", allInfectedToCc);
            SetProp(ev, "ShowAllMap", showAllMap);
            SetProp(ev, "GameWon", gameWon);
            if (!string.IsNullOrEmpty(message)) SetProp(ev, "Message", message);

            if (entityTypes != null)
            {
                for (int i = 0; i < Math.Min(10, entityTypes.Length); i++)
                {
                    if (!string.IsNullOrWhiteSpace(entityTypes[i]))
                        SetProp(ev, "EntityType" + (i + 1), entityTypes[i]);
                }
            }

            return ev;
        }

        private static void SetCustomCommandCostGold(object customCmdInfo, int goldCost)
        {
            if (customCmdInfo == null) return;
            PropertyInfo pCost = customCmdInfo.GetType().GetProperty("ResourcesCost", BindingFlags.Public | BindingFlags.Instance);
            if (pCost == null) return;
            object boxedCost = Activator.CreateInstance(pCost.PropertyType);
            SetProp(boxedCost, "Gold", goldCost);
            pCost.SetValue(customCmdInfo, boxedCost, null);
        }

        private static string ResolveCodeVarSymbol(string preferred, string fallback)
        {
            try
            {
                if (GameBridge.TypeZXCodeVariablesAndFunctions != null)
                {
                    var dict = AccessTools.Property(GameBridge.TypeZXCodeVariablesAndFunctions, "Symbols")?.GetValue(null, null) as IDictionary;
                    if (dict != null)
                    {
                        if (dict.Contains(preferred)) return preferred;
                        if (dict.Contains(fallback)) return fallback;
                    }
                }
            }
            catch { }
            return fallback;
        }

        private static void SetProp(object obj, string propName, object value)
        {
            if (obj == null || string.IsNullOrEmpty(propName)) return;
            PropertyInfo p = obj.GetType().GetProperty(propName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            p?.SetValue(obj, value, null);
        }

        private static void SetEnumIntProp(object obj, string propName, int intVal)
        {
            if (obj == null || string.IsNullOrEmpty(propName)) return;
            PropertyInfo p = obj.GetType().GetProperty(propName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (p == null || !p.PropertyType.IsEnum) return;
            object enumVal = Enum.ToObject(p.PropertyType, intVal);
            p.SetValue(obj, enumVal, null);
        }

        private static T GetProp<T>(object obj, string propName) where T : class
        {
            if (obj == null || string.IsNullOrEmpty(propName)) return null;
            PropertyInfo p = obj.GetType().GetProperty(propName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            return p?.GetValue(obj, null) as T;
        }

        // ====================================================================
        // Preview Bitmaps & Localization Strings.csv
        // ====================================================================

        private static Bitmap CreateSdkPreviewBitmap(string badge, string title, string subtitle, Color accent)
        {
            var bmp = new Bitmap(320, 180, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                g.Clear(Color.FromArgb(18, 22, 30));

                using (var pen = new Pen(accent, 3f))
                    g.DrawRectangle(pen, 4, 4, 311, 171);

                string fontName = "Microsoft YaHei";
                try
                {
                    using (var test = new Font(fontName, 10f))
                    {
                        if (!string.Equals(test.Name, fontName, StringComparison.OrdinalIgnoreCase))
                            fontName = FontFamily.GenericSansSerif.Name;
                    }
                }
                catch { fontName = FontFamily.GenericSansSerif.Name; }

                var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                using (var fBadge = new Font(fontName, 13f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var fTitle = new Font(fontName, 18f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var fSub = new Font(fontName, 11f, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var brAccent = new SolidBrush(accent))
                using (var brWhite = new SolidBrush(Color.White))
                using (var brMuted = new SolidBrush(Color.FromArgb(180, 194, 210)))
                {
                    g.DrawString(badge, fBadge, brAccent, new RectangleF(14, 24, 292, 24), sf);
                    g.DrawString(title, fTitle, brWhite, new RectangleF(14, 58, 292, 40), sf);
                    g.DrawString(subtitle, fSub, brMuted, new RectangleF(14, 114, 292, 42), sf);
                }
            }
            return bmp;
        }

        private static void WriteUtf8BomFile(string path, string content)
        {
            File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        }

        private static string CsvRow(string id, string en, string chs, string cht)
        {
            return $"{id};{en};{en};{en};{en};{chs};{en};{en};{en};{en};{cht};{en};{en};";
        }

        private static string BuildDemo1StringsCsv()
        {
            var sb = new StringBuilder();
            sb.AppendLine("ID;EN;ES;PL;BR;CHS;KO;RU;DE;FR;CHT;JP;IT;");
            sb.AppendLine(CsvRow(
                "@LevelName",
                "[SDK Demo 1] Random Rules - Mode Select & Sync Comm",
                "[SDK 示例 1] 允许模式选择的规则随机图与对齐通信示范",
                "[SDK 範例 1] 允許模式選擇的規則隨機圖與對齊通信示範"));
            sb.AppendLine(CsvRow(
                "@LevelDescription",
                "Author SDK v1 Example 1: ForceRandomGeneration=true with TABCoopConfig allowMultiFaction=true and 1.0x neutral rules. Demonstrates probe UserVariables, PerPlayerVar isolation, PerPlayer vs SharedVote alignment, and CustomCommandCenterCommand INVOKER context.",
                "TABCoop Author SDK v1 示例地图 1：启用随机地形生成并配置 allowMultiFaction=true（执政官/独立基地双模式可选，波次与科技全保持 1.0x 中性原版设置）。完整演示运行期探针变量、PerPlayerVar 私有变量隔离、PerPlayer/SharedVote 两类弹窗对齐、ApplyRules 与指挥中心自定义按钮 INVOKER 通信。",
                "TABCoop Author SDK v1 範例地圖 1：啟用隨機地形生成並設定 allowMultiFaction=true（執政官/獨立基地雙模式可選，波次與科技皆保持 1.0x 中性原版設定）。完整示範執行期探針變數、PerPlayerVar 私有變數隔離、PerPlayer/SharedVote 兩類彈窗對齊、ApplyRules 與指揮中心自訂按鈕 INVOKER 通信。"));
            sb.AppendLine(CsvRow("@WelcomeTitle", "TABCoop SDK Probe", "TABCoop SDK 运行期探针检测", "TABCoop SDK 執行期探針檢測"));
            sb.AppendLine(CsvRow(
                "@WelcomeSingle",
                "Detected Singleplayer (TABCoopActive=false, Players={TABCoopPlayerCount}). Custom choices and CC button fall back to vanilla behavior.",
                "当前检测为【单人模式】（TABCoopActive=false，Players={TABCoopPlayerCount}）。所有自定义弹窗与指挥中心按钮将按单人原版逻辑运行。",
                "目前偵測為【單人模式】（TABCoopActive=false，Players={TABCoopPlayerCount}）。所有自訂彈窗與指揮中心按鈕將按單人原版邏輯運行。"));
            sb.AppendLine(CsvRow(
                "@WelcomeArchon",
                "Detected Co-op Archon Mode (TABCoopActive=true, MultiFaction=false, Players={TABCoopPlayerCount}). Team choices align via SharedVote.",
                "当前检测为【多人执政官模式】（TABCoopActive=true，MultiFaction=false，Players={TABCoopPlayerCount}）。队伍共控同一基地，规则选择通过 SharedVote 队内共享对齐。",
                "目前偵測為【多人執政官模式】（TABCoopActive=true，MultiFaction=false，Players={TABCoopPlayerCount}）。隊伍共控同一基地，規則選擇透過 SharedVote 隊內共享對齊。"));
            sb.AppendLine(CsvRow(
                "@WelcomeMultiFaction",
                "Detected Co-op Multi-Faction Mode (TABCoopActive=true, MultiFaction=true, Players={TABCoopPlayerCount}). PerPlayer choices run independently!",
                "当前检测为【多人独立基地模式】（TABCoopActive=true，MultiFaction=true，Players={TABCoopPlayerCount}）。在即将到来的 6H（PerPlayer）与 12H（SharedVote）事件中可观察两种对齐机制差异！",
                "目前偵測為【多人獨立基地模式】（TABCoopActive=true，MultiFaction=true，Players={TABCoopPlayerCount}）。在即將到來的 6H（PerPlayer）與 12H（SharedVote）事件中可觀察兩種對齊機制差異！"));
            sb.AppendLine(CsvRow("@PerPlayerTitle", "[6H Demo] PerPlayer Independent Choice", "[6H 示范] PerPlayer 独立分支与变量隔离", "[6H 示範] PerPlayer 獨立分支與變數隔離"));
            sb.AppendLine(CsvRow(
                "@PerPlayerText",
                "Triggered with Log(\"TABCOOP:NextChoiceMode(PerPlayer)\"). In Multi-Faction mode each player picks independently without overwriting teammates PlayerSupplyChoice!",
                "本事件前置调用 Log(\"TABCOOP:NextChoiceMode(PerPlayer)\")。在独立基地模式下，每位玩家各自弹窗选择并写入各自隔离的 PlayerSupplyChoice，互不覆盖队友进度与奖励：",
                "本事件前置呼叫 Log(\"TABCOOP:NextChoiceMode(PerPlayer)\")。在獨立基地模式下，每位玩家各自彈窗選擇並寫入各自隔離的 PlayerSupplyChoice，互不覆蓋隊友進度與獎勵："));
            sb.AppendLine(CsvRow("@PerPlayerOptA", "Choice 1: +200 Gold & +10 Wood (PlayerSupplyChoice = 1)", "方案 1：获取 +200 金币与 +10 木材（PlayerSupplyChoice = 1）", "方案 1：獲得 +200 金幣與 +10 木材（PlayerSupplyChoice = 1）"));
            sb.AppendLine(CsvRow("@PerPlayerOptB", "Choice 2: +2 Bonus Rangers (PlayerSupplyChoice = 2)", "方案 2：获取 2 名奖励游侠（PlayerSupplyChoice = 2）", "方案 2：獲得 2 名獎勵遊俠（PlayerSupplyChoice = 2）"));
            sb.AppendLine(CsvRow("@SharedVoteTitle", "[12H Demo] SharedVote Team Rule Alignment", "[12H 示范] SharedVote 全队规则对齐", "[12H 示範] SharedVote 全隊規則對齊"));
            sb.AppendLine(CsvRow(
                "@SharedVoteText",
                "Triggered with Log(\"TABCOOP:NextChoiceMode(SharedVote)\"). The first teammate confirmation in lockstep commits the decision for the entire team and closes all modals!",
                "本事件调用 Log(\"TABCOOP:NextChoiceMode(SharedVote)\")（含 ApplyRules 或全局变量修改时引擎也会自动设为 SharedVote）。全队同步弹窗，任一队友率先确认即按锁步顺序作为全队统一决策生效并自动关闭所有人窗口：",
                "本事件呼叫 Log(\"TABCOOP:NextChoiceMode(SharedVote)\")（含 ApplyRules 或全域變數修改時引擎亦會自動設為 SharedVote）。全隊同步彈窗，任一隊友率先確認即按鎖步順序作為全隊統一決策生效並自動關閉所有人視窗："));
            sb.AppendLine(CsvRow("@SharedVoteOptA", "Doctrine 1: ApplyRules(Wood Walls +20% HP) + GiveStone(ALL, 10)", "方针 1：ApplyRules 木墙生命+20% 并全员 GiveStone(ALL, 10)", "方針 1：ApplyRules 木牆生命+20% 並全員 GiveStone(ALL, 10)"));
            sb.AppendLine(CsvRow("@SharedVoteOptB", "Doctrine 2: GiveGold(ALL, 150) + GiveBonus(ALL, Soldier, 1)", "方针 2：全员 GiveGold(ALL, 150) 并 GiveBonus(ALL, 士兵, 1)", "方針 2：全員 GiveGold(ALL, 150) 並 GiveBonus(ALL, 士兵, 1)"));
            sb.AppendLine(CsvRow("@CmdName", "SDK Supply Request (INVOKER)", "SDK 物资申领（INVOKER 定向示范）", "SDK 物資申領（INVOKER 定向示範）"));
            sb.AppendLine(CsvRow(
                "@CmdDesc",
                "Spends 50 Gold and calls Log(\"TABCOOP:GiveWood(INVOKER, 10)\") while displaying {TABCoopInvokerPid} and {PlayerSupplyChoice}.",
                "花费 50 金币并执行 Log(\"TABCOOP:GiveWood(INVOKER, 10)\")，仅向点击按钮的玩家发放 +10 木材并读取其独立 {PlayerSupplyChoice} 计数。",
                "花費 50 金幣並執行 Log(\"TABCOOP:GiveWood(INVOKER, 10)\")，僅向點擊按鈕的玩家發放 +10 木材並讀取其獨立 {PlayerSupplyChoice} 計數。"));
            sb.AppendLine(CsvRow("@WavePeriodicMsg", "Neutral periodic swarm approaching!", "中性周期感染者波次正在接近！", "中性週期感染者波次正在接近！"));
            sb.AppendLine(CsvRow("@WaveFinalMsg", "Final Swarm incoming from all borders!", "终极尸潮正在从四周逼近！", "終極屍潮正在從四周逼近！"));
            return sb.ToString();
        }

        private static string BuildDemo2StringsCsv()
        {
            var sb = new StringBuilder();
            sb.AppendLine("ID;EN;ES;PL;BR;CHS;KO;RU;DE;FR;CHT;JP;IT;");
            sb.AppendLine(CsvRow(
                "@LevelName",
                "[SDK Demo 2] Preset Multi-Base Fixed Map",
                "[SDK 示例 2] 预设多基地固定地形多人图",
                "[SDK 範例 2] 預設多基地固定地形多人圖"));
            sb.AppendLine(CsvRow(
                "@LevelDescription",
                "Author SDK v1 Example 2: ForceRandomGeneration=false fixed terrain with 3 symmetric clearings. Demonstrates TABCOOP_CC_P2/P3 CommandCenter placeholders, TABCOOP_OWNER_P1..P3 starter forces, and SPAWN_P1..P3 routed wave generators (1.0x neutral settings).",
                "TABCoop Author SDK v1 示例地图 2：固定地形预设三基地多人模式图（forceMultiFaction=true，保持 1.0x 中性设置）。完整演示 TABCOOP_CC_P2/P3 指挥中心占位自动升级与多余清理、TABCOOP_OWNER_P1..P3 显式归属绑定、以及 SPAWN_P1..P3 定向周期波刷怪机制。",
                "TABCoop Author SDK v1 範例地圖 2：固定地形預設三基地多人模式圖（forceMultiFaction=true，保持 1.0x 中性設定）。完整示範 TABCOOP_CC_P2/P3 指揮中心佔位自動升級與多餘清理、TABCOOP_OWNER_P1..P3 顯式歸屬綁定、以及 SPAWN_P1..P3 定向週期波刷怪機制。"));
            sb.AppendLine(CsvRow("@WelcomeTitle", "Preset Multi-Base Demo", "预设多基地示例地图", "預設多基地範例地圖"));
            sb.AppendLine(CsvRow(
                "@WelcomeSingle",
                "Opened in Singleplayer: TABCOOP_CC_P2/P3 and TABCOOP_OWNER_P2/P3 were automatically cleaned up so only P1 base remains.",
                "当前在单人模式下打开：Mod 已自动清理未占用的 TABCOOP_CC_P2/P3 与 P2/P3 初始单位占位，仅保留 P1 主基地进行试玩。",
                "目前在單人模式下打開：Mod 已自動清理未佔用的 TABCOOP_CC_P2/P3 與 P2/P3 初始單位佔位，僅保留 P1 主基地進行試玩。"));
            sb.AppendLine(CsvRow(
                "@WelcomeCoop",
                "Co-op Preset Multi-Base initialized for {TABCoopPlayerCount} players! P2/P3 placeholders were upgraded cleanly and SPAWN_P* generators are ready.",
                "已为 {TABCoopPlayerCount} 名玩家自动展开预设多基地！各槽位 TABCOOP_CC_P* 已升级为真实指挥中心并按 TABCOOP_OWNER_P* 绑定部队，第 8 天将演示 SPAWN_P* 定向刷怪。",
                "已為 {TABCoopPlayerCount} 名玩家自動展開預設多基地！各槽位 TABCOOP_CC_P* 已升級為真實指揮中心並按 TABCOOP_OWNER_P* 綁定部隊，第 8 天將示範 SPAWN_P* 定向刷怪。"));
            sb.AppendLine(CsvRow("@WavePerBaseMsg", "Routed wave incoming via SPAWN_P* points!", "定向周期波次正在从各基地 SPAWN_P* 通道接近！", "定向週期波次正在從各基地 SPAWN_P* 通道接近！"));
            sb.AppendLine(CsvRow("@WaveFinalMsg", "Final Swarm incoming from all borders!", "终极尸潮正在从四周逼近！", "終極屍潮正在從四周逼近！"));
            return sb.ToString();
        }
    }
}
