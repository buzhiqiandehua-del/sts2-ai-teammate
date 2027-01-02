using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.UI;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Potions;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.Entities.Potions;

using MegaCrit.Sts2.Core.Nodes.Cards.Holders;

using MegaCrit.Sts2.Core.Nodes.Combat;

using MegaCrit.Sts2.Core.Nodes.Rooms;

using MegaCrit.Sts2.Core.CardSelection;

using MegaCrit.Sts2.Core.Nodes.Screens;

using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;

using MegaCrit.Sts2.Core.Runs;

using MegaCrit.Sts2.Core.Rooms;

using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;

using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;

using MegaCrit.Sts2.Core.Entities.RestSite;

using MegaCrit.Sts2.Core.Nodes.RestSite;

using System.Text.RegularExpressions;

using MegaCrit.Sts2.Core.Nodes.Events;

using MegaCrit.Sts2.Core.Events;

using MegaCrit.Sts2.Core.Multiplayer.Game;

using MegaCrit.Sts2.Core.Map;



namespace AiTeammate

{
    public static class AiTeammateMod

    {

        public static bool SuppressControlSwitchUi

        {

            get { return ModEntry.SuppressControlSwitchUi; }

            set { ModEntry.SuppressControlSwitchUi = value; }

        }

        public static string ResolvedSettingsPath
        {
            get { return ModEntry.ResolvedSettingsPath; }
            set { ModEntry.ResolvedSettingsPath = value; }
        }

        public static string[] ResolveSettingsPathCandidates(string assemblyLocation, string appBaseDir, string currentDir)
        {
            return ModEntry.ResolveSettingsPathCandidates(assemblyLocation, appBaseDir, currentDir);
        }

        public static string GetDefaultSettingsJson()
        {
            return ModEntry.GetDefaultSettingsJson();
        }

        public static bool ParseBoolSetting(string content, string key, bool defaultValue)
        {
            return ModEntry.ParseBoolSetting(content, key, defaultValue);
        }

    }



    public enum CoordinatorDecision

    {

        Immediate,

        ImmediateSetup,

        Wait

    }


    [ModInitializer("Init")]

    public static class ModEntry

    {

        private static bool _suppressControlSwitchUi = false;

        public static bool SuppressControlSwitchUi

        {

            get {

                if (FlowCoordinator.IsSubPageManualInteracting) return false;

                return _suppressControlSwitchUi || TurnCoordinator.IsDeploying;

            }

            set { _suppressControlSwitchUi = value; }

        }



        public static bool HookedWakuu = false;

        public static bool HookedCombatSolver = false;

        public static bool HookedFullAutoGuard = false;

        public static bool HookedRootControl = false;

        public static bool HookedChoiceSuppression = false;

        public static bool HookedChoiceCandidatePool = false;

        public static bool HookedDeploymentInputLock = false;

        public static bool HookedTurnCoordinator = false;

        public static bool HookedAutonomousGatekeeper = false;



        public static bool InitIntegrityChecked = false;



        public static List<string> HookedGroups = new List<string>();

        public static List<string> FailedGroups = new List<string>();



        private static Harmony _harmonyInstance = null;

        private static readonly object _solverPatchLock = new object();

        public static bool CombatSolverActuallyPatched = false;



        private static void TryPreloadSpireStrategist()
        {
            // #5.220: SpireStrategist is retired; no-op with zero disk scan or error logging.
            FlowCoordinator.SpireStrategistAvailable = false;
            FlowCoordinator.SpireStrategistAssembly = null;
            return;
        }

        private static void TryPreloadCombatSolver()
        {
            // #5.220: CombatSolver is retired; no-op with zero disk scan or reflection.
            return;
        }

        public static void EnsureCombatSolverPatched()
        {
            CombatSolverActuallyPatched = true;
            return;
        }



        public static bool ParseBoolSetting(string content, string key, bool defaultValue)

        {

            if (string.IsNullOrEmpty(content)) return defaultValue;

            try

            {

                var match = System.Text.RegularExpressions.Regex.Match(content, "\"" + key + "\"\\s*:\\s*(true|false)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                if (match.Success)

                {

                    return bool.Parse(match.Groups[1].Value.ToLowerInvariant());

                }

            }

            catch { }

            return defaultValue;

        }

        private static int ParseIntSetting(string content, string key, int defaultValue)
        {
            if (string.IsNullOrEmpty(content)) return defaultValue;
            try
            {
                var match = System.Text.RegularExpressions.Regex.Match(content, "\"" + key + "\"\\s*:\\s*([0-9]+)");
                if (match.Success)
                {
                    int val;
                    if (int.TryParse(match.Groups[1].Value, out val)) return val;
                }
            }
            catch { }
            return defaultValue;
        }



        public static string ResolvedSettingsPath = null;

        private static void AddSettingsCandidate(List<string> list, HashSet<string> seen, string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            if (seen.Add(path))
            {
                list.Add(path);
            }
        }

        public static string[] ResolveSettingsPathCandidates(string assemblyLocation, string appBaseDir, string currentDir)
        {
            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Priority 1: Assembly.Location directory (natively supports Steam Workshop steamapps\workshop\content\2868840\<id>\)
            if (!string.IsNullOrEmpty(assemblyLocation))
            {
                try
                {
                    string asmDir = System.IO.Path.GetDirectoryName(assemblyLocation);
                    if (!string.IsNullOrEmpty(asmDir))
                    {
                        AddSettingsCandidate(list, seen, System.IO.Path.Combine(asmDir, "aiteammate_settings.json"));
                    }
                }
                catch { }
            }
            else if (!string.IsNullOrEmpty(appBaseDir))
            {
                // Priority 2: When Assembly.Location is empty, probe common Workshop & mods\AiTeammate paths relative to appBaseDir
                try
                {
                    string wsPath = System.IO.Path.Combine(appBaseDir, "..", "..", "workshop", "content", "2868840", "3850470915", "aiteammate_settings.json");
                    AddSettingsCandidate(list, seen, System.IO.Path.GetFullPath(wsPath));
                }
                catch { }
                try
                {
                    AddSettingsCandidate(list, seen, System.IO.Path.Combine(appBaseDir, "mods", "AiTeammate", "aiteammate_settings.json"));
                }
                catch { }
            }

            // Priority 3: Standard appBaseDir, currentDir, and relative mods\AiTeammate\ paths
            if (!string.IsNullOrEmpty(appBaseDir))
            {
                AddSettingsCandidate(list, seen, System.IO.Path.Combine(appBaseDir, "mods", "AiTeammate", "aiteammate_settings.json"));
            }
            if (!string.IsNullOrEmpty(currentDir))
            {
                AddSettingsCandidate(list, seen, System.IO.Path.Combine(currentDir, "mods", "AiTeammate", "aiteammate_settings.json"));
            }
            AddSettingsCandidate(list, seen, System.IO.Path.Combine("mods", "AiTeammate", "aiteammate_settings.json"));

            return list.ToArray();
        }

        public static string ParseStringSetting(string content, string key, string defaultValue)
        {
            if (string.IsNullOrEmpty(content) || string.IsNullOrEmpty(key)) return defaultValue;
            try
            {
                var m = System.Text.RegularExpressions.Regex.Match(
                    content,
                    "\"" + System.Text.RegularExpressions.Regex.Escape(key) + "\"\\s*:\\s*\"([^\"]*)\"",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    return m.Groups[1].Value;
                }
            }
            catch { }
            return defaultValue;
        }

        public static string GetDefaultSettingsJson()
        {
            bool isMobileNonHeadless = BattleTraceRecorder.IsMobilePlatform() && !HeadlessClimbRuntime.IsHeadlessActive;
            string simWorkerVal = isMobileNonHeadless ? "false" : "true";
            string hiPerfVal = isMobileNonHeadless ? "false" : "true";
            string seqTurnVal = isMobileNonHeadless ? "true" : "false";
            string migratedVal = isMobileNonHeadless ? "true" : "false";
            return "{\n  \"brain\": \"spirenet\",\n  \"coordinationEnabled\": false,\n  \"waitEnabled\": false,\n  \"holdEnabled\": false,\n  \"midturnEnabled\": false,\n  \"autoRouteFollowEnabled\": true,\n  \"autoCardRewardEnabled\": true,\n  \"autoEventEnabled\": true,\n  \"autoRestSiteEnabled\": true,\n  \"autoNeowEnabled\": true,\n  \"autoShopEnabled\": true,\n  \"shopCardRemovalEnabled\": true,\n  \"floatingEndTurnEnabled\": false,\n  \"fixedP1CombatControl\": true,\n  \"showCombatSolverUi\": false,\n  \"showLocalMultiControlUi\": false,\n  \"simWorkerEnabled\": " + simWorkerVal + ",\n  \"simWorkerPort\": 18765,\n  \"useNativeCombatEngine\": true,\n  \"observerOnlyMode\": false,\n  \"autoObserverInRemoteMultiplayer\": true,\n  \"highPerformanceCombatAi\": " + hiPerfVal + ",\n  \"waitForHumanFirst\": " + seqTurnVal + ",\n  \"sequentialBotTurn\": " + seqTurnVal + ",\n  \"autoAdvanceUnknownModModal\": false,\n  \"unknownModEventSafeFallback\": true,\n  \"deferTreasureRelicToHumans\": true,\n  \"enableModAdaptiveLearning\": true,\n  \"decisionXrayLog\": false,\n  \"mobilePerfMigrated\": " + migratedVal + ",\n  \"mobileSequentialTurnMigrated\": " + migratedVal + ",\n  \"botCustomNames\": [\"\", \"\", \"\"]\n}";
        }

        public static void LoadSettings()

        {

            try

            {

                string asmLocation = null;
                try { asmLocation = typeof(ModEntry).Assembly.Location; } catch { }
                var baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string curDir = null;
                try { curDir = System.IO.Directory.GetCurrentDirectory(); } catch { }

                var candidates = ResolveSettingsPathCandidates(asmLocation, baseDir, curDir);



                string settingsPath = null;

                foreach (var p in candidates)

                {

                    if (System.IO.File.Exists(p))

                    {

                        settingsPath = p;

                        break;

                    }

                }



                if (settingsPath == null && candidates.Length > 0)

                {

                    settingsPath = candidates[0];

                    try

                    {

                        var dir = System.IO.Path.GetDirectoryName(settingsPath);

                        if (!string.IsNullOrEmpty(dir) && !System.IO.Directory.Exists(dir))

                        {

                            System.IO.Directory.CreateDirectory(dir);

                        }

                        string defaultJson = GetDefaultSettingsJson();

                        System.IO.File.WriteAllText(settingsPath, defaultJson);

                        BattleTraceRecorder.SafePrint("[AiTeammate] Created default settings file: " + settingsPath);

                    }

                    catch (Exception exCreate)

                    {

                        BattleTraceRecorder.SafePrint("[AiTeammate] Failed to write default settings file: " + exCreate.Message);

                    }

                }

                ResolvedSettingsPath = settingsPath;



                bool coord = false;

                bool wait = false;

                bool hold = false;

                bool midturn = false;



                bool autoRoute = true;

                bool autoCard = true;

                bool autoEvent = true;

                bool autoRest = true;

                bool autoNeow = true;

                bool autoShop = true;
                bool shopRemoval = true;
                 bool floatingEndTurn = false;
                 bool fixedP1CombatControl = true;
                 bool observerOnlyMode = false;
                 bool autoObserverInRemoteMultiplayer = true;



                 bool isMobileNonHeadless = BattleTraceRecorder.IsMobilePlatform() && !HeadlessClimbRuntime.IsHeadlessActive;
                 bool defaultHighPerf = !isMobileNonHeadless;
                 bool defaultSimWorker = !isMobileNonHeadless;
                 bool defaultSequentialBotTurn = isMobileNonHeadless;
                 bool needMobileMigrationPersist = false;
                 FlowCoordinator.HighPerformanceCombatAi = defaultHighPerf;
                 FlowCoordinator.HighPerformanceCombatAiExplicitlySet = false;
                 FlowCoordinator.MobilePerfMigrated = isMobileNonHeadless;
                 FlowCoordinator.SequentialBotTurn = defaultSequentialBotTurn;
                 FlowCoordinator.MobileSequentialTurnMigrated = isMobileNonHeadless;
                 FlowCoordinator.UnknownModEventSafeFallback = true;
                FlowCoordinator.DeferTreasureRelicToHumans = true;
                 SimWorkerServer.Enabled = defaultSimWorker;
                 SimWorkerServer.ExplicitlyEnabledByConfigOrEnv = false;

                if (settingsPath != null && System.IO.File.Exists(settingsPath))

                {

                    string content = System.IO.File.ReadAllText(settingsPath);

                    coord = ParseBoolSetting(content, "coordinationEnabled", false);

                    wait = ParseBoolSetting(content, "waitEnabled", false);

                    hold = ParseBoolSetting(content, "holdEnabled", false);

                    midturn = ParseBoolSetting(content, "midturnEnabled", false);

                    autoRoute = ParseBoolSetting(content, "autoRouteFollowEnabled", true);

                    autoCard = ParseBoolSetting(content, "autoCardRewardEnabled", true);

                    autoEvent = ParseBoolSetting(content, "autoEventEnabled", true);

                    autoRest = ParseBoolSetting(content, "autoRestSiteEnabled", true);

                    autoNeow = ParseBoolSetting(content, "autoNeowEnabled", true);

                    autoShop = ParseBoolSetting(content, "autoShopEnabled", true);
                    shopRemoval = ParseBoolSetting(content, "shopCardRemovalEnabled", true);
                     floatingEndTurn = ParseBoolSetting(content, "floatingEndTurnEnabled", false);
                     fixedP1CombatControl = ParseBoolSetting(content, "fixedP1CombatControl", true);
                     observerOnlyMode = ParseBoolSetting(content, "observerOnlyMode", false);
                     autoObserverInRemoteMultiplayer = ParseBoolSetting(content, "autoObserverInRemoteMultiplayer", true);
                     FlowCoordinator.ShowCombatSolverUi = ParseBoolSetting(content, "showCombatSolverUi", false);
                     FlowCoordinator.ShowLocalMultiControlUi = ParseBoolSetting(content, "showLocalMultiControlUi", false);
                     FlowCoordinator.ShowSearchTreeUi = AiTeammateUiToggleOverlay.IsSearchTreeDebugEnabled() && ParseBoolSetting(content, "showSearchTreeUi", false);
                     bool mobilePerfMigrated = ParseBoolSetting(content, "mobilePerfMigrated", false);
                     FlowCoordinator.MobilePerfMigrated = mobilePerfMigrated;
                     bool hasExplicitHighPerf = content != null && content.IndexOf("\"highPerformanceCombatAi\"", StringComparison.OrdinalIgnoreCase) >= 0;
                     FlowCoordinator.HighPerformanceCombatAiExplicitlySet = hasExplicitHighPerf;
                     FlowCoordinator.HighPerformanceCombatAi = ParseBoolSetting(content, "highPerformanceCombatAi", defaultHighPerf);
                     FlowCoordinator.DecisionXrayLog = ParseBoolSetting(content, "decisionXrayLog", false);
                     bool hasExplicitSequentialBotTurn = content != null && content.IndexOf("\"sequentialBotTurn\"", StringComparison.OrdinalIgnoreCase) >= 0;
                     bool hasExplicitWaitForHumanFirst = content != null && content.IndexOf("\"waitForHumanFirst\"", StringComparison.OrdinalIgnoreCase) >= 0;
                     bool mobileSeqMigrated = ParseBoolSetting(content, "mobileSequentialTurnMigrated", false);
                     FlowCoordinator.MobileSequentialTurnMigrated = mobileSeqMigrated;
                     if (hasExplicitSequentialBotTurn)
                     {
                         FlowCoordinator.SequentialBotTurn = ParseBoolSetting(content, "sequentialBotTurn", defaultSequentialBotTurn);
                     }
                     else if (hasExplicitWaitForHumanFirst)
                     {
                         FlowCoordinator.SequentialBotTurn = ParseBoolSetting(content, "waitForHumanFirst", defaultSequentialBotTurn);
                     }
                     else
                     {
                         FlowCoordinator.SequentialBotTurn = defaultSequentialBotTurn;
                     }
                     FlowCoordinator.AutoAdvanceUnknownModModal = ParseBoolSetting(content, "autoAdvanceUnknownModModal", false);
                     FlowCoordinator.UnknownModEventSafeFallback = ParseBoolSetting(content, "unknownModEventSafeFallback", true);
                     FlowCoordinator.DeferTreasureRelicToHumans = ParseBoolSetting(content, "deferTreasureRelicToHumans", true);
                     BotCustomNameStore.SetAllCustomNames(BotCustomNameStore.ParseCustomNamesFromSettingsJson(content));
                     ModAdaptiveLedger.Enabled = ParseBoolSetting(content, "enableModAdaptiveLearning", true);
                     string brainSetting = ParseStringSetting(content, "brain", "spirenet");
                     SpireNetBrainAdapter.ConfigureFromSettings(brainSetting);
                     int parsedReviewMode = ParseIntSetting(content, "combatReviewMode", -1);
                     if (parsedReviewMode >= 0 && parsedReviewMode <= 2)
                     {
                         FlowCoordinator.CurrentReviewMode = (FlowCoordinator.CombatReviewMode)parsedReviewMode;
                     }
                     else
                     {
                         FlowCoordinator.CombatReviewPauseEnabled = ParseBoolSetting(content, "combatReviewPauseEnabled", false);
                     }
                     bool hasExplicitSimWorker = content != null && content.IndexOf("\"simWorkerEnabled\"", StringComparison.OrdinalIgnoreCase) >= 0;
                     SimWorkerServer.Enabled = ParseBoolSetting(content, "simWorkerEnabled", defaultSimWorker);
                     SimWorkerServer.ExplicitlyEnabledByConfigOrEnv = hasExplicitSimWorker && SimWorkerServer.Enabled;
                     TurnCoordinator.UseNativeCombatEngine = ParseBoolSetting(content, "useNativeCombatEngine", true);
                     int parsedWorkerPort = ParseIntSetting(content, "simWorkerPort", 18765);
                     if (parsedWorkerPort >= 1024 && parsedWorkerPort <= 65535) SimWorkerServer.Port = parsedWorkerPort;

                     if (isMobileNonHeadless && !mobilePerfMigrated)
                     {
                         FlowCoordinator.HighPerformanceCombatAi = false;
                         FlowCoordinator.HighPerformanceCombatAiExplicitlySet = false;
                         SimWorkerServer.Enabled = false;
                         SimWorkerServer.ExplicitlyEnabledByConfigOrEnv = false;
                         FlowCoordinator.MobilePerfMigrated = true;
                         needMobileMigrationPersist = true;
                     }
                     if (isMobileNonHeadless && !mobileSeqMigrated)
                     {
                         if (!hasExplicitSequentialBotTurn)
                         {
                             FlowCoordinator.SequentialBotTurn = true;
                         }
                         FlowCoordinator.MobileSequentialTurnMigrated = true;
                         needMobileMigrationPersist = true;
                     }
                     if (HeadlessClimbRuntime.IsHeadlessActive)
                     {
                         FlowCoordinator.SequentialBotTurn = false;
                     }

                }

                // #5.191 Task 1 - headless fail-safe. A daytime remote session can persist all seven
                // P2 auto-flags as false; in AITEAMMATE_FAST_CLIMB batches that froze every run at
                // the act-1 map. Force them TRUE IN MEMORY only, never back to disk. Rendered play,
                // real remote rooms and ObserverMode keep the exact disk values.
                bool forceHeadlessAutoFlags = false;
                try
                {
                    ObserverMode.ObserverOnlyModeRaw = observerOnlyMode;
                    ObserverMode.AutoObserverInRemoteMultiplayer = autoObserverInRemoteMultiplayer;
                    ObserverModeConfig autoCfg = new ObserverModeConfig();
                    autoCfg.ObserverOnlyMode = observerOnlyMode;
                    autoCfg.AutoObserverInRemoteMultiplayer = autoObserverInRemoteMultiplayer;
                    ObserverRuntimeInfo autoRt = ObserverMode.DetectRuntime();
                    forceHeadlessAutoFlags = HeadlessAutoFlags5_191.ShouldForceInMemory(
                        HeadlessClimbRuntime.IsHeadlessActive,
                        HeadlessAutoFlags5_191.IsFastClimbEnabled(
                            System.Environment.GetEnvironmentVariable(HeadlessAutoFlags5_191.EnvFastClimb)),
                        autoCfg, autoRt);
                }
                catch { }
                if (forceHeadlessAutoFlags)
                {
                    bool[] forcedFlags = HeadlessAutoFlags5_191.ResolveFlags(
                        new bool[] { autoRoute, autoCard, autoEvent, autoRest, autoNeow, autoShop, shopRemoval }, true);
                    autoRoute = forcedFlags[0];
                    autoCard = forcedFlags[1];
                    autoEvent = forcedFlags[2];
                    autoRest = forcedFlags[3];
                    autoNeow = forcedFlags[4];
                    autoShop = forcedFlags[5];
                    shopRemoval = forcedFlags[6];
                    HeadlessAutoFlags5_191.ForcedThisProcess = true;
                }


                TurnCoordinator.RawCoordinationEnabled = coord;

                TurnCoordinator.RawWaitEnabled = wait;

                TurnCoordinator.RawHoldEnabled = hold;

                TurnCoordinator.RawMidturnEnabled = midturn;



                FlowCoordinator.AutoRouteFollowEnabled = autoRoute;

                FlowCoordinator.AutoCardRewardEnabled = autoCard;

                FlowCoordinator.AutoEventEnabled = autoEvent;

                FlowCoordinator.AutoRestSiteEnabled = autoRest;

                FlowCoordinator.AutoNeowEnabled = autoNeow;

                FlowCoordinator.AutoShopEnabled = autoShop;
                if (!FlowCoordinator.AutoShopEnabled)
                {
                    BattleTraceRecorder.SafePrintErr("[AiTeammate] WARNING: autoShopEnabled is FALSE! P2 autonomous shopping is disabled!");
                }
                FlowCoordinator.ShopCardRemovalEnabled = shopRemoval;
                FlowCoordinator.FloatingEndTurnEnabled = floatingEndTurn;
                TurnCoordinator.FixedP1CombatControl = fixedP1CombatControl;

                ObserverMode.ObserverOnlyModeRaw = observerOnlyMode;
                ObserverMode.AutoObserverInRemoteMultiplayer = autoObserverInRemoteMultiplayer;
                if (needMobileMigrationPersist)
                {
                    FlowCoordinator.SaveSettings("mobile-perf-migration");
                    BattleTraceRecorder.SafePrint("[AiTeammate][Mobile] migrated legacy settings -> highPerformanceCombatAi=false simWorkerEnabled=false mobilePerfMigrated=true");
                }
                // #5.177 Task 1.4: print the startup observer decision once, in the exact directive
                // format, so "why is my duo stuck on Neow" is answerable from the log alone.
                try
                {
                    ObserverRuntimeInfo bootRt = ObserverMode.DetectRuntime();
                    bool bootObs = ObserverMode.IsObserverOnlyActive();
                    ObserverMode.LogDiagnostics(bootObs, bootRt);
                }
                catch { }

                BattleTraceRecorder.SafePrint(string.Format("[AiTeammate] config: coordination={0} wait={1} hold={2} midturn={3} autoRoute={4} autoCard={5} autoEvent={6} autoRest={7} autoNeow={8} autoShop={9} shopRemoval={10} floatingEndTurn={11} fixedP1CombatControl={12} showSolverUi={13} showLmcUi={14} deferTreasureRelicToHumans={15}",
                    TurnCoordinator.CoordinationEnabled,
                    TurnCoordinator.WaitEnabled,
                    TurnCoordinator.HoldEnabled,
                    TurnCoordinator.MidturnEnabled,
                    FlowCoordinator.AutoRouteFollowEnabled,
                    FlowCoordinator.AutoCardRewardEnabled,
                    FlowCoordinator.AutoEventEnabled,
                    FlowCoordinator.AutoRestSiteEnabled,
                    FlowCoordinator.AutoNeowEnabled,
                    FlowCoordinator.AutoShopEnabled,
                    FlowCoordinator.ShopCardRemovalEnabled,
                    FlowCoordinator.FloatingEndTurnEnabled,
                    TurnCoordinator.FixedP1CombatControl,
                    FlowCoordinator.ShowCombatSolverUi,
                    FlowCoordinator.ShowLocalMultiControlUi,
                    FlowCoordinator.DeferTreasureRelicToHumans));
                BattleTraceRecorder.SafePrint("[AiTeammate][Coord] fixed-p1-combat-control enabled=" + TurnCoordinator.FixedP1CombatControl.ToString().ToLowerInvariant());
                if (forceHeadlessAutoFlags) BattleTraceRecorder.SafePrint(HeadlessAutoFlags5_191.ForcedLogLine);
                // #5.193 Task 1: one-time safe NNUE weight load at startup. Missing/corrupt files
                // only disable the bounded residual; they never affect settings or the handcrafted scorer.
                try { CombatNnueEvaluator5_193.Reload(); }
                catch (Exception nnueEx) { BattleTraceRecorder.SafePrintErr("[AiTeammate][NNUE] startup load fail-open: " + nnueEx.Message); }
                try { DeckDeepSetsEvaluator5_195.Reload(); }
                catch (Exception dsEx) { BattleTraceRecorder.SafePrintErr("[AiTeammate][DeepSets] startup load fail-open: " + dsEx.Message); }
                try { CrossAttnDraftEvaluator5_208.Reload(); }
                catch (Exception caEx) { BattleTraceRecorder.SafePrintErr("[AiTeammate][CrossAttn] startup load fail-open: " + caEx.Message); }
                try { CombatCrossAttnReranker5_226.Reload(); }
                catch (Exception ccaEx) { BattleTraceRecorder.SafePrintErr("[AiTeammate][CombatCrossAttn] startup load fail-open: " + ccaEx.Message); }

            }

            catch (Exception ex)

            {

                BattleTraceRecorder.SafePrintErr("[AiTeammate] LoadSettings fail-open exception: " + ex);

                TurnCoordinator.RawCoordinationEnabled = false;

                TurnCoordinator.RawWaitEnabled = false;

                TurnCoordinator.RawHoldEnabled = false;

                TurnCoordinator.RawMidturnEnabled = false;

                FlowCoordinator.AutoRouteFollowEnabled = true;

                FlowCoordinator.AutoCardRewardEnabled = true;

                FlowCoordinator.AutoEventEnabled = true;

                FlowCoordinator.AutoRestSiteEnabled = true;

                FlowCoordinator.AutoNeowEnabled = true;

                FlowCoordinator.AutoShopEnabled = true;
                FlowCoordinator.ShopCardRemovalEnabled = true;
                 TurnCoordinator.FixedP1CombatControl = true;
                 GD.Print("[AiTeammate][Coord] fixed-p1-combat-control enabled=true");

                GD.Print(string.Format("[AiTeammate] config: coordination={0} wait={1} hold={2} midturn={3} autoRoute={4} autoCard={5} autoEvent={6} autoRest={7} autoNeow={8} autoShop={9} shopRemoval={10}",
                    TurnCoordinator.CoordinationEnabled,
                    TurnCoordinator.WaitEnabled,
                    TurnCoordinator.HoldEnabled,
                    TurnCoordinator.MidturnEnabled,
                    FlowCoordinator.AutoRouteFollowEnabled,
                    FlowCoordinator.AutoCardRewardEnabled,
                    FlowCoordinator.AutoEventEnabled,
                    FlowCoordinator.AutoRestSiteEnabled,
                    FlowCoordinator.AutoNeowEnabled,
                    FlowCoordinator.AutoShopEnabled,
                    FlowCoordinator.ShopCardRemovalEnabled));

            }

        }



        public delegate void PatchAction();



        private static void RunPatchGroup(string groupName, PatchAction action)

        {

            try

            {

                action();

            }

            catch (Exception ex)

            {

                string firstLine = ex.Message;

                if (!string.IsNullOrEmpty(firstLine))

                {

                    int idx = firstLine.IndexOf('\n');

                    if (idx >= 0) firstLine = firstLine.Substring(0, idx).Trim();

                }

                else

                {

                    firstLine = ex.GetType().Name;

                }

                GD.PrintErr("[AiTeammate] INIT-FAIL: " + groupName + ": " + firstLine);

                if (!FailedGroups.Contains(groupName))

                {

                    FailedGroups.Add(groupName);

                }

            }

        }



                private static void PatchShopFlow(Harmony harmony)
        {
            try
            {
                var mMerchantRoomReady = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NMerchantRoom), "_Ready");
                if (mMerchantRoomReady != null)
                {
                    harmony.Patch(mMerchantRoomReady, null, new HarmonyMethod(typeof(FlowPatches.ShopFlowPatches), "MerchantRoomReadyPostfix"));
                    GD.Print("[AiTeammate] Hooked NMerchantRoom._Ready (P2 Shop Room Enter Hook).");
                }

                // M2.12 Task 1: MerchantRoom.BeforeExit -> MerchantSynchronizer.WaitForAllPlayersLeaving()
                // would await every lobby PlayerId forever unless the managed AI bots are marked as leaving.
                var mMerchantBeforeExit = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Rooms.MerchantRoom), "BeforeExit");
                if (mMerchantBeforeExit != null)
                {
                    harmony.Patch(mMerchantBeforeExit, new HarmonyMethod(typeof(FlowPatches.ShopFlowPatches), "MerchantRoomBeforeExitPrefix"), null);
                    GD.Print("[AiTeammate] Patched MerchantRoom.BeforeExit (shop-exit sync barrier).");
                }

                var mDoLocal = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Multiplayer.Game.OneOffSynchronizer), "DoLocalMerchantCardRemoval");
                if (mDoLocal != null)
                {
                    harmony.Patch(mDoLocal, new HarmonyMethod(typeof(FlowPatches.ShopFlowPatches), "DoLocalMerchantCardRemovalPrefix"), null);
                    GD.Print("[AiTeammate] Hooked OneOffSynchronizer.DoLocalMerchantCardRemoval (P2 Safe Removal Prefix).");
                }

                var mRemovalUsed = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.Screens.Shops.NMerchantInventory), "OnCardRemovalUsed");
                if (mRemovalUsed != null)
                {
                    harmony.Patch(mRemovalUsed, new HarmonyMethod(typeof(FlowPatches.ShopFlowPatches), "OnCardRemovalUsedPrefix"), null);
                    GD.Print("[AiTeammate] Hooked NMerchantInventory.OnCardRemovalUsed (P1 UI Guard Prefix).");
                }

                if (!HookedGroups.Contains("shop-flow")) HookedGroups.Add("shop-flow");
            }
            catch (Exception ex)
            {
                GD.PrintErr("[AiTeammate] PatchShopFlow exception: " + ex);
            }
        }

private static void PatchFlowCoordinator(Harmony harmony)

        {

            try

            {

                RewardBackendFlow.Install(harmony);

                Type mapSyncType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Multiplayer.Game.MapSelectionSynchronizer");

                if (mapSyncType != null)

                {

                    try

                    {

                        MethodInfo mapVoteMethod = AccessTools.Method(mapSyncType, "PlayerVotedForMapCoord");

                        if (mapVoteMethod != null)

                        {

                            harmony.Patch(mapVoteMethod, new HarmonyMethod(typeof(FlowPatches.MapSelectionVotePatch), "Prefix"), new HarmonyMethod(typeof(FlowPatches.MapSelectionVotePatch), "Postfix"));

                            GD.Print("[AiTeammate] Patched MapSelectionSynchronizer.PlayerVotedForMapCoord (Route Follow).");

                        }

                    }

                    catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: MapSelectionSynchronizer.PlayerVotedForMapCoord: " + ex.Message); }

                }

                try
                {
                    Type rewardButtonType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Nodes.Rewards.NRewardButton");
                    MethodInfo getReward = rewardButtonType != null ? AccessTools.Method(rewardButtonType, "GetReward") : null;
                    if (getReward != null)
                    {
                        harmony.Patch(getReward, null, new HarmonyMethod(typeof(FlowPatches.RewardRuntimeGatePatches), "RewardButtonGetRewardPostfix"));
                        GD.Print("[AiTeammate] Patched NRewardButton.GetReward (backend completion observer).");
                    }
                }
                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: NRewardButton.GetReward: " + ex); }

                try
                {
                    Type rewardButtonType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Nodes.Rewards.NRewardButton");
                    MethodInfo reload = rewardButtonType != null ? AccessTools.Method(rewardButtonType, "Reload") : null;
                    if (reload != null)
                    {
                        harmony.Patch(reload, null, new HarmonyMethod(typeof(FlowPatches.RewardRuntimeGatePatches), "RewardButtonReloadPostfix"));
                        GD.Print("[AiTeammate] Patched NRewardButton.Reload (P2 potion reward attribution UI).");
                    }
                }
                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: NRewardButton.Reload: " + ex); }

                try
                {
                    MethodInfo completedSignal = AccessTools.Method(typeof(NRewardsScreen), "EmitSignalCompleted");
                    if (completedSignal != null)
                    {
                        harmony.Patch(completedSignal, null, new HarmonyMethod(typeof(FlowPatches.RewardRuntimeGatePatches), "RewardsCompletedSignalPostfix"));
                        GD.Print("[AiTeammate] Patched NRewardsScreen.EmitSignalCompleted (reward gate observer).");
                    }
                }
                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: NRewardsScreen.EmitSignalCompleted: " + ex); }

                try
                {
                    MethodInfo exitRoom = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Runs.RunManager), "ExitCurrentRoom");
                    if (exitRoom != null)
                    {
                        harmony.Patch(exitRoom, new HarmonyMethod(typeof(FlowPatches.RewardRuntimeGatePatches), "ExitCurrentRoomPrefix"));
                        GD.Print("[AiTeammate] Patched RunManager.ExitCurrentRoom (reward exit gate).");
                    }
                }
                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: RunManager.ExitCurrentRoom: " + ex); }

                try
                {
                    Type moveType = AccessTools.TypeByName("MegaCrit.Sts2.Core.GameActions.MoveToMapCoordAction");
                    MethodInfo executeMove = moveType != null ? AccessTools.Method(moveType, "ExecuteAction") : null;
                    if (executeMove != null)
                    {
                        harmony.Patch(executeMove, new HarmonyMethod(typeof(FlowPatches.RewardRuntimeGatePatches), "MoveToMapCoordActionPrefix"));
                        GD.Print("[AiTeammate] Patched MoveToMapCoordAction.ExecuteAction (reward route gate).");
                    }
                }
                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: MoveToMapCoordAction.ExecuteAction: " + ex); }



                try

                {

                    MethodInfo rewardsReadyMethod = AccessTools.Method(typeof(NRewardsScreen), "_Ready");

                    if (rewardsReadyMethod != null)

                    {

                        harmony.Patch(rewardsReadyMethod, null, new HarmonyMethod(typeof(FlowPatches.RewardsScreenReadyPatch), "Postfix"));

                        GD.Print("[AiTeammate] Patched NRewardsScreen._Ready (Auto-Claim P2 Combat Rewards).");

                    }

                }

                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: NRewardsScreen._Ready: " + ex.Message); }



                try
                {
                    MethodInfo updateState = AccessTools.Method(typeof(NRewardsScreen), "UpdateScreenState");
                    if (updateState != null)
                        harmony.Patch(updateState, null, new HarmonyMethod(typeof(FlowPatches.RewardRuntimeGatePatches), "RewardsScreenUpdatePostfix"));
                }
                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: NRewardsScreen.UpdateScreenState: " + ex); }

                try
                {
                    MethodInfo skipFrom = AccessTools.Method(typeof(NRewardsScreen), "RewardSkippedFrom");
                    if (skipFrom != null)
                        harmony.Patch(skipFrom, null, new HarmonyMethod(typeof(FlowPatches.RewardRuntimeGatePatches), "RewardSkippedFromPostfix"));
                }
                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: NRewardsScreen.RewardSkippedFrom: " + ex); }

                try
                {
                    MethodInfo afterClosed = AccessTools.Method(typeof(NRewardsScreen), "AfterOverlayClosed");
                    if (afterClosed != null)
                        harmony.Patch(afterClosed, null, new HarmonyMethod(typeof(FlowPatches.RewardRuntimeGatePatches), "AfterOverlayClosedPostfix"));
                }
                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: NRewardsScreen.AfterOverlayClosed: " + ex); }

                try
                {
                    Type syncType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Multiplayer.Game.RewardsSetSynchronizer");
                    MethodInfo completeSet = syncType != null ? AccessTools.Method(syncType, "CompleteRewardsSet") : null;
                    if (completeSet != null)
                        harmony.Patch(completeSet, null, new HarmonyMethod(typeof(FlowPatches.RewardRuntimeGatePatches), "RewardsSetCompletePostfix"));
                    MethodInfo beginSet = syncType != null ? AccessTools.Method(syncType, "BeginRewardsSet") : null;
                    if (beginSet != null)
                    {
                        harmony.Patch(beginSet, new HarmonyMethod(typeof(FlowPatches.RewardRuntimeGatePatches), "RewardsSetBeginPrefix"));
                        GD.Print("[AiTeammate] Patched RewardsSetSynchronizer.BeginRewardsSet (P1 LocalContext guard).");
                    }
                }
                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: RewardsSetSynchronizer: " + ex); }

                ObserverMacroRecorder5_207.InstallPatches(harmony);

                try
                {
                    MethodInfo showScreen = AccessTools.Method(typeof(NRewardsScreen), "ShowScreen");
                    if (showScreen != null)
                    {
                        harmony.Patch(showScreen, new HarmonyMethod(typeof(FlowPatches.RewardRuntimeGatePatches), "RewardsScreenShowScreenPrefix"));
                        GD.Print("[AiTeammate] Patched NRewardsScreen.ShowScreen (P1 LocalContext guard).");
                    }
                }
                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: NRewardsScreen.ShowScreen: " + ex); }

                try
                {
                    MethodInfo[] cmMethods = typeof(CombatManager).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                    int patchedEndCombat = 0;
                    for (int i = 0; i < cmMethods.Length; i++)
                    {
                        if (cmMethods[i].Name == "EndCombatInternal")
                        {
                            harmony.Patch(cmMethods[i], new HarmonyMethod(typeof(FlowPatches.RewardRuntimeGatePatches), "CombatManagerEndCombatPrefix"));
                            patchedEndCombat++;
                        }
                    }
                    if (patchedEndCombat > 0)
                        GD.Print("[AiTeammate] Patched CombatManager.EndCombatInternal (P1 LocalContext guard x" + patchedEndCombat + ").");
                }
                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: CombatManager.EndCombatInternal: " + ex); }

                try

                {

                    MethodInfo pushRoomMethod = AccessTools.Method(typeof(RunState), "PushRoom", new Type[] { typeof(AbstractRoom) });

                    if (pushRoomMethod != null)

                    {

                        harmony.Patch(pushRoomMethod, null, new HarmonyMethod(typeof(FlowPatches.RoomChangePatch), "Postfix"));

                        GD.Print("[AiTeammate] Patched RunState.PushRoom (Room State Reset).");

                    }

                }

                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: RunState.PushRoom: " + ex.Message); }



                // Directive #5.14 T1 & T2: Room Enter Lifecycle & NEventRoom._Ready Guard

                try

                {

                    MethodInfo mReady = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NEventRoom), "_Ready");

                    if (mReady != null)

                    {

                        harmony.Patch(mReady,

                            new HarmonyMethod(typeof(FlowPatches.NEventRoomReadyGuardPatch), "Prefix"),

                            new HarmonyMethod(typeof(FlowPatches.NEventRoomReadyGuardPatch), "Postfix"),

                            null,

                            new HarmonyMethod(typeof(FlowPatches.NEventRoomReadyGuardPatch), "Finalizer"));

                        GD.Print("[AiTeammate] Patched NEventRoom._Ready (Event Room Ready Guard & Settle).");

                    }

                }

                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: NEventRoom._Ready: " + ex.Message); }



                try

                {

                    MethodInfo mArEnter = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Rooms.AbstractRoom), "Enter", new Type[] { typeof(MegaCrit.Sts2.Core.Runs.IRunState), typeof(bool) });

                    if (mArEnter != null)

                    {

                        harmony.Patch(mArEnter,

                            new HarmonyMethod(typeof(FlowPatches.RoomEnterLifecyclePatches), "AbstractRoomEnterPrefix"),

                            new HarmonyMethod(typeof(FlowPatches.RoomEnterLifecyclePatches), "AbstractRoomEnterPostfix"));

                        GD.Print("[AiTeammate] Patched AbstractRoom.Enter (Room Enter Lifecycle Tracking).");

                    }

                }

                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: AbstractRoom.Enter: " + ex.Message); }



                try

                {

                    MethodInfo mRmLaunch = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Runs.RunManager), "Launch");
                    if (mRmLaunch != null)
                    {
                        harmony.Patch(mRmLaunch,
                            new HarmonyMethod(typeof(FlowPatches.RunStartLifecyclePatches), "RunManagerLaunchPrefix"),
                            new HarmonyMethod(typeof(FlowPatches.RunStartLifecyclePatches), "RunManagerLaunchPostfix"));
                        GD.Print("[AiTeammate] Patched RunManager.Launch (Run Start Identity Reset).");
                    }

                }

                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: RunManager.Launch: " + ex.Message); }

                try

                {

                    MethodInfo mRmEnter = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Runs.RunManager), "EnterRoom", new Type[] { typeof(MegaCrit.Sts2.Core.Rooms.AbstractRoom) });

                    if (mRmEnter != null)

                    {

                        harmony.Patch(mRmEnter,

                            new HarmonyMethod(typeof(FlowPatches.RoomEnterLifecyclePatches), "RunManagerEnterRoomPrefix"),

                            new HarmonyMethod(typeof(FlowPatches.RoomEnterLifecyclePatches), "RunManagerEnterRoomPostfix"));

                        GD.Print("[AiTeammate] Patched RunManager.EnterRoom (Room Enter Lifecycle Tracking).");

                    }

                }

                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: RunManager.EnterRoom: " + ex.Message); }



                // Directive #5.0.7 T1: CardReward 3-pick re-enabled with fuse protection (the ONLY permitted kind)

                try

                {

                    MethodInfo crOnSelect = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Rewards.CardReward), "OnSelect");

                    if (crOnSelect != null)

                    {

                        harmony.Patch(crOnSelect, new HarmonyMethod(typeof(FlowPatches.CardRewardOnSelectPatch), "Prefix"), new HarmonyMethod(typeof(FlowPatches.CardRewardOnSelectPatch), "Postfix"));

                        GD.Print("[AiTeammate] Patched CardReward.OnSelect (P2 Choice Offer Probe).");

                    }

                }

                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: CardReward.OnSelect: " + ex.Message); }






                // --- Directive #5.0.8 T3: Relic re-enabled (Path A, B, C) ---

                try

                {

                    MethodInfo relicScreenMethod = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Commands.RelicSelectCmd), "FromChooseARelicScreen", new Type[] { typeof(Player), typeof(IReadOnlyList<RelicModel>) });

                    if (relicScreenMethod != null)

                    {

                        harmony.Patch(relicScreenMethod,
                            new HarmonyMethod(typeof(FlowPatches.RelicSelectFromScreenPatch), "Prefix"),
                            new HarmonyMethod(typeof(FlowPatches.CardSelectHybridCleanupPatch), "Postfix"));

                        GD.Print("[AiTeammate] Patched RelicSelectCmd.FromChooseARelicScreen (Relic Autopilot Path A).");

                    }

                }

                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: RelicSelectCmd.FromChooseARelicScreen: " + ex.Message); }



                Type treasureSyncType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Multiplayer.Game.TreasureRoomRelicSynchronizer");

                if (treasureSyncType != null)

                {

                    try

                    {

                        MethodInfo beginPickMethod = AccessTools.Method(treasureSyncType, "BeginRelicPicking");

                        if (beginPickMethod != null)

                        {

                            harmony.Patch(beginPickMethod, null, new HarmonyMethod(typeof(FlowPatches.TreasureRoomRelicBeginPatch), "Postfix"));

                            GD.Print("[AiTeammate] Patched TreasureRoomRelicSynchronizer.BeginRelicPicking (Relic Autopilot Path B).");

                        }

                        MethodInfo pickLocalMethod = AccessTools.Method(treasureSyncType, "PickRelicLocally");

                        if (pickLocalMethod != null)

                        {

                            harmony.Patch(pickLocalMethod, null, new HarmonyMethod(typeof(FlowPatches.TreasureRoomRelicBeginPatch), "Postfix"));

                            GD.Print("[AiTeammate] Patched TreasureRoomRelicSynchronizer.PickRelicLocally (Relic Autopilot Path B #5.237).");

                        }

                    }

                    catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: TreasureRoomRelicSynchronizer.BeginRelicPicking: " + ex.Message); }

                }



                // --- Native Campfire (Rest site) ---

                try

                {

                    MethodInfo restUpdate = AccessTools.Method(typeof(NRestSiteRoom), "UpdateRestSiteOptions");
                    if (restUpdate != null) { harmony.Patch(restUpdate, null, new HarmonyMethod(typeof(FlowPatches.RestSitePatch), "Postfix")); GD.Print("[AiTeammate] Patched NRestSiteRoom.UpdateRestSiteOptions (Campfire settle autopilot #5.17)."); }

                    }
                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: NRestSiteRoom.UpdateRestSiteOptions: " + ex.Message); }

                // Directive #5.38 T1: Hook all FromDeck* methods on CardSelectCmd
                try
                {
                    Type cmdType = typeof(MegaCrit.Sts2.Core.Commands.CardSelectCmd);
                    foreach (MethodInfo m in cmdType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                    {
                        if (m.Name == "FromDeckForTransformation")
                        {
                            harmony.Patch(m, new HarmonyMethod(typeof(FlowPatches.CardSelectFromDeckForTransformationPatch), "Prefix"), null);
                            GD.Print("[AiTeammate] Patched CardSelectCmd.FromDeckForTransformation (Transformation Card Autopilot).");
                        }
                        else if (m.Name == "FromDeckGeneric")
                        {
                            harmony.Patch(m, new HarmonyMethod(typeof(FlowPatches.CardSelectFromDeckGenericPatch), "Prefix"), null);
                            GD.Print("[AiTeammate] Patched CardSelectCmd.FromDeckGeneric (Generic Card Autopilot).");
                        }
                        else if (m.Name == "FromDeckForUpgrade")
                        {
                            harmony.Patch(m, new HarmonyMethod(typeof(FlowPatches.CardSelectFromDeckForUpgradePatch), "Prefix"), null);
                            GD.Print("[AiTeammate] Patched CardSelectCmd.FromDeckForUpgrade (Campfire Upgrade Card Autopilot).");
                        }
                        else if (m.Name == "FromDeckForRemoval")
                        {
                            harmony.Patch(m, new HarmonyMethod(typeof(FlowPatches.CardSelectFromDeckForRemovalPatch), "Prefix"), null);
                            GD.Print("[AiTeammate] Patched CardSelectCmd.FromDeckForRemoval (Neow Removal Autopilot).");
                        }
                    }
                }
                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: CardSelectCmd deck patches: " + ex.Message); }

                // Directive #5.53: Hook CardSelectCmdProbePatch to all CardSelectCmd static methods
                try
                {
                    Type cardSelectCmdType = typeof(MegaCrit.Sts2.Core.Commands.CardSelectCmd);
                    foreach (MethodInfo m in cardSelectCmdType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                    {
                        if (m.Name == "Reset" || m.Name == "ShouldSelectLocalCard" || m.Name == "ReportSoftlock" || m.Name.StartsWith("get_") || m.Name == ".cctor") continue;
                        try
                        {
                            harmony.Patch(m,
                                new HarmonyMethod(typeof(FlowPatches.CardSelectCmdProbePatch), "Prefix"),
                                new HarmonyMethod(typeof(FlowPatches.CardSelectHybridCleanupPatch), "Postfix"));
                            GD.Print("[AiTeammate] Attached probe to CardSelectCmd." + m.Name);
                            // #5.213: local bots answer FromHand card grids without a remote choice.
                            if (m.Name == "FromHand")
                            {
                                harmony.Patch(m, new HarmonyMethod(typeof(FlowPatches.CardSelectFromHandBotPatch), "Prefix"), null);
                                GD.Print("[AiTeammate] Attached bot FromHand auto-resolver to CardSelectCmd." + m.Name);
                            }
                        }
                        catch (Exception exM)
                        {
                            GD.PrintErr("[AiTeammate] Failed to attach probe to " + m.Name + ": " + exM.Message);
                        }
                    }
                }
                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: CardSelectCmd probe: " + ex.Message); }

                try
                {
                    MethodInfo simpleGridMethod = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Commands.CardSelectCmd), "FromSimpleGrid", new Type[] {
                        typeof(object), typeof(IEnumerable<CardModel>), typeof(Player), typeof(object)
                    }) ?? AccessTools.Method(typeof(MegaCrit.Sts2.Core.Commands.CardSelectCmd), "FromSimpleGrid");

                    if (simpleGridMethod != null)
                    {
                        harmony.Patch(simpleGridMethod, new HarmonyMethod(typeof(FlowPatches.CardSelectFromSimpleGridPatch), "Prefix"), null);
                        GD.Print("[AiTeammate] Patched CardSelectCmd.FromSimpleGrid (Grid Card Autopilot).");
                    }

                    MethodInfo simpleGridRewardsMethod = null;
                    foreach (var m in typeof(MegaCrit.Sts2.Core.Commands.CardSelectCmd).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                    {
                        if (m.Name == "FromSimpleGridForRewards")
                        {
                            var p = m.GetParameters();
                            if (p.Length == 4 && p[1].ParameterType.Name.Contains("List") && p[2].ParameterType == typeof(Player))
                            {
                                simpleGridRewardsMethod = m;
                                break;
                            }
                        }
                    }
                    if (simpleGridRewardsMethod == null)
                    {
                        simpleGridRewardsMethod = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Commands.CardSelectCmd), "FromSimpleGridForRewards");
                    }
                    if (simpleGridRewardsMethod != null)
                    {
                        harmony.Patch(simpleGridRewardsMethod, new HarmonyMethod(typeof(FlowPatches.CardSelectFromSimpleGridForRewardsPatch), "Prefix"), null);
                        GD.Print("[AiTeammate] Patched CardSelectCmd.FromSimpleGridForRewards (Grid Rewards Autopilot).");
                    }
                    else
                    {
                        GD.PrintErr("[AiTeammate] Could not find CardSelectCmd.FromSimpleGridForRewards via reflection!");
                    }

                }

                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: CardSelectCmd.FromSimpleGrid: " + ex.Message); }

                // Directive #5.33 T1: Hook CardSelectCmd.FromChooseABundleScreen
                try
                {
                    MethodInfo bundleMethod = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Commands.CardSelectCmd), "FromChooseABundleScreen");
                    if (bundleMethod != null)
                    {
                        harmony.Patch(bundleMethod, new HarmonyMethod(typeof(FlowPatches.CardSelectFromChooseABundleScreenPatch), "Prefix"), null);
                        GD.Print("[AiTeammate] Patched CardSelectCmd.FromChooseABundleScreen (Scrollbox Autopilot).");
                    }
                    else
                    {
                        GD.PrintErr("[AiTeammate] Could not find CardSelectCmd.FromChooseABundleScreen via reflection!");
                    }
                }
                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: CardSelectCmd.FromChooseABundleScreen: " + ex.Message); }



                try

                {

                    MethodInfo chooseCardMethod = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Commands.CardSelectCmd), "FromChooseACardScreen", new Type[] {

                        typeof(object), typeof(IEnumerable<CardModel>), typeof(Player), typeof(bool)

                    }) ?? AccessTools.Method(typeof(MegaCrit.Sts2.Core.Commands.CardSelectCmd), "FromChooseACardScreen");

                    if (chooseCardMethod != null)

                    {

                        harmony.Patch(chooseCardMethod, new HarmonyMethod(typeof(FlowPatches.CardSelectFromChooseACardScreenPatch), "Prefix"), null);

                        GD.Print("[AiTeammate] Patched CardSelectCmd.FromChooseACardScreen (Choose Card Autopilot).");

                    }

                }

                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: CardSelectCmd.FromChooseACardScreen: " + ex.Message); }



                // Directive #5.12 H6: Enchantment subpage programmatic solver

                try

                {

                    Type cmdType = typeof(MegaCrit.Sts2.Core.Commands.CardSelectCmd);

                    Type enchType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Models.EnchantmentModel");

                    Type prefsType = AccessTools.TypeByName("MegaCrit.Sts2.Core.CardSelection.CardSelectorPrefs");



                    MethodInfo m1 = AccessTools.Method(cmdType, "FromDeckForEnchantment", new Type[] {

                        typeof(Player), enchType, typeof(int), prefsType

                    });

                    if (m1 != null)

                    {

                        harmony.Patch(m1, new HarmonyMethod(typeof(FlowPatches.CardSelectFromDeckForEnchantmentPatch), "PrefixPlayer"), null);

                        GD.Print("[AiTeammate] Patched CardSelectCmd.FromDeckForEnchantment (Player, EnchantmentModel, int, prefs).");

                    }



                    MethodInfo m2 = AccessTools.Method(cmdType, "FromDeckForEnchantment", new Type[] {

                        typeof(Player), enchType, typeof(int), typeof(Func<CardModel, bool>), prefsType

                    });

                    if (m2 != null)

                    {

                        harmony.Patch(m2, new HarmonyMethod(typeof(FlowPatches.CardSelectFromDeckForEnchantmentPatch), "PrefixPlayerFilter"), null);

                        GD.Print("[AiTeammate] Patched CardSelectCmd.FromDeckForEnchantment (Player, EnchantmentModel, int, filter, prefs).");

                    }



                    MethodInfo m3 = AccessTools.Method(cmdType, "FromDeckForEnchantment", new Type[] {

                        typeof(IReadOnlyList<CardModel>), enchType, typeof(int), prefsType

                    });

                    if (m3 != null)

                    {

                        harmony.Patch(m3, new HarmonyMethod(typeof(FlowPatches.CardSelectFromDeckForEnchantmentPatch), "PrefixCards"), null);

                        GD.Print("[AiTeammate] Patched CardSelectCmd.FromDeckForEnchantment (IReadOnlyList, EnchantmentModel, int, prefs).");

                    }

                }

                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: CardSelectCmd.FromDeckForEnchantment: " + ex.Message); }



                // --- Directive #5.0.9 T1 & T3: Event & Ancient re-enabled with Three Defenses ---

                Type eventSyncType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Multiplayer.Game.EventSynchronizer");

                if (eventSyncType != null)

                {

                    try

                    {

                        MethodInfo chooseOptionMethod = AccessTools.Method(eventSyncType, "ChooseOptionForEvent", new Type[] { typeof(Player), typeof(int) });

                        if (chooseOptionMethod != null)

                        {

                            harmony.Patch(chooseOptionMethod, null, new HarmonyMethod(typeof(FlowPatches.EventSynchronizerPendingProbePatch), "Postfix"));

                            GD.Print("[AiTeammate] Patched EventSynchronizer.ChooseOptionForEvent (Event Autopilot Probe).");

                        }

                    }

                    catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: EventSynchronizer.ChooseOptionForEvent: " + ex.Message); }



                    try

                    {

                        MethodInfo beginEventMethod = AccessTools.Method(eventSyncType, "BeginEvent");

                        if (beginEventMethod != null)

                        {

                            harmony.Patch(beginEventMethod, null, new HarmonyMethod(typeof(FlowPatches.EventSynchronizerPendingProbePatch), "Postfix"));

                            GD.Print("[AiTeammate] Patched EventSynchronizer.BeginEvent (Event Autopilot Begin Probe).");

                        }

                    }

                    catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: EventSynchronizer.BeginEvent: " + ex.Message); }



                    try

                    {

                        MethodInfo resumeEventsMethod = AccessTools.Method(eventSyncType, "ResumeEvents");

                        if (resumeEventsMethod != null)

                        {

                            harmony.Patch(resumeEventsMethod, null, new HarmonyMethod(typeof(FlowPatches.EventSynchronizerPendingProbePatch), "Postfix"));

                            GD.Print("[AiTeammate] Patched EventSynchronizer.ResumeEvents (Event Autopilot Resume Probe).");

                        }

                    }

                    catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: EventSynchronizer.ResumeEvents: " + ex.Message); }

                }

                // --- Directive v1.2.0-M2.13: rest-site / event room exit barriers ---
                try
                {
                    MethodInfo mRestExit = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Rooms.RestSiteRoom), "Exit", new Type[] { typeof(MegaCrit.Sts2.Core.Runs.IRunState) });
                    if (mRestExit != null)
                    {
                        harmony.Patch(mRestExit, new HarmonyMethod(typeof(FlowPatches.RoomExitBarrierPatches), "RestSiteRoomExitPrefix"), null);
                        GD.Print("[AiTeammate] Patched RestSiteRoom.Exit (rest-exit barrier, loopback skip release).");
                    }
                    else { GD.PrintErr("[AiTeammate] INIT-FAIL: RestSiteRoom.Exit not found"); }
                }
                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: RestSiteRoom.Exit: " + ex.Message); }

                try
                {
                    MethodInfo mEventExit = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Rooms.EventRoom), "Exit", new Type[] { typeof(MegaCrit.Sts2.Core.Runs.IRunState) });
                    if (mEventExit != null)
                    {
                        harmony.Patch(mEventExit, new HarmonyMethod(typeof(FlowPatches.RoomExitBarrierPatches), "EventRoomExitPrefix"), null);
                        GD.Print("[AiTeammate] Patched EventRoom.Exit (event-exit choice convergence).");
                    }
                    else { GD.PrintErr("[AiTeammate] INIT-FAIL: EventRoom.Exit not found"); }
                }
                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: EventRoom.Exit: " + ex.Message); }

                try
                {
                    if (eventSyncType != null)
                    {
                        MethodInfo mAwaitPending = AccessTools.Method(eventSyncType, "AwaitPendingOptionTasks", Type.EmptyTypes);
                        if (mAwaitPending != null)
                        {
                            harmony.Patch(mAwaitPending, new HarmonyMethod(typeof(FlowPatches.RoomExitBarrierPatches), "AwaitPendingOptionTasksPrefix"), null);
                            GD.Print("[AiTeammate] Patched EventSynchronizer.AwaitPendingOptionTasks (loopback 8s fuse).");
                        }
                        else { GD.PrintErr("[AiTeammate] INIT-FAIL: EventSynchronizer.AwaitPendingOptionTasks not found"); }
                    }
                }
                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: EventSynchronizer.AwaitPendingOptionTasks: " + ex.Message); }



            try
            {
                var endTurnBtnType = typeof(MegaCrit.Sts2.Core.Nodes.Combat.NEndTurnButton);
                var setStateMethod = AccessTools.Method(endTurnBtnType, "SetState");
                if (setStateMethod != null)
                {
                    harmony.Patch(setStateMethod, new HarmonyMethod(typeof(FlowPatches.EndTurnButtonSetStateGuardPatch), "Prefix"), null);
                    GD.Print("[AiTeammate] Patched NEndTurnButton.SetState (Non-play-phase state guard).");
                }
                var refreshEnabledMethod = AccessTools.Method(endTurnBtnType, "RefreshEnabled");
                if (refreshEnabledMethod != null)
                {
                    harmony.Patch(refreshEnabledMethod, null, new HarmonyMethod(typeof(FlowPatches.EndTurnButtonRefreshEnabledPostfixPatch), "Postfix"));
                    GD.Print("[AiTeammate] Patched NEndTurnButton.RefreshEnabled (Play-phase visibility self-healing).");
                }
                var afterEndedMethod = AccessTools.Method(endTurnBtnType, "AfterPlayerEndedTurn");
                if (afterEndedMethod != null)
                {
                    harmony.Patch(afterEndedMethod,
                        new HarmonyMethod(typeof(FlowPatches.EndTurnButtonPlayerEventGuardPatch), "Prefix"),
                        null,
                        null,
                        new HarmonyMethod(typeof(FlowPatches.EndTurnButtonPlayerEventGuardPatch), "Finalizer"));
                    GD.Print("[AiTeammate] Patched NEndTurnButton.AfterPlayerEndedTurn (Prefix+Finalizer host NetId guard).");
                }
                var afterUnendedMethod = AccessTools.Method(endTurnBtnType, "AfterPlayerUnendedTurn");
                if (afterUnendedMethod != null)
                {
                    harmony.Patch(afterUnendedMethod,
                        new HarmonyMethod(typeof(FlowPatches.EndTurnButtonPlayerEventGuardPatch), "Prefix"),
                        null,
                        null,
                        new HarmonyMethod(typeof(FlowPatches.EndTurnButtonPlayerEventGuardPatch), "Finalizer"));
                    GD.Print("[AiTeammate] Patched NEndTurnButton.AfterPlayerUnendedTurn (Prefix+Finalizer host NetId guard).");
                }
                var pulseVfxMethod = AccessTools.Method(endTurnBtnType, "StartOrStopPulseVfx");
                if (pulseVfxMethod != null)
                {
                    harmony.Patch(pulseVfxMethod,
                        new HarmonyMethod(typeof(FlowPatches.EndTurnButtonPlayerEventGuardPatch), "ScopePrefix"),
                        null,
                        null,
                        new HarmonyMethod(typeof(FlowPatches.EndTurnButtonPlayerEventGuardPatch), "Finalizer"));
                }
                var onTurnStartedMethod = AccessTools.Method(endTurnBtnType, "OnTurnStarted");
                if (onTurnStartedMethod != null)
                {
                    harmony.Patch(onTurnStartedMethod,
                        new HarmonyMethod(typeof(FlowPatches.EndTurnButtonPlayerEventGuardPatch), "ScopePrefix"),
                        null,
                        null,
                        new HarmonyMethod(typeof(FlowPatches.EndTurnButtonPlayerEventGuardPatch), "Finalizer"));
                }
            }
            catch (Exception ex)
            {
                GD.PrintErr("[AiTeammate] INIT-FAIL: NEndTurnButton patches: " + ex);
            }



                // Directive #5.11 H2: In-combat hand card selection automation (D8)

                try

                {

                    MethodInfo mFromHand = AccessTools.Method(typeof(CardSelectCmd), "FromHand");

                    if (mFromHand != null)

                    {

                        harmony.Patch(mFromHand, new HarmonyMethod(typeof(FlowPatches.InCombatHandSelectPatch), "FromHandPrefix"), null);

                        GD.Print("[AiTeammate] Patched CardSelectCmd.FromHand (In-Combat Hand Autopilot).");

                    }

                }

                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: CardSelectCmd.FromHand: " + ex.Message); }



                try

                {

                    MethodInfo mFromHandDiscard = AccessTools.Method(typeof(CardSelectCmd), "FromHandForDiscard");

                    if (mFromHandDiscard != null)

                    {

                        harmony.Patch(mFromHandDiscard, new HarmonyMethod(typeof(FlowPatches.InCombatHandSelectPatch), "FromHandForDiscardPrefix"), null);

                        GD.Print("[AiTeammate] Patched CardSelectCmd.FromHandForDiscard (In-Combat Hand Discard Autopilot).");

                    }

                }

                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: CardSelectCmd.FromHandForDiscard: " + ex.Message); }



                try

                {

                    MethodInfo mFromHandUpgrade = AccessTools.Method(typeof(CardSelectCmd), "FromHandForUpgrade");

                    if (mFromHandUpgrade != null)

                    {

                        harmony.Patch(mFromHandUpgrade, new HarmonyMethod(typeof(FlowPatches.InCombatHandSelectPatch), "FromHandForUpgradePrefix"), null);

                        GD.Print("[AiTeammate] Patched CardSelectCmd.FromHandForUpgrade (In-Combat Hand Upgrade Autopilot).");

                    }

                }

                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: CardSelectCmd.FromHandForUpgrade: " + ex.Message); }



                try

                {

                    foreach (MethodInfo m in typeof(CardSelectCmd).GetMethods(BindingFlags.Public | BindingFlags.Static))

                    {

                        if (m.Name == "FromCombatPile")

                        {

                            var ps = m.GetParameters();

                            if (ps.Length == 4)

                            {

                                harmony.Patch(m, new HarmonyMethod(typeof(FlowPatches.InCombatHandSelectPatch), "FromCombatPile4Prefix"), null);

                                GD.Print("[AiTeammate] Patched CardSelectCmd.FromCombatPile [4 params] (In-Combat Pile Autopilot).");

                            }

                            else if (ps.Length == 5)

                            {

                                harmony.Patch(m, new HarmonyMethod(typeof(FlowPatches.InCombatHandSelectPatch), "FromCombatPile5Prefix"), null);

                                GD.Print("[AiTeammate] Patched CardSelectCmd.FromCombatPile [5 params] (In-Combat Pile Filtered Autopilot).");

                            }

                        }

                    }

                }

                catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: CardSelectCmd.FromCombatPile: " + ex.Message); }



                // Directive #5.11 H1 & H3: Player choice reserve tracking & submission hard gate

                Type pcsType = AccessTools.TypeByName("MegaCrit.Sts2.Core.GameActions.Multiplayer.PlayerChoiceSynchronizer");

                if (pcsType != null)

                {

                    try

                    {

                        MethodInfo mReserve = AccessTools.Method(pcsType, "ReserveChoiceId");

                        if (mReserve != null)

                        {

                            harmony.Patch(mReserve, null, new HarmonyMethod(typeof(FlowPatches.PlayerChoiceReservePatch), "Postfix"));

                            GD.Print("[AiTeammate] Patched PlayerChoiceSynchronizer.ReserveChoiceId (Pending Choice Tracker).");

                        }

                    }

                    catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: PlayerChoiceSynchronizer.ReserveChoiceId: " + ex.Message); }



                    try

                    {

                        MethodInfo mSync = AccessTools.Method(pcsType, "SyncLocalChoice");

                        if (mSync != null)

                        {

                            harmony.Patch(mSync, new HarmonyMethod(typeof(FlowPatches.PlayerChoiceSyncLocalPatch), "Prefix"), null);

                            GD.Print("[AiTeammate] Patched PlayerChoiceSynchronizer.SyncLocalChoice (Cross-Owner Hard Gate).");

                        }

                    }

                    catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: PlayerChoiceSynchronizer.SyncLocalChoice: " + ex.Message); }

                }



                // --- Directive #5.0.9 T5: shop MUST NOT be registered (kept frozen) ---

                GD.Print("[AiTeammate] R3-1: non-combat autopilot hooks disabled (event/relic/rest/neow/shop/in-combat-cmd).");

                GD.Print("[AiTeammate] T3: non-card autopilot hooks kept frozen (event/relic/rest/neow/shop/in-combat-cmd).");

                GD.Print("[AiTeammate] T6: non-relic/rest autopilot hooks kept frozen (event/neow/shop).");

                GD.Print("[AiTeammate] T5: non-event autopilot hooks kept frozen (shop/in-combat-cmd).");



                if (!HookedGroups.Contains("flow-coordinator"))

                {

                    
            try
            {
                var restSyncType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Multiplayer.Game.RestSiteSynchronizer");
                if (restSyncType != null)
                {
                    var beginMethod = AccessTools.Method(restSyncType, "BeginRestSite");
                    if (beginMethod != null)
                    {
                        harmony.Patch(beginMethod, null, new HarmonyMethod(typeof(FlowPatches.RestSiteSynchronizerPatches), "BeginRestSitePostfix"));
                        GD.Print("[AiTeammate] Hooked RestSiteSynchronizer.BeginRestSite.");
                    }
                }

                var restRoomType = typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NRestSiteRoom);
                var readyMethod = AccessTools.Method(restRoomType, "_Ready");
                if (readyMethod != null)
                {
                    harmony.Patch(readyMethod, null, new HarmonyMethod(typeof(FlowPatches.RestSiteSynchronizerPatches), "RoomReadyPostfix"));
                    GD.Print("[AiTeammate] Hooked NRestSiteRoom._Ready.");
                }
            }
            catch (Exception ex)
            {
                GD.PrintErr("[AiTeammate] INIT-FAIL: RestSiteSynchronizer hooks: " + ex);
            }

            HookedGroups.Add("flow-coordinator");
            if (!HookedGroups.Contains("p2-potion-reward-ui")) HookedGroups.Add("p2-potion-reward-ui");

                }

            }

            catch (Exception ex)

            {

                GD.PrintErr("[AiTeammate] PatchFlowCoordinator error: " + ex);

                throw;

            }

        }



        public static void Init()

        {

            GD.Print("[AiTeammate] ==========================================");

            GD.Print("[AiTeammate] Build Fingerprint: v1.6.1 — 2026-12-26 Hybrid SyncPlayerData Exactly-Once Hotfix & AI Custom Names");
            GD.Print("[AiTeammate] Initializing CombatSolver 2P Background AI v3.1 (Directive #5.58-C; button-lineage=#5.22-R2)");
            GD.Print("[AiTeammate][Coord] lifeline-armed mode=independent-timer timeout=20s heartbeat=5s");



            // Directive #4.0: Load settings before any patches or coordinator execution

            LoadSettings();
            try { ModAdaptiveLedger.EnsureLoaded(); } catch { }
            try { HextechCompatBridge.RegisterAssemblyLoadHook(); } catch { }
            try
            {
                AppDomain.CurrentDomain.ProcessExit += delegate(object sender, EventArgs exitArgs)
                {
                    try { ModAdaptiveLedger.FlushIfDirty("process-exit", true); } catch { }
                };
            }
            catch { }
            GD.Print("[AiTeammate][Coord] fixed-p1-combat-control enabled=" + TurnCoordinator.FixedP1CombatControl.ToString().ToLowerInvariant());

            FlowCoordinator.LoadCardScores();



            // #5.0.6 R3-2: fuse logs go straight to the godot log.

            AutopilotFuse.Sink = new Action<string>(delegate(string fuseLine) { GD.Print(fuseLine); });



            Harmony harmony = null;
            try
            {
                harmony = new Harmony("com.antigravity.sts2.aiteammate");
                _harmonyInstance = harmony;
            }
            catch (Exception harmonyEx)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate] Harmony initialization failed (continuing UI overlay bootstrap): " + harmonyEx.Message);
            }

            // #5.187: headless batch mode allocates ZERO mod UI. Everything below that is purely a
            // visual overlay is skipped; functional hooks (LocalDuoButton, which the auto-climb
            // stage-1 click drives, plus every Harmony patch) stay installed exactly as before.
            HeadlessClimbRuntime.UseGodotLogging = true;
            HeadlessClimbRuntime.EngineLive = true;
            try
            {
                AiTeammate.AlphaDefect.OrtNativeBootstrap.EnsureManagedAssemblyResolverRegistered();
                AiTeammate.AlphaDefect.OrtNativeBootstrap.LogStartupBannerIfSelected();
            }
            catch (Exception adBootEx)
            {
                HeadlessClimbRuntime.Log("[AiTeammate][AlphaDefect] startup resolver error: " + adBootEx.GetType().Name + ": " + adBootEx.Message);
            }
            try
            {
                if (SpireNetBrainAdapter.IsEnabled)
                {
                    SpireNetBrainAdapter.TryInitialize(harmony);
                }
            }
            catch (Exception snBootEx)
            {
                HeadlessClimbRuntime.Log("[AiTeammate][SpireNet] startup init error: " + snBootEx.GetType().Name + ": " + snBootEx.Message);
            }
            bool headlessBatch = HeadlessClimbRuntime.IsHeadlessActive;
            if (headlessBatch)
            {
                GD.Print("[AiTeammate][Headless] headless mode active (DisplayServer=" + HeadlessClimbRuntime.DescribeDisplayServer()
                    + ", env=" + (System.Environment.GetEnvironmentVariable("AITEAMMATE_HEADLESS") ?? "-")
                    + ") -> UI overlays suppressed, timescale="
                    + HeadlessClimbRuntime.ResolveHeadlessTimeScale().ToString("F1", System.Globalization.CultureInfo.InvariantCulture)
                    + " max_runs=" + HeadlessClimbRuntime.MaxRuns + " max_floors=" + HeadlessClimbRuntime.MaxFloors);
                try { HeadlessClimbRuntime.ContextProvider = new Func<string>(LocalDuoHost.HeadlessContext); } catch { }
                if (harmony != null)
                {
                    try { HeadlessClimbRuntime.InstallPatches(harmony); } catch { }
                    try { WorkerIsolation5_231.InstallPatches(harmony); } catch { }
                }
            }
            try { FloatingEndTurnOverlay.Initialize(); }
            catch (Exception exOverlay1) { BattleTraceRecorder.SafePrintErr("[AiTeammate] FloatingEndTurnOverlay.Initialize failed: " + exOverlay1.Message); }
            try { P2HandPreviewOverlay.Initialize(); }
            catch (Exception exOverlay2) { BattleTraceRecorder.SafePrintErr("[AiTeammate] P2HandPreviewOverlay.Initialize failed: " + exOverlay2.Message); }
            if (!headlessBatch)
            {
                try { AiTeammateUiToggleOverlay.Initialize(); }
                catch (Exception exOverlay3) { BattleTraceRecorder.SafePrintErr("[AiTeammate] AiTeammateUiToggleOverlay.Initialize failed: " + exOverlay3.Message); }
            }
            SimWorkerServer.LogSink = GD.Print;
            SimWorkerServer.LogErrSink = GD.PrintErr;
            SimWorkerServer.StartIfConfigured();



            // #5.220: CombatSolver & SpireStrategist legacy preload/hooks retired.
            CombatSolverActuallyPatched = true;



            HookedGroups.Clear();

            FailedGroups.Clear();



            if (harmony != null)
            {
                RunPatchGroup("wakuu-suppression", delegate { PatchWakuuRelicAndRuntime(harmony); });

                RunPatchGroup("combat-solver-flow", delegate { PatchCombatSolverAndTurnFlow(harmony); });

                RunPatchGroup("full-auto-guard", delegate { PatchFullAutoGuard(harmony); });

                RunPatchGroup("root-control-suppression", delegate { PatchRootControlSuppression(harmony); });

                RunPatchGroup("choice-suppression", delegate { PatchChoiceSuppression(harmony); });

                RunPatchGroup("deployment-input-lock", delegate { PatchDeploymentInputLock(harmony); });

                RunPatchGroup("turn-coordinator", delegate { PatchTurnCoordinator(harmony); });

                RunPatchGroup("bot-custom-names", delegate { BotCustomNamePatches.InstallPatches(harmony); });

                RunPatchGroup("flow-coordinator", delegate { PatchFlowCoordinator(harmony); });

                RunPatchGroup("rest-site-options", delegate { RestSiteOptionPatches.Init(harmony); });

                RunPatchGroup("shop-flow", delegate { PatchShopFlow(harmony); });

                RunPatchGroup("local-duo-host", delegate { LocalDuoHost.Init(harmony); });
            }
            else
            {
                FailedGroups.Add("harmony-ctor");
                try { LocalDuoHost.Init(null); }
                catch (Exception exLdh) { BattleTraceRecorder.SafePrintErr("[AiTeammate] LocalDuoHost.Init(null) failed: " + exLdh.Message); }
            }



            string hookedStr = string.Join(",", HookedGroups.ToArray());

            string failedStr = FailedGroups.Count > 0 ? string.Join(",", FailedGroups.ToArray()) : "none";

            GD.Print("[AiTeammate] INIT-SUMMARY hooked=" + hookedStr + " failed=" + failedStr + " event-fsm=5.84 states=PendingInitial,Submitted,WaitingSubPage,PendingNextChoice,Completed,FailedOpen");

            GD.Print("[AiTeammate] ==========================================");

        }



        private static void PatchWakuuRelicAndRuntime(Harmony harmony)
        {
            // #5.223: Legacy Wakuu suppression retired.
            HookedWakuu = true;
            if (!HookedGroups.Contains("wakuu-suppression")) HookedGroups.Add("wakuu-suppression");
        }



        private static void LogCombatSolverBinding(string label, MethodInfo method)
        {
            try
            {
                if (method == null) return;
                Assembly asm = method.DeclaringType != null ? method.DeclaringType.Assembly : null;
                string alc = "unknown";
                try
                {
                    Type alcType = Type.GetType("System.Runtime.Loader.AssemblyLoadContext, System.Runtime.Loader");
                    MethodInfo getContext = alcType != null ? alcType.GetMethod("GetLoadContext", new Type[] { typeof(Assembly) }) : null;
                    object ctx = getContext != null && asm != null ? getContext.Invoke(null, new object[] { asm }) : null;
                    if (ctx != null) alc = ctx.ToString();
                }
                catch { }
                var names = new List<string>();
                foreach (var p in method.GetParameters()) names.Add(p.ParameterType.AssemblyQualifiedName);
                GD.Print(string.Format("[AiTeammate][Coord] solver-binding label={0} declaring={1} assembly={2} location={3} aqn={4} token={5} static={6} params=[{7}] alc={8}",
                    label, method.DeclaringType != null ? method.DeclaringType.FullName : "unknown",
                    asm != null ? asm.FullName : "unknown", asm != null ? asm.Location : "unknown",
                    method.DeclaringType != null ? method.DeclaringType.AssemblyQualifiedName : "unknown",
                    method.MetadataToken, method.IsStatic, string.Join("|", names.ToArray()), alc));
            }
            catch (Exception ex) { GD.PrintErr("[AiTeammate][Coord] solver-binding log failed " + label + ": " + ex.Message); }
        }


        private static Type FindCombatSolverType(Assembly csAsm, string simpleName)
        {
            if (csAsm == null) return null;
            try
            {
                Type[] types = csAsm.GetTypes();
                for (int i = 0; i < types.Length; i++)
                {
                    if (types[i] != null && (types[i].Name == simpleName || types[i].FullName == simpleName || types[i].FullName.EndsWith("." + simpleName)))
                        return types[i];
                }
            }
            catch (ReflectionTypeLoadException rtle)
            {
                if (rtle.Types != null)
                {
                    for (int i = 0; i < rtle.Types.Length; i++)
                    {
                        if (rtle.Types[i] != null && (rtle.Types[i].Name == simpleName || rtle.Types[i].FullName == simpleName || rtle.Types[i].FullName.EndsWith("." + simpleName)))
                            return rtle.Types[i];
                    }
                }
            }
            catch { }
            return null;
        }

        private static bool _loggedStrategistRestShimSuppress = false;
        private static bool _loggedStrategistRestShimMissingMethod = false;
        private static FieldInfo _advisorRestRoomField = null;
        private static bool _advisorRestRoomFieldResolved = false;

        public static bool AdvisorServicePollRestGuardPrefix(object __instance)
        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion

            try
            {
                if (__instance == null) return true;
                if (!_advisorRestRoomFieldResolved)
                {
                    _advisorRestRoomFieldResolved = true;
                    _advisorRestRoomField = AccessTools.Field(__instance.GetType(), "_restRoom");
                }
                object restRoom = _advisorRestRoomField != null ? _advisorRestRoomField.GetValue(__instance) : null;
                if (restRoom != null)
                {
                    if (!_loggedStrategistRestShimSuppress)
                    {
                        _loggedStrategistRestShimSuppress = true;
                        BattleTraceRecorder.SafePrint("[AiTeammate][StrategistShim] Guarding AdvisorService.Poll during NRestSiteRoom (v0.113.0 SmithRestSiteOption.get_SmithCount shim active).");
                    }
                    return false;
                }
            }
            catch { }
            return true;
        }

        public static Exception AdvisorServicePollRestGuardFinalizer(Exception __exception)
        {            if (ObserverMode.IsObserverOnlyActive()) return null;  // #5.184 P0 zero-intrusion

            if (__exception == null) return null;
            Exception inner = __exception;
            while (inner.InnerException != null) inner = inner.InnerException;
            if (inner is MissingMethodException || __exception is MissingMethodException)
            {
                if (!_loggedStrategistRestShimMissingMethod)
                {
                    _loggedStrategistRestShimMissingMethod = true;
                    BattleTraceRecorder.SafePrint("[AiTeammate][StrategistShim] Suppressed MissingMethodException in AdvisorService.Poll: " + inner.Message);
                }
                return null;
            }
            return __exception;
        }

        private static void RecoverSpireStrategistHarmonyPatches(Harmony harmony)
        {
            // #5.220: SpireStrategist retired; safe no-op.
            return;
        }

        private static void PatchCombatSolverInsuranceFallbacks(Harmony harmony, Assembly csAsm)
        {
            if (harmony == null || csAsm == null) return;
            try
            {
                // 1. SolverController.get_IsMultiplayerSession (Prefix: return false)
                Type scType = csAsm.GetType("CombatSolver.SolverController") ?? AccessTools.TypeByName("CombatSolver.SolverController");
                if (scType != null)
                {
                    MethodInfo isMultiplayer = AccessTools.PropertyGetter(scType, "IsMultiplayerSession") ?? AccessTools.Method(scType, "get_IsMultiplayerSession");
                    if (isMultiplayer != null)
                    {
                        harmony.Patch(isMultiplayer, new HarmonyMethod(typeof(CombatSolverInsurancePatches), "IsMultiplayerSessionPrefix"), null, null, null);
                        GD.Print("[AiTeammate][MemPatch] Installed Harmony insurance fallback: SolverController.get_IsMultiplayerSession");
                    }
                }

                // 2. BattleDamageTracker.GetSinglePlayer (Prefix: return state.Players.Last())
                Type bdtType = csAsm.GetType("CombatSolver.BattleDamageTracker") ?? AccessTools.TypeByName("CombatSolver.BattleDamageTracker");
                if (bdtType != null)
                {
                    MethodInfo getSinglePlayer = AccessTools.Method(bdtType, "GetSinglePlayer");
                    if (getSinglePlayer != null)
                    {
                        harmony.Patch(getSinglePlayer, new HarmonyMethod(typeof(CombatSolverInsurancePatches), "GetSinglePlayerPrefix"), null, null, null);
                        GD.Print("[AiTeammate][MemPatch] Installed Harmony insurance fallback: BattleDamageTracker.GetSinglePlayer");
                    }
                }

                // 3 & 4. PredictionForkContext.Register and RequireRemap (skip open generic definitions safely)
                Type forkCtxType = csAsm.GetType("CombatSolver.PredictionForkContext") 
                                   ?? AccessTools.TypeByName("CombatSolver.PredictionForkContext")
                                   ?? FindCombatSolverType(csAsm, "PredictionForkContext");
                if (forkCtxType != null)
                {
                    try
                    {
                        foreach (MethodInfo m in forkCtxType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                        {
                            if (m.IsGenericMethodDefinition) continue;
                            if (m.Name == "Register")
                            {
                                harmony.Patch(m, null, null, null, new HarmonyMethod(typeof(CombatSolverInsurancePatches), "RegisterFinalizer"));
                                GD.Print("[AiTeammate][MemPatch] Installed Harmony insurance fallback: PredictionForkContext.Register");
                            }
                            else if (m.Name == "RequireRemap")
                            {
                                harmony.Patch(m, null, null, null, new HarmonyMethod(typeof(CombatSolverInsurancePatches), "RequireRemapFinalizer"));
                                GD.Print("[AiTeammate][MemPatch] Installed Harmony insurance fallback: PredictionForkContext.RequireRemap");
                            }
                        }
                    }
                    catch (Exception exFork)
                    {
                        GD.Print("[AiTeammate][MemPatch] Skipped generic PredictionForkContext fallback: " + exFork.Message);
                    }
                }

                // 5. Directive #5.104: CombatRootSnapshot.Capture Prefix (dedup relics) + Finalizer (suppress crash)
                Type rootSnapType = csAsm.GetType("CombatSolver.CombatRootSnapshot")
                                    ?? AccessTools.TypeByName("CombatSolver.CombatRootSnapshot")
                                    ?? FindCombatSolverType(csAsm, "CombatRootSnapshot");
                if (rootSnapType != null)
                {
                    MethodInfo capMethod = AccessTools.Method(rootSnapType, "Capture");
                    if (capMethod != null)
                    {
                        harmony.Patch(
                            capMethod,
                            new HarmonyMethod(typeof(CombatSolverInsurancePatches), "CombatRootSnapshotCapturePrefix"),
                            null,
                            null,
                            new HarmonyMethod(typeof(CombatSolverInsurancePatches), "CombatRootSnapshotCaptureFinalizer"));
                        GD.Print("[AiTeammate][MemPatch] Installed Harmony insurance guard: CombatRootSnapshot.Capture");
                    }
                }

                // 6. Directive #5.104: PlayerTurnSetupCoordinator.RunSetupAsync async fault guard & fallback to InvokeOriginalSetupAsync
                Type ptscType = csAsm.GetType("CombatSolver.PlayerTurnSetupCoordinator")
                                ?? AccessTools.TypeByName("CombatSolver.PlayerTurnSetupCoordinator")
                                ?? FindCombatSolverType(csAsm, "PlayerTurnSetupCoordinator");
                if (ptscType != null)
                {
                    CombatSolverInsurancePatches.SetInvokeOriginalSetupAsyncMethod(AccessTools.Method(ptscType, "InvokeOriginalSetupAsync"));
                    MethodInfo runSetupMethod = AccessTools.Method(ptscType, "RunSetupAsync");
                    if (runSetupMethod != null)
                    {
                        harmony.Patch(
                            runSetupMethod,
                            null,
                            new HarmonyMethod(typeof(CombatSolverInsurancePatches), "RunSetupAsyncPostfix"),
                            null,
                            new HarmonyMethod(typeof(CombatSolverInsurancePatches), "RunSetupAsyncFinalizer"));
                        GD.Print("[AiTeammate][MemPatch] Installed Harmony insurance guard: PlayerTurnSetupCoordinator.RunSetupAsync");
                    }
                }

                // 7. Directive #5.105: Hook LocalContext.GetMe overloads so ActiveSimPlayerOverride redirects player perspective cleanly on CombatSolver 0.51.4+
                try
                {
                    Type lcType = typeof(MegaCrit.Sts2.Core.Context.LocalContext);
                    int hookedGetMe = 0;
                    foreach (MethodInfo gm in lcType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                    {
                        if (gm.Name == "GetMe" && gm.ReturnType == typeof(Player) && gm.GetParameters().Length == 1)
                        {
                            harmony.Patch(gm, new HarmonyMethod(typeof(CombatSolverInsurancePatches), "LocalContextGetMePrefix"), null, null, null);
                            hookedGetMe++;
                        }
                    }
                    if (hookedGetMe > 0)
                    {
                        GD.Print("[AiTeammate][MemPatch] Installed Harmony perspective guard: LocalContext.GetMe overloads=" + hookedGetMe);
                    }
                }
                catch (Exception exGetMe)
                {
                    GD.PrintErr("[AiTeammate][MemPatch] Failed to hook LocalContext.GetMe: " + exGetMe.Message);
                }

                // 8. Directive #5.106: CombatSolver 0.51.4 MadScienceGrowth.CaptureRemainingCapacity calls combat.Players.Single()
                // which throws InvalidOperationException("Sequence contains more than one element") in 2P co-op.
                Type madSciType = csAsm.GetType("CombatSolver.MadScienceGrowth")
                                  ?? AccessTools.TypeByName("CombatSolver.MadScienceGrowth")
                                  ?? FindCombatSolverType(csAsm, "MadScienceGrowth");
                if (madSciType != null)
                {
                    MethodInfo capCapMethod = AccessTools.Method(madSciType, "CaptureRemainingCapacity", new Type[] { typeof(CombatState) })
                                              ?? AccessTools.Method(madSciType, "CaptureRemainingCapacity");
                    if (capCapMethod != null)
                    {
                        harmony.Patch(
                            capCapMethod,
                            new HarmonyMethod(typeof(CombatSolverInsurancePatches), "MadScienceCaptureRemainingCapacityPrefix"),
                            null,
                            null,
                            null);
                        GD.Print("[AiTeammate][MemPatch] Installed Harmony multi-player guard: MadScienceGrowth.CaptureRemainingCapacity");
                    }
                }

                // 9. Directive #5.106: CombatSolver 0.51.4 ModifyBlockMultiplicativeMirrors.HandleMultiplayerScaling throws
                // NotSupportedException("CombatSolver only supports single-player combat, found N players."). Return 1m safely.
                Type mulBlockType = csAsm.GetType("CombatSolver.Engine.InCombat.Mirrors.Hooks.Block.ModifyBlockMultiplicativeMirrors")
                                    ?? AccessTools.TypeByName("CombatSolver.Engine.InCombat.Mirrors.Hooks.Block.ModifyBlockMultiplicativeMirrors");
                if (mulBlockType != null)
                {
                    MethodInfo handleMulMethod = AccessTools.Method(mulBlockType, "HandleMultiplayerScaling");
                    if (handleMulMethod != null)
                    {
                        harmony.Patch(
                            handleMulMethod,
                            new HarmonyMethod(typeof(CombatSolverInsurancePatches), "HandleMultiplayerScalingPrefix"),
                            null,
                            null,
                            null);
                        GD.Print("[AiTeammate][MemPatch] Installed Harmony multi-player guard: ModifyBlockMultiplicativeMirrors.HandleMultiplayerScaling");
                    }
                }

                // 10. Directive #5.107: CombatSolver.SolverController.BeginCombat Finalizer (suppress 2P Single() InvalidOperationException)
                Type solverControllerType = csAsm.GetType("CombatSolver.SolverController")
                                            ?? AccessTools.TypeByName("CombatSolver.SolverController")
                                            ?? FindCombatSolverType(csAsm, "SolverController");
                if (solverControllerType != null)
                {
                    MethodInfo beginCombatMethod = AccessTools.Method(solverControllerType, "BeginCombat", new Type[] { typeof(ICombatState) })
                                                   ?? AccessTools.Method(solverControllerType, "BeginCombat");
                    if (beginCombatMethod != null)
                    {
                        harmony.Patch(
                            beginCombatMethod,
                            null,
                            null,
                            null,
                            new HarmonyMethod(typeof(CombatSolverInsurancePatches), "SolverControllerBeginCombatFinalizer"));
                        GD.Print("[AiTeammate][MemPatch] Installed Harmony insurance guard: SolverController.BeginCombat");
                    }
                }

                // 11. Directive #5.108: Dynamic Harmony Transpilers for CombatSolver 0.51.4 2P adaptation
                CombatSolverHarmony2PAdapter.Apply(harmony, csAsm);
            }
            catch (Exception ex)
            {
                GD.PrintErr("[AiTeammate][MemPatch] Failed to install CombatSolver insurance fallbacks: " + ex.Message);
            }
        }

        private static void PatchCombatSolverAndTurnFlow(Harmony harmony)
        {
            // #5.220: CombatSolver.SolverController reflection and hooking retired; native engine handles all turns.
            HookedCombatSolver = false;
            CombatSolverActuallyPatched = true;
            return;
        }



        private static void PatchFullAutoGuard(Harmony harmony)
        {
            // #5.220: CombatSolver FullAuto guard retired; safe no-op.
            HookedFullAutoGuard = true;
            return;
        }



        private static void PatchRootControlSuppression(Harmony harmony)
        {
            // #5.223: Legacy root control suppression retired.
            HookedRootControl = true;
            if (!HookedGroups.Contains("root-control-suppression")) HookedGroups.Add("root-control-suppression");
        }

        private static void PatchChoiceSuppression(Harmony harmony)
        {



            var cardSelectCmdType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Commands.CardSelectCmd") ?? typeof(CardSelectCmd);

            if (cardSelectCmdType != null)

            {

                var shouldSelectLocal = AccessTools.Method(cardSelectCmdType, "ShouldSelectLocalCard");

                if (shouldSelectLocal != null)

                {

                    harmony.Patch(shouldSelectLocal, null, new HarmonyMethod(typeof(ChoiceSuppressionPatches), "ShouldSelectLocalCardPostfix") { priority = Priority.Last });

                    GD.Print("[AiTeammate] Hooked CardSelectCmd.ShouldSelectLocalCard (Insurance A: force false for P2).");

                }

            }



            var handType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Nodes.Combat.NPlayerHand") ?? typeof(NPlayerHand);

            if (handType != null)

            {

                var selectCardsMethod = AccessTools.Method(handType, "SelectCards");

                if (selectCardsMethod != null)

                {

                    harmony.Patch(selectCardsMethod, new HarmonyMethod(typeof(ChoiceSuppressionPatches), "PlayerHandSelectCardsPrefix"));

                    GD.Print("[AiTeammate] Hooked NPlayerHand.SelectCards (Insurance B: redirect P2 candidate pool to owner's hand).");

                    HookedChoiceCandidatePool = true;

                    if (!HookedGroups.Contains("choice-candidate-pool")) HookedGroups.Add("choice-candidate-pool");

                }

            }



            // Directive #3.9.5: Hook NOverlayStack.Push (Overlay Master Gate)

            var overlayStackType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Nodes.Screens.Overlays.NOverlayStack");

            if (overlayStackType != null)

            {

                var pushMethod = AccessTools.Method(overlayStackType, "Push");

                if (pushMethod != null)

                {

                    harmony.Patch(pushMethod, new HarmonyMethod(typeof(ChoiceSuppressionPatches), "OverlayStackPushPrefix"));

                    GD.Print("[AiTeammate] Hooked NOverlayStack.Push (Overlay Master Gate).");

                }

            }



            HookedChoiceSuppression = true;

            if (!HookedGroups.Contains("choice-suppression")) HookedGroups.Add("choice-suppression");

        }



        private static void PatchDeploymentInputLock(Harmony harmony)

        {

            var handType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Nodes.Combat.NPlayerHand") ?? typeof(NPlayerHand);

            if (handType != null)

            {

                var canPlayMethod = AccessTools.Method(handType, "CanPlayCards");

                if (canPlayMethod != null)

                {

                    harmony.Patch(canPlayMethod, new HarmonyMethod(typeof(UiSuppressionPatches), "CanPlayCardsPrefix"));

                    GD.Print("[AiTeammate] Hooked NPlayerHand.CanPlayCards for deployment input lock.");

                }

                // Directive #5.36 T2.2: Hard gate preventing P2 cards from entering NPlayerHand
                try
                {
                    foreach (var m in AccessTools.GetDeclaredMethods(handType))
                    {
                        if (m.Name == "Add" || m.Name == "AddCardHolder")
                        {
                            harmony.Patch(m, new HarmonyMethod(typeof(CoordinatorPatches), "NPlayerHandAddPrefix"));
                        }
                        else if (m.Name == "RefreshLayout")
                        {
                            harmony.Patch(m, null, null, null, new HarmonyMethod(typeof(CoordinatorPatches), "NPlayerHandRefreshLayoutFinalizer"));
                        }
                    }
                    GD.Print("[AiTeammate][Coord] Hooked NPlayerHand.Add, AddCardHolder & RefreshLayout finalizer.");
                }
                catch (Exception exHand) { GD.PrintErr("[AiTeammate] INIT-FAIL: NPlayerHand.Add hooks: " + exHand.Message); }

                // v2.0-phase2d: Guard HandPosHelper.GetPosition against handSize > 10 ArgumentOutOfRangeException
                // during dead-player hand removal (e.g. Wither.OnTurnEndInHand -> RemoveDeadPlayerCardsFromCombat).
                try
                {
                    var handPosType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Helpers.HandPosHelper");
                    if (handPosType != null)
                    {
                        var getPosMethod = AccessTools.Method(handPosType, "GetPosition", new Type[] { typeof(int), typeof(int) });
                        if (getPosMethod != null)
                        {
                            harmony.Patch(getPosMethod, new HarmonyMethod(typeof(CoordinatorPatches), "HandPosHelperGetPositionPrefix"));
                            GD.Print("[AiTeammate][Coord] Hooked HandPosHelper.GetPosition clamp guard (v2.0-phase2d).");
                        }
                    }
                }
                catch (Exception exHandPos) { GD.PrintErr("[AiTeammate] INIT-FAIL: HandPosHelper.GetPosition hook: " + exHandPos.Message); }

                // Directive #5.42 Task 3: Hook NCardPlayQueue.RemoveCardFromQueueForCancellation
                try
                {
                    var playQueueType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Nodes.Combat.NCardPlayQueue");
                    if (playQueueType != null)
                    {
                        foreach (var m in AccessTools.GetDeclaredMethods(playQueueType))
                        {
                            if (m.Name == "RemoveCardFromQueueForCancellation")
                            {
                                harmony.Patch(m, new HarmonyMethod(typeof(CoordinatorPatches), "RemoveCardFromQueueForCancellationPrefix"));
                            }
                        }
                        GD.Print("[AiTeammate][Coord] Hooked NCardPlayQueue.RemoveCardFromQueueForCancellation (#5.42).");
                    }
                }
                catch (Exception exQueue) { GD.PrintErr("[AiTeammate] INIT-FAIL: NCardPlayQueue hooks: " + exQueue.Message); }

            }



            HookedDeploymentInputLock = true;

            if (!HookedGroups.Contains("deployment-input-lock")) HookedGroups.Add("deployment-input-lock");

        }



        private static void PatchTurnCoordinator(Harmony harmony)

        {

            var onEndedLocally = AccessTools.Method(typeof(CombatManager), "OnEndedTurnLocally");

            if (onEndedLocally != null)

            {

                harmony.Patch(onEndedLocally, 

                    new HarmonyMethod(typeof(CoordinatorPatches), "OnEndedTurnLocallyPrefix"),

                    new HarmonyMethod(typeof(TurnFlowPatches), "OnEndedTurnLocallyPostfix"));

                GD.Print("[AiTeammate][Coord] Hooked CombatManager.OnEndedTurnLocally (Prefix & Postfix).");

            }



            var setupMethod = AccessTools.Method(typeof(CombatManager), "SetupPlayerTurn");

            if (setupMethod != null)

            {

                harmony.Patch(setupMethod, null, new HarmonyMethod(typeof(CoordinatorPatches), "SetupPlayerTurnPostfix"));

                GD.Print("[AiTeammate][Coord] Hooked CombatManager.SetupPlayerTurn.");

            }



            var endCardEffect = AccessTools.Method(typeof(CombatManager), "EndCardOrPotionEffect");

            if (endCardEffect != null)

            {

                harmony.Patch(endCardEffect, null, new HarmonyMethod(typeof(CoordinatorPatches), "EndCardOrPotionEffectPostfix"));

                GD.Print("[AiTeammate][Coord] Hooked CombatManager.EndCardOrPotionEffect.");

            }



            var necType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Nodes.Combat.NEnergyCounter");

            if (necType != null)

            {

                var procMethod = AccessTools.Method(necType, "_Process");

                if (procMethod != null)

                {

                    harmony.Patch(procMethod, null, new HarmonyMethod(typeof(CoordinatorPatches), "EnergyCounterProcessPostfix"));

                    GD.Print("[AiTeammate][Coord] Hooked NEnergyCounter._Process for 500ms watchdog.");

                }

            }



            var sdType = AccessTools.TypeByName("CombatSolver.SolverDispatcher");

            if (sdType != null)

            {

                var procMethod = AccessTools.Method(sdType, "_Process");

                if (procMethod != null)

                {

                    harmony.Patch(procMethod, null, new HarmonyMethod(typeof(CoordinatorPatches), "EnergyCounterProcessPostfix"));

                    GD.Print("[AiTeammate][Coord] Hooked SolverDispatcher._Process.");

                }

            }



            // Directive #5.33: PackChoicePatch scanning removed in favor of CardSelectCmd.FromChooseABundleScreen
            // (Old Task<int> / PrefixIndex scan deprecated and disabled)

            try {
                Type bt = AccessTools.TypeByName("MegaCrit.Sts2.Core.Nodes.Combat.NEndTurnButton");
                bool inputHooked = false;
                if (bt != null) foreach (MethodInfo mm in bt.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)) {
                    string n = mm.Name.ToLowerInvariant();
                    if ((n.IndexOf("press", StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("click", StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("release", StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("refreshenabled", StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("setstate", StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("callreleaselogic", StringComparison.OrdinalIgnoreCase) >= 0) && mm.ReturnType == typeof(void)) {
                        harmony.Patch(mm, new HarmonyMethod(typeof(EndTurnHandlerFallbackPatch), "ButtonPrefix"));
                        GD.Print("[AiTeammate][R1] Hooked end-turn button method " + mm.DeclaringType.FullName + "." + mm.Name);
                    }
                    if (n == "_guiinput" || n == "guiinput" || n == "_input" || n == "_unhandledinput") {
                        harmony.Patch(mm, new HarmonyMethod(typeof(EndTurnR1Telemetry), "InputLayerPrefix"));
                        inputHooked = true;
                        GD.Print("[AiTeammate][R1] Hooked end-turn input layer " + mm.DeclaringType.FullName + "." + mm.Name);
                    }
                }
                if (!inputHooked) GD.Print("[AiTeammate][R1] endturn-input-layer-hook none on NEndTurnButton");
            } catch (Exception ex) { BattleTraceRecorder.SafePrintErr("[AiTeammate][Coord] end-turn handler hook fail-open: " + ex.Message); }

            // Directive #5.34 T0.5: Hook NCardPlayQueue.OnActionEnqueued
            try
            {
                var cpqType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Nodes.Combat.NCardPlayQueue");
                if (cpqType != null)
                {
                    var oae = AccessTools.Method(cpqType, "OnActionEnqueued", new Type[] { typeof(MegaCrit.Sts2.Core.GameActions.GameAction) });
                    if (oae != null)
                    {
                        harmony.Patch(oae,
                            new HarmonyMethod(typeof(CoordinatorPatches), "CardPlayQueueOnActionEnqueuedPrefix"),
                            null, null,
                            new HarmonyMethod(typeof(CoordinatorPatches), "CardPlayQueueOnActionEnqueuedFinalizer"));
                        GD.Print("[AiTeammate][Coord] Hooked NCardPlayQueue.OnActionEnqueued (UI null guard #5.34).");
                    }
                }
            }
            catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: NCardPlayQueue.OnActionEnqueued: " + ex.Message); }

            // Directive #5.34 T0.5: Hook EnqueueAction & EnqueueWithoutSynchronizing for backend confirmation
            try
            {
                var aqsyncType = typeof(MegaCrit.Sts2.Core.GameActions.Multiplayer.ActionQueueSynchronizer);
                var enqAct = AccessTools.Method(aqsyncType, "EnqueueAction", new Type[] { typeof(MegaCrit.Sts2.Core.GameActions.GameAction), typeof(ulong) });
                if (enqAct != null)
                {
                    harmony.Patch(enqAct, null, new HarmonyMethod(typeof(CoordinatorPatches), "BackendEnqueueConfirmedPostfix"));
                    GD.Print("[AiTeammate][Coord] Hooked ActionQueueSynchronizer.EnqueueAction (backend confirmation #5.34).");
                }

                var aqsetType = typeof(MegaCrit.Sts2.Core.GameActions.Multiplayer.ActionQueueSet);
                var enqWithout = AccessTools.Method(aqsetType, "EnqueueWithoutSynchronizing", new Type[] { typeof(MegaCrit.Sts2.Core.GameActions.GameAction) });
                if (enqWithout != null)
                {
                    harmony.Patch(enqWithout, null, new HarmonyMethod(typeof(CoordinatorPatches), "BackendEnqueueConfirmedPostfix"));
                    GD.Print("[AiTeammate][Coord] Hooked ActionQueueSet.EnqueueWithoutSynchronizing (backend confirmation #5.34).");
                }
            }
            catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: BackendEnqueueConfirmed: " + ex.Message); }

            // Directive #5.46: Hook CardCmd.Upgrade for rest upgrade backend confirmation
            try
            {
                var upgradeMethod = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Commands.CardCmd), "Upgrade", new Type[] { typeof(CardModel) });
                if (upgradeMethod != null)
                {
                    harmony.Patch(upgradeMethod, null, new HarmonyMethod(typeof(FlowPatches.CardSelectFromDeckForUpgradePatch), "CardCmdUpgradePostfix"));
                    GD.Print("[AiTeammate][Coord] Hooked CardCmd.Upgrade (rest upgrade confirmation #5.46).");
                }
            }
            catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: CardCmd.Upgrade: " + ex.Message); }

            // Directive #5.69: Hook LocalContext.IsMine(CardModel) to enforce native remote branch for P2 transforms
            try
            {
                var isMineCard = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Context.LocalContext), "IsMine", new Type[] { typeof(CardModel) });
                if (isMineCard != null)
                {
                    harmony.Patch(isMineCard, new HarmonyMethod(typeof(CoordinatorPatches), "LocalContextCardIsMinePrefix"));
                    GD.Print("[AiTeammate][Coord] Hooked LocalContext.IsMine(CardModel) (P2 transform remote branch guard #5.69).");
                }
            }
            catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: LocalContext.IsMine: " + ex.Message); }

            // Directive #5.86 (Task 1A): the #5.69 prefix above is dead (IsMine is 25 bytes and gets
            // inlined), so rewrite the call site inside CardCmd.<Transform>d__13.MoveNext instead.
            try
            {
                var transformStates = new List<Type>();
                Type primaryTransformState = AccessTools.Inner(typeof(CardCmd), "<Transform>d__13");
                if (primaryTransformState != null)
                {
                    transformStates.Add(primaryTransformState);
                }
                else
                {
                    foreach (Type nested in typeof(CardCmd).GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        if (nested.Name.IndexOf("<Transform>d__", StringComparison.Ordinal) != 0) continue;
                        MethodInfo probe = AccessTools.Method(nested, "MoveNext", Type.EmptyTypes);
                        MethodBody probeBody = probe == null ? null : probe.GetMethodBody();
                        byte[] probeIl = probeBody == null ? null : probeBody.GetILAsByteArray();
                        if (probeIl != null && probeIl.Length > 512) transformStates.Add(nested);
                    }
                }
                int patchedStates = 0;
                foreach (Type state in transformStates)
                {
                    MethodInfo moveNext = AccessTools.Method(state, "MoveNext", Type.EmptyTypes);
                    if (moveNext == null) continue;
                    harmony.Patch(moveNext, null, null, new HarmonyMethod(typeof(CoordinatorPatches), "TransformIsMineTranspiler"));
                    patchedStates++;
                    GD.Print("[AiTeammate][Coord] Hooked " + state.FullName + ".MoveNext transpiler (P2 transform UI bypass #5.86).");
                }
                GD.Print("[AiTeammate][Coord] p2-transform-transpiler installed states=" + patchedStates);
            }
            catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: CardCmd.Transform transpiler: " + ex.Message); }

            // Directive #5.34 T1: Hook CardPileCmd.Add overloads and DrawInternal
            try
            {
                foreach (var m in AccessTools.GetDeclaredMethods(typeof(CardPileCmd)))
                {
                    if (m.Name == "Add")
                    {
                        harmony.Patch(m,
                            new HarmonyMethod(typeof(CoordinatorPatches), "CardPileAddPrefix"),
                            null, null,
                            new HarmonyMethod(typeof(CoordinatorPatches), "CardPileAddFinalizer"));
                    }
                }
                GD.Print("[AiTeammate][Coord] Hooked CardPileCmd.Add overloads (P2 hand transition guard #5.34).");

                var drawInt = AccessTools.Method(typeof(CardPileCmd), "DrawInternal");
                if (drawInt != null)
                {
                    harmony.Patch(drawInt,
                        new HarmonyMethod(typeof(CoordinatorPatches), "DrawInternalPrefix"),
                        null, null,
                        new HarmonyMethod(typeof(CoordinatorPatches), "DrawInternalFinalizer"));
                    GD.Print("[AiTeammate][Coord] Hooked CardPileCmd.DrawInternal (P2 draw transition guard #5.34).");
                }
            }
            catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: CardPileCmd hooks: " + ex.Message); }

            // Directive #5.34 T1: Hook LiquidMemories.OnUse and UsePotionAction
            try
            {
                var lmType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Models.Potions.LiquidMemories");
                if (lmType != null)
                {
                    var onUse = AccessTools.Method(lmType, "OnUse");
                    if (onUse != null)
                    {
                        harmony.Patch(onUse,
                            new HarmonyMethod(typeof(CoordinatorPatches), "LiquidMemoriesOnUsePrefix"),
                            null, null,
                            new HarmonyMethod(typeof(CoordinatorPatches), "LiquidMemoriesOnUseFinalizer"));
                        GD.Print("[AiTeammate][Coord] Hooked LiquidMemories.OnUse (potion transition guard #5.34).");
                    }
                }

                var upaType = typeof(MegaCrit.Sts2.Core.GameActions.UsePotionAction);
                var upaExec = AccessTools.Method(upaType, "ExecuteAction");
                if (upaExec != null)
                {
                    harmony.Patch(upaExec,
                        new HarmonyMethod(typeof(CoordinatorPatches), "UsePotionActionPrefix"),
                        null,
                        null,
                        new HarmonyMethod(typeof(CoordinatorPatches), "UsePotionActionFinalizer"));
                    GD.Print("[AiTeammate][Coord] Hooked UsePotionAction.ExecuteAction (Prefix+Finalizer async Task guard #5.34/M2.8).");
                }
            }
            catch (Exception ex) { GD.PrintErr("[AiTeammate] INIT-FAIL: Potion hooks: " + ex.Message); }

            try { var rq=AccessTools.Method(typeof(MegaCrit.Sts2.Core.GameActions.Multiplayer.ActionQueueSynchronizer),"RequestEnqueue",new Type[]{typeof(MegaCrit.Sts2.Core.GameActions.GameAction)}); if(rq!=null){ harmony.Patch(rq,new HarmonyMethod(typeof(ActionQueueOwnerPatch),"Prefix")); GD.Print("[AiTeammate][Coord] Hooked ActionQueueSynchronizer.RequestEnqueue (owner hard gate #5.18)."); } } catch(Exception ex){ GD.PrintErr("[AiTeammate] INIT-FAIL: ActionQueueSynchronizer.RequestEnqueue: "+ex.Message); }
            try
            {
                MethodInfo mWaitResume = AccessTools.Method(typeof(GameAction), "WaitForActionToResumeExecutingAfterPlayerChoice");
                if (mWaitResume != null)
                {
                    harmony.Patch(mWaitResume, new HarmonyMethod(typeof(HybridActionResumeAfterChoicePatch), "WaitForResumePrefix"), null);
                    GD.Print("[AiTeammate][Hybrid] Hooked GameAction.WaitForActionToResumeExecutingAfterPlayerChoice.");
                }
                MethodInfo mResumeAfter = AccessTools.Method(typeof(MegaCrit.Sts2.Core.GameActions.Multiplayer.ActionQueueSynchronizer), "ResumeActionAfterPlayerChoice", new Type[] { typeof(uint) });
                if (mResumeAfter != null)
                {
                    harmony.Patch(mResumeAfter, null, new HarmonyMethod(typeof(HybridActionResumeAfterChoicePatch), "ResumeAfterChoicePostfix"));
                    GD.Print("[AiTeammate][Hybrid] Hooked ActionQueueSynchronizer.ResumeActionAfterPlayerChoice.");
                }
            }
            catch (Exception ex) { BattleTraceRecorder.SafePrintErr("[AiTeammate] INIT-FAIL: HybridActionResumeAfterChoicePatch: " + ex.Message); }

            try
            {
                MethodInfo mGameCtxSig = AccessTools.Method(typeof(MegaCrit.Sts2.Core.GameActions.Multiplayer.GameActionPlayerChoiceContext), "SignalPlayerChoiceEnded");
                if (mGameCtxSig != null)
                {
                    harmony.Patch(mGameCtxSig,
                        new HarmonyMethod(typeof(SignalPlayerChoiceEndedGuardPatch), "GameActionPrefix"),
                        null, null,
                        new HarmonyMethod(typeof(SignalPlayerChoiceEndedGuardPatch), "Finalizer"));
                    GD.Print("[AiTeammate][Coord] Hooked GameActionPlayerChoiceContext.SignalPlayerChoiceEnded (local-duo cross-player P1 resume guard).");
                }
                MethodInfo mHookCtxSig = AccessTools.Method(typeof(MegaCrit.Sts2.Core.GameActions.Multiplayer.HookPlayerChoiceContext), "SignalPlayerChoiceEnded");
                if (mHookCtxSig != null)
                {
                    harmony.Patch(mHookCtxSig,
                        new HarmonyMethod(typeof(SignalPlayerChoiceEndedGuardPatch), "HookPrefix"),
                        null, null,
                        new HarmonyMethod(typeof(SignalPlayerChoiceEndedGuardPatch), "Finalizer"));
                    GD.Print("[AiTeammate][Coord] Hooked HookPlayerChoiceContext.SignalPlayerChoiceEnded (local-duo cross-player P1 resume guard).");
                }
            }
            catch (Exception ex) { BattleTraceRecorder.SafePrintErr("[AiTeammate] INIT-FAIL: SignalPlayerChoiceEndedGuardPatch: " + ex.Message); }

            var setupCombatMethod = AccessTools.Method(typeof(CombatManager), "SetUpCombat");

            if (setupCombatMethod != null)

            {

                harmony.Patch(
                    setupCombatMethod,
                    new HarmonyMethod(typeof(CoordinatorPatches), "SetUpCombatPrefix"),
                    new HarmonyMethod(typeof(CoordinatorPatches), "SetUpCombatPostfix"));

                GD.Print("[AiTeammate][Coord] Hooked CombatManager.SetUpCombat (Prefix + Postfix).");

            }



            // Directive #3.9.1: Hook PlayCardAction to record LastActionExecutedTime

            var playCardActionType = typeof(MegaCrit.Sts2.Core.GameActions.PlayCardAction);

            var execMethod = AccessTools.Method(playCardActionType, "ExecuteAction");

            if (execMethod != null)

            {

                harmony.Patch(execMethod, null, new HarmonyMethod(typeof(CoordinatorPatches), "PlayCardActionPostfix"));

                GD.Print("[AiTeammate][Coord] Hooked PlayCardAction.ExecuteAction.");

            }



            // Directive #3.9.4: Hook EndPlayerTurnAction to intercept and delay P2 end turn (Hold)

            var endTurnActionType = typeof(MegaCrit.Sts2.Core.GameActions.EndPlayerTurnAction);

            var endTurnExecMethod = AccessTools.Method(endTurnActionType, "ExecuteAction");

            if (endTurnExecMethod != null)

            {

                harmony.Patch(endTurnExecMethod,
                    new HarmonyMethod(typeof(CoordinatorPatches), "EndPlayerTurnActionPrefix"),
                    new HarmonyMethod(typeof(CoordinatorPatches), "EndPlayerTurnActionPostfix"));

                GD.Print("[AiTeammate][Coord] Hooked EndPlayerTurnAction.ExecuteAction (Hold).");

            }



            // Directive #5.13 T2: Action execution window nail & attribution guard

            try

            {

                var gameActionType = typeof(MegaCrit.Sts2.Core.GameActions.GameAction);

                var actionExecMethod = AccessTools.Method(gameActionType, "Execute");

                if (actionExecMethod != null)

                {

                    harmony.Patch(actionExecMethod, new HarmonyMethod(typeof(AttributionPatches.ActionExecutionWindowPatch), "Prefix"), new HarmonyMethod(typeof(AttributionPatches.ActionExecutionWindowPatch), "Postfix"));

                    GD.Print("[AiTeammate][Attribution] Patched GameAction.Execute (execution window nail & continue).");

                }



                var actionExecutorType = typeof(MegaCrit.Sts2.Core.GameActions.ActionExecutor);

                var afterFinishedMethod = AccessTools.Method(actionExecutorType, "AfterActionFinished");

                if (afterFinishedMethod != null)

                {

                    harmony.Patch(afterFinishedMethod, null, new HarmonyMethod(typeof(AttributionPatches.ActionExecutionWindowExitPatch), "Postfix"));

                    GD.Print("[AiTeammate][Attribution] Patched ActionExecutor.AfterActionFinished (execution window exit).");

                }



                var pcaType = typeof(MegaCrit.Sts2.Core.GameActions.PlayCardAction);

                var pcaExecMethod = AccessTools.Method(pcaType, "ExecuteAction");

                if (pcaExecMethod != null)

                {

                    harmony.Patch(pcaExecMethod, new HarmonyMethod(typeof(AttributionPatches.PlayCardActionAttributionPatch), "Prefix"), null);

                    GD.Print("[AiTeammate][Attribution] Patched PlayCardAction.ExecuteAction (submission target guard).");

                }

                BattleTraceRecorder.InitPatches(harmony);



                var powerCmdType = typeof(MegaCrit.Sts2.Core.Commands.PowerCmd);

                var powerApplyMethod = AccessTools.Method(powerCmdType, "Apply", new Type[] {

                    typeof(MegaCrit.Sts2.Core.GameActions.Multiplayer.PlayerChoiceContext),

                    typeof(MegaCrit.Sts2.Core.Models.PowerModel),

                    typeof(MegaCrit.Sts2.Core.Entities.Creatures.Creature),

                    typeof(decimal),

                    typeof(MegaCrit.Sts2.Core.Entities.Creatures.Creature),

                    typeof(MegaCrit.Sts2.Core.Models.CardModel),

                    typeof(bool)

                });

                if (powerApplyMethod != null)

                {

                    harmony.Patch(powerApplyMethod, new HarmonyMethod(typeof(AttributionPatches.PowerAttributionPatch), "Prefix"), null);

                    GD.Print("[AiTeammate][Attribution] Patched PowerCmd.Apply (power attribution guard).");

                }



                var creatureCmdType = typeof(MegaCrit.Sts2.Core.Commands.CreatureCmd);

                var gainBlockMethod1 = AccessTools.Method(creatureCmdType, "GainBlock", new Type[] {

                    typeof(MegaCrit.Sts2.Core.Entities.Creatures.Creature),

                    typeof(MegaCrit.Sts2.Core.Localization.DynamicVars.BlockVar),

                    typeof(MegaCrit.Sts2.Core.Entities.Cards.CardPlay),

                    typeof(bool)

                });

                if (gainBlockMethod1 != null)

                {

                    harmony.Patch(gainBlockMethod1, new HarmonyMethod(typeof(AttributionPatches.BlockAttributionPatch), "PrefixBlockVar"), null);

                    GD.Print("[AiTeammate][Attribution] Patched CreatureCmd.GainBlock [BlockVar] (block attribution guard).");

                }



                var gainBlockMethod2 = AccessTools.Method(creatureCmdType, "GainBlock", new Type[] {

                    typeof(MegaCrit.Sts2.Core.Entities.Creatures.Creature),

                    typeof(decimal),

                    typeof(MegaCrit.Sts2.Core.ValueProps.ValueProp),

                    typeof(MegaCrit.Sts2.Core.Entities.Cards.CardPlay),

                    typeof(bool)

                });

                if (gainBlockMethod2 != null)

                {

                    harmony.Patch(gainBlockMethod2, new HarmonyMethod(typeof(AttributionPatches.BlockAttributionPatch), "PrefixDecimal"), null);

                    GD.Print("[AiTeammate][Attribution] Patched CreatureCmd.GainBlock [Decimal] (block attribution guard).");

                }

            }

            catch (Exception ex)

            {

                GD.PrintErr("[AiTeammate] INIT-FAIL: Attribution guard patches: " + ex);

            }



            // Directive #5.0.5 Task 0 (D2) & R2-1: Hook CardPileCmd.GetTweenForCardsChangingPiles with explicit parameter disambiguation

            try

            {

                MethodInfo getTweenMethod = AccessTools.Method(

                    typeof(CardPileCmd),

                    "GetTweenForCardsChangingPiles",

                    new Type[] { typeof(IEnumerable<CardPileAddResult>), typeof(bool) }

                );

                if (getTweenMethod == null)

                {

                    foreach (var m in AccessTools.GetDeclaredMethods(typeof(CardPileCmd)))

                    {

                        if (m.Name == "GetTweenForCardsChangingPiles")

                        {

                            var ps = m.GetParameters();

                            if (ps.Length == 2 && ps[1].ParameterType == typeof(bool))

                            {

                                getTweenMethod = m;

                                break;

                            }

                        }

                    }

                }

                if (getTweenMethod != null)

                {

                    harmony.Patch(getTweenMethod, new HarmonyMethod(typeof(CoordinatorPatches), "GetTweenForCardsChangingPilesPrefix"), null, null, new HarmonyMethod(typeof(CoordinatorPatches), "GetTweenForCardsChangingPilesFinalizer"));

                    GD.Print("[AiTeammate][Coord] Hooked CardPileCmd.GetTweenForCardsChangingPiles (Draw Refresh LocalContext Alignment).");

                }

            }

            catch (Exception ex)

            {

                GD.PrintErr("[AiTeammate] INIT-FAIL: CardPileCmd.GetTweenForCardsChangingPiles: " + ex.Message);

            }

            // v1.5.0 P0: Guard CardPileCmd.CreateCardNodeAndUpdateVisuals against null/disposed NCombatRoom/Ui/CreatureNode/IntentContainer
            try
            {
                MethodInfo createCardNodeMethod = AccessTools.Method(
                    typeof(CardPileCmd),
                    "CreateCardNodeAndUpdateVisuals",
                    new Type[] { typeof(CardModel), typeof(PileType?), typeof(PileType), typeof(bool) }
                );
                if (createCardNodeMethod != null)
                {
                    harmony.Patch(
                        createCardNodeMethod,
                        new HarmonyMethod(typeof(CoordinatorPatches), "CreateCardNodeAndUpdateVisualsPrefix"),
                        null);
                    BattleTraceRecorder.SafePrint("[AiTeammate][Coord] Hooked CardPileCmd.CreateCardNodeAndUpdateVisuals (Headless/Teardown NRE Guard).");
                }
                else
                {
                    BattleTraceRecorder.SafePrintErr("[AiTeammate] INIT-FAIL: CardPileCmd.CreateCardNodeAndUpdateVisuals not found");
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate] INIT-FAIL: CardPileCmd.CreateCardNodeAndUpdateVisuals: " + ex.Message);
            }



            HookedTurnCoordinator = true;

            HookedAutonomousGatekeeper = true;

            if (!HookedGroups.Contains("turn-coordinator")) HookedGroups.Add("turn-coordinator");

            if (!HookedGroups.Contains("autonomous-gatekeeper")) HookedGroups.Add("autonomous-gatekeeper");

        }

    }



    public static class CoordinatorPatches

    {

        public static bool EndPlayerTurnActionPrefix(MegaCrit.Sts2.Core.GameActions.EndPlayerTurnAction __instance, ref Task __result)

        {            if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent()) return true;  // #5.184 P0 / #5.264 singleplayer silence


            try

            {
                if (__instance != null && LocalSquadManager5_209.IsAiBotNetId(__instance.OwnerId))
                {
                    Player botEnd = null;
                    var csEnd = CombatManager.Instance != null ? CombatManager.Instance.DebugOnlyGetState() : null;
                    if (csEnd != null && csEnd.Players != null)
                    {
                        for (int pi = 0; pi < csEnd.Players.Count; pi++)
                        {
                            if (csEnd.Players[pi] != null && csEnd.Players[pi].NetId == __instance.OwnerId) { botEnd = csEnd.Players[pi]; break; }
                        }
                    }
                    if (botEnd == null) botEnd = FlowCoordinator.GetPlayer2();
                    string phaseBefore = TurnCoordinator.GetCurrentCombatPhaseString();
                    bool readyBefore = TurnCoordinator.GetPlayerReadyToEndTurn(botEnd);
                    GD.Print(string.Format("[AiTeammate][Coord] native-phase-before-endturn phase={0} owner=P{1} p2Ready={2}", phaseBefore, __instance.OwnerId, readyBefore));

                    // Directive #5.48 Priority 1 & #5.57: Pass __instance so gate excludes it from in-flight check
                    if (!HeadlessClimbRuntime.IsHeadlessActive && botEnd != null && !TurnCoordinator.CheckP2EndTurnGate(botEnd, "EndPlayerTurnAction.ExecuteAction", __instance))
                    {
                        // Directive #5.332 (C-1): Roll back this bot's end-turn ledger so it can retry cleanly.
                        TurnCoordinator.ClearPerBotEndTurnStateForBot(botEnd.NetId, "endturn-exec-gate-rejected");
                        __result = Task.CompletedTask;
                        return false;
                    }
                }

                // #5.26: keep the solver's empty-plan EndPlayerTurnAction behind
                // the one-shot retry/fallback, but never block the same turn forever.
                if (!HeadlessClimbRuntime.IsHeadlessActive &&
                    !TurnCoordinator.ShouldUseMultiBotSerialEngine() &&
                    __instance != null && __instance.OwnerId == TurnCoordinator.GetPlayer2NetId() &&
                    TurnCoordinator.P2FallbackActionEnqueuedThisTurn && !TurnCoordinator.P2FallbackActionExecutedThisTurn)
                {
                    if (!TurnCoordinator.P2FallbackEndTurnBlockUsedThisTurn)
                    {
                        TurnCoordinator.P2FallbackEndTurnBlockUsedThisTurn = true;
                        __result = Task.CompletedTask;
                        GD.Print("[AiTeammate][Coord] p2-end-turn-blocked reason=fallback-pending-once turn=" + TurnCoordinator.TurnNumber);
                        return false;
                    }
                    TurnCoordinator.P2TurnEndReason = "fallback-not-executed-fail-open";
                    TurnCoordinator.P2ZeroActionProtectionFinalizedThisTurn = true;
                    GD.PrintErr("[AiTeammate][Coord] p2-end-turn-fail-open reason=fallback-not-executed-after-one-block turn=" + TurnCoordinator.TurnNumber);
                }

                if (!HeadlessClimbRuntime.IsHeadlessActive &&
                    !TurnCoordinator.ShouldUseMultiBotSerialEngine() &&
                    __instance != null && __instance.OwnerId == TurnCoordinator.GetPlayer2NetId() &&
                    !TurnCoordinator.P2ZeroActionProtectionFinalizedThisTurn && TurnCoordinator.P2PlayedCardsThisTurn == 0)
                {
                    Player p2ForGuard = FlowCoordinator.GetPlayer2();
                    int knownActionCount = TurnCoordinator.P2DeployStartActionCountThisTurn >= 0 ? TurnCoordinator.P2DeployStartActionCountThisTurn :
                        (TurnCoordinator.P2FullAutoActionCountThisTurn >= 0 ? TurnCoordinator.P2FullAutoActionCountThisTurn : TurnCoordinator.P2SolverActionCountThisTurn);
                    bool hasAttack;
                    bool hasPlayable = TurnCoordinator.P2HasUsableCard(p2ForGuard, out hasAttack);
                    int energy = p2ForGuard != null && p2ForGuard.PlayerCombatState != null ? p2ForGuard.PlayerCombatState.Energy : 0;
                    if (energy <= 0 || !hasPlayable)
                    {
                        TurnCoordinator.P2TurnEndReason = energy <= 0 ? "zero-energy" : "no-playable-card";
                        TurnCoordinator.P2ZeroActionProtectionFinalizedThisTurn = true;
                        GD.Print("[AiTeammate][Coord] p2-zero-action-legal turn=" + TurnCoordinator.TurnNumber + " reason=" + TurnCoordinator.P2TurnEndReason + " energy=" + energy);
                    }
                    else if (knownActionCount == 0)
                    {
                        if (!TurnCoordinator.P2ZeroActionRetryUsedThisTurn)
                        {
                            TurnCoordinator.P2ZeroActionRetryUsedThisTurn = true;
                            TurnCoordinator.HasRetriedEmptyPlanThisTurn = true;
                            TurnCoordinator.P2TurnEndReason = "zero-action-retry";
                            TurnCoordinator.RequestRecalculation(CombatManager.Instance != null ? CombatManager.Instance.DebugOnlyGetState() : null, "empty-plan-retry");
                            __result = Task.CompletedTask;
                            GD.Print("[AiTeammate][Coord] p2-end-turn-blocked reason=zero-action-retry turn=" + TurnCoordinator.TurnNumber + " known-action-count=0");
                            return false;
                        }
                        if (p2ForGuard != null && TurnCoordinator.TryFallbackGreedy(p2ForGuard))
                        {
                            TurnCoordinator.P2TurnEndReason = "fallback-greedy";
                            __result = Task.CompletedTask;
                            GD.Print("[AiTeammate][Coord] p2-end-turn-blocked reason=fallback-enqueued turn=" + TurnCoordinator.TurnNumber);
                            return false;
                        }
                        TurnCoordinator.P2TurnEndReason = "fallback-failed-fail-open";
                        TurnCoordinator.P2ZeroActionProtectionFinalizedThisTurn = true;
                        GD.PrintErr("[AiTeammate][Coord] p2-zero-action-protection-failed turn=" + TurnCoordinator.TurnNumber + " fail-open=true");
                    }
                }

                // Directive #4.0: Hold switch gate - if Hold is disabled, pass through directly (直通)
                // Directive #5.332 (C-3): Legacy single-bot Hold gate does not apply to multi-bot serial engine.
                if (!TurnCoordinator.HoldEnabled || TurnCoordinator.ShouldUseMultiBotSerialEngine()) return true;

                if (!TurnCoordinator.IsInCombat()) return true;



                var cm = CombatManager.Instance;

                if (cm == null) return true;

                var state = cm.DebugOnlyGetState();

                if (state == null || state.Players == null || state.Players.Count < 2) return true;



                var player1 = state.Players[0];

                var player2 = state.Players[state.Players.Count - 1];

                if (player1 == null || player2 == null) return true;

                if (player1.Creature == null || !player1.Creature.IsAlive) return true;



                // Check if action belongs to player2

                ulong ownerId = 0;

                try { ownerId = __instance.OwnerId; } catch { }

                if (ownerId != player2.NetId)

                {

                    return true;

                }



                // If Hold is already released this turn, allow it to execute!

                if (TurnCoordinator.HasReleasedHoldThisTurn)

                {

                    return true;

                }



                // Check if condition 3 is already met: P2 has no payable playable cards AND no recalculation in flight

                bool isRecalcInFlight = (TurnCoordinator.RecalcRequestedThisTurn && !TurnCoordinator.RecalcSucceeded);

                if (!isRecalcInFlight && !TurnCoordinator.HasPlayableCards(player2))

                {

                    TurnCoordinator.HasReleasedHoldThisTurn = true;

                    TurnCoordinator.HoldActive = false;

                    GD.Print("[AiTeammate][Coord] hold-release reason=no-playable-cards");

                    return true;

                }



                // Otherwise, enter Hold!

                if (!TurnCoordinator.PendingP2EndTurn)

                {

                    TurnCoordinator.PendingP2EndTurn = true;

                    TurnCoordinator.HoldActive = true;

                    TurnCoordinator.HoldStartTime = DateTime.UtcNow;

                    GD.Print("[AiTeammate][Coord] hold-begin");

                }



                __result = Task.CompletedTask;

                return false;

            }

            catch (Exception ex)

            {

                GD.PrintErr("[AiTeammate][Coord] EndPlayerTurnActionPrefix fail-open exception: " + ex);

                return true;

            }

        }

        // Directive #5.48 Priority 1 & #5.55 T2 & #5.57: Only confirm EndTurn when real ready/phase state changes; single controlled retry on cancel ONLY (phase unchanged strictly blocked)
        public static void EndPlayerTurnActionPostfix(MegaCrit.Sts2.Core.GameActions.EndPlayerTurnAction __instance)
        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

            try
            {
                Player p2 = FlowCoordinator.GetPlayer2();
                if (__instance != null)
                {
                    // #5.213: the action's owner is the authority. In 4P, Player 2 is only the
                    // first bot; Bot 3 / Bot 4 EndTurn actions used to be dropped by this postfix.
                    ulong ownerId = __instance.OwnerId;
                    if (ownerId == 0UL && p2 != null) ownerId = p2.NetId;
                    bool managedOwner = TurnCoordinator.IsManagedBotNetId(ownerId) || (p2 != null && ownerId == p2.NetId);
                    if (managedOwner)
                    {
                        Player ownerPlayer = p2;
                        var cs = CombatManager.Instance != null ? CombatManager.Instance.DebugOnlyGetState() : null;
                        if (cs != null && cs.Players != null)
                        {
                            for (int pi = 0; pi < cs.Players.Count; pi++)
                            {
                                if (cs.Players[pi] != null && cs.Players[pi].NetId == ownerId) { ownerPlayer = cs.Players[pi]; break; }
                            }
                        }
                        int currentTurn = TurnCoordinator.TurnNumber;
                        TurnCoordinator.MarkP2EndTurnSeenForRound(ownerId, currentTurn);
                        GD.Print(string.Format("[AiTeammate][Coord] p2-end-turn-seen turn={0} owner=P{1}", currentTurn, ownerId));
                        try { BattleTraceRecorder.OnEndTurn(BattleTraceRecorder.ResolveTraceActorByNetId(ownerId, cs, "P2"), currentTurn); } catch { }

                        string phaseAfter = TurnCoordinator.GetCurrentCombatPhaseString();
                        bool readyAfter = TurnCoordinator.GetPlayerReadyToEndTurn(ownerPlayer);
                        GD.Print(string.Format("[AiTeammate][Coord] native-phase-after-endturn phase={0} owner=P{1} p2Ready={2}", phaseAfter, ownerId, readyAfter));

                        bool isCanceled = __instance.State == MegaCrit.Sts2.Core.Entities.Actions.GameActionState.Canceled || (__instance.CompletionTask != null && __instance.CompletionTask.IsCanceled);
                        if (isCanceled)
                        {
                            GD.Print(string.Format("[AiTeammate][Coord] p2-end-turn-action-canceled turn={0} owner=P{1}", currentTurn, ownerId));
                            TurnCoordinator.TryRetryP2EndTurn(ownerPlayer, "canceled");
                            return;
                        }

                        var cm = CombatManager.Instance;
                        bool ready = cm != null && cm.IsPlayerReadyToEndTurn(ownerPlayer);
                        bool phaseChanged = !TurnCoordinator.IsPlayPhase();
                        if (ready || phaseChanged)
                        {
                            TurnCoordinator.MarkP2TurnConfirmedForRound(ownerId, currentTurn);
                            GD.Print(string.Format("[AiTeammate][Coord] endturn-confirmed turn={0} owner=P{1} ready={2} phaseChanged={3}",
                                currentTurn, ownerId, ready, phaseChanged));
                            // Directive #5.86 (Task 1B): a confirmed P2 end turn retires any pending
                            // recovery flag; otherwise solverRecalculating stayed True after P2 was done.
                            TurnCoordinator.PlanEmptyRecoveryInProgress = false;
                            TurnCoordinator.RecalcSucceeded = true;
                            GD.Print(string.Format("[AiTeammate][Coord] p2-turn-settled recalc-cleared turn={0} owner=P{1} solverRecalculating=false", currentTurn, ownerId));
                            if (CoopValueSampleExporter6_0.IsEnabled)
                            {
                                try
                                {
                                    CoopValueSampleExporter6_0.OnActorTurnEnd(cs, ownerPlayer, currentTurn);
                                }
                                catch (Exception expEx)
                                {
                                    BattleTraceRecorder.SafePrintErr("[AiTeammate][SampleExp] EndPlayerTurnActionPostfix error: " + expEx.Message);
                                }
                            }
                        }
                        else
                        {
                            int capturedTurn = currentTurn;
                            ulong capturedOwner = ownerId;
                            Callable.From(delegate {
                                try
                                {
                                    int deferredTurn = TurnCoordinator.TurnNumber;
                                    if (deferredTurn != capturedTurn)
                                    {
                                        // Turn advanced in the meantime
                                        return;
                                    }
                                    var cm2 = CombatManager.Instance;
                                    Player ownerRef = null;
                                    var cs2 = cm2 != null ? cm2.DebugOnlyGetState() : null;
                                    if (cs2 != null && cs2.Players != null)
                                    {
                                        for (int pi = 0; pi < cs2.Players.Count; pi++)
                                        {
                                            if (cs2.Players[pi] != null && cs2.Players[pi].NetId == capturedOwner) { ownerRef = cs2.Players[pi]; break; }
                                        }
                                    }
                                    bool ready2 = cm2 != null && ownerRef != null && cm2.IsPlayerReadyToEndTurn(ownerRef);
                                    bool phaseChanged2 = !TurnCoordinator.IsPlayPhase();
                                    if ((ready2 || phaseChanged2) && !TurnCoordinator.IsP2TurnConfirmedForRound(capturedOwner, capturedTurn))
                                    {
                                        TurnCoordinator.MarkP2TurnConfirmedForRound(capturedOwner, capturedTurn);
                                        GD.Print(string.Format("[AiTeammate][Coord] endturn-confirmed turn={0} owner=P{1} ready={2} phaseChanged={3} deferred=true",
                                            capturedTurn, capturedOwner, ready2, phaseChanged2));
                                    }
                                    else if (!TurnCoordinator.IsP2TurnConfirmedForRound(capturedOwner, capturedTurn))
                                    {
                                        // Directive #5.57: phase-unchanged alone is strictly PROHIBITED as a retry reason!
                                        GD.Print(string.Format("[AiTeammate][Coord] endturn-retry-blocked-reason reason=phase-unchanged-not-allowed owner=P{0}", capturedOwner));
                                    }
                                }
                                catch (Exception exDef)
                                {
                                    GD.PrintErr("[AiTeammate][Coord] EndPlayerTurnActionPostfix deferred check exception: " + exDef);
                                }
                            }).CallDeferred();
                        }

                        // Directive #5.57: Decouple P1 UI restoration from EndTurn action.
                        // A bot ending turn must wait for and confirm native next phase signal before executing P1 UI restoration.
                        TurnCoordinator.P1RestorePendingForPhaseAdvance = true;
                    }
                }
            }
            catch (Exception ex) { GD.PrintErr("[AiTeammate][Coord] p2 summary on end-turn action failed: " + ex.Message); }
        }



        public static void PlayCardActionPostfix(MegaCrit.Sts2.Core.GameActions.PlayCardAction __instance)
        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

            TurnCoordinator.LastActionExecutedTime = DateTime.UtcNow;
            TurnCoordinator.HasExecutedActionInDeployment = true;
            AiTeammateUiToggleOverlay.MarkSearchTreeDirty();
            try
            {
                if (__instance == null) return;
                bool isP2 = false;
                try { isP2 = __instance.OwnerId == TurnCoordinator.GetPlayer2NetId(); } catch { }
                if (!isP2)
                {
                    foreach (string member in new string[] { "Player", "Owner", "ActionOwner" })
                    {
                        object value = TurnCoordinator.GetMemberValue(__instance, member);
                        Player owner = value as Player;
                        if (owner != null && TurnCoordinator.IsPlayer2(owner)) { isP2 = true; break; }
                    }
                }
                if (!isP2 && TurnCoordinator.IsDeploying)
                {
                    GD.PrintErr("[AiTeammate][Coord] p2-play-count-owner-unresolved action-owner=" + __instance.OwnerId + "; count not attributed");
                }
                if (isP2)
                {
                    string cId = __instance.CardModelId != null ? __instance.CardModelId.ToString() : "unknown";
                    // Directive #5.48 Priority 5: Distinguish enqueued, executing, settled, canceled, and failed
                    bool isCanceled = __instance.State == MegaCrit.Sts2.Core.Entities.Actions.GameActionState.Canceled || (__instance.CompletionTask != null && __instance.CompletionTask.IsCanceled);
                    bool isFaulted = __instance.CompletionTask != null && __instance.CompletionTask.IsFaulted;

                    if (isCanceled)
                    {
                        GD.Print(string.Format("[AiTeammate][Coord] p2-card-action-canceled actionId={0} card={1} owner=P2 reason=action-state-canceled", __instance.Id, cId));
                        // Directive #5.49: Clean pending fallback / recovery state on canceled card action
                        if (TurnCoordinator.P2FallbackActionPendingThisTurn)
                        {
                            TurnCoordinator.P2FallbackActionPendingThisTurn = false;
                            TurnCoordinator.PlanEmptyRecoveryInProgress = false;
                            ulong p2NetId = TurnCoordinator.GetPlayer2NetId();
                            int remainingQueue = TurnCoordinator.GetP2QueuePlayCardCount(p2NetId);
                            if (remainingQueue == 0)
                            {
                                TurnCoordinator.EnqueueP2EndTurn(FlowCoordinator.GetPlayer2());
                            }
                        }
                        return;
                    }
                    if (isFaulted)
                    {
                        string faultMsg = __instance.Exception != null ? __instance.Exception.Message : "task-faulted";
                        GD.PrintErr(string.Format("[AiTeammate][Coord] p2-card-action-failed actionId={0} card={1} owner=P2 reason={2}", __instance.Id, cId, faultMsg));
                        // Directive #5.49: Clean pending fallback / recovery state on faulted card action
                        if (TurnCoordinator.P2FallbackActionPendingThisTurn)
                        {
                            TurnCoordinator.P2FallbackActionPendingThisTurn = false;
                            TurnCoordinator.PlanEmptyRecoveryInProgress = false;
                            ulong p2NetId = TurnCoordinator.GetPlayer2NetId();
                            int remainingQueue = TurnCoordinator.GetP2QueuePlayCardCount(p2NetId);
                            if (remainingQueue == 0)
                            {
                                TurnCoordinator.EnqueueP2EndTurn(FlowCoordinator.GetPlayer2());
                            }
                        }
                        return;
                    }

                    TurnCoordinator.P2PlayedCardsThisTurn++;
                    TurnCoordinator.P2ExecutedCardActionsThisTurn++;
                    int actionTurn = TurnCoordinator.P2TelemetryTurn > 0 ? TurnCoordinator.P2TelemetryTurn : TurnCoordinator.TurnNumber;
                    TurnCoordinator.P2PlayedCardsByTurn[actionTurn] = TurnCoordinator.P2PlayedCardsThisTurn;

                    if (TurnCoordinator.PendingPotionContinuation || (!TurnCoordinator.PotionContinuationExecutedPlayThisTurn && TurnCoordinator.HasTriggeredPotionContinuationThisTurn))
                    {
                        TurnCoordinator.PotionContinuationExecutedPlayThisTurn = true;
                        TurnCoordinator.PendingPotionContinuation = false;
                        cId = __instance != null ? __instance.CardModelId.ToString() : "unknown";
                        GD.Print(string.Format("[AiTeammate][Coord] p2-continuation-play-executed owner=P2 card={0}", cId));
                    }
                    if (TurnCoordinator.P2FallbackActionPendingThisTurn)
                    {
                        TurnCoordinator.P2FallbackActionExecutedThisTurn = true;
                        TurnCoordinator.P2FallbackGreedyUsedThisTurn = true;
                        string cIdFallback = __instance != null ? __instance.CardModelId.ToString() : "unknown";
                        GD.Print(string.Format("[AiTeammate][Coord] p2-fallback-played turn={0} card={1}", TurnCoordinator.TurnNumber, cIdFallback));
                        GD.Print(string.Format("[AiTeammate][Coord] p2-plan-empty-fallback-executed turn={0} card={1}", TurnCoordinator.TurnNumber, cIdFallback));

                        Player p2Now = FlowCoordinator.GetPlayer2();
                        int queued = TurnCoordinator.GetP2QueuePlayCardCount(p2Now != null ? p2Now.NetId : 0);

                        if (queued > 0)
                        {
                            TurnCoordinator.P2FallbackActionPendingThisTurn = true;
                        }
                        else
                        {
                            TurnCoordinator.P2FallbackActionPendingThisTurn = false;

                            int remEnergy = (p2Now != null && p2Now.PlayerCombatState != null) ? p2Now.PlayerCombatState.Energy : 0;
                            bool hasAtkNow;
                            bool hasUsableNow = (p2Now != null) && TurnCoordinator.P2HasUsableCard(p2Now, out hasAtkNow);

                            if (remEnergy > 0 && hasUsableNow && !TurnCoordinator.P2PostFallbackGreedyContinuationUsedThisTurn && !TurnCoordinator.IsPlayer2ActionInFlight())
                            {
                                TurnCoordinator.P2PostFallbackGreedyContinuationUsedThisTurn = true;
                                GD.Print(string.Format("[AiTeammate][Coord] p2-plan-empty-greedy-continuation turn={0} energy={1}", TurnCoordinator.TurnNumber, remEnergy));
                                TurnCoordinator.TryFallbackGreedy(p2Now, true);
                            }
                            else
                            {
                                TurnCoordinator.P2FallbackExhaustedThisTurn = true;
                                TurnCoordinator.LogFallbackExhaustedSet("post-fallback-budget-finish");
                                TurnCoordinator.PlanEmptyRecoveryInProgress = false;
                                GD.Print(string.Format("[AiTeammate][Coord] p2-plan-empty-fallback-exhausted turn={0}", TurnCoordinator.TurnNumber));
                                TurnCoordinator.EnqueueP2EndTurnAfterFallback(p2Now);
                            }

                            TurnCoordinator.P2ZeroActionProtectionFinalizedThisTurn = true;
                            TurnCoordinator.LogP2TurnSummary("fallback-greedy-executed");
                        }
                    }
                    GD.Print("[AiTeammate][Coord] p2-play-executed count=" + TurnCoordinator.P2PlayedCardsThisTurn);
                    TurnCoordinator.MarkPlayerHandVisualsDirty();
                }
                else
                {
                    bool p1Canceled = __instance.State == MegaCrit.Sts2.Core.Entities.Actions.GameActionState.Canceled
                        || (__instance.CompletionTask != null && __instance.CompletionTask.IsCanceled);
                    bool p1Faulted = __instance.CompletionTask != null && __instance.CompletionTask.IsFaulted;
                    if (!p1Canceled && !p1Faulted)
                    {
                        bool isManagedBotPlay = false;
                        try { isManagedBotPlay = LocalSquadManager5_209.IsAiBotNetId(__instance.OwnerId); } catch { }
                        if (isManagedBotPlay)
                        {
                            TurnCoordinator.MarkPlayerHandVisualsDirty();
                        }
                        else
                        {
                            // Directive #5.237 Task 3.2: immediately invalidate bot cached combat plans when human P1 plays
                            // a card (e.g. applying Weak/Vulnerable/Strength debuff), forcing P2 to replan with updated intent damage.
                            LocalDuoHost.InvalidateBotCombatPlans("p1-card-executed");
                        }
                    }
                }
            }
            catch (Exception ex) { GD.PrintErr("[AiTeammate][Coord] p2-play-count failed: " + ex.Message); }

        }



        public static void CombatSolverOverlayVisibilityPostfix()
        {
        }

        public static void SetUpCombatPrefix()
        {            if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent()) return;  // #5.184 P0 / #5.264 singleplayer silence

            try
            {
                FlowCoordinator.DeduplicatePlayerRelicReferences(FlowCoordinator.GetRunState(), "SetUpCombatPrefix");
            }
            catch { }
        }

        public static void SetUpCombatPostfix()
        {
            // #5.185 Task 2: pure trace lifecycle runs BEFORE the #5.184 zero-intrusion guard.
            // It only reads DebugOnlyGetState() and writes the JSONL buffer; no identity,
            // control, choice, action-queue or UI mutation is allowed in remote multiplayer.
            try
            {
                if (ObserverMode.IsObserverOnlyActive())
                {
                    var traceCs = CombatManager.Instance != null ? CombatManager.Instance.DebugOnlyGetState() : null;
                    BattleTraceRecorder.StartBattle(traceCs);
                }
            }
            catch { }
            if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent()) return;  // #5.184 P0 / #5.264 singleplayer silence

            try
            {
                FlowCoordinator.DeduplicatePlayerRelicReferences(FlowCoordinator.GetRunState(), "SetUpCombatPostfix");
            }
            catch { }

            try

            {

                ModEntry.EnsureCombatSolverPatched();

                ModEntry.LoadSettings();

                TurnCoordinator.P2PendingChoiceCount = 0;
                TurnCoordinator.P2SummaryLoggedTurn = -1;
                TurnCoordinator.ResetP1RestoreState();
                TurnCoordinator.ResetState("SetUpCombat");
                TurnCoordinator.CurrentExecutingActionOwnerNetId = 0;
                TurnCoordinator.CurrentExecutingActionInstance = null;

                TurnCoordinator.IsPreCombatOrLoading = true;

                TurnCoordinator.TurnStartTime = DateTime.MinValue;

                TurnCoordinator.StallRecalcTriggered = false;

                TurnCoordinator.StallRecalcTime = DateTime.MinValue;

                TurnCoordinator.StallForceEndTurnTriggered = false;

                TurnCoordinator.LeakStackDumpCount = 0;

                TurnCoordinator.FullAutoDisabledDumpCount = 0;

                TurnCoordinator.EnsureFullAutoEnabled();

                SwitchSourceAuditor.ResetForCombat();

                // Directive #5.58-B Task 3: Combat entry observation & safe calibration (no blind UI rebuild)
                ulong p1Id = TurnCoordinator.GetPlayer1NetId();
                ulong localId = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0;
                GD.Print(string.Format("[AiTeammate][Coord] combat-start-controller-assert p1={0} local={1} source=SetUpCombat", p1Id, localId));

                // Directive #5.92 T3: second archiving trigger.
                TurnCoordinator.ArchiveCombatSolverLogs();
                TurnCoordinator.NotifyCombatStartForLogArchive();

                if (TurnCoordinator.FixedP1CombatControl && p1Id != 0)
                {
                    if (localId != p1Id)
                    {
                        if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = p1Id; }
                    }
                }

                GD.Print("[AiTeammate][Coord] CombatManager.SetUpCombat: reset LeakStackDumpCount = 0, FullAutoDisabledDumpCount = 0, unknown switch source tracker, and enforced FullAutoEnabled=true.");

                // #5.185: in observer mode StartBattle already ran (read-only) before the guard.
                // Non-observer behaviour is unchanged: the battle trace starts here as before.
                if (!ObserverMode.IsObserverOnlyActive())
                {
                    try
                    {
                        var cs = CombatManager.Instance != null ? CombatManager.Instance.DebugOnlyGetState() : null;
                        BattleTraceRecorder.StartBattle(cs);
                    }
                    catch { }
                }

            }

            catch (Exception ex)

            {

                GD.PrintErr("[AiTeammate][Coord] SetUpCombatPostfix error: " + ex);

            }

        }



        public static void OnEndedTurnLocallyPrefix()
        {
            // #5.185 Task 2: read-only end-turn trace BEFORE the zero-intrusion guard. Resolve
            // the real ending player slot (1..4P) instead of hardcoding "P1" in ObserverMode.
            try
            {
                if (ObserverMode.IsObserverOnlyActive())
                {
                    var traceCs = CombatManager.Instance != null ? CombatManager.Instance.DebugOnlyGetState() : null;
                    ulong traceOwner = TurnCoordinator.ResolveEndedTurnOwner();
                    if (traceOwner == 0 && LocalContext.NetId.HasValue) traceOwner = LocalContext.NetId.Value;
                    string traceActor = BattleTraceRecorder.ResolveTraceActorByNetId(traceOwner, traceCs, "P1");
                    BattleTraceRecorder.OnEndTurn(traceActor, TurnCoordinator.TurnNumber);
                }
            }
            catch { }
            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion


            try
            {
                ulong endedOwner = TurnCoordinator.ResolveEndedTurnOwner();
                ulong p1Id = TurnCoordinator.GetPlayer1NetId();
                bool isBotEnded = LocalSquadManager5_209.IsAiBotNetId(endedOwner);
                string ownerLabel = isBotEnded ? ("P" + endedOwner) : (endedOwner == p1Id && p1Id != 0 ? "P1" : "unknown");
                GD.Print("[AiTeammate][Coord] OnEndedTurnLocallyPrefix owner=" + ownerLabel +
                    " ownerId=" + endedOwner + " scopeDepth=" + TurnCoordinator.P2ActionSenderScopeDepth);
                if (isBotEnded)
                {
                    return;
                }

                try { BattleTraceRecorder.OnEndTurn("P1", TurnCoordinator.TurnNumber); } catch { }
                if (CoopValueSampleExporter6_0.IsEnabled)
                {
                    try
                    {
                        var expCs = CombatManager.Instance != null ? CombatManager.Instance.DebugOnlyGetState() : null;
                        if (expCs != null && expCs.Players != null && expCs.Players.Count >= 2)
                        {
                            Player p1Ref = FlowCoordinator.GetPlayer1();
                            if (p1Ref == null) p1Ref = expCs.Players[0];
                            CoopValueSampleExporter6_0.OnActorTurnEnd(expCs, p1Ref, TurnCoordinator.TurnNumber);
                        }
                    }
                    catch (Exception expEx)
                    {
                        BattleTraceRecorder.SafePrintErr("[AiTeammate][SampleExp] OnEndedTurnLocallyPrefix error: " + expEx.Message);
                    }
                }

                if (TurnCoordinator.IsWaiting)

                {

                    TurnCoordinator.ReleaseWait("p1-end-turn");

                }

                if (TurnCoordinator.HoldActive && !TurnCoordinator.HasReleasedHoldThisTurn)

                {

                    TurnCoordinator.ReleaseHold("p1-end-turn");

                }

            }

            catch (Exception ex)

            {

                GD.PrintErr("[AiTeammate][Coord] OnEndedTurnLocallyPrefix error: " + ex);

            }

        }



        public static void SetupPlayerTurnPostfix()
        {
            // #5.185 Task 2: read-only battle/turn trace BEFORE the #5.184 guard so remote
            // co-op keeps emitting battle-*.jsonl. No state/UI/choice mutation here.
            try
            {
                if (ObserverMode.IsObserverOnlyActive())
                {
                    var traceCs = CombatManager.Instance != null ? CombatManager.Instance.DebugOnlyGetState() : null;
                    if (!BattleTraceRecorder.IsRecording) BattleTraceRecorder.StartBattle(traceCs);
                    ulong traceOwner = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0UL;
                    string traceActor = BattleTraceRecorder.ResolveTraceActorByNetId(traceOwner, traceCs, "P1");
                    BattleTraceRecorder.OnTurnStart(traceActor, TurnCoordinator.TurnNumber, traceCs);
                }
            }
            catch { }
            if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent()) return;  // #5.184 P0 / #5.264 singleplayer silence

            AiTeammateUiToggleOverlay.MarkSearchTreeDirty();
            try

            {
                // Directive #5.57: Diagnostic player turn start tracking & pending P1 UI restore
                var csSetup = CombatManager.Instance != null ? CombatManager.Instance.DebugOnlyGetState() : null;
                if (!BattleTraceRecorder.IsRecording)
                {
                    try { BattleTraceRecorder.StartBattle(csSetup); } catch { }
                }
                if (csSetup != null && csSetup.Players != null)
                {
                    foreach (var p in csSetup.Players)
                    {
                        if (p != null)
                        {
                            GD.Print(string.Format("[AiTeammate][Coord] player-turn-start-owner owner={0}", p.NetId));
                        }
                    }
                }

                if (TurnCoordinator.P1RestorePendingForPhaseAdvance)
                {
                    TurnCoordinator.P1RestorePendingForPhaseAdvance = false;
                    TurnCoordinator.ExecuteFixedP1UiRestore(TurnCoordinator.GetCurrentCombatPhaseString(), "setup-player-turn");
                }

                ModEntry.EnsureCombatSolverPatched();

                TurnCoordinator.IsPreCombatOrLoading = false;

                // Directive #5.170 Task 1.3: ResetState (not ResetTurnState) so the terminal-combat
                // latch is cleared on every new player turn. ResetTurnState alone left
                // IsTerminalCombatFinalized=true across Turn 9, which deadlocked every P2 play.
                TurnCoordinator.ResetState("SetupPlayerTurn");
                LocalDuoHost.NotifyPlayerTurnStarted();

                // #5.26 + #5.213: capture the baseline for EVERY managed bot after the generic
                // reset. Previously only Players[Count-1] (i.e. Bot 4 in 4P) got a baseline and
                // its owner overwrote the single P2 telemetry slot, so Bot 2/3 looked "settled"
                // before they had acted. Iterate all managed bots in ascending NetId order.
                var telemetryState = CombatManager.Instance != null ? CombatManager.Instance.DebugOnlyGetState() : null;
                if (telemetryState != null && telemetryState.Players != null && telemetryState.Players.Count > 1)
                {
                    var telemetryBots = new List<Player>();
                    for (int ti = 0; ti < telemetryState.Players.Count; ti++)
                    {
                        Player candidate = telemetryState.Players[ti];
                        if (candidate != null && TurnCoordinator.IsManagedBotNetId(candidate.NetId)) telemetryBots.Add(candidate);
                    }
                    if (telemetryBots.Count == 0)
                    {
                        Player fallbackBot = telemetryState.Players[telemetryState.Players.Count - 1];
                        if (fallbackBot != null) telemetryBots.Add(fallbackBot);
                    }
                    telemetryBots.Sort(delegate(Player a, Player b) { return a.NetId.CompareTo(b.NetId); });
                    for (int ti = 0; ti < telemetryBots.Count; ti++)
                    {
                        TurnCoordinator.BeginP2TurnTelemetry(telemetryState, telemetryBots[ti]);
                    }
                    LocalSquadManager5_209.ResetCombatTurnPipelineForNewRound(telemetryState.RoundNumber);
                }

                TurnCoordinator.SnapshotEnemyIntents();

                try
                {
                    var csTurn = CombatManager.Instance != null ? CombatManager.Instance.DebugOnlyGetState() : null;
                    BattleTraceRecorder.OnTurnStart("P1", TurnCoordinator.TurnNumber, csTurn);
                }
                catch { }

                TurnCoordinator.HasSelfHealedHandThisTurn = false;



                // Directive #5.0.10 T1: Transition timing telemetry

                if (TurnCoordinator.TurnNumber == 1 && TurnCoordinator.RoomEnterTime != DateTime.MinValue)

                {

                    double totalMs = (DateTime.UtcNow - TurnCoordinator.RoomEnterTime).TotalMilliseconds;

                    GD.Print(string.Format("[AiTeammate][Transition] transition-timing: room-enter->Combat started={0:F1}ms (potion={1:F1}ms, relic={2:F1}ms, topbar={3:F1}ms)", totalMs, TurnCoordinator.PotionRebuildMs, TurnCoordinator.RelicRebuildMs, TurnCoordinator.TopBarRebuildMs));

                }



                // Directive #3.9: Init integrity check on first turn of combat

                if (!ModEntry.InitIntegrityChecked)

                {

                    ModEntry.InitIntegrityChecked = true;

                    if (ModEntry.FailedGroups.Count == 0 &&

                        ModEntry.HookedWakuu &&

                        ModEntry.HookedCombatSolver &&

                        ModEntry.HookedFullAutoGuard &&

                        ModEntry.HookedRootControl &&

                        ModEntry.HookedChoiceSuppression &&

                        ModEntry.HookedDeploymentInputLock &&

                        ModEntry.HookedTurnCoordinator)

                    {

                        GD.Print("[AiTeammate][Coord] init-integrity: ok");

                    }

                    else

                    {

                        string failedStr = ModEntry.FailedGroups.Count > 0 ? string.Join(",", ModEntry.FailedGroups.ToArray()) : "missing-critical-group";

                        GD.PrintErr("[AiTeammate][Coord] init-integrity: failed=" + failedStr);

                    }

                }

                if (EndTurnHandlerFallbackPatch.IsP1TurnActive())
                {
                    TurnCoordinator.LogFixedP1StateCheck("p1-turn-start");
                    EndTurnR1Telemetry.DumpLiveButtons("p1-turn-start");
                }

            }

            catch (Exception ex)

            {

                GD.PrintErr("[AiTeammate][Coord] SetupPlayerTurnPostfix error: " + ex);

            }

        }



        // Directive #5.34 T0.5: ActionQueue UI null guard
        public static bool CardPlayQueueOnActionEnqueuedPrefix(MegaCrit.Sts2.Core.GameActions.GameAction action)
        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion

            try
            {
                if (action == null) return false;
                if (action is MegaCrit.Sts2.Core.GameActions.PlayCardAction)
                {
                    var pca = (MegaCrit.Sts2.Core.GameActions.PlayCardAction)action;
                    Player p = pca.Player;
                    ulong p2NetId = TurnCoordinator.GetPlayer2NetId();
                    if (p != null && (TurnCoordinator.P2ActionSenderScopeDepth > 0 || (TurnCoordinator.IsManagedBotNetId(p.NetId) && LocalContext.IsMe(p))))
                    {
                        return false;
                    }
                    if (p != null && !LocalContext.IsMe(p))
                    {
                        var room = MegaCrit.Sts2.Core.Nodes.Rooms.NCombatRoom.Instance;
                        if (room == null || p.Creature == null)
                        {
                            GD.Print(string.Format("[AiTeammate][Coord] enqueue-ui-null action={0} owner={1} reason=room-or-creature-null", action.GetType().Name, action.OwnerId));
                            return false;
                        }
                        var creatureNode = room.GetCreatureNode(p.Creature);
                        if (creatureNode == null || creatureNode.PlayerIntentHandler == null || creatureNode.PlayerIntentHandler.CardIntent == null)
                        {
                            GD.Print(string.Format("[AiTeammate][Coord] enqueue-ui-null action={0} owner={1} reason=intent-node-null", action.GetType().Name, action.OwnerId));
                            return false;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                GD.PrintErr(string.Format("[AiTeammate][Coord] enqueue-ui-null action={0} owner={1} exception={2}", action != null ? action.GetType().Name : "null", action != null ? action.OwnerId : 0, ex.Message));
                return false;
            }
            return true;
        }

        public static Exception CardPlayQueueOnActionEnqueuedFinalizer(Exception __exception, MegaCrit.Sts2.Core.GameActions.GameAction action)
        {            if (ObserverMode.IsObserverOnlyActive()) return null;  // #5.184 P0 zero-intrusion

            if (__exception != null)
            {
                GD.PrintErr(string.Format("[AiTeammate][Coord] enqueue-ui-null action={0} owner={1} finalizer-caught={2}", action != null ? action.GetType().Name : "null", action != null ? action.OwnerId : 0, __exception.Message));
                return null;
            }
            return null;
        }

        public static void BackendEnqueueConfirmedPostfix(object[] __args)
        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

            try
            {
                if (__args != null && __args.Length > 0 && __args[0] is MegaCrit.Sts2.Core.GameActions.GameAction)
                {
                    var ga = (MegaCrit.Sts2.Core.GameActions.GameAction)__args[0];
                    if (TurnCoordinator.VerboseHotPathLogs) GD.Print(string.Format("[AiTeammate][Coord] backend-enqueue-confirmed action={0} owner={1}", ga.GetType().Name, ga.OwnerId));
                }
            }
            catch { }
        }

        // Directive #5.48 Priority 3: Restore targeted cancellation cleanup for NCardPlayQueue
        public static bool RemoveCardFromQueueForCancellationPrefix(object __instance, object[] __args)
        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion

            try
            {
                if (__args == null) return true;
                for (int i = 0; i < __args.Length; i++)
                {
                    var pca = __args[i] as MegaCrit.Sts2.Core.GameActions.PlayCardAction;
                    if (pca != null && TurnCoordinator.IsP2Target(pca.OwnerId))
                    {
                        string cardId = pca.CardModelId != null ? pca.CardModelId.ToString() : "unknown";
                        GD.Print(string.Format("[AiTeammate][Coord] p2-card-cancellation-cleaned actionId={0} card={1} owner={2}",
                            pca.Id, cardId, pca.OwnerId));
                        // Allow native to run so NCardPlayQueue removes the card node from the play queue!
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                GD.PrintErr("[AiTeammate][Coord] RemoveCardFromQueueForCancellationPrefix error: " + ex);
            }
            return true;
        }

        internal static bool IsManagedTransformBotTarget(ulong ownerNetId)
        {
            if (ObserverMode.IsObserverOnlyActive()) return false;
            return TurnCoordinator.IsP2Target(ownerNetId) || LocalSquadManager5_209.IsAiBotNetId(ownerNetId);
        }

        // Directive #5.69: Enforce native remote/non-local branch for managed bot card transformations
        public static bool LocalContextCardIsMinePrefix(CardModel card, ref bool __result)
        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion

            try
            {
                if (card == null || card.Owner == null) return true;
                if (!TurnCoordinator.IsFixedP1CombatControlActive()) return true;

                // Only affects managed AI bots (P2/P3/P4); human player card transformations remain 100% vanilla.
                if (!IsManagedTransformBotTarget(card.Owner.NetId)) return true;

                // Check if caller is inside CardCmd.Transform state machine
                var st = new System.Diagnostics.StackTrace(1, false);
                for (int i = 0; i < Math.Min(st.FrameCount, 4); i++)
                {
                    var frame = st.GetFrame(i);
                    if (frame == null) continue;
                    var method = frame.GetMethod();
                    if (method == null) continue;
                    Type dt = method.DeclaringType;
                    if (dt != null && dt.Name.IndexOf("Transform", StringComparison.OrdinalIgnoreCase) >= 0 &&
                        (dt.DeclaringType == typeof(MegaCrit.Sts2.Core.Commands.CardCmd) || 
                         (dt.FullName != null && dt.FullName.Contains("CardCmd"))))
                    {
                        __result = false;
                        BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Coord] p2-card-transform-remote-branch-enforced card={0} owner={1}",
                            card.Id, card.Owner.NetId));
                        return false; // Skip vanilla IsMine, return false!
                    }
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Coord] LocalContextCardIsMinePrefix error: " + ex.Message);
            }
            return true;
        }

        // Directive #5.86 (Task 1A): LocalContext.IsMine(CardModel) is only 25 IL bytes
        // (null check + IsMutable + Owner + IsMe), so the JIT inlines it into every call site and
        // the #5.69 Harmony prefix never runs on the real call in CardCmd.<Transform>d__13.MoveNext.
        // That is why P2 playing CARD.BEGONE still threw "Couldn't get hand node for original card".
        // The call site inside the state machine is the only reliable lever: rewrite that single
        // `call LocalContext.IsMine` into our guard, which forces the native remote branch (no
        // NCard.FindOnTable / NCardTransformVfx) for P2-owned cards that have no foreground hand node.
        private static MethodInfo TransformFindOnTableMethod;
        private static bool TransformFindOnTableProbed;
        private static int TransformBypassCount;

        public static IEnumerable<CodeInstruction> TransformIsMineTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var result = new List<CodeInstruction>(instructions);
            MethodInfo guard = AccessTools.Method(typeof(CoordinatorPatches), "P2TransformIsMineGuard");
            if (guard == null)
            {
                GD.PrintErr("[AiTeammate][Coord] p2-transform-transpiler skip reason=missing-guard");
                return result;
            }
            int replaced = 0;
            for (int i = 0; i < result.Count; i++)
            {
                CodeInstruction ins = result[i];
                if (ins.opcode != System.Reflection.Emit.OpCodes.Call) continue;
                MethodInfo op = ins.operand as MethodInfo;
                if (op == null || op.Name != "IsMine" || op.DeclaringType != typeof(LocalContext)) continue;
                ParameterInfo[] ps = op.GetParameters();
                if (ps.Length != 1 || ps[0].ParameterType != typeof(CardModel)) continue;
                result[i] = new CodeInstruction(System.Reflection.Emit.OpCodes.Call, guard);
                replaced++;
            }
            GD.Print("[AiTeammate][Coord] p2-transform-transpiler applied replacements=" + replaced);
            return result;
        }

        public static bool P2TransformIsMineGuard(CardModel card)
        {
            try
            {
                if (card != null && card.Owner != null &&
                    TurnCoordinator.IsFixedP1CombatControlActive() &&
                    IsManagedTransformBotTarget(card.Owner.NetId))
                {
                    if (!TransformFindOnTableProbed)
                    {
                        TransformFindOnTableProbed = true;
                        TransformFindOnTableMethod = AccessTools.Method(typeof(NCard), "FindOnTable", new Type[] { typeof(CardModel), typeof(PileType?) });
                    }
                    bool nodeMissing;
                    if (card.Pile != null && card.Pile.Type == PileType.Deck)
                    {
                        // Deck transforms (e.g. DARV + PANDORAS_BOX) have no hand node; CardCmd.Transform
                        // safely skips VFX and awaits Task.WhenAll on the remote branch.
                        nodeMissing = true;
                    }
                    else if (TransformFindOnTableMethod == null)
                    {
                        nodeMissing = true;
                    }
                    else
                    {
                        object node = TransformFindOnTableMethod.Invoke(null, new object[] { card, (PileType?)PileType.Hand });
                        nodeMissing = node == null;
                    }
                    if (nodeMissing)
                    {
                        TransformBypassCount++;
                        if (TransformBypassCount <= 20 || TransformBypassCount % 50 == 0)
                        {
                            BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Coord] p2-transform-ui-bypass card={0} owner=P{1} count={2}", card.Id, card.Owner.NetId, TransformBypassCount));
                        }
                        return false;
                    }
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Coord] P2TransformIsMineGuard error: " + ex.Message);
            }
            return LocalContext.IsMine(card);
        }

        // Directive #5.36 T2.2: Hard gate preventing P2 cards from entering NPlayerHand
        public static bool NPlayerHandAddPrefix(object[] __args)
        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion

            try
            {
                if (!TurnCoordinator.IsFixedP1CombatControlActive()) return true;
                if (__args == null) return true;

                CardModel model = null;
                Node nodeToFree = null;
                for (int i = 0; i < __args.Length; i++)
                {
                    object arg = __args[i];
                    if (arg == null) continue;
                    CardModel cm = arg as CardModel;
                    if (cm != null)
                    {
                        model = cm;
                    }
                    else
                    {
                        MegaCrit.Sts2.Core.Nodes.Cards.NCard ncard = arg as MegaCrit.Sts2.Core.Nodes.Cards.NCard;
                        if (ncard != null)
                        {
                            model = ncard.Model;
                            nodeToFree = ncard;
                        }
                        else
                        {
                            MegaCrit.Sts2.Core.Nodes.Cards.Holders.NCardHolder holder = arg as MegaCrit.Sts2.Core.Nodes.Cards.Holders.NCardHolder;
                            if (holder != null)
                            {
                                model = holder.CardModel;
                                nodeToFree = holder;
                            }
                        }
                    }
                }

                if (model != null && model.Owner != null && TurnCoordinator.IsP2Target(model.Owner.NetId))
                {
                    GD.Print(string.Format("[AiTeammate][Coord] p2-card-blocked-from-p1-hand card={0} owner={1}", model.Id, model.Owner.NetId));
                    // Directive #5.42 Task 3: Do not free NCardHolder node so third-party postfixes (e.g. STS2RitsuLib) do not crash
                    if (nodeToFree != null && !(nodeToFree is MegaCrit.Sts2.Core.Nodes.Cards.Holders.NCardHolder) && GodotObject.IsInstanceValid(nodeToFree))
                    {
                        var parent = nodeToFree.GetParent();
                        if (parent != null) parent.RemoveChild(nodeToFree);
                        nodeToFree.QueueFree();
                    }
                    return false; // 彻底阻止 P2 卡牌进入 P1 的 NPlayerHand！
                }
            }
            catch (Exception ex)
            {
                GD.PrintErr("[AiTeammate][Coord] NPlayerHandAddPrefix error: " + ex.Message);
            }
            return true;
        }

        // Directive #5.34 T1: P2 CardPile & Potion critical section hooks
        public static void CardPileAddPrefix(object[] __args, out ulong? __state)
        {
            __state = null;
            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion
            try
            {
                if (__args == null || __args.Length == 0) return;
                bool isP2 = false;
                CardModel firstCard = __args[0] as CardModel;
                if (firstCard != null)
                {
                    if (firstCard.Owner != null && TurnCoordinator.IsP2Target(firstCard.Owner.NetId)) isP2 = true;
                }
                else
                {
                    IEnumerable<CardModel> cards = __args[0] as IEnumerable<CardModel>;
                    if (cards != null)
                    {
                        foreach (CardModel cm in cards)
                        {
                            if (cm != null && cm.Owner != null && TurnCoordinator.IsP2Target(cm.Owner.NetId))
                            {
                                isP2 = true;
                                break;
                            }
                        }
                    }
                }
                if (isP2)
                {
                    TurnCoordinator.P2CardPileOpInFlightCount++;
                    ulong p1Id = TurnCoordinator.GetPlayer1NetId();
                    if (TurnCoordinator.IsFixedP1CombatControlActive() && p1Id != 0 && LocalContext.NetId != p1Id)
                    {
                        __state = LocalContext.NetId;
                        if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = p1Id; }
                    }
                    if (TurnCoordinator.VerboseHotPathLogs) GD.Print("[AiTeammate][Coord] p2-hand-change-ui-suppressed owner=P2 reason=cardpile-add");
                }
            }
            catch { }
        }

        public static void CardPileAddFinalizer(object[] __args, ulong? __state)
        {
            try
            {
                if (__state.HasValue)
                {
                    if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = __state.Value; }
                }
                if (__args == null || __args.Length == 0) return;
                bool isP2 = false;
                CardModel firstCard = __args[0] as CardModel;
                if (firstCard != null)
                {
                    if (firstCard.Owner != null && TurnCoordinator.IsP2Target(firstCard.Owner.NetId)) isP2 = true;
                }
                else
                {
                    IEnumerable<CardModel> cards = __args[0] as IEnumerable<CardModel>;
                    if (cards != null)
                    {
                        foreach (CardModel cm in cards)
                        {
                            if (cm != null && cm.Owner != null && TurnCoordinator.IsP2Target(cm.Owner.NetId))
                            {
                                isP2 = true;
                                break;
                            }
                        }
                    }
                }
                if (isP2)
                {
                    if (TurnCoordinator.P2CardPileOpInFlightCount > 0) TurnCoordinator.P2CardPileOpInFlightCount--;
                    TurnCoordinator.PendingDeferredHandCheckAfterP2 = true;
                }
            }
            catch { }
        }

        public static void DrawInternalPrefix(Player player, out ulong? __state)
        {
            __state = null;
            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion
            try
            {
                if (player != null && TurnCoordinator.IsP2Target(player.NetId))
                {
                    TurnCoordinator.P2CardPileOpInFlightCount++;
                    ulong p1Id = TurnCoordinator.GetPlayer1NetId();
                    if (TurnCoordinator.IsFixedP1CombatControlActive() && p1Id != 0 && LocalContext.NetId != p1Id)
                    {
                        __state = LocalContext.NetId;
                        if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = p1Id; }
                    }
                    if (TurnCoordinator.VerboseHotPathLogs) GD.Print("[AiTeammate][Coord] p2-hand-change-ui-suppressed owner=P2 reason=draw-internal");
                }
            }
            catch { }
        }

        public static void DrawInternalFinalizer(Player player, ulong? __state)
        {
            try
            {
                if (__state.HasValue)
                {
                    if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = __state.Value; }
                }
                if (player != null && TurnCoordinator.IsP2Target(player.NetId))
                {
                    if (TurnCoordinator.P2CardPileOpInFlightCount > 0) TurnCoordinator.P2CardPileOpInFlightCount--;
                    TurnCoordinator.PendingDeferredHandCheckAfterP2 = true;
                }
            }
            catch { }
        }

        public static void LiquidMemoriesOnUsePrefix(MegaCrit.Sts2.Core.Models.Potions.LiquidMemories __instance)
        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

            try
            {
                if (__instance != null && __instance.Owner != null && TurnCoordinator.IsP2Target(__instance.Owner.NetId))
                {
                    TurnCoordinator.P2PotionOpInFlightCount++;
                    if (TurnCoordinator.VerboseHotPathLogs) GD.Print("[AiTeammate][Coord] p2-hand-change-ui-suppressed owner=P2 reason=liquid-memories");
                }
            }
            catch { }
        }

        public static void LiquidMemoriesOnUseFinalizer(MegaCrit.Sts2.Core.Models.Potions.LiquidMemories __instance)
        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

            try
            {
                if (__instance != null && __instance.Owner != null && TurnCoordinator.IsP2Target(__instance.Owner.NetId))
                {
                    if (TurnCoordinator.P2PotionOpInFlightCount > 0) TurnCoordinator.P2PotionOpInFlightCount--;
                    TurnCoordinator.PendingDeferredHandCheckAfterP2 = true;
                }
            }
            catch { }
        }

        public static void UsePotionActionPrefix(MegaCrit.Sts2.Core.GameActions.UsePotionAction __instance)
        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

            try
            {
                if (__instance != null && (TurnCoordinator.IsTrackedPotionOp(__instance) || TurnCoordinator.IsP2Target(__instance.OwnerId) || LocalSquadManager5_209.IsAiBotNetId(__instance.OwnerId)))
                {
                    TurnCoordinator.TryBeginTrackedPotionOp(__instance);
                    string potId = TurnCoordinator.ExtractPotionIdFromAction(__instance);
                    TurnCoordinator.ActivePotionId = potId;
                    TurnCoordinator.ActivePotionResolvedCard = null;
                    BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Coord] p2-potion-effect-start owner=P{0} potion={1}", __instance.OwnerId, potId));
                    if (TurnCoordinator.VerboseHotPathLogs) BattleTraceRecorder.SafePrint("[AiTeammate][Coord] p2-hand-change-ui-suppressed owner=P2 reason=use-potion");
                }
            }
            catch { }
        }

        public static Exception UsePotionActionFinalizer(MegaCrit.Sts2.Core.GameActions.UsePotionAction __instance, Task __result, Exception __exception)
        {
            if (ObserverMode.IsObserverOnlyActive()) return __exception;
            try
            {
                if (__instance != null && (TurnCoordinator.IsTrackedPotionOp(__instance) || TurnCoordinator.IsP2Target(__instance.OwnerId) || LocalSquadManager5_209.IsAiBotNetId(__instance.OwnerId)))
                {
                    TurnCoordinator.PendingDeferredHandCheckAfterP2 = true;
                    if (__exception != null || __result == null)
                    {
                        TurnCoordinator.TryEndTrackedPotionOp(__instance);
                    }
                    else if (__result.IsCompleted)
                    {
                        string status = __result.IsCanceled ? "canceled" : (__result.IsFaulted ? "faulted" : "completed");
                        TurnCoordinator.HandlePotionActionCompleted(__instance, status, __result.Exception);
                    }
                    else
                    {
                        var captured = __instance;
                        __result.ContinueWith(delegate(Task t)
                        {
                            string status = t.IsCanceled ? "canceled" : (t.IsFaulted ? "faulted" : "completed");
                            if (LocalDuoHost.IsGodotNativeLoaded())
                            {
                                Callable.From(delegate {
                                    TurnCoordinator.HandlePotionActionCompleted(captured, status, t.Exception);
                                }).CallDeferred();
                            }
                            else
                            {
                                TurnCoordinator.HandlePotionActionCompleted(captured, status, t.Exception);
                            }
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Coord] UsePotionActionFinalizer error: " + ex);
            }
            return __exception;
        }

        private static long _lastCardVisualGuardLogTicks = 0;
        private static long _lastTweenFinalizerLogTicks = 0;
        private static long _lastTweenPrefixErrTicks = 0;

        private static bool IsCardPileVisualGuardExempt()
        {
            return ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent();
        }

        private static bool IsCardPileManagedContext()
        {
            return HeadlessClimbRuntime.IsHeadlessActive
                || TurnCoordinator.IsFixedP1CombatControlActive()
                || LocalDuoHost.IsActive;
        }

        public static bool CanCreateCardVisualNode(
            bool isExempt,
            bool isManagedContext,
            bool roomValidAndInTree,
            bool uiValid,
            bool owningPlayerIsLocal,
            bool hasOwnerCreature,
            bool creatureNodeValid,
            bool intentContainerValid)
        {
            if (isExempt || !isManagedContext) return true;
            if (!roomValidAndInTree || !uiValid) return false;
            if (!owningPlayerIsLocal && (!hasOwnerCreature || !creatureNodeValid || !intentContainerValid))
            {
                return false;
            }
            return true;
        }

        public static bool ShouldSwallowCardPileTweenException(bool isExempt, bool isManagedContext, Exception ex)
        {
            if (isExempt || !isManagedContext || ex == null) return false;
            if ((ex is NullReferenceException) || (ex is ObjectDisposedException)) return true;
            if (ex is ArgumentOutOfRangeException && ex.Message != null
                && ex.Message.IndexOf("Hand size", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
            return false;
        }

        public static bool CreateCardNodeAndUpdateVisualsPrefix(
            CardModel card,
            PileType? oldPileType,
            PileType targetPileType,
            bool owningPlayerIsLocal,
            ref MegaCrit.Sts2.Core.Nodes.Cards.NCard __result)
        {
            bool isExempt = IsCardPileVisualGuardExempt();
            if (isExempt) return true;
            bool isManaged = IsCardPileManagedContext();
            if (!isManaged) return true;

            try
            {
                NCombatRoom room = NCombatRoom.Instance;
                bool roomValidAndInTree = room != null && GodotObject.IsInstanceValid(room) && room.IsInsideTree();
                bool uiValid = roomValidAndInTree && room.Ui != null && GodotObject.IsInstanceValid(room.Ui);
                bool hasOwnerCreature = card != null && card.Owner != null && card.Owner.Creature != null;
                bool creatureNodeValid = false;
                bool intentContainerValid = false;
                if (!owningPlayerIsLocal && roomValidAndInTree && hasOwnerCreature)
                {
                    NCreature cn = room.GetCreatureNode(card.Owner.Creature);
                    creatureNodeValid = cn != null && GodotObject.IsInstanceValid(cn);
                    intentContainerValid = creatureNodeValid && cn.IntentContainer != null && GodotObject.IsInstanceValid(cn.IntentContainer);
                }

                if (!CanCreateCardVisualNode(
                    isExempt, isManaged, roomValidAndInTree, uiValid,
                    owningPlayerIsLocal, hasOwnerCreature, creatureNodeValid, intentContainerValid))
                {
                    __result = null;
                    long nowTicks = DateTime.UtcNow.Ticks;
                    if (nowTicks - _lastCardVisualGuardLogTicks >= TimeSpan.TicksPerSecond * 2)
                    {
                        _lastCardVisualGuardLogTicks = nowTicks;
                        BattleTraceRecorder.SafePrintErr(string.Format(
                            "[AiTeammate][Coord] skipped CardPileCmd.CreateCardNodeAndUpdateVisuals: roomInTree={0} uiValid={1} isLocal={2} hasCreature={3} creatureNodeValid={4} intentValid={5} card={6}",
                            roomValidAndInTree, uiValid, owningPlayerIsLocal, hasOwnerCreature, creatureNodeValid, intentContainerValid,
                            (card != null && card.Id != null) ? card.Id.ToString() : "null"));
                    }
                    return false;
                }
            }
            catch (Exception ex)
            {
                long nowTicks = DateTime.UtcNow.Ticks;
                if (nowTicks - _lastCardVisualGuardLogTicks >= TimeSpan.TicksPerSecond * 2)
                {
                    _lastCardVisualGuardLogTicks = nowTicks;
                    BattleTraceRecorder.SafePrintErr("[AiTeammate][Coord] CreateCardNodeAndUpdateVisualsPrefix error: " + ex.Message);
                }
                if (ShouldSwallowCardPileTweenException(isExempt, isManaged, ex))
                {
                    __result = null;
                    return false;
                }
            }
            return true;
        }

        public static void GetTweenForCardsChangingPilesPrefix(object results, out ulong? __state)
        {
            __state = null;
            if (IsCardPileVisualGuardExempt()) return;  // #5.184 P0 zero-intrusion
            try
            {
                if (!TurnCoordinator.IsInCombat()) return;

                var cm = CombatManager.Instance;
                var state = cm != null ? cm.DebugOnlyGetState() : null;
                if (state == null || state.Players == null || state.Players.Count < 1) return;

                var p1 = state.Players[0];
                if (p1 == null || p1.Creature == null || !p1.Creature.IsAlive) return;

                if (TurnCoordinator.IsFixedP1CombatControlActive())
                {
                    ulong curLocal = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0;
                    if (curLocal != p1.NetId)
                    {
                        __state = LocalContext.NetId;
                        if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = p1.NetId; }
                    }
                }
            }
            catch (Exception ex)
            {
                long nowTicks = DateTime.UtcNow.Ticks;
                if (nowTicks - _lastTweenPrefixErrTicks >= TimeSpan.TicksPerSecond * 2)
                {
                    _lastTweenPrefixErrTicks = nowTicks;
                    BattleTraceRecorder.SafePrintErr("[AiTeammate][Coord] GetTweenForCardsChangingPilesPrefix error: " + ex.Message);
                }
            }
        }

        public static Exception GetTweenForCardsChangingPilesFinalizer(object results, ulong? __state, Exception __exception)
        {
            try
            {
                if (__state.HasValue)
                {
                    if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = __state.Value; }
                }
            }
            catch (Exception restoreEx)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Coord] GetTweenForCardsChangingPilesFinalizer restore error: " + restoreEx.Message);
            }

            if (__exception != null)
            {
                bool isExempt = IsCardPileVisualGuardExempt();
                bool isManaged = IsCardPileManagedContext();
                if (ShouldSwallowCardPileTweenException(isExempt, isManaged, __exception))
                {
                    long nowTicks = DateTime.UtcNow.Ticks;
                    if (nowTicks - _lastTweenFinalizerLogTicks >= TimeSpan.TicksPerSecond * 2)
                    {
                        _lastTweenFinalizerLogTicks = nowTicks;
                        BattleTraceRecorder.SafePrintErr("[AiTeammate][Coord] GetTweenForCardsChangingPilesFinalizer swallowed " + __exception.GetType().Name + ": " + __exception.Message);
                    }
                    return null;
                }
            }
            return __exception;
        }

        public static void HandPosHelperGetPositionPrefix(ref int handSize, ref int cardIndex)
        {
            if (IsCardPileVisualGuardExempt() || !IsCardPileManagedContext()) return;
            if (handSize > 10)
            {
                handSize = 10;
            }
            else if (handSize < 1)
            {
                handSize = 1;
            }
            if (cardIndex >= handSize)
            {
                cardIndex = handSize - 1;
            }
            else if (cardIndex < 0)
            {
                cardIndex = 0;
            }
        }

        public static Exception NPlayerHandRefreshLayoutFinalizer(Exception __exception)
        {
            if (__exception != null)
            {
                bool isExempt = IsCardPileVisualGuardExempt();
                bool isManaged = IsCardPileManagedContext();
                if (ShouldSwallowCardPileTweenException(isExempt, isManaged, __exception))
                {
                    long nowTicks = DateTime.UtcNow.Ticks;
                    if (nowTicks - _lastTweenFinalizerLogTicks >= TimeSpan.TicksPerSecond * 2)
                    {
                        _lastTweenFinalizerLogTicks = nowTicks;
                        BattleTraceRecorder.SafePrintErr("[AiTeammate][Coord] NPlayerHandRefreshLayoutFinalizer swallowed " + __exception.GetType().Name + ": " + __exception.Message);
                    }
                    return null;
                }
            }
            return __exception;
        }



        public static void EndCardOrPotionEffectPostfix()

        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion


            try

            {

                if (!TurnCoordinator.IsDeploying && !HeadlessClimbRuntime.IsHeadlessActive)

                {

                    TurnCoordinator.CheckHandOwnershipGuard(DateTime.UtcNow);

                    if (LocalContext.NetId == TurnCoordinator.GetPlayer1NetId())
                    {
                        TurnCoordinator.MarkPlayerHandVisualsDirty();
                        TurnCoordinator.RefreshPlayerHandVisuals(null);
                    }

                }

                if (TurnCoordinator.IsWaiting)

                {

                    TurnCoordinator.CheckTriggers("card-played");

                }

                if (TurnCoordinator.HoldActive && !TurnCoordinator.HasReleasedHoldThisTurn)

                {

                    TurnCoordinator.CheckMidturnReplan("p1-card-played");

                }

                if (TurnCoordinator.PendingPotionContinuation && !TurnCoordinator.PotionContinuationScheduled)
                {
                    TurnCoordinator.CheckPotionContinuation("end-card-or-potion-effect");
                }

            }

            catch (Exception ex)

            {

                GD.PrintErr("[AiTeammate][Coord] EndCardOrPotionEffectPostfix error: " + ex);

            }

        }



        public static void EnergyCounterProcessPostfix()

        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion
            if (HeadlessClimbRuntime.IsHeadlessActive) return;


            try

            {

                TurnCoordinator.OnProcessTick();

            }

            catch (Exception ex)

            {

                GD.PrintErr("[AiTeammate][Coord] EnergyCounterProcessPostfix error: " + ex);

            }

        }

    }



    public static class UiSuppressionPatches

    {

        private static DateTime _lastInputLockLogTime = DateTime.MinValue;



        public static bool CanPlayCardsPrefix(ref bool __result)

        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion


            if (!TurnCoordinator.IsInCombat()) return true;

            // Directive #5.35 T2.1: Under fixed P1 combat control, P1 must ALWAYS retain input control!
            // P2 card deployment happens silently in background action queue without context switch.
            if (TurnCoordinator.IsFixedP1CombatControlActive())
            {
                return true;
            }




            if (TurnCoordinator.IsDeploying)

            {

                var now = DateTime.UtcNow;

                if ((now - _lastInputLockLogTime).TotalSeconds >= 1.0)

                {

                    _lastInputLockLogTime = now;

                    GD.Print("[AiTeammate][Coord] input-locked (IsDeploying=true)");

                }

                __result = false;

                return false;

            }

            return true;

        }



        public static bool RefreshCombatUiPrefix(ref bool __result, object[] __args)

        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion


            if (!TurnCoordinator.IsInCombat()) return true;

            ulong targetId = ResolveTargetId(__args);
            if (targetId == 0) targetId = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0;
            if (TurnCoordinator.IsFixedP1CombatControlActive() &&
                (TurnCoordinator.IsP2Target(targetId) || (targetId == 0 && TurnCoordinator.P2ActionSenderScopeDepth > 0)))
            {
                __result = true;
                GD.Print("[AiTeammate][Coord] p2-ui-refresh-suppressed target=" + targetId + " kind=combat");
                return false;
            }



            if (ModEntry.SuppressControlSwitchUi)

            {

                __result = true;

                return false;

            }

            return true;

        }



        public static bool SuppressVoidPrefix(object[] __args)

        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion


            if (!TurnCoordinator.IsInCombat()) return true;

            ulong targetId = ResolveTargetId(__args);
            if (targetId == 0) targetId = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0;
            if (TurnCoordinator.IsFixedP1CombatControlActive() &&
                (TurnCoordinator.IsP2Target(targetId) || (targetId == 0 && TurnCoordinator.P2ActionSenderScopeDepth > 0)))
            {
                GD.Print("[AiTeammate][Coord] p2-ui-refresh-suppressed target=" + targetId + " kind=refresh");
                return false;
            }



            if (ModEntry.SuppressControlSwitchUi)

            {

                return false;

            }

            return true;

        }

        private static ulong ResolveTargetId(object[] args)
        {
            try
            {
                if (args == null) return 0;
                for (int i = 0; i < args.Length; i++)
                {
                    if (args[i] is ulong) return (ulong)args[i];
                    Player p = args[i] as Player;
                    if (p != null) return p.NetId;
                }
            }
            catch { }
            return 0;
        }



        public static bool EnsureForegroundForCombatChoicePrefix(Player player, string source)

        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion


            try

            {

                if (!TurnCoordinator.IsInCombat()) return true;



                ulong p1NetId = TurnCoordinator.GetPlayer1NetId();

                ulong localNetId = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : p1NetId;



                if (player == null || player.NetId == p1NetId || player.NetId == localNetId)

                {

                    return true;

                }



                if (player.NetId != p1NetId)

                {

                    GD.Print("[AiTeammate][Coord] Suppressed choice foreground popup for P2 (" + player.NetId + ") source=" + source);

                    return false;

                }

            }

            catch (Exception ex)

            {

                GD.PrintErr("[AiTeammate][Coord] EnsureForegroundForCombatChoicePrefix error: " + ex);

            }

            return true;

        }



        public static bool AlignContextForActionOwnerPrefix(ulong playerId, string source)

        {

            return DraControlSwitchPatches.AlignContextForActionOwnerPrefix(playerId, source);

        }



        public static bool SwitchControlledPlayerToPrefix(ulong playerId, string source, out bool __state)

        {

            return DraControlSwitchPatches.SwitchControlledPlayerToPrefix(playerId, source, out __state);

        }



        public static void SwitchControlledPlayerToFinalizer(bool __state)

        {

            DraControlSwitchPatches.SwitchControlledPlayerToFinalizer(__state);

        }



        public static bool ApplyControlContextPrefix(string source, out bool __state)

        {

            return DraControlSwitchPatches.ApplyControlContextPrefix(source, out __state);

        }



        public static void ApplyControlContextPostfix(string source)
        {
            DraControlSwitchPatches.ApplyControlContextPostfix(source);
        }

        public static void ApplyControlContextFinalizer(bool __state)

        {

            DraControlSwitchPatches.ApplyControlContextFinalizer(__state);

        }

    }



    public static class SwitchSourceAuditor

    {

        public static readonly string[] InteractiveWhitelist = new string[]

        {

            "hotkey:Tab/]/R",

            "hotkey:S-Tab/[/T",

            "combat-ui-down",

            "combat-ui-up",

            "player-state-button",

            "player-state-right-click",

            "gamepad:lt+right-stick-down",

            "gamepad:lt+right-stick-up",

            "char-select-id-anchor-button",

            "switch-lobby-editing-player",

            "wakuu-subpage-manual"

        };



        public static readonly string[] KnownSuppressedExactSources = new string[]

        {

            "auto-end-turn-next-playable",

            "auto-end-turn-all-vakuu-no-cards",

            "auto-end-turn-fallback",

            "manual-end-turn",

            "wakuu-no-playable-cards-tick",

            "combat-watchdog",

            "combat-setup",

            "combat-setup-deferred",

            "combat-setup-deferred-2",

            "run-launched",

            "before-play-phase",

            "event-proceed-next-player",

            "event-auto-next",

            "event-finished-next-player",

            "event-shared-serial-execution",

            "rest-site-next-player-choice",

            "merged-rewards-offer",

            "merged-rewards-offer-from-combatroom",

            "merged-rewards-offer-from-rewardsset",

            "rewards-offer",

            "treasure-picked",

            "treasure-skip-picked-player",

            "wakuu-autoplay-loop",

            "wakuu-pending-retry",

            "wakuu-pending"

        };



        public static readonly string[] KnownSuppressedPrefixes = new string[]

        {

            "wakuu-",

            "rest-site-enter-primary-",

            "rest-site-finalizer-recover-",

            "combat-choice-",

            "event-refresh-before-",

            "event-refresh-after-"

        };



        public static readonly string[] KnownSuppressedSuffixes = new string[]

        {

            "-once-per-round"

        };



        private static readonly List<string> LoggedUnknownSourcesThisCombat = new List<string>();



        public static void ResetForCombat()

        {

            lock (LoggedUnknownSourcesThisCombat)

            {

                LoggedUnknownSourcesThisCombat.Clear();

            }

        }



        public static bool IsInteractive(string source)

        {

            if (string.IsNullOrEmpty(source)) return false;

            for (int i = 0; i < InteractiveWhitelist.Length; i++)

            {

                if (string.Equals(source, InteractiveWhitelist[i], StringComparison.OrdinalIgnoreCase))

                    return true;

            }

            return false;

        }



        public static bool IsKnownSuppressed(string source)

        {

            if (string.IsNullOrEmpty(source)) return false;

            for (int i = 0; i < KnownSuppressedExactSources.Length; i++)

            {

                if (string.Equals(source, KnownSuppressedExactSources[i], StringComparison.OrdinalIgnoreCase))

                    return true;

            }



            for (int i = 0; i < KnownSuppressedPrefixes.Length; i++)

            {

                if (source.StartsWith(KnownSuppressedPrefixes[i], StringComparison.OrdinalIgnoreCase))

                    return true;

            }



            for (int i = 0; i < KnownSuppressedSuffixes.Length; i++)

            {

                if (source.EndsWith(KnownSuppressedSuffixes[i], StringComparison.OrdinalIgnoreCase))

                    return true;

            }



            return false;

        }



        public static void AuditSource(string source)

        {

            string cleanSource = source ?? "<null>";

            if (IsInteractive(cleanSource) || IsKnownSuppressed(cleanSource))

            {

                return;

            }



            bool shouldLog = false;

            lock (LoggedUnknownSourcesThisCombat)

            {

                bool alreadyLogged = false;

                for (int i = 0; i < LoggedUnknownSourcesThisCombat.Count; i++)

                {

                    if (string.Equals(LoggedUnknownSourcesThisCombat[i], cleanSource, StringComparison.OrdinalIgnoreCase))

                    {

                        alreadyLogged = true;

                        break;

                    }

                }

                if (!alreadyLogged)

                {

                    LoggedUnknownSourcesThisCombat.Add(cleanSource);

                    shouldLog = true;

                }

            }



            if (shouldLog)

            {

                GD.Print("[AiTeammate][Coord] unknown-switch-source: " + cleanSource);

            }

        }



        public static bool ShouldSuppressControlSwitchUi(ulong targetPlayerId, string source)

        {

            // Non-combat scene: never suppress UI

            if (!TurnCoordinator.IsInCombat())

            {

                return false;

            }



            // Rule 1: Interactive Whitelist bypasses suppression

            if (IsInteractive(source))

            {

                return false;

            }



            // Rule 2: Explicit full-UI restore to Player 1 when Player 1 is alive

            ulong p1NetId = TurnCoordinator.GetPlayer1NetId();

            if (targetPlayerId != 0 && targetPlayerId == p1NetId)

            {

                var cm = CombatManager.Instance;

                var state = cm != null ? cm.DebugOnlyGetState() : null;

                if (state != null && state.Players != null && state.Players.Count > 0)

                {

                    var p1 = state.Players[0];

                    if (p1 != null && p1.Creature != null && p1.Creature.IsAlive)

                    {

                        if (string.Equals(source, "full-restore-1p", StringComparison.OrdinalIgnoreCase))

                        {

                            return false;

                        }

                    }

                }

            }



            // Default: Suppress UI for all internal, automated, or unknown switches

            return true;

        }

    }





    // Directive #5.22 R1: native end-turn button chain telemetry.
    public static class EndTurnR1Telemetry
    {
        private static bool IsButton(object instance)
        {
            try { return instance != null && instance.GetType().Name.IndexOf("NEndTurnButton", StringComparison.OrdinalIgnoreCase) >= 0; }
            catch { return false; }
        }

        private static object Read(object target, string name)
        {
            if (target == null) return null;
            try
            {
                var p = target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (p != null) return p.GetValue(target, null);
                var f = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                return f != null ? f.GetValue(target) : null;
            }
            catch { return null; }
        }

        private static string Describe(object value)
        {
            try { return value == null ? "null" : value.ToString(); }
            catch { return "<error>"; }
        }

        private static string NodeIdentity(object instance)
        {
            try
            {
                Node node = instance as Node;
                if (node == null) return "node=null";
                string path = "<path-error>";
                string id = "<id-error>";
                try { path = node.GetPath().ToString(); } catch { }
                try { id = node.GetInstanceId().ToString(); } catch { }
                return "path=" + path + " instance=" + id;
            }
            catch { return "node=<error>"; }
        }

        private static string DescribeConnections(object instance, string signal)
        {
            try
            {
                Node node = instance as Node;
                if (node == null) return "connections=[]";
                MethodInfo m = node.GetType().GetMethod("GetSignalConnectionList", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (m == null) m = typeof(GodotObject).GetMethod("GetSignalConnectionList", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (m == null) return "connections=method-missing";
                object result = m.Invoke(node, new object[] { new StringName(signal) });
                var rows = new List<string>();
                IEnumerable enumerable = result as IEnumerable;
                if (enumerable != null) foreach (object row in enumerable)
                {
                    string text = Describe(row);
                    try
                    {
                        IDictionary dict = row as IDictionary;
                        if (dict != null)
                        {
                            object method = dict.Contains("method") ? dict["method"] : null;
                            object callable = dict.Contains("callable") ? dict["callable"] : null;
                            object target = dict.Contains("target") ? dict["target"] : null;
                            text = "method=" + Describe(method) + " callable=" + Describe(callable) + " target=" + Describe(target);
                        }
                    }
                    catch { }
                    rows.Add(text);
                }
                return "connections=" + (rows.Count == 0 ? "[]" : string.Join(" || ", rows.ToArray()));
            }
            catch (Exception ex) { return "connections=error:" + ex.GetType().Name; }
        }

        public static void DumpButton(object instance, string source)
        {
            if (!IsButton(instance)) return;
            try
            {
                object state = Read(instance, "State") ?? Read(instance, "_state");
                object canEnd = Read(instance, "CanTurnBeEnded");
                object visible = Read(instance, "Visible");
                object enabled = Read(instance, "Enabled") ?? Read(instance, "Interactable") ?? Read(instance, "_enabled");
                GD.Print("[AiTeammate][R1] endturn-node-dump source=" + source + " " + NodeIdentity(instance) +
                    " state=" + Describe(state) + " can-turn=" + Describe(canEnd) +
                    " enabled=" + Describe(enabled) + " visible=" + Describe(visible) +
                    " " + DescribeConnections(instance, "pressed") +
                    " " + DescribeConnections(instance, "gui_input"));
            }
            catch (Exception ex) { GD.PrintErr("[AiTeammate][R1] endturn-node-dump failed: " + ex.Message); }
        }

        public static void DumpLiveButtons(string source)
        {
            try
            {
                SceneTree tree = Engine.GetMainLoop() as SceneTree;
                if (tree == null || tree.Root == null) { GD.Print("[AiTeammate][R1] endturn-node-dump source=" + source + " root=null"); return; }
                int count = 0;
                foreach (Node node in Enumerate(tree.Root)) if (IsButton(node)) { DumpButton(node, source); count++; }
                if (count == 0) GD.Print("[AiTeammate][R1] endturn-node-dump source=" + source + " buttons=0");
            }
            catch (Exception ex) { GD.PrintErr("[AiTeammate][R1] endturn-node-dump scan failed: " + ex.Message); }
        }

        private static IEnumerable<Node> Enumerate(Node root)
        {
            if (root == null) yield break;
            yield return root;
            foreach (Node child in root.GetChildren()) foreach (Node nested in Enumerate(child)) yield return nested;
        }

        public static void InputLayerPrefix(object __instance, object[] __args, MethodBase __originalMethod)
        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion
            if (!TurnCoordinator.VerboseHotPathLogs) return;

            if (!IsButton(__instance)) return;
            string eventName = (__args != null && __args.Length > 0 && __args[0] != null) ? __args[0].GetType().FullName : "none";
            GD.Print("[AiTeammate][R1] endturn-input-layer method=" + (__originalMethod != null ? __originalMethod.Name : "unknown") + " event=" + eventName + " " + NodeIdentity(__instance));
            DumpButton(__instance, "input-layer");
        }

        public static void ButtonMethodPrefix(object __instance, object[] __args, MethodBase __originalMethod)
        {
            if (!TurnCoordinator.VerboseHotPathLogs) return;
            if (!IsButton(__instance)) return;
            string method = __originalMethod != null ? __originalMethod.Name : "unknown";
            GD.Print("[AiTeammate][R1] endturn-signal-layer method=" + method + " " + NodeIdentity(__instance) + " " + DescribeConnections(__instance, "pressed"));
            DumpButton(__instance, "handler-entry");
            bool disabled = false;
            object state = Read(__instance, "State") ?? Read(__instance, "_state");
            object canEnd = Read(__instance, "CanTurnBeEnded");
            object visible = Read(__instance, "Visible");
            try { disabled = state != null && Convert.ToInt32(state) != 0; } catch { }
            bool turnCheck = EndTurnHandlerFallbackPatch.IsP1TurnActive();
            bool contextCheck = false;
            try { Player p1 = FlowCoordinator.GetPlayer1(); contextCheck = p1 != null && LocalContext.NetId.HasValue && LocalContext.NetId.Value == p1.NetId; } catch { }
            GD.Print("[AiTeammate][R1] endturn-handler-state method=" + method + " disabled=" + disabled + " state=" + Describe(state) + " can-turn=" + Describe(canEnd) + " visible=" + Describe(visible) + " turn-check=" + turnCheck + " context-check=" + contextCheck + " deploying=" + TurnCoordinator.IsDeploying);
        }

        public static void EnqueueLayer(GameAction action, string source)
        {
            try
            {
                if (action == null || action.GetType().Name != "EndPlayerTurnAction") return;
                GD.Print("[AiTeammate][R1] endturn-enqueue-layer source=" + source + " action=" + action.GetType().FullName + " owner=" + action.OwnerId);
            }
            catch (Exception ex) { GD.PrintErr("[AiTeammate][R1] endturn-enqueue-layer failed: " + ex.Message); }
        }
    }
    // Directive #5.19-R2: handler-level end-turn fallback and F9 hotkey.
    public static class EndTurnHandlerFallbackPatch
    {
        static DateTime LastRequest = DateTime.MinValue;
        public static bool IsP1TurnActive()
        {
            try
            {
                CombatManager cm = CombatManager.Instance;
                if (cm == null || !cm.IsInProgress || cm.IsOverOrEnding || cm.PlayerActionsDisabled) return false;
                if (cm.EndingPlayerTurnPhaseOne || cm.EndingPlayerTurnPhaseTwo || cm.IsEnemyTurnStarted) return false;
                CombatState cs = cm.DebugOnlyGetState();
                if (cs == null || cs.CurrentSide != CombatSide.Player) return false;
                if (RunManager.Instance == null || RunManager.Instance.ActionQueueSynchronizer == null) return false;
                if (RunManager.Instance.ActionQueueSynchronizer.CombatState != MegaCrit.Sts2.Core.Entities.Multiplayer.ActionSynchronizerCombatState.PlayPhase) return false;
                Player p1 = FlowCoordinator.GetPlayer1();
                if (p1 == null || cm.IsPlayerReadyToEndTurn(p1)) return false;
                return !TurnCoordinator.IsPlayer1Dead() && !TurnCoordinator.IsDeploying && LocalContext.NetId.HasValue && LocalContext.NetId.Value == p1.NetId;
            }
            catch { return false; }
        }
        public static bool IsCombatUiPresent(){try{SceneTree tree=Engine.GetMainLoop() as SceneTree;return tree!=null&&FindCombatUi(tree.Root);}catch{return false;}}
        static bool FindCombatUi(Node n){if(n==null)return false;string t=n.GetType().Name;if(t.IndexOf("NCombatUi",StringComparison.OrdinalIgnoreCase)>=0||t.IndexOf("CombatUi",StringComparison.OrdinalIgnoreCase)>=0)return true;foreach(Node c in n.GetChildren())if(FindCombatUi(c))return true;return false;}
        static bool Active(){return IsP1TurnActive();}
        public static bool Submit(string source){try{if(!Active())return true;if(!HeadlessClimbRuntime.IsHeadlessActive){DateTime n=DateTime.UtcNow;if((n-LastRequest).TotalMilliseconds<150)return false;LastRequest=n;}PlayerCmd.EndTurn(FlowCoordinator.GetPlayer1(),false,null);GD.Print("[AiTeammate][Coord] endturn-recorded source="+source);return false;}catch(Exception ex){BattleTraceRecorder.SafePrintErr("[AiTeammate][Coord] endturn-handler-fail-open: "+ex.Message);return true;}}
        public static bool ButtonPrefix(object __instance, object[] __args, MethodBase __originalMethod){    if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion
EndTurnR1Telemetry.ButtonMethodPrefix(__instance, __args, __originalMethod); return true;}
        public static bool InputPrefix(object __instance, object[] __args){    if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion
try{EndTurnR1Telemetry.InputLayerPrefix(__instance, __args, null);}catch(Exception ex){BattleTraceRecorder.SafePrintErr("[AiTeammate][Coord] endturn-input fail-open: "+ex.Message);}return true;}
        static object Get(object o,string n){var p=o.GetType().GetProperty(n,BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic);try{return p!=null?p.GetValue(o,null):null;}catch{return null;}}
    }

    public static class ActionQueueOwnerPatch
    {
        static bool Covered(MegaCrit.Sts2.Core.GameActions.GameAction a){string n=a.GetType().Name;return n=="PlayCardAction"||n=="EndPlayerTurnAction"||n.IndexOf("UsePotion",StringComparison.OrdinalIgnoreCase)>=0;}

        public static CardModel GetCardFromPlayCardAction(MegaCrit.Sts2.Core.GameActions.GameAction action)
        {
            if (action == null) return null;
            MegaCrit.Sts2.Core.GameActions.PlayCardAction pca = action as MegaCrit.Sts2.Core.GameActions.PlayCardAction;
            if (pca != null)
            {
                try
                {
                    var f = typeof(MegaCrit.Sts2.Core.GameActions.PlayCardAction).GetField("_card", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    if (f != null)
                    {
                        return f.GetValue(pca) as CardModel;
                    }
                }
                catch { }
            }
            return null;
        }

        public static void TryCancelAction(MegaCrit.Sts2.Core.GameActions.GameAction action)
        {
            if (action == null) return;
            try
            {
                var m = typeof(MegaCrit.Sts2.Core.GameActions.GameAction).GetMethod("CancelAction", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (m != null)
                {
                    m.Invoke(action, null);
                }
            }
            catch { }
        }

        public static ulong ResolveManagedBotActionOwner(ulong actionOwner, ulong cardOwnerId, Func<ulong, bool> isManagedBot)
        {
            if (isManagedBot == null) return 0UL;
            if (actionOwner != 0UL && isManagedBot(actionOwner)) return actionOwner;
            if (cardOwnerId != 0UL && isManagedBot(cardOwnerId)) return cardOwnerId;
            return 0UL;
        }

        public static bool ShouldInterceptNonCoveredHybridBotAction(bool isObserver, bool hasHybridBots, bool isBotOwner, bool isCovered)
        {
            return !isObserver && hasHybridBots && isBotOwner && !isCovered;
        }

        public static bool Prefix(object __instance, MegaCrit.Sts2.Core.GameActions.GameAction action)
        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion

            try
            {
                if (action == null) return true;

                // Directive #5.108: When P1 ends turn first and P2 ends turn second inside p2-action-sender-scope,
                // CombatManager.AfterAllPlayersReadyToEndTurn runs synchronously with LocalContext.NetId == P2.
                // Force Host-initiated ReadyToBeginEnemyTurnAction back to P1 so LocalLoopbackTestNetHost replies for P2 cleanly.
                if (action is MegaCrit.Sts2.Core.GameActions.ReadyToBeginEnemyTurnAction)
                {
                    if (TurnCoordinator.FixedP1CombatControl || HybridRoomRoster.HasAnyManagedAiBot())
                    {
                        ulong p1Id = TurnCoordinator.GetPlayer1NetId();
                        Player p1 = FlowCoordinator.GetPlayer1();
                        ulong curOwner = action.OwnerId;
                        if (p1 != null && p1Id != 0 && (TurnCoordinator.IsManagedBotNetId(curOwner) || curOwner != p1Id))
                        {
                            try
                            {
                                FieldInfo fPlayer = typeof(MegaCrit.Sts2.Core.GameActions.ReadyToBeginEnemyTurnAction).GetField("_player", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                                if (fPlayer != null) fPlayer.SetValue(action, p1);
                            }
                            catch { }
                            BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Coord] fixed ReadyToBeginEnemyTurnAction owner={0}->{1}", curOwner, p1Id));
                        }
                        if (p1Id != 0 && (!LocalContext.NetId.HasValue || LocalContext.NetId.Value != p1Id))
                        {
                            if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = p1Id; }
                        }
                    }
                    return true;
                }

                // Directive v1.2.0-M2.1 (B1): MoveToMapCoordAction must NEVER execute under a Bot's LocalContext.NetId.
                if (action.GetType().Name == "MoveToMapCoordAction")
                {
                    if ((TurnCoordinator.FixedP1CombatControl || HybridRoomRoster.HasAnyManagedAiBot())
                        && !ObserverMode.IsObserverOnlyActive()
                        && LocalContext.NetId.HasValue
                        && TurnCoordinator.IsManagedBotNetId(LocalContext.NetId.Value))
                    {
                        ulong hostIdFix = TurnCoordinator.GetPlayer1NetId();
                        if (hostIdFix != 0UL)
                        {
                            LocalContext.NetId = hostIdFix;
                            BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Coord] Restored polluted LocalContext before MoveToMapCoordAction -> host={0}", hostIdFix));
                        }
                    }
                }

                if (ShouldInterceptNonCoveredHybridBotAction(
                    ObserverMode.IsObserverOnlyActive(),
                    HybridRoomRoster.HasHybridRealMultiplayerBots(),
                    HybridRoomRoster.IsHybridRealMultiplayerBot(action.OwnerId),
                    Covered(action)))
                {
                    try
                    {
                        MegaCrit.Sts2.Core.GameActions.Multiplayer.INetAction netAct = action.ToNetAction();
                        if (netAct != null)
                        {
                            HybridVirtualPeerPump.EnqueueBotActionToHost(
                                action.OwnerId,
                                action,
                                "ActionQueueOwnerPatch:" + action.GetType().Name);
                            BattleTraceRecorder.SafePrint(string.Format(
                                "[AiTeammate][Hybrid] Routed non-covered bot GameAction type={0} bot=P{1} via HybridVirtualPeerPump",
                                action.GetType().Name, action.OwnerId));
                            return false;
                        }
                    }
                    catch (Exception exNet)
                    {
                        BattleTraceRecorder.SafePrintErr(string.Format(
                            "[AiTeammate][Hybrid] ToNetAction check failed for {0}: {1}",
                            action.GetType().Name, exNet.Message));
                    }
                }

                if (!Covered(action)) return true;

                // Directive #5.134 Part 2: hard gate for combat actions, placed before any owner
                // rewriting. A post-combat PlayCardAction / EndPlayerTurnAction is cancelled here
                // and never reaches RequestEnqueue's native body (nor EnqueueWithoutSynchronizing),
                // so a dead battle queue cannot be poisoned.
                // UsePotion* is only blocked while a battle is live but past PlayPhase: drinking a
                // potion outside combat is a legal local action and must not be swallowed.
                string combatGateReason = null;
                string combatActionName = action.GetType().Name;
                bool hardGatedAction = combatActionName == "PlayCardAction" || combatActionName == "EndPlayerTurnAction";

                // Directive #5.170 Task 1.3: a stale terminal latch must never deadlock a live turn.
                // If a living player is actively in PlayPhase, the latch is provably wrong: clear it
                // and let the action through instead of cancelling every card forever.
                if (TurnCoordinator.IsTerminalCombatFinalized && hardGatedAction)
                {
                    try
                    {
                        CombatManager cmLive = CombatManager.Instance;
                        bool liveInProgress = cmLive != null && cmLive.IsInProgress;
                        bool liveOverOrEnding = cmLive != null && cmLive.IsOverOrEnding;
                        bool playPhase = false;
                        if (liveInProgress && RunManager.Instance != null && RunManager.Instance.ActionQueueSynchronizer != null)
                        {
                            playPhase = RunManager.Instance.ActionQueueSynchronizer.CombatState
                                == MegaCrit.Sts2.Core.Entities.Multiplayer.ActionSynchronizerCombatState.PlayPhase;
                        }
                        if (TurnCoordinator.ShouldSelfHealTerminalCombat(
                                TurnCoordinator.IsTerminalCombatFinalized, liveInProgress, liveOverOrEnding,
                                playPhase, TurnCoordinator.AnyPlayerAlive())
                            && !TurnCoordinator.AreAllPlayersDead())
                        {
                            TurnCoordinator.ClearTerminalCombatFinalized("living-player-in-playphase");
                        }
                    }
                    catch { }
                }

                bool gateRejectsAction = hardGatedAction
                    ? (TurnCoordinator.IsTerminalCombatFinalized || !TurnCoordinator.ShouldAllowCombatActionEnqueueNow(out combatGateReason))
                    : (TurnCoordinator.IsInCombat() && (TurnCoordinator.IsTerminalCombatFinalized || !TurnCoordinator.ShouldAllowCombatActionEnqueueNow(out combatGateReason)));
                if (gateRejectsAction)
                {
                    if (TurnCoordinator.IsTerminalCombatFinalized) combatGateReason = "terminal-combat-finalized";
                    BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Coord] combat-action-enqueue-blocked action={0} source=action-queue-owner-prefix reason={1}",
                        combatActionName, combatGateReason ?? "unknown"));
                    TryCancelAction(action);
                    return false;
                }

                if (TurnCoordinator.IsInCombat() && (TurnCoordinator.IsTerminalCombatFinalized || TurnCoordinator.AreAllPlayersDead()))
                {
                    TurnCoordinator.LogTerminalCombatFinalized("all-players-dead");
                    return false;
                }
                EndTurnR1Telemetry.EnqueueLayer(action, "ActionQueueSynchronizer.RequestEnqueue");

                ulong p1NetId = TurnCoordinator.GetPlayer1NetId();
                ulong p2NetId = TurnCoordinator.GetPlayer2NetId();
                ulong actionOwner = action.OwnerId;

                CardModel card = GetCardFromPlayCardAction(action);
                if (card != null && card.Owner != null)
                {
                    ulong cardOwnerId = card.Owner.NetId;
                    if (TurnCoordinator.IsManagedBotNetId(cardOwnerId) || TurnCoordinator.IsPlayer2(card.Owner))
                    {
                        MegaCrit.Sts2.Core.GameActions.PlayCardAction pca = action as MegaCrit.Sts2.Core.GameActions.PlayCardAction;
                        if (pca != null && !TurnCoordinator.IsManagedBotNetId(actionOwner))
                        {
                            ulong targetBotIdFix = TurnCoordinator.IsManagedBotNetId(cardOwnerId) ? cardOwnerId : p2NetId;
                            try
                            {
                                var pField = typeof(MegaCrit.Sts2.Core.GameActions.PlayCardAction).GetField("<Player>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                                if (pField != null)
                                {
                                    pField.SetValue(pca, card.Owner);
                                }
                            }
                            catch { }
                            actionOwner = targetBotIdFix;
                        }
                    }
                }
                string cardStr = card != null ? card.Id.ToString() : action.GetType().Name;

                if (TurnCoordinator.IsManagedBotNetId(actionOwner) && action is MegaCrit.Sts2.Core.GameActions.EndPlayerTurnAction)
                {
                    Player botTarget = null;
                    var csReq = CombatManager.Instance != null ? CombatManager.Instance.DebugOnlyGetState() : null;
                    if (csReq != null && csReq.Players != null)
                    {
                        for (int pi = 0; pi < csReq.Players.Count; pi++)
                        {
                            if (csReq.Players[pi] != null && csReq.Players[pi].NetId == actionOwner) { botTarget = csReq.Players[pi]; break; }
                        }
                    }
                    if (botTarget == null) botTarget = FlowCoordinator.GetPlayer2();
                    // Directive #5.48 Priority 1: Pass action to gate
                    if (botTarget != null && !TurnCoordinator.CheckP2EndTurnGate(botTarget, "ActionQueueSynchronizer.RequestEnqueue", action))
                    {
                        // Directive #5.332 (C-1): Roll back this bot's end-turn ledger so it never sticks at already-enqueued.
                        TurnCoordinator.ClearPerBotEndTurnStateForBot(actionOwner, "request-enqueue-gate-rejected");
                        return false;
                    }
                }

                ulong local = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0;
                ulong resolvedCardOwnerId = (card != null && card.Owner != null) ? card.Owner.NetId : 0UL;
                ulong resolvedBotId = ResolveManagedBotActionOwner(actionOwner, resolvedCardOwnerId, TurnCoordinator.IsManagedBotNetId);
                bool isP2Action = resolvedBotId != 0UL;

                if (isP2Action)
                {
                    // Directive v1.2.0-M2 / #5.304: Hybrid online bots NEVER mutate LocalContext.NetId!
                    if (HybridRoomRoster.HasHybridRealMultiplayerBots() && HybridRoomRoster.IsHybridRealMultiplayerBot(resolvedBotId))
                    {
                        BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Coord] hybrid-bot-action-owner-check actionOwner={0} bot={1} card={2}", actionOwner, resolvedBotId, cardStr));
                        if (actionOwner != resolvedBotId || !TurnCoordinator.IsManagedBotNetId(resolvedBotId))
                        {
                            BattleTraceRecorder.SafePrintErr(string.Format("[AiTeammate][Coord] p2-action-owner-mismatch-blocked actionOwner={0} queueOwner={1} card={2} reason=hybrid-bot-mismatch fail-closed", actionOwner, resolvedBotId, cardStr));
                            TryCancelAction(action);
                            return false;
                        }
                        bool queued = HybridVirtualPeerPump.EnqueueBotActionToHost(resolvedBotId, action, "ActionQueueOwnerPatch");
                        if (!queued)
                        {
                            if (action is MegaCrit.Sts2.Core.GameActions.EndPlayerTurnAction)
                            {
                                TurnCoordinator.ClearPerBotEndTurnStateForBot(resolvedBotId, "hybrid-enqueue-failed");
                            }
                            TryCancelAction(action);
                        }
                        return false;
                    }

                    // Directive #5.56 / #5.304: Local loopback bot swap MUST restore LocalContext.NetId via try-finally.
                    bool hadPrevLocal = LocalContext.NetId.HasValue;
                    ulong? prevLocalNetId = LocalContext.NetId;
                    bool switchedLocalNetId = false;
                    try
                    {
                        if (resolvedBotId != 0 && local != resolvedBotId)
                        {
                            if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = resolvedBotId; switchedLocalNetId = true; }
                            local = resolvedBotId;
                        }

                        // Directive #5.56 Task 3: Mandatory diagnostic check
                        GD.Print(string.Format("[AiTeammate][Coord] p2-action-owner-check actionOwner={0} queueOwner={1} card={2}", actionOwner, local, cardStr));

                        // Directive #5.56 Task 3: Fail-closed validation
                        if (actionOwner != local || !TurnCoordinator.IsManagedBotNetId(local))
                        {
                            BattleTraceRecorder.SafePrintErr(string.Format("[AiTeammate][Coord] p2-action-owner-mismatch-blocked actionOwner={0} queueOwner={1} card={2} reason=p2-queue-mismatch fail-closed", actionOwner, local, cardStr));
                            TryCancelAction(action);
                            return false;
                        }

                        // Directive #5.106 Clean-Room: native ActionQueueSynchronizer.RequestEnqueue passes _netService.NetId (HostNetId)
                        // into EnqueueAction(action, actionOwnerId). Under LocalDuoHost, route Bot actions directly to EnqueueAction(action, botNetId).
                        if (LocalDuoHost.IsActive)
                        {
                            var aqSync = __instance as MegaCrit.Sts2.Core.GameActions.Multiplayer.ActionQueueSynchronizer;
                            if (aqSync != null)
                            {
                                LocalDuoHost.EnqueueBotActionDirectly(aqSync, action, resolvedBotId);
                                return false;
                            }
                        }

                        return true;
                    }
                    finally
                    {
                        if (switchedLocalNetId && !ObserverMode.IsObserverOnlyActive())
                        {
                            if (hadPrevLocal)
                            {
                                LocalContext.NetId = prevLocalNetId;
                            }
                            else if (p1NetId != 0UL)
                            {
                                LocalContext.NetId = p1NetId;
                            }
                            else
                            {
                                LocalContext.NetId = null;
                            }
                        }
                    }
                }
                else
                {
                    // Action belongs to P1 or non-P2
                    // Directive #5.58-B Task 1: P1 manual actions MUST NOT be canceled during P2 deployment!
                    bool isP2Deploying = TurnCoordinator.IsDeploying || TurnCoordinator.IsSolverDeploying();
                    if (TurnCoordinator.FixedP1CombatControl && p1NetId != 0 && (actionOwner == p1NetId || actionOwner == 0))
                    {
                        if (local != p1NetId)
                        {
                            if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = p1NetId; }
                            local = p1NetId;
                        }
                    }

                    // Record final enqueued queueOwner and actionOwner
                    GD.Print(string.Format("[AiTeammate][Coord] p1-action-enqueue-confirmed actionOwner={0} queueOwner={1} card={2} p2Deploying={3}",
                        actionOwner, local, cardStr, isP2Deploying));

                    return true;
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Coord] enqueue-patch-exception: " + ex);
                return true;
            }
        }
    }

    public static class AttributionPatches

    {

        private sealed class P2SenderScopeState
        {
            public bool HadPrevious;
            public ulong Previous;
            public bool PreviousSuppressUi;
        }

        public static bool HasP2SenderScope(MegaCrit.Sts2.Core.GameActions.GameAction action)
        {
            if (action == null) return false;
            lock (P2SenderScopes)
            {
                return P2SenderScopes.ContainsKey(action);
            }
        }

        private static readonly Dictionary<MegaCrit.Sts2.Core.GameActions.GameAction, P2SenderScopeState> P2SenderScopes =
            new Dictionary<MegaCrit.Sts2.Core.GameActions.GameAction, P2SenderScopeState>();

        public static void ClearAllP2SenderScopes()
        {
            try
            {
                lock (P2SenderScopes)
                {
                    P2SenderScopes.Clear();
                }
            }
            catch { }
        }

        public static bool ShouldUnlockP1ActionsAfterBotEndTurn(
            string source,
            bool isEndPlayerTurnAction,
            bool isBotOwner,
            bool isP1Dead,
            int p2ScopeDepth,
            bool isP1ReadyToEndTurn)
        {
            if (!isEndPlayerTurnAction || !isBotOwner) return false;
            bool botCompleted = (source == "after-action-finished" || source == "execute-task-continue");
            return botCompleted && !isP1Dead && p2ScopeDepth == 0 && !isP1ReadyToEndTurn;
        }

        private static void TryUnlockP1ActionsAfterBotEndTurn(
            MegaCrit.Sts2.Core.GameActions.GameAction action,
            string source,
            ulong p1Id,
            bool queueRestore)
        {
            var cm = CombatManager.Instance;
            var state = (cm != null) ? cm.DebugOnlyGetState() : null;
            Player p1 = (state != null && state.Players != null && state.Players.Count > 0) ? state.Players[0] : null;
            bool p1Ready = (cm != null && p1 != null) ? cm.IsPlayerReadyToEndTurn(p1) : false;
            bool isBotOwner = action != null && (TurnCoordinator.IsP2Target(action.OwnerId) || LocalSquadManager5_209.IsAiBotNetId(action.OwnerId));
            bool isEndTurn = action is MegaCrit.Sts2.Core.GameActions.EndPlayerTurnAction;
            if (!ShouldUnlockP1ActionsAfterBotEndTurn(source, isEndTurn, isBotOwner, TurnCoordinator.IsPlayer1Dead(), TurnCoordinator.P2ActionSenderScopeDepth, p1Ready))
            {
                return;
            }
            if (cm != null)
            {
                TurnFlowPatches.SetPlayerActionsDisabled(cm, false);
                TurnCoordinator.RefreshPlayerHandVisuals(state);
                TurnFlowPatches.RefreshPlayer1CombatUiMinimal();
                ulong localId = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0;
                BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Coord] p2-endturn-actions-unlocked action={0} owner={1} p1={2} local={3} disabled=false",
                    action.GetType().Name, action.OwnerId, p1Id, localId));
            }
            if (queueRestore)
            {
                TurnCoordinator.MarkP1RestoreAfterP2Scope("action=EndPlayerTurnAction:" + source);
                TurnCoordinator.QueueP1RestoreAfterP2Scope();
            }
        }

        public static void ExitActionExecutionScope(MegaCrit.Sts2.Core.GameActions.GameAction action, string source)
        {
            try
            {
                P2SenderScopeState p2Scope = null;
                if (action != null)
                {
                    lock (P2SenderScopes)
                    {
                        if (P2SenderScopes.TryGetValue(action, out p2Scope))
                        {
                            P2SenderScopes.Remove(action);
                        }
                    }
                }
                if (p2Scope != null)
                {
                    if (!ObserverMode.IsObserverOnlyActive() && !HybridRoomRoster.HasHybridRealMultiplayerBots())
                    {
                        if (p2Scope.HadPrevious)
                        {
                            LocalContext.NetId = p2Scope.Previous;
                        }
                        else
                        {
                            LocalContext.NetId = null;
                        }
                    }
                    ModEntry.SuppressControlSwitchUi = p2Scope.PreviousSuppressUi;
                    if (TurnCoordinator.P2ActionSenderScopeDepth > 0) TurnCoordinator.P2ActionSenderScopeDepth--;
                    if (action is MegaCrit.Sts2.Core.GameActions.EndPlayerTurnAction)
                    {
                        // Directive #5.57: For EndPlayerTurnAction, defer P1 UI restore until native phase transition signal
                        // Directive #5.58-C: Unlock input lock once P2 EndPlayerTurnAction completes
                        ulong p1Id = TurnCoordinator.GetPlayer1NetId();
                        if (TurnCoordinator.FixedP1CombatControl && p1Id != 0 && LocalContext.NetId != p1Id)
                        {
                            if (!ObserverMode.IsObserverOnlyActive() && !HybridRoomRoster.HasHybridRealMultiplayerBots()) { LocalContext.NetId = p1Id; }
                        }
                        TryUnlockP1ActionsAfterBotEndTurn(action, source, p1Id, true);
                    }
                    else
                    {
                        TurnCoordinator.MarkP1RestoreAfterP2Scope("action=" + action.GetType().Name + ":" + source);
                        if (TurnCoordinator.P2ActionSenderScopeDepth == 0) TurnCoordinator.QueueP1RestoreAfterP2Scope();
                    }
                    GD.Print("[AiTeammate][Coord] p2-action-sender-scope end owner=P2 action=" + action.GetType().Name + " source=" + source);
                    GD.Print("[AiTeammate][Coord] p2-action-executed owner=P2 action=" + action.GetType().Name);
                    TurnCoordinator.LogFixedP1StateCheck("p2-action-scope-end", action.OwnerId);
                    TurnCoordinator.CheckNativeChoiceContinuation("action-exit");
                }
                else if (!ObserverMode.IsObserverOnlyActive()
                    && action is MegaCrit.Sts2.Core.GameActions.EndPlayerTurnAction
                    && (TurnCoordinator.IsP2Target(action.OwnerId) || LocalSquadManager5_209.IsAiBotNetId(action.OwnerId)))
                {
                    // #5.304: 3P/4P and hybrid bots intentionally run without P2SenderScope; still unlock P1 if EndPlayerTurnAction finished.
                    TryUnlockP1ActionsAfterBotEndTurn(action, source, TurnCoordinator.GetPlayer1NetId(), false);
                }

                if (action != null && object.ReferenceEquals(TurnCoordinator.P1ActionExecutingInstance, action))
                {
                    TurnCoordinator.P1ActionExecutingInstance = null;
                    TurnCoordinator.IsP1ActionExecuting = false;
                }

                if (action != null && object.ReferenceEquals(TurnCoordinator.CurrentExecutingActionInstance, action))
                {
                    TurnCoordinator.CurrentExecutingActionInstance = null;
                }
                if (action != null && TurnCoordinator.CurrentExecutingActionOwnerNetId == action.OwnerId)
                {
                    TurnCoordinator.CurrentExecutingActionOwnerNetId = 0;
                }

                if (TurnCoordinator.PendingPotionContinuation && !TurnCoordinator.PotionContinuationScheduled)
                {
                    TurnCoordinator.CheckPotionContinuation("action-exit");
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Attribution] ExitActionExecutionScope error: " + ex);
            }
        }

        public static class ActionExecutionWindowPatch
        {
            public static bool IsGlobalTransitionOrSyncBarrierActionName(string actionTypeName)
            {
                if (string.IsNullOrEmpty(actionTypeName)) return false;
                return actionTypeName == "MoveToMapCoordAction"
                    || actionTypeName == "VoteForMapCoordAction"
                    || actionTypeName == "VoteToMoveToNextActAction"
                    || actionTypeName == "ReadyToBeginEnemyTurnAction";
            }

            public static bool ShouldEnterP2ActionSenderScope(MegaCrit.Sts2.Core.GameActions.GameAction action, ulong p2Id)
            {
                if (action == null || p2Id == 0UL) return false;
                if (HybridRoomRoster.HasHybridRealMultiplayerBots()) return false;
                if (IsGlobalTransitionOrSyncBarrierActionName(action.GetType().Name)) return false;
                return action.OwnerId == p2Id;
            }

            public static void Prefix(MegaCrit.Sts2.Core.GameActions.GameAction __instance)
            {                if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

                try
                {
                    if (!TurnCoordinator.IsInCombat() || __instance == null) return;

                    // Directive #5.34 T0.5: Backend action executed output
                    if (TurnCoordinator.VerboseHotPathLogs) GD.Print(string.Format("[AiTeammate][Coord] backend-action-executed action={0} owner={1}", __instance.GetType().Name, __instance.OwnerId));

                    TurnCoordinator.CurrentExecutingActionInstance = __instance;
                    TurnCoordinator.CurrentExecutingActionOwnerNetId = __instance.OwnerId;

                    // Directive #5.48 Priority 2: Action cancellation path observation
                    __instance.BeforeCancelled += delegate(MegaCrit.Sts2.Core.GameActions.GameAction a)
                    {
                        GD.Print(string.Format("[AiTeammate][Coord] action-cancel-observed actionId={0} action={1} owner={2}",
                            a != null ? a.Id.ToString() : "null",
                            a != null ? a.GetType().Name : "unknown",
                            a != null ? a.OwnerId.ToString() : "0"));
                    };

                    ulong p2Id = TurnCoordinator.GetPlayer2NetId();
                    if (TurnCoordinator.FixedP1CombatControl && ShouldEnterP2ActionSenderScope(__instance, p2Id))
                    {
                        var scope = new P2SenderScopeState
                        {
                            HadPrevious = LocalContext.NetId.HasValue,
                            Previous = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0,
                            PreviousSuppressUi = ModEntry.SuppressControlSwitchUi
                        };
                        lock (P2SenderScopes) { P2SenderScopes[__instance] = scope; }
                        TurnCoordinator.P2ActionSenderScopeDepth++;
                        ModEntry.SuppressControlSwitchUi = true;
                        if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = p2Id; }
                        GD.Print("[AiTeammate][Coord] p2-action-sender-scope begin owner=P2 action=" + __instance.GetType().Name);
                    }

                    ulong p1Id = TurnCoordinator.GetPlayer1NetId();
                    if (p1Id != 0 && __instance.OwnerId == p1Id)
                    {
                        TurnCoordinator.IsP1ActionExecuting = true;
                        TurnCoordinator.P1ActionExecutingInstance = __instance;
                        if (!ObserverMode.IsObserverOnlyActive()) { MegaCrit.Sts2.Core.Context.LocalContext.NetId = p1Id; }
                    }
                }
                catch (Exception ex)
                {
                    BattleTraceRecorder.SafePrintErr("[AiTeammate][Attribution] ActionExecutionWindowPatch Prefix error: " + ex);
                }
            }

            public static void Postfix(MegaCrit.Sts2.Core.GameActions.GameAction __instance, Task __result)
            {
                if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

                try
                {
                    if (__result != null && __instance != null)
                    {
                        MegaCrit.Sts2.Core.GameActions.GameAction captured = __instance;
                        if (__result.IsCompleted)
                        {
                            AttributionPatches.ExitActionExecutionScope(captured, "execute-task-continue");
                        }
                        else
                        {
                            System.Threading.SynchronizationContext syncCtx = System.Threading.SynchronizationContext.Current;
                            if (syncCtx != null)
                            {
                                __result.ContinueWith(delegate(Task t)
                                {
                                    syncCtx.Post(delegate(object stateObj)
                                    {
                                        AttributionPatches.ExitActionExecutionScope(captured, "execute-task-continue");
                                    }, null);
                                }, TaskContinuationOptions.ExecuteSynchronously);
                            }
                            else
                            {
                                __result.ContinueWith(delegate(Task t)
                                {
                                    AttributionPatches.ExitActionExecutionScope(captured, "execute-task-continue");
                                }, TaskContinuationOptions.ExecuteSynchronously);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    BattleTraceRecorder.SafePrintErr("[AiTeammate][Attribution] ActionExecutionWindowPatch Postfix error: " + ex);
                }
            }
        }

        public static class ActionExecutionWindowExitPatch
        {
            public static void Postfix(MegaCrit.Sts2.Core.GameActions.GameAction action)
            {
                try
                {
                    if (ModAdaptiveLedger.Enabled && action is MegaCrit.Sts2.Core.GameActions.PlayCardAction)
                    {
                        var csProbe = CombatManager.Instance != null ? CombatManager.Instance.DebugOnlyGetState() : null;
                        CombatModCardProbe.CompletePlayProbe(csProbe, action);
                    }
                }
                catch { }
                if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

                AttributionPatches.ExitActionExecutionScope(action, "after-action-finished");
                // Directive #5.48 Priority 4: Ensure potion completion is processed upon action exit
                if (action is MegaCrit.Sts2.Core.GameActions.UsePotionAction && (TurnCoordinator.IsP2Target(action.OwnerId) || LocalSquadManager5_209.IsAiBotNetId(action.OwnerId)))
                {
                    var upa = action as MegaCrit.Sts2.Core.GameActions.UsePotionAction;
                    string status = action.State == MegaCrit.Sts2.Core.Entities.Actions.GameActionState.Canceled ? "canceled" : "completed";
                    TurnCoordinator.HandlePotionActionCompleted(upa, status, null);
                }
            }
        }



        public static class PlayCardActionAttributionPatch

        {

            private static readonly System.Reflection.FieldInfo TargetIdField = typeof(MegaCrit.Sts2.Core.GameActions.PlayCardAction).GetField("<TargetId>k__BackingField", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);



            public static void Prefix(MegaCrit.Sts2.Core.GameActions.PlayCardAction __instance)

            {
                try
                {
                    if (ModAdaptiveLedger.Enabled && TurnCoordinator.IsInCombat() && __instance != null)
                    {
                        var probePlayer = __instance.Player;
                        var probeCard = __instance.NetCombatCard != null ? __instance.NetCombatCard.ToCardModelOrNull() : null;
                        if (probePlayer != null && ModTextSemanticScorer.IsThirdPartyModEntity(probeCard))
                        {
                            var csProbe = CombatManager.Instance != null ? CombatManager.Instance.DebugOnlyGetState() : null;
                            CombatModCardProbe.BeginPlayProbe(csProbe, probePlayer, probeCard);
                        }
                    }
                }
                catch { }
                if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion


                try

                {

                    if (!TurnCoordinator.IsInCombat() || __instance == null) return;

                    var player = __instance.Player;

                    var target = __instance.Target;

                    MegaCrit.Sts2.Core.Models.CardModel card = null;

                    if (__instance.NetCombatCard != null)

                    {

                        card = __instance.NetCombatCard.ToCardModelOrNull();

                    }



                    if (player != null && player.Creature != null && card != null)

                    {

                        bool isSelfCard = (card.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.Self || card.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.None);

                        if (isSelfCard && target != null && target.Side == MegaCrit.Sts2.Core.Combat.CombatSide.Player)

                        {

                            if (target != player.Creature)

                            {

                                ulong fromId = (target.Player != null) ? target.Player.NetId : 0;

                                ulong toId = player.NetId;

                                GD.PrintErr(string.Format("[AiTeammate][Attribution] attribution-block: redirected PlayCardAction self-target from player {0} to action owner {1} (card={2})",

                                    fromId,

                                    toId,

                                    card.Id.ToString()));

                                if (TargetIdField != null)

                                {

                                    TargetIdField.SetValue(__instance, (uint?)player.Creature.CombatId);

                                }

                            }

                        }

                    }

                }

                catch (Exception ex)

                {

                    GD.PrintErr("[AiTeammate][Attribution] PlayCardActionAttributionPatch error: " + ex);

                }

            }

        }



        public static class PowerAttributionPatch

        {

            public static void Prefix(MegaCrit.Sts2.Core.GameActions.Multiplayer.PlayerChoiceContext choiceContext, MegaCrit.Sts2.Core.Models.PowerModel power, ref MegaCrit.Sts2.Core.Entities.Creatures.Creature target, decimal amount, MegaCrit.Sts2.Core.Entities.Creatures.Creature applier, MegaCrit.Sts2.Core.Models.CardModel cardSource, bool silent)

            {                if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion


                try
                {
                    if (HybridRoomRoster.HasHybridRealMultiplayerBots()) return;
                    if (cardSource == null) return;
                    if (!TurnCoordinator.IsInCombat()) return;



                    MegaCrit.Sts2.Core.Entities.Players.Player expectedOwner = null;

                    if (cardSource != null && cardSource.Owner != null)

                    {

                        expectedOwner = cardSource.Owner;

                    }

                    else if (TurnCoordinator.IsP1ActionExecuting)

                    {

                        var pca = TurnCoordinator.P1ActionExecutingInstance as MegaCrit.Sts2.Core.GameActions.PlayCardAction;

                        if (pca != null && pca.Player != null)

                        {

                            expectedOwner = pca.Player;

                        }

                    }



                    if (expectedOwner != null && expectedOwner.Creature != null)

                    {

                        bool isSelfBuffCard = (cardSource == null || cardSource.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.Self || cardSource.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.None);

                        if (isSelfBuffCard && target != null && target.Side == MegaCrit.Sts2.Core.Combat.CombatSide.Player)

                        {

                            if (target != expectedOwner.Creature)

                            {

                                ulong fromId = (target.Player != null) ? target.Player.NetId : 0;

                                ulong toId = expectedOwner.NetId;

                                GD.PrintErr(string.Format("[AiTeammate][Attribution] attribution-block: redirected self-buff {0} from player {1} to action owner {2} (card={3})",

                                    power != null ? power.GetType().Name : "unknown",

                                    fromId,

                                    toId,

                                    cardSource != null ? cardSource.Id.ToString() : "unknown"));

                                target = expectedOwner.Creature;

                            }

                        }

                    }

                }

                catch (Exception ex)

                {

                    GD.PrintErr("[AiTeammate][Attribution] PowerAttributionPatch error: " + ex);

                }

            }

        }



        public static class BlockAttributionPatch

        {

            public static void PrefixBlockVar(ref MegaCrit.Sts2.Core.Entities.Creatures.Creature creature, MegaCrit.Sts2.Core.Localization.DynamicVars.BlockVar blockVar, MegaCrit.Sts2.Core.Entities.Cards.CardPlay cardPlay, bool fast)
            {
                if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion
                CheckBlockTarget(ref creature, default(MegaCrit.Sts2.Core.ValueProps.ValueProp), cardPlay);
            }

            public static void PrefixDecimal(ref MegaCrit.Sts2.Core.Entities.Creatures.Creature creature, decimal amount, MegaCrit.Sts2.Core.ValueProps.ValueProp props, MegaCrit.Sts2.Core.Entities.Cards.CardPlay cardPlay, bool fast)
            {
                if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion
                CheckBlockTarget(ref creature, props, cardPlay);
            }

            private static void CheckBlockTarget(ref MegaCrit.Sts2.Core.Entities.Creatures.Creature creature, MegaCrit.Sts2.Core.ValueProps.ValueProp props, MegaCrit.Sts2.Core.Entities.Cards.CardPlay cardPlay)
            {
                try
                {
                    if (HybridRoomRoster.HasHybridRealMultiplayerBots()) return;
                    if ((props & MegaCrit.Sts2.Core.ValueProps.ValueProp.Unpowered) != 0) return;
                    if (cardPlay == null) return;
                    MegaCrit.Sts2.Core.Models.CardModel card = cardPlay.Card;
                    if (card == null) return;
                    if (!TurnCoordinator.IsInCombat()) return;

                    MegaCrit.Sts2.Core.Entities.Players.Player expectedOwner = card.Owner;
                    if (expectedOwner != null && expectedOwner.Creature != null)
                    {
                        bool isSelfCard = (card.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.Self || card.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.None);
                        if (isSelfCard && creature != null && creature.Side == MegaCrit.Sts2.Core.Combat.CombatSide.Player)
                        {
                            if (creature != expectedOwner.Creature)
                            {
                                ulong fromId = (creature.Player != null) ? creature.Player.NetId : 0;
                                ulong toId = expectedOwner.NetId;
                                BattleTraceRecorder.SafePrintErr(string.Format("[AiTeammate][Attribution] attribution-block: redirected self-block from player {0} to action owner {1} (card={2})",
                                    fromId,
                                    toId,
                                    card.Id.ToString()));
                                creature = expectedOwner.Creature;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    BattleTraceRecorder.SafePrintErr("[AiTeammate][Attribution] BlockAttributionPatch error: " + ex);
                }
            }

        }

    }



    public static class DraControlSwitchPatches

    {

        // Directive #5.13 T1 & T2: Intercept AlignContextForActionOwner

        public static bool AlignContextForActionOwnerPrefix(ulong playerId, string source)

        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion


            try

            {

                if (TurnCoordinator.IsInCombat())

                {

                    ulong p1Id = TurnCoordinator.GetPlayer1NetId();
                    bool isP1Recovery = (playerId == p1Id && TurnCoordinator.IsP1RecoverySource(source));
                    if (TurnCoordinator.IsP1ActionExecuting && !isP1Recovery)

                    {

                        GD.PrintErr(string.Format("[AiTeammate][Attribution] attribution-block: blocked AlignContextForActionOwner during P1 action execution window (target={0}, source={1})", playerId, source ?? "null"));

                        return false;

                    }



                    ulong p2Id = TurnCoordinator.GetPlayer2NetId();

                    if (isP1Recovery)
                    {
                        return true;
                    }

                    if ((p2Id != 0 && playerId == p2Id) || !SwitchSourceAuditor.IsInteractive(source))

                    {

                        return false; // Skip AlignContextForActionOwner completely: zero sender switch, zero drift warning!

                    }

                }

            }

            catch (Exception ex)

            {

                GD.PrintErr("[AiTeammate][Coord] AlignContextForActionOwnerPrefix error: " + ex);

            }

            return true;

        }



        public static bool SwitchControlledPlayerToPrefix(ulong playerId, string source, out bool __state)

        {

            __state = ModEntry.SuppressControlSwitchUi;
            if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent()) return true;  // #5.184 P0 / #5.264 singleplayer silence

            try

            {
                ulong p1Id = TurnCoordinator.GetPlayer1NetId();
                ulong localNetId = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0;
                ulong fromController = localNetId;
                ulong toController = playerId;
                string roomCombatState = TurnCoordinator.IsInCombat() ? "Combat" : (TurnCoordinator.IsInEventRoom() ? "EventRoom" : "OutOfCombat");
                bool eventAutoP2 = TurnCoordinator.IsInEventRoom() && TurnCoordinator.IsP2Target(playerId) && TurnCoordinator.IsAutoEventSource(source);

                if (eventAutoP2 && FlowCoordinator.P2EventManualTakeover)
                {
                    if (FlowCoordinator.ShouldLogEventController("event-auto-switch-allowed", source))
                        GD.Print(string.Format("[AiTeammate][Event] event-auto-switch-allowed source={0} target=P2 reason=manual-takeover", source ?? "unknown"));
                    return true;
                }

                // Directive #5.58-B Task 4: Audit control switches
                if (!eventAutoP2 || FlowCoordinator.ShouldLogEventController("control-switch-audit", source))
                    GD.Print(string.Format("[AiTeammate][Coord] control-switch-audit source={0} fromController={1} toController={2} localNetId={3} state={4}",
                        source ?? "unknown", fromController, toController, localNetId, roomCombatState));

                // Directive #5.17 T3: forced resolve before user-driven room/control leave.
                if (SwitchSourceAuditor.IsInteractive(source) && playerId != p1Id) TurnCoordinator.GuardPendingChoicesBeforeLeave("control-switch:" + (source ?? "unknown"));
                // Directive #5.14 T1: During room enter window, all non-interactive switches are deferred/blocked

                if (TurnCoordinator.IsEnteringRoom)

                {

                    if (!SwitchSourceAuditor.IsInteractive(source))

                    {

                        GD.PrintErr(string.Format("[AiTeammate][Coord] control-switch-deferred-during-room-enter source={0} target={1}", source ?? "null", playerId));

                        return false;

                    }

                }



                // Directive #5.63: Suppress non-interactive reward offer switches targeting P2
                bool isRewardOffer = string.Equals(source, "rewards-offer", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(source, "merged-rewards-offer", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(source, "merged-rewards-offer-from-combatroom", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(source, "merged-rewards-offer-from-rewardsset", StringComparison.OrdinalIgnoreCase) ||
                                     (source != null && source.StartsWith("rewards-offer", StringComparison.OrdinalIgnoreCase));

                if (isRewardOffer && TurnCoordinator.IsP2Target(playerId))
                {
                    GD.Print(string.Format("[AiTeammate][Coord] reward-offer-p2-switch-suppressed source={0} target=P2", source ?? "unknown"));
                    FlowCoordinator.EnsureP1PotionUiBound("reward-offer-switch-suppressed");
                    return false;
                }

                // Directive #5.31: EventRoom P1 Foreground Lock for Auto Event Sources (BEFORE non-combat return!)
                if (TurnCoordinator.IsInEventRoom())
                {
                    bool isAuto = TurnCoordinator.IsAutoEventSource(source);
                    bool isP2 = TurnCoordinator.IsP2Target(playerId);
                    if (isAuto && isP2)
                    {
                        if (FlowCoordinator.ShouldLogEventController("event-auto-switch-suppressed", source))
                            GD.Print(string.Format("[AiTeammate][Event] event-auto-switch-suppressed source={0} target=P2", source ?? "unknown"));

                        if (RunManager.Instance != null && RunManager.Instance.EventSynchronizer != null)
                        {
                            Player p2 = FlowCoordinator.GetPlayer2();
                            if (p2 != null)
                            {
                                FlowCoordinator.ResolveP2PendingEvent(RunManager.Instance.EventSynchronizer, p2);
                            }
                        }

                        ulong actual = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0;
                        if (p1Id != 0 && actual != p1Id)
                        {
                            TurnFlowPatches.SwitchControlToPlayer(p1Id, "wakuu-p1-restore:event-auto-suppressed", false);
                        }
                        ulong finalLocal = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0;
                        string finalCtrl = (actual == p1Id || (p1Id != 0 && finalLocal == p1Id)) ? "P1" : actual.ToString();
                        if (FlowCoordinator.ShouldLogEventController("event-room-final-controller", finalCtrl))
                            GD.Print(string.Format("[AiTeammate][Event] event-room-final-controller expected=P1 actual={0}", finalCtrl));

                        return false;
                    }
                }



                if (!TurnCoordinator.IsInCombat())
                {
                    if (FlowCoordinator.P2EventManualTakeover && TurnCoordinator.IsInEventRoom() && TurnCoordinator.IsP2Target(playerId))
                    {
                        if (FlowCoordinator.ShouldLogEventController("event-manual-p2-switch-allowed", source))
                            GD.Print(string.Format("[AiTeammate][Event] event-manual-p2-switch-allowed source={0} target=P2", source ?? "unknown"));
                        return true;
                    }
                    if (TurnCoordinator.IsFullRunP1ControlLockActive() && TurnCoordinator.IsP2Target(playerId))
                    {
                        GD.Print(string.Format("[AiTeammate][Coord] out-of-combat-p2-switch-blocked source={0} target={1}", source ?? "unknown", playerId));
                        return false;
                    }
                    ModEntry.SuppressControlSwitchUi = false;
                    return true;
                }

                if (TurnCoordinator.IsFixedP1CombatControlActive() && TurnCoordinator.IsP2Target(playerId))
                {
                    if (TurnCoordinator.IsTurnBootstrapSource(source))
                    {
                        ModEntry.SuppressControlSwitchUi = true;
                        TurnCoordinator.IsP2TurnBootstrapping = true;
                    }
                    else
                    {
                        GD.Print(string.Format("[AiTeammate][Coord] p2-foreground-switch-blocked source={0} target={1}", source ?? "unknown", playerId));
                        TurnCoordinator.LogFixedP1StateCheck("switch-blocked", playerId);
                        return false;
                    }
                }



                // Directive #5.58-B Task 2: P1 recovery requests must penetrate action execution window!
                bool isP1Recovery = (playerId == p1Id && TurnCoordinator.IsP1RecoverySource(source));
                if (TurnCoordinator.IsP1ActionExecuting && !isP1Recovery)

                {

                    GD.PrintErr(string.Format("[AiTeammate][Attribution] attribution-block: blocked SwitchControlledPlayerTo during P1 action execution window (target={0}, source={1})", playerId, source ?? "null"));

                    return false;

                }



                SwitchSourceAuditor.AuditSource(source);



                // Directive #5.13 T1: Root suppression: in combat, all non-interactive switches are blocked!

                if (!SwitchSourceAuditor.IsInteractive(source) && !isP1Recovery)

                {

                    if (TurnCoordinator.IsPlayer1Dead() && playerId == TurnCoordinator.GetPlayer2NetId())

                    {

                        return true;

                    }

                    return false;

                }



                if (SwitchSourceAuditor.ShouldSuppressControlSwitchUi(playerId, source))

                {

                    ModEntry.SuppressControlSwitchUi = true;

                }

                else

                {

                    ModEntry.SuppressControlSwitchUi = false;

                }

            }

            catch (Exception ex)

            {

                GD.PrintErr("[AiTeammate][Coord] SwitchControlledPlayerToPrefix error: " + ex);

            }

            return true;

        }



        public static void SwitchControlledPlayerToFinalizer(bool __state)

        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion


            ModEntry.SuppressControlSwitchUi = __state;

        }



        public static bool ApplyControlContextPrefix(string source, out bool __state)

        {

            __state = ModEntry.SuppressControlSwitchUi;
            if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent()) return true;  // #5.184 P0 / #5.264 singleplayer silence

            try

            {
                ulong localNetId = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0;
                ulong fromController = localNetId;
                string roomCombatState = TurnCoordinator.IsInCombat() ? "Combat" : (TurnCoordinator.IsInEventRoom() ? "EventRoom" : "OutOfCombat");

                // Directive #5.58-B Task 4: Audit apply control
                GD.Print(string.Format("[AiTeammate][Coord] apply-control-audit source={0} fromController={1} toController={2} localNetId={3} state={4}",
                    source ?? "unknown", fromController, fromController, localNetId, roomCombatState));

                // Directive #5.14 T1: During room enter window, all non-interactive switches are deferred/blocked

                if (TurnCoordinator.IsEnteringRoom)

                {

                    if (!SwitchSourceAuditor.IsInteractive(source))

                    {

                        GD.PrintErr(string.Format("[AiTeammate][Coord] control-switch-deferred-during-room-enter source={0} target={1}", source ?? "null", 0));

                        return false;

                    }

                }



                if (!TurnCoordinator.IsInCombat())
                {
                    if (string.Equals(source, "run-launched", StringComparison.OrdinalIgnoreCase))
                    {
                        TurnCoordinator.ResetRunStartIdentityToP1("run-launched");
                        return false;
                    }

                    TurnCoordinator.CheckAndRecoverRunIdentity("ApplyControlContext:" + (source ?? "unknown"));

                    if (TurnCoordinator.IsFullRunP1ControlLockActive())
                    {
                        ulong localCurrent = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0;
                        if (TurnCoordinator.IsP2Target(localCurrent) || (!SwitchSourceAuditor.IsInteractive(source) && !TurnCoordinator.IsP1RecoverySource(source)))
                        {
                            ulong p1Id = TurnCoordinator.GetPlayer1NetId();
                            if (localCurrent != 0 && localCurrent != p1Id && p1Id != 0)
                            {
                                TurnFlowPatches.SwitchControlToPlayer(p1Id, "wakuu-p1-restore:out-of-combat-apply", false);
                            }
                            GD.Print(string.Format("[AiTeammate][Coord] out-of-combat-p2-apply-blocked source={0} localCurrent={1}", source ?? "unknown", localCurrent));
                            return false;
                        }
                    }
                    ModEntry.SuppressControlSwitchUi = false;
                    return true;
                }

                bool p1Recovery = TurnCoordinator.IsP1RecoverySource(source);
                bool isBootstrap = TurnCoordinator.IsTurnBootstrapSource(source);
                if (TurnCoordinator.IsFixedP1CombatControlActive() && !p1Recovery)
                {
                    if (isBootstrap)
                    {
                        TurnCoordinator.IsP2TurnBootstrapping = true;
                        ModEntry.SuppressControlSwitchUi = true;
                        int round = TurnCoordinator.TurnNumber;
                        ulong p1Id = TurnCoordinator.GetPlayer1NetId();
                        ulong p2Id = TurnCoordinator.GetPlayer2NetId();
                        ulong currentControlledId = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0;
                        GD.Print(string.Format("[AiTeammate][Coord] p2-turn-bootstrap begin round={0} p1={1} p2={2} controller={3}", round, p1Id, p2Id, currentControlledId));
                    }
                    else
                    {
                        ulong currentControlledId = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0;
                        if (currentControlledId != 0 && TurnCoordinator.IsP2Target(currentControlledId))
                        {
                            GD.Print("[AiTeammate][Coord] p2-foreground-switch-blocked source=" + (source ?? "unknown") + " target=" + currentControlledId);
                            TurnCoordinator.LogFixedP1StateCheck("apply-blocked", currentControlledId);
                            return false;
                        }
                        if (!SwitchSourceAuditor.IsInteractive(source))
                        {
                            GD.Print("[AiTeammate][Coord] p2-foreground-switch-blocked source=" + (source ?? "unknown") + " target=implicit-P2");
                            TurnCoordinator.LogFixedP1StateCheck("apply-noninteractive-blocked", TurnCoordinator.GetPlayer2NetId());
                            return false;
                        }
                    }
                }



                // Directive #5.58-B Task 2: P1 recovery requests must penetrate action execution window!
                if (TurnCoordinator.IsP1ActionExecuting && !p1Recovery)

                {

                    GD.PrintErr(string.Format("[AiTeammate][Attribution] attribution-block: blocked ApplyControlContext during P1 action execution window (source={0})", source ?? "null"));

                    return false;

                }



                SwitchSourceAuditor.AuditSource(source);



                // Directive #5.13 T1: In combat, non-interactive ApplyControlContext is blocked if P1 alive

                if (!SwitchSourceAuditor.IsInteractive(source) && !p1Recovery && !isBootstrap)

                {

                    if (!TurnCoordinator.IsPlayer1Dead())

                    {

                        return false;

                    }

                }



                if (!__state)

                {

                    ulong currentControlledId = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0;

                    if (SwitchSourceAuditor.ShouldSuppressControlSwitchUi(currentControlledId, source))

                    {

                        ModEntry.SuppressControlSwitchUi = true;

                    }

                }

                else if (SwitchSourceAuditor.IsInteractive(source) && !TurnCoordinator.IsDeploying)

                {

                    ModEntry.SuppressControlSwitchUi = false;

                }

            }

            catch (Exception ex)

            {

                GD.PrintErr("[AiTeammate][Coord] ApplyControlContextPrefix error: " + ex);

            }

            return true;

        }



        // Directive #5.30: P2 Turn Bootstrap Postfix & Completion
        public static void ApplyControlContextPostfix(string source)
        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

            try
            {
                if (TurnCoordinator.IsP2TurnBootstrapping)
                {
                    int round = TurnCoordinator.TurnNumber;
                    ulong p1Id = TurnCoordinator.GetPlayer1NetId();
                    ulong p2Id = TurnCoordinator.GetPlayer2NetId();

                    TurnFlowPatches.RestorePlayer1ControlIfActive("wakuu-p1-restore:p2-turn-bootstrap", false);
                    GD.Print(string.Format("[AiTeammate][Coord] p2-turn-bootstrap end round={0} p1={1} p2={2} result=success", round, p1Id, p2Id));
                    TurnCoordinator.IsP2TurnBootstrapping = false;

                    Player p2 = FlowCoordinator.GetPlayer2();
                    bool hasAttack;
                    bool hasPlayable = p2 != null && TurnCoordinator.P2HasUsableCard(p2, out hasAttack);
                    if (p2 != null && !hasPlayable)
                    {
                        int handCount = (p2.PlayerCombatState != null && p2.PlayerCombatState.Hand != null && p2.PlayerCombatState.Hand.Cards != null) ? p2.PlayerCombatState.Hand.Cards.Count : 0;
                        int energy = p2.PlayerCombatState != null ? p2.PlayerCombatState.Energy : 0;
                        GD.Print(string.Format("[AiTeammate][Coord] p2-no-action turn={0} reason={1} hand={2} energy={3}", round, energy <= 0 ? "zero-energy" : "no-playable-cards", handCount, energy));
                        TurnCoordinator.EnqueueP2EndTurn(p2);
                    }
                }
            }
            catch (Exception ex)
            {
                GD.PrintErr("[AiTeammate][Coord] ApplyControlContextPostfix error: " + ex);
            }
        }

        public static void ApplyControlContextFinalizer(bool __state)

        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion


            ModEntry.SuppressControlSwitchUi = __state;

        }

    }



    public static class FullAutoPatches

    {

        public static void SetFullAutoSessionPrefix(bool value)

        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion


            try

            {

                if (!value && TurnCoordinator.FullAutoDisabledDumpCount < 2)

                {

                    TurnCoordinator.FullAutoDisabledDumpCount++;

                    GD.PrintErr("[AiTeammate][Coord] full-auto-disabled-by: SolverCombatSession.set_FullAutoEnabled(false)\n" + System.Environment.StackTrace);

                }

            }

            catch { }

        }



        public static void SetFullAutoControllerPrefix(object[] __args)

        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion


            try

            {

                if (__args != null && __args.Length > 0)

                {

                    object lastArg = __args[__args.Length - 1];

                    if (lastArg is bool && !(bool)lastArg)

                    {

                        if (TurnCoordinator.FullAutoDisabledDumpCount < 2)

                        {

                            TurnCoordinator.FullAutoDisabledDumpCount++;

                            GD.PrintErr("[AiTeammate][Coord] full-auto-disabled-by: SolverController.SetFullAuto(false)\n" + System.Environment.StackTrace);

                        }

                    }

                }

            }

            catch { }

        }

    }



    public static class ChoiceSuppressionPatches

    {

        [HarmonyPriority(Priority.Last)]

        public static void ShouldSelectLocalCardPostfix(Player player, ref bool __result)

        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion


            try

            {

                if (!TurnCoordinator.IsInCombat()) return;



                ulong p1NetId = TurnCoordinator.GetPlayer1NetId();

                ulong localNetId = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : p1NetId;



                // Insurance A: Never intercept if choice owner is local player or P1 (shop card removal, events, upgrades)

                if (player == null || player.NetId == p1NetId || player.NetId == localNetId)

                {

                    return;

                }



                __result = false;

            }

            catch { }

        }



        public static string ResolveSuppressedHandSelectPurpose(CardSelectorPrefs prefs, AbstractModel source)
        {
            string promptLower = LocalDuoHost.ExtractPrefsPromptText(prefs);
            string srcUpper = "";
            try
            {
                if (source != null && source.Id != null)
                {
                    srcUpper = source.Id.ToString().ToUpperInvariant();
                }
            }
            catch { }

            if (promptLower.Contains("upgrade") || promptLower.Contains("升级"))
            {
                return "upgrade";
            }
            if (promptLower.Contains("exhaust") || promptLower.Contains("消耗") ||
                srcUpper.Contains("EXHAUST") || srcUpper.Contains("BURNING_PACT") ||
                srcUpper.Contains("TRUE_GRIT") || srcUpper.Contains("FIEND_FIRE") ||
                srcUpper.Contains("SEVER_SOUL") || srcUpper.Contains("PURGE") ||
                srcUpper.Contains("RECYCLE") || srcUpper.Contains("PURITY"))
            {
                return "exhaust";
            }
            if (promptLower.Contains("discard") || promptLower.Contains("弃") ||
                promptLower.Contains("transform") || promptLower.Contains("变化") ||
                srcUpper.Contains("DISCARD") || srcUpper.Contains("SURVIVOR") ||
                srcUpper.Contains("PREPARED") || srcUpper.Contains("TRANSFORM") ||
                srcUpper.Contains("BEGONE"))
            {
                return "discard";
            }
            return "add_to_hand";
        }

        public static CardModel SelectBestSuppressedHandCard(CombatState state, Player owner, List<CardModel> candidates, string purpose)
        {
            if (candidates == null || candidates.Count == 0) return null;
            string p = string.IsNullOrEmpty(purpose) ? "add_to_hand" : purpose;
            bool isNegative = (p == "discard" || p == "exhaust" || p == "transform");

            if (state != null && owner != null)
            {
                try
                {
                    int remEnergy = (owner.PlayerCombatState != null) ? owner.PlayerCombatState.Energy : 0;
                    CardModel best = null;
                    double bestScore = double.MinValue;
                    for (int i = 0; i < candidates.Count; i++)
                    {
                        CardModel c = candidates[i];
                        if (c == null) continue;
                        double sc = LearnedValueStore.ScoreInCombatCardChoice(state, owner, c, p, remEnergy);
                        if (!isNegative && LocalDuoHost.IsCurseOrStatusOrUnplayableCard(c))
                        {
                            sc -= 500.0;
                        }
                        if (best == null || sc > bestScore)
                        {
                            best = c;
                            bestScore = sc;
                        }
                    }
                    if (best != null) return best;
                }
                catch { }
            }

            if (!isNegative)
            {
                for (int i = 0; i < candidates.Count; i++)
                {
                    CardModel c = candidates[i];
                    if (c != null && !LocalDuoHost.IsCurseOrStatusOrUnplayableCard(c))
                    {
                        return c;
                    }
                }
            }
            return candidates[0];
        }

        public static bool PlayerHandSelectCardsPrefix(

            CardSelectorPrefs prefs,

            Func<CardModel, bool> filter,

            AbstractModel source,

            ref Task<IEnumerable<CardModel>> __result)

        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion


            try

            {

                if (!TurnCoordinator.IsInCombat()) return true;



                ulong p1NetId = TurnCoordinator.GetPlayer1NetId();

                ulong localNetId = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : p1NetId;



                bool isP2Source = false;

                Player owner = null;



                if (source is CardModel)

                {

                    var card = (CardModel)source;

                    owner = card.Owner;

                    if (owner != null && owner.NetId != p1NetId && owner.NetId != localNetId)

                    {

                        isP2Source = true;

                    }

                }



                // If choice owner is local player or P1, NEVER intercept!

                if (owner != null && (owner.NetId == p1NetId || owner.NetId == localNetId))

                {

                    return true;

                }



                if (isP2Source || TurnCoordinator.IsDeploying)

                {

                    var cm = CombatManager.Instance;

                    var state = cm != null ? cm.DebugOnlyGetState() : null;

                    if (owner == null && state != null && state.Players != null && state.Players.Count >= 2)

                    {

                        owner = state.Players[state.Players.Count - 1];

                    }



                    if (owner != null && (owner.NetId == p1NetId || owner.NetId == localNetId))

                    {

                        return true;

                    }



                    List<CardModel> candidates = new List<CardModel>();

                    if (owner != null)

                    {

                        var handPile = PileType.Hand.GetPile(owner);

                        if (handPile != null && handPile.Cards != null)

                        {

                            foreach (var c in handPile.Cards)

                            {

                                if (c != null && (filter == null || filter(c)))

                                {

                                    candidates.Add(c);

                                }

                            }

                        }

                    }

                    List<CardModel> selected = new List<CardModel>();

                    if (candidates.Count > 0)

                    {

                        string purpose = ResolveSuppressedHandSelectPurpose(prefs, source);

                        CardModel bestCard = SelectBestSuppressedHandCard(state, owner, candidates, purpose);

                        if (bestCard != null)

                        {

                            selected.Add(bestCard);

                        }

                    }



                    string cardName = selected.Count > 0 ? (selected[0].Title ?? selected[0].Id.ToString()) : "none";

                    BattleTraceRecorder.SafePrint("[AiTeammate][Coord] Suppressed NPlayerHand.SelectCards UI for P2, returned candidate: " + cardName);

                    var tcs = new TaskCompletionSource<IEnumerable<CardModel>>();

                    tcs.SetResult(selected);

                    __result = tcs.Task;

                    return false;

                }

            }

            catch (Exception ex)

            {

                GD.PrintErr("[AiTeammate][Coord] PlayerHandSelectCardsPrefix error: " + ex);

            }

            return true;

        }



        // Directive #3.9.5: Overlay Master Gate (NOverlayStack.Push)

        public static DateTime LastOverlaySuppressedTime = DateTime.MinValue;
        public static DateTime LastP1ChoicePassThroughTime = DateTime.MinValue;



        public static Player ExtractScreenOwner(object screen)

        {

            if (screen == null) return null;

            try

            {

                var screenType = screen.GetType();

                var prop = AccessTools.Property(screenType, "Owner")

                    ?? AccessTools.Property(screenType, "Player")

                    ?? AccessTools.Property(screenType, "PlayerOwner");

                if (prop != null)

                {

                    var val = prop.GetValue(screen);

                    var p = val as Player;

                    if (p != null) return p;

                }



                var field = AccessTools.Field(screenType, "_owner")

                    ?? AccessTools.Field(screenType, "_player")

                    ?? AccessTools.Field(screenType, "player")

                    ?? AccessTools.Field(screenType, "owner");

                if (field != null)

                {

                    var val = field.GetValue(screen);

                    var p = val as Player;

                    if (p != null) return p;

                }

            }

            catch { }

            return null;

        }



        public static bool IsTerminalGameOverScreen(object screen)
        {
            if (screen == null) return false;
            string typeName = screen.GetType().Name;
            return typeName == "NGameOverScreen" ||
                   typeName == "GameOverScreen" ||
                   typeName == "NDefeatScreen" ||
                   typeName == "DefeatScreen" ||
                   typeName == "NVictoryScreen" ||
                   typeName == "VictoryScreen";
        }

        public static bool OverlayStackPushPrefix(object __instance, object screen)
        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion

            try
            {
                // Directive #5.54 T1: Terminal overlay whitelist - must check first before any suppression/owner checks
                if (IsTerminalGameOverScreen(screen))
                {
                    bool p1Dead;
                    bool p2Dead;
                    bool allDead = TurnCoordinator.AreAllPlayersDead(out p1Dead, out p2Dead);
                    TurnCoordinator.IsTerminalCombatFinalized = true;
                    TurnCoordinator.ClearAllP1Choices("terminal-game-over");
                    TurnCoordinator.DisarmIndependentP2Lifeline("terminal-overlay-allowed");
                    GD.Print(string.Format("[AiTeammate][Coord] terminal-overlay-allowed screen={0} reason=terminal-result p1-dead={1} p2-dead={2} all-dead={3}",
                        screen != null ? screen.GetType().Name : "null",
                        p1Dead,
                        p2Dead,
                        allDead));
                    return true;
                }

                if (RewardBackendFlow.AllowNativeRewardOverlay(screen)) return true;

                // Directive #3.9.2: Never suppress outside combat
                if (!TurnCoordinator.IsInCombat()) return true;

                // #5.190 Task 3: a finished fight is not a fight. After the Act-1 boss died the
                // lingering CombatRoom kept `IsInCombat()` true, so P1's own NRewardsScreen was
                // pushed into a suppressed state ("overlay-suppressed screen=NRewardsScreen") and
                // nobody ever resolved it. Once the combat is no longer live, overlays are P1's.
                if (!TurnCoordinator.IsCombatActuallyLive())
                {
                    GD.Print("[AiTeammate][Coord] overlay-allowed-combat-over screen=" + (screen != null ? screen.GetType().Name : "null"));
                    return true;
                }

                ulong p1NetId = TurnCoordinator.GetPlayer1NetId();
                ulong p2NetId = TurnCoordinator.GetPlayer2NetId();

                Player owner = ExtractScreenOwner(screen);
                var aqs = MegaCrit.Sts2.Core.Runs.RunManager.Instance != null
                    ? MegaCrit.Sts2.Core.Runs.RunManager.Instance.ActionQueueSet
                    : null;
                bool p1QueuePausedForChoice = aqs != null && p1NetId != 0 && aqs.ActionQueueIsPaused(p1NetId);
                bool anyBotQueuePausedForChoice = aqs != null && p2NetId != 0 && aqs.ActionQueueIsPaused(p2NetId);
                if (aqs != null && !anyBotQueuePausedForChoice)
                {
                    IRunState rsOvl = FlowCoordinator.GetRunState();
                    if (rsOvl != null && rsOvl.Players != null)
                    {
                        for (int oi = 0; oi < rsOvl.Players.Count; oi++)
                        {
                            Player op = rsOvl.Players[oi];
                            if (op != null && LocalSquadManager5_209.IsAiBot(op) && aqs.ActionQueueIsPaused(op.NetId))
                            {
                                anyBotQueuePausedForChoice = true;
                                break;
                            }
                        }
                    }
                }
                bool recentP1PassThrough = (DateTime.UtcNow - LastP1ChoicePassThroughTime).TotalSeconds < 2.5;

                bool isExplicitlyP1 =
                    (owner != null && owner.NetId == p1NetId) ||
                    TurnCoordinator.IsP1ActionExecuting ||
                    (p1NetId != 0 && TurnCoordinator.CurrentExecutingActionOwnerNetId == p1NetId) ||
                    recentP1PassThrough ||
                    (p1QueuePausedForChoice && !anyBotQueuePausedForChoice && TurnCoordinator.P2ActionSenderScopeDepth == 0);

                if (isExplicitlyP1 && (owner == null || !LocalSquadManager5_209.IsAiBot(owner)))
                {
                    GD.Print("[AiTeammate][Coord] overlay-allowed-p1 screen=" + (screen != null ? screen.GetType().Name : "null"));
                    return true;
                }

                bool isBotOwner = owner != null && (owner.NetId == p2NetId || LocalSquadManager5_209.IsAiBot(owner));
                bool isBotActivelyChoosing =
                    TurnCoordinator.P2ActionSenderScopeDepth > 0 ||
                    (p2NetId != 0 && TurnCoordinator.CurrentExecutingActionOwnerNetId == p2NetId) ||
                    LocalSquadManager5_209.IsAiBotNetId(TurnCoordinator.CurrentExecutingActionOwnerNetId) ||
                    anyBotQueuePausedForChoice;

                bool shouldSuppress = isBotOwner || (owner == null && isBotActivelyChoosing);

                if (shouldSuppress)
                {
                    var now = DateTime.UtcNow;
                    if (LastOverlaySuppressedTime != DateTime.MinValue && (now - LastOverlaySuppressedTime).TotalSeconds > 5.0)
                    {
                        GD.Print("[AiTeammate][Coord] overlay-failsafe-shown screen=" + (screen != null ? screen.GetType().Name : "null"));
                        return true;
                    }

                    LastOverlaySuppressedTime = now;
                    GD.Print("[AiTeammate][Coord] overlay-suppressed screen=" + (screen != null ? screen.GetType().Name : "null"));
                    return false;
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Coord] OverlayStackPushPrefix fail-open exception: " + ex);
            }
            return true;
        }
    }

    public static class SignalPlayerChoiceEndedGuardPatch
    {
        public struct SignalChoiceNetIdGuardState
        {
            public bool Swapped;
            public ulong? PrevNetId;
        }

        public static bool ShouldAlignP1NetIdForSignalChoiceEnded(
            ulong actionOwnerId,
            ulong p1NetId,
            bool isLocalDuoHostActive,
            bool isHybridRoom,
            bool isObserverOnly,
            ulong? currentLocalNetId)
        {
            if (isObserverOnly || !isLocalDuoHostActive || isHybridRoom) return false;
            if (p1NetId == 0UL || actionOwnerId != p1NetId) return false;
            return !currentLocalNetId.HasValue || currentLocalNetId.Value != p1NetId;
        }

        public static void GameActionPrefix(
            MegaCrit.Sts2.Core.GameActions.Multiplayer.GameActionPlayerChoiceContext __instance,
            out SignalChoiceNetIdGuardState __state)
        {
            __state = default(SignalChoiceNetIdGuardState);
            try
            {
                ulong ownerId = (__instance != null && __instance.Action != null) ? __instance.Action.OwnerId : 0UL;
                ulong p1NetId = TurnCoordinator.GetPlayer1NetId();
                if (ShouldAlignP1NetIdForSignalChoiceEnded(
                    ownerId,
                    p1NetId,
                    LocalDuoHost.IsLocalDuoHostActive,
                    HybridRoomRoster.HasHybridRealMultiplayerBots(),
                    ObserverMode.IsObserverOnlyActive(),
                    LocalContext.NetId))
                {
                    __state.PrevNetId = LocalContext.NetId;
                    __state.Swapped = true;
                    LocalContext.NetId = p1NetId;
                }
            }
            catch { }
        }

        public static void HookPrefix(
            MegaCrit.Sts2.Core.GameActions.Multiplayer.HookPlayerChoiceContext __instance,
            out SignalChoiceNetIdGuardState __state)
        {
            __state = default(SignalChoiceNetIdGuardState);
            try
            {
                ulong ownerId = (__instance != null && __instance.OwnerId.HasValue) ? __instance.OwnerId.Value : 0UL;
                ulong p1NetId = TurnCoordinator.GetPlayer1NetId();
                if (ShouldAlignP1NetIdForSignalChoiceEnded(
                    ownerId,
                    p1NetId,
                    LocalDuoHost.IsLocalDuoHostActive,
                    HybridRoomRoster.HasHybridRealMultiplayerBots(),
                    ObserverMode.IsObserverOnlyActive(),
                    LocalContext.NetId))
                {
                    __state.PrevNetId = LocalContext.NetId;
                    __state.Swapped = true;
                    LocalContext.NetId = p1NetId;
                }
            }
            catch { }
        }

        public static void Finalizer(SignalChoiceNetIdGuardState __state)
        {
            if (__state.Swapped)
            {
                LocalContext.NetId = __state.PrevNetId;
            }
        }
    }

    public static class WakuuPatches

    {

        private static object _emptyHoverTips;



        public static bool SkipGrantWakuuRelicsPrefix(ref Task __result)

        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion


            __result = Task.CompletedTask;

            return false;

        }



        public static bool DisableModifyMaxEnergyPrefix(Player player, decimal amount, ref decimal __result)

        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion


            __result = amount;

            return false;

        }



        public static bool SafeExtraHoverTipsPrefix(ref object __result)

        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion


            if (_emptyHoverTips == null)

            {

                var tipType = AccessTools.TypeByName("MegaCrit.Sts2.Core.HoverTips.IHoverTip");

                if (tipType != null)

                {

                    _emptyHoverTips = Array.CreateInstance(tipType, 0);

                }

            }

            __result = _emptyHoverTips;

            return false;

        }



        public static bool DisableWakuuAutoPlayPrefix(object relic, HookPlayerChoiceContext choiceContext, Player player, ref Task __result)

        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion


            __result = Task.CompletedTask;

            return false;

        }



        public static bool DisableWatchdogPrefix(ref bool __result)

        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion


            __result = false;

            return false;

        }

    }



    // Directive #5.87: CombatSolver is a single-player solver. Multiplayer-only ally/player-targeted
    // cards (CARD.INTERCEPT, CARD.MIMIC, ...) are simulated with CardPlay.Target == null, and
    // CardOnPlayMirrorContext.get_Target() throws InvalidOperationException("CardPlay has no target
    // creature.") in that case, which aborts the whole beam search (SEARCH_FAILURE ->
    // SearchTransitionException on replay). This prefix supplies a synthetic target at runtime.
    // CombatSolver.dll on disk is never modified.

    // Directive #5.98 Task 1: Pure in-memory runtime injection of all 22 CombatSolver patches
    public static class CombatSolverInMemoryPatcher
    {
        private static bool _applied = false;
        private static readonly object _lock = new object();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool VirtualProtect(IntPtr lpAddress, UIntPtr dwSize, uint flNewProtect, out uint lpflOldProtect);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        private struct PatchDef
        {
            public int FileOffset;
            public string ExpectedOrigHex;
            public string NewHex;
            public string Label;

            public PatchDef(int fileOffset, string expectedOrigHex, string newHex, string label)
            {
                FileOffset = fileOffset;
                ExpectedOrigHex = expectedOrigHex;
                NewHex = newHex;
                Label = label;
            }
        }

        private static byte[] HexToBytes(string hex)
        {
            int len = hex.Length;
            byte[] bytes = new byte[len / 2];
            for (int i = 0; i < len; i += 2)
            {
                bytes[i / 2] = Convert.ToByte(hex.Substring(i, 2), 16);
            }
            return bytes;
        }

        private static bool BytesEqual(byte[] a, int aOffset, byte[] b, int bOffset, int length)
        {
            for (int i = 0; i < length; i++)
            {
                if (a[aOffset + i] != b[bOffset + i]) return false;
            }
            return true;
        }

        private static readonly PatchDef[] Patches = new PatchDef[]
        {
            new PatchDef(0x67e9b, "282e06000a", "162a000000", "Patch 1: get_IsMultiplayerSession"),
            new PatchDef(0x69007, "330c288e1400066fde130006", "320c17000000000000000000", "Patch 2: BeginCombat"),
            new PatchDef(0x691c7, "3367", "3267", "Patch 3: ActivateTurnSetupResult"),
            new PatchDef(0x6cc2a, "4098000000", "3f98000000", "Patch 4: MonitorCombatPresence"),
            new PatchDef(0x6f627, "2e09", "2f09", "Patch 5: CanSolve"),
            new PatchDef(0x6e194, "7e05080004", "1600000000", "Patch 6a: StopFullAutoOnWorseResult"),
            new PatchDef(0x6e2a9, "7e03080004", "1600000000", "Patch 6b: StopFullAutoOnCombatEnd"),
            new PatchDef(0x6e322, "7e04080004", "1600000000", "Patch 6c: StopFullAutoOnDeathTurn"),
            new PatchDef(0x16ea21, "3307", "3207", "Patch 7: ToggleVisibilityFromShortcut"),
            new PatchDef(0xa5b27, "2e0b", "2f0b", "Patch 8: SolveCore"),
            new PatchDef(0x1a1fcc, "2e37", "2f37", "Patch 9: HandleMultiplayerScaling"),
            new PatchDef(0x186bff, "03027bf51600042e0b", "16162e100000000000", "Patch 10: CombatPredictionHistory.GetCounters"),
            new PatchDef(0x50ab1, "2e0c", "2f0c", "Patch 11: IsEligibleOpening"),
            new PatchDef(0x4efe5, "2e03", "2f03", "Patch 12: CombatReplayRecording.Start"),
            new PatchDef(0x509b7a, "4517ac74", "8b15ac74", "Patch 13: MethodSpec 0x2b0002e2 -> Enumerable.Last"),
            new PatchDef(0x363fc2, "9100", "9600", "Patch 14a: GetSinglePlayer public static"),
            new PatchDef(0x45715, "2e02", "2f02", "Patch 14b: GetSinglePlayer allow >=1"),
            new PatchDef(0x45719, "026fc008000a166fc908000a2a", "026fc008000a28e202002b002a", "Patch 14c: GetSinglePlayer return Last()"),
            new PatchDef(0x18c06d, "2e03", "2f03", "Patch 16a: CombatPredictionSimulator..ctor allow >=1"),
            new PatchDef(0x18c073, "6fc008000a166fc908000a", "6fc008000a28e202002b00", "Patch 16b: CombatPredictionSimulator..ctor Last()"),
            new PatchDef(0x1b45e2, "2e0b", "2f0b", "Patch 17a: PreCombatLiveStateSnapshot.Capture allow >=1"),
            new PatchDef(0x1b461a, "6fbf0d000a166fc908000a", "6fbf0d000a28e202002b00", "Patch 17b: PreCombatLiveStateSnapshot.Capture Last()"),
            new PatchDef(0x1ab6ac, "72fc230770038c8503001b6f3706000a6fc805000a722224077028fe05000a731b06000a7a", "2a000000000000000000000000000000000000000000000000000000000000000000000000", "Patch 18a: ForkMap.Register ret early"),
            new PatchDef(0x1ab84d, "72fc230770038c8503001b6f3706000a6fc805000a724824077028fe05000a731b06000a7a", "032a0000000000000000000000000000000000000000000000000000000000000000000000", "Patch 18b: ForkMap.RequireRemap ldarg.1; ret"),
            new PatchDef(0x7a678, "031a33090228931400060b2b45", "0228931400060b2b4900000000", "Patch 19: ApplyPerformancePreset"),
            new PatchDef(0x4ffcf, "288508000a", "2626261700", "Patch 20a: CombatRootSnapshot.Capture"),
            new PatchDef(0x50022, "288508000a", "2626261700", "Patch 20b: CombatRootSnapshot.Capture"),
            new PatchDef(0x6d948, "28090d0006", "2626160000", "Patch 21a: CompleteSearchCore SEARCH_STALE bypass"),
            new PatchDef(0x6d8b0, "166f43120006", "260000000000", "Patch 21b: CompleteSearchCore preserve FullAutoEnabled"),
            new PatchDef(0x69a27, "28ef0c0006120f1f331728d105000a120f724c29027028d205000a120f0728fd03002b120f28d605000a6fb60c00062a", "2b2e00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000", "Patch 22: RequestSearch early ret bypass")
        };

        public static void ApplyIfNeeded(Assembly csAsm)
        {
            if (_applied || csAsm == null) return;
            lock (_lock)
            {
                if (_applied) return;

                try
                {
                    Version csVer = null;
                    try { csVer = csAsm.GetName().Version; } catch { }
                    if (csVer == null || csVer.Major != 0 || csVer.Minor != 50 || csVer.Build != 1)
                    {
                        _applied = true;
                        BattleTraceRecorder.SafePrint(string.Format(
                            "[AiTeammate][MemPatch] Skipping 0.50.1 hardcoded PE byte patches for CombatSolver v{0}; relying on Harmony insurance guards.",
                            csVer != null ? csVer.ToString() : "unknown"));
                        return;
                    }

                    IntPtr baseAddr = IntPtr.Zero;
                    try
                    {
                        baseAddr = Marshal.GetHINSTANCE(csAsm.ManifestModule);
                    }
                    catch { }

                    if (baseAddr == IntPtr.Zero || baseAddr == (IntPtr)(-1))
                    {
                        try
                        {
                            if (!string.IsNullOrEmpty(csAsm.Location))
                            {
                                baseAddr = GetModuleHandle(csAsm.Location);
                            }
                        }
                        catch { }
                    }

                    if (baseAddr == IntPtr.Zero || baseAddr == (IntPtr)(-1))
                    {
                        try
                        {
                            baseAddr = GetModuleHandle("CombatSolver.dll");
                        }
                        catch { }
                    }

                    if (baseAddr == IntPtr.Zero || baseAddr == (IntPtr)(-1))
                    {
                        GD.PrintErr("[AiTeammate][MemPatch] Failed to resolve base address for CombatSolver assembly.");
                        return;
                    }

                    IntPtr textStart = IntPtr.Add(baseAddr, 0x2000);
                    int textSize = 0x7150C0;

                    uint oldProt;
                    if (!VirtualProtect(textStart, (UIntPtr)textSize, 0x40 /* PAGE_EXECUTE_READWRITE */, out oldProt))
                    {
                        int err = Marshal.GetLastWin32Error();
                        GD.PrintErr("[AiTeammate][MemPatch] VirtualProtect failed with error: " + err);
                        return;
                    }

                    byte[] textBytes = new byte[textSize];
                    Marshal.Copy(textStart, textBytes, 0, textSize);

                    int newlyPatched = 0;
                    int alreadyPatched = 0;
                    int mismatched = 0;

                    for (int pIdx = 0; pIdx < Patches.Length; pIdx++)
                    {
                        PatchDef p = Patches[pIdx];
                        int relOffset = p.FileOffset - 0x200;
                        byte[] exp = HexToBytes(p.ExpectedOrigHex);
                        byte[] rep = HexToBytes(p.NewHex);

                        if (BytesEqual(textBytes, relOffset, rep, 0, rep.Length))
                        {
                            alreadyPatched++;
                        }
                        else if (BytesEqual(textBytes, relOffset, exp, 0, exp.Length))
                        {
                            Marshal.Copy(rep, 0, IntPtr.Add(textStart, relOffset), rep.Length);
                            Array.Copy(rep, 0, textBytes, relOffset, rep.Length);
                            newlyPatched++;
                        }
                        else
                        {
                            mismatched++;
                            GD.PrintErr("[AiTeammate][MemPatch] MISMATCH at " + p.Label + " (file=0x" + p.FileOffset.ToString("X6") + ", rva=0x" + (p.FileOffset + 0x1E00).ToString("X6") + ")");
                        }
                    }

                    // Patch 15: scan-and-replace calls to LocalContext.GetMe(CombatState) (28 87 0A 00 0A) with GetSinglePlayer(CombatState) (28 EF 09 00 06)
                    byte[] needle = HexToBytes("28870a000a");
                    byte[] repl = HexToBytes("28ef090006");
                    int getMeCount = 0;

                    for (int i = 0; i <= textSize - 5; i++)
                    {
                        if (textBytes[i] == needle[0] && BytesEqual(textBytes, i, needle, 0, 5))
                        {
                            Marshal.Copy(repl, 0, IntPtr.Add(textStart, i), 5);
                            Array.Copy(repl, 0, textBytes, i, 5);
                            getMeCount++;
                            i += 4;
                        }
                    }

                    uint restoreProt;
                    VirtualProtect(textStart, (UIntPtr)textSize, oldProt, out restoreProt);

                    _applied = true;
                    GD.Print("[AiTeammate][MemPatch] CombatSolver in-memory patch complete: newlyPatched=" + newlyPatched + ", alreadyPatched=" + alreadyPatched + ", getMeReplaced=" + getMeCount + ", mismatched=" + mismatched);
                }
                catch (Exception ex)
                {
                    GD.PrintErr("[AiTeammate][MemPatch] ApplyIfNeeded exception: " + ex);
                }
            }
        }
    }

    // Directive #5.98 Task 2: Harmony runtime insurance fallback hooks for key CombatSolver entry points
    public static class CombatSolverInsurancePatches
    {
        // Directive #5.103: ThreadStatic active player override for multi-perspective simulation
        [ThreadStatic]
        public static object ActiveSimPlayerOverride;

        // Directive #5.105: Intercept LocalContext.GetMe on the active simulation thread only when ActiveSimPlayerOverride is set
        public static bool LocalContextGetMePrefix(ref Player __result)
        {
            if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent()) return true;   // #5.176 / #5.264 zero intrusion
            if (ActiveSimPlayerOverride != null)
            {
                Player p = ActiveSimPlayerOverride as Player;
                if (p != null)
                {
                    __result = p;
                    return false;
                }
            }
            return true;
        }

        public static bool IsMultiplayerSessionPrefix(ref bool __result)
        {            if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent()) return true;  // #5.184 P0 / #5.264 singleplayer silence

            __result = false;
            return false;
        }

        public static bool GetSinglePlayerPrefix(object __0, ref object __result)
        {            if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent()) return true;  // #5.184 P0 / #5.264 singleplayer silence

            try
            {
                if (ActiveSimPlayerOverride != null)
                {
                    __result = ActiveSimPlayerOverride;
                    return false;
                }
                CombatState state = __0 as CombatState;
                if (state != null && state.Players != null && state.Players.Count > 0)
                {
                    __result = state.Players[state.Players.Count - 1];
                    return false;
                }
                if (__0 != null)
                {
                    PropertyInfo prop = AccessTools.Property(__0.GetType(), "Players");
                    if (prop != null)
                    {
                        System.Collections.IList list = prop.GetValue(__0, null) as System.Collections.IList;
                        if (list != null && list.Count > 0)
                        {
                            __result = list[list.Count - 1];
                            return false;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                GD.PrintErr("[AiTeammate][MemPatch] GetSinglePlayerPrefix error: " + ex.Message);
            }
            return false;
        }

        public static Exception RegisterFinalizer(Exception __exception)
        {            if (ObserverMode.IsObserverOnlyActive()) return null;  // #5.184 P0 zero-intrusion

            return null;
        }

        public static Exception RequireRemapFinalizer(Exception __exception, object __0, ref object __result)
        {            if (ObserverMode.IsObserverOnlyActive()) return null;  // #5.184 P0 zero-intrusion

            if (__exception != null)
            {
                __result = __0;
                return null;
            }
            return null;
        }

        // Directive #5.104: Guard CombatRootSnapshot.Capture & PlayerTurnSetupCoordinator.RunSetupAsync
        private static MethodInfo _invokeOriginalSetupAsyncMethod;

        public static void SetInvokeOriginalSetupAsyncMethod(MethodInfo m)
        {
            _invokeOriginalSetupAsyncMethod = m;
        }

        public static void CombatRootSnapshotCapturePrefix(object __0)
        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

            try
            {
                FlowCoordinator.DeduplicatePlayerRelicReferences(FlowCoordinator.GetRunState(), "CombatRootSnapshot.Capture");
                CombatState cs = __0 as CombatState;
                if (cs != null && cs.Players != null)
                {
                    FlowCoordinator.DeduplicateRelicsInPlayerCollection(cs.Players, "CombatRootSnapshot.Capture.state");
                }
                else if (__0 != null)
                {
                    PropertyInfo prop = AccessTools.Property(__0.GetType(), "Players");
                    if (prop != null)
                    {
                        var players = prop.GetValue(__0, null) as System.Collections.IEnumerable;
                        if (players != null)
                        {
                            FlowCoordinator.DeduplicateRelicsInPlayerCollection(players, "CombatRootSnapshot.Capture.state");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Warn] CombatRootSnapshotCapturePrefix error: " + ex.Message);
            }
        }

        public static bool MadScienceCaptureRemainingCapacityPrefix(object __0, ref int __result)
        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion

            try
            {
                CombatState cs = __0 as CombatState;
                if (cs != null && cs.Players != null && cs.Players.Count > 1)
                {
                    __result = 0;
                    return false;
                }
            }
            catch
            {
            }
            return true;
        }

        public static bool HandleMultiplayerScalingPrefix(ref decimal __result)
        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion

            __result = 1m;
            return false;
        }

        public static Exception CombatRootSnapshotCaptureFinalizer(Exception __exception)
        {            if (ObserverMode.IsObserverOnlyActive()) return null;  // #5.184 P0 zero-intrusion

            if (__exception != null)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Warn] solver-root-capture-exception-suppressed: " + __exception.ToString());
                return null;
            }
            return null;
        }

        public static Exception SolverControllerBeginCombatFinalizer(Exception __exception)
        {            if (ObserverMode.IsObserverOnlyActive()) return null;  // #5.184 P0 zero-intrusion

            if (__exception != null)
            {
                GD.Print("[AiTeammate][Warn] solver-begin-combat-exception-suppressed: " + __exception.GetType().Name + ": " + __exception.Message);
                return null;
            }
            return null;
        }

        public static Exception RunSetupAsyncFinalizer(Exception __exception, object __0, object __1, object __2, object __3, ref System.Threading.Tasks.Task __result)
        {            if (ObserverMode.IsObserverOnlyActive()) return null;  // #5.184 P0 zero-intrusion

            if (__exception != null)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Warn] solver-root-capture-exception-suppressed: RunSetupAsync sync error (" + __exception.GetType().FullName + ": " + __exception.Message + "); falling back to InvokeOriginalSetupAsync");
                __result = InvokeOriginalSetupFallbackAsync(__0, __1, __2, __3);
                return null;
            }
            return null;
        }

        public static void RunSetupAsyncPostfix(object __0, object __1, object __2, object __3, ref System.Threading.Tasks.Task __result)
        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

            if (__result != null)
            {
                __result = GuardSetupTaskAsync(__result, __0, __1, __2, __3);
            }
        }

        private static async System.Threading.Tasks.Task GuardSetupTaskAsync(System.Threading.Tasks.Task originalTask, object manager, object turnState, object player, object choiceContext)
        {
            try
            {
                await originalTask;
                return;
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Warn] solver-root-capture-exception-suppressed: RunSetupAsync fault (" + ex.GetType().FullName + ": " + ex.Message + "); falling back to InvokeOriginalSetupAsync");
            }

            try
            {
                var fallback = InvokeOriginalSetupFallbackAsync(manager, turnState, player, choiceContext);
                if (fallback != null) await fallback;
            }
            catch (Exception exFallback)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Warn] solver-root-capture-fallback-failed: " + exFallback.Message);
            }
        }

        private static System.Threading.Tasks.Task InvokeOriginalSetupFallbackAsync(object manager, object turnState, object player, object choiceContext)
        {
            try
            {
                if (_invokeOriginalSetupAsyncMethod != null)
                {
                    object res = _invokeOriginalSetupAsyncMethod.Invoke(null, new object[] { manager, turnState, player, choiceContext });
                    return (res as System.Threading.Tasks.Task) ?? System.Threading.Tasks.Task.FromResult(0);
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Warn] InvokeOriginalSetupFallbackAsync error: " + ex.Message);
            }
            return System.Threading.Tasks.Task.FromResult(0);
        }
    }

    public static class CombatSolverMirrorFallbackPatches
    {
        private static int _targetFallbacks = 0;
        private static int _targetPlayerFallbacks = 0;
        private static PropertyInfo _ctxCardPlayProp;
        private static FieldInfo _ctxCardPlayField;
        private static PropertyInfo _cardPlayTargetProp;

        public static Type FindContextType()
        {
            try
            {
                Type direct = AccessTools.TypeByName("CombatSolver.Engine.InCombat.Mirrors.Cards.OnPlay.CardOnPlayMirrorContext");
                if (direct != null) return direct;
            }
            catch { }
            try
            {
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm == null || asm.IsDynamic) continue;
                    string name = null;
                    try { name = asm.GetName().Name; } catch { }
                    if (name == null || name.IndexOf("CombatSolver", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    Type[] types;
                    try { types = asm.GetTypes(); }
                    catch (ReflectionTypeLoadException rtle) { types = rtle.Types; }
                    catch { continue; }
                    if (types == null) continue;
                    foreach (Type t in types) if (t != null && t.Name == "CardOnPlayMirrorContext") return t;
                }
            }
            catch { }
            return null;
        }

        public static void TryInstall(Harmony harmony)
        {
            try
            {
                Type ctx = FindContextType();
                if (ctx == null)
                {
                    GD.PrintErr("[AiTeammate][Coord] CardOnPlayMirrorContext not found; ally-target mirror fallback disabled.");
                    return;
                }
                _ctxCardPlayProp = AccessTools.Property(ctx, "CardPlay");
                _ctxCardPlayField = AccessTools.Field(ctx, "<CardPlay>k__BackingField");
                MethodInfo targetGetter = AccessTools.PropertyGetter(ctx, "Target");
                if (targetGetter != null)
                {
                    harmony.Patch(targetGetter, new HarmonyMethod(typeof(CombatSolverMirrorFallbackPatches), "TargetPrefix"));
                    GD.Print("[AiTeammate][Coord] Hooked CardOnPlayMirrorContext.get_Target for ally-card null-target fallback.");
                }
                else GD.PrintErr("[AiTeammate][Coord] CardOnPlayMirrorContext.get_Target getter missing.");

                MethodInfo playerGetter = AccessTools.PropertyGetter(ctx, "TargetPlayer");
                if (playerGetter != null)
                {
                    harmony.Patch(playerGetter, new HarmonyMethod(typeof(CombatSolverMirrorFallbackPatches), "TargetPlayerPrefix"));
                    GD.Print("[AiTeammate][Coord] Hooked CardOnPlayMirrorContext.get_TargetPlayer for ally-card null-target fallback.");
                }
            }
            catch (Exception ex) { GD.PrintErr("[AiTeammate][Coord] CardOnPlayMirrorContext hook failed: " + ex.Message); }
        }

        public static bool TargetPrefix(object __instance, ref Creature __result)
        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion

            try
            {
                object cardPlay = GetCardPlay(__instance);
                if (cardPlay != null && GetPlayTarget(cardPlay) != null) return true;
                Creature fallback = ResolveFallbackCreature(__instance, cardPlay);
                if (fallback == null) return true;
                __result = fallback;
                _targetFallbacks++;
                if (_targetFallbacks <= 8 || (_targetFallbacks % 200) == 0)
                    GD.Print("[AiTeammate][Coord] cs-mirror-target-fallback count=" + _targetFallbacks + " card=" + DescribeCard(cardPlay) + " target=" + DescribeCreature(fallback));
                return false;
            }
            catch { return true; }
        }

        public static bool TargetPlayerPrefix(object __instance, ref Player __result)
        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion

            try
            {
                object cardPlay = GetCardPlay(__instance);
                if (cardPlay != null && GetPlayTarget(cardPlay) != null) return true;
                Player p = null;
                try { p = Member(cardPlay, "Player") as Player; } catch { }
                if (p == null)
                {
                    Creature c = ResolveFallbackCreature(__instance, cardPlay);
                    if (c != null) { try { p = c.Player; } catch { } }
                }
                if (p == null) return true;
                __result = p;
                _targetPlayerFallbacks++;
                if (_targetPlayerFallbacks <= 8 || (_targetPlayerFallbacks % 200) == 0)
                    GD.Print("[AiTeammate][Coord] cs-mirror-target-player-fallback count=" + _targetPlayerFallbacks + " card=" + DescribeCard(cardPlay));
                return false;
            }
            catch { return true; }
        }

        private static object GetCardPlay(object context)
        {
            try
            {
                if (context == null) return null;
                if (_ctxCardPlayProp != null) { try { return _ctxCardPlayProp.GetValue(context, null); } catch { } }
                if (_ctxCardPlayField != null) { try { return _ctxCardPlayField.GetValue(context); } catch { } }
                return Member(context, "CardPlay");
            }
            catch { return null; }
        }

        private static object GetPlayTarget(object cardPlay)
        {
            try
            {
                if (cardPlay == null) return null;
                if (_cardPlayTargetProp == null) _cardPlayTargetProp = AccessTools.Property(cardPlay.GetType(), "Target");
                if (_cardPlayTargetProp != null) { try { return _cardPlayTargetProp.GetValue(cardPlay, null); } catch { } }
                return Member(cardPlay, "Target");
            }
            catch { return null; }
        }

        private static Creature ResolveFallbackCreature(object context, object cardPlay)
        {
            try
            {
                object card = Member(cardPlay, "Card");
                if (card == null) card = Member(context, "OriginalCard");
                if (card == null) card = Member(context, "PreviewCard");

                object combatState = Member(context, "CombatState");
                object targetType = Member(card, "TargetType");
                string tt = targetType != null ? targetType.ToString() : "";
                if (tt.IndexOf("Enemy", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Creature enemy = FirstAlive(combatState, "HittableEnemies");
                    if (enemy == null) enemy = FirstAlive(combatState, "Enemies");
                    if (enemy != null) return enemy;
                }

                Creature self = PlayerCreature(Member(cardPlay, "Player"));
                if (self != null) return self;
                self = PlayerCreature(Member(card, "Owner"));
                if (self != null) return self;
                Creature anyPlayer = FirstAlive(combatState, "PlayerCreatures");
                if (anyPlayer != null) return anyPlayer;
                return FirstAlive(combatState, "Enemies");
            }
            catch { return null; }
        }

        private static Creature PlayerCreature(object player)
        {
            try
            {
                if (player == null) return null;
                return Member(player, "Creature") as Creature;
            }
            catch { return null; }
        }

        private static Creature FirstAlive(object combatState, string memberName)
        {
            try
            {
                if (combatState == null) return null;
                IEnumerable list = Member(combatState, memberName) as IEnumerable;
                if (list == null) return null;
                foreach (object item in list)
                {
                    Creature c = item as Creature;
                    if (c != null && c.IsAlive) return c;
                }
            }
            catch { }
            return null;
        }

        private static object Member(object obj, string name)
        {
            if (obj == null) return null;
            try
            {
                Type t = obj.GetType();
                PropertyInfo p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p != null) { try { return p.GetValue(obj, null); } catch { } }
                FieldInfo f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null) { try { return f.GetValue(obj); } catch { } }
            }
            catch { }
            return null;
        }

        private static string DescribeCard(object cardPlay)
        {
            try
            {
                object card = Member(cardPlay, "Card");
                if (card == null) return "unknown";
                object id = Member(card, "Id");
                return id != null ? id.ToString() : card.GetType().Name;
            }
            catch { return "unknown"; }
        }

        private static string DescribeCreature(Creature c)
        {
            try
            {
                if (c == null) return "null";
                object name = Member(c, "Name");
                return (name != null ? name.ToString() : c.GetType().Name) + "#" + c.GetHashCode();
            }
            catch { return "creature"; }
        }
    }

    public static class TurnFlowPatches

    {
        public static void PauseAfterNativeChoiceFailurePostfix(object host, object deployment, int turn, Exception failure)
        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

            try
            {
                TurnCoordinator.EnsureFullAutoEnabled();
                TurnCoordinator.IsDeploying = false;
                TurnCoordinator.MidDeployStartTime = DateTime.MinValue;
                TurnCoordinator.PendingNativeChoiceContinuation = true;
                TurnCoordinator.NativeChoiceFailureTime = DateTime.UtcNow;
                // Directive #5.89 T2: telemetry only - record the cause so greedy-trigger can name it.
                TurnCoordinator.P2GreedyTriggerHint = "choice-failure";
                TurnCoordinator.NoteSolverEvent("native-choice-failure");
                GD.Print(string.Format("[AiTeammate][Coord] solver-native-choice-recovery: caught PauseAfterNativeChoiceFailure on turn={0}, scheduling post-action continuation", turn));
            }
            catch (Exception ex)
            {
                GD.PrintErr("[AiTeammate][Coord] PauseAfterNativeChoiceFailurePostfix error: " + ex);
            }
        }


        public static bool SuppressControlSwitchUi

        {

            get { return ModEntry.SuppressControlSwitchUi; }

            set { ModEntry.SuppressControlSwitchUi = value; }

        }



        // Directive #3.9.5: Triple-hooking deployment pipeline entry points

        private static CombatState ResolveStateFromArgs(object[] args)
        {
            try { if (args != null) foreach (object arg in args) if (arg is CombatState) return (CombatState)arg; } catch { }
            try { return CombatManager.Instance != null ? CombatManager.Instance.DebugOnlyGetState() : null; } catch { return null; }
        }

        private static object ResolveResultFromArgs(object[] args)
        {
            if (args == null) return null;
            for (int i = args.Length - 1; i >= 0; i--)
            {
                object arg = args[i];
                if (arg == null || arg is CombatState) continue;
                try { if (TurnCoordinator.GetMemberValue(arg, "BestNode") != null || TurnCoordinator.GetMemberValue(arg, "Actions") != null || TurnCoordinator.GetMemberValue(arg, "ActionCount") != null) return arg; } catch { }
            }
            return null;
        }

        public static bool StartFullAutoDeploymentPrefix(object __instance, object[] __args)
        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion

            try
            {
                CombatState state = ResolveStateFromArgs(__args);
                if (state == null && CombatManager.Instance != null) state = CombatManager.Instance.DebugOnlyGetState();
                if (FlowCoordinator.CheckCombatReviewPause(state)) return false;

                TurnCoordinator.CacheDeploymentCall(TurnCoordinator.StartFullAutoDeploymentMethod, __args, "full-auto", TurnCoordinator.TurnNumber, __instance);

                object result = ResolveResultFromArgs(__args);
                TurnCoordinator.RecordDeploymentEntryTelemetry("full-auto", __args, result, state, __instance);
                // Directive #5.87: plan telemetry must be captured on every deployment entry, even when
                // CoordinationEnabled is false (DeployCurrentTurnPrefix returns before its own call).
                TurnCoordinator.RecordPlanTelemetry(__args, "StartFullAutoDeploymentPrefix");
                TurnCoordinator.BeginStartDeploymentCleanupWindow("full-auto");
                TurnCoordinator.ArmIndependentP2Lifeline("StartFullAutoDeployment");

                TurnCoordinator.DeploySeenThisTurn = true;

                // Directive #5.86 (Task 1B): the pending search result is being deployed, so the
                // recalculation request that armed RecalcRequestedThisTurn is satisfied. Without this
                // the end-turn audit kept reporting solverRecalculating=True long after P2 was done.
                TurnCoordinator.RecalcSucceeded = true;
                TurnCoordinator.PlanEmptyRecoveryInProgress = false;

                GD.Print("[AiTeammate][Coord] full-auto-deploy-enter turn=" + TurnCoordinator.TurnNumber + " method=" + (__instance != null ? __instance.GetType().FullName : "unknown"));
                TurnCoordinator.NoteSolverEvent("full-auto-deploy-enter");

            }

            catch (Exception ex)

            {

                GD.PrintErr("[AiTeammate][Coord] StartFullAutoDeploymentPrefix fail-open exception: " + ex);

            }

            return true;

        }



        public static bool StartDeploymentPrefix(object __instance, object[] __args)
        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion

            try
            {
                TurnCoordinator.CacheDeploymentCall(TurnCoordinator.StartDeploymentMethod, __args, "start-deploy", TurnCoordinator.TurnNumber, __instance);

                CombatState state = ResolveStateFromArgs(__args);
                object result = ResolveResultFromArgs(__args);
                TurnCoordinator.RecordDeploymentEntryTelemetry("start-deploy", __args, result, state, __instance);
                // Directive #5.87: capture the plan here too, and mark the upcoming internal
                // CancelDeployment/CompleteDeployment as pre-deploy cleanup rather than a real end.
                TurnCoordinator.RecordPlanTelemetry(__args, "StartDeploymentPrefix");
                TurnCoordinator.BeginStartDeploymentCleanupWindow("start-deploy");
                TurnCoordinator.ArmIndependentP2Lifeline("StartDeployment");

                TurnCoordinator.DeploySeenThisTurn = true;

                // Directive #5.86 (Task 1B): the pending search result is being deployed, so the
                // recalculation request that armed RecalcRequestedThisTurn is satisfied. Without this
                // the end-turn audit kept reporting solverRecalculating=True long after P2 was done.
                TurnCoordinator.RecalcSucceeded = true;
                TurnCoordinator.PlanEmptyRecoveryInProgress = false;
                TurnCoordinator.MidDeployStartTime = DateTime.UtcNow;
                TurnCoordinator.MidDeployHangTimeoutTriggered = false;
                TurnCoordinator.MidDeployHangCriticalTriggered = false;

                GD.Print("[AiTeammate][Coord] start-deploy-enter turn=" + TurnCoordinator.TurnNumber);

                if (TurnCoordinator.IsTerminalCombatFinalized || TurnCoordinator.AreAllPlayersDead())
                {
                    TurnCoordinator.LogTerminalCombatFinalized("all-players-dead");
                    TurnCoordinator.IsDeploying = false;
                    // Directive #5.87: aborted deploy never reaches DeployCurrentTurn; release the window.
                    TurnCoordinator.EndStartDeploymentCleanupWindow("start-deploy-aborted-terminal");
                    return false;
                }

                if (!TurnCoordinator.IsInCombat())
                {
                    TurnCoordinator.IsDeploying = true;
                    TurnCoordinator.DeployStartTime = DateTime.UtcNow;
                    return true;
                }

                // Directive #5.35 T1.1: CoordinationEnabled / WaitEnabled gate
                if (!TurnCoordinator.CoordinationEnabled || !TurnCoordinator.WaitEnabled)
                {
                    TurnCoordinator.IsDeploying = true;
                    TurnCoordinator.DeployStartTime = DateTime.UtcNow;
                    return true;
                }

                if (!TurnCoordinator.HasEvaluatedThisTurn)
                {
                    TurnCoordinator.EvaluatedPath = "prefix";
                    bool proceed = ProcessDeploymentEvaluation(state, result, __args);
                    if (!proceed)
                    {
                        TurnCoordinator.IsDeploying = false;
                        // Directive #5.87: waiting/held deploy never reaches DeployCurrentTurn.
                        TurnCoordinator.EndStartDeploymentCleanupWindow("start-deploy-aborted-eval");
                        return false;
                    }
                }

                TurnCoordinator.IsDeploying = true;
                TurnCoordinator.DeployStartTime = DateTime.UtcNow;
                return true;
            }
            catch (Exception ex)
            {
                GD.PrintErr("[AiTeammate][Coord] StartDeploymentPrefix fail-open exception: " + ex);
                TurnCoordinator.IsDeploying = true;
                TurnCoordinator.DeployStartTime = DateTime.UtcNow;
            }
            return true;
        }

        public static bool ProcessDeploymentEvaluation(CombatState state, object result, object[] args)
        {
            // Directive #5.35 T1.1: Direct pass-through if coordination or wait disabled
            if (!TurnCoordinator.CoordinationEnabled || !TurnCoordinator.WaitEnabled) return true;

            var cm = CombatManager.Instance;
            if (cm == null) return true;
            if (state == null) state = cm.DebugOnlyGetState();
            if (state == null || state.Players == null || state.Players.Count < 2) return true;

            var player1 = state.Players[0];
            var player2 = state.Players[state.Players.Count - 1];
            if (player1 == null || player2 == null) return true;
            if (player2.Creature == null || !player2.Creature.IsAlive) return true;
            if (player1.Creature == null || !player1.Creature.IsAlive) return true;

            if (TurnCoordinator.HasReleasedThisTurn)
            {
                TurnCoordinator.RecalcSucceeded = true;
                return true;
            }

            TurnCoordinator.HasEvaluatedThisTurn = true;
            string reason;
            var decision = TurnCoordinator.EvaluateDecision(cm, state, player1, player2, out reason);

            if (decision == CoordinatorDecision.Wait)
            {
                if (TurnCoordinator.HasEnemyHarmfulStatus(state) || TurnCoordinator.HasP2ReceivedBuffOrResources(state, player2))
                {
                    if (!TurnCoordinator.RecalcRequestedThisTurn)
                    {
                        // Directive #5.35 T1.2: DO NOT set RecalcRequestedThisTurn = true before RequestRecalculation!
                        TurnCoordinator.IsWaiting = false;
                        TurnCoordinator.HasReleasedThisTurn = true;
                        TurnCoordinator.LastReleaseTrigger = "enemy-already-debuffed";
                        GD.Print("[AiTeammate][Coord] eval-path=prefix decision=wait (enemy already debuffed during search window, requesting recalculation)");
                        TurnCoordinator.RequestRecalculation(state, "enemy-already-debuffed");
                        TurnCoordinator.IsDeploying = false; // Directive #5.35 T1.3: ensure IsDeploying is not hung
                        return false;
                    }
                    else
                    {
                        TurnCoordinator.IsWaiting = false;
                        TurnCoordinator.HasReleasedThisTurn = true;
                        TurnCoordinator.LastReleaseTrigger = "enemy-debuffed-present";
                        TurnCoordinator.RecalcSucceeded = true;
                        GD.Print("[AiTeammate][Coord] eval-path=prefix decision=immediate (enemy-debuffed-present, deploy cached)");
                        return true;
                    }
                }

                if (!TurnCoordinator.IsWaiting)
                {
                    TurnCoordinator.WaitStartTime = DateTime.UtcNow;
                }
                TurnCoordinator.IsWaiting = true;
                TurnCoordinator.HasReleasedThisTurn = false;
                GD.Print("[AiTeammate][Coord] eval-path=prefix decision=wait (" + reason + ")");
                TurnCoordinator.CleanHangingDeployment();
                TurnCoordinator.IsDeploying = false;
                return false;
            }
            else if (decision == CoordinatorDecision.ImmediateSetup)
            {
                TurnCoordinator.IsWaiting = false;
                TurnCoordinator.HasReleasedThisTurn = true;
                TurnCoordinator.RecalcSucceeded = true;
                GD.Print("[AiTeammate][Coord] eval-path=prefix decision=immediate reason=ai-setup (" + reason + ")");
                return true;
            }
            else // CoordinatorDecision.Immediate
            {
                TurnCoordinator.IsWaiting = false;
                TurnCoordinator.HasReleasedThisTurn = true;
                TurnCoordinator.RecalcSucceeded = true;
                GD.Print("[AiTeammate][Coord] eval-path=prefix decision=immediate (" + reason + ")");
                return true;
            }
        }

        public static bool DeployCurrentTurnPrefix(object __instance, object[] __args, ref Task __result)
        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion

            try
            {
                CombatState csReview = ResolveStateFromArgs(__args);
                if (csReview == null && CombatManager.Instance != null) csReview = CombatManager.Instance.DebugOnlyGetState();
                if (FlowCoordinator.CheckCombatReviewPause(csReview))
                {
                    __result = Task.CompletedTask;
                    return false;
                }

                // Directive #3.9.5: Hard requirement - first line unconditional prefix-enter log

                GD.Print("[AiTeammate][Coord] prefix-enter turn=" + TurnCoordinator.TurnNumber);
                TurnCoordinator.RecordDeploymentEntryTelemetry("deploy-current-turn", __args, ResolveResultFromArgs(__args), null, __instance);
                // Directive #5.87: this must run before the CoordinationEnabled gate below, otherwise a
                // coordination-disabled run never records plan-len/plan-card and everything downstream
                // (early-end detection, summaries) reports an empty plan that never existed.
                TurnCoordinator.RecordPlanTelemetry(__args, "DeployCurrentTurnPrefix");
                TurnCoordinator.EndStartDeploymentCleanupWindow("deploy-current-turn");
                TurnCoordinator.HasEnteredDeployCurrentTurnThisSession = true;
                int deployPlanCount = TurnCoordinator.GetPlanActionCount(__args);
                if (TurnCoordinator.PendingPotionContinuation || (TurnCoordinator.HasTriggeredPotionContinuationThisTurn && !TurnCoordinator.PotionContinuationDeployedThisTurn))
                {
                    TurnCoordinator.PotionContinuationDeployedThisTurn = true;
                    GD.Print(string.Format("[AiTeammate][Coord] p2-continuation-deploy-entry owner=P2 action-count={0}", deployPlanCount));
                }



                TurnCoordinator.DeploySeenThisTurn = true;

                // Directive #5.86 (Task 1B): the pending search result is being deployed, so the
                // recalculation request that armed RecalcRequestedThisTurn is satisfied. Without this
                // the end-turn audit kept reporting solverRecalculating=True long after P2 was done.
                TurnCoordinator.RecalcSucceeded = true;
                TurnCoordinator.PlanEmptyRecoveryInProgress = false;

                TurnCoordinator.HasEnteredDeployPrefixThisTurn = true;

                TurnCoordinator.ArmIndependentP2Lifeline("DeployCurrentTurn");



                // Directive #4.0: Coordination OFF -> Fallback to #1/#1.5 baseline:

                // DeployCurrentTurnPrefix 仅做切 P2（UI 压制）+放行，不评估、不压制部署、不 hold（EndPlayerTurnAction 钩直通）、门卫与 midturn 全停。

                if (!TurnCoordinator.CoordinationEnabled)

                {

                    var cmBaseline = CombatManager.Instance;

                    if (cmBaseline != null)

                    {

                        var stateBaseline = cmBaseline.DebugOnlyGetState();

                        if (stateBaseline != null && stateBaseline.Players != null && stateBaseline.Players.Count >= 2)

                        {

                            var p1Baseline = stateBaseline.Players[0];

                            var p2Baseline = stateBaseline.Players[stateBaseline.Players.Count - 1];

                            if (p2Baseline != null && p2Baseline.Creature != null && p2Baseline.Creature.IsAlive)

                            {

                                TurnCoordinator.IsDeploying = true;

                                TurnCoordinator.DeployStartTime = DateTime.UtcNow;

                                if (p1Baseline == null || p1Baseline.Creature == null || !p1Baseline.Creature.IsAlive)

                                {

                                    SwitchControlToPlayer(p2Baseline.NetId, "wakuu-aiteammate-deploy2p");

                                }

                                SetPlayerActionsDisabled(cmBaseline, true);

                                GD.Print("[AiTeammate] Deploying cards for Player 2 (" + p2Baseline.NetId + ") with zero context touch (coordination=OFF baseline).");

                            }

                        }

                    }

                    return true;

                }



                // 1. Cache deployment call with verified signature
                TurnCoordinator.CacheDeploymentCall(TurnCoordinator.DeployCurrentTurnMethod, __args, "deploy-current-turn", TurnCoordinator.TurnNumber, __instance);



                var cm = CombatManager.Instance;

                if (cm == null) return true;

                var state = cm.DebugOnlyGetState();

                if (state == null || state.Players == null || state.Players.Count < 2)

                    return true;



                var player1 = state.Players[0];

                var player2 = state.Players[state.Players.Count - 1];

                if (player2 == null || player2.Creature == null || !player2.Creature.IsAlive)

                    return true;

                // Directive #5.87: plan telemetry is captured at the top of this prefix now
                // (before the CoordinationEnabled gate), so no duplicate call here.



                if (player1 == null || player1.Creature == null || !player1.Creature.IsAlive)

                {

                    // Directive #3.9.1: Check for empty plan with physical cards before deploying

                    if (!TurnCoordinator.CheckEmptyPlanRecovery(state, player2, __args, ref __result))

                    {

                        TurnCoordinator.IsDeploying = false;

                        return false;

                    }



                    // Player 1 is dead: deploy immediately

                    TurnCoordinator.HasExecutedActionInDeployment = false;

                    TurnCoordinator.IsDeploying = true;

                    TurnCoordinator.DeployStartTime = DateTime.UtcNow;

                    SwitchControlToPlayer(player2.NetId, "wakuu-aiteammate-deploy2p");

                    SetPlayerActionsDisabled(cm, true);

                    GD.Print("[AiTeammate] Player 1 dead; switched context to Player 2 (" + player2.NetId + ") for CombatSolver deployment.");

                    return true;

                }



                // If not evaluated yet this turn, evaluate now!

                if (!TurnCoordinator.HasEvaluatedThisTurn)

                {

                    TurnCoordinator.EvaluatedPath = "prefix";

                    object currentResult = (__args != null && __args.Length > 2) ? __args[2] : null;

                    bool proceed = ProcessDeploymentEvaluation(state, currentResult, __args);

                    if (!proceed)

                    {

                        TurnCoordinator.IsDeploying = false;

                        __result = Task.CompletedTask;

                        return false;

                    }

                }



                // If waiting and not released, suppress deployment

                if (TurnCoordinator.IsWaiting && !TurnCoordinator.HasReleasedThisTurn)

                {

                    TurnCoordinator.IsDeploying = false;

                    __result = Task.CompletedTask;

                    return false;

                }



                // Directive #3.9.1: Check for empty plan with physical cards before deploying

                if (!TurnCoordinator.CheckEmptyPlanRecovery(state, player2, __args, ref __result))

                {

                    TurnCoordinator.IsDeploying = false;

                    return false;

                }



                TurnCoordinator.RecalcSucceeded = true;

                TurnCoordinator.HasExecutedActionInDeployment = false;

                TurnCoordinator.IsDeploying = true;

                TurnCoordinator.DeployStartTime = DateTime.UtcNow;



                if (TurnCoordinator.HasReleasedThisTurn)

                {

                    object currentResult = (__args != null && __args.Length > 2) ? __args[2] : ((__args != null && __args.Length > 1) ? __args[1] : null);

                    bool isFresh = currentResult != null && !object.ReferenceEquals(currentResult, TurnCoordinator.CachedDeployResult);

                    if (isFresh)

                    {

                        GD.Print("[AiTeammate][Coord] fresh-deploy generation=" + TurnCoordinator.CurrentRecalcGeneration + " timestamp=" + DateTime.UtcNow.ToString("HH:mm:ss.fff"));

                    }

                    else

                    {

                        GD.Print("[AiTeammate][Coord] Deploying after release trigger=" + (TurnCoordinator.LastReleaseTrigger ?? "cached") + " (cached plan)");

                    }

                }



                // Directive #5.13 T1: Zero context touch during P2 automated deployment

                SetPlayerActionsDisabled(cm, true);

                GD.Print("[AiTeammate] Deploying cards for Player 2 (" + player2.NetId + ") with zero context touch (P1 retains control).");

                return true;

            }

            catch (Exception ex)

            {

                // Fail-Open Guarantee: on any exception, deploy immediately!

                GD.PrintErr("[AiTeammate][Coord] DeployCurrentTurnPrefix fail-open exception: " + ex);

                TurnCoordinator.IsDeploying = true;

                TurnCoordinator.DeployStartTime = DateTime.UtcNow;

                try

                {

                    if (TurnCoordinator.IsPlayer1Dead())

                    {

                        var cm = CombatManager.Instance;

                        var state = cm != null ? cm.DebugOnlyGetState() : null;

                        if (state != null && state.Players != null && state.Players.Count >= 2)

                        {

                            var player2 = state.Players[state.Players.Count - 1];

                            if (player2 != null)

                            {

                                SwitchControlToPlayer(player2.NetId, "wakuu-aiteammate-deploy2p");

                                SetPlayerActionsDisabled(cm, true);

                            }

                        }

                    }

                }

                catch { }

                return true;

            }

        }



        // Directive #5.16 T1/T2: RequestSearchPrefix reentrancy guard

        public static bool RequestSearchPrefix()
        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion

            try
            {
                CombatState csLive = CombatManager.Instance != null ? CombatManager.Instance.DebugOnlyGetState() : null;
                if (FlowCoordinator.CheckCombatReviewPause(csLive))
                {
                    return false;
                }

                TurnCoordinator.ArmIndependentSearchHeartbeat("RequestSearchPrefix");

                // Directive #5.91 T1: enforce the CombatSolver per-layer time budget before every search.
                TurnCoordinator.EnsureOptimalCombatSolverSettings();

                // Directive #5.90 T1.3: every new search invalidates the "deployment already completed"
                // and "early end reported" latches. Without this the fresh search was declared stale on
                // its first tick (staleReason=deployment-already-completed) because
                // ResetTurnState("OnEndedTurnLocally") had set HasCompletedDeploymentThisTurn=true.
                TurnCoordinator.HasCompletedDeploymentThisTurn = false;
                TurnCoordinator.SolverEarlyEndReportedThisTurn = false;

                if (TurnCoordinator.IsSolverDeploying() || TurnCoordinator.IsDeploying)
                {
                    GD.Print("[AiTeammate][Coord] state_mismatch/search reentrancy guard: cancelling stale deployment session");
                    if (TurnCoordinator.CancelDeploymentMethod != null)
                    {
                        TurnCoordinator.CancelDeploymentMethod.Invoke(null, null);
                    }
                    TurnCoordinator.IsDeploying = false;
                    TurnCoordinator.CleanHangingDeployment();
                    TurnCoordinator.MidDeployStartTime = DateTime.MinValue;
                    TurnCoordinator.MidDeployHangTimeoutTriggered = false;
                    TurnCoordinator.MidDeployHangCriticalTriggered = false;
                }
            }
            catch (Exception ex)
            {
                GD.PrintErr("[AiTeammate][Coord] RequestSearchPrefix error: " + ex);
            }
            return true;
        }



        public static void CompleteDeploymentPostfix()

        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

            // Directive #5.87: SolverController.StartDeployment() calls CancelDeployment()/CompleteDeployment()
            // to clean up the previous session BEFORE it calls DeployCurrentTurn. That internal cleanup used
            // to look like a finished deployment with plan-len=-1, firing plan-empty-retry which reset the
            // solver state and cancelled the deployment that was just about to run.
            if (TurnCoordinator.IsStartDeploymentCleanupWindowActive())
            {
                GD.Print("[AiTeammate][Coord] complete-deployment-ignored reason=pre-start-deploy-cleanup");
                return;
            }

            TurnCoordinator.DisarmIndependentSearchHeartbeat("deployment-complete");

            if (TurnCoordinator.IsSuppressingCancelHook)

            {

                return;

            }

            Player p2Check = FlowCoordinator.GetPlayer2();
            if (TurnCoordinator.IsPreCombatOrLoading || (TurnCoordinator.P2TurnStartHandCount <= 0 && TurnCoordinator.GetPlayerHandCardCount(p2Check) == 0))
            {
                TurnCoordinator.IsDeploying = false;
                TurnCoordinator.MidDeployStartTime = DateTime.MinValue;
                GD.Print("[AiTeammate][Coord] complete-deployment-precombat-bypassed");
                return;
            }

            // Directive #3.6.5: Empty turn telemetry

            // Final turn summaries are emitted after deployment/recovery state is known.

            TurnCoordinator.IsDeploying = false;

            TurnCoordinator.HasCompletedDeploymentThisTurn = true;

            TurnCoordinator.MidDeployStartTime = DateTime.MinValue;

            TurnCoordinator.MidDeployHangTimeoutTriggered = false;

            TurnCoordinator.MidDeployHangCriticalTriggered = false;

            TurnCoordinator.DeploymentEndTime = DateTime.UtcNow;

            // Directive #5.92 T2.2: the deployment that consumed the 0-card plan is now fully finished,
            // so the solver no longer owns P2's turn. Run the continuation CheckP2EndTurnGate deferred
            // while IsDeploying was still true. Runs BEFORE the summary block below so that, when greedy
            // enqueues cards, DetectSolverEarlyEnd sees the deployment backlog and does not fire a
            // second plan-empty recalc against work that is already in flight.
            TurnCoordinator.TryRunPostDeployContinuation();

            try
            {
                var cmNow = CombatManager.Instance;
                var stNow = cmNow != null ? cmNow.DebugOnlyGetState() : null;
                var p2Now = stNow != null && stNow.Players != null && stNow.Players.Count > 1 ? stNow.Players[stNow.Players.Count - 1] : null;
                string reason = TurnCoordinator.P2TurnEndReason != "normal" ? TurnCoordinator.P2TurnEndReason : (TurnCoordinator.P2FallbackGreedyUsedThisTurn ? "fallback-greedy" : (TurnCoordinator.HasRetriedEmptyPlanThisTurn ? "plan-empty" : "normal"));
                bool hasPlayable;
                bool hasAttack;
                string earlyReason = TurnCoordinator.DetectSolverEarlyEnd(p2Now, out hasPlayable, out hasAttack);
                if (!string.IsNullOrEmpty(earlyReason))
                {
                    TurnCoordinator.UpdateSearchTelemetry("solver-early-end");
                    GD.Print(string.Format("[AiTeammate][Coord] solver-early-end reason={0} search-status={1} search-nodes={2} plan-len={3} playable={4} attack={5}", earlyReason, TurnCoordinator.P2SearchStatusThisTurn, TurnCoordinator.P2SearchNodesThisTurn, TurnCoordinator.P2PlanLengthThisTurn, hasPlayable, hasAttack));
                    TurnCoordinator.SolverEarlyEndReportedThisTurn = true;
                    if (earlyReason == "plan-empty")
                    {
                        if (TurnCoordinator.IsPlayer1Dead())
                        {
                            TurnCoordinator.CheckDeadP1ZeroProgressFallback("deploy-plan-empty-dead-p1");
                            reason = "plan-empty-dead-p1";
                        }
                        else if (!TurnCoordinator.HasRetriedEmptyPlanThisTurn)
                        {
                            TurnCoordinator.HasRetriedEmptyPlanThisTurn = true;
                            TurnCoordinator.P2PlanEmptyRecalcCountThisTurn++;
                            GD.Print("[AiTeammate][Coord] plan-empty-recalc-once");
                            TurnCoordinator.RequestRecalculation(stNow, "plan-empty-retry");
                            reason = "plan-empty";
                        }
                        else
                        {
                            if (hasPlayable && !TurnCoordinator.P2FallbackExecutedThisTurn)
                            {
                                TurnCoordinator.TriggerP2Fallback(p2Now, stNow);
                                reason = "fallback-greedy";
                            }
                            else
                            {
                                TurnCoordinator.P2FallbackExhaustedThisTurn = true;
                                TurnCoordinator.LogFallbackExhaustedSet("plan-empty-exhausted");
                                GD.Print(string.Format("[AiTeammate][Coord] p2-plan-empty-fallback-exhausted turn={0}", TurnCoordinator.TurnNumber));
                                TurnCoordinator.EnqueueP2EndTurn(p2Now);
                                reason = "plan-empty-exhausted";
                            }
                        }
                    }
                    else if (!TurnCoordinator.HasRetriedSolverEarlyEndThisTurn)
                    {
                        GD.Print("[AiTeammate][Coord] solver-early-end-recalc-once reason=" + earlyReason);
                        TurnCoordinator.RequestRecalculation(stNow, "solver-early-end-" + earlyReason);
                        reason = "cancel";
                    }
                    else
                    {
                        GD.Print("[AiTeammate][Coord] guard-override reason=" + earlyReason + " action=fallback-greedy");
                        if (!TurnCoordinator.P2FallbackGreedyUsedThisTurn) TurnCoordinator.TryFallbackGreedy(p2Now);
                        reason = TurnCoordinator.P2FallbackGreedyUsedThisTurn ? "fallback-greedy" : "cancel";
                    }
                }
                bool summaryReady = TurnCoordinator.P2PlayedCardsThisTurn > 0 || TurnCoordinator.P2ZeroActionProtectionFinalizedThisTurn || !hasPlayable || (p2Now != null && p2Now.PlayerCombatState != null && p2Now.PlayerCombatState.Energy <= 0);
                if (summaryReady)
                {
                    TurnCoordinator.P2ZeroActionProtectionFinalizedThisTurn = true;
                    TurnCoordinator.LogP2TurnSummary(reason);
                }
                else
                {
                    GD.Print("[AiTeammate][Coord] p2-summary-deferred turn=" + TurnCoordinator.TurnNumber + " reason=deployment-awaiting-action-execution");
                }
            }
            catch (Exception exSummary) { GD.PrintErr("[AiTeammate][Coord] p2 summary/fallback error: " + exSummary.Message); }



            // Directive #3.9.4: Arm Hold state if combat active and P2 has finished deployment

            if (TurnCoordinator.HoldEnabled && !TurnCoordinator.HasReleasedHoldThisTurn)

            {

                TurnCoordinator.HoldActive = true;

                TurnCoordinator.HoldStartTime = DateTime.UtcNow;

            }



            TurnCoordinator.MarkP1RestoreAfterP2Scope("complete-deployment");

        }



        public static void OnEndedTurnLocallyPostfix()
        {            if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent()) return;  // #5.184 P0 / #5.264 singleplayer silence

            AiTeammateUiToggleOverlay.MarkSearchTreeDirty();
            ulong endedOwner = TurnCoordinator.ResolveEndedTurnOwner();
            if (LocalSquadManager5_209.IsAiBotNetId(endedOwner))
            {
                TurnCoordinator.MarkP1RestoreAfterP2Scope("on-ended-turn-p" + endedOwner);
                GD.Print(string.Format("[AiTeammate][Coord] OnEndedTurnLocallyPostfix owner=P{0} restore-deferred scopeDepth={1}", endedOwner, TurnCoordinator.P2ActionSenderScopeDepth));
                bool allLivingAiEnded = true;
                CombatManager cmBotEnd = CombatManager.Instance;
                CombatState stBotEnd = cmBotEnd != null ? cmBotEnd.DebugOnlyGetState() : null;
                if (cmBotEnd != null && stBotEnd != null && stBotEnd.Players != null)
                {
                    for (int bi = 0; bi < stBotEnd.Players.Count; bi++)
                    {
                        Player bp = stBotEnd.Players[bi];
                        if (bp != null && LocalSquadManager5_209.IsAiBot(bp) && bp.Creature != null && bp.Creature.IsAlive && !cmBotEnd.IsPlayerReadyToEndTurn(bp))
                        {
                            allLivingAiEnded = false;
                            break;
                        }
                    }
                }
                if (allLivingAiEnded && TurnCoordinator.P2ActionSenderScopeDepth > 0 && !TurnCoordinator.IsPlayer2ActionInFlight(false))
                {
                    TurnCoordinator.ResetState("OnEndedTurnLocally:P" + endedOwner + "End");
                }
                TurnCoordinator.RefreshP1EndTurnButtonState("on-ended-turn-bot");
                return;
            }

            if (TurnCoordinator.IsDeploying || (TurnCoordinator.HasReleasedThisTurn && !TurnCoordinator.RecalcSucceeded) || (TurnCoordinator.HoldEnabled && TurnCoordinator.HoldActive))

            {

                var cm = CombatManager.Instance;

                var state = cm != null ? cm.DebugOnlyGetState() : null;

                if (state != null && state.Players != null && state.Players.Count >= 2)

                {

                    var p1 = state.Players[0];

                    if (p1 != null && cm.IsPlayerReadyToEndTurn(p1))

                    {

                        GD.Print("[AiTeammate][Coord] OnEndedTurnLocallyPostfix: P1 ended turn while P2 is deploying or on hold, releasing hold.");

                        TurnCoordinator.ReleaseHold("p1-end-turn");

                    }

                }

                GD.Print("[AiTeammate][Coord] OnEndedTurnLocallyPostfix: P2 is actively deploying, recalculating or on hold, deferring control restore.");

                return;

            }

            // Directive #5.90 T1.4: P1 pressing End Turn is NOT a P2 turn boundary. ResetTurnState wipes
            // P2's per-turn recovery latches AND sets HasCompletedDeploymentThisTurn = true mid-round,
            // which made IsSolverGenuinelyActive declare P2's live search stale
            // (staleReason=deployment-already-completed) and fire greedy while solverActive=True.
            // Placed AFTER the deploy/hold block on purpose: when P2 really is deploying, that block's
            // hold-release + deferred-restore behaviour must still win.
            ulong p1IdEnd = TurnCoordinator.GetPlayer1NetId();
            if (p1IdEnd != 0 && endedOwner == p1IdEnd && TurnCoordinator.IsPlayPhase())
            {
                var cmP1End = CombatManager.Instance;
                var stP1End = cmP1End != null ? cmP1End.DebugOnlyGetState() : null;
                bool anyLivingBotUnready = false;
                if (cmP1End != null && stP1End != null && stP1End.Players != null)
                {
                    for (int bi = 0; bi < stP1End.Players.Count; bi++)
                    {
                        Player bp = stP1End.Players[bi];
                        if (bp != null && LocalSquadManager5_209.IsAiBot(bp) && bp.Creature != null && bp.Creature.IsAlive && !cmP1End.IsPlayerReadyToEndTurn(bp))
                        {
                            anyLivingBotUnready = true;
                            break;
                        }
                    }
                }
                if (anyLivingBotUnready)
                {
                    GD.Print("[AiTeammate][Coord] on-ended-turn-locally p1-ended-mid-round: preserving P2 turn state turn=" + TurnCoordinator.TurnNumber);
                    RestorePlayer1ControlIfActive("wakuu-p1-restore-after-p1-end", true);
                    return;
                }
            }

            TurnCoordinator.ResetTurnState("OnEndedTurnLocally");

            RestorePlayer1ControlIfActive("wakuu-p1-restore-after-p1-end", true);

        }



        public static void RestorePlayer1ControlIfActive(string source, bool internalP1Recovery = true)

        {

            try

            {
                // Directive #5.57: Diagnostic log for fixed P1 UI restore
                string phaseName = TurnCoordinator.GetCurrentCombatPhaseString();
                if (TurnCoordinator.VerboseHotPathLogs) GD.Print(string.Format("[AiTeammate][Coord] fixed-p1-ui-restore phase={0} source={1}", phaseName, source ?? "unknown"));

                if (internalP1Recovery && TurnCoordinator.P2ActionSenderScopeDepth > 0)
                {
                    TurnCoordinator.MarkP1RestoreAfterP2Scope(source ?? "restore-request");
                    GD.Print("[AiTeammate][Coord] p1-restore-deferred scopeDepth=" + TurnCoordinator.P2ActionSenderScopeDepth + " source=" + (source ?? "unknown"));
                    return;
                }

                var cm = CombatManager.Instance;
                var state = cm != null ? cm.DebugOnlyGetState() : null;

                if (cm == null || state == null || !TurnCoordinator.IsInCombat())
                {
                    ulong p1IdOut = TurnCoordinator.GetPlayer1NetId();
                    if (p1IdOut != 0)
                    {
                        if (TurnCoordinator.P2ActionSenderScopeDepth == 0 && LocalContext.NetId.HasValue && LocalContext.NetId.Value != p1IdOut)
                        {
                            if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = p1IdOut; }
                            SwitchControlToPlayer(p1IdOut, "wakuu-p1-restore:" + (source ?? "out-of-combat"), true, true);
                        }
                    }
                    return;
                }

                if (state.Players == null || state.Players.Count < 2)
                    return;

                var player1 = state.Players[0];

                if (player1 == null || player1.Creature == null || !player1.Creature.IsAlive)

                {

                    // Player 1 is dead. Switch logical control to Player 2 unsuppressed and bind EndTurnButton to Player 2

                    var player2 = state.Players[state.Players.Count - 1];

                    if (player2 != null && player2.Creature != null && player2.Creature.IsAlive)

                    {

                        SwitchControlToPlayer(player2.NetId, "wakuu-player1-dead", false);

                        if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = player2.NetId; }



                        if (!cm.IsPlayerReadyToEndTurn(player2))

                        {

                            SetPlayerActionsDisabled(cm, false);

                        }



                        var room = NCombatRoom.Instance;

                        var combatUi = room != null ? room.Ui : null;

                        if (combatUi != null && combatUi.EndTurnButton != null)

                        {

                            var playerHandField = AccessTools.Field(combatUi.EndTurnButton.GetType(), "_playerHand");

                            if (playerHandField != null)

                            {

                                var p2HandPile = PileType.Hand.GetPile(player2);

                                playerHandField.SetValue(combatUi.EndTurnButton, p2HandPile);

                            }

                        }



                        GD.Print("[AiTeammate] Player 1 is dead. Bound combat UI & EndTurnButton to Player 2 (" + player2.NetId + ").");

                    }

                    return;

                }



                ulong p1Id = TurnCoordinator.GetPlayer1NetId();
                ulong localBefore = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0;

                if (localBefore == p1Id && TurnCoordinator.P1InputLockDepth == 0 && !internalP1Recovery)
                {
                    return;
                }

                if (localBefore != p1Id)
                {
                    SwitchControlToPlayer(player1.NetId, source, true, internalP1Recovery);
                }

                ulong localAfter = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0;

                // Directive #5.58-B Task 2: Ensure LocalContext is aligned to P1
                if (TurnCoordinator.FixedP1CombatControl && p1Id != 0 && localAfter != p1Id)
                {
                    if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = p1Id; }
                    localAfter = p1Id;
                }

                GD.Print(string.Format("[AiTeammate][Coord] p1-restore-completed source={0} beforeLocal={1} afterLocal={2}",
                    source ?? "unknown", localBefore, localAfter));

                // Directive #5.58-C & #5.60: Reliably clear input lock if P1 is alive and not ready to end turn
                TurnCoordinator.P1InputLockDepth = 0;
                if (!cm.IsPlayerReadyToEndTurn(player1) && !TurnCoordinator.IsP1ActionExecuting)

                {

                    SetPlayerActionsDisabled(cm, false);

                }

                RefreshPlayer1CombatUiMinimal(cm, state, player1);

                TurnCoordinator.RefreshPlayerHandVisuals(state);

                if (TurnCoordinator.FixedP1CombatControl) TurnCoordinator.LogFixedP1StateCheck("restore-p1");
                LogP1RestoreResult(cm, state, player1, source);

            }

            catch (Exception ex)

            {

                GD.PrintErr("[AiTeammate] RestorePlayer1ControlIfActive error: " + ex);

            }

        }



        private static void LogP1RestoreResult(CombatManager cm, CombatState state, Player player1, string source)
        {
            try
            {
                object phase = TurnCoordinator.GetMemberValue(state, "CombatPhase") ?? TurnCoordinator.GetMemberValue(state, "Phase") ?? TurnCoordinator.GetMemberValue(cm, "Phase");
                object disabled = TurnCoordinator.GetMemberValue(cm, "PlayerActionsDisabled");
                bool ready = player1 != null && cm != null && cm.IsPlayerReadyToEndTurn(player1);
                string buttonState = "unknown";
                var room = NCombatRoom.Instance;
                var ui = room != null ? room.Ui : null;
                var button = ui != null ? ui.EndTurnButton : null;
                if (button != null)
                {
                    object value = TurnCoordinator.GetMemberValue(button, "_state") ?? TurnCoordinator.GetMemberValue(button, "State");
                    if (value != null) buttonState = value.ToString();
                }
                GD.Print(string.Format("[AiTeammate][Coord] p1-restore-result source={0} action-owner={1} scopeDepth={2} LocalContext={3} phase={4} p1-ready={5} PlayerActionsDisabled={6} button-state={7}",
                    source ?? "unknown", TurnCoordinator.CurrentExecutingActionOwnerNetId, TurnCoordinator.P2ActionSenderScopeDepth,
                    LocalContext.NetId.HasValue ? LocalContext.NetId.Value.ToString() : "none",
                    phase ?? "unknown", ready, disabled ?? "unknown", buttonState));
            }
            catch (Exception ex) { GD.PrintErr("[AiTeammate][Coord] p1-restore-result failed: " + ex.Message); }
        }

        public static void RefreshPlayer1CombatUiMinimal()

        {

            try

            {
                if (TurnCoordinator.P2ActionSenderScopeDepth > 0)
                {
                    TurnCoordinator.MarkP1RestoreAfterP2Scope("refresh-request");
                    GD.Print("[AiTeammate][Coord] p1-refresh-deferred scopeDepth=" + TurnCoordinator.P2ActionSenderScopeDepth);
                    return;
                }

                var cm = CombatManager.Instance;

                var state = cm != null ? cm.DebugOnlyGetState() : null;

                var p1 = (state != null && state.Players != null && state.Players.Count > 0) ? state.Players[0] : null;

                RefreshPlayer1CombatUiMinimal(cm, state, p1);

            }

            catch { }

        }



        private static void RefreshPlayer1CombatUiMinimal(CombatManager cm, CombatState state, Player player1)

        {

            try

            {

                if (player1 == null || player1.Creature == null || !player1.Creature.IsAlive)

                {

                    return;

                }



                var room = NCombatRoom.Instance;

                var combatUi = room != null ? room.Ui : null;

                if (combatUi != null)

                {

                    // 1. Refresh pile counts to Player 1

                    try

                    {

                        if (combatUi.DrawPile != null)

                        {

                            combatUi.DrawPile.Initialize(player1);

                        }

                        if (combatUi.DiscardPile != null)

                        {

                            combatUi.DiscardPile.Initialize(player1);

                        }

                        if (combatUi.ExhaustPile != null)

                        {

                            combatUi.ExhaustPile.Initialize(player1);

                        }

                    }

                    catch (Exception exPiles)

                    {

                        GD.PrintErr("[AiTeammate] RefreshPlayer1CombatUiMinimal pile init error: " + exPiles.Message);

                    }



                    // 2. Ensure EndTurnButton references Player 1's hand pile

                    try

                    {

                        var handPile = PileType.Hand.GetPile(player1);

                        if (combatUi.EndTurnButton != null && handPile != null)

                        {

                            var playerHandField = AccessTools.Field(combatUi.EndTurnButton.GetType(), "_playerHand");

                            if (playerHandField != null)

                            {

                                playerHandField.SetValue(combatUi.EndTurnButton, handPile);

                            }

                        }

                    }

                    catch (Exception exBtn)

                    {

                        GD.PrintErr("[AiTeammate] RefreshPlayer1CombatUiMinimal EndTurnButton hand error: " + exBtn.Message);

                    }

                }



                // 3. Refresh Player 1 hand card energy cost colors

                TurnCoordinator.RefreshPlayerHandVisuals(state);

            }

            catch (Exception ex)

            {

                GD.PrintErr("[AiTeammate] RefreshPlayer1CombatUiMinimal general error: " + ex);

            }

        }



        public static void SwitchControlToPlayer(ulong targetNetId, string source, bool suppressUi = true, bool allowP1Recovery = false)

        {
            if (ObserverMode.IsObserverOnlyActive()) return; // #5.183 P0: observer must never seize control
            ulong p1CheckId = TurnCoordinator.GetPlayer1NetId();
            bool isP1Restore = allowP1Recovery
                || (targetNetId != 0 && p1CheckId != 0 && targetNetId == p1CheckId)
                || (!string.IsNullOrEmpty(source) && (source.IndexOf("run-start", StringComparison.OrdinalIgnoreCase) >= 0 || source.IndexOf("p1-restore", StringComparison.OrdinalIgnoreCase) >= 0));
            if (TurnCoordinator.IsInCombat() && (TurnCoordinator.IsTerminalCombatFinalized || TurnCoordinator.AreAllPlayersDead()))
            {
                TurnCoordinator.LogTerminalCombatFinalized("all-players-dead");
                return;
            }
            if (!TurnCoordinator.IsInCombat() && !isP1Restore && (TurnCoordinator.IsTerminalCombatFinalized || TurnCoordinator.AreAllPlayersDead()))
            {
                TurnCoordinator.LogTerminalCombatFinalized("all-players-dead");
                return;
            }

            if (string.IsNullOrEmpty(source) || !source.StartsWith("wakuu-", StringComparison.OrdinalIgnoreCase))

            {

                source = "wakuu-" + (source ?? "aiteammate");

            }
            if (allowP1Recovery && targetNetId == TurnCoordinator.GetPlayer1NetId() && !TurnCoordinator.IsP1RecoverySource(source))
            {
                source = "wakuu-p1-restore:" + source;
            }

            if (TurnCoordinator.IsInEventRoom() && TurnCoordinator.IsP2Target(targetNetId) && TurnCoordinator.IsAutoEventSource(source))
            {
                GD.Print(string.Format("[AiTeammate][Event] event-auto-switch-suppressed source={0} target=P2", source ?? "unknown"));
                return;
            }

            if (TurnCoordinator.IsFullRunP1ControlLockActive() && TurnCoordinator.IsP2Target(targetNetId) && !(TurnCoordinator.IsInCombat() && TurnCoordinator.IsTurnBootstrapSource(source)))
            {
                GD.Print("[AiTeammate][Coord] p2-foreground-switch-blocked source=" + (source ?? "unknown") + " target=" + targetNetId);
                TurnCoordinator.LogFixedP1StateCheck("direct-switch-blocked", targetNetId);
                return;
            }



            // Directive #5.14 T1: Room enter window control switch ban

            if (TurnCoordinator.IsEnteringRoom)

            {

                bool isModSource = !SwitchSourceAuditor.IsInteractive(source) || (source != null && source.StartsWith("wakuu-", StringComparison.OrdinalIgnoreCase));

                if (isModSource)

                {

                    GD.PrintErr(string.Format("[AiTeammate][Coord] control-switch-deferred-during-room-enter source={0} target={1}", source ?? "null", targetNetId));

                    TurnCoordinator.QueueDeferredModSwitch(targetNetId, source, suppressUi);

                    return;

                }

            }



            bool previousSuppressUi = ModEntry.SuppressControlSwitchUi;
            if (suppressUi)

            {

                ModEntry.SuppressControlSwitchUi = true;

            }

            try

            {

                if (!ObserverMode.IsObserverOnlyActive() && targetNetId != 0)
                {
                    LocalContext.NetId = targetNetId;
                }

            }

            catch (Exception ex)

            {

                GD.PrintErr("[AiTeammate] SwitchControlToPlayer error: " + ex);

            }

            finally

            {

                ModEntry.SuppressControlSwitchUi = previousSuppressUi;

            }



            // Directive #3.9: Automated assertion of control switch logic

            AssertSwitchLogic(targetNetId, source);

        }

        public static void AssertSwitchLogic(ulong targetNetId, string source)

        {

            try

            {

                ulong localNetId = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0;

                if (localNetId != targetNetId)

                {

                    GD.PrintErr("[AiTeammate][Coord] switch-logic-fail: expected=" + targetNetId + " localContext=" + localNetId + " source=" + source);

                }

            }

            catch { }

        }



        internal static void SetPlayerActionsDisabled(CombatManager cm, bool disabled)

        {

            // Directive #5.35 T2.1: Never disable player actions during fixed P1 combat control while P1 alive
            if (disabled && TurnCoordinator.IsFixedP1CombatControlActive() && !TurnCoordinator.IsPlayer1Dead())
            {
                return;
            }

            var setter = AccessTools.PropertySetter(typeof(CombatManager), "PlayerActionsDisabled");

            if (setter != null && cm != null)

            {

                setter.Invoke(cm, new object[] { disabled });
                GD.Print(string.Format("[AiTeammate][Coord] set-player-actions-disabled disabled={0}", disabled));

            }

        }

    }

}
