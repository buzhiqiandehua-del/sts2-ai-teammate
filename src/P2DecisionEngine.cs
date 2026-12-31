using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Creatures;

namespace AiTeammate
{
    public class EngineAction
    {
        public string Kind; // "play_card" | "use_potion" | "end_turn"
        public string Card; // "Strike_Red+0" etc., null for end_turn
        public int Tgt = -1; // target enemy index (relative to state.Enemies), or -1
        public int Ord = 0;  // execution index 0..N

        public override string ToString()
        {
            return string.Format("{0}:{1}@{2}#{3}", Kind, Card ?? "none", Tgt, Ord);
        }
    }

    public interface IP2DecisionEngine
    {
        string Name { get; }
        Task<List<EngineAction>> DecideAsync(string stateJson, int turn, CancellationToken ct);
    }

    public static class CombatSolverEngineAdapter
    {
        // Extracts the solver's plan for the current turn into a List<EngineAction>.
        // Does not mutate or affect solver execution in any way.
        public static List<EngineAction> ExtractSolverActions(object planObj)
        {
            var result = new List<EngineAction>();
            if (planObj == null) return result;

            try
            {
                IEnumerable actions = GetPlanActions(planObj);
                if (actions == null) return result;

                int ord = 0;
                int endTurnIdx = -1;

                foreach (object action in actions)
                {
                    if (action == null) continue;

                    string kindStr = GetMemberValue(action, "Kind") != null ? GetMemberValue(action, "Kind").ToString() : action.GetType().Name;
                    bool endsTurn = false;
                    object endsTurnObj = GetMemberValue(action, "EndsPlayerTurn");
                    if (endsTurnObj is bool) endsTurn = (bool)endsTurnObj;

                    bool isPlayCard = kindStr.IndexOf("PlayCard", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool isEndTurn = endsTurn || kindStr.IndexOf("EndTurn", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool isUsePotion = kindStr.IndexOf("UsePotion", StringComparison.OrdinalIgnoreCase) >= 0;

                    if (isPlayCard)
                    {
                        if (endTurnIdx >= 0) break; // Action is after turn boundary, belongs to next turn

                        object cardIdObj = GetMemberValue(action, "CardId");
                        string cid = cardIdObj != null ? cardIdObj.ToString() : null;

                        object upgObj = GetMemberValue(action, "CardUpgradeLevel");
                        int upg = upgObj is int ? (int)upgObj : 0;

                        if (string.IsNullOrEmpty(cid))
                        {
                            CardModel card = GetMemberValue(action, "Card") as CardModel ?? GetMemberValue(action, "CardModel") as CardModel;
                            cid = BattleTraceRecorder.FormatCard(card);
                        }
                        else
                        {
                            if (!cid.Contains("+"))
                            {
                                cid = string.Format("{0}+{1}", cid, upg);
                            }
                        }

                        object tgtObj = GetMemberValue(action, "TargetIndex");
                        int tgt = tgtObj is int ? (int)tgtObj : -1;

                        result.Add(new EngineAction
                        {
                            Kind = "play_card",
                            Card = cid,
                            Tgt = tgt,
                            Ord = ord++
                        });

                        if (endsTurn)
                        {
                            endTurnIdx = ord;
                            result.Add(new EngineAction
                            {
                                Kind = "end_turn",
                                Card = null,
                                Tgt = -1,
                                Ord = ord++
                            });
                            break;
                        }
                    }
                    else if (isUsePotion)
                    {
                        if (endTurnIdx >= 0) break;

                        object potIdObj = GetMemberValue(action, "PotionId") ?? GetMemberValue(action, "PotionSlot");
                        string potId = potIdObj != null ? potIdObj.ToString() : "potion";

                        object tgtObj = GetMemberValue(action, "TargetIndex");
                        int tgt = tgtObj is int ? (int)tgtObj : -1;

                        result.Add(new EngineAction
                        {
                            Kind = "use_potion",
                            Card = potId,
                            Tgt = tgt,
                            Ord = ord++
                        });
                    }
                    else if (isEndTurn)
                    {
                        if (endTurnIdx < 0)
                        {
                            endTurnIdx = ord;
                            result.Add(new EngineAction
                            {
                                Kind = "end_turn",
                                Card = null,
                                Tgt = -1,
                                Ord = ord++
                            });
                        }
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[CombatSolverEngineAdapter] ExtractSolverActions error: " + ex.Message);
            }

            return result;
        }

        private static IEnumerable GetPlanActions(object planObj)
        {
            if (planObj == null) return null;
            object actions = GetMemberValue(planObj, "Actions") ?? GetMemberValue(planObj, "Plan");
            return actions as IEnumerable;
        }

        private static object GetMemberValue(object obj, string memberName)
        {
            if (obj == null || string.IsNullOrEmpty(memberName)) return null;
            try
            {
                Type type = obj.GetType();
                PropertyInfo prop = type.GetProperty(memberName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (prop != null) return prop.GetValue(obj, null);
                FieldInfo field = type.GetField(memberName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (field != null) return field.GetValue(obj);
            }
            catch { }
            return null;
        }
    }

    public class ExternalHttpEngine : IP2DecisionEngine
    {
        public string Name { get; private set; }
        public string Endpoint { get; private set; }
        public int TimeoutMs { get; private set; }

        private static readonly System.Net.Http.HttpClient _httpClient = new System.Net.Http.HttpClient();

        public ExternalHttpEngine(string name, string endpoint, int timeoutMs = 1500)
        {
            Name = name ?? "shadow:http";
            Endpoint = endpoint;
            TimeoutMs = timeoutMs > 0 ? timeoutMs : 1500;
        }

        public async Task<List<EngineAction>> DecideAsync(string stateJson, int turn, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(Endpoint))
            {
                throw new InvalidOperationException("ExternalHttpEngine endpoint is not configured.");
            }

            string payload = string.Format("{{\"turn\":{0},\"state\":{1}}}", turn, string.IsNullOrEmpty(stateJson) ? "{}" : stateJson);

            using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                linkedCts.CancelAfter(TimeoutMs);

                var content = new StringContent(payload, Encoding.UTF8, "application/json");
                var response = await _httpClient.PostAsync(Endpoint, content, linkedCts.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                string respJson = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                return ParseActionsFromJson(respJson);
            }
        }

        public static List<EngineAction> ParseActionsFromJson(string json)
        {
            var actions = new List<EngineAction>();
            if (string.IsNullOrEmpty(json)) return actions;

            try
            {
                string text = json.Trim();
                int arrayStart = text.IndexOf('[');
                int arrayEnd = text.LastIndexOf(']');
                if (arrayStart < 0 || arrayEnd <= arrayStart) return actions;

                string arrayBody = text.Substring(arrayStart + 1, arrayEnd - arrayStart - 1);
                var objMatches = Regex.Matches(arrayBody, @"\{([^{}]+)\}");
                int ord = 0;

                foreach (Match m in objMatches)
                {
                    string objText = m.Groups[1].Value;
                    string kind = ExtractStringField(objText, "kind") ?? "play_card";
                    string card = ExtractStringField(objText, "card");
                    int tgt = ExtractIntField(objText, "tgt", -1);
                    int itemOrd = ExtractIntField(objText, "ord", ord);

                    actions.Add(new EngineAction
                    {
                        Kind = kind,
                        Card = card,
                        Tgt = tgt,
                        Ord = itemOrd
                    });
                    ord++;
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[ExternalHttpEngine] ParseActionsFromJson error: " + ex.Message);
            }

            return actions;
        }

        private static string ExtractStringField(string jsonSegment, string fieldName)
        {
            var match = Regex.Match(jsonSegment, "\"" + fieldName + "\"\\s*:\\s*(?:\"([^\"]*)\"|(null))", RegexOptions.IgnoreCase);
            if (match.Success)
            {
                if (match.Groups[2].Success && match.Groups[2].Value == "null") return null;
                return match.Groups[1].Value;
            }
            return null;
        }

        private static int ExtractIntField(string jsonSegment, string fieldName, int defaultVal)
        {
            var match = Regex.Match(jsonSegment, "\"" + fieldName + "\"\\s*:\\s*(-?\\d+)", RegexOptions.IgnoreCase);
            if (match.Success)
            {
                int val;
                if (int.TryParse(match.Groups[1].Value, out val)) return val;
            }
            return defaultVal;
        }
    }

    public static class ShadowCoordinator
    {
        private static readonly object _lock = new object();
        private static bool _configChecked = false;
        private static bool _isEnabled = false;
        private static string _endpoint = null;
        private static int _timeoutMs = 1500;
        private static ExternalHttpEngine _engine = null;

        private static int _consecutiveFailures = 0;
        private static bool _disabledThisBattle = false;
        private static int _lastRecordedDecisionTurn = -1;

        private class TurnEvaluation
        {
            public int Turn;
            public long StartTimeMs;
            public Task<List<EngineAction>> ShadowTask;
            public CancellationTokenSource Cts;
            public List<EngineAction> SolverActions;
            public long SolverElapsedMs;
            public bool SolverPlanSet;
        }

        private static TurnEvaluation _currentEval = null;

        public static bool IsEnabled
        {
            get
            {
                lock (_lock)
                {
                    EnsureConfigLoaded();
                    return _isEnabled && !_disabledThisBattle;
                }
            }
        }

        public static void ResetForBattle()
        {
            lock (_lock)
            {
                _configChecked = false; // Reload config each battle so edits take effect immediately
                EnsureConfigLoaded();
                _consecutiveFailures = 0;
                _disabledThisBattle = false;
                _lastRecordedDecisionTurn = -1;
                _currentEval = null;
            }
        }

        public static void EnsureConfigLoaded()
        {
            if (_configChecked) return;
            _configChecked = true;
            _isEnabled = false;
            _endpoint = null;
            _timeoutMs = 1500;
            _engine = null;

            try
            {
                string appData = System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData);
                string configPath = Path.Combine(appData, "SlayTheSpire2", "ai_teammate_engines.json");
                if (File.Exists(configPath))
                {
                    string content = File.ReadAllText(configPath);
                    // Match "shadow" section
                    var enabledMatch = Regex.Match(content, "\"enabled\"\\s*:\\s*(true|false)", RegexOptions.IgnoreCase);
                    var endpointMatch = Regex.Match(content, "\"endpoint\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase);
                    var timeoutMatch = Regex.Match(content, "\"timeout_ms\"\\s*:\\s*(\\d+)", RegexOptions.IgnoreCase);

                    if (enabledMatch.Success && string.Equals(enabledMatch.Groups[1].Value, "true", StringComparison.OrdinalIgnoreCase))
                    {
                        if (endpointMatch.Success && !string.IsNullOrEmpty(endpointMatch.Groups[1].Value))
                        {
                            _endpoint = endpointMatch.Groups[1].Value;
                            if (timeoutMatch.Success)
                            {
                                int.TryParse(timeoutMatch.Groups[1].Value, out _timeoutMs);
                            }
                            _isEnabled = true;
                            _engine = new ExternalHttpEngine("shadow:http", _endpoint, _timeoutMs);
                            BattleTraceRecorder.SafePrint(string.Format("[AiTeammate] [Diag] shadow-engine-configured endpoint={0} timeout_ms={1}", _endpoint, _timeoutMs));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate] Failed to load ai_teammate_engines.json: " + ex.Message);
            }
        }

        public static void OnSearchRequested(CombatState state, int turn)
        {
            try
            {
                lock (_lock)
                {
                    EnsureConfigLoaded();
                    if (!_isEnabled || _disabledThisBattle) return;

                    // Cancel prior unfinished evaluation if any
                    if (_currentEval != null && _currentEval.Cts != null)
                    {
                        try { _currentEval.Cts.Cancel(); } catch { }
                    }

                    string stateJson = BattleTraceRecorder.BuildStateJson(state);
                    var cts = new CancellationTokenSource();
                    long startMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;

                    var eval = new TurnEvaluation
                    {
                        Turn = turn,
                        StartTimeMs = startMs,
                        Cts = cts,
                        SolverPlanSet = false
                    };

                    eval.ShadowTask = Task.Run(async () =>
                    {
                        return await _engine.DecideAsync(stateJson, turn, cts.Token).ConfigureAwait(false);
                    }, cts.Token);

                    _currentEval = eval;

                    // Attach continuation for asynchronous completion
                    eval.ShadowTask.ContinueWith(t =>
                    {
                        OnShadowTaskCompleted(eval);
                    });
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate] ShadowCoordinator.OnSearchRequested error: " + ex.Message);
            }
        }

        public static void OnSolverPlanReady(object plan, int turn, long elapsedMs = -1)
        {
            try
            {
                lock (_lock)
                {
                    if (_lastRecordedDecisionTurn == turn) return;
                    _lastRecordedDecisionTurn = turn;
                }

                if (elapsedMs < 0)
                {
                    long startMs = 0;
                    lock (_lock)
                    {
                        if (_currentEval != null && _currentEval.Turn == turn)
                        {
                            startMs = _currentEval.StartTimeMs;
                        }
                    }
                    if (startMs > 0)
                    {
                        elapsedMs = (DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond) - startMs;
                        if (elapsedMs < 0) elapsedMs = 0;
                    }
                    else
                    {
                        elapsedMs = 0;
                    }
                }

                List<EngineAction> solverActions = CombatSolverEngineAdapter.ExtractSolverActions(plan);

                // Main solver decision is always recorded to trace
                BattleTraceRecorder.OnDecision("combat_solver", turn, solverActions, elapsedMs);

                if (!IsEnabled)
                {
                    BattleTraceRecorder.SafePrint(string.Format("[AiTeammate] [Diag] engine-shadow turn={0} status=off agreement=0.000 elapsed_ms=0", turn));
                    return;
                }

                TurnEvaluation eval = null;
                lock (_lock)
                {
                    if (_currentEval != null && _currentEval.Turn == turn)
                    {
                        eval = _currentEval;
                        eval.SolverActions = solverActions;
                        eval.SolverElapsedMs = elapsedMs;
                        eval.SolverPlanSet = true;
                    }
                }

                if (eval != null && eval.ShadowTask != null && (eval.ShadowTask.IsCompleted || eval.ShadowTask.IsFaulted || eval.ShadowTask.IsCanceled))
                {
                    OnShadowTaskCompleted(eval);
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate] ShadowCoordinator.OnSolverPlanReady error: " + ex.Message);
            }
        }

        private static void OnShadowTaskCompleted(TurnEvaluation eval)
        {
            if (eval == null) return;

            if (!BattleTraceRecorder.IsRecording)
            {
                BattleTraceRecorder.SafePrint(string.Format("[AiTeammate] [Diag] engine-shadow-dropped turn={0} reason=battle-ended", eval.Turn));
                return;
            }

            List<EngineAction> solverActions = null;
            lock (_lock)
            {
                if (!eval.SolverPlanSet)
                {
                    // Solver plan not ready yet, will be processed when solver plan arrives
                    return;
                }
                solverActions = eval.SolverActions;
            }

            long nowMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
            long elapsed = nowMs - eval.StartTimeMs;
            if (elapsed < 0) elapsed = 0;

            string status = "ok";
            List<EngineAction> shadowActions = null;

            if (eval.ShadowTask.IsCanceled)
            {
                status = "timeout";
            }
            else if (eval.ShadowTask.IsFaulted)
            {
                var aggEx = eval.ShadowTask.Exception;
                bool isTimeout = false;
                if (aggEx != null)
                {
                    foreach (var inner in aggEx.InnerExceptions)
                    {
                        if (inner is TaskCanceledException || inner is TimeoutException) isTimeout = true;
                    }
                }
                status = isTimeout ? "timeout" : "error";
            }
            else if (eval.ShadowTask.IsCompleted)
            {
                shadowActions = eval.ShadowTask.Result;
                if (shadowActions == null) status = "error";
            }

            double agreement = 0.0;
            if (status == "ok" && shadowActions != null && solverActions != null)
            {
                agreement = ComputePrefixAgreement(solverActions, shadowActions);
            }

            // Print diagnostic log
            BattleTraceRecorder.SafePrint(string.Format("[AiTeammate] [Diag] engine-shadow turn={0} status={1} agreement={2:F3} elapsed_ms={3}",
                eval.Turn, status, agreement, elapsed));

            // Record shadow decision to trace
            BattleTraceRecorder.OnDecision("shadow:http", eval.Turn, shadowActions, elapsed, status, agreement);

            // Update Circuit Breaker
            lock (_lock)
            {
                if (status == "ok")
                {
                    _consecutiveFailures = 0;
                }
                else
                {
                    _consecutiveFailures++;
                    if (_consecutiveFailures >= 3 && !_disabledThisBattle)
                    {
                        _disabledThisBattle = true;
                        BattleTraceRecorder.SafePrintErr("[AiTeammate] [Warn] engine-shadow-disabled reason=consecutive_failures");
                    }
                }
            }
        }

        public static double ComputePrefixAgreement(List<EngineAction> a, List<EngineAction> b)
        {
            if (a == null || b == null) return 0.0;
            if (a.Count == 0 && b.Count == 0) return 1.0;
            int maxLen = Math.Max(a.Count, b.Count);
            if (maxLen == 0) return 1.0;

            int prefixMatch = 0;
            int minLen = Math.Min(a.Count, b.Count);
            for (int i = 0; i < minLen; i++)
            {
                if (ActionMatches(a[i], b[i]))
                {
                    prefixMatch++;
                }
                else
                {
                    break;
                }
            }

            return (double)prefixMatch / maxLen;
        }

        private static bool ActionMatches(EngineAction a, EngineAction b)
        {
            if (a == null && b == null) return true;
            if (a == null || b == null) return false;

            if (!string.Equals(a.Kind, b.Kind, StringComparison.OrdinalIgnoreCase)) return false;

            if (!string.Equals(a.Card, b.Card, StringComparison.OrdinalIgnoreCase)) return false;

            if (a.Tgt != b.Tgt) return false;

            return true;
        }
    }

    public class NativePlannedAction
    {
        public EngineAction Action;
        public CardModel CardModel;
        public PotionModel PotionModel;
        public int PotionSlot = -1;
        public Creature TargetCreature;
    }

    public sealed class SearchTreeCandidateLine
    {
        public int Rank;
        public double TerminalScore;
        public double SimDamage;
        public int KillCount;
        public int FinalBlock;
        public int BlockedDamage;
        public double ExpectedDamageTaken;
        public double NextTurnInvest;
        public int EnergySpent;
        public int RemainingEnergyAfter;
        public string StepsText = "";
    }

    public sealed class SearchTreeDebugSnapshot
    {
        public CombatState CombatRef;
        public string ActorTag = "P2";
        public string CharacterId = "";
        public string CharacterTitle = "";
        public int RoundNumber;
        public int Energy;
        public int RemainingEnergy;
        public int Stars;
        public bool OstyAlive;
        public int OstyHp;
        public int TotalEnemyDoom;
        public int NodesEvaluated;
        public int TotalRoutesFound;
        public long ElapsedMs;
        public bool IsDead;
        public bool IsEndedOrDead;
        public string StatusNote = "";
        public string PhaseStatus = "";
        public bool IsFromCache;
        // #5.163: executed-step count at the moment this snapshot was captured. The HUD displays
        // progress relative to THIS plan so a freshly recomputed remaining-line never reads "1/1".
        public int ExecutedStepsAtCapture;
        public string EnemySummaryText = "";
        public string ActorPowersSummaryText = "";
        public string EnemyPowersExplainText = "";
        public string HandEnchantmentLegendText = "";
        public string OrbSummaryText = "";
        public readonly List<SearchTreeCandidateLine> TopLines = new List<SearchTreeCandidateLine>();
        public long CapturedAtTicks;

        public SearchTreeDebugSnapshot CloneForDisplay()
        {
            var copy = new SearchTreeDebugSnapshot
            {
                CombatRef = this.CombatRef,
                ActorTag = this.ActorTag,
                CharacterId = this.CharacterId,
                CharacterTitle = this.CharacterTitle,
                RoundNumber = this.RoundNumber,
                Energy = this.Energy,
                RemainingEnergy = this.RemainingEnergy,
                Stars = this.Stars,
                OstyAlive = this.OstyAlive,
                OstyHp = this.OstyHp,
                TotalEnemyDoom = this.TotalEnemyDoom,
                NodesEvaluated = this.NodesEvaluated,
                TotalRoutesFound = this.TotalRoutesFound,
                ElapsedMs = this.ElapsedMs,
                IsDead = this.IsDead,
                IsEndedOrDead = this.IsEndedOrDead,
                StatusNote = this.StatusNote,
                PhaseStatus = this.PhaseStatus,
                IsFromCache = this.IsFromCache,
                ExecutedStepsAtCapture = this.ExecutedStepsAtCapture,
                EnemySummaryText = this.EnemySummaryText,
                ActorPowersSummaryText = this.ActorPowersSummaryText,
                EnemyPowersExplainText = this.EnemyPowersExplainText,
                HandEnchantmentLegendText = this.HandEnchantmentLegendText,
                OrbSummaryText = this.OrbSummaryText,
                CapturedAtTicks = this.CapturedAtTicks
            };
            for (int i = 0; i < this.TopLines.Count; i++)
            {
                copy.TopLines.Add(this.TopLines[i]);
            }
            return copy;
        }
    }

    public class NativeTacticalRlEngine : IP2DecisionEngine
    {
        public static Func<CardModel, bool> TestPlayableOverride = null;
        public static long SnapshotVersion = 0;
        public static SearchTreeDebugSnapshot LatestSnapshot;
        public static readonly Dictionary<string, SearchTreeDebugSnapshot> LatestSnapshotByPlayer = new Dictionary<string, SearchTreeDebugSnapshot>(StringComparer.OrdinalIgnoreCase);
        public static readonly Dictionary<string, SearchTreeDebugSnapshot> LastNonEmptySnapshotByPlayer = new Dictionary<string, SearchTreeDebugSnapshot>(StringComparer.OrdinalIgnoreCase);
        public static readonly Dictionary<string, int> ExecutedStepsThisTurnByPlayer = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        private sealed class CachedTurnPlan
        {
            public CombatState CombatRef;
            public int RoundNumber;
            public string ExactSig = "";
            public string EnemiesSig = "";
            public string PowersSig = "";
            public int Energy;
            public int Stars;
            public List<string> HandCardKeys = new List<string>();
            public List<NativePlannedAction> PlannedActions = new List<NativePlannedAction>();
            public int ConsumedSteps;
            public SearchTreeDebugSnapshot Snapshot;
        }

        private static readonly Dictionary<string, CachedTurnPlan> _cachedPlansByActor = new Dictionary<string, CachedTurnPlan>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, string> _lastPreviewFingerprintByActor = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, BeamTimeSliceState> _activeTimeSliceByActor = new Dictionary<string, BeamTimeSliceState>(StringComparer.OrdinalIgnoreCase);
        private static CombatState _lastKnownRoundCombatRef;
        private static int _lastKnownRoundNumber = -1;

        public const double DefaultMobileSliceBudgetMs = 7.0;
        public const double DefaultMobileSliceTotalComputeCapMs = 48.0;
        public const int DefaultMobileSliceMaxFrames = 12;

        public static bool EvaluateShouldUseMobileTimeSliceSearch(
            bool isHeadless,
            bool isDualAiTestEnv,
            bool isMobilePlatform,
            bool isHighPerfCombatAi)
        {
            return !isHeadless && !isDualAiTestEnv && isMobilePlatform && !isHighPerfCombatAi;
        }

        public static bool ShouldUseMobileTimeSliceSearch()
        {
            return EvaluateShouldUseMobileTimeSliceSearch(
                HeadlessClimbRuntime.IsHeadlessActive,
                LocalDuoHost.IsDualAiTestEnv(),
                FlowCoordinator.IsMobilePlatform(),
                FlowCoordinator.IsHighPerformanceCombatAiEffective());
        }

        public static double GetEffectiveSliceBudgetMs()
        {
            string raw = null;
            try
            {
                raw = System.Environment.GetEnvironmentVariable("AITEAMMATE_MOBILE_SLICE_MS");
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][TimeSlice] read AITEAMMATE_MOBILE_SLICE_MS failed: " + ex.Message);
            }
            if (!string.IsNullOrEmpty(raw))
            {
                double parsed;
                if (double.TryParse(raw.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out parsed)
                    && !double.IsNaN(parsed) && !double.IsInfinity(parsed))
                {
                    if (parsed < 2.0) return 2.0;
                    if (parsed > 20.0) return 20.0;
                    return parsed;
                }
            }
            return DefaultMobileSliceBudgetMs;
        }

        public static void ClearAllTimeSliceSearches(string reason)
        {
            _activeTimeSliceByActor.Clear();
        }

        public static void ClearTimeSliceSearchForBot(string actorTag, string reason)
        {
            if (string.IsNullOrEmpty(actorTag)) return;
            _activeTimeSliceByActor.Remove(actorTag);
        }

        public static bool HasActiveTimeSliceSearch(string actorTag)
        {
            if (string.IsNullOrEmpty(actorTag)) return false;
            return _activeTimeSliceByActor.ContainsKey(actorTag);
        }

        public static int ActiveTimeSliceCountForTest
        {
            get { return _activeTimeSliceByActor.Count; }
        }

        public static void EnsureRoundTracked(CombatState cs)
        {
            if (cs == null) return;
            int round = cs.RoundNumber;
            if (!object.ReferenceEquals(_lastKnownRoundCombatRef, cs))
            {
                _lastKnownRoundCombatRef = cs;
                _lastKnownRoundNumber = round;
                ExecutedStepsThisTurnByPlayer.Clear();
                _cachedPlansByActor.Clear();
                _lastPreviewFingerprintByActor.Clear();
                _activeTimeSliceByActor.Clear();
                System.Threading.Interlocked.Increment(ref SnapshotVersion);
            }
            else if (round != _lastKnownRoundNumber)
            {
                _lastKnownRoundNumber = round;
                ExecutedStepsThisTurnByPlayer.Clear();
                _cachedPlansByActor.Clear();
                _lastPreviewFingerprintByActor.Clear();
                _activeTimeSliceByActor.Clear();
                System.Threading.Interlocked.Increment(ref SnapshotVersion);
            }
        }

        public static void MarkStepExecuted(string actorTag)
        {
            if (string.IsNullOrEmpty(actorTag)) return;
            int prev = ExecutedStepsThisTurnByPlayer.ContainsKey(actorTag) ? ExecutedStepsThisTurnByPlayer[actorTag] : 0;
            ExecutedStepsThisTurnByPlayer[actorTag] = prev + 1;
            System.Threading.Interlocked.Increment(ref SnapshotVersion);
        }

        public static void ClearPlanCachesForSlotSwitch(string prevActorTag)
        {
            if (string.IsNullOrEmpty(prevActorTag))
            {
                _cachedPlansByActor.Clear();
                _lastPreviewFingerprintByActor.Clear();
            }
            else
            {
                _cachedPlansByActor.Remove(prevActorTag);
                _lastPreviewFingerprintByActor.Remove(prevActorTag);
            }
            System.Threading.Interlocked.Increment(ref SnapshotVersion);
        }

        public static void ResetExecutedStepsForTurn()
        {
            ExecutedStepsThisTurnByPlayer.Clear();
            _cachedPlansByActor.Clear();
            _lastPreviewFingerprintByActor.Clear();
            System.Threading.Interlocked.Increment(ref SnapshotVersion);
        }

        public static void ResetForNewBattle()
        {
            _lastKnownRoundCombatRef = null;
            _lastKnownRoundNumber = -1;
            LatestSnapshot = null;
            LatestSnapshotByPlayer.Clear();
            LastNonEmptySnapshotByPlayer.Clear();
            ExecutedStepsThisTurnByPlayer.Clear();
            _cachedPlansByActor.Clear();
            _lastPreviewFingerprintByActor.Clear();
            System.Threading.Interlocked.Increment(ref SnapshotVersion);
        }

        public string Name
        {
            get { return "native_tactical_rl"; }
        }

        public class BeamNode
        {
            public int Energy;
            public double TotalScore;
            public List<NativePlannedAction> Steps;
            public HashSet<CardModel> Used;
            public HashSet<int> UsedPotionSlots;
            public LearnedValueStore.SimCombatOverlay Sim;
            public double LastEvalCrossTurnAdj;
            public double LastEvalNetHpLoss;
            public bool LastEvalIsBossOrElite;
            internal bool HasCachedTerminalScore;
            internal double CachedTerminalScore;
            internal int CachedTerminalStartEnergy;
        }

        internal static double GetCachedTerminalBeamScore(CombatState cs, Player actor, int startEnergy, BeamNode node)
        {
            if (node != null && node.HasCachedTerminalScore && node.CachedTerminalStartEnergy == startEnergy)
            {
                return node.CachedTerminalScore;
            }
            double score = EvaluateTerminalBeamScore(cs, actor, startEnergy, node);
            if (node != null)
            {
                node.CachedTerminalScore = score;
                node.CachedTerminalStartEnergy = startEnergy;
                node.HasCachedTerminalScore = true;
            }
            return score;
        }

        /// <summary>
        /// #5.169 Full 67-potion simulation. Every numeric effect comes from the classified
        /// `PotionSemanticInfo` (read off the live `DynamicVars`), so the beam can discover the
        /// optimal potion orderings instead of special-casing a handful of ids:
        ///   Defend -> Fortifier (triple block), Gigantification -> biggest Attack, Duplicator ->
        ///   highest-impact card, Blessing of the Forge FIRST, Energy/Flex/Vulnerable BEFORE the
        ///   energy spend, Shackling/Beetle/Ghost/Block into a lethal incoming turn.
        /// </summary>
        private static void ApplyPotionSimulation(CombatState cs, Player actor, PotionModel pot, Creature tgt,
            LearnedValueStore.SimCombatOverlay next)
        {
            if (pot == null || next == null) return;
            var info = PotionClassifier.Classify(pot);
            bool noEnergyGain = LearnedValueStore.HasNoEnergyGainRestriction(actor != null ? actor.Creature : null);

            bool potBoss, potElite;
            GetPotionRoomFlags(out potBoss, out potElite);
            int hp = (actor != null && actor.Creature != null) ? actor.Creature.CurrentHp : 0;
            int maxHp = (actor != null && actor.Creature != null) ? Math.Max(1, actor.Creature.MaxHp) : 1;
            double hpRatio = (double)hp / maxHp;
            int emptySlots = LearnedValueStore.CountEmptyPotionSlots(actor);

            bool isAct3FirstOfDoubleBoss = false;
            if (potBoss)
            {
                try
                {
                    var rsPotSim = MegaCrit.Sts2.Core.Runs.RunManager.Instance != null
                        ? MegaCrit.Sts2.Core.Runs.RunManager.Instance.DebugOnlyGetState() : null;
                    isAct3FirstOfDoubleBoss = PotionRoomPolicy5_190.IsAct3FirstOfDoubleBoss(rsPotSim);
                }
                catch { isAct3FirstOfDoubleBoss = false; }
            }

            bool isBoss1Urgent = false;
            if (isAct3FirstOfDoubleBoss && cs != null)
            {
                double teamCur = 0.0;
                double teamMax = 0.0;
                if (cs.Players != null)
                {
                    for (int pi = 0; pi < cs.Players.Count; pi++)
                    {
                        Player pl = cs.Players[pi];
                        if (pl == null || pl.Creature == null || !pl.Creature.IsAlive || pl.Creature.CurrentHp <= 0) continue;
                        teamCur += pl.Creature.CurrentHp;
                        teamMax += Math.Max(1, pl.Creature.MaxHp);
                    }
                }
                double teamAvgHp = teamMax > 0.0 ? (teamCur / teamMax) : hpRatio;
                double bossCur = 0.0;
                double bossMax = 0.0;
                if (cs.Enemies != null)
                {
                    for (int ei = 0; ei < cs.Enemies.Count; ei++)
                    {
                        Creature en = cs.Enemies[ei];
                        if (en == null || !en.IsAlive || en.CurrentHp <= 0) continue;
                        bossCur += en.CurrentHp;
                        bossMax += Math.Max(1, en.MaxHp);
                    }
                }
                double bossHpRatio = bossMax > 0.0 ? (bossCur / bossMax) : 1.0;
                isBoss1Urgent = PotionRoomPolicy5_190.IsAct3Boss1PotionUrgentPure(
                    cs.RoundNumber, teamAvgHp, bossHpRatio, hpRatio);
            }

            next.SimPotionsUsedCount++;
            next.SimPotionOpportunityCost += PotionClassifier.GetPotionOpportunityCost(
                pot, potBoss, potElite, hpRatio, emptySlots, false, isAct3FirstOfDoubleBoss, isBoss1Urgent);

            // ---------------- offense ----------------
            if (info.Damage > 0)
            {
                if (info.DamageAllEnemies && cs != null && cs.Enemies != null)
                {
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        Creature en = cs.Enemies[i];
                        if (en == null || !en.IsAlive || en.CurrentHp <= 0) continue;
                        int prevP = next.SimExtraDamage.ContainsKey(en) ? next.SimExtraDamage[en] : 0;
                        next.SimExtraDamage[en] = prevP + info.Damage;
                    }
                }
                else if (tgt != null)
                {
                    int prevP = next.SimExtraDamage.ContainsKey(tgt) ? next.SimExtraDamage[tgt] : 0;
                    next.SimExtraDamage[tgt] = prevP + info.Damage;
                }
            }

            // ---------------- defense ----------------
            if (info.Block > 0) next.SimActorBlock += info.Block;
            if (info.MaxHp > 0 && !ObserverMode.IsObserverOnlyActive() && cs != null && cs.Players != null && cs.Players.Count >= 2)
            {
                next.SimMetaMaxHpGain += info.MaxHp;
            }
            if (info.NextTurnBlock > 0) next.SimNextTurnBlock += info.NextTurnBlock;
            if (info.TriplesCurrentBlock)
            {
                int baseBlk = (actor != null && actor.Creature != null) ? Math.Max(0, actor.Creature.Block) : 0;
                int totalBlk = baseBlk + next.SimActorBlock;
                next.SimActorBlock += totalBlk * 2;   // -> 3x total Block
            }
            if (info.GrantsIntangible) next.SimActorIntangible = true;
            if (info.BufferStacks > 0) next.SimActorBufferDelta += info.BufferStacks;
            if (info.Plating > 0) next.SimNextTurnBlock += info.Plating;
            if (info.Regen > 0) next.SimNextTurnBlock += info.Regen;

            // ---------------- scaling ----------------
            if (info.PermStrength != 0) next.SimStrengthDelta += info.PermStrength;
            if (info.TempStrength != 0) next.SimStrengthDelta += info.TempStrength;
            if (info.PermDex != 0) next.SimTempDexDelta += info.PermDex;
            if (info.TempDex != 0) next.SimTempDexDelta += info.TempDex;
            if (info.Focus > 0) next.SimFocusDelta += info.Focus;
            if (info.OrbSlots > 0) next.SimOrbCapacity += info.OrbSlots;
            if (info.FillsDarkOrbs)
            {
                int slots = Math.Max(1, next.SimOrbCapacity);
                next.SimOrbsDelta += slots;
            }
            if (info.Aim > 0)
            {
                next.SimConsumedAim = false;
                next.SimAimDelta += info.Aim;
            }
            if (info.Forge > 0) next.SimForgeBonus += info.Forge;
            if (info.Stars > 0) next.SimStars += info.Stars;

            // ---------------- resources ----------------
            if (info.Energy > 0 && !noEnergyGain) next.SimEnergy += info.Energy;
            if (info.EnergyPerTurnTurns > 1 && !noEnergyGain)
            {
                next.SimNextTurnEnergy += info.Energy * (info.EnergyPerTurnTurns - 1);
            }
            if (info.DrawCards > 0) next.SimCardDrawValue += info.DrawCards;
            if (info.RandomCards > 0)
            {
                next.SimCardDrawValue += info.RandomCards;
                next.SimFreeCardTotal += info.RandomCards;
            }
            if (info.UpgradesHand) next.SimHandUpgraded = true;
            if (info.DoublesNextCard) next.SimNextCardDouble = true;
            if (info.TriplesNextAttack) next.SimNextAttackMultiplier = 3.0;
            if (info.FreeCardStacks > 0) next.SimFreeCardStacks += info.FreeCardStacks;
            if (info.TutorsFromDraw) next.SimCardDrawValue += 2;
            if (info.ReturnsFromDiscard) next.SimCardDrawValue += 2;
            if (info.RetainsHand) next.SimCardDrawValue += 1;
            if (info.ReplaysStrikes) next.SimCardDrawValue += 1;
            if (info.FillsPotionSlots) next.SimCardDrawValue += 2;

            // ---------------- enemy debuffs ----------------
            if (info.Doom > 0)
            {
                if (tgt != null)
                {
                    int prevD = next.SimDoomAdded.ContainsKey(tgt) ? next.SimDoomAdded[tgt] : 0;
                    next.SimDoomAdded[tgt] = prevD + info.Doom;
                }
                if (info.PotionId == "POWDERED_DEMISE")
                {
                    next.SimPowerInvestmentValue += 28.0;
                }
            }
            bool mpCoopArt = !ObserverMode.IsObserverOnlyActive()
                && cs != null && cs.Players != null && cs.Players.Count >= 2;
            if (info.Poison > 0 && tgt != null)
            {
                if (!mpCoopArt || TryApplyPotionDebuffRespectingArtifact(tgt, next))
                {
                    int prevPz = next.SimPoisonAdded.ContainsKey(tgt) ? next.SimPoisonAdded[tgt] : 0;
                    next.SimPoisonAdded[tgt] = prevPz + info.Poison;
                }
            }
            if (info.EnemyStrengthLoss > 0 && cs != null && cs.Enemies != null)
            {
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    Creature en = cs.Enemies[i];
                    if (en == null || !en.IsAlive || en.CurrentHp <= 0) continue;
                    if (!mpCoopArt || TryApplyPotionDebuffRespectingArtifact(en, next))
                    {
                        int prevS = next.SimEnemyStrengthDelta.ContainsKey(en) ? next.SimEnemyStrengthDelta[en] : 0;
                        next.SimEnemyStrengthDelta[en] = prevS - info.EnemyStrengthLoss;
                    }
                }
            }
            if (info.EnemyDamageDecreasePercent > 0 && cs != null && cs.Enemies != null)
            {
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    Creature en = cs.Enemies[i];
                    if (en == null || !en.IsAlive || en.CurrentHp <= 0) continue;
                    if (!mpCoopArt || TryApplyPotionDebuffRespectingArtifact(en, next))
                    {
                        next.SimEnemyShrunk.Add(en);
                    }
                }
            }
            if (info.WeakStacks > 0)
            {
                if (tgt != null)
                {
                    if (!mpCoopArt || TryApplyPotionDebuffRespectingArtifact(tgt, next))
                    {
                        next.SimAddedWeak.Add(tgt);
                    }
                }
                else if (cs != null && cs.Enemies != null)
                {
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        Creature en = cs.Enemies[i];
                        if (en != null && en.IsAlive && (!mpCoopArt || TryApplyPotionDebuffRespectingArtifact(en, next)))
                        {
                            next.SimAddedWeak.Add(en);
                        }
                    }
                }
            }
            if (info.VulnerableStacks > 0)
            {
                if (tgt != null)
                {
                    if (!mpCoopArt || TryApplyPotionDebuffRespectingArtifact(tgt, next))
                    {
                        next.SimAddedVulnerable.Add(tgt);
                    }
                }
                else if (cs != null && cs.Enemies != null)
                {
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        Creature en = cs.Enemies[i];
                        if (en != null && en.IsAlive && (!mpCoopArt || TryApplyPotionDebuffRespectingArtifact(en, next)))
                        {
                            next.SimAddedVulnerable.Add(en);
                        }
                    }
                }
            }

            // ---------------- ally / special ----------------
            if (info.Summon > 0) ApplyOstySummonSim(next, info.Summon);
            if (info.GrantsExtraTurn) next.SimExtraTurn = true;
        }

        /// <summary>
        /// v1.6.2 PR-A4: Consume 1 Artifact stack in Beam potion simulation when Artifact remains;
        /// returns false when Artifact ate the debuff so no fake Weak/Vulnerable/Poison/StrLoss is added.
        /// </summary>
        private static bool TryApplyPotionDebuffRespectingArtifact(Creature en, LearnedValueStore.SimCombatOverlay next)
        {
            if (en == null || next == null) return false;
            int art = LearnedValueStore.GetArtifactStacks(en);
            int remArt = Math.Max(0, art - next.GetSimArtifactSpent(en));
            if (remArt > 0)
            {
                next.SpendSimArtifact(en, 1);
                next.SimArtifactWastedDebuffCount++;
                return false;
            }
            return true;
        }

        /// <summary>
        /// Pure unit-testable mirror of TryApplyPotionDebuffRespectingArtifact.
        /// </summary>
        public static void SimulatePotionDebuffAgainstArtifactPure(
            int initialArtifact,
            int debuffApplications,
            out int remainingArtifact,
            out int landedApplications)
        {
            int art = Math.Max(0, initialArtifact);
            int apps = Math.Max(0, debuffApplications);
            int consumed = Math.Min(art, apps);
            remainingArtifact = art - consumed;
            landedApplications = apps - consumed;
        }

        /// <summary>
        /// #5.191 Task 2: the single production entry point for an Osty summon inside the beam.
        /// OstyCmd.Summon = GainMaxHp(amount) + Heal(amount), so both simulated HP fields and the
        /// per-turn growth counter move together. Public so the offline suite can assert the exact
        /// production mutation without needing a live CombatState.
        /// </summary>
        public static void ApplyOstySummonSim(LearnedValueStore.SimCombatOverlay sim, int summon)
        {
            if (sim == null || summon <= 0) return;
            sim.SimOstyAlive = true;
            OstySequencePolicy5_191.ApplyGrowth(summon, ref sim.SimOstyHp, ref sim.SimOstyMaxHp);
            sim.SimOstyGrowthThisTurn += summon;
        }

        /// <summary>
        /// #5.178 - the single source of truth for every sts2.dll enemy-Strength-loss card.
        /// Values are read from the live CardModel DynamicVars where available, with the verified
        /// upgraded canonical values as fallback (all 10 ids were probed from sts2.dll).
        /// </summary>
        public static bool GetCardEnemyStrengthLossInfo(CardModel card, Player actor,
            LearnedValueStore.SimCombatOverlay sim, out int strLoss, out bool isAllEnemies,
            out bool isPermanent, out bool isOnAttackPower)
        {
            strLoss = 0;
            isAllEnemies = false;
            isPermanent = false;
            isOnAttackPower = false;
            if (card == null) return false;

            string id = card.Id != null && card.Id.Entry != null ? card.Id.Entry.ToUpperInvariant() : "";
            bool up = card.IsUpgraded;
            int dv = 0;
            try
            {
                if (card.DynamicVars != null)
                {
                    foreach (var kv in card.DynamicVars)
                    {
                        if (kv.Value == null) continue;
                        string k = kv.Key != null ? kv.Key.ToUpperInvariant() : "";
                        if (k.Contains("STRENGTHLOSS") || k.Contains("ENEMYSTRENGTHLOSS"))
                            dv = Math.Max(dv, (int)kv.Value.BaseValue);
                    }
                }
            }
            catch { }

            switch (id)
            {
                case "PIERCING_WAIL":
                    strLoss = dv > 0 ? dv : 6; if (up && strLoss <= 6) strLoss = 8; isAllEnemies = true; return true;
                case "DARK_SHACKLES":
                    strLoss = dv > 0 ? dv : 9; if (up && strLoss <= 9) strLoss = 15; return true;
                case "CRUSH_UNDER":
                    strLoss = dv > 0 ? dv : 1; if (up && strLoss <= 1) strLoss = 2; isAllEnemies = true; return true;
                case "DYING_STAR":
                    strLoss = dv > 0 ? dv : 9; if (up && strLoss <= 9) strLoss = 11; isAllEnemies = true; return true;
                case "ENFEEBLING_TOUCH":
                    strLoss = dv > 0 ? dv : 8; if (up && strLoss <= 8) strLoss = 11; return true;
                case "MANGLE":
                    strLoss = dv > 0 ? dv : 10; if (up && strLoss <= 10) strLoss = 15; return true;
                case "MALAISE":
                    {
                        int x = sim != null ? sim.SimEnergy
                            : ((actor != null && actor.PlayerCombatState != null) ? actor.PlayerCombatState.Energy : 0);
                        strLoss = Math.Max(1, x) + (up ? 1 : 0);
                        isPermanent = true;
                        return true;
                    }
                case "RESONANCE":
                    strLoss = dv > 0 ? dv : 1; isAllEnemies = true; isPermanent = true; return true;
                case "SHARED_FATE":
                    strLoss = dv > 0 ? dv : 2; if (up && strLoss <= 2) strLoss = 3; isPermanent = true; return true;
                case "MONARCHS_GAZE":
                    strLoss = dv > 0 ? dv : 1; if (up && strLoss <= 1) strLoss = 2;
                    isAllEnemies = true; isOnAttackPower = true; return true;
                case "SHACKLING_POTION":
                    strLoss = 7; isAllEnemies = true; return true;
            }
            // Defensive token fallback for re-skinned ids; never classify ordinary cards here.
            if (id.Contains("PIERCING_WAIL") || id.Contains("DYING_STAR") || id.Contains("CRUSH_UNDER")
                || id.Contains("RESONANCE") || id.Contains("SHACKLING_POTION"))
            {
                strLoss = dv > 0 ? dv : 1; isAllEnemies = true; return true;
            }
            if (id.Contains("DARK_SHACKLES") || id.Contains("ENFEEBLING_TOUCH") || id.Contains("MANGLE")
                || id.Contains("SHARED_FATE"))
            {
                strLoss = dv > 0 ? dv : 1; return true;
            }
            return false;
        }

        /// <summary>
        /// #5.178 - apply one Strength-loss debuff to the real simulated board. One live Artifact
        /// layer is consumed instead of reducing Strength this turn (never over-credit mitigation).
        /// </summary>
        public static int ApplySimEnemyStrengthLoss(LearnedValueStore.SimCombatOverlay next, CombatState cs,
            Creature target, bool allEnemies, int loss, bool permanent)
        {
            if (next == null || cs == null || cs.Enemies == null || loss <= 0) return 0;
            int applied = 0;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                Creature en = cs.Enemies[i];
                if (en == null || !en.IsAlive || en.CurrentHp <= 0) continue;
                if (!allEnemies && en != target) continue;
                int art = 0;
                try { art = LearnedValueStore.GetArtifactAmount(en); } catch { }
                int stripped = next.SimEnemyArtifactStripped.Contains(en) ? 1 : 0;
                if (art - stripped > 0)
                {
                    next.SimEnemyArtifactStripped.Add(en);
                    continue;
                }
                int prev = next.SimEnemyStrengthDelta.ContainsKey(en) ? next.SimEnemyStrengthDelta[en] : 0;
                next.SimEnemyStrengthDelta[en] = prev - loss;
                int prevT = next.SimEnemyTempStrengthLoss.ContainsKey(en) ? next.SimEnemyTempStrengthLoss[en] : 0;
                next.SimEnemyTempStrengthLoss[en] = prevT + loss;
                if (permanent)
                {
                    int prevP = next.SimEnemyPermStrengthLoss.ContainsKey(en) ? next.SimEnemyPermStrengthLoss[en] : 0;
                    next.SimEnemyPermStrengthLoss[en] = prevP + loss;
                }
                applied++;
            }
            return applied;
        }

        public static LearnedValueStore.SimCombatOverlay AdvanceSimState(CombatState cs, Player actor, NativePlannedAction chosen, LearnedValueStore.SimCombatOverlay curSim)
        {
            return AdvanceSimStateWithUsed(cs, actor, chosen, curSim, null);
        }

        private static LearnedValueStore.SimCombatOverlay AdvanceSimStateWithUsed(CombatState cs, Player actor, NativePlannedAction chosen, LearnedValueStore.SimCombatOverlay curSim, HashSet<CardModel> usedCards)
        {
            var next = curSim != null ? curSim.Clone() : new LearnedValueStore.SimCombatOverlay();
            if (chosen == null) return next;

            if (chosen.Action != null && chosen.Action.Kind == "use_potion" && chosen.PotionModel != null)
            {
                ApplyPotionSimulation(cs, actor, chosen.PotionModel, chosen.TargetCreature, next);
                return next;
            }

            if (chosen.CardModel == null) return next;

            CardModel c = chosen.CardModel;
            var foolTags = FoolCardClassifier.Classify(c);
            string u = c.Id != null ? c.Id.Entry.ToUpperInvariant() : "";
            Creature actorC = actor != null ? actor.Creature : null;
            bool noEnergyGainActor = LearnedValueStore.HasNoEnergyGainRestriction(actorC);
            int cost = LearnedValueStore.GetEffectiveCardEnergyCost(c, actor, curSim);
            if (foolTags.IsCoda && curSim != null && curSim.SimMelodiesThisTurn > 0)
                cost = Math.Max(0, cost - curSim.SimMelodiesThisTurn);
            bool isX = LearnedValueStore.IsXCostCard(c);
            bool hasCorruption = actorC != null && LearnedValueStore.HasPowerEntry(actorC, "CORRUPTION");
            if (hasCorruption && c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Skill)
            {
                cost = 0;
            }
            if (next.SimFreeCardStacks > 0)
            {
                next.SimFreeCardStacks--;
                cost = 0;
            }
            else
            {
                cost = LearnedValueStore.EvaluatePowerCostAdjustment(actorC, c, cost, curSim);
            }
            bool isFreeInSim = next.SimBulletTimeFreeHand || next.SimFreeCard ||
                (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack && next.SimFreeAttack) ||
                (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Skill && next.SimFreeSkill) ||
                (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Power && (next.SimFreePower || next.SimFreePowerCount > 0));
            if (isFreeInSim)
            {
                // #5.172: BulletTime's free-hand grant is NOT consumed (it lasts the whole turn).
                if (next.SimBulletTimeFreeHand) { /* persistent, nothing to consume */ }
                else if (next.SimFreeCard) next.SimFreeCard = false;
                else if (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack && next.SimFreeAttack) next.SimFreeAttack = false;
                else if (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Skill && next.SimFreeSkill) next.SimFreeSkill = false;
                else if (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Power)
                {
                    if (next.SimFreePowerCount > 0) next.SimFreePowerCount--;
                    if (next.SimFreePower) next.SimFreePower = false;
                }
                cost = 0;
            }
            if (actor != null && actor.Creature != null)
            {
                int echoAmt = LearnedValueStore.GetPowerAmountExact(actor.Creature, "ECHO_FORM_POWER", "EchoFormPower");
                if (echoAmt > next.SimEchoFormUsed) next.SimEchoFormUsed++;
                int dupAmt = LearnedValueStore.GetPowerAmountExact(actor.Creature, "DUPLICATION_POWER", "DuplicationPower");
                if (dupAmt > next.SimDuplicationUsed) next.SimDuplicationUsed++;
                // Directive #5.160 StormPower channels Lightning on Power play; SubroutinePower grants energy
                if (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Power)
                {
                    next.SimPowersPlayedCount++;
                    next.SimScalingPowerValueSum += ScalingHorizonPolicy5_205.GetCoreScalingPerTurnValue(u, true);
                    int storm = LearnedValueStore.GetPowerAmountExact(actor.Creature, "STORM_POWER", "StormPower");
                    if (storm > 0)
                    {
                        LearnedValueStore.SimulateChannelOrb(actor, cs, next, LearnedValueStore.SimOrbKind.Lightning, storm);
                    }
                    int subroutine = LearnedValueStore.GetPowerAmountExact(actor.Creature, "SUBROUTINE_POWER", "SubroutinePower");
                    if (subroutine > 0 && !noEnergyGainActor)
                    {
                        next.SimEnergy += subroutine;
                    }
                }
            }

            bool tgtImpaledPre = chosen.TargetCreature != null &&
                (LearnedValueStore.HasPowerEntry(chosen.TargetCreature, "IMPALED") || (curSim != null && curSim.SimAddedImpaled.Contains(chosen.TargetCreature)));

            int actualSpent = isX ? (curSim != null ? curSim.SimEnergy : 0) : cost;
            next.SimEnergySpentThisTurn += actualSpent;
            next.SimEnergy = isX ? 0 : Math.Max(0, next.SimEnergy - cost);
            try
            {
                if (c.DynamicVars != null)
                {
                    if (c.DynamicVars.ContainsKey("DoubleDamagePower") && c.DynamicVars["DoubleDamagePower"].BaseValue > 0) next.SimDoubleDamage = true;
                    if (c.DynamicVars.ContainsKey("FreeAttackPower") && c.DynamicVars["FreeAttackPower"].BaseValue > 0) next.SimFreeAttack = true;
                    if (c.DynamicVars.ContainsKey("FreeSkillPower") && c.DynamicVars["FreeSkillPower"].BaseValue > 0) next.SimFreeSkill = true;
                    if (c.DynamicVars.ContainsKey("FreePowerPower") && c.DynamicVars["FreePowerPower"].BaseValue > 0) next.SimFreePower = true;
                }
            }
            catch { }
            if (u.Contains("SWIVEL")) next.SimFreeAttack = true;
            // #5.150 Regent Stars, Forge, SeekingEdge, VoidForm, Orbit, ChildOfTheStars simulation
            int starCost = LearnedValueStore.GetCardStarCost(c);
            bool isStarX = LearnedValueStore.IsStarXCostCard(c);
            int starsSpent = isStarX ? Math.Max(0, next.SimStars) : Math.Min(Math.Max(0, next.SimStars), Math.Max(0, starCost));
            next.SimStars = Math.Max(0, next.SimStars - starsSpent);
            int starsGain = LearnedValueStore.GetCardStarsGain(c);
            if (starsGain > 0) next.SimStars += starsGain;
            if (actor != null && actor.Creature != null && starsSpent > 0)
            {
                if (!noEnergyGainActor && starsSpent >= 2 && LearnedValueStore.HasPowerExact(actor.Creature, "ORBIT_POWER", "OrbitPower"))
                {
                    next.SimEnergy += starsSpent / 2;
                }
                int childStars = LearnedValueStore.GetPowerAmountExact(actor.Creature, "CHILD_OF_THE_STARS_POWER", "ChildOfTheStarsPower");
                if (childStars > 0)
                {
                    next.SimActorBlock += starsSpent * childStars;
                }
            }
            int forgeGain = LearnedValueStore.GetCardForgeAmount(c);
            if (forgeGain > 0) next.SimForgeBonus += forgeGain;
            if (u.Contains("SEEKING_EDGE")) next.SimSeekingEdge = true;
            if (u.Contains("VOID_FORM")) { next.SimEnergy = 0; next.SimVoidForm = true; }
            // #5.152 Necrobinder Osty / Calcify / Doom simulation
            int summonAmt = LearnedValueStore.GetCardSummonAmount(c);
            if (summonAmt > 0)
            {
                // #5.191 Task 2: same-turn BODYGUARD/CLEANSE/INVOKE/REAPER must immediately feed both
                // Osty HP fields, so a following UNLEASH/PROTECTOR is priced at the grown body.
                ApplyOstySummonSim(next, summonAmt);
            }
            if (u.Contains("CALCIFY"))
            {
                int calcVal = 4;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("CalcifyPower")) calcVal = Math.Max(1, (int)c.DynamicVars["CalcifyPower"].BaseValue); } catch { }
                next.SimOstyDamageBonus += calcVal;
            }
            // #5.190: CARD.SOUL is a 0-cost Token Skill with the Exhaust keyword that draws 2, so
            // every Soul played lands in the exhaust pile and feeds SOUL_STORM (9 + 4 x souls).
            if (SoulCycle5_190.IsSoulCard(u)) next.SimSoulsExhausted++;
            // =================================================================================
            // #5.169 Ally-support simulation. An `AnyAlly` / `AllAllies` buff is worth real points
            // only when a living teammate can still convert it THIS turn; `BLAZE` (permanent
            // Strength) additionally scales with the teammate's real multi-hit deck.
            // =================================================================================
            bool isAllySupportCard = c.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyAlly
                || c.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AllAllies
                || u.Contains("BELIEVE_IN_YOU") || u.Contains("COORDINATE") || u.Contains("BLAZE")
                || u.Contains("LIFT") || u.Contains("RALLY") || u.Contains("HUDDLE_UP")
                || u.Contains("SOULBOUND") || u.Contains("THE_BALL") || u.Contains("BEACON_OF_HOPE")
                || u.Contains("DEMONIC_SHIELD") || u.Contains("KNOCKDOWN") || u.Contains("TAG_TEAM")
                || u.Contains("UNDERWORLD") || u.Contains("YOGA") || u.Contains("ENRAPTURE");
            bool isExplicitAllyBlockCard = (c.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyAlly
                    || c.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AllAllies)
                && (u.Contains("LIFT") || u.Contains("RALLY") || u.Contains("DEMONIC_SHIELD") || c.GainsBlock
                    || (c.DynamicVars != null && (c.DynamicVars.ContainsKey("Block") || c.DynamicVars.ContainsKey("CalculatedBlock"))));
            if (u.Contains("BEACON_OF_HOPE")) next.SimBeaconOfHopeActive = true;
            if (isAllySupportCard)
            {
                Player allyMate = LearnedValueStore.FindTeammatePlayer(cs, actor);
                if (allyMate != null && allyMate.Creature != null && allyMate.Creature.IsAlive
                    && allyMate.Creature.CurrentHp > 0)
                {
                    bool mateCanAct = !LearnedValueStore.IsMateReadyToEndTurn(allyMate);
                    double mateStrScore = LearnedValueStore.ComputeTeammateStrengthSynergy(allyMate);
                    int allyStrGain = 0;
                    try
                    {
                        if (c.DynamicVars != null && c.DynamicVars.ContainsKey("StrengthPower"))
                        {
                            allyStrGain = Math.Max(0, (int)c.DynamicVars["StrengthPower"].BaseValue);
                        }
                    }
                    catch { }
                    bool permanentStr = u.Contains("BLAZE");

                    double allyVal = 0.0;
                    if (allyStrGain > 0)
                    {
                        double perPoint = 12.0 + Math.Min(16.0, mateStrScore * 2.0);
                        allyVal += allyStrGain * perPoint * (permanentStr ? 1.0 : (mateCanAct ? 0.45 : 0.0));
                        if (mateStrScore < 4.0) allyVal *= 0.35;
                        if (!permanentStr && !mateCanAct) allyVal = 0.0;
                    }
                    else if (u.Contains("YOGA") || u.Contains("ENRAPTURE"))
                    {
                        int stretchGain = u.Contains("YOGA") ? (c.IsUpgraded ? 8 : 6) : 6;
                        int vigorGain = u.Contains("ENRAPTURE") ? 6 : 0;
                        try
                        {
                            if (c.DynamicVars != null && c.DynamicVars.ContainsKey("StretchPower") && c.DynamicVars["StretchPower"].BaseValue > 0)
                                stretchGain = (int)c.DynamicVars["StretchPower"].BaseValue;
                            if (c.DynamicVars != null && c.DynamicVars.ContainsKey("VigorPower") && c.DynamicVars["VigorPower"].BaseValue > 0)
                                vigorGain = (int)c.DynamicVars["VigorPower"].BaseValue;
                        }
                        catch { }
                        bool isAllAlliesStretch = u.Contains("YOGA") || c.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AllAllies;
                        allyVal += FoolSemantics5_196.EstimateAllyStretchSynergyValue(
                            cs, actor, chosen.TargetCreature, stretchGain, isAllAlliesStretch, vigorGain);
                    }
                    else if (!isExplicitAllyBlockCard)
                    {
                        // Energy / draw handed to the ally: only usable before they lock in.
                        allyVal += mateCanAct ? 20.0 : 5.0;
                    }
                    next.SimAllySupportValue += allyVal;
                    if (permanentStr) next.SimAllyStrengthDelta += allyStrGain;
                }
            }

            // #5.168 Osty attack combo bookkeeping: FLATTEN is free after ANY Osty attack, SIC_EM
            // pays out only when another Osty attack is still queued, RATTLE cashes the banked bonus.
            if (NecrobinderCardClassifier.Classify(c).IsOstyAttack && (next.SimOstyAlive || next.SimOstyHp > 0))
            {
                next.SimOstyAttackedThisTurn = true;
                next.SimOstyAttacksThisTurnCount++;
            }
            int doomAmt = LearnedValueStore.GetCardDoomAmount(c);
            if (doomAmt > 0 && cs != null && cs.Enemies != null)
            {
                if (c.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AllEnemies)
                {
                    for (int ei = 0; ei < cs.Enemies.Count; ei++)
                    {
                        Creature en = cs.Enemies[ei];
                        if (en == null || !en.IsAlive || en.CurrentHp <= 0) continue;
                        int prevD = next.SimDoomAdded.ContainsKey(en) ? next.SimDoomAdded[en] : 0;
                        next.SimDoomAdded[en] = prevD + doomAmt;
                    }
                }
                else if (chosen.TargetCreature != null)
                {
                    int prevD = next.SimDoomAdded.ContainsKey(chosen.TargetCreature) ? next.SimDoomAdded[chosen.TargetCreature] : 0;
                    next.SimDoomAdded[chosen.TargetCreature] = prevD + doomAmt;
                }
            }
            // #5.143: SMOGGY_POWER (LivingFog) allows exactly one Skill per player turn — the first
            // Skill afflicts every other Skill with Smog and ShouldPlay() refuses them. Counting here
            // makes the NEXT Skill candidate score -1000 in ScoreCombatCardPlay.
            if (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Skill)
            {
                next.SimSkillsPlayedThisTurn = next.SimSkillsPlayedThisTurn + 1;
            }
            // #5.174 Task 2: consume the per-turn Bound / Ringing budgets inside the beam.
            // RingingPower blocks the entire hand after ONE card of any type; the per-card Ringing
            // affliction does the same. Both are modelled as a single "one card this turn" budget.
            try
            {
                bool ringingPower = actor != null && actor.Creature != null &&
                    LearnedValueStore.HasPowerExact(actor.Creature, "RINGING_POWER", "RingingPower");
                if (ringingPower || c.Affliction is MegaCrit.Sts2.Core.Models.Afflictions.Ringing)
                    next.SimRingingCardsPlayedThisTurn++;
                if (c.Affliction is MegaCrit.Sts2.Core.Models.Afflictions.Bound)
                    next.SimBoundCardsPlayedThisTurn++;
            }
            catch { }
            bool addedDynEnergy = false;
            if (!noEnergyGainActor && (!foolTags.IsImpalePayoff || tgtImpaledPre))
            {
                try
                {
                    if (c.DynamicVars != null && c.DynamicVars.ContainsKey("Energy") && c.DynamicVars["Energy"].BaseValue > 0)
                    {
                        next.SimEnergy += (int)c.DynamicVars["Energy"].BaseValue;
                        addedDynEnergy = true;
                    }
                }
                catch { }
            }
            // #5.167 PRODUCTION conservation: PRODUCTION is Exhaust + Self Skill with an Energy
            // var, so it normally lands in the dynamic branch above. Keep an explicit id fallback
            // (2, or 3 upgraded) so a null DynamicVars probe still models the real gain exactly once.
            if (!noEnergyGainActor && !addedDynEnergy && u.Contains("PRODUCTION"))
            {
                next.SimEnergy += c.IsUpgraded ? 3 : 2;
                addedDynEnergy = true;
            }
            if (!noEnergyGainActor && foolTags.IsImpalePayoff && tgtImpaledPre && !addedDynEnergy && (u.Contains("BOW_SMACK") || u.Contains("SMACK")))
            {
                next.SimEnergy += 1;
            }
            if (!noEnergyGainActor && foolTags.IsJoy && !addedDynEnergy)
            {
                next.SimEnergy += 1;
            }
            if (!noEnergyGainActor && (u.Contains("ADRENALINE") || u.Contains("OFFERING"))) next.SimEnergy += 1;

            // #5.164 BulletTime: SetToFreeThisTurn on every non-X card in hand + NoDrawPower.
            // ExpandCandidates already reads SimFreeCard as a universal 0-cost grant, so the rest of
            // the hand immediately becomes playable at the simEnergy that is left after its cost.
            if (u.Contains("BULLET_TIME"))
            {
                next.SimFreeCard = true;
                // #5.172: the real card frees the WHOLE hand for the rest of the turn, so mark the
                // persistent flag as well - SimFreeCard alone would be spent by the very next card.
                next.SimBulletTimeFreeHand = true;
                next.SimNoDraw = true;
                next.SimNoDrawThisTurn = true;
            }

            // Directive #5.161: Track self-damage and pure energy generation in simulation
            // #5.166: also count the HP-loss EVENTS, because SPITE only needs "lost HP this turn"
            // and TEAR_ASUNDER's CalculatedHits scales with the number of HP-loss events.
            if (u.Contains("BLOODLETTING"))
            {
                next.SimSelfHpLossFromCards += 3;
                next.SimSelfHpLossCount++;
                next.SimEnergyGainOnlyPlays++;
            }
            else if (u.Contains("OFFERING"))
            {
                next.SimSelfHpLossFromCards += 6;
                next.SimSelfHpLossCount++;
            }
            else if (u.Contains("HEMOKINESIS"))
            {
                next.SimSelfHpLossFromCards += 2;
                next.SimSelfHpLossCount++;
            }
            else if (u.Contains("BREAKTHROUGH") || u.Contains("BLOOD_WALL") || u.Contains("BRAND"))
            {
                next.SimSelfHpLossCount++;
            }
            else if (u.Contains("SEEING_RED") || u.Contains("TURBO") || u.Contains("CONCENTRATE") || u.Contains("PRODUCTION"))
            {
                // #5.167: all one-shot pure-energy cards (incl. PRODUCTION) count so the beam
                // terminal can charge a wasted-exhaust-energy penalty when they buy nothing.
                next.SimEnergyGainOnlyPlays++;
            }
            else if (!noEnergyGainActor)
            {
                int pureEnergyGain;
                if (LearnedValueStore.IsPureEnergyGainCard(c, out pureEnergyGain)) next.SimEnergyGainOnlyPlays++;
            }

            // Directive #5.159: Enchantment secondary play effects (Corrupted self-damage, Sown energy, Swift draw, Inky weak)
            if (c.Enchantment != null)
            {
                string enchName = c.Enchantment.GetType().Name.ToUpperInvariant();
                bool isNormalStatus = true;
                try
                {
                    isNormalStatus = c.Enchantment.Status == MegaCrit.Sts2.Core.Entities.Enchantments.EnchantmentStatus.Normal;
                }
                catch { }
                bool isEnchActive = isNormalStatus && !next.SimConsumedEnchantments.Contains(c);

                if (enchName.Contains("CORRUPTED"))
                {
                    next.SimSelfHpLossFromCards += 2;
                    next.SimSelfHpLossCount++;
                }
                if (enchName.Contains("SOWN"))
                {
                    if (isEnchActive)
                    {
                        if (!noEnergyGainActor) next.SimEnergy += Math.Max(1, c.Enchantment.Amount);
                        next.SimConsumedEnchantments.Add(c);
                    }
                }
                if (enchName.Contains("SWIFT"))
                {
                    if (isEnchActive)
                    {
                        int drawAmt = Math.Max(1, c.Enchantment.Amount);
                        next.SimNextTurnDraw += drawAmt;
                        next.SimConsumedEnchantments.Add(c);
                    }
                }
                if (enchName.Contains("INKY"))
                {
                    if (c.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AllEnemies && cs != null && cs.Enemies != null)
                    {
                        for (int ei = 0; ei < cs.Enemies.Count; ei++)
                        {
                            Creature en = cs.Enemies[ei];
                            if (en != null && en.IsAlive && en.CurrentHp > 0)
                            {
                                next.SimAddedWeak.Add(en);
                            }
                        }
                    }
                    else if (chosen.TargetCreature != null)
                    {
                        next.SimAddedWeak.Add(chosen.TargetCreature);
                    }
                }
                if (enchName.Contains("VIGOROUS") || enchName.Contains("GLAM"))
                {
                    if (isEnchActive)
                    {
                        next.SimConsumedEnchantments.Add(c);
                    }
                }
            }

            int baseStretch = (actor != null && actor.Creature != null) ? LearnedValueStore.GetPowerAmount(actor.Creature, "STRETCH_POWER") : 0;
            if (baseStretch <= 0 && actor != null && actor.Creature != null) baseStretch = LearnedValueStore.GetPowerAmount(actor.Creature, "STRETCH");
            int stretchBefore = (curSim != null && curSim.SimConsumedStretch) ? 0 : (baseStretch + (curSim != null ? curSim.SimStretchDelta : 0));

            double blk = LearnedValueStore.EstimateCardEffectiveBlock(c, actor, curSim);
            // #5.164 ShadowmeldPower doubles Block gained afterwards this turn; set the flag when
            // Shadowmeld itself resolves so later Defend / LegSweep / DodgeAndRoll cash it in.
            if (u.Contains("SHADOWMELD"))
            {
                int meldAmt = 2;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("ShadowmeldPower")) meldAmt = Math.Max(1, (int)c.DynamicVars["ShadowmeldPower"].BaseValue); } catch { }
                next.SimShadowmeld = meldAmt > 0;
            }
            if (c.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AllAllies)
            {
                int aliveMatesBlk = FoolSemantics5_196.CountAliveTeammates(cs, actor);
                int teamBlkGain = (int)Math.Floor(blk + 1e-6);
                if (teamBlkGain > 0 && aliveMatesBlk > 0)
                {
                    next.SimTeamBlockGained += teamBlkGain;
                }
            }
            else if (c.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyAlly)
            {
                Creature allyTgt = chosen.TargetCreature;
                if (allyTgt == null)
                {
                    var fm = LearnedValueStore.FindTeammatePlayer(cs, actor);
                    if (fm != null) allyTgt = fm.Creature;
                }
                int singleAllyBlk = 0;
                if (u.Contains("DEMONIC_SHIELD"))
                {
                    int curOwnerBlk = (actor != null && actor.Creature != null) ? Math.Max(0, actor.Creature.Block) : 0;
                    singleAllyBlk = curOwnerBlk + Math.Max(0, next.SimActorBlock);
                }
                else if (blk > 0.0)
                {
                    singleAllyBlk = (int)Math.Floor(blk + 1e-6);
                }
                if (allyTgt != null && singleAllyBlk > 0)
                {
                    int prevAllyBlk = next.SimAllyAddedBlock.ContainsKey(allyTgt) ? next.SimAllyAddedBlock[allyTgt] : 0;
                    next.SimAllyAddedBlock[allyTgt] = prevAllyBlk + singleAllyBlk;
                }
            }
            else if (c.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyPlayer
                && chosen.TargetCreature != null && actor != null && chosen.TargetCreature != actor.Creature)
            {
                int singleAllyBlk = (int)Math.Floor(blk + 1e-6);
                if (singleAllyBlk > 0)
                {
                    int prevAllyBlk = next.SimAllyAddedBlock.ContainsKey(chosen.TargetCreature) ? next.SimAllyAddedBlock[chosen.TargetCreature] : 0;
                    next.SimAllyAddedBlock[chosen.TargetCreature] = prevAllyBlk + singleAllyBlk;
                }
            }
            else if (blk > 0)
            {
                int blkGain = (int)Math.Round(blk);
                if (next.SimShadowmeld && !u.Contains("SHADOWMELD")) blkGain *= 2;
                next.SimActorBlock += blkGain;
                bool hasBeaconOfHope = next.SimBeaconOfHopeActive
                    || (actor != null && actor.Creature != null && LearnedValueStore.HasPowerExact(actor.Creature, "BEACON_OF_HOPE", "BeaconOfHopePower"));
                if (hasBeaconOfHope && blkGain >= 2)
                {
                    int aliveMatesBeacon = FoolSemantics5_196.CountAliveTeammates(cs, actor);
                    int hopeShare = (int)Math.Floor(blkGain * 0.5 + 1e-6);
                    if (hopeShare >= 1 && aliveMatesBeacon > 0)
                    {
                        next.SimTeamBlockGained += hopeShare;
                    }
                }
                if (!foolTags.GrantsStretch)
                {
                    next.SimConsumedStretch = true;
                    if (stretchBefore > 0) next.SimLastConsumedStretch = stretchBefore;
                    next.SimStretchDelta = 0;
                }
            }
            if (foolTags.GrantsStretch)
            {
                int stretchGain = 4;
                try
                {
                    if (c.DynamicVars != null)
                    {
                        if (c.DynamicVars.ContainsKey("StretchPower") && c.DynamicVars["StretchPower"].BaseValue > 0) stretchGain = (int)c.DynamicVars["StretchPower"].BaseValue;
                        else if (c.DynamicVars.ContainsKey("Stretch") && c.DynamicVars["Stretch"].BaseValue > 0) stretchGain = (int)c.DynamicVars["Stretch"].BaseValue;
                    }
                }
                catch { }
                next.SimConsumedStretch = false;
                next.SimStretchDelta += stretchGain;
            }
            // #5.199: BlossomShot (sts2.dll) deals Damage and grants StretchPower = unblocked HP damage.
            if (FoolSemantics5_196.NormalizeCardToken(u) == "BLOSSOM_SHOT" && chosen.TargetCreature != null)
            {
                int enemyBlk = Math.Max(0, chosen.TargetCreature.Block);
                double blossomDmg = LearnedValueStore.EstimateCardEffectiveDamage(c, actor, chosen.TargetCreature, 1, curSim, curSim != null ? curSim.SimEnergy : 0);
                int stretchGain = Math.Max(0, Math.Min(chosen.TargetCreature.CurrentHp, (int)Math.Round(blossomDmg) - enemyBlk));
                if (stretchGain > 0)
                {
                    next.SimConsumedStretch = false;
                    next.SimStretchDelta += stretchGain;
                }
            }
            if (foolTags.RestoresStretch)
            {
                next.SimConsumedStretch = false;
                if (next.SimLastConsumedStretch > 0)
                {
                    int missing = next.SimLastConsumedStretch - (baseStretch + next.SimStretchDelta);
                    if (missing > 0) next.SimStretchDelta += missing;
                }
            }

            // Directive #5.160 Full Defect (故障机器人) OrbQueue & 91-Card Simulation
            if (u.Contains("ZAP") || u.Contains("BALL_LIGHTNING"))
            {
                LearnedValueStore.SimulateChannelOrb(actor, cs, next, LearnedValueStore.SimOrbKind.Lightning, 1);
            }
            else if (u.Contains("TEMPEST"))
            {
                int tempChannels = Math.Max(1, curSim != null ? curSim.SimEnergy : 1) + (c.IsUpgraded ? 1 : 0);
                LearnedValueStore.SimulateChannelOrb(actor, cs, next, LearnedValueStore.SimOrbKind.Lightning, tempChannels);
            }
            else if (u.Contains("VOLTAIC"))
            {
                LearnedValueStore.SimulateChannelOrb(actor, cs, next, LearnedValueStore.SimOrbKind.Lightning, c.IsUpgraded ? 3 : 2);
            }
            else if (u.Contains("COLD_SNAP"))
            {
                LearnedValueStore.SimulateChannelOrb(actor, cs, next, LearnedValueStore.SimOrbKind.Frost, 1);
            }
            else if (u.Contains("COOLHEADED"))
            {
                LearnedValueStore.SimulateChannelOrb(actor, cs, next, LearnedValueStore.SimOrbKind.Frost, 1);
                int chDraw = c.IsUpgraded ? 2 : 1;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("Cards")) chDraw = Math.Max(0, (int)c.DynamicVars["Cards"].BaseValue); } catch { }
                next.SimNextTurnDraw += chDraw;
                // #5.178: the cards arrive THIS turn; if we still have Energy or a 0-cost follow-up,
                // they are immediately playable (Frost orb + draw is a real tempo line).
                bool chCanUse = next.SimEnergy > 0;
                if (!chCanUse && actor != null && actor.PlayerCombatState != null
                    && actor.PlayerCombatState.Hand != null && actor.PlayerCombatState.Hand.Cards != null)
                {
                    for (int chi = 0; chi < actor.PlayerCombatState.Hand.Cards.Count; chi++)
                    {
                        CardModel chc = actor.PlayerCombatState.Hand.Cards[chi];
                        if (chc == null || chc == c) continue;
                        try
                        {
                            if (LearnedValueStore.GetEffectiveCardEnergyCost(chc, actor, curSim) <= 0)
                            {
                                chCanUse = true;
                                break;
                            }
                        }
                        catch { }
                    }
                }
                if (chCanUse) next.SimCardDrawValue += chDraw;
            }
            else if (u.Contains("GLACIER"))
            {
                LearnedValueStore.SimulateChannelOrb(actor, cs, next, LearnedValueStore.SimOrbKind.Frost, 2);
            }
            else if (u.Contains("CHILL"))
            {
                int chillCnt = 1;
                if (cs != null && cs.Enemies != null)
                {
                    int alive = 0;
                    for (int ei = 0; ei < cs.Enemies.Count; ei++)
                    {
                        if (cs.Enemies[ei] != null && cs.Enemies[ei].IsAlive) alive++;
                    }
                    chillCnt = Math.Max(1, alive);
                }
                LearnedValueStore.SimulateChannelOrb(actor, cs, next, LearnedValueStore.SimOrbKind.Frost, chillCnt);
            }
            else if (u.Contains("HIBERNATE"))
            {
                LearnedValueStore.SimulateChannelOrb(actor, cs, next, LearnedValueStore.SimOrbKind.Frost, c.IsUpgraded ? 3 : 2);
            }
            else if (u.Contains("ICE_LANCE"))
            {
                LearnedValueStore.SimulateChannelOrb(actor, cs, next, LearnedValueStore.SimOrbKind.Frost, 3);
            }
            else if (u.Contains("DARKNESS"))
            {
                LearnedValueStore.SimulateChannelOrb(actor, cs, next, LearnedValueStore.SimOrbKind.Dark, 1);
                for (int oi = 0; oi < next.SimOrbs.Count; oi++)
                {
                    if (next.SimOrbs[oi].Kind == LearnedValueStore.SimOrbKind.Dark)
                        next.SimOrbs[oi].EvokeAccum += (c.IsUpgraded ? 12 : 6);
                }
            }
            else if (u.Contains("SHADOW_SHIELD"))
            {
                LearnedValueStore.SimulateChannelOrb(actor, cs, next, LearnedValueStore.SimOrbKind.Dark, 1);
            }
            else if (u.Contains("NULL"))
            {
                LearnedValueStore.SimulateChannelOrb(actor, cs, next, LearnedValueStore.SimOrbKind.Dark, 1);
                if (chosen.TargetCreature != null) next.SimAddedWeak.Add(chosen.TargetCreature);
            }
            else if (u.Contains("CONSUMING_SHADOW"))
            {
                LearnedValueStore.SimulateChannelOrb(actor, cs, next, LearnedValueStore.SimOrbKind.Dark, c.IsUpgraded ? 3 : 2);
            }
            else if (u.Contains("FUSION"))
            {
                LearnedValueStore.SimulateChannelOrb(actor, cs, next, LearnedValueStore.SimOrbKind.Plasma, 1);
            }
            else if (u.Contains("IGNITION"))
            {
                LearnedValueStore.SimulateChannelOrb(actor, cs, next, LearnedValueStore.SimOrbKind.Plasma, 1);
            }
            else if (u.Contains("METEOR_STRIKE"))
            {
                LearnedValueStore.SimulateChannelOrb(actor, cs, next, LearnedValueStore.SimOrbKind.Plasma, 3);
            }
            else if (u.Contains("GLASSWORK"))
            {
                LearnedValueStore.SimulateChannelOrb(actor, cs, next, LearnedValueStore.SimOrbKind.Glass, 1);
            }
            else if (u.Contains("REFRACT"))
            {
                LearnedValueStore.SimulateChannelOrb(actor, cs, next, LearnedValueStore.SimOrbKind.Glass, 2);
            }
            else if (u.Contains("SPINNER"))
            {
                if (c.IsUpgraded) LearnedValueStore.SimulateChannelOrb(actor, cs, next, LearnedValueStore.SimOrbKind.Glass, 1);
            }
            else if (u.Contains("RAINBOW"))
            {
                LearnedValueStore.SimulateChannelOrb(actor, cs, next, LearnedValueStore.SimOrbKind.Lightning, 1);
                LearnedValueStore.SimulateChannelOrb(actor, cs, next, LearnedValueStore.SimOrbKind.Frost, 1);
                LearnedValueStore.SimulateChannelOrb(actor, cs, next, LearnedValueStore.SimOrbKind.Dark, 1);
            }
            else if (u.Contains("CHAOS"))
            {
                LearnedValueStore.SimulateChannelOrb(actor, cs, next, LearnedValueStore.SimOrbKind.Lightning, 1);
                if (c.IsUpgraded) LearnedValueStore.SimulateChannelOrb(actor, cs, next, LearnedValueStore.SimOrbKind.Frost, 1);
            }
            else if (u.Contains("DUALCAST"))
            {
                if (next.SimOrbs.Count > 0)
                {
                    LearnedValueStore.SimulateEvokeOrbAt(actor, cs, next, 0, 2);
                    next.SimOrbs.RemoveAt(0);
                }
            }
            else if (u.Contains("QUADCAST"))
            {
                if (next.SimOrbs.Count > 0)
                {
                    LearnedValueStore.SimulateEvokeOrbAt(actor, cs, next, 0, 4);
                    next.SimOrbs.RemoveAt(0);
                }
            }
            else if (u.Contains("MULTI_CAST"))
            {
                int mcCount = Math.Max(1, curSim != null ? curSim.SimEnergy : 1) + (c.IsUpgraded ? 1 : 0);
                if (next.SimOrbs.Count > 0)
                {
                    LearnedValueStore.SimulateEvokeOrbAt(actor, cs, next, 0, mcCount);
                    next.SimOrbs.RemoveAt(0);
                }
            }
            else if (u.Contains("SHATTER"))
            {
                while (next.SimOrbs.Count > 0)
                {
                    LearnedValueStore.SimulateEvokeOrbAt(actor, cs, next, 0, 1);
                    next.SimOrbs.RemoveAt(0);
                }
            }
            else if (u.Contains("TESLA_COIL"))
            {
                int lPassCount = c.IsUpgraded ? 2 : 1;
                int effF = ((actor != null && actor.Creature != null) ? LearnedValueStore.GetPowerAmountExact(actor.Creature, "FOCUS_POWER", "FocusPower") : 0) + next.SimFocusDelta;
                int lDmg = Math.Max(0, 3 + effF) * lPassCount;
                if (chosen.TargetCreature != null)
                {
                    next.SimExtraDamage[chosen.TargetCreature] = (next.SimExtraDamage.ContainsKey(chosen.TargetCreature) ? next.SimExtraDamage[chosen.TargetCreature] : 0) + lDmg;
                }
            }
            else if (u.Contains("CAPACITOR"))
            {
                next.SimOrbCapacity += (c.IsUpgraded ? 3 : 2);
            }
            else if (u.Contains("MODDED"))
            {
                next.SimOrbCapacity += (c.IsUpgraded ? 2 : 1);
                next.SimNextTurnDraw += (c.IsUpgraded ? 2 : 1);
            }
            else if (u.Contains("BULK_UP"))
            {
                next.SimOrbCapacity = Math.Max(0, next.SimOrbCapacity - 1);
                next.SimStrengthDelta += (c.IsUpgraded ? 3 : 2);
            }
            else if (u.Contains("DEFRAGMENT"))
            {
                next.SimFocusDelta += (c.IsUpgraded ? 2 : 1);
            }
            else if (u.Contains("HOTFIX"))
            {
                next.SimFocusDelta += (c.IsUpgraded ? 3 : 2);
            }
            else if (u.Contains("FOCUSED_STRIKE"))
            {
                next.SimFocusDelta += (c.IsUpgraded ? 2 : 1);
            }
            else if (u.Contains("SYNCHRONIZE"))
            {
                int distinctTypes = 0;
                if (next.SimOrbs != null)
                {
                    var kinds = new HashSet<LearnedValueStore.SimOrbKind>();
                    for (int oi = 0; oi < next.SimOrbs.Count; oi++) kinds.Add(next.SimOrbs[oi].Kind);
                    distinctTypes = kinds.Count;
                }
                next.SimFocusDelta += distinctTypes * (c.IsUpgraded ? 2 : 1);
            }
            else if (u.Contains("BIASED_COGNITION"))
            {
                next.SimFocusDelta += (c.IsUpgraded ? 5 : 4);
            }
            else if (u.Contains("HYPERBEAM"))
            {
                next.SimFocusDelta -= 3;
            }
            else if (u.Contains("COMPACT"))
            {
                int statusInHand = LearnedValueStore.CountStatusCardsInHand(actor);
                if (statusInHand > 0)
                {
                    next.SimEnergy += statusInHand * (c.IsUpgraded ? 2 : 1);
                    next.SimNextTurnDraw += statusInHand;
                }
            }
            else if (u.Contains("SYNTHESIS"))
            {
                next.SimFreePower = true;
                next.SimFreePowerCount++;
            }
            else if (u.Contains("SIGNAL_BOOST"))
            {
                next.SimSignalBoostLeft += (c.IsUpgraded ? 2 : 1);
            }
            else if (u.Contains("COMPILE_DRIVER"))
            {
                int distinctKinds = 0;
                if (next.SimOrbs != null)
                {
                    var kinds = new HashSet<LearnedValueStore.SimOrbKind>();
                    for (int oi = 0; oi < next.SimOrbs.Count; oi++) kinds.Add(next.SimOrbs[oi].Kind);
                    distinctKinds = kinds.Count;
                }
                next.SimNextTurnDraw += distinctKinds;
            }
            else if (u.Contains("FTL"))
            {
                int ftlLimit = c.IsUpgraded ? 4 : 3;
                if (next.SimCardsPlayedThisTurn <= ftlLimit) next.SimNextTurnDraw += 1;
            }
            else if (u.Contains("REBOOT"))
            {
                next.SimNextTurnDraw += (c.IsUpgraded ? 6 : 4);
            }
            else if (u.Contains("SKIM"))
            {
                next.SimNextTurnDraw += (c.IsUpgraded ? 4 : 3);
            }
            else if (u.Contains("OVERCLOCK"))
            {
                next.SimNextTurnDraw += (c.IsUpgraded ? 3 : 2);
            }
            else if (u.Contains("PREDATOR"))
            {
                next.SimNextTurnDraw += 2;
            }
            else if (u.Contains("TURBO"))
            {
                next.SimEnergy += (c.IsUpgraded ? 3 : 2);
            }
            else if (u.Contains("DOUBLE_ENERGY"))
            {
                if (!noEnergyGainActor) next.SimEnergy *= 2;
            }
            else if (u.Contains("CHARGE_BATTERY"))
            {
                next.SimNextTurnEnergy += 1;
            }
            else if (u.Contains("ENERGY_SURGE"))
            {
                if (!noEnergyGainActor) next.SimEnergy += (c.IsUpgraded ? 3 : 2);
            }

            if (u.Contains("INFLAME") || u.Contains("SPOT_WEAKNESS") || u.Contains("FLEX") || u.Contains("DEMON_FORM") || u.Contains("FIGHT_ME") || u.Contains("BRAND")) next.SimStrengthDelta += 2;
            if (u.Contains("BATTLE_TRANCE")) next.SimNoDrawThisTurn = true;

            // ---- Directive #5.171 Task 2: SELF Exhaust vs COLLATERAL Exhaust ----------------
            // The old single `exGain` counter claimed an Exhaust proc even when the hand was EMPTY
            // (TRUE_GRIT / BURNING_PACT / SECOND_WIND / BRAND / SCAVENGE with 0 other cards), which
            // made FeelNoPain / DarkEmbrace fire for a card that never existed and made FiendFire
            // assume `hand-1` victims unconditionally. sts2 simply exhausts `min(remaining, N)` and
            // still pays the FULL fixed payoff, so the two sources are now counted separately and
            // the collateral part is clamped by what is really left in hand.
            int selfExhaust = 0;
            if (hasCorruption && c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Skill) selfExhaust += 1;
            // #5.167: ANY played card carrying the live CardKeyword.Exhaust (including Colorless /
            // foreign utility cards) is itself an Exhaust.
            if (LearnedValueStore.CardHasExhaust(c)) selfExhaust = Math.Max(selfExhaust, 1);

            int collateralExhaust = 0;
            if (u.Contains("TRUE_GRIT") || u.Contains("BURNING_PACT") || u.Contains("BRAND") || u.Contains("HAVOC") || u.Contains("CINDER") || u.Contains("STOKE")) collateralExhaust += 1;
            else if (u.Contains("SECOND_WIND")) collateralExhaust += 2;
            else if (u.Contains("FIEND_FIRE"))
            {
                int handCnt = (actor != null && actor.PlayerCombatState != null && actor.PlayerCombatState.Hand != null && actor.PlayerCombatState.Hand.Cards != null)
                    ? actor.PlayerCombatState.Hand.Cards.Count : 2;
                collateralExhaust += Math.Max(0, handCnt - 1);
            }
            else if (u.Contains("OFFERING") || u.Contains("FORGOTTEN_RITUAL") || u.Contains("MOLTEN_FIST") || u.Contains("TREMBLE") || u.Contains("DOMINATE"))
            {
                collateralExhaust += 1;
            }
            // THRASH is modelled by its own lowest-Attack burn block further down.
            if (collateralExhaust > 0)
            {
                collateralExhaust = ConsumeSimCollateralExhaust(actor, c, next, usedCards, collateralExhaust);
            }
            int exGain = selfExhaust + collateralExhaust;
            if (exGain > 0)
            {
                next.SimExhaustedCount += exGain;
                next.SimExhaustedCountThisTurn += exGain;
                int fnpAmt = (actor != null && actor.Creature != null) ? LearnedValueStore.GetPowerAmount(actor.Creature, "FEEL_NO_PAIN") : 0;
                if (fnpAmt > 0) next.SimActorBlock += fnpAmt * exGain;
                int deAmt = (actor != null && actor.Creature != null) ? LearnedValueStore.GetPowerAmount(actor.Creature, "DARK_EMBRACE") : 0;
                if (deAmt > 0 && !next.SimNoDrawThisTurn) next.SimNextTurnDraw += deAmt * exGain;
            }

            // #5.166 THRASH (痛殴): the played card also Exhausts 1 random Attack from hand and adds
            // that Attack's damage to itself. The beam must not assume it can play Thrash AND every
            // Attack still in hand, so burn the lowest-priority Attack out of the simulated hand.
            if (u.Contains("THRASH") && usedCards != null && actor != null
                && actor.PlayerCombatState != null && actor.PlayerCombatState.Hand != null
                && actor.PlayerCombatState.Hand.Cards != null)
            {
                CardModel burnAttack = null;
                double burnDmg = double.MaxValue;
                int burnRank = int.MinValue;
                var thrashHand = actor.PlayerCombatState.Hand.Cards;
                for (int th = 0; th < thrashHand.Count; th++)
                {
                    CardModel hc = thrashHand[th];
                    if (hc == null || hc == c || hc.Id == null) continue;
                    if (hc.Type != MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack) continue;
                    if (usedCards.Contains(hc)) continue;
                    string hu2 = hc.Id.Entry.ToUpperInvariant();
                    bool keyish = hu2.Contains("FEED") || hu2.Contains("FIEND_FIRE") || hu2.Contains("BLUDGEON")
                        || hu2.Contains("WHIRLWIND") || hu2.Contains("BODY_SLAM") || hu2.Contains("BASH")
                        || hu2.Contains("UPPERCUT") || hu2.Contains("BREAK");
                    int rank = keyish ? 2 : (hu2.StartsWith("STRIKE_") ? 0 : 1);
                    double burnDmgVal = 0.0;
                    try { burnDmgVal = LearnedValueStore.EstimateCardEffectiveDamage(hc, actor, chosen.TargetCreature, 1, curSim, curSim != null ? curSim.SimEnergy : 0); } catch { }
                    if (rank > burnRank || (rank == burnRank && burnDmgVal < burnDmg))
                    {
                        burnRank = rank;
                        burnDmg = burnDmgVal;
                        burnAttack = hc;
                    }
                }
                if (burnAttack != null)
                {
                    usedCards.Add(burnAttack);
                    try { next.SimExhaustedCards.Add(burnAttack); } catch { }
                    try { next.SimCollateralExhaustCount++; } catch { }
                }
            }

            bool isAllEnemies = c.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AllEnemies;
            int aliveCount = 1;
            if (cs != null && cs.Enemies != null)
            {
                int ac = 0;
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    if (cs.Enemies[i] != null && cs.Enemies[i].IsAlive && cs.Enemies[i].CurrentHp > 0) ac++;
                }
                if (ac > 0) aliveCount = ac;
            }
            double dmg = LearnedValueStore.EstimateCardEffectiveDamage(c, actor, chosen.TargetCreature, aliveCount, curSim, curSim != null ? curSim.SimEnergy : 0);
            int singleDmg = isAllEnemies ? (int)Math.Floor(dmg / Math.Max(1, aliveCount) + 1e-6) : (int)Math.Floor(dmg + 1e-6);
            // #5.138: number of separate damage instances (needed for SLIPPERY_POWER stack shredding).
            int hitsCount = LearnedValueStore.GetCardHitCount(c, actor, curSim, curSim != null ? curSim.SimEnergy : 0);

            // #5.178 - unified enemy Strength loss. Replaces the old scattered MALAISE / PIERCING_WAIL
            // special cases and finally gives DARK_SHACKLES / CRUSH_UNDER / DYING_STAR / ENFEEBLING_TOUCH /
            // MANGLE / RESONANCE / SHARED_FATE / MONARCHS_GAZE real search-tree state transitions.
            int loss178 = 0;
            bool all178 = false;
            bool perm178 = false;
            bool onAtkPower178 = false;
            if (GetCardEnemyStrengthLossInfo(c, actor, curSim, out loss178, out all178, out perm178, out onAtkPower178)
                && loss178 > 0)
            {
                if (onAtkPower178)
                {
                    // MONARCHS_GAZE: install the power; every later Attack this turn applies one stack.
                    next.SimMonarchsGazeAmount = Math.Max(next.SimMonarchsGazeAmount, loss178);
                }
                else
                {
                    ApplySimEnemyStrengthLoss(next, cs, chosen.TargetCreature, all178, loss178, perm178);
                }
            }
            if (next.SimMonarchsGazeAmount > 0 && c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack)
            {
                // Each powered Attack hit subtracts the stack from that hit; one subtraction per card
                // is mathematically identical because the terminal applies the delta to EVERY hit.
                ApplySimEnemyStrengthLoss(next, cs, chosen.TargetCreature, isAllEnemies,
                    next.SimMonarchsGazeAmount, false);
            }

            // #5.169: consume the one-shot potion buffs. DUPLICATOR doubles exactly ONE card and
            // GIGANTIFICATION triples exactly ONE Attack; the estimates above already read them
            // through curSim, so clearing them here only affects the cards played afterwards.
            if (next.SimNextCardDouble) next.SimNextCardDouble = false;
            if (next.SimNextAttackMultiplier > 1.0
                && c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack)
            {
                next.SimNextAttackMultiplier = 1.0;
            }

            // #5.196: sts2.dll AimPower.AfterAttack consumes Aim on ANY Powered Attack
            if (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack)
            {
                next.SimConsumedAim = true;
                next.SimAimDelta = 0;
            }
            if (foolTags.GrantsAim)
            {
                int aimGain = 4;
                try
                {
                    if (c.DynamicVars != null)
                    {
                        if (c.DynamicVars.ContainsKey("AimPower") && c.DynamicVars["AimPower"].BaseValue > 0) aimGain = (int)c.DynamicVars["AimPower"].BaseValue;
                        else if (c.DynamicVars.ContainsKey("Aim") && c.DynamicVars["Aim"].BaseValue > 0) aimGain = (int)c.DynamicVars["Aim"].BaseValue;
                    }
                }
                catch { }
                next.SimConsumedAim = false;
                next.SimAimDelta += aimGain;
            }
            string foolNorm5196 = FoolSemantics5_196.NormalizeCardToken(u);
            if (foolNorm5196 == "QUIETUS")
            {
                int qGain = c.IsUpgraded ? 3 : 2;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("QuietusPower")) qGain = Math.Max(1, (int)c.DynamicVars["QuietusPower"].BaseValue); } catch { }
                if (qGain > next.SimQuietusAmount) next.SimQuietusAmount = qGain;
                next.SimQuietusUsed = false;
            }
            if (foolNorm5196 == "DISLIKE_YOU" && chosen.TargetCreature != null)
            {
                int dlGain = c.IsUpgraded ? 75 : 50;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("DislikeYouPower")) dlGain = Math.Max(1, (int)c.DynamicVars["DislikeYouPower"].BaseValue); } catch { }
                int prevDl = next.SimAddedDislikeYou.ContainsKey(chosen.TargetCreature) ? next.SimAddedDislikeYou[chosen.TargetCreature] : 0;
                next.SimAddedDislikeYou[chosen.TargetCreature] = prevDl + dlGain;
                next.SimDislikeYouConsumed.Remove(chosen.TargetCreature);
            }
            if (foolNorm5196 == "COVERING_FIRE")
            {
                int cfGain = 8;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("CoveringFirePower")) cfGain = Math.Max(1, (int)c.DynamicVars["CoveringFirePower"].BaseValue); } catch { }
                next.SimCoveringFireDelta += cfGain;
            }
            else if (foolNorm5196 == "SONG_PATH")
            {
                int spGain = 5;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("SongPathPower")) spGain = Math.Max(1, (int)c.DynamicVars["SongPathPower"].BaseValue); } catch { }
                next.SimSongPathDelta += spGain;
            }
            else if (foolNorm5196 == "VIOLENT_CHORD")
            {
                int vcGain = 6;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("ViolentChordPower")) vcGain = Math.Max(1, (int)c.DynamicVars["ViolentChordPower"].BaseValue); } catch { }
                next.SimViolentChordDelta += vcGain;
            }
            else if (foolNorm5196 == "LULLABY")
            {
                int lulGain = 8;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("LullabyPower")) lulGain = Math.Max(1, (int)c.DynamicVars["LullabyPower"].BaseValue); } catch { }
                next.SimLullabyDelta += lulGain;
            }
            else if (foolNorm5196 == "SERRATED_ARROWS")
            {
                int saGain = c.IsUpgraded ? 75 : 50;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("SerratedArrowsPower")) saGain = Math.Max(1, (int)c.DynamicVars["SerratedArrowsPower"].BaseValue); } catch { }
                next.SimSerratedArrowsDelta += saGain;
            }
            else if (foolNorm5196 == "EXPLOSIVE_ARROWS")
            {
                int expGain = c.IsUpgraded ? 8 : 6;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("ExplosiveArrowsPower")) expGain = Math.Max(1, (int)c.DynamicVars["ExplosiveArrowsPower"].BaseValue); } catch { }
                next.SimExplosiveArrowsDelta += expGain;
            }
            else if (foolNorm5196 == "ALL_IS_WELL")
            {
                int aiwGain = c.IsUpgraded ? 4 : 3;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("AllIsWellPower")) aiwGain = Math.Max(1, (int)c.DynamicVars["AllIsWellPower"].BaseValue); } catch { }
                next.SimAllIsWellDelta += aiwGain;
            }
            else if (foolNorm5196 == "YAH")
            {
                int yahGain = 1;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("YahPower")) yahGain = Math.Max(1, (int)c.DynamicVars["YahPower"].BaseValue); } catch { }
                next.SimYahDelta += yahGain;
            }
            else if (foolNorm5196 == "KI_VERSE")
            {
                int kvGain = c.IsUpgraded ? 2 : 1;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("KiVersePower")) kvGain = Math.Max(1, (int)c.DynamicVars["KiVersePower"].BaseValue); } catch { }
                next.SimKiVerseLeft += kvGain;
            }
            else if (foolNorm5196 == "MOTIF")
            {
                int motGain = 1;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("MotifPower")) motGain = Math.Max(1, (int)c.DynamicVars["MotifPower"].BaseValue); } catch { }
                next.SimMotifDelta += motGain;
            }
            else if (foolNorm5196 == "LOST_LUTE")
            {
                int luteGain = 1;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("LostLutePower")) luteGain = Math.Max(1, (int)c.DynamicVars["LostLutePower"].BaseValue); } catch { }
                next.SimLostLuteDelta += luteGain;
            }
            else if (foolNorm5196 == "ENCORE")
            {
                int encBudget = c.IsUpgraded ? 3 : 2;
                try
                {
                    if (c.DynamicVars != null && c.DynamicVars.ContainsKey("EncorePower")) encBudget = Math.Max(1, (int)c.DynamicVars["EncorePower"].BaseValue);
                    else if (c.DynamicVars != null && c.DynamicVars.ContainsKey("PlaysRemaining")) encBudget = Math.Max(1, (int)c.DynamicVars["PlaysRemaining"].BaseValue);
                }
                catch { }
                next.SimEncoreBudgetLeft = encBudget;
            }
            else if (next.SimEncoreBudgetLeft > 0)
            {
                next.SimEncoreBudgetLeft--;
            }
            if (foolTags.IsArcheryShot)
            {
                int aliveMates = FoolSemantics5_196.CountAliveTeammates(cs, actor);
                int teamBlk = FoolSemantics5_196.EstimateCoveringFireTeamBlock(actorC, true, next, aliveMates);
                if (teamBlk > 0) next.SimTeamBlockGained += teamBlk;
            }

            bool impaledEnemyKilled = false;
            bool anyKilledByShot = false;
            int dislodgedByHits = 0;
            bool isArrowAttackNow = LearnedValueStore.IsArrowAttackCard(c);
            int effExplosiveArrows = (actorC != null ? LearnedValueStore.GetPowerAmountExact(actorC, "EXPLOSIVE_ARROWS_POWER", "ExplosiveArrowsPower") : 0)
                + next.SimExplosiveArrowsDelta;
            if (isAllEnemies && cs != null && cs.Enemies != null)
            {
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    Creature en = cs.Enemies[i];
                    if (en == null || !en.IsAlive || en.CurrentHp <= 0) continue;
                    if (LearnedValueStore.IsAdaptableReviving(en)) continue;
                    int prev = next.SimExtraDamage.ContainsKey(en) ? next.SimExtraDamage[en] : 0;
                    int addedSimBlkE = next.SimEnemyAddedBlock.ContainsKey(en) ? next.SimEnemyAddedBlock[en] : 0;
                    int effHpBefore = (en.CurrentHp + Math.Max(0, en.Block + addedSimBlkE)
                        + LearnedValueStore.GetSimSkittishBlock(en, next)
                        + LearnedValueStore.GetSimCrabRageBlock(en, next)) - prev;
                    if (effHpBefore <= 0 && LearnedValueStore.HasAdaptablePhaseRevive(en)) continue;
                    double perTargetDmg = LearnedValueStore.EstimateCardEffectiveDamage(c, actor, en, 1, curSim, curSim != null ? curSim.SimEnergy : 0);
                    int targetDmg = Math.Max(0, (int)Math.Floor(perTargetDmg + 1e-6));
                    int appliedHere = (effHpBefore > 0 && LearnedValueStore.HasAdaptablePhaseRevive(en))
                        ? Math.Min(effHpBefore, targetDmg)
                        : targetDmg;
                    next.SimExtraDamage[en] = prev + appliedHere;
                    bool phaseKilledHere = effHpBefore > 0 && effHpBefore - appliedHere <= 0 && LearnedValueStore.HasAdaptablePhaseRevive(en);
                    if (effHpBefore > 0 && effHpBefore - appliedHere <= 0)
                    {
                        if (foolTags.IsArcheryShot) anyKilledByShot = true;
                        if (LearnedValueStore.HasPowerEntry(en, "IMPALED") || next.SimAddedImpaled.Contains(en)) impaledEnemyKilled = true;
                    }
                    if (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack && appliedHere > 0
                        && (LearnedValueStore.HasPowerEntry(en, "IMPALED") || next.SimAddedImpaled.Contains(en)))
                    {
                        int curProg = 0;
                        next.SimImpaledHitProgress.TryGetValue(en, out curProg);
                        curProg += Math.Max(1, hitsCount);
                        while (curProg >= 3)
                        {
                            curProg -= 3;
                            dislodgedByHits++;
                        }
                        next.SimImpaledHitProgress[en] = curProg;
                    }
                    if (!phaseKilledHere)
                    {
                        TryApplyDebuffRespectingArtifact(en, next,
                            u.Contains("SHOCKWAVE") || u.Contains("TERROR") || u.Contains("THUNDERCLAP"),
                            u.Contains("SHOCKWAVE") || u.Contains("CRIPPLING"));
                        if (foolTags.IsArcheryShot)
                        {
                            next.SimAddedImpaled.Add(en);
                            if (effExplosiveArrows > 0 && cs != null && cs.Enemies != null)
                            {
                                for (int exi = 0; exi < cs.Enemies.Count; exi++)
                                {
                                    Creature exEn = cs.Enemies[exi];
                                    if (exEn == null || !exEn.IsAlive || exEn.CurrentHp <= 0) continue;
                                    int exPrev = next.SimExtraDamage.ContainsKey(exEn) ? next.SimExtraDamage[exEn] : 0;
                                    next.SimExtraDamage[exEn] = exPrev + effExplosiveArrows;
                                }
                            }
                        }
                    }
                    if (isArrowAttackNow)
                    {
                        next.SimDislikeYouConsumed.Add(en);
                        next.SimAddedDislikeYou.Remove(en);
                    }
                    TrackBossSimState(next, en, hitsCount, appliedHere);
                }
            }
            else if (chosen.TargetCreature != null)
            {
                Creature tgtE = chosen.TargetCreature;
                if (!LearnedValueStore.IsAdaptableReviving(tgtE))
                {
                    int prev = next.SimExtraDamage.ContainsKey(tgtE) ? next.SimExtraDamage[tgtE] : 0;
                    int addedSimBlkE = next.SimEnemyAddedBlock.ContainsKey(tgtE) ? next.SimEnemyAddedBlock[tgtE] : 0;
                    int effHpBefore = (tgtE.CurrentHp + Math.Max(0, tgtE.Block + addedSimBlkE)
                        + LearnedValueStore.GetSimSkittishBlock(tgtE, next)
                        + LearnedValueStore.GetSimCrabRageBlock(tgtE, next)) - prev;
                    if (!(effHpBefore <= 0 && LearnedValueStore.HasAdaptablePhaseRevive(tgtE)))
                    {
                        int appliedHere = (effHpBefore > 0 && LearnedValueStore.HasAdaptablePhaseRevive(tgtE))
                            ? Math.Min(effHpBefore, singleDmg)
                            : singleDmg;
                        next.SimExtraDamage[tgtE] = prev + appliedHere;
                        TrackBossSimState(next, tgtE, hitsCount, appliedHere);
                        bool phaseKilledHere = effHpBefore > 0 && effHpBefore - appliedHere <= 0 && LearnedValueStore.HasAdaptablePhaseRevive(tgtE);
                        if (effHpBefore > 0 && effHpBefore - appliedHere <= 0)
                        {
                            if (foolTags.IsArcheryShot) anyKilledByShot = true;
                            if (LearnedValueStore.HasPowerEntry(tgtE, "IMPALED") || next.SimAddedImpaled.Contains(tgtE)) impaledEnemyKilled = true;
                        }
                        if (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack && appliedHere > 0
                            && (LearnedValueStore.HasPowerEntry(tgtE, "IMPALED") || next.SimAddedImpaled.Contains(tgtE)))
                        {
                            int curProg = 0;
                            next.SimImpaledHitProgress.TryGetValue(tgtE, out curProg);
                            curProg += Math.Max(1, hitsCount);
                            while (curProg >= 3)
                            {
                                curProg -= 3;
                                dislodgedByHits++;
                            }
                            next.SimImpaledHitProgress[tgtE] = curProg;
                        }
                        if (!phaseKilledHere)
                        {
                            bool simVuln = u.Contains("BASH") || u.Contains("UPPERCUT") || u.Contains("TERROR") || u.Contains("TRIP") || u.Contains("VULNERABLE") || u.Contains("TAG_TEAM")
                                || u.Contains("BREAK") || u.Contains("MOLTEN_FIST") || u.Contains("TREMBLE") || u.Contains("TAUNT") || u.Contains("DOMINATE");
                            bool simAppliesWeak = u.Contains("NEUTRALIZE") || u.Contains("CLOTHESLINE") || u.Contains("UPPERCUT")
                                || u.Contains("SUCKER_PUNCH") || u.Contains("LEG_SWEEP") || u.Contains("BLIND")
                                || u.Contains("HAZE") || u.Contains("SUPPRESS")
                                || u.Contains("VITRIOL") || u.Contains("MALAISE") || u.Contains("WEAK");
                            if (!simAppliesWeak && c.DynamicVars != null)
                            {
                                try
                                {
                                    foreach (var dvKey in c.DynamicVars.Keys)
                                    {
                                        if (dvKey != null && dvKey.IndexOf("WeakPower", StringComparison.OrdinalIgnoreCase) >= 0
                                            && c.DynamicVars[dvKey] != null && c.DynamicVars[dvKey].BaseValue > 0)
                                        {
                                            simAppliesWeak = true;
                                            break;
                                        }
                                    }
                                }
                                catch { }
                            }
                            TryApplyDebuffRespectingArtifact(tgtE, next, simVuln, simAppliesWeak);
                            if (u.Contains("IMPALE") || u.Contains("BRACE") || foolTags.IsArcheryShot)
                            {
                                next.SimAddedImpaled.Add(tgtE);
                                if (foolTags.IsArcheryShot && effExplosiveArrows > 0 && cs != null && cs.Enemies != null)
                                {
                                    for (int exi = 0; exi < cs.Enemies.Count; exi++)
                                    {
                                        Creature exEn = cs.Enemies[exi];
                                        if (exEn == null || !exEn.IsAlive || exEn.CurrentHp <= 0) continue;
                                        int exPrev = next.SimExtraDamage.ContainsKey(exEn) ? next.SimExtraDamage[exEn] : 0;
                                        next.SimExtraDamage[exEn] = exPrev + effExplosiveArrows;
                                    }
                                }
                            }
                        }
                        if (isArrowAttackNow)
                        {
                            next.SimDislikeYouConsumed.Add(tgtE);
                            next.SimAddedDislikeYou.Remove(tgtE);
                        }
                    }
                }
            }
            else if (c.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.RandomEnemy && singleDmg > 0 && cs != null && cs.Enemies != null)
            {
                // #5.197: RandomEnemy attacks (e.g. RICOCHET 3x4=12) have TargetCreature==null;
                // credit their real simulated damage to the first alive enemy so Beam scores them accurately.
                for (int ri = 0; ri < cs.Enemies.Count; ri++)
                {
                    Creature en = cs.Enemies[ri];
                    if (en == null || !en.IsAlive || en.CurrentHp <= 0) continue;
                    int prev = next.SimExtraDamage.ContainsKey(en) ? next.SimExtraDamage[en] : 0;
                    next.SimExtraDamage[en] = prev + singleDmg;
                    TrackBossSimState(next, en, hitsCount, singleDmg);
                    break;
                }
            }

            // #5.178 SUNDER (分离): a killing blow refunds 3 Energy immediately, which lets the beam
            // plan "repair HP -> SUNDER kill -> spend the refunded 3 on Block / draw / another attack".
            if (u.Contains("SUNDER"))
            {
                next.SimSunderPlayed = true;
                Creature st = chosen.TargetCreature;
                if (st != null)
                {
                    int stAddedBlk = next.SimEnemyAddedBlock.ContainsKey(st) ? next.SimEnemyAddedBlock[st] : 0;
                    int stDmg = next.SimExtraDamage.ContainsKey(st) ? next.SimExtraDamage[st] : 0;
                    int stEffHp = st.CurrentHp + Math.Max(0, st.Block + stAddedBlk)
                        + (curSim != null ? LearnedValueStore.GetSimSkittishBlock(st, curSim) : 0) - stDmg;
                    if (stEffHp <= 0)
                    {
                        next.SimSunderLethal = true;
                        next.SimEnergy += 3;
                    }
                }
            }

            // #5.148 Universal PowerModel simulation state propagation (Buffer, Flutter, CurlUp, Burrowed, Enrage, Rage, Juggernaut)
            int simEnForHit = curSim != null ? curSim.SimEnergy : 0;
            if (isAllEnemies && cs != null && cs.Enemies != null)
            {
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    Creature en = cs.Enemies[i];
                    if (en == null || !en.IsAlive || en.CurrentHp <= 0) continue;
                    var ho = LearnedValueStore.EvaluateCardHitOutcome(c, actor, en, aliveCount, curSim, simEnForHit);
                    if (ho.BufferStripped > 0)
                    {
                        int bc = next.SimBufferConsumed.ContainsKey(en) ? next.SimBufferConsumed[en] : 0;
                        next.SimBufferConsumed[en] = bc + ho.BufferStripped;
                    }
                    if (ho.FlutterStripped > 0)
                    {
                        int fc = next.SimFlutterConsumed.ContainsKey(en) ? next.SimFlutterConsumed[en] : 0;
                        next.SimFlutterConsumed[en] = fc + ho.FlutterStripped;
                    }
                    if (ho.StunsFlutter || ho.BreaksBurrowed) next.SimEnemyStunned.Add(en);
                    if (ho.BreaksBurrowed) next.SimEnemyBlockBroken.Add(en);
                    if (ho.TriggersCurlUp)
                    {
                        next.SimCurlUpTriggered.Add(en);
                        int ab = next.SimEnemyAddedBlock.ContainsKey(en) ? next.SimEnemyAddedBlock[en] : 0;
                        next.SimEnemyAddedBlock[en] = ab + ho.CurlUpBlock;
                    }
                }
            }
            else if (chosen.TargetCreature != null)
            {
                Creature en = chosen.TargetCreature;
                var ho = LearnedValueStore.EvaluateCardHitOutcome(c, actor, en, aliveCount, curSim, simEnForHit);
                if (ho.BufferStripped > 0)
                {
                    int bc = next.SimBufferConsumed.ContainsKey(en) ? next.SimBufferConsumed[en] : 0;
                    next.SimBufferConsumed[en] = bc + ho.BufferStripped;
                }
                if (ho.FlutterStripped > 0)
                {
                    int fc = next.SimFlutterConsumed.ContainsKey(en) ? next.SimFlutterConsumed[en] : 0;
                    next.SimFlutterConsumed[en] = fc + ho.FlutterStripped;
                }
                if (ho.StunsFlutter || ho.BreaksBurrowed) next.SimEnemyStunned.Add(en);
                if (ho.BreaksBurrowed) next.SimEnemyBlockBroken.Add(en);
                if (ho.TriggersCurlUp)
                {
                    next.SimCurlUpTriggered.Add(en);
                    int ab = next.SimEnemyAddedBlock.ContainsKey(en) ? next.SimEnemyAddedBlock[en] : 0;
                    next.SimEnemyAddedBlock[en] = ab + ho.CurlUpBlock;
                }
            }
            // #5.177 Task 2: Act-2 (Hive) reactions, applied to the node's sim once per card play:
            // TenderPower drains -1 Str / -1 Dex per card, FlutterPower stacks tick down (and stun the
            // hopper at zero), a broken Burrowed shell stuns the tunneler, PersonalHive counts the
            // Dazed it buys, SlumberPower tracks the wake, SurroundedPower records the facing flip.
            Act2HiveSemantics.ApplyCardPlayToSim(next, actor, c, chosen.TargetCreature, hitsCount, isAllEnemies, cs);
            // #5.180: Act-3 sim bookkeeping (ChainsOfBindingPower's single Bound slot per turn).
            Act3GlorySemantics.ApplyCardPlayToSim(next, actor, c, chosen.TargetCreature, hitsCount, isAllEnemies, cs);
            // #5.181: Act-1 sim hook (symmetry / future per-card bookkeeping).
            Act1Semantics.ApplyCardPlayToSim(next, actor, c, chosen.TargetCreature, hitsCount, isAllEnemies, cs);
            if (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack && actor != null && actor.Creature != null)
            {
                int rageAmt = LearnedValueStore.GetPowerAmountExact(actor.Creature, "RAGE_POWER", "RagePower");
                if (rageAmt > 0) next.SimActorBlock += rageAmt;
            }
            if (blk > 0 && actor != null && actor.Creature != null && cs != null && cs.Enemies != null)
            {
                int juggAmt = LearnedValueStore.GetPowerAmountExact(actor.Creature, "JUGGERNAUT_POWER", "JuggernautPower");
                if (juggAmt > 0)
                {
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        Creature en = cs.Enemies[i];
                        if (en != null && en.IsAlive && en.CurrentHp > 0)
                        {
                            int prev = next.SimExtraDamage.ContainsKey(en) ? next.SimExtraDamage[en] : 0;
                            next.SimExtraDamage[en] = prev + juggAmt;
                            break;
                        }
                    }
                }
            }
            if (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Skill && cs != null && cs.Enemies != null)
            {
                bool hasTaintedAffliction = false;
                int taintedCardAmt = 0;
                try
                {
                    if (c.Affliction != null && c.Affliction.Id != null
                        && c.Affliction.Id.Entry != null
                        && c.Affliction.Id.Entry.IndexOf("TAINTED", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        hasTaintedAffliction = true;
                        taintedCardAmt = Math.Max(1, c.Affliction.Amount);
                    }
                }
                catch { }
                var rc2465 = LearnedValueStore.GetActiveBeamRootCache(cs);
                int maxVitalSpark = 0;
                if (rc2465 == null || rc2465.HasVitalSparkOrEnrageEnemy)
                {
                    bool triggeredAliveEnrage = false;
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        Creature en = cs.Enemies[i];
                        if (en == null || !en.IsAlive || en.CurrentHp <= 0) continue;
                        int enrageAmt = Act2EliteTactics5_204.GetEnemyEnrageAmount(en);
                        if (enrageAmt > 0)
                        {
                            int prevS = next.HasSimEnemyStrengthDelta && next.SimEnemyStrengthDelta.ContainsKey(en) ? next.SimEnemyStrengthDelta[en] : 0;
                            next.SimEnemyStrengthDelta[en] = prevS + enrageAmt;
                            int extraHere = next.HasSimExtraDamage && next.SimExtraDamage.ContainsKey(en) ? next.SimExtraDamage[en] : 0;
                            if (en.CurrentHp + Math.Max(0, en.Block) - extraHere > 0)
                            {
                                triggeredAliveEnrage = true;
                                next.SimEnrageStrGainedTotal += enrageAmt;
                            }
                        }
                        int vsAmt = Act2EliteTactics5_204.GetEnemyVitalSparkAmount(en);
                        if (vsAmt > maxVitalSpark) maxVitalSpark = vsAmt;
                    }
                    if (triggeredAliveEnrage && !ObserverMode.IsObserverOnlyActive() && cs.Players != null && cs.Players.Count >= 2)
                    {
                        next.SimEnrageSkillsPlayedThisTurn++;
                        int blkGainEnr = (next.SimActorBlock - curSim.SimActorBlock) + (next.SimTeamBlockGained - curSim.SimTeamBlockGained);
                        if (blkGainEnr <= 0)
                        {
                            next.SimEnrageFillerSkillsPlayedThisTurn++;
                        }
                    }
                }
                if (hasTaintedAffliction && taintedCardAmt > 0)
                {
                    next.SimActorTaintedAdded += taintedCardAmt;
                }
                else if (maxVitalSpark > 0)
                {
                    next.SimActorTaintedAdded += maxVitalSpark;
                }
            }

            // #5.143 / #5.226 THORNS_POWER / SHARP_HIDE / FLAME_BARRIER: BeforeDamageReceived fires
            // BEFORE the enemy takes damage, so pass pre-card `sim` so killing-blow AoE/RandomEnemy
            // attacks still pay reflect against every living body touched on cast.
            if (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack)
            {
                int reflectCarriers = 0;
                next.SimThornsSelfDamage += LearnedValueStore.EstimateTotalAttackReflectHp(
                    c, cs, chosen.TargetCreature, hitsCount, singleDmg, curSim, out reflectCarriers);
            }
            // #5.143 ARTIFACT_POWER: pure poison/debuff skills (which do not go through
            // TryApplyDebuffRespectingArtifact) consume 1 Artifact stack when stacks remain.
            if (chosen.TargetCreature != null && c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Skill)
            {
                int artStacksSkill = LearnedValueStore.GetArtifactStacks(chosen.TargetCreature);
                int remArtSkill = Math.Max(0, artStacksSkill - next.GetSimArtifactSpent(chosen.TargetCreature));
                if (remArtSkill > 0 && (u.Contains("DEADLY_POISON") || u.Contains("BUBBLE_BUBBLE")
                    || u.Contains("SNAKEBITE") || u.Contains("BOUNCING_FLASK")))
                {
                    next.SpendSimArtifact(chosen.TargetCreature, 1);
                    next.SimArtifactWastedDebuffCount++;
                }
            }
            // #5.143 RAVENOUS_POWER: a CorpseSlug that survives a packmate's death gains +Amount
            // Strength (and is stunned for a turn). A simultaneous wipe leaves nobody alive to fire.
            if (cs != null && cs.Enemies != null && LearnedValueStore.CountRavenousCarriers(cs) > 0)
            {
                bool packmateDied = false;
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    Creature e = cs.Enemies[i];
                    if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                    if (LearnedValueStore.GetRavenousAmount(e) <= 0) continue;
                    int prevDmg = next.SimExtraDamage.ContainsKey(e) ? next.SimExtraDamage[e] : 0;
                    int eEff = (e.CurrentHp + Math.Max(0, e.Block) + LearnedValueStore.GetSimSkittishBlock(e, next)) - prevDmg;
                    if (eEff <= 0) { packmateDied = true; break; }
                }
                if (packmateDied)
                {
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        Creature e = cs.Enemies[i];
                        if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                        if (LearnedValueStore.GetRavenousAmount(e) <= 0) continue;
                        int prevDmg = next.SimExtraDamage.ContainsKey(e) ? next.SimExtraDamage[e] : 0;
                        int eEff = (e.CurrentHp + Math.Max(0, e.Block) + LearnedValueStore.GetSimSkittishBlock(e, next)) - prevDmg;
                        if (eEff > 0) next.SimRavenousBuffed.Add(e);
                    }
                }
            }

            // #5.145 Hive (Act 2): FranticEscape extends SandpitPower; CrabRage triggers +99 Block & +6 Strength on partner death
            if (LearnedValueStore.IsFranticEscapeCard(c))
            {
                next.SimSandpitDelta += 1;
            }
            if (cs != null && cs.Enemies != null)
            {
                bool anyCrabPartnerDied = false;
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    Creature e = cs.Enemies[i];
                    if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                    int prevDmg = next.SimExtraDamage.ContainsKey(e) ? next.SimExtraDamage[e] : 0;
                    int eEff = (e.CurrentHp + Math.Max(0, e.Block) + LearnedValueStore.GetSimSkittishBlock(e, next) + LearnedValueStore.GetSimCrabRageBlock(e, next)) - prevDmg;
                    if (eEff <= 0 && LearnedValueStore.HasCrabRagePower(e))
                    {
                        anyCrabPartnerDied = true;
                        break;
                    }
                }
                if (anyCrabPartnerDied)
                {
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        Creature e = cs.Enemies[i];
                        if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                        if (!LearnedValueStore.HasCrabRagePower(e)) continue;
                        int prevDmg = next.SimExtraDamage.ContainsKey(e) ? next.SimExtraDamage[e] : 0;
                        int eEff = (e.CurrentHp + Math.Max(0, e.Block) + LearnedValueStore.GetSimSkittishBlock(e, next) + LearnedValueStore.GetSimCrabRageBlock(e, next)) - prevDmg;
                        if (eEff > 0 && LearnedValueStore.GetSimCrabRageBlock(e, next) == 0)
                        {
                            next.SimCrabRageBlock[e] = 99;
                            next.SimCrabRageStrength[e] = 6;
                        }
                    }
                }
            }

            // #5.131 Fool Arrows, Loosen, Note Sequence & Sorrow->Joy state transitions
            if (foolTags.GrantsExtraArrow)
            {
                next.SimFoolActive = true;
                next.SimArrowsMax += 1;
                next.SimArrowsReady += 1;
            }
            int totalDislodgedArrows = dislodgedByHits;
            bool cardDislodgedByEffect = false;
            if (foolTags.DestroysArrow)
            {
                next.SimFoolActive = true;
                next.SimArrowsMax = 0;
                next.SimArrowsReady = 0;
                next.SimArrowsDestroyed = true;
                next.SimAtkSinceImpale = 0;
            }
            else if (next.SimFoolActive || foolTags.IsArcheryShot || foolTags.IsLoosenArrow || dislodgedByHits > 0 || impaledEnemyKilled || anyKilledByShot)
            {
                if (foolTags.IsArcheryShot)
                {
                    next.SimArrowsReady = Math.Max(0, next.SimArrowsReady - 1);
                }
                if (foolTags.IsLoosenArrow)
                {
                    next.SimArrowsReady = Math.Min(next.SimArrowsMax, next.SimArrowsReady + 1);
                    next.SimAtkSinceImpale = 0;
                    if (!cardDislodgedByEffect) { totalDislodgedArrows++; cardDislodgedByEffect = true; }
                }
                if (dislodgedByHits > 0)
                {
                    next.SimArrowsReady = Math.Min(next.SimArrowsMax, next.SimArrowsReady + dislodgedByHits);
                    next.SimAtkSinceImpale = 0;
                }
                if (impaledEnemyKilled || anyKilledByShot)
                {
                    next.SimArrowsReady = Math.Min(next.SimArrowsMax, next.SimArrowsReady + 1);
                    next.SimAtkSinceImpale = 0;
                    totalDislodgedArrows++;
                }
            }

            if (foolTags.HasAnyNote)
            {
                // #5.196: SongPathPower / ViolentChordPower / LullabyPower triggers BEFORE note count increments
                int melBlk, melAoe;
                FoolSemantics5_196.EstimateMelodyPowerBonuses(actorC, foolTags.HasWah, foolTags.HasCho, foolTags.HasKi, next, out melBlk, out melAoe);
                if (melBlk > 0) next.SimActorBlock += melBlk;
                if (melAoe > 0 && cs != null && cs.Enemies != null)
                {
                    for (int ei = 0; ei < cs.Enemies.Count; ei++)
                    {
                        Creature en = cs.Enemies[ei];
                        if (en == null || !en.IsAlive || en.CurrentHp <= 0) continue;
                        int prev = next.SimExtraDamage.ContainsKey(en) ? next.SimExtraDamage[en] : 0;
                        next.SimExtraDamage[en] = prev + melAoe;
                    }
                }
                if (!next.SimMotifProccd)
                {
                    int effMotif = (actorC != null ? LearnedValueStore.GetPowerAmountExact(actorC, "MOTIF_POWER", "MotifPower") : 0) + next.SimMotifDelta;
                    if (effMotif > 0)
                    {
                        next.SimMotifProccd = true;
                        next.SimCardDrawValue += effMotif * 3;
                    }
                }
                if (!next.SimLostLuteProccd)
                {
                    int effLute = (actorC != null ? LearnedValueStore.GetPowerAmountExact(actorC, "LOST_LUTE_POWER", "LostLutePower") : 0) + next.SimLostLuteDelta;
                    if (effLute > 0)
                    {
                        next.SimLostLuteProccd = true;
                        next.SimCardDrawValue += effLute * 5;
                    }
                }
                next.SimMelodiesThisTurn += foolTags.NoteTagCount;
                if (foolTags.HasWah) next.SimPlayedWahThisTurn++;
                if (foolTags.HasCho) next.SimPlayedChoThisTurn++;
                if (foolTags.HasKi) next.SimPlayedKiThisTurn++;
                if (next.SimPlayedWahThisTurn > 0 && next.SimPlayedChoThisTurn > 0 && next.SimPlayedKiThisTurn > 0)
                    next.SimLullabyProccd = true;
            }

            // Impale-dependent cards consume the arrow and can bank energy / Vulnerable for the
            // follow-up Shoot. Only legal when the target is already impaled in the real or sim board.
            if (foolTags.RequiresImpaled)
            {
                next.SimArrowsReady = Math.Min(next.SimArrowsMax, next.SimArrowsReady + 1);
                next.SimAtkSinceImpale = 0;
                if (!cardDislodgedByEffect) { totalDislodgedArrows++; cardDislodgedByEffect = true; }
                if (foolTags.GrantsEnergyOnImpaledDislodge) next.SimEnergy += 3;
                if (foolTags.AppliesVulnerableOnImpaled && chosen.TargetCreature != null)
                    next.SimAddedVulnerable.Add(chosen.TargetCreature);
            }
            if (totalDislodgedArrows > 0 && !noEnergyGainActor)
            {
                int effYah = (actorC != null ? LearnedValueStore.GetPowerAmountExact(actorC, "YAH_POWER", "YahPower") : 0) + next.SimYahDelta;
                if (effYah > 0) next.SimEnergy += totalDislodgedArrows * effYah;
            }

            // #5.199: KiHop draws DynamicVars["Cards"] (2 / 3 upgraded) ONLY if target is Impaled.
            if (FoolSemantics5_196.NormalizeCardToken(u) == "KI_HOP" && tgtImpaledPre)
            {
                int khDraw = 2;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("Cards") && c.DynamicVars["Cards"].BaseValue > 0) khDraw = (int)c.DynamicVars["Cards"].BaseValue; } catch { }
                next.SimCardDrawValue += khDraw * 3;
            }

            string foolTok = FoolSemantics5_196.NormalizeCardToken(u);
            if (foolTok == "TRICK_SHOT")
            {
                int tsDraw = 2;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("Cards") && c.DynamicVars["Cards"].BaseValue > 0) tsDraw = (int)c.DynamicVars["Cards"].BaseValue; } catch { }
                next.SimCardDrawValue += tsDraw * 3;
            }
            else if (foolTok == "LOCKED_IN")
            {
                next.SimCardDrawValue += (next.SimArrowsReady > 0 ? 5 : 4);
            }
            else if (foolTok == "BLOT_OUT_THE_SKY")
            {
                next.SimCardDrawValue += 6;
            }
            else if (foolTok == "WHISTLING_ARROWS")
            {
                double waBlk = LearnedValueStore.EstimateCardEffectiveBlock(c, actor, curSim);
                if (waBlk <= 0.0) next.SimActorBlock += (c.IsUpgraded ? 4 : 3);
            }
            else if (foolTok == "FLORESCENCE")
            {
                next.SimCardDrawValue += 4;
            }
            if (foolTok == "HARMONIC_SHIELD")
            {
                int fullHs = FoolSemantics5_196.EstimateHarmonicShieldBlock(c, next.SimPlayedWahThisTurn, next.SimPlayedChoThisTurn, next.SimPlayedKiThisTurn);
                int printedHs = 4;
                try
                {
                    if (c.DynamicVars != null && c.DynamicVars.ContainsKey("CalculatedBlock") && c.DynamicVars["CalculatedBlock"].BaseValue > 0)
                        printedHs = (int)c.DynamicVars["CalculatedBlock"].BaseValue;
                }
                catch { }
                if (fullHs > printedHs) next.SimActorBlock += (fullHs - printedHs);
            }
            int generatedHandCards = 0;
            if (foolTags.CreatesSorrow || FoolDraftPolicy5_199.IsSadnessGenerator(foolTok) || FoolDraftPolicy5_199.IsDualSadnessJoyGenerator(foolTok))
            {
                int addedSad = (foolTok == "BRIGHTEN_UP") ? 2 : 1;
                next.SimSorrowInHand += addedSad;
                next.SimSadnessAddedThisTurn += addedSad;
                generatedHandCards += addedSad;
                if (foolTok == "BRIGHTEN_UP")
                {
                    next.SimJoyInHand += 2;
                    generatedHandCards += 2;
                }
            }
            if (generatedHandCards > 0)
            {
                int effAiw = (actorC != null ? LearnedValueStore.GetPowerAmountExact(actorC, "ALL_IS_WELL_POWER", "AllIsWellPower") : 0) + next.SimAllIsWellDelta;
                if (effAiw > 0) next.SimActorBlock += generatedHandCards * effAiw;
            }
            if (foolTok == "OPTIMISM")
            {
                int clearedSad = Math.Max(0, next.SimSorrowInHand);
                next.SimSorrowInHand = 0;
                next.SimCardDrawValue += clearedSad * 3;
                next.SimExhaustedCount += clearedSad;
            }
            else if (foolTok == "GROWTH")
            {
                // v0.113.2: turns 1 random Sadness in hand into a copy of Growth
                if (next.SimSorrowInHand > 0) next.SimSorrowInHand = Math.Max(0, next.SimSorrowInHand - 1);
            }
            if (foolTags.ConvertsSorrowToJoy)
            {
                int converted = Math.Max(0, next.SimSorrowInHand);
                next.SimSorrowInHand = 0;
                next.SimJoyInHand += converted;
            }
            if (foolTags.IsSorrow) next.SimSorrowInHand = Math.Max(0, next.SimSorrowInHand - 1);
            if (foolTags.IsJoy) next.SimJoyInHand = Math.Max(0, next.SimJoyInHand - 1);

            // #5.139: account for the card in the simulated turn.
            //   SimCardsPlayedThisTurn feeds SLOW_POWER (every card played adds +1 stack => +10% damage
            //   for the following attacks, verified in sts2.dll SlowPower.AfterCardPlayed).
            //   Next-turn payoffs are banked so the beam's terminal score can value them.
            next.SimCardsPlayedThisTurn++;
            // #5.179 Task 2.2(10): WitheringPresencePower (Aeonglass) injects one `Wither` into the
            // hand every 6th card played this turn. Track the boundary in the search tree so the
            // terminal can charge the status pollution the sequence is about to eat.
            var rcWither = LearnedValueStore.GetActiveBeamRootCache(cs);
            if ((rcWither == null || rcWither.HasWitheringPresenceEnemy)
                && next.SimCardsPlayedThisTurn % 6 == 0
                && LearnedValueStore.GetWitheringPresenceAmount(cs) > 0)
            {
                next.SimGeneratedStatuses += 1;
                next.SimAddedWitherCount += 1;
            }
            // Directive #5.172 Task 3: bank the calibrated multi-turn value of a Power the sequence
            // commits to. EvaluateTerminalBeamScore discounts it by the REAL remaining fight length
            // (horizonFactor) and by how survivable the HP trade is (hpTradeSafetyFactor).
            if (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Power)
            {
                try
                {
                    double pv = PowerImpactRegistry.EvaluatePowerInvestment(cs, actor, c, next);
                    if (pv > 0.0)
                    {
                        next.SimPowerInvestmentValue += pv;
                        PowerImpactEntry pie = PowerImpactRegistry.Get(c);
                        if (pie != null && pie.DefensiveSurvival) next.SimDefensivePowerInstalled = true;
                    }
                }
                catch { }
            }
            // Directive #5.171 Task 2: remember EXACTLY which cards the sequence consumed so the
            // terminal can price what is still in hand (BECKON / BURN / TOXIC / ...).
            try { next.SimPlayedCards.Add(c); } catch { }
            // A played card is no longer in hand, so it can never be a collateral discard/exhaust.
            try { next.SimDiscardedCards.Remove(c); } catch { }
            try
            {
                var nextTurn = LearnedValueStore.GetNextTurnPayoff(c);
                if (nextTurn != null && nextTurn.Any)
                {
                    next.SimNextTurnEnergy += nextTurn.Energy;
                    next.SimNextTurnDraw += nextTurn.Draw;
                    next.SimNextTurnBlock += nextTurn.Block;
                }
            }
            catch { }

            // #5.140: STRANGLE_POWER on the acting player bleeds Amount HP for EVERY card played
            // (sts2.dll StranglePower.AfterCardPlayed, ValueProp 6 = Unblockable|Unpowered, so block
            // never absorbs it). Accumulate it here so the beam terminal can charge the sequence for
            // spamming low-value cards instead of just the cards that happen to deal damage.
            try
            {
                if (actor != null && actor.Creature != null)
                {
                    int selfStrangle = LearnedValueStore.GetStrangleAmount(actor.Creature);
                    if (selfStrangle > 0) next.SimSelfHpLossFromCards += selfStrangle;
                }
            }
            catch { }

            // ============================================================================
            // #5.147 Silent state carried through the simulated sequence
            // ============================================================================
            ApplySilentSimDelta(next, cs, actor, c, chosen, hitsCount, curSim, u, usedCards);

            return next;
        }

        /// <summary>
        /// #5.147: advances the Silent-specific simulation state. Kept separate from the Ironclad /
        /// Fool bookkeeping so the ordering rules stay readable. All semantics below are verified in
        /// sts2.dll (see docs\REPORT-5.147.md for the IL references).
        /// </summary>
        private static int GetSimDiscardCount(CardModel c, string id, int remainingHandCount)
        {
            if (remainingHandCount <= 0) return 0;
            if (id == "CALCULATED_GAMBLE" || id == "SHADOW_STEP" || id == "STORM_OF_STEEL")
            {
                return remainingHandCount;
            }
            if (id == "PREPARED" || id == "HIDDEN_DAGGERS" || id == "HIDDEN_DAGGER" || id == "CONCENTRATE")
            {
                int cnt = 1;
                try
                {
                    if (c != null && c.DynamicVars != null && c.DynamicVars.ContainsKey("Cards"))
                        cnt = Math.Max(1, (int)c.DynamicVars["Cards"].BaseValue);
                    else if (id == "HIDDEN_DAGGERS" || id == "HIDDEN_DAGGER") cnt = 2;
                    else if (id == "CONCENTRATE") cnt = 3;
                }
                catch { }
                return Math.Min(remainingHandCount, cnt);
            }
            if (id == "SURVIVOR" || id == "ACROBATICS" || id == "DAGGER_THROW" || id == "TOOLS_OF_THE_TRADE")
            {
                return 1;
            }
            return 0;
        }

        /// <summary>
        /// #5.162 Task3: pick the living enemy that best justifies a single-target Sly attack.
        /// Skip enemies already dead before they can act (Poison/Doom lethal by next turn) so we
        /// never dump RICOCHET/MEMENTO_MORI damage into a corpse while a real threat is alive.
        /// Falls back to any living enemy if every target is DoT-doomed.
        /// </summary>
        private static Creature PickBestSlyAttackTarget(CombatState cs, LearnedValueStore.SimCombatOverlay sim)
        {
            if (cs == null || cs.Enemies == null) return null;
            int aliveReattach = 0;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                Creature e = cs.Enemies[i];
                if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                if (LearnedValueStore.HasPowerExact(e, "REATTACH_POWER", "ReattachPower")) aliveReattach++;
            }
            if (aliveReattach >= 2)
            {
                Creature highestReattach = null;
                int highestEffHp = -1;
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    Creature e = cs.Enemies[i];
                    if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                    if (!LearnedValueStore.HasPowerExact(e, "REATTACH_POWER", "ReattachPower")) continue;
                    int ex = (sim != null && sim.SimExtraDamage.ContainsKey(e)) ? sim.SimExtraDamage[e] : 0;
                    int effHp = e.CurrentHp + (e.Block > 0 ? e.Block : 0) - ex;
                    if (effHp > highestEffHp)
                    {
                        highestEffHp = effHp;
                        highestReattach = e;
                    }
                }
                if (highestReattach != null) return highestReattach;
            }
            Creature doomedFallback = null;
            Creature best = null;
            int bestEffectiveHp = int.MaxValue;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                Creature e = cs.Enemies[i];
                if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                if (doomedFallback == null) doomedFallback = e;
                bool dotDoomed = LearnedValueStore.IsEnemyLethalByDotNextTurn(e, sim);
                if (dotDoomed) continue;
                int effHp = e.CurrentHp + (e.Block > 0 ? e.Block : 0);
                if (effHp < bestEffectiveHp)
                {
                    bestEffectiveHp = effHp;
                    best = e;
                }
            }
            return best != null ? best : doomedFallback;
        }

        /// <summary>
        /// Directive #5.171 Task 2: single "throw this away first" ladder for BOTH simulated discard
        /// and simulated collateral Exhaust. Higher = better to remove.
        ///
        ///   300+  harmful turn-end statuses (BECKON 6 HP, TOXIC/BURN/INFECTION/WITHER damage)
        ///   240   non-Ethereal Unplayable clog (WOUND / SOOT / SADNESS)
        ///   200   Ethereal junk (DAZED / VOID) - auto-exhausts for free anyway
        ///   100..70  Sly cards for DISCARD only (discarding PLAYS them for free)
        ///   60..70   basic STRIKE / DEFEND and harmless junk
        ///   -xval    genuinely useful playable cards (last resort, charged as collateral loss)
        /// </summary>
        private static double GetSimSacrificePriority(CardModel hc, Player actor, LearnedValueStore.SimCombatOverlay sim, bool forExhaust)
        {
            if (hc == null) return -1.0;
            string hu = SilentCardClassifier.NormalizeCardIdToken(hc.Id != null ? hc.Id.Entry : "");

            StatusCardProfile sp = StatusCardSemanticRegistry.Get(hc);
            if (sp != null)
            {
                if (sp.TurnEndHpLoss > 0) return 320.0;          // BECKON
                if (sp.TurnEndDamage > 0) return 300.0 + sp.TurnEndDamage;  // TOXIC 305 / INFECTION 303 / BURN 302
                if (sp.Ethereal) return 200.0;
                if (sp.Unplayable) return 240.0;
                return 150.0;                                    // playable status: cleanse by playing
            }
            bool isStatusCurseType = false;
            try
            {
                isStatusCurseType = hc.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Curse
                    || hc.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Status;
            }
            catch { }
            if (isStatusCurseType)
            {
                bool eth = false;
                try { eth = LearnedValueStore.CardHasEthereal(hc); } catch { }
                return eth ? 200.0 : 240.0;
            }

            bool isSly = SilentCardClassifier.IsSlyCard(hc)
                || (sim != null && sim.SimHandTrickActive && hc.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Skill);
            if (isSly && !forExhaust)
            {
                if (hu == "TACTICIAN") return 100.0;
                if (hu == "FLICK_FLACK") return 95.0;
                if (hu == "RICOCHET") return 92.0;
                if (hu == "MEMENTO_MORI") return 91.0;
                if (hu == "UNTOUCHABLE") return 90.0;
                if (hu == "HAZE") return 88.0;
                if (hu == "REFLEX") return 85.0;
                if (hu == "ABRASIVE") return 82.0;
                if (hu == "SNEAKY") return 80.0;
                return 70.0;
            }

            if (LearnedValueStore.IsNonEtherealJunkCard(hc) || LearnedValueStore.IsEtherealJunkCard(hc)) return 65.0;
            if (hu.StartsWith("STRIKE", StringComparison.Ordinal) || hu.StartsWith("DEFEND", StringComparison.Ordinal)) return 60.0;

            double val = GetSimCardSacrificeValue(hc, actor, sim);
            return -val;
        }

        /// <summary>
        /// Play-value of a card that a discard/exhaust effect would destroy. 0 for anything we are
        /// happy to lose (junk, Sly, harmful status), otherwise its best single-card output.
        /// </summary>
        private static double GetSimCardSacrificeValue(CardModel hc, Player actor, LearnedValueStore.SimCombatOverlay sim)
        {
            if (hc == null) return 0.0;
            try
            {
                if (StatusCardSemanticRegistry.Get(hc) != null) return 0.0;
                if (LearnedValueStore.IsNonEtherealJunkCard(hc) || LearnedValueStore.IsEtherealJunkCard(hc)) return 0.0;
                if (SilentCardClassifier.IsSlyCard(hc)) return 0.0;
                string hu = SilentCardClassifier.NormalizeCardIdToken(hc.Id != null ? hc.Id.Entry : "");
                if (hu.StartsWith("STRIKE", StringComparison.Ordinal) || hu.StartsWith("DEFEND", StringComparison.Ordinal)) return 0.0;
                double dmg = LearnedValueStore.EstimateCardEffectiveDamage(hc, actor, null, 1, sim,
                    sim != null ? sim.SimEnergy : 0);
                double blk = LearnedValueStore.EstimateCardEffectiveBlock(hc, actor, sim);
                double v = Math.Max(dmg, blk);
                return Math.Max(0.0, Math.Min(45.0, v));
            }
            catch { return 0.0; }
        }

        /// <summary>
        /// Directive #5.171 Task 2: exhausts up to `count` cards out of the SIMULATED hand and returns
        /// how many were ACTUALLY removed (0 on an empty hand). This is what stops TRUE_GRIT /
        /// BURNING_PACT / SECOND_WIND / BRAND / FIEND_FIRE from claiming a FeelNoPain proc off a card
        /// that does not exist, while still paying 100% of their fixed payoff.
        /// </summary>
        private static int ConsumeSimCollateralExhaust(Player actor, CardModel played,
            LearnedValueStore.SimCombatOverlay next, HashSet<CardModel> usedCards, int count)
        {
            if (next == null || count <= 0) return 0;
            var rem = new List<CardModel>();
            try
            {
                if (actor != null && actor.PlayerCombatState != null && actor.PlayerCombatState.Hand != null
                    && actor.PlayerCombatState.Hand.Cards != null)
                {
                    var hand = actor.PlayerCombatState.Hand.Cards;
                    for (int i = 0; i < hand.Count; i++)
                    {
                        CardModel hc = hand[i];
                        if (hc == null || hc == played) continue;
                        if (usedCards != null && usedCards.Contains(hc)) continue;
                        if (next.SimDiscardedCards.Contains(hc)) continue;
                        if (next.SimExhaustedCards.Contains(hc)) continue;
                        if (next.SimPlayedCards.Contains(hc)) continue;
                        rem.Add(hc);
                    }
                }
            }
            catch { return 0; }
            if (rem.Count == 0) return 0;
            rem.Sort(delegate(CardModel a, CardModel b)
            {
                return GetSimSacrificePriority(b, actor, next, true).CompareTo(GetSimSacrificePriority(a, actor, next, true));
            });
            int taken = 0;
            for (int i = 0; i < rem.Count && taken < count; i++)
            {
                CardModel hc = rem[i];
                next.SimExhaustedCards.Add(hc);
                next.SimCollateralExhaustCount++;
                next.SimCollateralLossValue += GetSimCardSacrificeValue(hc, actor, next);
                taken++;
            }
            return taken;
        }

        private static double GetSlyDiscardPriority(CardModel hc, LearnedValueStore.SimCombatOverlay sim)
        {
            return GetSimSacrificePriority(hc, null, sim, false);
        }

        private static void ApplySilentSimDelta(
            LearnedValueStore.SimCombatOverlay next,
            CombatState cs,
            Player actor,
            CardModel c,
            NativePlannedAction chosen,
            int hitsCount,
            LearnedValueStore.SimCombatOverlay curSim,
            string u,
            HashSet<CardModel> usedCards)
        {
            if (next == null || c == null) return;
            string id = SilentCardClassifier.NormalizeCardIdToken(u);
            bool isSkill = c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Skill;
            bool isAttack = c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack;
            bool isShivCard = LearnedValueStore.IsShivCard(c);

            // ---- Attack bookkeeping (Finisher reads finished Attack plays) -------------------
            if (isAttack) next.SimAttacksPlayedThisTurn++;

            // ---- Shiv plays (PhantomBlades' "+Amount" only applies before the first Shiv) ----
            if (isShivCard)
            {
                next.SimShivsPlayedThisCombat++;
                next.SimShivsPlayedThisTurn++;
            }

            // ---- Shiv generators add cards to hand ------------------------------------------
            int produced = 0;
            try
            {
                if (c.DynamicVars != null)
                {
                    if (c.DynamicVars.ContainsKey("Shivs")) produced = Math.Max(produced, (int)c.DynamicVars["Shivs"].BaseValue);
                    if (c.DynamicVars.ContainsKey("Cards")
                        && (id == "BLADE_DANCE" || id == "CLOAK_AND_DAGGER" || id == "HIDDEN_DAGGERS"
                            || id == "BLADE_SYMPHONY" || id == "UP_MY_SLEEVE" || id == "BLADE_OF_INK"))
                    {
                        produced = Math.Max(produced, (int)c.DynamicVars["Cards"].BaseValue);
                    }
                }
            }
            catch { }
            if (id == "STORM_OF_STEEL")
            {
                // sts2 IL: handSize = hand.Count(); CardCmd.Discard(whole hand) — which is where the
                // Sly auto-plays fire, i.e. BEFORE the Shivs are created — then
                // Shiv.CreateInHand(owner, handSize) (upgraded: the Shivs come in upgraded).
                int handCnt = (actor != null && actor.PlayerCombatState != null && actor.PlayerCombatState.Hand != null
                    && actor.PlayerCombatState.Hand.Cards != null) ? actor.PlayerCombatState.Hand.Cards.Count : 0;
                produced = Math.Max(0, Math.Min(handCnt, 10));
            }
            if (produced > 0) next.SimShivsCreatedThisTurn += produced;

            if (id == "HAND_TRICK" || id == "MASTER_PLANNER")
            {
                next.SimHandTrickActive = true;
            }

            // ---- #5.151 Real Sly & Discard simulation: consume up to real discard count from
            //      remaining unplayed/undiscarded hand cards, trigger Sly free-play effects +
            //      MementoMori / ToughBandages / Tingsha. ----------------------------------------
            if (SilentCardClassifier.Classify(c).IsDiscardEngine)
            {
                next.SimDiscardEnginePlayedThisTurn++;
                var remHand = new List<CardModel>();
                try
                {
                    if (actor != null && actor.PlayerCombatState != null && actor.PlayerCombatState.Hand != null
                        && actor.PlayerCombatState.Hand.Cards != null)
                    {
                        var hand = actor.PlayerCombatState.Hand.Cards;
                        for (int i = 0; i < hand.Count; i++)
                        {
                            CardModel hc = hand[i];
                            if (hc == null || hc == c) continue;
                            if (usedCards != null && usedCards.Contains(hc)) continue;
                            if (next.SimDiscardedCards.Contains(hc)) continue;
                            remHand.Add(hc);
                        }
                    }
                }
                catch { }

                int discardCap = GetSimDiscardCount(c, id, remHand.Count);
                if (discardCap > 0 && remHand.Count > 0)
                {
                    remHand.Sort(delegate(CardModel a, CardModel b)
                    {
                        return GetSimSacrificePriority(b, actor, next, false).CompareTo(GetSimSacrificePriority(a, actor, next, false));
                    });
                    bool hasToughBandages = actor != null && LearnedValueStore.HasRelicExact(actor, "TOUGH_BANDAGES", "ToughBandages");
                    bool hasTingsha = actor != null && LearnedValueStore.HasRelicExact(actor, "TINGSHA", "Tingsha");
                    int taken = 0;
                    for (int di = 0; di < remHand.Count && taken < discardCap; di++)
                    {
                        CardModel hc = remHand[di];
                        string hu = SilentCardClassifier.NormalizeCardIdToken(hc.Id != null ? hc.Id.Entry : "");
                        bool isSlyCard = SilentCardClassifier.IsSlyCard(hc) || (next.SimHandTrickActive && hc.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Skill);
                        bool isAllDiscard = (id == "CALCULATED_GAMBLE" || id == "SHADOW_STEP" || id == "STORM_OF_STEEL");
                        if (!isSlyCard && !isAllDiscard)
                        {
                            // For targeted discard (Survivor/Prepared/etc.), discard dead/curse/lowest-value cards if no Sly remains
                            if (hc.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack || hc.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Power)
                            {
                                // still discard 1 if forced by Survivor/Acrobatics/DaggerThrow/Prepared
                            }
                        }
                        next.SimDiscardedCards.Add(hc);
                        next.SimDiscardsThisTurn++;
                        next.SimCollateralDiscardCount++;
                        // Directive #5.171 Task 2: if the sequence had to throw away a card that was
                        // still worth playing, charge it - that is what makes "play the good cards
                        // FIRST, then dump the hand-op card" win the beam instead of the reverse.
                        next.SimCollateralLossValue += GetSimCardSacrificeValue(hc, actor, next);
                        taken++;

                        if (hasToughBandages) next.SimActorBlock += 3;
                        if (hasTingsha && cs != null && cs.Enemies != null)
                        {
                            for (int ei = 0; ei < cs.Enemies.Count; ei++)
                            {
                                Creature en = cs.Enemies[ei];
                                if (en == null || !en.IsAlive || en.CurrentHp <= 0) continue;
                                int prevT = next.SimExtraDamage.ContainsKey(en) ? next.SimExtraDamage[en] : 0;
                                next.SimExtraDamage[en] = prevT + 3;
                                break;
                            }
                        }

                        if (!isSlyCard) continue;
                        next.SimSlyFreeCardsThisTurn++;

                        if (hu == "UNTOUCHABLE")
                        {
                            int blkVal = hc.IsUpgraded ? 9 : 6;
                            try { if (hc.DynamicVars != null && hc.DynamicVars.ContainsKey("Block")) blkVal = Math.Max(1, (int)hc.DynamicVars["Block"].BaseValue); } catch { }
                            next.SimActorBlock += blkVal;
                        }
                        else if (hu == "TACTICIAN")
                        {
                            int enVal = hc.IsUpgraded ? 2 : 1;
                            try { if (hc.DynamicVars != null && hc.DynamicVars.ContainsKey("Energy")) enVal = Math.Max(1, (int)hc.DynamicVars["Energy"].BaseValue); } catch { }
                            next.SimEnergy += enVal;
                        }
                        else if (hu == "REFLEX")
                        {
                            int drawVal = hc.IsUpgraded ? 3 : 2;
                            try { if (hc.DynamicVars != null && hc.DynamicVars.ContainsKey("Cards")) drawVal = Math.Max(1, (int)hc.DynamicVars["Cards"].BaseValue); } catch { }
                            next.SimNextTurnDraw += drawVal;
                            next.SimSlyDrawValue += drawVal * 7.5;
                        }
                        else if (hu == "FLICK_FLACK")
                        {
                            // #5.162 Task3: real effective damage (Strength/Weak/Vulnerable/Enchant).
                            // FLICK_FLACK hits ALL enemies, but skip those already dead to DoT next turn.
                            int effDmg = (int)Math.Round(LearnedValueStore.EstimateCardEffectiveDamage(
                                hc, actor, null, 1, next, next.SimEnergy));
                            if (effDmg <= 0) effDmg = hc.IsUpgraded ? 9 : 7;
                            if (cs != null && cs.Enemies != null)
                            {
                                for (int ei = 0; ei < cs.Enemies.Count; ei++)
                                {
                                    Creature en = cs.Enemies[ei];
                                    if (en == null || !en.IsAlive || en.CurrentHp <= 0) continue;
                                    if (LearnedValueStore.IsEnemyLethalByDotNextTurn(en, next)) continue;
                                    int prevD = next.SimExtraDamage.ContainsKey(en) ? next.SimExtraDamage[en] : 0;
                                    next.SimExtraDamage[en] = prevD + effDmg;
                                }
                            }
                        }
                        else if (hu == "RICOCHET")
                        {
                            // #5.162 Task3: total Ricochet damage from the real per-hit estimate
                            // (Strength/Weak/Vulnerable/Enchant), aimed at the best living non-
                            // DoT-doomed enemy. Thorns self-damage scales with the real hit count.
                            int hitCnt = hc.IsUpgraded ? 5 : 4;
                            try { if (hc.DynamicVars != null && hc.DynamicVars.ContainsKey("HitCount")) hitCnt = Math.Max(1, (int)hc.DynamicVars["HitCount"].BaseValue); } catch { }
                            // EstimateCardEffectiveDamage already multiplies by HitCount when the
                            // card exposes it; only multiply manually in the no-dynamicvar fallback.
                            int totalR = (int)Math.Round(LearnedValueStore.EstimateCardEffectiveDamage(
                                hc, actor, null, 1, next, next.SimEnergy));
                            if (totalR <= 0)
                            {
                                double perHit = 3.0;
                                try { if (hc.DynamicVars != null && hc.DynamicVars.ContainsKey("Damage")) perHit = Math.Max(1.0, (double)hc.DynamicVars["Damage"].BaseValue); } catch { }
                                totalR = (int)Math.Round(perHit * hitCnt);
                            }
                            if (totalR <= 0) totalR = 12;
                            Creature primaryEn = PickBestSlyAttackTarget(cs, next);
                            if (primaryEn != null)
                            {
                                int prevD = next.SimExtraDamage.ContainsKey(primaryEn) ? next.SimExtraDamage[primaryEn] : 0;
                                next.SimExtraDamage[primaryEn] = prevD + totalR;
                                int reflectC = 0;
                                next.SimThornsSelfDamage += LearnedValueStore.EstimateTotalAttackReflectHp(
                                    hc, cs, primaryEn, hitCnt, hitCnt > 0 ? totalR / (double)hitCnt : totalR, next, out reflectC);
                            }
                        }
                        else if (hu == "HAZE")
                        {
                            int pois = hc.IsUpgraded ? 6 : 4;
                            try { if (hc.DynamicVars != null && hc.DynamicVars.ContainsKey("PoisonPower")) pois = Math.Max(1, (int)hc.DynamicVars["PoisonPower"].BaseValue); } catch { }
                            if (cs != null && cs.Enemies != null)
                            {
                                for (int ei = 0; ei < cs.Enemies.Count; ei++)
                                {
                                    Creature en = cs.Enemies[ei];
                                    if (en == null || !en.IsAlive || en.CurrentHp <= 0) continue;
                                    int prevP = next.SimPoisonAdded.ContainsKey(en) ? next.SimPoisonAdded[en] : 0;
                                    next.SimPoisonAdded[en] = prevP + pois;
                                }
                            }
                        }
                        else if (hu == "ABRASIVE")
                        {
                            next.SimSlyThornsGain += hc.IsUpgraded ? 6 : 4;
                            next.SimSlyDexGain += hc.IsUpgraded ? 2 : 1;
                        }
                        else if (hu == "SNEAKY")
                        {
                            next.SimSlySneakyGain += hc.IsUpgraded ? 2 : 1;
                        }
                        else if (hu == "MEMENTO_MORI")
                        {
                            // #5.162 Task3: EstimateCardEffectiveDamage already adds the
                            // discards-scaling bonus for MEMENTO_MORI; target the best living
                            // non-DoT-doomed enemy (single target).
                            int totalM = (int)Math.Round(LearnedValueStore.EstimateCardEffectiveDamage(
                                hc, actor, null, 1, next, next.SimEnergy));
                            if (totalM <= 0) totalM = 19 + next.SimDiscardsThisTurn * (hc.IsUpgraded ? 5 : 4);
                            Creature tgtM = PickBestSlyAttackTarget(cs, next);
                            if (tgtM != null)
                            {
                                int prevD = next.SimExtraDamage.ContainsKey(tgtM) ? next.SimExtraDamage[tgtM] : 0;
                                next.SimExtraDamage[tgtM] = prevD + totalM;
                            }
                        }
                        else if (hc.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack
                                 || SilentCardClassifier.IsSlyCard(hc))
                        {
                            // #5.162 Task3: any Sly Attack (incl. cards with dynamic CardKeyword.Sly)
                            // now contributes REAL effective damage to the best non-doomed target,
                            // instead of the old fallback which gave 0 damage for Sly attacks.
                            int totalG = (int)Math.Round(LearnedValueStore.EstimateCardEffectiveDamage(
                                hc, actor, null, 1, next, next.SimEnergy));
                            if (totalG <= 0)
                            {
                                try { if (hc.DynamicVars != null && hc.DynamicVars.ContainsKey("Damage")) totalG = Math.Max(1, (int)hc.DynamicVars["Damage"].BaseValue); } catch { }
                            }
                            if (totalG > 0)
                            {
                                Creature tgtG = PickBestSlyAttackTarget(cs, next);
                                if (tgtG != null)
                                {
                                    int prevD = next.SimExtraDamage.ContainsKey(tgtG) ? next.SimExtraDamage[tgtG] : 0;
                                    next.SimExtraDamage[tgtG] = prevD + totalG;
                                    int hitsG = Math.Max(1, LearnedValueStore.GetCardHitCount(hc, actor, next, next.SimEnergy));
                                    int reflectC = 0;
                                    next.SimThornsSelfDamage += LearnedValueStore.EstimateTotalAttackReflectHp(
                                        hc, cs, tgtG, hitsG, totalG / (double)hitsG, next, out reflectC);
                                }
                            }
                            double blkG = LearnedValueStore.EstimateCardEffectiveBlock(hc, actor, next);
                            if (blkG > 0.0) next.SimActorBlock += (int)Math.Round(blkG);
                        }
                        else
                        {
                            // Generic Skill granted Sly by HandTrick/MasterPlanner
                            double blkG = LearnedValueStore.EstimateCardEffectiveBlock(hc, actor, next);
                            if (blkG > 0.0) next.SimActorBlock += (int)Math.Round(blkG);
                        }
                    }
                }
            }

            // ---- Burst: the next Skills are played twice ------------------------------------
            if (id == "BURST")
            {
                int add = 1;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("Skills")) add = Math.Max(1, (int)c.DynamicVars["Skills"].BaseValue); } catch { }
                next.SimBurstRemaining += add;
                next.SimBurstActive = true;
            }
            else if (isSkill && next.SimBurstRemaining > 0)
            {
                next.SimBurstRemaining = Math.Max(0, next.SimBurstRemaining - 1);
                if (chosen != null && chosen.TargetCreature != null)
                {
                    double dmg = LearnedValueStore.EstimateCardEffectiveDamage(c, actor, chosen.TargetCreature, 1, curSim,
                        curSim != null ? curSim.SimEnergy : 0);
                    if (dmg > 0.0)
                    {
                        int prev = next.SimExtraDamage.ContainsKey(chosen.TargetCreature) ? next.SimExtraDamage[chosen.TargetCreature] : 0;
                        next.SimExtraDamage[chosen.TargetCreature] = prev + (int)Math.Round(dmg);
                    }
                }
                double blk = LearnedValueStore.EstimateCardEffectiveBlock(c, actor, curSim);
                if (blk > 0.0) next.SimActorBlock += (int)Math.Round(blk);
            }
            if (next.SimBurstRemaining <= 0 && id != "BURST") next.SimBurstActive = false;

            // ---- Poison: track what this sequence has added ---------------------------------
            if (SilentCardClassifier.Classify(c).IsPoisonApply)
            {
                int poisonAmount = 0;
                try
                {
                    if (c.DynamicVars != null && c.DynamicVars.ContainsKey("PoisonPower"))
                        poisonAmount = Math.Max(0, (int)c.DynamicVars["PoisonPower"].BaseValue);
                }
                catch { }
                int repeats = 1;
                try
                {
                    if (c.DynamicVars != null && c.DynamicVars.ContainsKey("Repeat"))
                        repeats = Math.Max(1, (int)c.DynamicVars["Repeat"].BaseValue);
                    else if (c.DynamicVars != null && c.DynamicVars.ContainsKey("Hits"))
                        repeats = Math.Max(1, (int)c.DynamicVars["Hits"].BaseValue);
                }
                catch { }
                if (poisonAmount <= 0)
                {
                    // Offline/test cards have no DynamicVars; keep the verified vanilla amounts.
                    if (id == "BUBBLE_BUBBLE") poisonAmount = 9;
                    else if (id == "DEADLY_POISON") poisonAmount = c.IsUpgraded ? 7 : 5;
                    else if (id == "POISONED_STAB") poisonAmount = c.IsUpgraded ? 4 : 3;
                    else if (id == "OUTBREAK") poisonAmount = 9;
                    else if (id == "SNAKEBITE") poisonAmount = c.IsUpgraded ? 10 : 7;
                    else if (id == "BOUNCING_FLASK") poisonAmount = c.IsUpgraded ? 6 : 5;
                }
                // #5.164: real sts2.dll BubbleBubble checks HasPower<PoisonPower>() before applying
                // its 9 Poison. On a 0-Poison target it does NOTHING — another Poison source must go
                // first in the simulated sequence.
                if (id == "BUBBLE_BUBBLE" && chosen.TargetCreature != null)
                {
                    int tgtPoison = LearnedValueStore.GetPoisonStacksWithSim(chosen.TargetCreature, curSim);
                    if (tgtPoison <= 0) poisonAmount = 0;
                }
                int total = poisonAmount * repeats;
                if (total > 0)
                {
                    bool allEnemies = c.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AllEnemies
                        || id == "OUTBREAK";
                    if (allEnemies && cs != null && cs.Enemies != null)
                    {
                        for (int i = 0; i < cs.Enemies.Count; i++)
                        {
                            Creature en = cs.Enemies[i];
                            if (en == null || !en.IsAlive || en.CurrentHp <= 0) continue;
                            int prev = next.SimPoisonAdded.ContainsKey(en) ? next.SimPoisonAdded[en] : 0;
                            next.SimPoisonAdded[en] = prev + total;
                        }
                    }
                    else if (chosen != null && chosen.TargetCreature != null)
                    {
                        Creature tg = chosen.TargetCreature;
                        int prev = next.SimPoisonAdded.ContainsKey(tg) ? next.SimPoisonAdded[tg] : 0;
                        next.SimPoisonAdded[tg] = prev + total;
                    }
                    // #5.164 Outbreak also calls PoisonPower.Trigger() immediately: every living
                    // enemy takes its CURRENT total Poison as unblockable damage right now.
                    if (id == "OUTBREAK" && cs != null && cs.Enemies != null)
                    {
                        for (int oi = 0; oi < cs.Enemies.Count; oi++)
                        {
                            Creature oe = cs.Enemies[oi];
                            if (oe == null || !oe.IsAlive || oe.CurrentHp <= 0) continue;
                            int triggerDmg = LearnedValueStore.GetPoisonStacksWithSim(oe, next);
                            if (triggerDmg <= 0) continue;
                            int prevO = next.SimExtraDamage.ContainsKey(oe) ? next.SimExtraDamage[oe] : 0;
                            next.SimExtraDamage[oe] = prevO + triggerDmg;
                        }
                    }
                }
            }
            // NoxiousFumes is a recurring Power: bank its per-turn poison into the same accumulator.
            if (id == "NOXIOUS_FUMES" && cs != null && cs.Enemies != null)
            {
                int perTurn = 2;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("PoisonPerTurn")) perTurn = Math.Max(1, (int)c.DynamicVars["PoisonPerTurn"].BaseValue); } catch { }
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    Creature en = cs.Enemies[i];
                    if (en == null || !en.IsAlive || en.CurrentHp <= 0) continue;
                    int prev = next.SimPoisonAdded.ContainsKey(en) ? next.SimPoisonAdded[en] : 0;
                    next.SimPoisonAdded[en] = prev + perTurn;
                }
            }
            // Envenom amount (poison per unblocked hit) and Accelerant (extra poison resolutions).
            if (id == "ENVENOM")
            {
                int amt = 1;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("EnvenomPower")) amt = Math.Max(1, (int)c.DynamicVars["EnvenomPower"].BaseValue); } catch { }
                next.SimEnvenomAmount += amt;
            }
            if (id == "ACCELERANT")
            {
                int amt = 1;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("Accelerant")) amt = Math.Max(1, (int)c.DynamicVars["Accelerant"].BaseValue); } catch { }
                next.SimPoisonExtraTicks += amt;
            }
            // Shiv buff powers so later cards in the same sequence are scored with the buff applied.
            if (id == "ACCURACY")
            {
                int amt = 4;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("AccuracyPower")) amt = Math.Max(1, (int)c.DynamicVars["AccuracyPower"].BaseValue); } catch { }
                next.SimAccuracyAmount += amt;
            }
            if (id == "AFTERIMAGE")
            {
                int amt = 1;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("AfterimagePower")) amt = Math.Max(1, (int)c.DynamicVars["AfterimagePower"].BaseValue); } catch { }
                next.SimAfterimageAmount += amt;
                next.SimActorBlock += amt;
            }
            if (id == "PHANTOM_BLADES")
            {
                int amt = 8;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("PhantomBladesPower")) amt = Math.Max(1, (int)c.DynamicVars["PhantomBladesPower"].BaseValue); } catch { }
                next.SimPhantomBladesAmount += amt;
            }
            // HandTrick is the only source of single-turn Sly (`CardCmd.ApplySingleTurnSly`): it makes
            // one non-Sly Skill in hand discardable-for-free for the rest of the turn.
            if (id == "HAND_TRICK")
            {
                next.SimSlyFreeCardsThisTurn++;
            }

            // ---- #5.164 remaining verified Silent 90-card mechanics -----------------------
            if (id == "CORROSIVE_WAVE")
            {
                int amt = 2;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("CorrosiveWave")) amt = Math.Max(1, (int)c.DynamicVars["CorrosiveWave"].BaseValue); } catch { }
                next.SimCorrosiveWaveStacks += amt;
            }
            // Every draw after CorrosiveWave (Acrobatics / Prepared / Expertise / Backflip /
            // Reflex / ShadowStep) applies the stored Poison to ALL living enemies.
            if (SilentCardClassifier.Classify(c).IsDiscardDraw && next.SimCorrosiveWaveStacks > 0
                && cs != null && cs.Enemies != null)
            {
                for (int ci2 = 0; ci2 < cs.Enemies.Count; ci2++)
                {
                    Creature ce = cs.Enemies[ci2];
                    if (ce == null || !ce.IsAlive || ce.CurrentHp <= 0) continue;
                    int prevP = next.SimPoisonAdded.ContainsKey(ce) ? next.SimPoisonAdded[ce] : 0;
                    next.SimPoisonAdded[ce] = prevP + next.SimCorrosiveWaveStacks;
                }
            }
            if (id == "CONCOCT")
            {
                int amt = 3;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("ConcoctPower")) amt = Math.Max(1, (int)c.DynamicVars["ConcoctPower"].BaseValue); } catch { }
                next.SimConcoctPower += amt;
            }
            if (id == "EXPOSE")
            {
                Creature exTgt = chosen != null ? chosen.TargetCreature : null;
                if (exTgt != null)
                {
                    // sts2 IL: LoseBlock(all) -> remove Artifact -> Apply Power(Power, 2). The sim
                    // tracks the first two as consumed resources and the last as a Vulnerability.
                    if (next.SimEnemyAddedBlock.ContainsKey(exTgt)) next.SimEnemyAddedBlock[exTgt] = 0;
                    next.SimEnemyBlockBroken.Add(exTgt);
                    next.SpendSimArtifact(exTgt, Math.Max(1, LearnedValueStore.GetArtifactStacks(exTgt)));
                    next.SimAddedVulnerable.Add(exTgt);
                }
            }
            if (id == "FLANKING" && chosen != null && chosen.TargetCreature != null)
            {
                int amt = 1;
                try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("Flanking")) amt = Math.Max(1, (int)c.DynamicVars["Flanking"].BaseValue); } catch { }
                int prevF = next.SimAddedFlanking.ContainsKey(chosen.TargetCreature) ? next.SimAddedFlanking[chosen.TargetCreature] : 0;
                next.SimAddedFlanking[chosen.TargetCreature] = prevF + amt;
            }

            // #5.157 Full PowerModel reactive simulation
            Creature actorC = actor != null ? actor.Creature : null;
            if (actorC != null)
            {
                bool noEnergyGainActor = LearnedValueStore.HasNoEnergyGainRestriction(actorC);
                if (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack)
                {
                    if (LearnedValueStore.HasPowerExact(actorC, "GIGANTIFICATION_POWER", "GigantificationPower")) next.SimGigantificationUsed = true;
                    if (LearnedValueStore.HasPowerExact(actorC, "QUIETUS_POWER", "QuietusPower") || (curSim != null && curSim.SimQuietusAmount > 0))
                    {
                        if (LearnedValueStore.IsArrowAttackCard(c)) next.SimQuietusUsed = true;
                    }
                }
                if (LearnedValueStore.IsCardAfflictedWith(c, "Bound")) next.SimBoundCardPlayed = true;
                int extraPlay = LearnedValueStore.EvaluatePowerMultiPlayBonus(actorC, c, next);
                if (extraPlay > 0)
                {
                    if (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Power && next.SimSignalBoostLeft > 0) next.SimSignalBoostLeft--;
                    else if (next.SimKiVerseLeft > 0) next.SimKiVerseLeft--;
                    double extraBlk = LearnedValueStore.EstimateCardEffectiveBlock(c, actor, curSim);
                    if (extraBlk > 0.0) next.SimActorBlock += (int)Math.Round(extraBlk);
                    if (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack)
                    {
                        bool kvAllEnemies = c.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AllEnemies;
                        if (kvAllEnemies && cs != null && cs.Enemies != null)
                        {
                            for (int kvi = 0; kvi < cs.Enemies.Count; kvi++)
                            {
                                Creature kvEn = cs.Enemies[kvi];
                                if (kvEn == null || !kvEn.IsAlive || kvEn.CurrentHp <= 0) continue;
                                double kvDmgD = LearnedValueStore.EstimateCardEffectiveDamage(c, actor, kvEn, 1, curSim, curSim != null ? curSim.SimEnergy : 0);
                                int kvDmg = Math.Max(0, (int)Math.Floor(kvDmgD + 1e-6));
                                if (kvDmg > 0)
                                {
                                    int prevKv = next.SimExtraDamage.ContainsKey(kvEn) ? next.SimExtraDamage[kvEn] : 0;
                                    next.SimExtraDamage[kvEn] = prevKv + kvDmg;
                                }
                            }
                        }
                        else if (chosen.TargetCreature != null)
                        {
                            double kvSingleD = LearnedValueStore.EstimateCardEffectiveDamage(c, actor, chosen.TargetCreature, 1, curSim, curSim != null ? curSim.SimEnergy : 0);
                            int kvSingle = Math.Max(0, (int)Math.Floor(kvSingleD + 1e-6));
                            if (kvSingle > 0)
                            {
                                int prevKv = next.SimExtraDamage.ContainsKey(chosen.TargetCreature) ? next.SimExtraDamage[chosen.TargetCreature] : 0;
                                next.SimExtraDamage[chosen.TargetCreature] = prevKv + kvSingle;
                            }
                        }
                    }
                }
                if (!noEnergyGainActor && c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Power)
                {
                    int sub = LearnedValueStore.GetPowerAmountExact(actorC, "SUBROUTINE_POWER", "SubroutinePower");
                    if (sub > 0) next.SimEnergy += sub;
                }
                int grav = LearnedValueStore.GetPowerAmountExact(actorC, "GRAVITY_POWER", "GravityPower");
                if (grav > 0 && cs != null && cs.Enemies != null)
                {
                    for (int ei = 0; ei < cs.Enemies.Count; ei++)
                    {
                        var en = cs.Enemies[ei];
                        if (en == null || !en.IsAlive || en.CurrentHp <= 0) continue;
                        int prevD = next.SimExtraDamage.ContainsKey(en) ? next.SimExtraDamage[en] : 0;
                        next.SimExtraDamage[en] = prevD + grav;
                    }
                }
                var pan = LearnedValueStore.FindPowerExact(actorC, "PanachePower");
                if (pan != null && pan.Amount > 0 && cs != null && cs.Enemies != null)
                {
                    int left = (int)LearnedValueStore.ReadPowerDynamicDouble(pan, "CardsLeft", 5.0);
                    int playedMod = next.SimCardsPlayedThisTurn % 5;
                    if (playedMod == left || (left == 5 && playedMod == 0 && next.SimCardsPlayedThisTurn > 0))
                    {
                        for (int ei = 0; ei < cs.Enemies.Count; ei++)
                        {
                            var en = cs.Enemies[ei];
                            if (en == null || !en.IsAlive || en.CurrentHp <= 0) continue;
                            int prevD = next.SimExtraDamage.ContainsKey(en) ? next.SimExtraDamage[en] : 0;
                            next.SimExtraDamage[en] = prevD + pan.Amount;
                        }
                    }
                }
            }

            // =====================================================================================
            // Directive #5.172 Task 1B: the remaining Silent tempo/ordering semantics that the
            // sequence itself has to carry so the beam can ORDER the turn correctly.
            // =====================================================================================
            {
                // ANTICIPATE: +2 (3 upgraded) Dexterity for THIS TURN only -> later Block cards are
                // bigger, so the beam learns "Anticipate FIRST, then Defend".
                if (id == "ANTICIPATE")
                {
                    int dexAmt = c.IsUpgraded ? 3 : 2;
                    try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("DexterityPower")) dexAmt = Math.Max(1, (int)c.DynamicVars["DexterityPower"].BaseValue); } catch { }
                    next.SimDexterityDelta += dexAmt;
                }
                // POUNCE: the NEXT Skill this turn costs 0 -> play Pounce BEFORE the expensive Skills.
                if (id == "POUNCE") next.SimFreeSkill = true;
                // SIDESTEP: +1 (2 upgraded) Energy NEXT turn.
                if (id == "SIDESTEP")
                {
                    int en = c.IsUpgraded ? 2 : 1;
                    try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("Energy")) en = Math.Max(1, (int)c.DynamicVars["Energy"].BaseValue); } catch { }
                    next.SimNextTurnEnergy += en;
                }
                // BLUR: keeps ALL Block through the next turn's start, so excess Block is an asset.
                if (id == "BLUR")
                {
                    int bl = c.IsUpgraded ? 8 : 5;
                    try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("Block")) bl = Math.Max(1, (int)c.DynamicVars["Block"].BaseValue); } catch { }
                    next.SimNextTurnBlock += bl;
                }
                // ECHOING_SLASH: 10 AoE damage, and the hit REPEATS for every enemy it kills.
                if (id == "ECHOING_SLASH" && cs != null && cs.Enemies != null)
                {
                    double slashPer = LearnedValueStore.EstimateCardEffectiveDamage(c, actor, null, 1, curSim, curSim != null ? curSim.SimEnergy : 0);
                    int slashDmg = (int)Math.Round(slashPer);
                    int repeats = 0;
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        Creature e = cs.Enemies[i];
                        if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                        int ex = next.SimExtraDamage.ContainsKey(e) ? next.SimExtraDamage[e] : 0;
                        int eff = e.CurrentHp + Math.Max(0, e.Block) - ex;
                        if (eff <= 0) repeats++;
                    }
                    for (int r = 0; r < repeats && slashDmg > 0; r++)
                    {
                        for (int i = 0; i < cs.Enemies.Count; i++)
                        {
                            Creature e = cs.Enemies[i];
                            if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                            int ex = next.SimExtraDamage.ContainsKey(e) ? next.SimExtraDamage[e] : 0;
                            if (e.CurrentHp + Math.Max(0, e.Block) - ex <= 0) continue;
                            next.SimExtraDamage[e] = ex + slashDmg;
                        }
                    }
                }
                // MIRAGE: Block equal to the TOTAL Poison on all living enemies, so Poison first.
                if (id == "MIRAGE" && cs != null && cs.Enemies != null)
                {
                    int mirageBlk = 0;
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        Creature e = cs.Enemies[i];
                        if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                        mirageBlk += Math.Max(0, LearnedValueStore.GetPoisonStacksWithSim(e, next));
                    }
                    if (mirageBlk > 0) next.SimActorBlock += mirageBlk;
                }
                // FAN_OF_KNIVES: every Shiv afterwards hits ALL enemies.
                if (next.SimShivsAreAoe && LearnedValueStore.IsShivCard(c) && cs != null && cs.Enemies != null)
                {
                    // The per-enemy damage is added by the generic AllEnemies bookkeeping only when
                    // the card itself is AoE, so a Shiv gets its damage replicated here.
                    int shivDmg = (int)Math.Round(LearnedValueStore.EstimateCardEffectiveDamage(c, actor, chosen != null ? chosen.TargetCreature : null, 1, curSim, curSim != null ? curSim.SimEnergy : 0));
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        Creature e = cs.Enemies[i];
                        if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                        if (chosen != null && e == chosen.TargetCreature) continue;
                        int prevA = next.SimExtraDamage.ContainsKey(e) ? next.SimExtraDamage[e] : 0;
                        next.SimExtraDamage[e] = prevA + Math.Max(0, shivDmg);
                    }
                }
            }

            // =====================================================================================
            // Directive #5.172 Task 1A: per-card-play / per-block / per-draw REACTION Powers.
            // Everything below is verified against sts2.dll `AfterCardPlayed` / `AfterBlockGained` /
            // `AfterCardDrawn` handlers. All of it runs for EVERY card played (Attack, Skill, Power
            // and playable Status), which is exactly what makes "play the Defend for 4 SerpentForm
            // damage" a legal, high-value line when nothing is attacking.
            // =====================================================================================
            {
                bool isAtk = c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack;
                bool isSk = c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Skill;
                bool isPw = c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Power;
                int alive172 = 0;
                if (cs != null && cs.Enemies != null)
                {
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        Creature e = cs.Enemies[i];
                        if (e != null && e.IsAlive && e.CurrentHp > 0) alive172++;
                    }
                }

                // ---- 1. Power CARDS that install a reaction engine ---------------------------
                if (isPw)
                {
                    if (id == "SERPENT_FORM")
                    {
                        int amt = 4;
                        try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("SerpentFormPower")) amt = Math.Max(1, (int)c.DynamicVars["SerpentFormPower"].BaseValue); } catch { }
                        next.SimSerpentFormAmount += amt;
                    }
                    if (id == "GRAVITY_POWER" || u.Contains("GRAVITY"))
                    {
                        int amt = 1;
                        try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("GravityPower")) amt = Math.Max(1, (int)c.DynamicVars["GravityPower"].BaseValue); } catch { }
                        next.SimGravityAmount += amt;
                    }
                    if (id == "JUGGERNAUT")
                    {
                        int amt = 6;
                        try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("JuggernautPower")) amt = Math.Max(1, (int)c.DynamicVars["JuggernautPower"].BaseValue); } catch { }
                        next.SimJuggernautAmount += amt;
                    }
                    if (id == "PANACHE")
                    {
                        int amt = 10;
                        try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("PanachePower")) amt = Math.Max(1, (int)c.DynamicVars["PanachePower"].BaseValue); } catch { }
                        next.SimPanacheDamage += amt;
                        next.SimPanacheCounter = 0;
                    }
                    if (id == "SPEEDSTER")
                    {
                        int amt = 3;
                        try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("SpeedsterPower")) amt = Math.Max(1, (int)c.DynamicVars["SpeedsterPower"].BaseValue); } catch { }
                        next.SimSpeedsterAmount += amt;
                    }
                    if (id == "TRACKING") next.SimTrackingActive = true;
                    if (id == "FAN_OF_KNIVES")
                    {
                        // sts2: FanOfKnivesPower makes EVERY Shiv hit all enemies AND adds 4 (5) Shivs.
                        int shivs = 4;
                        try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("Shivs")) shivs = Math.Max(1, (int)c.DynamicVars["Shivs"].BaseValue); } catch { }
                        next.SimShivsAreAoe = true;
                        next.SimShivsCreatedThisTurn += shivs;
                    }
                    if (id == "AFTERIMAGE")
                    {
                        int amt = 1;
                        try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("AfterimagePower")) amt = Math.Max(1, (int)c.DynamicVars["AfterimagePower"].BaseValue); } catch { }
                        if (next.SimAfterimageAmount < amt) next.SimAfterimageAmount = amt;
                        else next.SimAfterimageAmount += amt;
                    }
                    if (id == "MONOLOGUE")
                    {
                        int amt = 1;
                        try { if (c.DynamicVars != null && c.DynamicVars.ContainsKey("MonologuePower")) amt = Math.Max(1, (int)c.DynamicVars["MonologuePower"].BaseValue); } catch { }
                        next.SimStrengthDelta += amt;
                    }
                    if (id == "THE_SEALED_THRONE") next.SimStars += 1;
                }

                // ---- 2. Per-card-play reaction engines already on the board ------------------
                // SERPENT_FORM_POWER: playing the Power itself must not immediately proc.
                int serpentEff = (actorC != null ? LearnedValueStore.GetPowerAmountExact(actorC, "SERPENT_FORM_POWER", "SerpentFormPower") : 0)
                    + Math.Max(0, next.SimSerpentFormAmount);
                if (serpentEff > 0 && id != "SERPENT_FORM" && cs != null && cs.Enemies != null)
                {
                    // Conservative expected value: hit the lowest-HP enemy that is NOT already
                    // doomed to die to Poison/Doom next turn, so the beam never counts damage that
                    // lands on a corpse. When >=2 ReattachPower segments are alive, prefer highest effHp.
                    int aliveReattachSerp = 0;
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        Creature e = cs.Enemies[i];
                        if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                        if (!LearnedValueStore.HasPowerExact(e, "REATTACH_POWER", "ReattachPower")) continue;
                        int ex = next.SimExtraDamage.ContainsKey(e) ? next.SimExtraDamage[e] : 0;
                        if (e.CurrentHp + Math.Max(0, e.Block) - ex > 0) aliveReattachSerp++;
                    }
                    Creature serpentTgt = null;
                    int serpentBest = aliveReattachSerp >= 2 ? -1 : int.MaxValue;
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        Creature e = cs.Enemies[i];
                        if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                        if (LearnedValueStore.IsEnemyLethalByDotNextTurn(e, next)) continue;
                        int ex = next.SimExtraDamage.ContainsKey(e) ? next.SimExtraDamage[e] : 0;
                        int effHp = e.CurrentHp + Math.Max(0, e.Block) - ex;
                        if (effHp <= 0) continue;
                        if (aliveReattachSerp >= 2)
                        {
                            if (!LearnedValueStore.HasPowerExact(e, "REATTACH_POWER", "ReattachPower")) continue;
                            if (effHp > serpentBest) { serpentBest = effHp; serpentTgt = e; }
                        }
                        else
                        {
                            if (effHp < serpentBest) { serpentBest = effHp; serpentTgt = e; }
                        }
                    }
                    if (serpentTgt != null)
                    {
                        int prevS = next.SimExtraDamage.ContainsKey(serpentTgt) ? next.SimExtraDamage[serpentTgt] : 0;
                        next.SimExtraDamage[serpentTgt] = prevS + Math.Min(serpentEff, Math.Max(1, serpentBest));
                    }
                }
                // GRAVITY_POWER: every card played deals Amount to ALL living enemies.
                int gravityEff = (actorC != null ? LearnedValueStore.GetPowerAmountExact(actorC, "GRAVITY_POWER", "GravityPower") : 0)
                    + Math.Max(0, next.SimGravityAmount);
                if (gravityEff > 0 && u != "GRAVITY_POWER" && cs != null && cs.Enemies != null)
                {
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        Creature e = cs.Enemies[i];
                        if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                        int prevG = next.SimExtraDamage.ContainsKey(e) ? next.SimExtraDamage[e] : 0;
                        next.SimExtraDamage[e] = prevG + gravityEff;
                    }
                }
                // STRANGLE_POWER on an enemy: every card played deals Amount UNBLOCKABLE HP loss.
                if (cs != null && cs.Enemies != null && (id != "STRANGLE"))
                {
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        Creature e = cs.Enemies[i];
                        if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                        int sAmt = LearnedValueStore.GetPowerAmountExact(e, "STRANGLE_POWER", "StranglePower");
                        if (next.SimStrangleAdded.ContainsKey(e)) sAmt += next.SimStrangleAdded[e];
                        if (sAmt <= 0) continue;
                        int prevS = next.SimExtraDamage.ContainsKey(e) ? next.SimExtraDamage[e] : 0;
                        next.SimExtraDamage[e] = prevS + sAmt;
                    }
                }
                // OBLIVION_POWER on an enemy: every card played stacks Doom on that enemy.
                if (cs != null && cs.Enemies != null)
                {
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        Creature e = cs.Enemies[i];
                        if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                        int oAmt = LearnedValueStore.GetPowerAmountExact(e, "OBLIVION_POWER", "OblivionPower");
                        if (next.SimOblivionAdded.ContainsKey(e)) oAmt += next.SimOblivionAdded[e];
                        if (oAmt <= 0) continue;
                        int prevO = next.SimDoomAdded.ContainsKey(e) ? next.SimDoomAdded[e] : 0;
                        next.SimDoomAdded[e] = prevO + oAmt;
                    }
                }
                // PANACHE_POWER: every 5th card played this turn pays out Amount to ALL enemies.
                int panacheEff = (actorC != null ? LearnedValueStore.GetPowerAmountExact(actorC, "PANACHE_POWER", "PanachePower") : 0);
                if (next.SimPanacheDamage > 0) panacheEff = Math.Max(panacheEff, next.SimPanacheDamage);
                if (panacheEff > 0 && id != "PANACHE" && cs != null && cs.Enemies != null)
                {
                    next.SimPanacheCounter++;
                    if ((next.SimPanacheCounter % 5) == 0)
                    {
                        for (int i = 0; i < cs.Enemies.Count; i++)
                        {
                            Creature e = cs.Enemies[i];
                            if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                            int prevP = next.SimExtraDamage.ContainsKey(e) ? next.SimExtraDamage[e] : 0;
                            next.SimExtraDamage[e] = prevP + panacheEff;
                        }
                    }
                }
                // AFTERIMAGE_POWER: every card played grants Amount Block.
                int afterEff = 0;
                if (actorC != null) afterEff = LearnedValueStore.GetPowerAmountExact(actorC, "AFTERIMAGE_POWER", "AfterimagePower");
                if (next.SimAfterimageAmount > afterEff) afterEff = next.SimAfterimageAmount;
                if (afterEff > 0 && id != "AFTERIMAGE" && curSim != null && curSim.SimAfterimageAmount >= afterEff)
                {
                    // Only engines that were ALREADY live before this card pay out (the card itself
                    // cannot trigger its own AfterCardPlayed).
                    next.SimActorBlock += afterEff;
                }
                // JUGGERNAUT_POWER installed earlier in this sequence: every Block gain deals Amount.
                if (next.SimJuggernautAmount > 0 && id != "JUGGERNAUT" && cs != null && cs.Enemies != null
                    && curSim != null && next.SimActorBlock > curSim.SimActorBlock)
                {
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        Creature e = cs.Enemies[i];
                        if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                        int prevJ = next.SimExtraDamage.ContainsKey(e) ? next.SimExtraDamage[e] : 0;
                        next.SimExtraDamage[e] = prevJ + next.SimJuggernautAmount;
                        break;
                    }
                }
                // SPEEDSTER_POWER / CORROSIVE_WAVE_POWER: every mid-turn DRAW pays out.
                int draws172 = LearnedValueStore.GetCardDrawCountForReaction(c);
                if (draws172 > 0 && curSim != null)
                {
                    int speedEff = (actorC != null ? LearnedValueStore.GetPowerAmountExact(actorC, "SPEEDSTER_POWER", "SpeedsterPower") : 0)
                        + Math.Max(0, next.SimSpeedsterAmount);
                    // Only an engine that was live BEFORE this card draws (the new card's own draw
                    // happens after it resolves, so it still counts — but the newly installed Power
                    // itself must not).
                    if (id == "SPEEDSTER") speedEff -= Math.Max(0, next.SimSpeedsterAmount - (curSim != null ? curSim.SimSpeedsterAmount : 0));
                    if (speedEff > 0 && cs != null && cs.Enemies != null)
                    {
                        for (int i = 0; i < cs.Enemies.Count; i++)
                        {
                            Creature e = cs.Enemies[i];
                            if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                            int prevSp = next.SimExtraDamage.ContainsKey(e) ? next.SimExtraDamage[e] : 0;
                            next.SimExtraDamage[e] = prevSp + speedEff * draws172;
                        }
                    }
                    int corroEff = actorC != null ? LearnedValueStore.GetPowerAmountExact(actorC, "CORROSIVE_WAVE_POWER", "CorrosiveWavePower") : 0;
                    if (id == "CORROSIVE_WAVE") corroEff = 0;
                    if (corroEff <= 0) corroEff = Math.Max(0, (curSim != null ? curSim.SimCorrosiveWaveStacks : 0));
                    if (corroEff > 0 && cs != null && cs.Enemies != null)
                    {
                        for (int i = 0; i < cs.Enemies.Count; i++)
                        {
                            Creature e = cs.Enemies[i];
                            if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                            int prevC = next.SimPoisonAdded.ContainsKey(e) ? next.SimPoisonAdded[e] : 0;
                            next.SimPoisonAdded[e] = prevC + corroEff * draws172;
                        }
                    }
                }
                // THE_SEALED_THRONE_POWER: every card played adds +1 Star.
                if (actorC != null && id != "THE_SEALED_THRONE"
                    && LearnedValueStore.GetPowerAmountExact(actorC, "THE_SEALED_THRONE_POWER", "TheSealedThronePower") > 0)
                {
                    next.SimStars += 1;
                }
                // Relic counter triggers (LETTER_OPENER / TUNING_FORK / KUNAI / SHURIKEN /
                // ORNAMENTAL_FAN / KUSARIGAMA): credit the ones that land ON this card.
                if (actor != null)
                {
                    int skillsBefore172 = curSim != null ? curSim.SimSkillsPlayedThisTurn : 0;
                    int attacksBefore172 = curSim != null ? curSim.SimAttacksPlayedThisTurn : 0;
                    if (isSk && ((skillsBefore172 + 1) % 3) == 0
                        && LearnedValueStore.HasRelicExact(actor, "LETTER_OPENER", "LetterOpener") && cs != null && cs.Enemies != null)
                    {
                        for (int i = 0; i < cs.Enemies.Count; i++)
                        {
                            Creature e = cs.Enemies[i];
                            if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                            int prevL = next.SimExtraDamage.ContainsKey(e) ? next.SimExtraDamage[e] : 0;
                            next.SimExtraDamage[e] = prevL + 5;
                        }
                    }
                    if (isSk && ((skillsBefore172 + 1) % 10) == 0
                        && LearnedValueStore.HasRelicExact(actor, "TUNING_FORK", "TuningFork"))
                    {
                        next.SimActorBlock += 7;
                    }
                    if (isAtk && ((attacksBefore172 + 1) % 3) == 0)
                    {
                        if (LearnedValueStore.HasRelicExact(actor, "KUNAI", "Kunai")) next.SimDexterityDelta += 1;
                        if (LearnedValueStore.HasRelicExact(actor, "SHURIKEN", "Shuriken")) next.SimStrengthDelta += 1;
                        if (LearnedValueStore.HasRelicExact(actor, "ORNAMENTAL_FAN", "OrnamentalFan")) next.SimActorBlock += 4;
                        if (LearnedValueStore.HasRelicExact(actor, "KUSARIGAMA", "Kusarigama") && cs != null && cs.Enemies != null)
                        {
                            for (int i = 0; i < cs.Enemies.Count; i++)
                            {
                                Creature e = cs.Enemies[i];
                                if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                                int prevK = next.SimExtraDamage.ContainsKey(e) ? next.SimExtraDamage[e] : 0;
                                next.SimExtraDamage[e] = prevK + 6;
                                break;
                            }
                        }
                    }
                }
            }

            // Route 2 Batch 1 end-of-step invariants:
            // (1) TestSubject Phase 1/2 death: cap overflow & clear non-persistent debuffs on that phase body.
            // (2) QueenBoss + TorchHeadAmalgam death trigger: only when Amalgam drops to <= 0 while Queen survives.
            var rcFinalize = LearnedValueStore.GetActiveBeamRootCache(cs);
            if (rcFinalize == null || rcFinalize.HasAdaptableEnemy || rcFinalize.HasQueenEnemy)
            {
                FinalizeBossPhaseAndDeathTriggersInSim(cs, next);
            }
        }

        private static bool IsQueenCreature5180(Creature e)
        {
            if (e == null || e.Monster == null) return false;
            if (string.Equals(Act3GloryMonsterRegistry.MonsterTypeName(e), "Queen", StringComparison.Ordinal)) return true;
            try
            {
                if (e.Monster.Id != null && e.Monster.Id.Entry != null
                    && e.Monster.Id.Entry.ToUpperInvariant().Contains("QUEEN")) return true;
            }
            catch { }
            return false;
        }

        private static bool IsAmalgamCreature5180(Creature e)
        {
            if (e == null || e.Monster == null) return false;
            if (string.Equals(Act3GloryMonsterRegistry.MonsterTypeName(e), "TorchHeadAmalgam", StringComparison.Ordinal)) return true;
            try
            {
                if (e.Monster.Id != null && e.Monster.Id.Entry != null
                    && e.Monster.Id.Entry.ToUpperInvariant().Contains("TORCH_HEAD_AMALGAM")) return true;
            }
            catch { }
            return false;
        }

        private static int GetSimRemainingDirectHp(Creature e, LearnedValueStore.SimCombatOverlay sim)
        {
            if (e == null || !e.IsAlive || e.CurrentHp <= 0) return 0;
            int addedBlk = (sim != null && sim.HasSimEnemyAddedBlock && sim.SimEnemyAddedBlock.ContainsKey(e)) ? sim.SimEnemyAddedBlock[e] : 0;
            int rawHp = e.CurrentHp + Math.Max(0, e.Block + addedBlk)
                + (sim != null ? LearnedValueStore.GetSimSkittishBlock(e, sim) : 0)
                + (sim != null ? LearnedValueStore.GetSimCrabRageBlock(e, sim) : 0);
            int extra = (sim != null && sim.HasSimExtraDamage && sim.SimExtraDamage.ContainsKey(e)) ? sim.SimExtraDamage[e] : 0;
            return Math.Max(0, rawHp - extra);
        }

        private static void FinalizeBossPhaseAndDeathTriggersInSim(CombatState cs, LearnedValueStore.SimCombatOverlay next)
        {
            if (cs == null || cs.Enemies == null || next == null) return;
            try
            {
                bool amalgamDead = false;
                Creature survivingQueen = null;
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    Creature e = cs.Enemies[i];
                    if (e == null) continue;
                    int remDirect = GetSimRemainingDirectHp(e, next);
                    if (e.IsAlive && e.CurrentHp > 0 && LearnedValueStore.HasAdaptablePhaseRevive(e) && remDirect <= 0)
                    {
                        int addedBlk = next.SimEnemyAddedBlock.ContainsKey(e) ? next.SimEnemyAddedBlock[e] : 0;
                        int capHp = e.CurrentHp + Math.Max(0, e.Block + addedBlk)
                            + LearnedValueStore.GetSimSkittishBlock(e, next)
                            + LearnedValueStore.GetSimCrabRageBlock(e, next);
                        if (next.SimExtraDamage.ContainsKey(e) && next.SimExtraDamage[e] > capHp)
                        {
                            next.SimExtraDamage[e] = capHp;
                        }
                        next.SimAddedVulnerable.Remove(e);
                        next.SimAddedWeak.Remove(e);
                        next.SimPoisonAdded.Remove(e);
                        next.SimDoomAdded.Remove(e);
                        next.SimAddedImpaled.Remove(e);
                        next.SimAddedFlanking.Remove(e);
                        next.SimAddedDislikeYou.Remove(e);
                    }
                    if (IsAmalgamCreature5180(e))
                    {
                        if (!e.IsAlive || e.CurrentHp <= 0 || remDirect <= 0) amalgamDead = true;
                    }
                    else if (IsQueenCreature5180(e))
                    {
                        if (e.IsAlive && e.CurrentHp > 0 && remDirect > 0) survivingQueen = e;
                    }
                }
                if (amalgamDead && survivingQueen != null && !next.SimQueenEnragedByAmalgam)
                {
                    next.SimQueenEnragedByAmalgam = true;
                    int prevStr = next.SimEnemyStrengthDelta.ContainsKey(survivingQueen) ? next.SimEnemyStrengthDelta[survivingQueen] : 0;
                    next.SimEnemyStrengthDelta[survivingQueen] = prevStr + 2;
                }
            }
            catch { }
        }

        /// <summary>
        /// #5.138: advances the chapter-1 boss state carried by <see cref="LearnedValueStore.SimCombatOverlay"/>:
        /// SLIPPERY_POWER loses one stack per damaging hit (capped at the remaining stacks), and
        /// PLOW_POWER stuns the beast the moment its HP drops to/below the power's Amount threshold.
        /// Calling this after every simulated card lets the NEXT card be scored with the reduced stacks
        /// (so a heavy hit behind a shredder gets its full damage back).
        /// #5.142 adds the Underdocks elites: the SkittishPower block grant (once per turn, after the
        /// hit), the HardenedShellPower per-turn HP-loss budget and the TerrorEel ShriekPower proc.
        /// </summary>
        private static void TrackBossSimState(LearnedValueStore.SimCombatOverlay next, Creature target, int hits, int appliedDamage)
        {
            TrackBossSimState(next, target, hits, appliedDamage, true, target != null ? Math.Max(0, target.Block) : 0);
        }

        private static void TrackBossSimState(LearnedValueStore.SimCombatOverlay next, Creature target, int hits, int appliedDamage, bool isCardAttack, int targetBlock)
        {
            if (next == null || target == null) return;
            try
            {
                int stacks = LearnedValueStore.GetSlipperyStacks(target, next);
                if (stacks > 0 && hits > 0 && appliedDamage > 0)
                {
                    int consumed = Math.Min(hits, stacks);
                    int prevSpent = next.SimSlipperySpent.ContainsKey(target) ? next.SimSlipperySpent[target] : 0;
                    next.SimSlipperySpent[target] = prevSpent + consumed;
                }
                int threshold = LearnedValueStore.GetPlowThreshold(target);
                if (threshold > 0 && appliedDamage > 0 && !next.SimPlowStunned.Contains(target))
                {
                    if (target.CurrentHp > threshold && (target.CurrentHp - appliedDamage) <= threshold)
                    {
                        next.SimPlowStunned.Add(target);
                        // #5.179 Task 2.2(14): PLOW_POWER (CeremonialBeast) is a STUN, not a debuff.
                        // Crossing the threshold cancels the beast's telegraphed attack this turn, so
                        // the sequence must stop being charged for damage that will never land.
                        next.SimEnemyStunned.Add(target);
                    }
                }

                // #5.142 — SkittishPower: block lands AFTER this hit, once per our turn, and only when
                // at least 1 unblocked damage got through (sts2.dll AfterAttack).
                int skittishAmount = LearnedValueStore.GetSkittishAmount(target);
                if (skittishAmount > 0 && appliedDamage > 0 && !next.SimSkittishSpent.Contains(target))
                {
                    double through = appliedDamage - Math.Max(0, targetBlock);
                    if (through > 0.0)
                    {
                        next.SimSkittishSpent.Add(target);
                        int prevBlock = next.SimSkittishBlock.ContainsKey(target) ? next.SimSkittishBlock[target] : 0;
                        next.SimSkittishBlock[target] = prevBlock + skittishAmount;
                    }
                }

                // #5.142 — HardenedShellPower: only HP LOSS is clamped, block still absorbs first.
                int shellRemaining = LearnedValueStore.GetHardenedShellRemaining(target, next);
                if (shellRemaining > 0 && appliedDamage > 0)
                {
                    int hpLoss = LearnedValueStore.ShellHpLossFor(appliedDamage, targetBlock, shellRemaining);
                    if (hpLoss > 0)
                    {
                        int prevUsed = next.SimShellUsed.ContainsKey(target) ? next.SimShellUsed[target] : 0;
                        next.SimShellUsed[target] = prevUsed + hpLoss;
                    }
                }

                // #5.142 — ShriekPower: `CurrentHp <= Amount` after unblocked damage, once per fight.
                int shriekThreshold = LearnedValueStore.GetShriekThreshold(target);
                if (shriekThreshold > 0 && appliedDamage > 0 && !next.SimShriekStunned.Contains(target))
                {
                    double through = appliedDamage - Math.Max(0, targetBlock);
                    if (through > 0.0 && (target.CurrentHp - through) <= shriekThreshold)
                    {
                        next.SimShriekStunned.Add(target);
                    }
                }
            }
            catch { }
        }

        private static int GetCardOrderPriority(CardModel c)
        {
            if (c == null) return 0;
            // #5.174 Task 3: the 78-card registry owns setup ordering (APOTHEOSIS / ENLIGHTENMENT /
            // FEEDING_FRENZY before the payoffs, ENTRENCH / WHEEL_OF_FORTUNE after theirs).
            try
            {
                double spPri = SpecialCardSemanticRegistry.GetSequencePriority(c, SpecialCardPlayContext.Neutral());
                if (spPri > 0.0) return Math.Max(1, (int)Math.Min(240.0, spPri));
                if (spPri < 0.0) return -25;
            }
            catch { }
            int cost = 1;
            try { if (c.EnergyCost != null) cost = Math.Max(0, c.EnergyCost.GetWithModifiers(MegaCrit.Sts2.Core.Entities.Cards.CostModifiers.All)); } catch { }
            string u = c.Id != null ? c.Id.Entry.ToUpperInvariant() : "";
            if (u.Contains("VULNERABLE") || u.Contains("BASH") || u.Contains("TERROR") || u.Contains("SHOCKWAVE") ||
                u.Contains("TRIP") || u.Contains("UPPERCUT") || u.Contains("TAG_TEAM"))
            {
                return 31;
            }
            if (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Power || u.Contains("ADRENALINE") || u.Contains("OFFERING")) return 30;
            // #5.164: BulletTime is the enabler for the whole remainder of the hand — never let a
            // depth-0 generic Skill penalty prune it when expensive cards are waiting.
            if (u.Contains("BULLET_TIME")) return 120;
            if (u.Contains("PINPOINT")) return 45;   // play cheap cards first to reduce its cost
            if (u.Contains("SHADOWMELD") || u.Contains("CORROSIVE_WAVE") || u.Contains("FLANKING")) return 40;
            if (u.Contains("BUBBLE_BUBBLE")) return 5; // poison starter must resolve first
            if (u.Contains("NEUTRALIZE") || u.Contains("WEAK") || u.Contains("CLOTHESLINE") || u.Contains("LEG_SWEEP")) return 27;
            if (cost == 0) return 25;
            if (c.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyAlly ||
                c.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AllAllies ||
                c.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyPlayer) return 24;
            return 10;
        }

        public static bool IsVulnerableOrAmpAction(NativePlannedAction act)
        {
            if (act == null) return false;
            if (act.PotionModel != null)
            {
                string pid = act.PotionModel.Id != null ? act.PotionModel.Id.ToString().ToUpperInvariant() : "";
                return pid.Contains("VULNERABLE") || pid.Contains("FEAR") || pid.Contains("STRENGTH") || pid.Contains("CULTIST");
            }
            if (act.CardModel != null && act.CardModel.Id != null)
            {
                string u = act.CardModel.Id.Entry.ToUpperInvariant();
                if (u.Contains("BASH") || u.Contains("UPPERCUT") || u.Contains("TERROR") || u.Contains("SHOCKWAVE") ||
                    u.Contains("TRIP") || u.Contains("VULNERABLE") || u.Contains("TAG_TEAM") ||
                    u.Contains("INFLAME") || u.Contains("SPOT_WEAKNESS") || u.Contains("FLEX"))
                {
                    return true;
                }
            }
            return false;
        }

        public static double EvaluateSequenceOrderAdjustment(
            bool candidateIsAmp,
            bool candidateIsHeavyAttack,
            bool targetAlreadyAmped,
            bool priorHeavyAttackUsedOnTarget,
            bool unusedAmpAvailableInCands)
        {
            if (candidateIsAmp && priorHeavyAttackUsedOnTarget)
            {
                // Punish playing Vulnerable/Strength amp AFTER already spending heavy attacks
                return -40.0;
            }
            if (candidateIsHeavyAttack && !targetAlreadyAmped && unusedAmpAvailableInCands)
            {
                // Punish playing a heavy attack while an unused Vulnerable/amp card or potion is still ready
                return -24.0;
            }
            if (candidateIsAmp && !targetAlreadyAmped)
            {
                return 16.0;
            }
            return 0.0;
        }

        private static List<NativePlannedAction> ExpandCandidates(CombatState cs, Player p2, LearnedValueStore.SimCombatOverlay sim, HashSet<CardModel> used, HashSet<int> usedPotionSlots, int ord)
        {
            int simEnergy = sim != null ? sim.SimEnergy : 0;
            var cands = new List<NativePlannedAction>();
            if (cs == null || p2 == null) return cands;

            if (p2.PotionSlots != null)
            {
                bool potBoss, potElite;
                GetPotionRoomFlags(out potBoss, out potElite);
                bool bossOrEliteRoom = potBoss || potElite;
                int potionsUsed = sim != null ? sim.SimPotionsUsedCount : 0;
                for (int si = 0; si < p2.PotionSlots.Count; si++)
                {
                    if (usedPotionSlots != null && usedPotionSlots.Contains(si)) continue;
                    PotionModel pot = p2.PotionSlots[si];
                    if (pot == null) continue;
                    // #5.169: every genuinely usable combat potion is a beam branch. Only provably
                    // dead potions (Fortifier with 0 block, LiquidMemories with an empty discard
                    // pile, Weak with nothing attacking, energy while energy gain is blocked,
                    // EntropicBrew with a full belt) are pruned, plus a per-turn budget so the
                    // node count stays inside the 350ms / 4000-node envelope.
                    if (!LearnedValueStore.IsPotionBeamEligible(cs, p2, pot, sim, potionsUsed, bossOrEliteRoom)) continue;
                    Creature potTgt;
                    if (!LearnedValueStore.ResolvePotionTarget(cs, p2, pot, out potTgt)) continue;
                    double pScore = LearnedValueStore.ScoreCombatPotionUse(cs, p2, pot, si, potTgt, sim);
                    // #5.182: full-registry tactical vetoes run inside ScoreCombatPotionUse via
                    // LearnedValueStore.BuildPotionContext; add the KeepTier tie-break here and
                    // refuse unknown/non-playable models outright.
                    PotionEntry pFull = PotionFullRegistry.GetById(pot.Id != null ? pot.Id.ToString() : "");
                    if (pFull == null || pFull.IsNonPlayable) continue;
                    pScore += (PotionTactics.RetentionTier(pFull.Token) - 50) * 0.05;
                    if (pScore <= -500.0) continue;
                    int tgtIdx = -1;
                    if (potTgt != null && cs.Enemies != null)
                    {
                        for (int ei = 0; ei < cs.Enemies.Count; ei++)
                        {
                            if (cs.Enemies[ei] == potTgt) { tgtIdx = ei; break; }
                        }
                    }
                    string potId = pot.Id != null ? pot.Id.ToString() : "unknown";
                    cands.Add(new NativePlannedAction
                    {
                        CardModel = null,
                        PotionModel = pot,
                        PotionSlot = si,
                        TargetCreature = potTgt,
                        Action = new EngineAction { Kind = "use_potion", Card = potId, Tgt = tgtIdx, Ord = ord }
                    });
                }
            }

            if (p2.PlayerCombatState == null || p2.PlayerCombatState.Hand == null || p2.PlayerCombatState.Hand.Cards == null)
            {
                return cands;
            }
            if (sim != null && sim.SimVoidForm)
            {
                return cands;
            }
            // #5.148 Hard play-limit PowerModel checks (SlothPower, SmoggyPower)
            int slothLimit = (p2.Creature != null) ? LearnedValueStore.GetPowerAmountExact(p2.Creature, "SLOTH_POWER", "SlothPower") : 0;
            if (slothLimit > 0 && sim != null && sim.SimCardsPlayedThisTurn >= slothLimit)
            {
                return cands;
            }
            bool smoggyActive = (p2.Creature != null) && LearnedValueStore.HasPowerExact(p2.Creature, "SMOGGY_POWER", "SmoggyPower");
            bool smoggySkillUsed = sim != null && sim.SimSkillsPlayedThisTurn >= 1;

            var hand = p2.PlayerCombatState.Hand.Cards;
            // Directive #5.171 Task 1B: sts2 locks the whole hand while an ENTHRALLED (Curse, cost 2,
            // Eternal, ShouldPlay) is waiting to be played - no other card may resolve first. The beam
            // must model that hard constraint instead of "preferring" it by score alone.
            CardModel enthralledLock = null;
            for (int eh = 0; eh < hand.Count; eh++)
            {
                CardModel hcE = hand[eh];
                if (hcE == null || used.Contains(hcE)) continue;
                if (sim != null && sim.SimDiscardedCards.Contains(hcE)) continue;
                if (StatusCardSemanticRegistry.IsMandatoryPlayFirst(hcE)) { enthralledLock = hcE; break; }
            }
            var seenSymCards = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < hand.Count; i++)
            {
                CardModel c = hand[i];
                if (c == null || used.Contains(c)) continue;
                if (enthralledLock != null && c != enthralledLock) continue;
                if (sim != null && sim.SimDiscardedCards.Contains(c)) continue;
                if (smoggyActive && smoggySkillUsed && c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Skill) continue;
                if (sim != null && sim.SimCardsPlayedThisTurn >= 1 && LearnedValueStore.HasRingingConstraint(c, p2)) continue;
                var foolTags = FoolCardClassifier.Classify(c);
                bool simFoolActive = sim != null && sim.SimFoolActive;
                if (simFoolActive && foolTags.IsArcheryShot)
                {
                    if (sim.SimArrowsReady <= 0 || sim.SimArrowsDestroyed) continue;
                }
                var necCandTags = NecrobinderCardClassifier.Classify(c);
                if (necCandTags.IsOstyAttack && !necCandTags.IsOstySummon && !LearnedValueStore.GetActorOstyAlive(p2, sim))
                {
                    continue;
                }

                int simStars = sim != null ? sim.SimStars : 0;
                int starCost = LearnedValueStore.GetCardStarCost(c);
                bool isStarX = LearnedValueStore.IsStarXCostCard(c);
                bool playable = TestPlayableOverride != null ? TestPlayableOverride(c) : TurnCoordinator.CheckIsPlayable(c);
                if (!playable)
                {
                    // If an ArcheryShot was originally locked by 0 arrows at root, unlock it once the beam sequence restores SimArrowsReady >= 1
                    bool unlockedInSim = simFoolActive && foolTags.IsArcheryShot && sim.SimArrowsReady > 0 && !sim.SimArrowsDestroyed && ord > 0 && !FoolCombatTracker.HasUnplayableKeyword(c);
                    // #5.150: If a Regent Star card was locked by 0/insufficient stars at root, unlock it once beam restores SimStars
                    bool starUnlockedInSim = ord > 0 && !FoolCombatTracker.HasUnplayableKeyword(c) && ((isStarX && simStars > 0) || (starCost > 0 && simStars >= starCost));
                    if (!unlockedInSim && !starUnlockedInSim) continue;
                }
                if (p2 != null && p2.Creature != null && !LearnedValueStore.CanPlayCardUnderPowers(p2.Creature, c, sim))
                {
                    continue;
                }

                int cost = LearnedValueStore.GetEffectiveCardEnergyCost(c, p2, sim);
                // #5.163: Coda (6 cost, 40 damage) is reduced by 1 Energy per note already played this
                // turn (real MelodyCmd.MelodiesThisTurn). Unlock it in the beam when affordable.
                if (foolTags.IsCoda && sim != null && sim.SimMelodiesThisTurn > 0)
                {
                    cost = Math.Max(0, cost - sim.SimMelodiesThisTurn);
                }
                bool isX = LearnedValueStore.IsXCostCard(c);
                if (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Skill && p2 != null && p2.Creature != null
                    && LearnedValueStore.HasPowerEntry(p2.Creature, "CORRUPTION"))
                {
                    cost = 0;
                }
                if (p2 != null && p2.Creature != null)
                {
                    cost = LearnedValueStore.EvaluatePowerCostAdjustment(p2.Creature, c, cost, sim);
                }
                if (sim != null && sim.SimFreeCardStacks > 0) cost = 0;
                bool isFreeInSim = sim != null && (sim.SimFreeCard ||
                    (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack && sim.SimFreeAttack) ||
                    (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Skill && sim.SimFreeSkill) ||
                    (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Power && (sim.SimFreePower || sim.SimFreePowerCount > 0)));
                if (isFreeInSim) cost = 0;
                if (cost < 0) cost = 0;
                if (isX) { if (simEnergy <= 0) continue; }
                else if (cost > simEnergy) continue;
                if (isStarX) { if (simStars <= 0) continue; }
                else if (starCost > simStars) continue;

                // Directive #5.160 Defect play-order constraints (Barrage, Dualcast/Quadcast/MultiCast, HelixDrill)
                string candU = (c.Id != null && c.Id.Entry != null) ? c.Id.Entry.ToUpperInvariant() : "";
                int orbCnt = (sim != null && sim.SimOrbs != null) ? sim.SimOrbs.Count : 0;
                if (candU.Contains("DUALCAST") || candU.Contains("QUADCAST") || candU.Contains("MULTI_CAST"))
                {
                    if (orbCnt <= 0) continue;
                }
                if (candU.Contains("BARRAGE"))
                {
                    if (orbCnt <= 0) continue;
                }
                if (candU.Contains("HELIX_DRILL"))
                {
                    if (sim != null && sim.SimEnergySpentThisTurn == 0)
                    {
                        bool hasSpendOption = false;
                        for (int hIdx = 0; hIdx < hand.Count; hIdx++)
                        {
                            var otherC = hand[hIdx];
                            if (otherC == null || used.Contains(otherC) || otherC == c) continue;
                            int otherCost = LearnedValueStore.GetEffectiveCardEnergyCost(otherC, p2, sim);
                            if (otherCost > 0 && otherCost <= simEnergy) { hasSpendOption = true; break; }
                        }
                        if (hasSpendOption) continue;
                    }
                }

                string affName = "";
                string enchName = "";
                int repCount = 0;
                try
                {
                    if (c.Affliction != null && c.Affliction.Id != null) affName = c.Affliction.Id.Entry ?? "";
                    if (c.Enchantment != null && c.Enchantment.Id != null) enchName = c.Enchantment.Id.Entry ?? "";
                    repCount = c.BaseReplayCount;
                }
                catch { }
                string symCardKey = (c.Id != null ? (c.Id.Entry ?? "") : "") + "|" + (c.IsUpgraded ? 1 : 0) + "|" + cost + "|" + starCost + "|" + repCount + "|" + affName + "|" + enchName;
                if (!seenSymCards.Add(symCardKey)) continue;

                if (c.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyEnemy)
                {
                    if (cs.Enemies != null)
                    {
                        for (int ei = 0; ei < cs.Enemies.Count; ei++)
                        {
                            Creature enemy = cs.Enemies[ei];
                            if (enemy == null || !enemy.IsAlive || enemy.CurrentHp <= 0) continue;
                            if (LearnedValueStore.IsAdaptableReviving(enemy)) continue;
                            if (sim != null && LearnedValueStore.HasAdaptablePhaseRevive(enemy) && GetSimRemainingDirectHp(enemy, sim) <= 0) continue;
                            bool valid = true;
                            try { valid = c.IsValidTarget(enemy); } catch { }
                            if (!valid) continue;
                            double sc = LearnedValueStore.ScoreCombatCardPlay(cs, p2, c, enemy, sim);
                            if (sc <= -500.0) continue;
                            cands.Add(new NativePlannedAction
                            {
                                CardModel = c,
                                TargetCreature = enemy,
                                Action = new EngineAction { Kind = "play_card", Card = BattleTraceRecorder.FormatCard(c), Tgt = ei, Ord = ord }
                            });
                            // Keep score temporarily in Ord? Better: sort below using a parallel list or wrapper.
                        }
                    }
                }
                else
                {
                    double mpBonus;
                    Creature tgt = LearnedValueStore.SelectBestFriendlyTarget(cs, p2, c, out mpBonus);
                    bool valid = true;
                    try { valid = c.IsValidTarget(tgt); } catch { }
                    if (!valid) continue;
                    double sc = LearnedValueStore.ScoreCombatCardPlay(cs, p2, c, tgt, sim);
                    if (sc <= -500.0) continue;
                    cands.Add(new NativePlannedAction
                    {
                        CardModel = c,
                        TargetCreature = tgt,
                        Action = new EngineAction { Kind = "play_card", Card = BattleTraceRecorder.FormatCard(c), Tgt = -1, Ord = ord }
                    });
                }
            }
            return cands;
        }

        public static bool IsMobileSmoothCombatAiActive()
        {
            return !HeadlessClimbRuntime.IsHeadlessActive
                && FlowCoordinator.IsMobilePlatform()
                && !FlowCoordinator.IsHighPerformanceCombatAiEffective();
        }

        public static double EvaluateTerminalBeamScore(CombatState cs, Player actor, int startEnergy, BeamNode node)
        {
            if (node == null) return -9999.0;
            var rcTerm = LearnedValueStore.GetActiveBeamRootCache(cs);

            double simDamage = 0.0;
            int killCount = 0;
            double preventedIncoming = 0.0;
            double remainingIncoming = 0.0;
            // #5.168 Osty tanking physics: ONLY powered attack damage is redirected to the Osty body
            // (sts2.dll DieForYouPower.ModifyUnblockedDamageTarget). Constrict / Disintegration /
            // Thorns are Unpowered and land on the Necrobinder directly, so they are tracked apart.
            double poweredIncoming = 0.0;
            double unpoweredIncoming = 0.0;
            double deathBlastPending = 0.0;
            // #5.167: burning an Exhaust pure-energy card (PRODUCTION / SEEING_RED / TURBO) for
            // nothing must be strictly worse than holding it. Charge a decisive penalty when the
            // sequence leaves energy unspent OR the extra cards bought only trivial combat value.
            double wastedExhaustEnergyPenalty = 0.0;
            if (node.Sim != null && node.Sim.SimEnergyGainOnlyPlays > 0)
            {
                int wastedEnergy = Math.Max(0, node.Energy);
                double marginalCombatValue = node.TotalScore;
                if (wastedEnergy > 0 || marginalCombatValue < 25.0)
                {
                    wastedExhaustEnergyPenalty = node.Sim.SimEnergyGainOnlyPlays * 40.0 + wastedEnergy * 28.0;
                }
            }

            bool actorIntangible = (actor != null && actor.Creature != null && LearnedValueStore.HasPowerExact(actor.Creature, "INTANGIBLE_POWER", "IntangiblePower"))
                || (node.Sim != null && node.Sim.SimActorIntangible);
            int actorHardToKill = (actor != null && actor.Creature != null) ? LearnedValueStore.GetPowerAmountExact(actor.Creature, "HARD_TO_KILL_POWER", "HardToKillPower") : 0;
            int actorBuffer = ((actor != null && actor.Creature != null) ? LearnedValueStore.GetPowerAmountExact(actor.Creature, "BUFFER_POWER", "BufferPower") : 0)
                + (node.Sim != null ? node.Sim.SimActorBufferDelta : 0);
            int stunCount = 0;
            int totalSuckThreat = 0;
            double infestedSpawnPenalty = 0.0;
            double heistBonus = 0.0;
            bool infestedAliveOrSpawned = false;

            int livingPlayerCount178 = 0;
            if (rcTerm != null && rcTerm.LivingPlayerCount > 0)
            {
                livingPlayerCount178 = rcTerm.LivingPlayerCount;
            }
            else
            {
                if (cs != null && cs.Players != null)
                {
                    for (int lp = 0; lp < cs.Players.Count; lp++)
                        if (cs.Players[lp] != null && cs.Players[lp].Creature != null && cs.Players[lp].Creature.IsAlive) livingPlayerCount178++;
                }
                if (livingPlayerCount178 <= 0) livingPlayerCount178 = 1;
            }

            if (cs != null && cs.Enemies != null)
            {
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    Creature e = cs.Enemies[i];
                    if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                    int addedSimBlk = (node.Sim != null && node.Sim.SimEnemyAddedBlock.ContainsKey(e)) ? node.Sim.SimEnemyAddedBlock[e] : 0;
                    int rawHp = e.CurrentHp + Math.Max(0, e.Block + addedSimBlk)
                        + (node.Sim != null ? LearnedValueStore.GetSimSkittishBlock(e, node.Sim) : 0)
                        + (node.Sim != null ? LearnedValueStore.GetSimCrabRageBlock(e, node.Sim) : 0);
                    // #5.142: a HardenedShell body cannot lose more HP than its remaining per-turn
                    // budget, so a simulated "kill" of one is a rounding artefact, never a kill.
                    int shellRemTerm = LearnedValueStore.GetHardenedShellRemaining(e, node.Sim);
                    if (shellRemTerm >= 0 && shellRemTerm < 900 &&
                        (e.CurrentHp + (node.Sim != null ? LearnedValueStore.GetSimSkittishBlock(e, node.Sim) : 0)) > shellRemTerm)
                    {
                        rawHp = 4096;
                    }
                    int extraDmg = (node.Sim != null && node.Sim.SimExtraDamage.ContainsKey(e)) ? node.Sim.SimExtraDamage[e] : 0;
                    simDamage += Math.Min(rawHp, extraDmg);

                    double enemyInc = 0.0;
                    // #5.178: damage removed by Strength loss must be credited as real mitigation,
                    // on every hit and for every living player (co-op teammate included).
                    double strengthPreventedHere = 0.0;
                    bool existingWeak = LearnedValueStore.HasPowerEntry(e, "WEAK");
                    bool simWeak = node.Sim != null && node.Sim.SimAddedWeak.Contains(e) && !existingWeak;
                    int simStrGain = (node.Sim != null && node.Sim.SimEnemyStrengthDelta.ContainsKey(e)) ? node.Sim.SimEnemyStrengthDelta[e] : 0;
                    int simCrabStr = node.Sim != null ? LearnedValueStore.GetSimCrabRageStrength(e, node.Sim) : 0;
                    bool simShrunk = node.Sim != null && node.Sim.SimEnemyShrunk.Contains(e);
                    bool isStunned = node.Sim != null && node.Sim.SimEnemyStunned.Contains(e);
                    try
                    {
                        if (e.Monster != null && e.Monster.NextMove != null && e.Monster.NextMove.Intents != null)
                        {
                            foreach (var intent in e.Monster.NextMove.Intents)
                            {
                                if (intent is MegaCrit.Sts2.Core.MonsterMoves.Intents.AttackIntent)
                                {
                                    var ai = (MegaCrit.Sts2.Core.MonsterMoves.Intents.AttackIntent)intent;
                                    int hits = Math.Max(1, ai.Repeats);
                                    bool baseHasWeak = existingWeak && e.CombatState != null;
                                    bool ignoreBack, forceBack;
                                    Act2HiveSemantics.ResolveSimBackAttackFlags(cs, actor, e, node.Sim, out ignoreBack, out forceBack);
                                    double baseNoSimWeak = LearnedValueStore.ComputeEnemyAttackIntentDamageForActor(ai, actor, cs, e, false, true, ignoreBack, forceBack);
                                    int actorTainted178 = node.Sim != null ? Math.Max(0, node.Sim.SimActorTaintedAdded) : 0;
                                    double incBeforeStr178 = LearnedValueStore.ApplyCombatAttackIntentModifiers(
                                        baseNoSimWeak, hits, simCrabStr, simWeak, existingWeak, simShrunk, actorIntangible, actorHardToKill, baseHasWeak, actorTainted178);
                                    double incAfter = LearnedValueStore.ApplyCombatAttackIntentModifiers(
                                        baseNoSimWeak, hits, simCrabStr + simStrGain, simWeak, existingWeak, simShrunk, actorIntangible, actorHardToKill, baseHasWeak, actorTainted178);
                                    if (simStrGain < 0)
                                        strengthPreventedHere += Math.Max(0.0, incBeforeStr178 - incAfter) * livingPlayerCount178;
                                    enemyInc += incAfter;
                                }
                            }
                        }
                    }
                    catch { }

                    int totalDoom = LearnedValueStore.GetCreatureTotalDoom(e, node.Sim);
                    int totalPoison = LearnedValueStore.EstimatePoisonDamageNextTurn(e, node.Sim);
                    int remHpAfterDirect = rawHp - extraDmg;
                    bool isDotKill = (remHpAfterDirect > 0 && remHpAfterDirect <= (totalDoom + totalPoison));
                    if (remHpAfterDirect <= 0 || isDotKill)
                    {
                        // #5.140: an ILLUSION_POWER body (Fogmog's EyeWithTeeth) dies for one turn and
                        // comes back at full HP, so the sequence must not be rewarded for "killing" it
                        // and must not bank its incoming damage as prevented (it never attacks anyway).
                        if (LearnedValueStore.HasIllusionPower(e))
                        {
                            simDamage += 0.0;
                        }
                        else if (LearnedValueStore.IsDeathExplosionCarrier(e))
                        {
                            // #5.141: STEAM_ERUPTION_POWER keeps the encounter alive after its owner
                            // "dies" (ShouldStopCombatFromEnding == true): the giant is revived to
                            // 999,999,999 HP for one stun turn and then detonates for exactly its
                            // stack count against EVERY player. So a simulated kill is worth no
                            // kill credit and prevents nothing; the blast is charged against us.
                            deathBlastPending += Math.Max(0, LearnedValueStore.EstimateDeathExplosionDamage(e));
                        }
                        else if (LearnedValueStore.IsDeathSpawner(e))
                        {
                            // #5.143: SURPRISE_POWER (GremlinMerc) spawns a FatGremlin carrying the
                            // stolen gold plus a SneakyGremlin from AfterDeath. The body does stop
                            // attacking (so its incoming is genuinely prevented) but the encounter
                            // gains two fresh bodies, so it earns no kill credit.
                            preventedIncoming += enemyInc;
                            infestedAliveOrSpawned = true;
                        }
                        else if (LearnedValueStore.HasInfestedPower(e))
                        {
                            // #5.153: InfestedPower (PhrogParasite) keeps combat alive after death and
                            // spawns multiple Wrigglers, so combat does NOT clear and spawns threaten next turn.
                            preventedIncoming += enemyInc;
                            infestedAliveOrSpawned = true;
                            infestedSpawnPenalty += 22.0;
                            killCount++;
                        }
                        else
                        {
                            bool blocksDeathKill = false;
                            bool spawnsExtraBody = false;
                            double extraDeathScore = 0.0;
                            LearnedValueStore.EvaluatePowerDeathImpact(cs, e, node.Sim, out blocksDeathKill, out spawnsExtraBody, out extraDeathScore);
                            heistBonus += extraDeathScore;
                            if (!blocksDeathKill)
                            {
                                killCount++;
                            }
                            if (spawnsExtraBody)
                            {
                                infestedAliveOrSpawned = true;
                            }
                            preventedIncoming += enemyInc;
                            int heistGold = LearnedValueStore.GetHeistGoldAmount(e);
                            if (heistGold > 0) heistBonus += Math.Min(45.0, heistGold * 0.85);
                        }
                    }
                    else if (isStunned)
                    {
                        stunCount++;
                        preventedIncoming += enemyInc;
                    }
                    else
                    {
                        remainingIncoming += enemyInc;
                        poweredIncoming += enemyInc;
                        // #5.178: Strength-loss mitigation on a surviving attacker counts as blocked
                        // damage for us AND for a living teammate (multi-hit bosses scale linearly).
                        preventedIncoming += strengthPreventedHere;
                        if (enemyInc > 0.0)
                        {
                            int suckAmt = LearnedValueStore.GetSuckAmount(e);
                            if (suckAmt > 0) totalSuckThreat += suckAmt;
                        }
                    }
                }
            }
            else if (node.Sim != null)
            {
                foreach (var kv in node.Sim.SimExtraDamage)
                {
                    simDamage += kv.Value;
                }
            }

            // #5.164: cumulative Poison investment used to contribute ZERO terminal utility, so a
            // 6-damage Strike beat DeadlyPoison's 15 cumulative unblockable damage. Charge the real
            // marginal poison damage (Accelerant-aware, clamped by the target's remaining HP).
            double poisonTerminalValue = 0.0;
            if (node.Sim != null && node.Sim.SimPoisonAdded != null && cs != null && cs.Enemies != null)
            {
                for (int pi = 0; pi < cs.Enemies.Count; pi++)
                {
                    Creature pe = cs.Enemies[pi];
                    if (pe == null || !pe.IsAlive || pe.CurrentHp <= 0) continue;
                    int added;
                    if (!node.Sim.SimPoisonAdded.TryGetValue(pe, out added) || added <= 0) continue;
                    if (!LearnedValueStore.IsEnemyDebuffActiveAfterSim(cs, pe, node.Sim)) continue;
                    int basePoison = LearnedValueStore.GetPowerAmount(pe, "POISON");
                    int pExtra = node.Sim.SimExtraDamage.ContainsKey(pe) ? node.Sim.SimExtraDamage[pe] : 0;
                    int remainingHp = Math.Max(0, pe.CurrentHp - pExtra);
                    if (remainingHp <= 0) continue;
                    int totalPoison = Math.Max(0, basePoison) + added;
                    int cumWith = totalPoison * (totalPoison + 1) / 2;
                    int cumWithout = Math.Max(0, basePoison) * (Math.Max(0, basePoison) + 1) / 2;
                    int marginalCum = Math.Max(0, Math.Min(remainingHp, cumWith) - Math.Min(remainingHp, cumWithout));
                    int dmgWith = LearnedValueStore.EstimatePoisonDamageNextTurn(pe, node.Sim);
                    int savedPoisonAdded = added;
                    node.Sim.SimPoisonAdded[pe] = 0;
                    int dmgWithout;
                    try
                    {
                        dmgWithout = LearnedValueStore.EstimatePoisonDamageNextTurn(pe, node.Sim);
                    }
                    finally
                    {
                        node.Sim.SimPoisonAdded[pe] = savedPoisonAdded;
                    }
                    int marginalNext = Math.Max(0, Math.Min(remainingHp, dmgWith) - Math.Min(remainingHp, dmgWithout));
                    poisonTerminalValue += marginalCum * 0.70 + marginalNext * 0.85;
                }
            }

            bool doomBossRoom, doomEliteRoom;
            GetPotionRoomFlags(out doomBossRoom, out doomEliteRoom);
            double doomTerminalValue = ComputeNonLethalDoomTerminalValue(cs, node.Sim, doomBossRoom, doomEliteRoom);

            // #5.164 TheKinBoss: with permanent KinFollower adds alive, the leader cannot be
            // decapitated this turn. Reward sequences that actually remove follower attack/Strength
            // engines and discount raw chip damage banked on the high-HP KinPriest.
            double kinFocusTerminal = 0.0;
            if (cs != null && cs.Enemies != null)
            {
                int kinFollowersAlive = 0;
                bool kinPriestAlive = false;
                for (int ki = 0; ki < cs.Enemies.Count; ki++)
                {
                    Creature ke = cs.Enemies[ki];
                    if (ke == null || !ke.IsAlive || ke.CurrentHp <= 0) continue;
                    int kExtra = node.Sim != null && node.Sim.SimExtraDamage.ContainsKey(ke) ? node.Sim.SimExtraDamage[ke] : 0;
                    if (ke.CurrentHp + Math.Max(0, ke.Block) - kExtra > 0)
                    {
                        if (LearnedValueStore.IsKinPriest(ke)) kinPriestAlive = true;
                        if (LearnedValueStore.IsPermanentKinFollower(ke)) kinFollowersAlive++;
                    }
                    else if (LearnedValueStore.IsPermanentKinFollower(ke))
                    {
                        kinFocusTerminal += 65.0;
                        if (LearnedValueStore.IsEnemyAttacking(ke)) kinFocusTerminal += 15.0;
                    }
                }
                if (kinPriestAlive && kinFollowersAlive > 0)
                {
                    // Any damage that landed on the priest while adds still live is mostly wasted.
                    for (int ki = 0; ki < cs.Enemies.Count; ki++)
                    {
                        Creature ke = cs.Enemies[ki];
                        if (ke == null || !LearnedValueStore.IsKinPriest(ke)) continue;
                        int kExtra = node.Sim != null && node.Sim.SimExtraDamage.ContainsKey(ke) ? node.Sim.SimExtraDamage[ke] : 0;
                        kinFocusTerminal -= Math.Min(70.0, kExtra * 1.2);
                    }
                }
            }

            // =====================================================================================
            // Directive #5.171 Task 1C-1: end-of-turn Status damage from whatever is STILL in hand.
            //
            // SimPlayedCards / SimDiscardedCards / SimExhaustedCards are the exact cards the
            // simulated sequence consumed, so anything left over really is sitting in hand when the
            // turn ends:
            //   * BECKON  -> 6 UNBLOCKABLE HP loss (5 with Tungsten Rod) - handled after Block below
            //   * TOXIC / BURN / INFECTION / WITHER -> blockable damage that Block must buy down
            //
            // Because playing, discarding AND exhausting all remove the card from hand, the beam
            // automatically picks the cheapest cleanse: free discard (Survivor / HiddenDaggers /
            // TrueGrit / Purity) > 1 Energy play > eating the damage.
            // =====================================================================================
            int statusEndBlockable = 0;
            int statusEndHpLoss = 0;
            try
            {
                if (actor != null && actor.PlayerCombatState != null && actor.PlayerCombatState.Hand != null
                    && actor.PlayerCombatState.Hand.Cards != null)
                {
                    var tHand = actor.PlayerCombatState.Hand.Cards;
                    for (int i = 0; i < tHand.Count; i++)
                    {
                        CardModel hc = tHand[i];
                        if (hc == null) continue;
                        if (node.Sim != null)
                        {
                            if (node.Sim.SimPlayedCards.Contains(hc)) continue;
                            if (node.Sim.SimDiscardedCards.Contains(hc)) continue;
                            if (node.Sim.SimExhaustedCards.Contains(hc)) continue;
                        }
                        int hl = StatusCardSemanticRegistry.GetTurnEndHpLoss(hc, actor);
                        int dm = StatusCardSemanticRegistry.GetTurnEndBlockableDamage(hc, actor);
                        if (hl <= 0 && dm <= 0) continue;
                        statusEndHpLoss += hl;
                        statusEndBlockable += dm;
                    }
                }
            }
            catch { }
            if (node.Sim != null && node.Sim.SimAddedWitherCount > 0)
            {
                statusEndBlockable += node.Sim.SimAddedWitherCount * 3;
            }
            if (statusEndBlockable > 0)
            {
                remainingIncoming += statusEndBlockable;
                unpoweredIncoming += statusEndBlockable;   // never redirected to the Osty body
            }

            if (actorBuffer > 0 && remainingIncoming > 0.0)
            {
                double bufSave = Math.Min(remainingIncoming, actorBuffer * 10.0);
                remainingIncoming = Math.Max(0.0, remainingIncoming - bufSave);
                poweredIncoming = Math.Max(0.0, poweredIncoming - bufSave);
            }

            // #5.140 - ConstrictPower fires at the end of our own side turn with blockable damage and
            // no enemy intent attached, so it belongs in the terminal "incoming" that block buys down.
            if (actor != null && actor.Creature != null)
            {
                int constrictTerm = LearnedValueStore.GetConstrictAmount(actor.Creature);
                if (constrictTerm > 0) { remainingIncoming += constrictTerm; unpoweredIncoming += constrictTerm; }
                int disintTerm = LearnedValueStore.GetDisintegrationAmount(actor.Creature);
                if (disintTerm > 0) { remainingIncoming += disintTerm; unpoweredIncoming += disintTerm; }
            }

            // #5.145 & #5.236 SandpitPower terminal lethal check: ending turn with Sandpit == 1 and boss alive kills us
            double sandpitPenalty = 0.0;
            int sandpitTerm = LearnedValueStore.GetSandpitRemaining(cs, node.Sim, actor != null ? actor.Creature : null);
            if (sandpitTerm > 0 && sandpitTerm <= 1)
            {
                bool anyBossAlive = false;
                if (cs != null && cs.Enemies != null)
                {
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        Creature e = cs.Enemies[i];
                        if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                        int eDmg = (node.Sim != null && node.Sim.SimExtraDamage.ContainsKey(e)) ? node.Sim.SimExtraDamage[e] : 0;
                        if (e.CurrentHp + Math.Max(0, e.Block) - eDmg > 0) { anyBossAlive = true; break; }
                    }
                }
                if (anyBossAlive)
                {
                    sandpitPenalty = 15000.0;
                }
            }

            // #5.179 Task 2.2(13): player-side coverage powers.
            //   GuardedPower (护卫): every point of damage this body takes is halved.
            //   CoveredPower (掩护): the body sits behind a coverer, so incoming damage is TRANSFERRED
            //   away. Stacking Block on the covered body is therefore wasted, while the hit still costs
            //   the team - so it is charged at a reduced weight instead of simply vanishing.
            bool actorCovered179 = false;
            double coveredTeamLoss179 = 0.0;
            if (actor != null && actor.Creature != null)
            {
                if (LearnedValueStore.HasPowerExact(actor.Creature, "GUARDED_POWER", "GuardedPower"))
                {
                    poweredIncoming = Math.Ceiling(poweredIncoming * 0.5);
                    unpoweredIncoming = Math.Ceiling(unpoweredIncoming * 0.5);
                }
                Player coverMate179 = LearnedValueStore.FindTeammatePlayer(cs, actor);
                bool mateAlive179 = coverMate179 != null && coverMate179.Creature != null
                    && coverMate179.Creature.IsAlive && coverMate179.Creature.CurrentHp > 0;
                if (mateAlive179 && LearnedValueStore.HasPowerExact(actor.Creature, "COVERED_POWER", "CoveredPower"))
                {
                    actorCovered179 = true;
                    coveredTeamLoss179 = (poweredIncoming + unpoweredIncoming) * 0.45;
                    poweredIncoming = 0.0;
                    unpoweredIncoming = 0.0;
                }
            }
            int baseBlk = (actor != null && actor.Creature != null) ? actor.Creature.Block : 0;
            int totalBlk = baseBlk + (node.Sim != null ? node.Sim.SimActorBlock : 0);
            // Directive #5.170 Task 3B: end-of-turn Block grants (Orichalcum / Cloak Clasp) land
            // before the enemy turn and therefore still block THIS turn's incoming damage. Adding
            // them here is what makes "skip the 5-Block Defend, take Orichalcum's free 6" correct.
            int relicHandAtEnd = 0;
            int relicCardsPlayed = 0;
            int relicAttacksPlayed = 0;
            int relicSkillsPlayed = 0;
            int simCardsDelta = 0;
            int simAttacksDelta = 0;
            int simSkillsDelta = 0;
            try
            {
                relicCardsPlayed = node.Sim != null ? node.Sim.SimCardsPlayedThisTurn : 0;
                relicAttacksPlayed = node.Sim != null ? node.Sim.SimAttacksPlayedThisTurn : 0;
                relicSkillsPlayed = node.Sim != null ? node.Sim.SimSkillsPlayedThisTurn : 0;
                simCardsDelta = node.Sim != null ? Math.Max(0, node.Sim.SimCardsPlayedThisTurn - node.Sim.SimRootCardsPlayedThisTurn) : 0;
                simAttacksDelta = node.Sim != null ? Math.Max(0, node.Sim.SimAttacksPlayedThisTurn - node.Sim.SimRootAttacksPlayedThisTurn) : 0;
                simSkillsDelta = node.Sim != null ? Math.Max(0, node.Sim.SimSkillsPlayedThisTurn - node.Sim.SimRootSkillsPlayedThisTurn) : 0;
                int handNow = 0;
                if (actor != null && actor.PlayerCombatState != null && actor.PlayerCombatState.Hand != null
                    && actor.PlayerCombatState.Hand.Cards != null)
                {
                    handNow = actor.PlayerCombatState.Hand.Cards.Count;
                }
                relicHandAtEnd = Math.Max(0, handNow - simCardsDelta);
                int relicBlk = RelicSemanticRegistry.GetTurnEndBlockBonus(actor, totalBlk, relicHandAtEnd);
                if (relicBlk > 0) totalBlk += relicBlk;
            }
            catch { }
            int orbPassiveBlk = 0;
            double orbPassiveDmg = 0.0;
            double orbNextTurnVal = 0.0;
            if (node.Sim != null)
            {
                LearnedValueStore.ComputeEndOfTurnOrbPassives(actor, cs, node.Sim, out orbPassiveBlk, out orbPassiveDmg, out orbNextTurnVal);
                totalBlk += orbPassiveBlk;
                simDamage += orbPassiveDmg;
            }
            double blockedDamage = ComputeIncrementalBlockedDamage(remainingIncoming, baseBlk, totalBlk);
            double netHpLoss = Math.Max(0.0, remainingIncoming - totalBlk);
            // #5.166 THORNS_POWER fires on EVERY damage instance the sequence threw, and sts2 resolves
            // it (ValueProp 20, BeforeDamageReceived) BEFORE the enemy intents land. So the reflect is
            // paid out of the SAME Block pool the incoming damage would have used: Thorns first eats
            // Block, and only the overflow becomes real HP loss. The old model subtracted the reflect
            // as a flat 1.6-point term, which made a hopeless chip into Thorns look cheaper than
            // simply ending the turn.
            int thornsSelf = (node.Sim != null) ? Math.Max(0, node.Sim.SimThornsSelfDamage) : 0;
            int thornsAbsorbedByBlk = Math.Min(totalBlk, thornsSelf);
            int effectivePostThornsBlk = totalBlk - thornsAbsorbedByBlk;
            int thornsDirectHpLoss = Math.Max(0, thornsSelf - thornsAbsorbedByBlk);
            blockedDamage = ComputeIncrementalBlockedDamage(remainingIncoming, baseBlk, effectivePostThornsBlk);
            // #5.168 Osty tanking physics (verified sts2.dll DieForYouPower.ModifyUnblockedDamageTarget
            // + CreatureCmd.<Damage>d__13):
            //   1. powered enemy attack damage hits Player Block first;
            //   2. ALL remaining unblocked POWERED attack damage is taken by the Osty body;
            //   3. only OverkillDamage = Math.Max(0, unblockedAttack - ostyHp) hits the Necrobinder;
            //   4. Unpowered damage (Constrict / Disintegration / Thorns) NEVER redirects to Osty.
            double blockPool = Math.Max(0, effectivePostThornsBlk);
            double poweredUsedByBlk = Math.Min(poweredIncoming, blockPool);
            blockPool -= poweredUsedByBlk;
            double unpoweredUsedByBlk = Math.Min(unpoweredIncoming, blockPool);
            double unblockedPowered = Math.Max(0.0, poweredIncoming - poweredUsedByBlk);
            double unblockedUnpowered = Math.Max(0.0, unpoweredIncoming - unpoweredUsedByBlk);
            int simOstyHpNow = (node.Sim != null && node.Sim.SimOstyAlive) ? Math.Max(0, node.Sim.SimOstyHp) : 0;
            int ostyAbsorbed = (int)Math.Min(unblockedPowered, (double)simOstyHpNow);
            int postAttackOstyHp = Math.Max(0, simOstyHpNow - ostyAbsorbed);
            netHpLoss = Math.Max(0.0, unblockedPowered - ostyAbsorbed) + unblockedUnpowered + thornsDirectHpLoss;
            int actorHp = (actor != null && actor.Creature != null) ? actor.Creature.CurrentHp : 50;
            int actorMaxHp = (actor != null && actor.Creature != null) ? Math.Max(1, actor.Creature.MaxHp) : 50;
            double hpRatio = (double)actorHp / actorMaxHp;
            // #5.178: Defect / Silent / Necrobinder / Watcher have NO post-combat heal, so a real HP
            // loss is far more expensive than Ironclad's BurningBlood 6 / BlackBlood 12 budget.
            double blockWeight = (hpRatio < 0.60 || remainingIncoming >= actorHp * 0.35) ? 3.15 : 2.35;
            double hpLossWeight = (hpRatio < 0.40) ? 5.2 : (hpRatio < 0.60 ? 4.2 : 3.15);
            // A covered body cannot convert Block into survival: the hit is redirected, so Blocking
            // here is wasted. Halve the Block credit so the actor prefers to spend the turn on
            // offence / support instead of stacking armour behind someone else.
            if (actorCovered179) blockWeight *= 0.5;

            // #5.141 - the pending STEAM_ERUPTION_POWER blast is a real, blockable hit that lands on
            // EVERY player one boss turn later, so it belongs in the incoming the sequence has to
            // survive. If the armed sequence still cannot eat it, the whole line is a suicide bomb.
            // #5.168: it is NOT redirected to the Osty body (unpowered area blast).
            double blastPenalty = sandpitPenalty;
            if (deathBlastPending > 0.0)
            {
                remainingIncoming += deathBlastPending;
                unpoweredIncoming += deathBlastPending;
                blockPool = Math.Max(0, effectivePostThornsBlk);
                poweredUsedByBlk = Math.Min(poweredIncoming, blockPool);
                blockPool -= poweredUsedByBlk;
                unpoweredUsedByBlk = Math.Min(unpoweredIncoming, blockPool);
                unblockedPowered = Math.Max(0.0, poweredIncoming - poweredUsedByBlk);
                unblockedUnpowered = Math.Max(0.0, unpoweredIncoming - unpoweredUsedByBlk);
                ostyAbsorbed = (int)Math.Min(unblockedPowered, (double)simOstyHpNow);
                postAttackOstyHp = Math.Max(0, simOstyHpNow - ostyAbsorbed);
                netHpLoss = Math.Max(0.0, unblockedPowered - ostyAbsorbed) + unblockedUnpowered + thornsDirectHpLoss;
                double hpAfter = actorHp - netHpLoss;
                if (hpAfter <= 0.0) blastPenalty = 150.0 + (-hpAfter) * 4.0;
                else if (deathBlastPending >= actorHp + baseBlk) blastPenalty = 65.0;
            }

            // #5.179 Task 2.2(13): damage that a coverer took INSTEAD of us is still team HP burned.
            // Charge it at 45% so it outweighs "do nothing" but never competes with real self-harm.
            if (coveredTeamLoss179 > 0.0) netHpLoss += coveredTeamLoss179;

            // Directive #5.171: BECKON's 6 (Tungsten Rod: 5) is UNBLOCKABLE HP LOSS, so it bypasses
            // Block, Diffuse/Osty redirection and Buffer entirely. Added after the Block maths (and
            // after the death-blast recompute, which overwrites netHpLoss) so the only thing that            // clears it is actually removing the card from hand.
            if (statusEndHpLoss > 0) netHpLoss += statusEndHpLoss;

            // #5.142 - a ShriekPower proc (TerrorEel) is worth real tempo: sts2.dll stuns the eel and
            // queues TERROR (a pure Vulnerable-99 debuff), so the sequence buys one skipped attack and
            // one no-damage turn. Bank that as prevented damage rather than as raw score.
            double shriekSaved = 0.0;
            if (node.Sim != null && node.Sim.SimShriekStunned.Count > 0)
            {
                foreach (var stunned in node.Sim.SimShriekStunned)
                {
                    if (stunned == null || !stunned.IsAlive || stunned.CurrentHp <= 0) continue;
                    shriekSaved += 18.0;
                }
            }

            // #5.143 RAVENOUS_POWER: each surviving CorpseSlug that watched a packmate die gains
            // +Amount Strength permanently. It also skips its NEXT turn (CreatureCmd.Stun), which
            // cancels roughly one attack, so the charge is deliberately small rather than a full
            // "two future swings at +4" model.
            double ravenousTerm = 0.0;
            if (node.Sim != null && node.Sim.SimRavenousBuffed.Count > 0)
            {
                if (HeadlessClimbRuntime.IsHeadlessActive && cs != null && cs.Enemies != null)
                {
                    for (int ri = 0; ri < cs.Enemies.Count; ri++)
                    {
                        Creature fed = cs.Enemies[ri];
                        if (fed == null || !fed.IsAlive || fed.CurrentHp <= 0) continue;
                        if (!node.Sim.SimRavenousBuffed.Contains(fed)) continue;
                        ravenousTerm += 6.0 + 1.5 * LearnedValueStore.GetRavenousAmount(fed);
                    }
                }
                else
                {
                    foreach (var fed in node.Sim.SimRavenousBuffed)
                    {
                        if (fed == null || !fed.IsAlive || fed.CurrentHp <= 0) continue;
                        ravenousTerm += 6.0 + 1.5 * LearnedValueStore.GetRavenousAmount(fed);
                    }
                }
            }

            double foolTermBonus = 0.0;
            if (node.Sim != null && node.Sim.SimFoolActive)
            {
                if (node.Sim.SimArrowsReady > 0 && !node.Sim.SimArrowsDestroyed) foolTermBonus += 4.0;
                if (node.Sim.SimStretchDelta > 0 && !node.Sim.SimConsumedStretch) foolTermBonus += Math.Min(12.0, node.Sim.SimStretchDelta * 0.45);
                foolTermBonus += node.Sim.SimJoyInHand * 4.0;
            }
            if (actor != null && actor.Creature != null && node.Sim != null)
            {
                int tuneAmt = LearnedValueStore.GetPowerAmountExact(actor.Creature, "TUNE_POWER", "TunePower");
                if (tuneAmt > 0 && node.Sim.SimPlayedKiThisTurn == 0)
                {
                    foolTermBonus -= Math.Min(30.0, tuneAmt * 12.0);
                }
            }

            // #5.139: next-turn investment is only worth anything if the team survives this turn and
            // the fight is still running. If the sequence already clears the board it is pure waste.
            bool boardCleared = false;
            bool hasScalingThreat = false;
            if (cs != null && cs.Enemies != null)
            {
                int alive = 0;
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    Creature e = cs.Enemies[i];
                    if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                    int raw = e.CurrentHp + Math.Max(0, e.Block)
                        + (node.Sim != null ? LearnedValueStore.GetSimSkittishBlock(e, node.Sim) : 0);
                    int shellRemBoard = LearnedValueStore.GetHardenedShellRemaining(e, node.Sim);
                    if (shellRemBoard >= 0 && shellRemBoard < 900 && e.CurrentHp > shellRemBoard)
                    {
                        alive++;
                        if (LearnedValueStore.GetPowerAmountExact(e, "RITUAL_POWER", "RitualPower") > 0
                            || LearnedValueStore.GetPowerAmountExact(e, "TERRITORIAL_POWER", "TerritorialPower") > 0
                            // #5.179 Task 2.2(5)(7)(8)(11): Rampart / Dampen / Nemesis / HighVoltage
                            // all hand the board value every turn they stay alive.
                            || LearnedValueStore.IsPriorityFocusPower(e))
                        {
                            hasScalingThreat = true;
                        }
                        continue;   // #5.142: the shell budget keeps it alive this turn
                    }
                    int extra = (node.Sim != null && node.Sim.SimExtraDamage.ContainsKey(e)) ? node.Sim.SimExtraDamage[e] : 0;
                    int td = LearnedValueStore.GetCreatureTotalDoom(e, node.Sim);
                    int tp = LearnedValueStore.EstimatePoisonDamageNextTurn(e, node.Sim);
                    bool remAlive = (raw - extra > 0 && !(td + tp > 0 && (raw - extra) <= (td + tp)));
                    if (!remAlive)
                    {
                        bool bdk = false;
                        bool seb = false;
                        double eds = 0.0;
                        LearnedValueStore.EvaluatePowerDeathImpact(cs, e, node.Sim, out bdk, out seb, out eds);
                        if (bdk || seb) remAlive = true;
                    }
                    if (remAlive)
                    {
                        alive++;
                        if (LearnedValueStore.GetPowerAmountExact(e, "RITUAL_POWER", "RitualPower") > 0
                            || LearnedValueStore.GetPowerAmountExact(e, "TERRITORIAL_POWER", "TerritorialPower") > 0
                            // #5.179 Task 2.2(5)(7)(8)(11): Rampart / Dampen / Nemesis / HighVoltage
                            // all hand the board value every turn they stay alive.
                            || LearnedValueStore.IsPriorityFocusPower(e))
                        {
                            hasScalingThreat = true;
                        }
                    }
                }
                boardCleared = (alive == 0) && !infestedAliveOrSpawned;
            }
            if (boardCleared)
            {
                netHpLoss = 0.0;
            }

            // #5.166: when the sequence neither clears the board nor kills anything, chipping a
            // Thorned body is a pure net-HP trade — the reflect ate Block the incoming attack needed
            // (or HP outright) and bought no progress. Charge the full HP loss (already inside
            // netHpLoss) PLUS an explicit trade penalty so EndTurn strictly wins.
            double thornsTradePenalty = 0.0;
            if (!boardCleared && killCount == 0 && thornsSelf > 0)
            {
                double damageOnReflectCarriers = 0.0;
                if (node.Sim != null && cs != null && cs.Enemies != null)
                {
                    for (int ti = 0; ti < cs.Enemies.Count; ti++)
                    {
                        Creature te = cs.Enemies[ti];
                        if (te == null) continue;
                        if (LearnedValueStore.GetThornsAmount(te) <= 0 && LearnedValueStore.GetFlameBarrierAmount(te) <= 0) continue;
                        if (node.Sim.SimExtraDamage.ContainsKey(te)) damageOnReflectCarriers += node.Sim.SimExtraDamage[te];
                    }
                }
                bool reflectBurnedNeededBlock = remainingIncoming > effectivePostThornsBlk && thornsAbsorbedByBlk > 0;
                if (thornsDirectHpLoss > 0 || reflectBurnedNeededBlock)
                {
                    double neededCompensation = Math.Max(6.0, (thornsDirectHpLoss + thornsAbsorbedByBlk) * 2.5);
                    if (damageOnReflectCarriers < neededCompensation)
                    {
                        double shortfall = neededCompensation - damageOnReflectCarriers;
                        thornsTradePenalty = 45.0 + netHpLoss * 4.0 + shortfall * 2.0;
                    }
                }
            }
            // ==================================================================================
            // #5.179 Task 2.2(1)(2): PaperCuts / PainfulStabs only punish UNBLOCKED hits, so they
            // are charged per unblocked segment (bounded by the board's real attack-hit count).
            //   PaperCutsPower (ScrollOfBiting): every unblocked hit permanently deletes `Amount`
            //     Max HP. That is unrecoverable, so it is priced ABOVE almost any chip damage:
            //     +45 per pierced segment plus a flat penalty per stack.
            //   PainfulStabsPower (TestSubject): every unblocked hit shuffles a `Wound` into the
            //     discard pile: +14 per pierced segment.
            // Both terms exist only when netHpLoss > 0, i.e. the line actually broke through.
            // ==================================================================================
            double paperCutsPenalty179 = 0.0;
            double painfulStabsPenalty179 = 0.0;
            double dummyRushBonus179 = 0.0;
            if (cs != null && cs.Enemies != null && !boardCleared)
            {
                bool useStaticEnemyCache179 = (rcTerm != null && rcTerm.HasEnemyStaticFlags);
                if (!useStaticEnemyCache179 || rcTerm.HasAnyPaperCutsOrStabsOrDummy)
                {
                    int hitsOnBoard179 = Math.Max(1, (rcTerm != null && rcTerm.HasIncomingPoweredAttackHits)
                        ? rcTerm.IncomingPoweredAttackHits
                        : LearnedValueStore.CountIncomingPoweredAttackHits(cs));
                    for (int pe179 = 0; pe179 < cs.Enemies.Count; pe179++)
                    {
                        Creature pe = cs.Enemies[pe179];
                        if (pe == null || !pe.IsAlive || pe.CurrentHp <= 0) continue;
                        int dummy179 = 0;
                        int paperAmt = 0;
                        int stabsAmt = 0;
                        if (useStaticEnemyCache179)
                        {
                            if (rcTerm.EnemyDummyTimeLimitMap != null) rcTerm.EnemyDummyTimeLimitMap.TryGetValue(pe, out dummy179);
                            if (rcTerm.EnemyPaperCutsMap != null) rcTerm.EnemyPaperCutsMap.TryGetValue(pe, out paperAmt);
                            if (rcTerm.EnemyPainfulStabsMap != null) rcTerm.EnemyPainfulStabsMap.TryGetValue(pe, out stabsAmt);
                        }
                        else
                        {
                            dummy179 = LearnedValueStore.GetPowerAmountExact(pe, "BATTLEWORN_DUMMY_TIME_LIMIT_POWER", "BattlewornDummyTimeLimitPower");
                            if (LearnedValueStore.IsEnemyAttacking(pe))
                            {
                                paperAmt = LearnedValueStore.GetPowerAmountExact(pe, "PAPER_CUTS_POWER", "PaperCutsPower");
                                stabsAmt = LearnedValueStore.GetPowerAmountExact(pe, "PAINFUL_STABS_POWER", "PainfulStabsPower");
                            }
                        }
                        if (dummy179 > 0 && dummy179 <= 2)
                        {
                            // #5.179 Task 2.2(12): the timed dummy ESCAPES and the reward is lost, so any
                            // damage that can still land this turn is worth far more than usual.
                            dummyRushBonus179 += 40.0 + (3 - dummy179) * 18.0;
                        }
                        if (paperAmt > 0 && netHpLoss > 0.0)
                        {
                            int segs = Math.Max(1, Math.Min(hitsOnBoard179, (int)Math.Ceiling(unblockedPowered + unblockedUnpowered)));
                            paperCutsPenalty179 += 45.0 * segs + paperAmt * 6.0;
                        }
                        if (stabsAmt > 0 && netHpLoss > 0.0)
                        {
                            int segs = Math.Max(1, Math.Min(hitsOnBoard179, (int)Math.Ceiling(unblockedPowered + unblockedUnpowered)));
                            painfulStabsPenalty179 += 14.0 * segs + stabsAmt * 2.0;
                        }
                    }
                }
            }

            int selfLoss = (node.Sim != null) ? node.Sim.SimSelfHpLossFromCards : 0;
            if (selfLoss > 0 && actorHp - selfLoss <= 0)
            {
                // Directive #5.159: Lethal self-damage from Corrupted / Strangle drops actor HP <= 0 during turn
                return -25000.0;
            }
            int effectiveHp = Math.Max(1, actorHp - selfLoss);
            double lethalIncomingPenalty = (!boardCleared && (netHpLoss >= effectiveHp || (netHpLoss + selfLoss) >= actorHp)) ? (120.0 + (netHpLoss + selfLoss - actorHp + 1.0) * 6.0) : 0.0;
            double simDamageWeight = boardCleared ? 1.85 : (hasScalingThreat ? 1.65 : 1.22);
            double vulnSetupBonus = 0.0;
            double weakSetupBonus5216 = 0.0;
            if (!boardCleared && cs != null && cs.Enemies != null && node.Sim != null)
            {
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    Creature e = cs.Enemies[i];
                    if (!LearnedValueStore.IsEnemyDebuffActiveAfterSim(cs, e, node.Sim)) continue;
                    if (node.Sim.SimAddedVulnerable.Contains(e)) vulnSetupBonus += 6.0;
                    if (node.Sim.SimAddedWeak.Contains(e))
                    {
                        weakSetupBonus5216 += ComputeWeakTargetScoreForEnemy(cs, e, node.Steps);
                    }
                }
            }
            double suckPenalty = (totalSuckThreat > 0 && remainingIncoming > totalBlk) ? (totalSuckThreat * 22.0) : 0.0;
            double investTerm = LearnedValueStore.NextTurnInvestValue(node.Sim, boardCleared, remainingIncoming >= actorHp) + orbNextTurnVal;

            double slyTermBonus = 0.0;
            if (node.Sim != null)
            {
                slyTermBonus = node.Sim.SimSlyDrawValue + node.Sim.SimSlyThornsGain * 2.5 + node.Sim.SimSlyDexGain * 6.0 + node.Sim.SimSlySneakyGain * 8.0;
            }

            // =====================================================================================
            // Directive #5.171 Task 2: SimShivsCreatedThisTurn was WRITTEN and never READ, so
            // HIDDEN_DAGGERS / BLADE_DANCE / CLOAK_AND_DAGGER / UP_MY_SLEEVE / STORM_OF_STEEL were
            // scored as if the Shivs did not exist. Credit the ones the sequence never got to play,
            // at real Shiv damage (4 / 6 upgraded + Accuracy + Strength), bounded by the 10-card
            // hand cap so a hand-flooding line cannot farm phantom damage.
            // =====================================================================================
            double shivTermBonus = 0.0;
            if (node.Sim != null && node.Sim.SimShivsCreatedThisTurn > 0)
            {
                int unplayedShivs = Math.Max(0, node.Sim.SimShivsCreatedThisTurn - node.Sim.SimShivsPlayedThisTurn);
                int handAtEndForShivs = 0;
                try
                {
                    if (actor != null && actor.PlayerCombatState != null && actor.PlayerCombatState.Hand != null
                        && actor.PlayerCombatState.Hand.Cards != null)
                        handAtEndForShivs = Math.Max(0, actor.PlayerCombatState.Hand.Cards.Count - simCardsDelta);
                }
                catch { }
                int shivRoom = Math.Max(0, 10 - handAtEndForShivs);
                int creditedShivs = Math.Min(unplayedShivs, shivRoom);
                if (creditedShivs > 0)
                {
                    int shivAcc = node.Sim.SimAccuracyAmount;
                    int shivStr = node.Sim.SimStrengthDelta;
                    int shivPb = node.Sim.SimShivsPlayedThisTurn == 0 ? node.Sim.SimPhantomBladesAmount : 0;
                    int shivAi = node.Sim.SimAfterimageAmount;
                    int shivEnv = node.Sim.SimEnvenomAmount;
                    try
                    {
                        if (actor != null && actor.Creature != null)
                        {
                            shivAcc = Math.Max(shivAcc, LearnedValueStore.GetPowerAmount(actor.Creature, "ACCURACY"));
                            shivStr += LearnedValueStore.GetPowerAmount(actor.Creature, "STRENGTH");
                            if (node.Sim.SimShivsPlayedThisTurn == 0)
                                shivPb = Math.Max(shivPb, LearnedValueStore.GetPowerAmount(actor.Creature, "PHANTOM_BLADES"));
                            shivAi = Math.Max(shivAi, LearnedValueStore.GetPowerAmount(actor.Creature, "AFTERIMAGE"));
                            shivEnv = Math.Max(shivEnv, LearnedValueStore.GetPowerAmount(actor.Creature, "ENVENOM"));
                        }
                    }
                    catch { }
                    double shivWeight = Math.Max(1.25, simDamageWeight);
                    double shivPer = 4.0 + shivAcc + Math.Max(0, shivStr);
                    shivTermBonus = creditedShivs * (shivPer * shivWeight + 1.5)
                        + shivPb * shivWeight
                        + creditedShivs * (shivAi * 2.0 + shivEnv * 2.5);
                }
            }

            // Directive #5.171 Task 2: charge every useful card the sequence had to sacrifice. This
            // is what makes "play the playables first, then dump HIDDEN_DAGGERS / SURVIVOR / TRUE_GRIT
            // with 0-1 cards left" strictly better than discarding two live cards for the same payoff.
            double collateralTerm = 0.0;
            if (node.Sim != null && node.Sim.SimCollateralLossValue > 0.0)
            {
                collateralTerm = node.Sim.SimCollateralLossValue * 2.2;
            }
            double ostyTermBonus = 0.0;
            double ostyTankTerm = 0.0;
            if (simOstyHpNow > 0)
            {
                // #5.168: Osty HP eaten by a powered attack is damage prevented from the Necrobinder's
                // own body, so it is credited exactly like an equal amount of Block - otherwise a
                // Bodyguard (Summon 5) would lose to a Defend (Block 5) even though both reduce
                // netHpLoss by 5. Only HP gained THIS turn is credited, so an idle turn cannot farm
                // points off a pre-existing Osty body.
                int ostyBaseHp = LearnedValueStore.GetActorOstyHp(actor, null);
                int ostyGainedHp = Math.Max(0, simOstyHpNow - ostyBaseHp);
                if (ostyAbsorbed > 0 && ostyGainedHp > 0)
                {
                    ostyTankTerm = Math.Min(ostyAbsorbed, ostyGainedHp) * blockWeight;
                }
                // #5.168: every surviving Osty HP persists into future turns AND scales Unleash /
                // Protector / Sacrifice / NecroMastery, so it is banked as a real asset - not merely
                // as "extra block that expires tonight" the way a Defend is.
                ostyTermBonus = postAttackOstyHp * 1.15 + 6.0;
                if (postAttackOstyHp > 0)
                {
                    if (HandHasPlayableCardId(actor, "UNLEASH", node.Sim)) ostyTermBonus += postAttackOstyHp * 0.9;
                    if (HandOrDeckHasCardId(actor, "PROTECTOR") || HandOrDeckHasCardId(actor, "SACRIFICE"))
                        ostyTermBonus += postAttackOstyHp * 0.35;
                }
                if (ostyAbsorbed > 0)
                {
                    ostyTermBonus += 8.0;
                    if (HandOrDeckHasCardId(actor, "NECRO_MASTERY"))
                        ostyTermBonus += Math.Min(60.0, ostyAbsorbed * 2.5);
                }
            }
            // #5.164 Silent setup powers pay off only when later cards actually cash them in.
            double silentSetupTerm = 0.0;
            if (node.Sim != null)
            {
                silentSetupTerm += node.Sim.SimConcoctPower * 3.0;
                if (node.Sim.SimShadowmeld) silentSetupTerm += 6.0;
                if (HeadlessClimbRuntime.IsHeadlessActive && cs != null && cs.Enemies != null)
                {
                    for (int fi = 0; fi < cs.Enemies.Count; fi++)
                    {
                        Creature fkEnemy = cs.Enemies[fi];
                        if (fkEnemy == null) continue;
                        int fkVal;
                        if (node.Sim.SimAddedFlanking.TryGetValue(fkEnemy, out fkVal))
                        {
                            silentSetupTerm += Math.Max(0, fkVal) * 9.0;
                        }
                    }
                }
                else
                {
                    foreach (var kv in node.Sim.SimAddedFlanking) silentSetupTerm += Math.Max(0, kv.Value) * 9.0;
                }
            }
            double allySupportTerm = (node.Sim != null) ? node.Sim.SimAllySupportValue : 0.0;
            int simSingleAllyBlkTotal = 0;
            if (node.Sim != null && node.Sim.HasSimAllyAddedBlock)
            {
                foreach (var abKv in node.Sim.SimAllyAddedBlock) simSingleAllyBlkTotal += Math.Max(0, abKv.Value);
            }
            if (node.Sim != null && (node.Sim.SimTeamBlockGained > 0 || simSingleAllyBlkTotal > 0))
            {
                allySupportTerm += (node.Sim.SimTeamBlockGained + simSingleAllyBlkTotal) * 1.45;
                if (!boardCleared && cs != null && cs.Players != null && cs.Players.Count > 1)
                {
                    CombatCrossAttnReranker5_226.CoopTeamSnapshot preSnap;
                    CombatCrossAttnReranker5_226.CoopTeamSnapshot postSnap;
                    if (rcTerm != null && rcTerm.HasPreSnap && object.ReferenceEquals(rcTerm.ActorRef, actor))
                    {
                        preSnap = rcTerm.PreSnap;
                    }
                    else
                    {
                        CombatCrossAttnReranker5_226.ExtractCoopTeamSnapshot(cs, actor, null, false, out preSnap);
                    }
                    CombatCrossAttnReranker5_226.ExtractCoopTeamSnapshot(cs, actor, node.Sim, false, out postSnap);
                    double preventedMate = Math.Max(0.0, preSnap.AllyMaxNetIncoming - postSnap.AllyMaxNetIncoming);
                    if (preventedMate > 0.0) allySupportTerm += preventedMate * 2.2;
                    if (preSnap.AllyLethalThreatAny && !postSnap.AllyLethalThreatAny) allySupportTerm += 65.0;
                }
            }
            double queenEnragePenalty = 0.0;
            if ((rcTerm == null || rcTerm.HasQueenEnemy) && node.Sim != null && node.Sim.SimQueenEnragedByAmalgam && !boardCleared && cs != null && cs.Enemies != null)
            {
                for (int qi = 0; qi < cs.Enemies.Count; qi++)
                {
                    Creature qe = cs.Enemies[qi];
                    if (IsQueenCreature5180(qe) && GetSimRemainingDirectHp(qe, node.Sim) > 0)
                    {
                        queenEnragePenalty = 48.0;
                        break;
                    }
                }
            }
            // #5.169 potion tempo + conservation. Card draw / generated free cards / an extra turn
            // are real tempo, while SimPotionOpportunityCost is what the belt slot is worth — the
            // net is what makes a normal-fight chip potion strictly worse than a card-only line.
            double potionTempoTerm = 0.0;
            double potionCostTerm = 0.0;
            if (node.Sim != null)
            {
                potionTempoTerm += node.Sim.SimCardDrawValue * 3.2 + node.Sim.SimFreeCardTotal * 1.5;
                if (node.Sim.SimExtraTurn) potionTempoTerm += 80.0;
                potionCostTerm = node.Sim.SimPotionOpportunityCost;
                if (node.Sim.SimPotionsUsedCount > 0 && !ObserverMode.IsObserverOnlyActive()
                    && cs != null && cs.Players != null && cs.Players.Count >= 2)
                {
                    if (node.Sim.SimMetaMaxHpGain > 0)
                    {
                        potionTempoTerm += node.Sim.SimMetaMaxHpGain * 5.0;
                    }
                    var ctPotSnap = rcTerm != null ? rcTerm.CrossTurnSnap : null;
                    bool isPotBoss = (ctPotSnap != null && ctPotSnap.IsBoss);
                    int potActIdx = (ctPotSnap != null) ? Math.Max(0, ctPotSnap.EstimatedAct - 1) : 0;
                    if (!isPotBoss)
                    {
                        bool pb, pe;
                        GetPotionRoomFlags(out pb, out pe);
                        isPotBoss = pb;
                    }
                    if (isPotBoss)
                    {
                        bool isAct3FirstOfDoubleBoss = false;
                        try
                        {
                            var rsPotTerm = MegaCrit.Sts2.Core.Runs.RunManager.Instance != null
                                ? MegaCrit.Sts2.Core.Runs.RunManager.Instance.DebugOnlyGetState() : null;
                            isAct3FirstOfDoubleBoss = PotionRoomPolicy5_190.IsAct3FirstOfDoubleBoss(rsPotTerm);
                        }
                        catch { isAct3FirstOfDoubleBoss = false; }
                        if (potActIdx >= 2 && !isAct3FirstOfDoubleBoss)
                            potionCostTerm = 0.0;
                        double pTeamHpSum = 0.0;
                        int pTeamCnt = 0;
                        for (int pti = 0; pti < cs.Players.Count; pti++)
                        {
                            Player ptp = cs.Players[pti];
                            if (ptp == null || ptp.Creature == null || !ptp.Creature.IsAlive || ptp.Creature.CurrentHp <= 0) continue;
                            pTeamHpSum += (double)ptp.Creature.CurrentHp / (double)Math.Max(1, ptp.Creature.MaxHp);
                            pTeamCnt++;
                        }
                        double pTeamAvgHp = pTeamCnt > 0 ? (pTeamHpSum / pTeamCnt) : 1.0;
                        double pBossCur = 0.0;
                        double pBossMax = 0.0;
                        if (cs.Enemies != null)
                        {
                            for (int pei = 0; pei < cs.Enemies.Count; pei++)
                            {
                                Creature pbe = cs.Enemies[pei];
                                if (pbe == null || !pbe.IsAlive || pbe.CurrentHp <= 0) continue;
                                pBossCur += pbe.CurrentHp;
                                pBossMax += Math.Max(1, pbe.MaxHp);
                            }
                        }
                        double pBossRatio = pBossMax > 0.0 ? (pBossCur / pBossMax) : 1.0;
                        potionTempoTerm += PotionRoomPolicy5_190.ComputeBossPotionTerminalBonusPure(
                            cs.Players.Count,
                            false,
                            isPotBoss,
                            potActIdx,
                            cs.RoundNumber,
                            node.Sim.SimPotionsUsedCount,
                            pTeamAvgHp,
                            pBossRatio,
                            netHpLoss,
                            effectiveHp,
                            lethalIncomingPenalty,
                            isAct3FirstOfDoubleBoss);
                    }
                }
            }
            double totalScoreWeight = LearnedValueStore.UseSearchTreeDominantCombat ? 0.15 : 0.25;
            bool isSuicidalGambit = false;
            double powerTurnEndAdj = LearnedValueStore.EvaluatePowerTurnEndAdjustment(cs, actor, remainingIncoming, totalBlk, node.Sim, out isSuicidalGambit);

            // #5.178 - sustain-aware HP conservation. HP inside a real post-combat heal budget is
            // nearly free; beyond it, a big single-turn bleed must never lose to raw damage score.
            double sustainBudget178 = 0.0;
            try
            {
                if (actor != null)
                {
                    if (rcTerm != null && rcTerm.HasActorRelicFlags && object.ReferenceEquals(rcTerm.ActorRef, actor))
                    {
                        if (rcTerm.ActorHasBlackBlood) sustainBudget178 += 12.0;
                        else if (rcTerm.ActorHasBurningBlood) sustainBudget178 += 6.0;
                        if (rcTerm.ActorHasBloodVial) sustainBudget178 += 2.0;
                        if (rcTerm.ActorHasBathTowel) sustainBudget178 += 8.0;
                    }
                    else
                    {
                        if (LearnedValueStore.HasRelicExact(actor, "BLACK_BLOOD", "BlackBlood")) sustainBudget178 += 12.0;
                        else if (LearnedValueStore.HasRelicExact(actor, "BURNING_BLOOD", "BurningBlood")) sustainBudget178 += 6.0;
                        if (LearnedValueStore.HasRelicExact(actor, "BLOOD_VIAL", "BloodVial")) sustainBudget178 += 2.0;
                        if (LearnedValueStore.HasRelicExact(actor, "BATH_TOWEL", "BathTowel")) sustainBudget178 += 8.0;
                    }
                }
            }
            catch (Exception exSus1)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Terminal] sustainBudget178 probe failed: " + exSus1.Message);
            }
            double excessHpLossPenalty178 = 0.0;
            bool corePowerOpened178 = node.Sim != null && node.Sim.SimPowerInvestmentValue >= 60.0;
            if (netHpLoss > sustainBudget178 && netHpLoss >= 10.0
                && !boardCleared && !corePowerOpened178 && !isSuicidalGambit)
            {
                excessHpLossPenalty178 = (netHpLoss - 8.0) * 1.4;
            }
            // A 3-cost SUNDER that cannot kill but burns all Energy while eating >= 8 real HP is
            // strictly worse than Block + Frost draw, unless this is a genuine last stand.
            if (node.Sim != null && node.Sim.SimSunderPlayed && !node.Sim.SimSunderLethal
                && !boardCleared && !isSuicidalGambit && node.Energy <= 0
                && netHpLoss >= 8.0 && node.Sim.SimActorBlock <= 0)
            {
                excessHpLossPenalty178 += (netHpLoss - 6.0) * 2.2;
            }

            // Directive #5.170 Task 3B: turn-end relic value (Ice Cream / Paels Tears carry-over,
            // Sturdy Clamp retention, Pocketwatch draw, Art of War energy, Paels Eye extra turn,
            // Cloak Clasp / Parrying Shield / Screaming Flagon thresholds).
            double relicTurnEndTerm = 0.0;
            try
            {
                relicTurnEndTerm = RelicSemanticRegistry.ScoreTerminalRelicAdjustment(
                    actor, cs, node.Energy, relicCardsPlayed, relicAttacksPlayed, relicSkillsPlayed, totalBlk, relicHandAtEnd,
                    simCardsDelta, simAttacksDelta, simSkillsDelta);
            }
            catch { }

            // =====================================================================================
            // Directive #5.172 Task 3.2: strategic non-lethal HP-for-key-Power valuation.
            //
            // Blocking 12 incoming damage is worth `12 * (2.15 + 2.65) = 57.6` here, while installing
            // SERPENT_FORM only contributed its raw play score. This term makes the multi-turn value
            // of a Tier-S/A Power EXCEED a full-block turn when the fight is long and the HP trade is
            // survivable — and explicitly collapses to 0 when it is not:
            //   * board cleared / fight ending (estimatedRemainingTurns <= 1.2) -> horizon 0
            //   * the trade is fatal                                       -> safety 0
            //   * critical HP unless the Power is itself a survival Power  -> safety 0.15
            // =====================================================================================
            double powerInvestmentTerm = 0.0;
            if (node.Sim != null && node.Sim.SimPowerInvestmentValue > 0.0)
            {
                double dpr = 0.0;
                try { dpr = (double)LearnedValueStore.EstimatePlayableAttackDamage(actor, null, node.Sim); } catch { }
                if (dpr < 12.0) dpr = 12.0;
                double remainingEnemyHp = 0.0;
                if (cs != null && cs.Enemies != null)
                {
                    for (int pi2 = 0; pi2 < cs.Enemies.Count; pi2++)
                    {
                        Creature pe2 = cs.Enemies[pi2];
                        if (pe2 == null || !pe2.IsAlive || pe2.CurrentHp <= 0) continue;
                        int pex = node.Sim.SimExtraDamage.ContainsKey(pe2) ? node.Sim.SimExtraDamage[pe2] : 0;
                        int pdot = LearnedValueStore.GetCreatureTotalDoom(pe2, node.Sim)
                            + LearnedValueStore.EstimatePoisonDamageNextTurn(pe2, node.Sim);
                        double remHp2 = pe2.CurrentHp + Math.Max(0, pe2.Block) - pex - pdot;
                        if (remHp2 > 0) remainingEnemyHp += remHp2;
                    }
                }
                double estimatedRemainingTurns = (remainingEnemyHp <= 0.0)
                    ? 0.0
                    : Math.Max(0.0, Math.Min(8.0, remainingEnemyHp / dpr));
                double horizonFactor;
                if (boardCleared || estimatedRemainingTurns <= 1.2) horizonFactor = 0.0;
                else horizonFactor = Math.Max(0.25, Math.Min(1.60, (estimatedRemainingTurns - 1.0) / 3.0));

                if (horizonFactor > 0.0)
                {
                    bool defensivePower = node.Sim.SimDefensivePowerInstalled;
                    double netTrade = Math.Max(0.0, netHpLoss + selfLoss);
                    double hpAfterTrade = actorHp - netTrade;
                    double hpAfterRatio = hpAfterTrade / (double)Math.Max(1, actorMaxHp);
                    int criticalFloor = Math.Max(8, (int)(actorMaxHp * 0.20));
                    double hpTradeSafetyFactor;
                    if (netTrade >= effectiveHp) hpTradeSafetyFactor = 0.0;              // NEVER die for a Power
                    else if (netHpLoss + selfLoss >= actorHp) hpTradeSafetyFactor = 0.0;
                    else if (hpAfterTrade <= criticalFloor) hpTradeSafetyFactor = defensivePower ? 1.0 : 0.15;
                    else if (hpAfterRatio >= 0.55) hpTradeSafetyFactor = 1.0;
                    else hpTradeSafetyFactor = 0.15 + (hpAfterRatio - 0.20) / 0.35 * 0.85;
                    if (hpTradeSafetyFactor < 0.0) hpTradeSafetyFactor = 0.0;
                    if (hpTradeSafetyFactor > 1.0) hpTradeSafetyFactor = 1.0;

                    // Post-combat sustain: HP lost inside the guaranteed heal budget is nearly free.
                    double sustainBudget = 0.0;
                    try
                    {
                        if (actor != null)
                        {
                            if (rcTerm != null && rcTerm.HasActorRelicFlags && object.ReferenceEquals(rcTerm.ActorRef, actor))
                            {
                                if (rcTerm.ActorHasBlackBlood) sustainBudget += 12.0;
                                else if (rcTerm.ActorHasBurningBlood) sustainBudget += 6.0;
                                if (rcTerm.ActorHasBloodVial) sustainBudget += 2.0;
                                if (rcTerm.ActorHasBathTowel) sustainBudget += 8.0;
                                if (hpAfterRatio <= 0.50 && rcTerm.ActorHasMeatOnTheBone)
                                    sustainBudget += 12.0;
                            }
                            else
                            {
                                if (LearnedValueStore.HasRelicExact(actor, "BLACK_BLOOD", "BlackBlood")) sustainBudget += 12.0;
                                else if (LearnedValueStore.HasRelicExact(actor, "BURNING_BLOOD", "BurningBlood")) sustainBudget += 6.0;
                                if (LearnedValueStore.HasRelicExact(actor, "BLOOD_VIAL", "BloodVial")) sustainBudget += 2.0;
                                if (LearnedValueStore.HasRelicExact(actor, "BATH_TOWEL", "BathTowel")) sustainBudget += 8.0;
                                if (hpAfterRatio <= 0.50 && LearnedValueStore.HasRelicExact(actor, "MEAT_ON_THE_BONE", "MeatOnTheBone"))
                                    sustainBudget += 12.0;
                            }
                        }
                    }
                    catch (Exception exSus2)
                    {
                        BattleTraceRecorder.SafePrintErr("[AiTeammate][Terminal] sustainBudget probe failed: " + exSus2.Message);
                    }
                    double sustainRelief = 0.0;
                    if (sustainBudget > 0.0 && netTrade > 0.0)
                    {
                        double covered = Math.Min(netTrade, sustainBudget);
                        sustainRelief = covered * hpLossWeight * 0.85;
                    }
                    double invest = node.Sim.SimPowerInvestmentValue * horizonFactor * hpTradeSafetyFactor;
                    powerInvestmentTerm = invest + sustainRelief;
                }
            }

            // #5.178 - permanent Strength loss (MALAISE / RESONANCE / SHARED_FATE) keeps paying on
            // every future enemy turn. Price it with the same horizon used for Powers; multi-hit
            // attackers (bosses / elites) make this decisively valuable, but we cap single bodies.
            double permanentStrengthLossValue178 = 0.0;
            double horizon178 = boardCleared ? 0.0 : 1.0;
            if (node.Sim != null && !boardCleared && cs != null && cs.Enemies != null)
            {
                double dpr178 = 0.0;
                try { dpr178 = LearnedValueStore.EstimatePlayableAttackDamage(actor, null, node.Sim); } catch { }
                if (dpr178 < 12.0) dpr178 = 12.0;
                double remHp178 = 0.0;
                for (int hi178 = 0; hi178 < cs.Enemies.Count; hi178++)
                {
                    Creature he178 = cs.Enemies[hi178];
                    if (he178 == null || !he178.IsAlive || he178.CurrentHp <= 0) continue;
                    int hx178 = node.Sim.SimExtraDamage.ContainsKey(he178) ? node.Sim.SimExtraDamage[he178] : 0;
                    remHp178 += Math.Max(0.0, he178.CurrentHp + Math.Max(0, he178.Block) - hx178);
                }
                double turns178 = remHp178 <= 0.0 ? 0.0 : Math.Max(0.0, Math.Min(8.0, remHp178 / dpr178));
                horizon178 = turns178 <= 1.2 ? 0.0 : Math.Max(0.25, Math.Min(1.60, (turns178 - 1.0) / 3.0));
            }
            if (node.Sim != null && horizon178 > 0.0 && cs != null && cs.Enemies != null)
            {
                for (int pi178 = 0; pi178 < cs.Enemies.Count; pi178++)
                {
                    Creature pe178 = cs.Enemies[pi178];
                    if (pe178 == null || !pe178.IsAlive || pe178.CurrentHp <= 0) continue;
                    if (!node.Sim.SimEnemyPermStrengthLoss.ContainsKey(pe178)) continue;
                    int futureHits178 = 1;
                    try
                    {
                        if (pe178.Monster != null && pe178.Monster.NextMove != null && pe178.Monster.NextMove.Intents != null)
                        {
                            foreach (var intent178 in pe178.Monster.NextMove.Intents)
                            {
                                var atk178 = intent178 as MegaCrit.Sts2.Core.MonsterMoves.Intents.AttackIntent;
                                if (atk178 != null) futureHits178 += Math.Max(1, atk178.Repeats);
                            }
                        }
                    }
                    catch { }
                    int loss178b = node.Sim.SimEnemyPermStrengthLoss[pe178];
                    permanentStrengthLossValue178 += Math.Min(85.0,
                        loss178b * Math.Min(6, futureHits178) * 3.4 * horizon178);
                }
            }

            // #5.178 Task 3: terminal meta-scaling discipline + two-player kill yield.
            double metaScalingTerminalAdjust178 = 0.0;
            try
            {
                if (boardCleared && actor != null && actor.PlayerCombatState != null
                    && actor.PlayerCombatState.Hand != null && actor.PlayerCombatState.Hand.Cards != null)
                {
                    var remainingHand178 = new List<CardModel>();
                    for (int hi178 = 0; hi178 < actor.PlayerCombatState.Hand.Cards.Count; hi178++)
                    {
                        CardModel hc178 = actor.PlayerCombatState.Hand.Cards[hi178];
                        if (hc178 == null) continue;
                        bool played178 = false;
                        if (node.Steps != null)
                        {
                            for (int si178 = 0; si178 < node.Steps.Count; si178++)
                            {
                                if (node.Steps[si178] != null && node.Steps[si178].CardModel == hc178)
                                { played178 = true; break; }
                            }
                        }
                        if (!played178) remainingHand178.Add(hc178);
                    }
                    metaScalingTerminalAdjust178 += MetaScalingCardPolicy.ScoreUnplayedMetaCards(
                        remainingHand178, node.Energy, 1, true);
                }
                if (!ObserverMode.IsObserverOnlyActive() && cs != null && cs.Players != null && cs.Players.Count >= 2)
                {
                    TeammateYieldInfo yi178 = MetaScalingCardPolicy.EvaluateBestTeammateFatalYield(
                        cs, actor, node.Sim);
                    metaScalingTerminalAdjust178 += yi178.ScoreAdjust;
                }
            }
            catch { }

            double sadnessHandTax5199 = 0.0;
            if (node.Sim != null && node.Sim.SimSadnessAddedThisTurn > 0)
            {
                bool hasConv5199 = FoolDraftPolicy5_199.ActorHasSadnessConverter(actor);
                bool savedLethal5199 = totalBlk > 0.0 && remainingIncoming >= actorHp && netHpLoss < actorHp;
                bool bossOrElite5199 = false;
                if (rcTerm != null && rcTerm.HasEnemyStaticFlags)
                {
                    bossOrElite5199 = rcTerm.BossOrElite5199;
                }
                else if (cs != null && cs.Enemies != null)
                {
                    for (int ei5199 = 0; ei5199 < cs.Enemies.Count; ei5199++)
                    {
                        var en5199 = cs.Enemies[ei5199];
                        if (en5199 != null && en5199.MaxHp >= 80) { bossOrElite5199 = true; break; }
                    }
                }
                sadnessHandTax5199 = FoolDraftPolicy5_199.EvaluateSadnessHandTax(
                    node.Sim.SimSadnessAddedThisTurn, node.Sim.SimSorrowInHand,
                    hasConv5199, boardCleared, savedLethal5199, bossOrElite5199);
            }

            bool hasKd5236 = false;
            bool addedVulnKd5236 = false;
            double pwrInvKd = 0.0;
            double blkGainKd = 0.0;
            bool savedLethalKd = false;
            if (!boardCleared && cs != null && cs.Enemies != null)
            {
                if (rcTerm != null && rcTerm.HasKnowledgeDemonChecked)
                {
                    Creature kdeCached = rcTerm.KnowledgeDemonCreature;
                    if (kdeCached != null)
                    {
                        hasKd5236 = true;
                        if (node.Sim != null && node.Sim.SimAddedVulnerable.Contains(kdeCached)) addedVulnKd5236 = true;
                    }
                }
                else
                {
                    for (int kdi = 0; kdi < cs.Enemies.Count; kdi++)
                    {
                        Creature kde = cs.Enemies[kdi];
                        if (kde == null || !kde.IsAlive || kde.CurrentHp <= 0) continue;
                        if (Act2BossTactics5_200.IsKnowledgeDemon(kde))
                        {
                            hasKd5236 = true;
                            if (node.Sim != null && node.Sim.SimAddedVulnerable.Contains(kde)) addedVulnKd5236 = true;
                            break;
                        }
                    }
                }
                if (hasKd5236)
                {
                    pwrInvKd = (node.Sim != null) ? node.Sim.SimPowerInvestmentValue : 0.0;
                    blkGainKd = Math.Max(0, totalBlk - baseBlk);
                    savedLethalKd = blkGainKd > 0.0 && remainingIncoming >= effectiveHp && netHpLoss < effectiveHp;
                }
            }
            // v1.6.0 PR-A2: Single authoritative EvaluateKnowledgeDemonLookaheadPure call inside Act2BossTactics5_200
            double act2BossAdj5200 = Act2BossTactics5_200.EvaluateLiveTerminalAdjustment(
                cs, actor, simDamage, killCount, boardCleared, node.Sim,
                pwrInvKd, addedVulnKd5236, blkGainKd, savedLethalKd);
            double act2EliteAdj5204 = Act2EliteTactics5_204.EvaluateLiveTerminalAdjustment(cs, actor, simDamage, killCount, boardCleared, node.Sim);
            double coopSynergyAdj5205 = CoopTurnSynergy5_205.EvaluateLiveTerminalAdjustment(cs, actor, node.Sim, simDamage, boardCleared);
            double scalingHorizonAdj5205 = ScalingHorizonPolicy5_205.EvaluateLiveTerminalAdjustment(cs, actor, node.Sim, remainingIncoming, boardCleared);

            double holdKillPenalty5216 = (TurnCoordinator.HoldKillEnabled && killCount > 0) ? (50000.0 * killCount) : 0.0;
            double hiveDazedPenalty5254 = (!boardCleared && node.Sim != null && node.Sim.SimHiveDazedAdded > 0)
                ? (node.Sim.SimHiveDazedAdded * 11.0)
                : 0.0;
            bool hasOverblockExemption5276 = HasBlockRetentionOrConversionSynergy(actor, node.Sim);
            int pureOverblockSteps5276 = CountPureVanillaBlockSteps(node.Steps);
            double pureOverblockPenalty5276 = ComputePureOverblockPenalty(
                remainingIncoming,
                baseBlk,
                totalBlk,
                hasOverblockExemption5276,
                boardCleared,
                pureOverblockSteps5276);
            double coopBlackboardAdj5320 = CoopIntentBlackboard5_320.EvaluateTerminalAdjustment(
                cs, actor, node.Sim, baseBlk, totalBlk, remainingIncoming, netHpLoss, effectiveHp, boardCleared, hasOverblockExemption5276);
            double crossTurnTtkAdj5325 = 0.0;
            bool crossTurnIsBossOrElite5325 = false;
            double enrage4PPenalty = 0.0;
            if (!ObserverMode.IsObserverOnlyActive() && cs != null && cs.Players != null && cs.Players.Count >= 2)
            {
                var ctSnap5325 = rcTerm != null ? rcTerm.CrossTurnSnap : null;
                crossTurnIsBossOrElite5325 = (ctSnap5325 != null && ctSnap5325.IsBossOrElite);
                crossTurnTtkAdj5325 = CrossTurnBossPredictor5_325.EvaluateLiveTerminalAdjustment(
                    cs, actor, node.Sim, ctSnap5325,
                    baseBlk, totalBlk, remainingIncoming, netHpLoss, effectiveHp, lethalIncomingPenalty, boardCleared);

                if (!boardCleared && node.Sim != null && node.Sim.SimEnrageSkillsPlayedThisTurn > 0 && cs.Enemies != null)
                {
                    int aliveEnrageAmt = 0;
                    int enrageAttackingHits = 0;
                    for (int eiEnr = 0; eiEnr < cs.Enemies.Count; eiEnr++)
                    {
                        Creature enEnr = cs.Enemies[eiEnr];
                        if (enEnr == null || !enEnr.IsAlive || enEnr.CurrentHp <= 0) continue;
                        int extraEnr = (node.Sim.HasSimExtraDamage && node.Sim.SimExtraDamage.ContainsKey(enEnr))
                            ? node.Sim.SimExtraDamage[enEnr] : 0;
                        if (enEnr.CurrentHp + Math.Max(0, enEnr.Block) - extraEnr <= 0) continue;
                        int ea = Act2EliteTactics5_204.GetEnemyEnrageAmount(enEnr);
                        if (ea > 0)
                        {
                            aliveEnrageAmt += ea;
                            if (enEnr.Monster != null && enEnr.Monster.NextMove != null && enEnr.Monster.NextMove.Intents != null)
                            {
                                for (int ii = 0; ii < enEnr.Monster.NextMove.Intents.Count; ii++)
                                {
                                    MegaCrit.Sts2.Core.MonsterMoves.Intents.AttackIntent ai =
                                        enEnr.Monster.NextMove.Intents[ii] as MegaCrit.Sts2.Core.MonsterMoves.Intents.AttackIntent;
                                    if (ai != null)
                                    {
                                        enrageAttackingHits += Math.Max(1, ai.Repeats);
                                    }
                                }
                            }
                        }
                    }
                    int livingPlayersEnr = 0;
                    for (int piEnr = 0; piEnr < cs.Players.Count; piEnr++)
                    {
                        Player pEnr = cs.Players[piEnr];
                        if (pEnr != null && pEnr.Creature != null && pEnr.Creature.IsAlive && pEnr.Creature.CurrentHp > 0)
                        {
                            livingPlayersEnr++;
                        }
                    }
                    bool savesLethalEnr = (totalBlk > baseBlk && remainingIncoming >= effectiveHp && netHpLoss < effectiveHp);
                    double blockedGainEnr = Math.Max(0.0, Math.Min(remainingIncoming, (double)totalBlk) - Math.Min(remainingIncoming, (double)baseBlk));
                    double preBlkUnblockedEnr = Math.Max(0.0, remainingIncoming - (double)baseBlk);
                    int actorHpEnr = (actor != null && actor.Creature != null) ? actor.Creature.CurrentHp : 0;
                    bool actorVulnEnr = (actor != null && actor.Creature != null) && LearnedValueStore.HasPowerEntry(actor.Creature, "VULNERABLE");
                    enrage4PPenalty = CrossTurnBossPredictor5_325.ComputeEnrage4PTerminalPenaltyPure(
                        cs.Players.Count,
                        false,
                        node.Sim.SimEnrageSkillsPlayedThisTurn,
                        node.Sim.SimEnrageFillerSkillsPlayedThisTurn,
                        aliveEnrageAmt,
                        livingPlayersEnr,
                        enrageAttackingHits,
                        crossTurnIsBossOrElite5325,
                        savesLethalEnr,
                        aliveEnrageAmt <= 0,
                        blockedGainEnr,
                        preBlkUnblockedEnr,
                        actorHpEnr,
                        actorVulnEnr);
                }
            }
            node.LastEvalCrossTurnAdj = crossTurnTtkAdj5325;
            node.LastEvalNetHpLoss = netHpLoss;
            node.LastEvalIsBossOrElite = crossTurnIsBossOrElite5325;
            double finalScore5193 = simDamage * simDamageWeight
                - hiveDazedPenalty5254
                - pureOverblockPenalty5276
                - enrage4PPenalty
                + (TurnCoordinator.HoldKillEnabled ? 0.0 : (killCount * 85.0))
                - holdKillPenalty5216
                + stunCount * 55.0
                + permanentStrengthLossValue178
                + metaScalingTerminalAdjust178
                + preventedIncoming * 1.6
                + poisonTerminalValue
                + doomTerminalValue
                + kinFocusTerminal
                + blockedDamage * blockWeight
                - netHpLoss * hpLossWeight
                - excessHpLossPenalty178
                - lethalIncomingPenalty
                + vulnSetupBonus
                + weakSetupBonus5216
                // #5.279: once boardCleared is true, remaining unspent energy is meaningless (combat ends immediately),
                // so exempt the normal 6.0/E leftover energy penalty while still suppressing empty energy-gain spin loops.
                - ((node.Steps != null && node.Steps.Count > 0)
                    ? ((!boardCleared ? Math.Max(0, node.Energy) * 6.0 : 0.0)
                        + (node.Sim != null && node.Sim.SimEnergyGainOnlyPlays > 0 && node.Energy > 0
                            ? Math.Min(node.Energy, node.Sim.SimEnergyGainOnlyPlays * 2) * 25.0
                            : 0.0))
                    : 0.0)
                // #5.167: decisive wasted-Exhaust-energy suppression (see declaration above).
                - wastedExhaustEnergyPenalty
                + node.TotalScore * totalScoreWeight
                + slyTermBonus
                + silentSetupTerm
                + ostyTermBonus
                + ostyTankTerm
                + allySupportTerm
                + potionTempoTerm
                - potionCostTerm
                + heistBonus
                + foolTermBonus
                - sadnessHandTax5199
                + act2BossAdj5200
                + act2EliteAdj5204
                + coopSynergyAdj5205
                + coopBlackboardAdj5320
                + scalingHorizonAdj5205
                + crossTurnTtkAdj5325
                + shivTermBonus
                - collateralTerm
                + investTerm
                + powerInvestmentTerm
                + shriekSaved
                + dummyRushBonus179
                - paperCutsPenalty179
                - painfulStabsPenalty179
                + powerTurnEndAdj
                + relicTurnEndTerm
                - blastPenalty
                - queenEnragePenalty
                - infestedSpawnPenalty
                - suckPenalty
                // #5.166: THORNS_POWER reflect is now folded into netHpLoss (it eats Block before the
                // enemy intents land) and charged again as an explicit net-HP trade penalty, so the
                // old flat 1.6-point term is gone.
                - thornsTradePenalty
                // #5.143: surviving CorpseSlugs that fed on a packmate's death.
                - ravenousTerm
                // #5.140 & #5.159: unblockable HP bled by STRANGLE_POWER or Corrupted self-damage on our own body
                - (node.Sim != null ? node.Sim.SimSelfHpLossFromCards * Math.Max(5.0, hpLossWeight * 1.6) : 0.0);

            // #5.193 Task 1: bounded NNUE-style residual on top of the handcrafted terminal score.
            // The evaluator itself returns 0.0 for hard-veto scores (<= -900) and lethal incoming
            // lines, so this term can never rescue a losing/hard-rejected sequence.
            if (IsMobileSmoothCombatAiActive())
            {
                return finalScore5193;
            }
            double nnueResidual5193 = CombatNnueEvaluator5_193.TerminalResidual(
                cs, actor, node.Sim, node.Energy,
                netHpLoss + selfLoss,
                remainingIncoming + selfLoss,
                boardCleared, killCount > 0, finalScore5193);
            return finalScore5193 + nnueResidual5193;
        }

        /// <summary>
        /// #5.303: non-lethal Doom progress still advances an execution clock even when the target
        /// does not die this turn (unlike Poison, Doom stacks do not decay unless triggered).
        /// Lethal Doom is skipped here because EvaluateTerminalBeamScore already awards DoT kill credit.
        /// </summary>
        public static double ComputeNonLethalDoomTerminalValue(
            CombatState cs,
            LearnedValueStore.SimCombatOverlay sim,
            bool isBossRoom,
            bool isEliteRoom)
        {
            if (sim == null || sim.SimDoomAdded == null || cs == null || cs.Enemies == null) return 0.0;
            double roomWeight = isBossRoom ? 1.05 : (isEliteRoom ? 0.98 : 0.55);
            double total = 0.0;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                Creature de = cs.Enemies[i];
                if (de == null || !de.IsAlive || de.CurrentHp <= 0) continue;
                int addedDoom;
                if (!sim.SimDoomAdded.TryGetValue(de, out addedDoom) || addedDoom <= 0) continue;
                int extraDmg = sim.SimExtraDamage.ContainsKey(de) ? sim.SimExtraDamage[de] : 0;
                int remHpDirect = Math.Max(0, de.CurrentHp - extraDmg);
                if (remHpDirect <= 0) continue;
                int totalDoom = LearnedValueStore.GetCreatureTotalDoom(de, sim);
                int poisonNext = LearnedValueStore.EstimatePoisonDamageNextTurn(de, sim);
                if (remHpDirect <= (totalDoom + poisonNext)) continue;
                int baseDoom = Math.Max(0, totalDoom - addedDoom);
                int marginalDoom = Math.Max(0, Math.Min(remHpDirect, totalDoom) - Math.Min(remHpDirect, baseDoom));
                total += marginalDoom * roomWeight;
            }
            return total;
        }

        /// <summary>
        /// #5.168: a Fairy-in-a-Bottle / Ghost-in-a-Jar / any survivable potion (or Intangible /
        /// Buffer) already guarantees the actor lives through this turn, so Last Stand must NOT fire.
        /// </summary>
        public static bool ActorHasEmergencySurvival(CombatState cs, Player actor)
        {
            if (actor == null || actor.Creature == null) return false;
            try
            {
                if (LearnedValueStore.HasPowerExact(actor.Creature, "INTANGIBLE_POWER", "IntangiblePower")) return true;
                if (LearnedValueStore.GetPowerAmountExact(actor.Creature, "BUFFER_POWER", "BufferPower") > 0) return true;
            }
            catch { }
            if (actor.PotionSlots != null)
            {
                for (int i = 0; i < actor.PotionSlots.Count; i++)
                {
                    var pot = actor.PotionSlots[i];
                    if (pot == null || pot.Id == null) continue;
                    string pid = pot.Id.ToString().ToUpperInvariant();
                    // v1.6.0 PR-A1: only PASSIVE auto-revive potions (e.g. FAIRY_IN_A_BOTTLE / Automatic)
                    // guarantee survival without consuming a beam branch. Active potions like
                    // GHOST_IN_A_JAR / SMOKE must be planned explicitly and must NOT suppress
                    // #5.169 Potion survival exemption or Last Stand.
                    if (PotionClassifier.Classify(pot).Automatic || pid.Contains("FAIRY")) return true;
                }
            }
            return false;
        }

        /// <summary>
        /// #5.168: exact post-Block + post-Osty (powered attacks only) + post-Thorns survival test for
        /// one searched sequence. Returns true when the board is cleared, or the actor still has HP
        /// and is not committing suicide (Sandpit / self-kill power) at end of turn.
        /// </summary>
        public static bool DoesBeamNodeSurvive(CombatState cs, Player actor, BeamNode node)
        {
            if (node == null || actor == null || actor.Creature == null) return false;
            var sim = node.Sim;
            int actorHp = actor.Creature.CurrentHp;
            if (actorHp <= 0) return false;
            bool actorIntangible = LearnedValueStore.HasPowerExact(actor.Creature, "INTANGIBLE_POWER", "IntangiblePower")
                || (sim != null && sim.SimActorIntangible);
            int actorHardToKill = LearnedValueStore.GetPowerAmountExact(actor.Creature, "HARD_TO_KILL_POWER", "HardToKillPower");

            double poweredIncoming = 0.0;
            double unpoweredIncoming = 0.0;
            int aliveEnemies = 0;
            bool infestedAlive = false;

            if (cs != null && cs.Enemies != null)
            {
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    Creature e = cs.Enemies[i];
                    if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                    int addedSimBlk = (sim != null && sim.SimEnemyAddedBlock.ContainsKey(e)) ? sim.SimEnemyAddedBlock[e] : 0;
                    int rawHp = e.CurrentHp + Math.Max(0, e.Block + addedSimBlk)
                        + (sim != null ? LearnedValueStore.GetSimSkittishBlock(e, sim) : 0)
                        + (sim != null ? LearnedValueStore.GetSimCrabRageBlock(e, sim) : 0);
                    int shellRem = LearnedValueStore.GetHardenedShellRemaining(e, sim);
                    if (shellRem >= 0 && shellRem < 900 && e.CurrentHp > shellRem) rawHp = 4096;
                    int extra = (sim != null && sim.SimExtraDamage.ContainsKey(e)) ? sim.SimExtraDamage[e] : 0;
                    int totalDoom = LearnedValueStore.GetCreatureTotalDoom(e, sim);
                    int totalPoison = LearnedValueStore.EstimatePoisonDamageNextTurn(e, sim);
                    int remHp = rawHp - extra;
                    bool doomed = (remHp <= 0) || (remHp > 0 && remHp <= (totalDoom + totalPoison));
                    bool blocksDeath = false;
                    if (doomed)
                    {
                        bool spawns = false;
                        double eds = 0.0;
                        LearnedValueStore.EvaluatePowerDeathImpact(cs, e, sim, out blocksDeath, out spawns, out eds);
                        if (blocksDeath || spawns)
                        {
                            infestedAlive = true;
                            doomed = false;
                        }
                    }
                    if (doomed) continue;                       // dead body: no incoming
                    if (sim != null && sim.SimEnemyStunned.Contains(e)) continue;
                    aliveEnemies++;

                    bool existingWeak = LearnedValueStore.HasPowerEntry(e, "WEAK");
                    bool simWeak = sim != null && sim.SimAddedWeak.Contains(e) && !existingWeak;
                    int simStrGain = (sim != null && sim.SimEnemyStrengthDelta.ContainsKey(e)) ? sim.SimEnemyStrengthDelta[e] : 0;
                    int simCrabStr = sim != null ? LearnedValueStore.GetSimCrabRageStrength(e, sim) : 0;
                    bool simShrunk = sim != null && sim.SimEnemyShrunk.Contains(e);
                    try
                    {
                        if (e.Monster != null && e.Monster.NextMove != null && e.Monster.NextMove.Intents != null)
                        {
                            foreach (var intent in e.Monster.NextMove.Intents)
                            {
                                if (!(intent is MegaCrit.Sts2.Core.MonsterMoves.Intents.AttackIntent)) continue;
                                var ai = (MegaCrit.Sts2.Core.MonsterMoves.Intents.AttackIntent)intent;
                                int hits = Math.Max(1, ai.Repeats);
                                bool baseHasWeak = existingWeak && e.CombatState != null;
                                bool ignoreBack, forceBack;
                                Act2HiveSemantics.ResolveSimBackAttackFlags(cs, actor, e, sim, out ignoreBack, out forceBack);
                                double baseNoSimWeak = LearnedValueStore.ComputeEnemyAttackIntentDamageForActor(ai, actor, cs, e, false, true, ignoreBack, forceBack);
                                int actorTaintedLast = sim != null ? Math.Max(0, sim.SimActorTaintedAdded) : 0;
                                poweredIncoming += LearnedValueStore.ApplyCombatAttackIntentModifiers(
                                    baseNoSimWeak, hits, simCrabStr + simStrGain, simWeak, existingWeak, simShrunk, actorIntangible, actorHardToKill, baseHasWeak, actorTaintedLast);
                            }
                        }
                    }
                    catch { }
                }
            }

            bool boardCleared = aliveEnemies == 0 && !infestedAlive;
            if (boardCleared) return true;

            double remainingIncoming = poweredIncoming;
            if (sim != null && sim.SimAddedWitherCount > 0)
            {
                double witherDmg = sim.SimAddedWitherCount * 3.0;
                remainingIncoming += witherDmg;
                unpoweredIncoming += witherDmg;
            }
            int constrictTerm = LearnedValueStore.GetConstrictAmount(actor.Creature);
            if (constrictTerm > 0) { remainingIncoming += constrictTerm; unpoweredIncoming += constrictTerm; }
            int disintTerm = LearnedValueStore.GetDisintegrationAmount(actor.Creature);
            if (disintTerm > 0) { remainingIncoming += disintTerm; unpoweredIncoming += disintTerm; }

            int baseBlk = Math.Max(0, actor.Creature.Block);
            int totalBlk = baseBlk + (sim != null ? sim.SimActorBlock : 0);
            int orbBlk = 0;
            double orbDmg = 0.0;
            double orbNext = 0.0;
            if (sim != null)
            {
                LearnedValueStore.ComputeEndOfTurnOrbPassives(actor, cs, sim, out orbBlk, out orbDmg, out orbNext);
                totalBlk += orbBlk;
            }
            int thornsSelf = (sim != null) ? Math.Max(0, sim.SimThornsSelfDamage) : 0;
            int thornsAbsorbedByBlk = Math.Min(totalBlk, thornsSelf);
            int effectiveBlk = Math.Max(0, totalBlk - thornsAbsorbedByBlk);
            int thornsDirectHpLoss = Math.Max(0, thornsSelf - thornsAbsorbedByBlk);

            double blockPool = effectiveBlk;
            double poweredUsedByBlk = Math.Min(poweredIncoming, blockPool);
            blockPool -= poweredUsedByBlk;
            double unpoweredUsedByBlk = Math.Min(unpoweredIncoming, blockPool);
            double unblockedPowered = Math.Max(0.0, poweredIncoming - poweredUsedByBlk);
            double unblockedUnpowered = Math.Max(0.0, unpoweredIncoming - unpoweredUsedByBlk);
            int ostyHp = (sim != null && sim.SimOstyAlive) ? Math.Max(0, sim.SimOstyHp) : 0;
            int ostyAbsorbed = (int)Math.Min(unblockedPowered, (double)ostyHp);
            double netHpLoss = Math.Max(0.0, unblockedPowered - ostyAbsorbed) + unblockedUnpowered + thornsDirectHpLoss;

            int selfLoss = (sim != null) ? sim.SimSelfHpLossFromCards : 0;
            if (actorHp - selfLoss <= 0) return false;      // self-damage kills the actor mid-sequence
            int effectiveHp = Math.Max(1, actorHp - selfLoss);

            bool isSuicidalGambit = false;
            try
            {
                LearnedValueStore.EvaluatePowerTurnEndAdjustment(cs, actor, remainingIncoming, totalBlk, sim, out isSuicidalGambit);
            }
            catch { }

            bool sandpitSurvives = true;
            int sandpit = LearnedValueStore.GetSandpitRemaining(cs, sim, actor != null ? actor.Creature : null);
            if (sandpit > 0 && sandpit <= 1)
            {
                if (cs != null && cs.Enemies != null)
                {
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        Creature e = cs.Enemies[i];
                        if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                        int eDmg = (sim != null && sim.SimExtraDamage.ContainsKey(e)) ? sim.SimExtraDamage[e] : 0;
                        if (e.CurrentHp + Math.Max(0, e.Block) - eDmg > 0) { sandpitSurvives = false; break; }
                    }
                }
            }
            return effectiveHp - netHpLoss > 0.0 && !isSuicidalGambit && sandpitSurvives;
        }

        /// <summary>
        /// #5.168 Last Stand re-ranking: personal survival terms are all 0.0 (blockedDamage,
        /// netHpLoss, lethalIncomingPenalty, Osty tank bonus, self-only next-turn investment).
        /// What still matters is the immediate TEAM-winning impact: kills, damage, Poison/Doom,
        /// debuffs that protect the surviving teammate, and ally-support plays.
        /// </summary>
        public static double EvaluateLastStandBeamScore(CombatState cs, Player actor, int startEnergy, BeamNode node)
        {
            if (node == null) return -9999.0;
            var sim = node.Sim;
            int actorHp = (actor != null && actor.Creature != null) ? actor.Creature.CurrentHp : 50;
            int selfLoss = (sim != null) ? sim.SimSelfHpLossFromCards : 0;
            // Self-damage must never kill the actor before the later cards of the sequence fire.
            if (actorHp - selfLoss <= 0) return -25000.0;

            // #5.179 Task 1.2(2): Thorns also kill us MID-sequence. In Last Stand every personal
            // survival term is already 0.0, so the old check only looked at SimSelfHpLossFromCards
            // and happily queued a suicide attack first and the ally buff / exhaust payoff behind
            // it. Replay the sequence hit-by-hit: once the accumulated reflect reaches our HP, every
            // step still queued is a card we never get to play, so that ordering must lose to one
            // that plays the non-attack / support cards FIRST and eats the spikes last.
            if (node.Steps != null && node.Steps.Count > 1 && cs != null && cs.Enemies != null)
            {
                int hpLeft179 = actorHp;
                for (int ti179 = 0; ti179 < node.Steps.Count; ti179++)
                {
                    var tstep179 = node.Steps[ti179];
                    if (tstep179 == null || tstep179.CardModel == null) continue;
                    if (tstep179.CardModel.Type != MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack) continue;
                    int tHits179 = Math.Max(1, LearnedValueStore.GetCardHitCount(
                        tstep179.CardModel, actor, sim, sim != null ? sim.SimEnergy : 0));
                    double tTotal179 = 0.0;
                    try
                    {
                        tTotal179 = LearnedValueStore.EstimateCardEffectiveDamage(
                            tstep179.CardModel, actor, tstep179.TargetCreature, 1, sim,
                            sim != null ? sim.SimEnergy : 0, cs);
                    }
                    catch { }
                    double tPerHit179 = tHits179 > 1 ? tTotal179 / tHits179 : tTotal179;
                    int tCarriers179 = 0;
                    int tReflect179 = LearnedValueStore.EstimateTotalAttackReflectHp(
                        tstep179.CardModel, cs, tstep179.TargetCreature, tHits179, tPerHit179, sim, out tCarriers179);
                    if (tReflect179 <= 0) continue;
                    hpLeft179 -= tReflect179;
                    if (hpLeft179 <= 0)
                    {
                        bool stepsBehind = ti179 < node.Steps.Count - 1;
                        if (stepsBehind)
                        {
                            // Die on the spikes with cards still in hand: punish hard so the beam
                            // reorders to "support / debuff / non-attack first, spikes last".
                            return -25000.0;
                        }
                        break;   // dying on the FINAL attack is the correct last-stand ordering
                    }
                }
            }

            double simDamage = 0.0;
            int killCount = 0;
            double debuffTerm = 0.0;
            if (cs != null && cs.Enemies != null)
            {
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    Creature e = cs.Enemies[i];
                    if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                    int addedSimBlk = (sim != null && sim.SimEnemyAddedBlock.ContainsKey(e)) ? sim.SimEnemyAddedBlock[e] : 0;
                    int rawHp = e.CurrentHp + Math.Max(0, e.Block + addedSimBlk)
                        + (sim != null ? LearnedValueStore.GetSimSkittishBlock(e, sim) : 0);
                    int extra = (sim != null && sim.SimExtraDamage.ContainsKey(e)) ? sim.SimExtraDamage[e] : 0;
                    simDamage += Math.Min(rawHp, extra);
                    int doom = LearnedValueStore.GetCreatureTotalDoom(e, sim);
                    int poison = LearnedValueStore.EstimatePoisonDamageNextTurn(e, sim);
                    int rem = rawHp - extra;
                    bool dead = rem <= 0 || (rem > 0 && rem <= (doom + poison));
                    if (dead)
                    {
                        bool bdkLast = false;
                        bool sebLast = false;
                        double edsLast = 0.0;
                        LearnedValueStore.EvaluatePowerDeathImpact(cs, e, sim, out bdkLast, out sebLast, out edsLast);
                        if (!bdkLast) killCount++;
                        continue;
                    }
                    int addedDoom = (sim != null && sim.SimDoomAdded.ContainsKey(e)) ? sim.SimDoomAdded[e] : 0;
                    if (addedDoom > 0) debuffTerm += Math.Min(36.0, addedDoom * 1.8);
                    int addedPoison = (sim != null && sim.SimPoisonAdded.ContainsKey(e)) ? sim.SimPoisonAdded[e] : 0;
                    if (addedPoison > 0) debuffTerm += Math.Min(32.0, addedPoison * 2.0);
                    if (sim != null && sim.SimAddedWeak.Contains(e)) debuffTerm += ComputeWeakTargetScoreForEnemy(cs, e, node.Steps);
                    if (sim != null && sim.SimAddedVulnerable.Contains(e)) debuffTerm += 16.0;
                    int strDelta = (sim != null && sim.SimEnemyStrengthDelta.ContainsKey(e)) ? sim.SimEnemyStrengthDelta[e] : 0;
                    if (strDelta < 0) debuffTerm += Math.Min(42.0, -strDelta * 9.0);
                }
            }

            double stepTerm = 0.0;
            if (node.Steps != null)
            {
                for (int i = 0; i < node.Steps.Count; i++)
                {
                    var step = node.Steps[i];
                    if (step == null || step.CardModel == null) continue;
                    var card = step.CardModel;
                    string u = card.Id != null ? card.Id.Entry.ToUpperInvariant() : "";
                    bool allyTarget = card.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyAlly
                        || card.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyPlayer
                        || card.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AllAllies
                        || u.Contains("BELIEVE_IN_YOU") || u.Contains("COORDINATE") || u.Contains("BLAZE")
                        || u.Contains("LIFT") || u.Contains("RALLY") || u.Contains("HUDDLE_UP")
                        || u.Contains("SOULBOUND") || u.Contains("THE_BALL") || u.Contains("BEACON_OF_HOPE")
                        || u.Contains("DEMONIC_SHIELD") || u.Contains("KNOCKDOWN") || u.Contains("TAG_TEAM");
                    if (allyTarget) stepTerm += 55.0;
                    var nec = NecrobinderCardClassifier.Classify(card);
                    bool debuffCard = nec.IsDebuffOrStrengthLoss || nec.IsDoomApply
                        || SilentCardClassifier.Classify(card).IsPoisonApply
                        || u.Contains("MALAISE") || u.Contains("DARK_SHACKLES") || u.Contains("SHARED_FATE")
                        || u.Contains("ENFEEBLING_TOUCH") || u.Contains("PIERCING_WAIL") || u.Contains("WEAK")
                        || u.Contains("VULNERABLE");
                    bool isPower = card.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Power;
                    bool givesBlock = false;
                    try { givesBlock = card.GainsBlock || (card.DynamicVars != null && card.DynamicVars.ContainsKey("Block") && card.DynamicVars["Block"].BaseValue > 0); } catch { }
                    bool enablesDamage = u.Contains("BODY_SLAM") || u.Contains("JUGGERNAUT")
                        || u.Contains("BEACON_OF_HOPE") || u.Contains("DEMONIC_SHIELD");
                    if (!allyTarget && !debuffCard && !enablesDamage)
                    {
                        if (isPower)
                        {
                            stepTerm -= 45.0;           // self-only slow Power: never pays out before we die
                        }
                        else if (givesBlock)
                        {
                            stepTerm -= 55.0;           // pure personal Block is worth nothing on a dead turn
                        }
                    }
                    if (ModAdaptiveLedger.Enabled && ModTextSemanticScorer.IsThirdPartyModEntity(card) && !givesBlock)
                    {
                        double proxyDmg = CombatModCardProbe.GetProxyDamage(ModAdaptiveLedger.ExtractModelId(card));
                        if (proxyDmg <= 0.0)
                        {
                            stepTerm += CombatModCardProbe.GetProxyUtilityBonus(card);
                        }
                    }
                }
            }

            double leftoverEnergyPenalty = (node.Steps != null && node.Steps.Count > 0) ? Math.Max(0, node.Energy) * 4.0 : 0.0;
            // #5.169: ally buffs still matter after we die — the surviving teammate has to finish
            // the fight, so ANY team value the sequence banks is kept (the belt slot is free here).
            double allyStandTerm = (sim != null) ? sim.SimAllySupportValue * 0.5 : 0.0;
            double holdKillPenaltyLastStand = (TurnCoordinator.HoldKillEnabled && killCount > 0) ? (50000.0 * killCount) : 0.0;
            return simDamage * 3.5 + (TurnCoordinator.HoldKillEnabled ? 0.0 : (killCount * 165.0)) - holdKillPenaltyLastStand + debuffTerm + stepTerm + allyStandTerm - leftoverEnergyPenalty;
        }

        /// <summary>
        /// #5.216 Task 1: Pure Weak target scorer. Attacking enemies get 22 + min(28, atkDmg * 1.5);
        /// non-attacking enemies get 0.0 for 1-turn Weak and only +4.0 for multi-turn (&gt;= 2) Weak.
        /// </summary>
        public static double ScoreWeakTarget(double atkDmg, int weakStacks, bool alreadyWeak)
        {
            if (alreadyWeak) return 0.0;
            if (atkDmg > 0.0) return 22.0 + Math.Min(28.0, atkDmg * 1.5);
            if (weakStacks >= 2) return 4.0;
            return 0.0;
        }

        private static double GetEnemyAttackIntentTotalRaw(CombatState cs, Creature e)
        {
            if (cs == null || e == null || e.Monster == null || e.Monster.NextMove == null || e.Monster.NextMove.Intents == null)
                return 0.0;
            var playerCreatures = new List<Creature>();
            if (cs.Players != null)
            {
                for (int pi = 0; pi < cs.Players.Count; pi++)
                {
                    if (cs.Players[pi] != null && cs.Players[pi].Creature != null && cs.Players[pi].Creature.IsAlive)
                        playerCreatures.Add(cs.Players[pi].Creature);
                }
            }
            double total = 0.0;
            try
            {
                foreach (var intent in e.Monster.NextMove.Intents)
                {
                    var ai = intent as MegaCrit.Sts2.Core.MonsterMoves.Intents.AttackIntent;
                    if (ai == null) continue;
                    total += LearnedValueStore.ComputeEnemyAttackIntentDamage(ai, playerCreatures, e, false);
                }
            }
            catch { }
            return total;
        }

        private static int EstimateWeakStacksForTarget(Creature e, List<NativePlannedAction> steps)
        {
            if (steps == null) return 1;
            int maxStacks = 1;
            for (int i = 0; i < steps.Count; i++)
            {
                var st = steps[i];
                if (st == null || st.CardModel == null) continue;
                bool hitsTarget = (st.TargetCreature == null || object.ReferenceEquals(st.TargetCreature, e));
                if (!hitsTarget) continue;
                try
                {
                    var dv = st.CardModel.DynamicVars;
                    if (dv != null)
                    {
                        if (dv.ContainsKey("WeakPower") && dv["WeakPower"].BaseValue >= 2) maxStacks = Math.Max(maxStacks, (int)dv["WeakPower"].BaseValue);
                        else if (dv.ContainsKey("Weak") && dv["Weak"].BaseValue >= 2) maxStacks = Math.Max(maxStacks, (int)dv["Weak"].BaseValue);
                    }
                    else if (st.CardModel.IsUpgraded)
                    {
                        string u = st.CardModel.Id != null ? st.CardModel.Id.Entry.ToUpperInvariant() : "";
                        if (u.Contains("NEUTRALIZE") || u.Contains("SUCKER_PUNCH") || u.Contains("CLOTHESLINE") || u.Contains("UPPERCUT"))
                            maxStacks = Math.Max(maxStacks, 2);
                    }
                }
                catch { }
            }
            return maxStacks;
        }

        private static double ComputeWeakTargetScoreForEnemy(CombatState cs, Creature e, List<NativePlannedAction> steps)
        {
            if (e == null) return 0.0;
            bool alreadyWeak = LearnedValueStore.HasPowerEntry(e, "WEAK");
            double atkDmg = GetEnemyAttackIntentTotalRaw(cs, e);
            int weakStacks = EstimateWeakStacksForTarget(e, steps);
            return ScoreWeakTarget(atkDmg, weakStacks, alreadyWeak);
        }

        /// <summary>#5.168: does the hand hold this card id at an affordable cost right now?</summary>
        private static bool HandHasPlayableCardId(Player actor, string cardId, LearnedValueStore.SimCombatOverlay sim)
        {
            if (actor == null || actor.PlayerCombatState == null || actor.PlayerCombatState.Hand == null) return false;
            var cards = actor.PlayerCombatState.Hand.Cards;
            if (cards == null) return false;
            int energy = sim != null ? sim.SimEnergy : actor.PlayerCombatState.Energy;
            for (int i = 0; i < cards.Count; i++)
            {
                var c = cards[i];
                if (c == null || c.Id == null) continue;
                if (SilentCardClassifier.NormalizeCardIdToken(c.Id.Entry) != cardId) continue;
                if (LearnedValueStore.GetEffectiveCardEnergyCost(c, actor, sim) <= energy) return true;
            }
            return false;
        }

        /// <summary>#5.168: hand-or-deck id probe used by the Osty persistence valuation.</summary>
        private static bool HandOrDeckHasCardId(Player actor, string cardId)
        {
            if (actor == null) return false;
            if (actor.Deck != null && actor.Deck.Cards != null)
            {
                for (int i = 0; i < actor.Deck.Cards.Count; i++)
                {
                    var c = actor.Deck.Cards[i];
                    if (c != null && c.Id != null && SilentCardClassifier.NormalizeCardIdToken(c.Id.Entry) == cardId) return true;
                }
            }
            if (actor.PlayerCombatState != null && actor.PlayerCombatState.Hand != null
                && actor.PlayerCombatState.Hand.Cards != null)
            {
                var hand = actor.PlayerCombatState.Hand.Cards;
                for (int i = 0; i < hand.Count; i++)
                {
                    var c = hand[i];
                    if (c != null && c.Id != null && SilentCardClassifier.NormalizeCardIdToken(c.Id.Entry) == cardId) return true;
                }
            }
            return false;
        }

        /// <summary>
        /// #5.169: current room tier, used to price potion conservation. `TestPotionRoomTier`
        /// (0 = normal, 1 = elite, 2 = boss) lets the acceptance suite exercise boss-tier pricing
        /// without a live RunManager; -1 keeps the real auto-detection.
        /// </summary>
        public static int TestPotionRoomTier = -1;

        public static void GetPotionRoomFlags(out bool isBoss, out bool isElite)
        {
            if (TestPotionRoomTier >= 0)
            {
                isBoss = TestPotionRoomTier == 2;
                isElite = TestPotionRoomTier == 1;
                return;
            }
            isBoss = false;
            isElite = false;
            try
            {
                var rs = MegaCrit.Sts2.Core.Runs.RunManager.Instance != null
                    ? MegaCrit.Sts2.Core.Runs.RunManager.Instance.DebugOnlyGetState() : null;
                if (rs != null && rs.CurrentRoom != null)
                {
                    string rt = rs.CurrentRoom.RoomType.ToString();
                    isBoss = rt.IndexOf("Boss", StringComparison.OrdinalIgnoreCase) >= 0;
                    isElite = rt.IndexOf("Elite", StringComparison.OrdinalIgnoreCase) >= 0;
                }
            }
            catch { }
        }

        public static string ResolveBotActorTag(bool isHeadlessActive, ulong netId)
        {
            if (netId == 1UL) return "P1";
            // Directive #5.332 (B-1): Isolate every managed AI by netId in both rendered and headless modes.
            // 2P (netId == 2UL) still maps to "P2" for backward compatibility.
            if (netId >= 2UL)
            {
                return string.Format(System.Globalization.CultureInfo.InvariantCulture, "P{0}", netId);
            }
            return "P2";
        }

        public static string ResolveActorTag(CombatState cs, Player actor)
        {
            if (cs != null && cs.Players != null)
            {
                if (cs.Players.Count >= 2 && cs.Players[0] == actor) return "P1";
                if (cs.Players.Count == 1 && cs.Players[0] == actor && actor != null && actor.NetId != 2UL) return "P1";
            }
            return ResolveBotActorTag(HeadlessClimbRuntime.IsHeadlessActive, actor != null ? actor.NetId : 0UL);
        }

        private static string BuildSingleCardKey(CardModel c, Player p2)
        {
            if (c == null) return "";
            int cost = 0;
            try { cost = LearnedValueStore.GetEffectiveCardEnergyCost(c, p2); } catch { }
            int starCost = 0;
            try { starCost = LearnedValueStore.GetCardStarCost(c); } catch { }
            string aff = "";
            string ench = "";
            try
            {
                if (c.Affliction != null && c.Affliction.Id != null) aff = c.Affliction.Id.Entry ?? "";
                if (c.Enchantment != null && c.Enchantment.Id != null) ench = c.Enchantment.Id.Entry ?? "";
            }
            catch { }
            string entry = (c.Id != null ? (c.Id.Entry ?? "") : "");
            return entry + "|" + (c.IsUpgraded ? 1 : 0) + "|" + cost + "|" + starCost + "|" + aff + "|" + ench;
        }

        private static string BuildEnemiesSignature(CombatState cs)
        {
            if (cs == null || cs.Enemies == null) return "";
            var sb = new System.Text.StringBuilder();
            sb.Append("R").Append(cs.RoundNumber).Append('#');
            var pls = new List<Creature>();
            if (cs.Players != null)
            {
                for (int pi = 0; pi < cs.Players.Count; pi++)
                {
                    if (cs.Players[pi] != null && cs.Players[pi].Creature != null) pls.Add(cs.Players[pi].Creature);
                }
            }
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                var e = cs.Enemies[i];
                if (e == null) { sb.Append("N;"); continue; }
                int intentCount = 0;
                int intentDmg = 0;
                try
                {
                    if (e.Monster != null && e.Monster.NextMove != null && e.Monster.NextMove.Intents != null)
                    {
                        foreach (var it in e.Monster.NextMove.Intents)
                        {
                            intentCount++;
                            if (it is MegaCrit.Sts2.Core.MonsterMoves.Intents.AttackIntent && pls.Count > 0)
                            {
                                intentDmg += (int)Math.Round(LearnedValueStore.ComputeEnemyAttackIntentDamage(
                                    (MegaCrit.Sts2.Core.MonsterMoves.Intents.AttackIntent)it, pls, e, false));
                            }
                        }
                    }
                }
                catch { }
                sb.Append(i).Append(':').Append(e.IsAlive ? 1 : 0).Append(':')
                  .Append(e.CurrentHp).Append(':').Append(Math.Max(0, e.Block)).Append(':')
                  .Append(intentCount).Append(':').Append(intentDmg).Append(':');
                if (e.Powers != null)
                {
                    for (int pi = 0; pi < e.Powers.Count; pi++)
                    {
                        var pw = e.Powers[pi];
                        if (pw == null || pw.Id == null) continue;
                        sb.Append(pw.Id.Entry ?? "").Append('=').Append(pw.Amount).Append(',');
                    }
                }
                sb.Append(';');
            }
            return sb.ToString();
        }

        private static string BuildActorPowersSignature(Player p)
        {
            if (p == null || p.Creature == null) return "";
            var sb = new System.Text.StringBuilder();
            sb.Append(p.Creature.Block).Append(':').Append(p.Creature.CurrentHp).Append(':');
            if (p.Creature.Powers != null)
            {
                for (int i = 0; i < p.Creature.Powers.Count; i++)
                {
                    var pw = p.Creature.Powers[i];
                    if (pw == null || pw.Id == null) continue;
                    sb.Append(pw.Id.Entry ?? "").Append('=').Append(pw.Amount).Append(',');
                }
            }
            if (p.PotionSlots != null)
            {
                sb.Append("|P:");
                for (int i = 0; i < p.PotionSlots.Count; i++)
                {
                    var pot = p.PotionSlots[i];
                    sb.Append(pot != null && pot.Id != null ? (pot.Id.Entry ?? "_") : "_").Append(',');
                }
            }
            if (p.PlayerCombatState != null && p.PlayerCombatState.OrbQueue != null)
            {
                var oq = p.PlayerCombatState.OrbQueue;
                sb.Append("|O:Cap=").Append(oq.Capacity).Append(",Cnt=").Append(oq.Orbs != null ? oq.Orbs.Count : 0);
                if (oq.Orbs != null)
                {
                    for (int oi = 0; oi < oq.Orbs.Count; oi++)
                    {
                        var o = oq.Orbs[oi];
                        if (o != null) sb.Append(',').Append(o.GetType().Name);
                    }
                }
            }
            return sb.ToString();
        }

        private static readonly ConcurrentDictionary<string, string> _upperEntryCache =
            new ConcurrentDictionary<string, string>(StringComparer.Ordinal);

        public static string GetCachedUpperEntry(CardModel c)
        {
            if (c == null || c.Id == null || string.IsNullOrEmpty(c.Id.Entry)) return "";
            string entry = c.Id.Entry;
            string upper;
            if (_upperEntryCache.TryGetValue(entry, out upper)) return upper;
            upper = entry.ToUpperInvariant();
            _upperEntryCache[entry] = upper;
            return upper;
        }

        private static ulong Fnv1aMix64(ulong h, ulong val)
        {
            unchecked
            {
                h ^= val & 0xFFUL; h *= 1099511628211UL;
                h ^= (val >> 8) & 0xFFUL; h *= 1099511628211UL;
                h ^= (val >> 16) & 0xFFUL; h *= 1099511628211UL;
                h ^= (val >> 24) & 0xFFUL; h *= 1099511628211UL;
                h ^= (val >> 32) & 0xFFUL; h *= 1099511628211UL;
                h ^= (val >> 40) & 0xFFUL; h *= 1099511628211UL;
                h ^= (val >> 48) & 0xFFUL; h *= 1099511628211UL;
                h ^= (val >> 56) & 0xFFUL; h *= 1099511628211UL;
                return h;
            }
        }

        private static ulong Fnv1aMixInt(ulong h, int val)
        {
            return Fnv1aMix64(h, unchecked((ulong)(uint)val));
        }

        private static ulong Fnv1aMixString(ulong h, string s)
        {
            if (string.IsNullOrEmpty(s)) return Fnv1aMixInt(h, 0);
            unchecked
            {
                for (int i = 0; i < s.Length; i++)
                {
                    h ^= (ulong)s[i];
                    h *= 1099511628211UL;
                }
                return h;
            }
        }

        private static ulong SplitMix64(ulong z)
        {
            unchecked
            {
                z = (z ^ (z >> 30)) * 0xbf58476d1ce4e5b9UL;
                z = (z ^ (z >> 27)) * 0x94d049bb133111ebUL;
                return z ^ (z >> 31);
            }
        }

        private static ulong BuildSingleCardHash(CardModel c, Player p2)
        {
            if (c == null) return 0UL;
            ulong h = 14695981039346656037UL;
            string entry = (c.Id != null) ? (c.Id.Entry ?? "") : c.GetType().Name;
            h = Fnv1aMixString(h, entry);
            h = Fnv1aMixInt(h, c.IsUpgraded ? 1 : 0);
            int effCost = 0;
            try
            {
                if (c.EnergyCost != null)
                {
                    effCost = c.EnergyCost.GetWithModifiers(MegaCrit.Sts2.Core.Entities.Cards.CostModifiers.All);
                }
            }
            catch { effCost = -1; }
            h = Fnv1aMixInt(h, effCost);
            return h;
        }

        /// <summary>
        /// Directive v1.2.1-Perf-1 (Task 3.1): Zero-allocation 64-bit FNV-1a state hash
        /// covering every dimension of BuildBeamStateKey plus actor/enemy HP/block/pile counts.
        /// </summary>
        public static long BuildBeamStateHash(CombatState cs, Player p2, BeamNode node)
        {
            unchecked
            {
                ulong h = 14695981039346656037UL;
                var sim = node != null ? node.Sim : null;
                if (sim != null)
                {
                    h = Fnv1aMixInt(h, sim.SimEnergy);
                    h = Fnv1aMixInt(h, sim.SimStars);
                    h = Fnv1aMixInt(h, sim.SimActorBlock);
                    h = Fnv1aMixInt(h, sim.SimCardsPlayedThisTurn);
                    h = Fnv1aMixInt(h, sim.SimSkillsPlayedThisTurn);
                    h = Fnv1aMixInt(h, sim.SimFreeCard ? 1 : 0);
                    h = Fnv1aMixInt(h, sim.SimBulletTimeFreeHand ? 1 : 0);
                    h = Fnv1aMixInt(h, sim.SimFreeAttack ? 1 : 0);
                    h = Fnv1aMixInt(h, sim.SimFreeSkill ? 1 : 0);
                    h = Fnv1aMixInt(h, sim.SimFreePower ? 1 : 0);
                    h = Fnv1aMixInt(h, sim.SimFreePowerCount);
                    h = Fnv1aMixInt(h, sim.SimEnergySpentThisTurn);
                    h = Fnv1aMixInt(h, sim.SimFocusDelta);
                    h = Fnv1aMixInt(h, sim.SimOrbCapacity);
                    if (sim.HasSimOrbs)
                    {
                        h = Fnv1aMixInt(h, sim.SimOrbs.Count);
                        for (int oi = 0; oi < sim.SimOrbs.Count; oi++)
                        {
                            var o = sim.SimOrbs[oi];
                            h = Fnv1aMixInt(h, (int)o.Kind);
                            h = Fnv1aMixInt(h, o.BasePassive);
                            h = Fnv1aMixInt(h, o.EvokeAccum);
                        }
                    }
                    h = Fnv1aMixInt(h, sim.SimBurstRemaining);
                    h = Fnv1aMixInt(h, sim.SimPoisonExtraTicks);
                    h = Fnv1aMixInt(h, sim.SimEnvenomAmount);
                    h = Fnv1aMixInt(h, sim.SimAccuracyAmount);
                    h = Fnv1aMixInt(h, sim.SimAfterimageAmount);
                    h = Fnv1aMixInt(h, sim.SimPhantomBladesAmount);
                    h = Fnv1aMixInt(h, sim.SimSlyFreeCardsThisTurn);
                    h = Fnv1aMixInt(h, sim.SimOstyAlive ? 1 : 0);
                    h = Fnv1aMixInt(h, sim.SimOstyHp);
                    h = Fnv1aMixInt(h, sim.SimForgeBonus);
                    h = Fnv1aMixInt(h, sim.SimFoolActive ? sim.SimArrowsReady : 0);
                    h = Fnv1aMixInt(h, sim.SimActorTaintedAdded);
                    h = Fnv1aMixInt(h, sim.SimQueenEnragedByAmalgam ? 1 : 0);
                    h = Fnv1aMixInt(h, sim.SimQuietusAmount);
                    h = Fnv1aMixInt(h, sim.SimQuietusUsed ? 1 : 0);
                    h = Fnv1aMixInt(h, sim.SimTeamBlockGained);
                    h = Fnv1aMixInt(h, sim.SimBeaconOfHopeActive ? 1 : 0);
                    int allyBlkHashSum = 0;
                    if (sim.HasSimAllyAddedBlock)
                    {
                        foreach (var abH in sim.SimAllyAddedBlock) allyBlkHashSum += Math.Max(0, abH.Value);
                    }
                    h = Fnv1aMixInt(h, allyBlkHashSum);
                    h = Fnv1aMixInt(h, sim.SimAddedWitherCount);
                    h = Fnv1aMixInt(h, sim.SimSurroundedFlipped ? 1 : 0);
                    h = Fnv1aMixInt(h, sim.SimEncoreBudgetLeft);
                    h = Fnv1aMixInt(h, sim.SimKiVerseLeft);
                    h = Fnv1aMixInt(h, sim.SimSerratedArrowsDelta);
                    h = Fnv1aMixInt(h, sim.SimExplosiveArrowsDelta);
                    h = Fnv1aMixInt(h, sim.SimAllIsWellDelta);
                    h = Fnv1aMixInt(h, sim.SimYahDelta);
                    h = Fnv1aMixInt(h, sim.SimMotifDelta);
                    h = Fnv1aMixInt(h, sim.SimMotifProccd ? 1 : 0);
                    h = Fnv1aMixInt(h, sim.SimLostLuteDelta);
                    h = Fnv1aMixInt(h, sim.SimLostLuteProccd ? 1 : 0);
                    h = Fnv1aMixInt(h, sim.SimJoyInHand);
                    h = Fnv1aMixInt(h, sim.SimSorrowInHand);
                    var rcHash5325 = LearnedValueStore.GetActiveBeamRootCache(cs);
                    if (rcHash5325 != null && rcHash5325.CrossTurnSnap != null && rcHash5325.CrossTurnSnap.IsActive)
                    {
                        int ttkCrossCount5325;
                        int crossMitMask5325;
                        CrossTurnBossPredictor5_325.ComputeBeamHashBuckets(rcHash5325.CrossTurnSnap, sim, out ttkCrossCount5325, out crossMitMask5325);
                        h = Fnv1aMixInt(h, ttkCrossCount5325);
                        h = Fnv1aMixInt(h, crossMitMask5325);
                    }
                }

                // Order-independent commutative hash of remaining hand cards (sum + xor)
                if (p2 != null && p2.PlayerCombatState != null)
                {
                    if (p2.Creature != null)
                    {
                        h = Fnv1aMixInt(h, p2.Creature.CurrentHp);
                        h = Fnv1aMixInt(h, p2.Creature.Block);
                    }
                    if (p2.PlayerCombatState.DrawPile != null && p2.PlayerCombatState.DrawPile.Cards != null)
                    {
                        h = Fnv1aMixInt(h, p2.PlayerCombatState.DrawPile.Cards.Count);
                    }
                    if (p2.PlayerCombatState.DiscardPile != null && p2.PlayerCombatState.DiscardPile.Cards != null)
                    {
                        h = Fnv1aMixInt(h, p2.PlayerCombatState.DiscardPile.Cards.Count);
                    }
                    if (p2.PlayerCombatState.Hand != null && p2.PlayerCombatState.Hand.Cards != null)
                    {
                        var cards = p2.PlayerCombatState.Hand.Cards;
                        ulong handSum = 0UL;
                        ulong handXor = 0UL;
                        int handCount = 0;
                        for (int i = 0; i < cards.Count; i++)
                        {
                            var c = cards[i];
                            if (c == null || (node != null && node.Used != null && node.Used.Contains(c))) continue;
                            if (sim != null && sim.HasSimDiscardedCards && sim.SimDiscardedCards.Contains(c)) continue;
                            ulong ch = SplitMix64(BuildSingleCardHash(c, p2));
                            handSum += ch;
                            handXor ^= ch;
                            handCount++;
                        }
                        h = Fnv1aMixInt(h, handCount);
                        h = Fnv1aMix64(h, handSum);
                        h = Fnv1aMix64(h, handXor);
                    }
                }

                if (cs != null && cs.Enemies != null && sim != null)
                {
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        var e = cs.Enemies[i];
                        if (e == null || !e.IsAlive) continue;
                        int ed = (sim.HasSimExtraDamage && sim.SimExtraDamage.ContainsKey(e)) ? sim.SimExtraDamage[e] : 0;
                        int dm = (sim.HasSimDoomAdded && sim.SimDoomAdded.ContainsKey(e)) ? sim.SimDoomAdded[e] : 0;
                        int ps = (sim.HasSimPoisonAdded && sim.SimPoisonAdded.ContainsKey(e)) ? sim.SimPoisonAdded[e] : 0;
                        int vl = (sim.HasSimAddedVulnerable && sim.SimAddedVulnerable.Contains(e)) ? 1 : 0;
                        int wk = (sim.HasSimAddedWeak && sim.SimAddedWeak.Contains(e)) ? 1 : 0;
                        int artSpent = sim.GetSimArtifactSpent(e);
                        int impProg = 0;
                        if (sim.HasSimImpaledHitProgress) sim.SimImpaledHitProgress.TryGetValue(e, out impProg);
                        int impAdded = (sim.HasSimAddedImpaled && sim.SimAddedImpaled.Contains(e)) ? 1 : 0;
                        h = Fnv1aMixInt(h, i);
                        h = Fnv1aMixInt(h, e.CurrentHp);
                        h = Fnv1aMixInt(h, e.Block);
                        h = Fnv1aMixInt(h, ed);
                        h = Fnv1aMixInt(h, dm);
                        h = Fnv1aMixInt(h, ps);
                        h = Fnv1aMixInt(h, vl);
                        h = Fnv1aMixInt(h, wk);
                        h = Fnv1aMixInt(h, artSpent);
                        h = Fnv1aMixInt(h, impProg);
                        h = Fnv1aMixInt(h, impAdded);
                    }
                }
                return (long)h;
            }
        }

        private static string BuildBeamStateKey(CombatState cs, Player p2, BeamNode node)
        {
            var sb = new System.Text.StringBuilder(128);
            var sim = node != null ? node.Sim : null;
            if (sim != null)
            {
                sb.Append(sim.SimEnergy).Append('|').Append(sim.SimStars).Append('|')
                  .Append(sim.SimActorBlock).Append('|').Append(sim.SimCardsPlayedThisTurn).Append('|')
                  .Append(sim.SimSkillsPlayedThisTurn).Append('|').Append(sim.SimFreeCard ? 1 : 0).Append('|')
                  .Append(sim.SimBulletTimeFreeHand ? 1 : 0).Append('|')
                  .Append(sim.SimFreeAttack ? 1 : 0).Append('|').Append(sim.SimFreeSkill ? 1 : 0).Append('|')
                  .Append(sim.SimFreePower ? 1 : 0).Append('|').Append(sim.SimFreePowerCount).Append('|')
                  .Append(sim.SimEnergySpentThisTurn).Append('|').Append(sim.SimFocusDelta).Append('|')
                  .Append(sim.SimOrbCapacity).Append('|');
                if (sim.SimOrbs != null)
                {
                    for (int oi = 0; oi < sim.SimOrbs.Count; oi++)
                    {
                        var o = sim.SimOrbs[oi];
                        sb.Append((int)o.Kind).Append(':').Append(o.BasePassive).Append(',').Append(o.EvokeAccum).Append('/');
                    }
                }
                sb.Append('|')
                  .Append(sim.SimBurstRemaining).Append('|')
                  .Append(sim.SimPoisonExtraTicks).Append('|').Append(sim.SimEnvenomAmount).Append('|')
                  .Append(sim.SimAccuracyAmount).Append('|').Append(sim.SimAfterimageAmount).Append('|')
                  .Append(sim.SimPhantomBladesAmount).Append('|').Append(sim.SimSlyFreeCardsThisTurn).Append('|')
                  .Append(sim.SimOstyAlive ? 1 : 0).Append('|').Append(sim.SimOstyHp).Append('|')
                  .Append(sim.SimForgeBonus).Append('|').Append(sim.SimFoolActive ? sim.SimArrowsReady : 0)
                  .Append('|').Append(sim.SimActorTaintedAdded).Append('|').Append(sim.SimQueenEnragedByAmalgam ? 1 : 0)
                  .Append('|').Append(sim.SimQuietusAmount).Append('|').Append(sim.SimQuietusUsed ? 1 : 0)
                  .Append('|').Append(sim.SimTeamBlockGained).Append('|').Append(sim.SimBeaconOfHopeActive ? 1 : 0)
                  .Append('|').Append(sim.SimAddedWitherCount).Append('|').Append(sim.SimSurroundedFlipped ? 1 : 0)
                  .Append('|').Append(sim.SimEncoreBudgetLeft).Append('|').Append(sim.SimKiVerseLeft)
                  .Append('|').Append(sim.SimSerratedArrowsDelta).Append('|').Append(sim.SimExplosiveArrowsDelta)
                  .Append('|').Append(sim.SimAllIsWellDelta).Append('|').Append(sim.SimYahDelta)
                  .Append('|').Append(sim.SimMotifDelta).Append('|').Append(sim.SimMotifProccd ? 1 : 0)
                  .Append('|').Append(sim.SimLostLuteDelta).Append('|').Append(sim.SimLostLuteProccd ? 1 : 0)
                  .Append('|').Append(sim.SimJoyInHand).Append('|').Append(sim.SimSorrowInHand);
            }
            sb.Append("#H:");
            if (p2 != null && p2.PlayerCombatState != null && p2.PlayerCombatState.Hand != null && p2.PlayerCombatState.Hand.Cards != null)
            {
                var rem = new List<string>();
                var cards = p2.PlayerCombatState.Hand.Cards;
                for (int i = 0; i < cards.Count; i++)
                {
                    var c = cards[i];
                    if (c == null || (node != null && node.Used != null && node.Used.Contains(c))) continue;
                    if (sim != null && sim.SimDiscardedCards.Contains(c)) continue;
                    rem.Add(BuildSingleCardKey(c, p2));
                }
                rem.Sort(StringComparer.Ordinal);
                for (int i = 0; i < rem.Count; i++) sb.Append(rem[i]).Append(';');
            }
            sb.Append("#E:");
            if (cs != null && cs.Enemies != null && sim != null)
            {
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    var e = cs.Enemies[i];
                    if (e == null || !e.IsAlive) continue;
                    int ed = sim.SimExtraDamage.ContainsKey(e) ? sim.SimExtraDamage[e] : 0;
                    int dm = sim.SimDoomAdded.ContainsKey(e) ? sim.SimDoomAdded[e] : 0;
                    int ps = sim.SimPoisonAdded.ContainsKey(e) ? sim.SimPoisonAdded[e] : 0;
                    int vl = sim.SimAddedVulnerable.Contains(e) ? 1 : 0;
                    int wk = sim.SimAddedWeak.Contains(e) ? 1 : 0;
                    int artSpent = sim.GetSimArtifactSpent(e);
                    int impProg = 0;
                    sim.SimImpaledHitProgress.TryGetValue(e, out impProg);
                    int impAdded = sim.SimAddedImpaled.Contains(e) ? 1 : 0;
                    sb.Append(i).Append(':').Append(ed).Append(',').Append(dm).Append(',').Append(ps).Append(',').Append(vl).Append(',').Append(wk)
                      .Append(',').Append(artSpent).Append(',').Append(impProg).Append(',').Append(impAdded).Append(';');
                }
            }
            return sb.ToString();
        }

        private static void TryApplyDebuffRespectingArtifact(
            Creature target,
            LearnedValueStore.SimCombatOverlay next,
            bool applyVuln,
            bool applyWeak)
        {
            if (target == null || next == null || (!applyVuln && !applyWeak)) return;
            int artStacks = LearnedValueStore.GetArtifactStacks(target);
            int remArt = Math.Max(0, artStacks - next.GetSimArtifactSpent(target));
            if (applyVuln)
            {
                if (remArt > 0)
                {
                    next.SpendSimArtifact(target, 1);
                    next.SimArtifactWastedDebuffCount++;
                    remArt--;
                }
                else
                {
                    next.SimAddedVulnerable.Add(target);
                }
            }
            if (applyWeak)
            {
                if (remArt > 0)
                {
                    next.SpendSimArtifact(target, 1);
                    next.SimArtifactWastedDebuffCount++;
                    remArt--;
                }
                else
                {
                    next.SimAddedWeak.Add(target);
                }
            }
        }

        /// <summary>
        /// #5.226 / #5.262b: Effective Beam expansion budget.
        /// In rendered play with HighPerformanceCombatAi=false (流畅模式), tightens node and
        /// beam width limits across ALL party sizes (2P/3P/4P: 4000 -> 600, 28 -> 10).
        /// High Performance and Headless modes keep 4000 / 28 unchanged.
        /// </summary>
        public static void GetEffectiveBeamBudget(CombatState cs, out int maxNodes, out int maxBeamWidth)
        {
            if (HeadlessClimbRuntime.IsHeadlessActive || LocalDuoHost.IsDualAiTestEnv())
            {
                maxNodes = 4000;
                maxBeamWidth = 28;
                return;
            }
            if (FlowCoordinator.IsMobilePlatform() && !FlowCoordinator.IsHighPerformanceCombatAiEffective())
            {
                maxNodes = 240;
                maxBeamWidth = 6;
                return;
            }
            if (FlowCoordinator.IsHighPerformanceCombatAiEffective())
            {
                maxNodes = 1800;
                maxBeamWidth = 20;
                return;
            }
            maxNodes = 600;
            maxBeamWidth = 10;
        }

        /// <summary>
        /// #5.262b / v1.2.1-Perf-1 / v1.2.0-M2.6 / v1.2.5: Wall-clock cap (ms) for Beam expansion.
        /// Headless/AutoTest: 0.0 (uncapped); Mobile Smooth: 12.0ms; Hybrid MP (PC): 60.0ms; Rendered HighPerf: 90.0ms; Rendered Smooth (PC): 35.0ms.
        /// </summary>
        public static double GetEffectiveBeamTimeBudgetMs()
        {
            if (HeadlessClimbRuntime.IsHeadlessActive || LocalDuoHost.IsDualAiTestEnv())
            {
                return 0.0;
            }
            if (FlowCoordinator.IsMobilePlatform() && !FlowCoordinator.IsHighPerformanceCombatAiEffective())
            {
                return 12.0;
            }
            if (HybridRoomRoster.HasHybridRealMultiplayerBots())
            {
                return 60.0;
            }
            if (FlowCoordinator.IsHighPerformanceCombatAiEffective())
            {
                return 90.0;
            }
            return 35.0;
        }

        /// <summary>
        /// #5.226 Task 2: Canonical terminal state signature for Top-K rerank deduplication.
        /// Distinct card orderings reaching the identical terminal enemy + self state collapse into one slot.
        /// </summary>
        public static string BuildCanonicalRerankStateKey(CombatState cs, Player p2, BeamNode node)
        {
            var sb = new System.Text.StringBuilder(160);
            var sim = node != null ? node.Sim : null;
            int selfHp = (p2 != null && p2.Creature != null)
                ? Math.Max(0, p2.Creature.CurrentHp - (sim != null ? sim.SimSelfHpLossFromCards : 0) - (sim != null ? sim.SimThornsSelfDamage : 0))
                : 0;
            int selfBlk = (p2 != null && p2.Creature != null ? Math.Max(0, p2.Creature.Block) : 0)
                + (sim != null ? sim.SimActorBlock : 0);
            int remEnergy = node != null ? node.Energy : 0;
            int remHand = 0;
            if (p2 != null && p2.PlayerCombatState != null && p2.PlayerCombatState.Hand != null && p2.PlayerCombatState.Hand.Cards != null)
            {
                var cards = p2.PlayerCombatState.Hand.Cards;
                for (int i = 0; i < cards.Count; i++)
                {
                    var c = cards[i];
                    if (c == null) continue;
                    if (node != null && node.Used != null && node.Used.Contains(c)) continue;
                    if (sim != null && sim.HasSimDiscardedCards && sim.SimDiscardedCards.Contains(c)) continue;
                    if (sim != null && sim.HasSimExhaustedCards && sim.SimExhaustedCards.Contains(c)) continue;
                    remHand++;
                }
            }
            sb.Append("S:").Append(selfHp).Append(',').Append(selfBlk).Append(',').Append(remEnergy).Append(',').Append(remHand);
            if (sim != null)
            {
                sb.Append(',').Append(sim.SimAddedWitherCount)
                  .Append(',').Append(sim.SimSurroundedFlipped ? 1 : 0)
                  .Append(',').Append(sim.SimEncoreBudgetLeft)
                  .Append(',').Append(sim.SimKiVerseLeft)
                  .Append(',').Append(sim.SimSerratedArrowsDelta)
                  .Append(',').Append(sim.SimExplosiveArrowsDelta)
                  .Append(',').Append(sim.SimAllIsWellDelta)
                  .Append(',').Append(sim.SimYahDelta);
            }
            if (cs != null && cs.Enemies != null)
            {
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    var e = cs.Enemies[i];
                    if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                    int addedBlk = (sim != null && sim.HasSimEnemyAddedBlock && sim.SimEnemyAddedBlock.ContainsKey(e)) ? sim.SimEnemyAddedBlock[e] : 0;
                    int rawBlk = Math.Max(0, e.Block + addedBlk)
                        + (sim != null ? LearnedValueStore.GetSimSkittishBlock(e, sim) : 0);
                    int dmg = (sim != null && sim.HasSimExtraDamage && sim.SimExtraDamage.ContainsKey(e)) ? sim.SimExtraDamage[e] : 0;
                    int absBlk = Math.Min(rawBlk, dmg);
                    int remBlk = Math.Max(0, rawBlk - absBlk);
                    int remHp = Math.Max(0, e.CurrentHp - Math.Max(0, dmg - absBlk));
                    bool activeDebuff = LearnedValueStore.IsEnemyDebuffActiveAfterSim(cs, e, sim);
                    int isVuln = (activeDebuff && (LearnedValueStore.HasPowerEntry(e, "VULNERABLE") || (sim != null && sim.HasSimAddedVulnerable && sim.SimAddedVulnerable.Contains(e)))) ? 1 : 0;
                    int isWeak = (activeDebuff && (LearnedValueStore.HasPowerEntry(e, "WEAK") || (sim != null && sim.HasSimAddedWeak && sim.SimAddedWeak.Contains(e)))) ? 1 : 0;
                    int artSpent = sim != null ? sim.GetSimArtifactSpent(e) : 0;
                    int impProg = 0;
                    if (sim != null && sim.HasSimImpaledHitProgress) sim.SimImpaledHitProgress.TryGetValue(e, out impProg);
                    sb.Append("|E").Append(i).Append(':').Append(remHp).Append(',').Append(remBlk)
                      .Append(',').Append(isVuln).Append(',').Append(isWeak)
                      .Append(',').Append(artSpent).Append(',').Append(impProg);
                }
            }
            return sb.ToString();
        }

        private static double ComputeDebuffControlMetric(CombatState cs, BeamNode node)
        {
            if (node == null || node.Sim == null) return 0.0;
            var sim = node.Sim;
            double score = 0.0;
            if (cs != null && cs.Enemies != null && (sim.HasSimAddedVulnerable || sim.HasSimAddedWeak))
            {
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    Creature e = cs.Enemies[i];
                    if (!LearnedValueStore.IsEnemyDebuffActiveAfterSim(cs, e, sim)) continue;
                    if (sim.HasSimAddedVulnerable && sim.SimAddedVulnerable.Contains(e)) score += 14.0;
                    if (sim.HasSimAddedWeak && sim.SimAddedWeak.Contains(e)) score += 12.0;
                }
            }
            if (sim.HasSimEnemyStunned) score += sim.SimEnemyStunned.Count * 22.0;
            if (sim.HasSimEnemyStrengthDelta)
            {
                foreach (var kv in sim.SimEnemyStrengthDelta)
                {
                    if (kv.Value < 0) score += (-kv.Value) * 4.0;
                }
            }
            if (sim.HasSimPoisonAdded)
            {
                foreach (var kv in sim.SimPoisonAdded)
                {
                    if (kv.Value > 0) score += kv.Value * 1.2;
                }
            }
            if (sim.HasSimDoomAdded)
            {
                foreach (var kv in sim.SimDoomAdded)
                {
                    if (kv.Value > 0) score += kv.Value * 1.0;
                }
            }
            return score;
        }

        private static bool MatchesOverblockSynergyCard(CardModel c)
        {
            if (c == null) return false;
            string token = "";
            try
            {
                if (c.Id != null && !string.IsNullOrEmpty(c.Id.Entry))
                {
                    token = SilentCardClassifier.NormalizeCardIdToken(c.Id.Entry);
                }
            }
            catch { }
            if (token == "BODY_SLAM" || token == "BLUR" || token == "BARRICADE" || token == "JUGGERNAUT")
            {
                return true;
            }
            string tname = c.GetType().Name.ToUpperInvariant();
            return tname.Contains("BODYSLAM") || tname.Contains("BODY_SLAM")
                || tname == "BLUR" || tname == "BARRICADE" || tname == "JUGGERNAUT";
        }

        internal static bool HasBlockRetentionOrConversionSynergy(Player actor, LearnedValueStore.SimCombatOverlay sim)
        {
            if (actor != null && actor.Creature != null)
            {
                try
                {
                    if (LearnedValueStore.HasPowerExact(actor.Creature, "BARRICADE_POWER", "BarricadePower")
                        || LearnedValueStore.HasPowerExact(actor.Creature, "BLUR_POWER", "BlurPower")
                        || LearnedValueStore.HasPowerExact(actor.Creature, "JUGGERNAUT_POWER", "JuggernautPower"))
                    {
                        return true;
                    }
                }
                catch { }
            }
            if (actor != null && LearnedValueStore.HasRelicExact(actor, "CALIPERS", "Calipers"))
            {
                return true;
            }
            if (sim != null)
            {
                if (sim.SimJuggernautAmount > 0) return true;
                try
                {
                    foreach (var pc in sim.SimPlayedCards)
                    {
                        if (MatchesOverblockSynergyCard(pc)) return true;
                    }
                }
                catch { }
            }
            if (actor != null && actor.PlayerCombatState != null
                && actor.PlayerCombatState.Hand != null && actor.PlayerCombatState.Hand.Cards != null)
            {
                try
                {
                    var hand = actor.PlayerCombatState.Hand.Cards;
                    for (int i = 0; i < hand.Count; i++)
                    {
                        CardModel hc = hand[i];
                        if (hc == null) continue;
                        if (sim != null && (sim.SimDiscardedCards.Contains(hc) || sim.SimExhaustedCards.Contains(hc)))
                        {
                            continue;
                        }
                        if (MatchesOverblockSynergyCard(hc))
                        {
                            return true;
                        }
                    }
                }
                catch { }
            }
            return false;
        }

        internal static bool IsPureVanillaBlockSkill(CardModel card)
        {
            if (card == null) return false;
            try
            {
                if (card.Type != MegaCrit.Sts2.Core.Entities.Cards.CardType.Skill) return false;
                var tt = card.TargetType;
                if (tt == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyAlly
                    || tt == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AllAllies
                    || tt == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyPlayer)
                {
                    return false;
                }
                bool gainsBlk = card.GainsBlock;
                if (!gainsBlk && card.DynamicVars != null && card.DynamicVars.ContainsKey("Block")
                    && card.DynamicVars["Block"] != null && card.DynamicVars["Block"].BaseValue > 0m)
                {
                    gainsBlk = true;
                }
                if (!gainsBlk) return false;
                if (CoopPhaseScheduler5_232.IsTeamSetupCard(card)) return false;
                bool dummyDrawOrEnergy;
                if (CoopPhaseScheduler5_232.ClassifyCycleCard(card, null, out dummyDrawOrEnergy)) return false;
                if (card.DynamicVars != null)
                {
                    foreach (var kv in card.DynamicVars)
                    {
                        if (string.IsNullOrEmpty(kv.Key) || kv.Value == null) continue;
                        if (kv.Value.BaseValue <= 0m) continue;
                        string ku = kv.Key.ToUpperInvariant();
                        if (ku == "BLOCK" || ku == "CALCULATIONBASE" || ku == "EXTRA") continue;
                        if (ku == "CARDS" || ku.Contains("DRAW") || ku.Contains("ENERGY")
                            || ku.Contains("WEAK") || ku.Contains("VULNERABLE")
                            || ku.Contains("POISON") || ku.Contains("DOOM")
                            || ku.Contains("DAMAGE") || ku.Contains("THORNS")
                            || ku.Contains("BLUR") || ku.Contains("STRENGTH")
                            || ku.Contains("DEXTERITY") || ku.Contains("FOCUS")
                            || ku.Contains("FORGE") || ku.Contains("STAR")
                            || ku.Contains("NEXTTURN"))
                        {
                            return false;
                        }
                    }
                }
                string idUpper = (card.Id != null && card.Id.Entry != null)
                    ? card.Id.Entry.ToUpperInvariant()
                    : card.GetType().Name.ToUpperInvariant();
                if (idUpper.Contains("SHRUG") || idUpper.Contains("BACKFLIP")
                    || idUpper.Contains("FLAME_BARRIER") || idUpper.Contains("FLAMEBARRIER")
                    || idUpper.Contains("BLUR") || idUpper.Contains("CHARGE_BATTERY")
                    || idUpper.Contains("CHARGEBATTERY") || idUpper.Contains("LEG_SWEEP")
                    || idUpper.Contains("LEGSWEEP") || idUpper.Contains("STEAM_BARRIER")
                    || idUpper.Contains("EQUILIBRIUM"))
                {
                    return false;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static int CountPureVanillaBlockSteps(List<NativePlannedAction> steps)
        {
            if (steps == null || steps.Count == 0) return 0;
            int cnt = 0;
            for (int i = 0; i < steps.Count; i++)
            {
                var st = steps[i];
                if (st != null && st.Action != null && st.Action.Kind == "play_card" && IsPureVanillaBlockSkill(st.CardModel))
                {
                    cnt++;
                }
            }
            return cnt;
        }

        internal static double ComputePureOverblockPenalty(
            double remainingIncoming,
            int baseBlock,
            int totalBlock,
            bool hasRetentionOrConversionSynergy,
            bool boardCleared,
            int pureOverblockStepCount)
        {
            if (hasRetentionOrConversionSynergy) return 0.0;
            if (totalBlock <= baseBlock) return 0.0;
            double effIncoming = boardCleared ? 0.0 : Math.Max(0.0, remainingIncoming);
            double excessBlock = Math.Max(0.0, (double)totalBlock - effIncoming);
            if (excessBlock <= 0.0) return 0.0;
            double pureExcess = Math.Min(excessBlock, (double)(totalBlock - baseBlock));
            double rawPenalty = pureExcess * 0.45;
            double stepCap = (pureOverblockStepCount > 0 ? pureOverblockStepCount : 1) * 5.5;
            return Math.Min(rawPenalty, stepCap);
        }

        internal static double ComputeEffectiveDefenseBlockCredit(
            double remainingIncoming,
            int baseBlock,
            int simActorBlock,
            bool hasRetentionOrConversionSynergy)
        {
            if (simActorBlock <= 0) return 0.0;
            if (hasRetentionOrConversionSynergy) return (double)simActorBlock;
            double neededGain = Math.Max(0.0, remainingIncoming - Math.Max(0, baseBlock));
            return Math.Min(neededGain, (double)simActorBlock);
        }

        /// <summary>
        /// Computes incremental damage blocked this turn after deducting existing baseBlock from remainingIncoming.
        /// Prevents pure overflow block from being double-counted as useful mitigation.
        /// </summary>
        internal static double ComputeIncrementalBlockedDamage(
            double remainingIncoming,
            int baseBlock,
            int effectivePostThornsBlock)
        {
            int safeBase = Math.Max(0, baseBlock);
            double unmetIncoming = Math.Max(0.0, remainingIncoming - safeBase);
            double addedBlock = Math.Max(0.0, effectivePostThornsBlock - safeBase);
            return Math.Min(unmetIncoming, addedBlock);
        }

        internal static void ComputeActorCombatOutcomeSummary(
            CombatState cs,
            Player actor,
            LearnedValueStore.SimCombatOverlay sim,
            out double remainingIncoming,
            out double netLoss,
            out bool fatalSelfHarm,
            out double totalDamage,
            out int kills,
            out int totalBlock)
        {
            remainingIncoming = 0.0;
            netLoss = 0.0;
            fatalSelfHarm = false;
            totalDamage = 0.0;
            kills = 0;
            totalBlock = (actor != null && actor.Creature != null) ? Math.Max(0, actor.Creature.Block) : 0;
            if (sim != null) totalBlock += Math.Max(0, sim.SimActorBlock);

            int actorHp = (actor != null && actor.Creature != null) ? actor.Creature.CurrentHp : 50;
            int selfLoss = (sim != null) ? sim.SimSelfHpLossFromCards : 0;
            if (selfLoss > 0 && actorHp - selfLoss <= 0)
            {
                fatalSelfHarm = true;
            }

            bool actorIntangible = (actor != null && actor.Creature != null && LearnedValueStore.HasPowerExact(actor.Creature, "INTANGIBLE_POWER", "IntangiblePower"))
                || (sim != null && sim.SimActorIntangible);
            int actorHardToKill = (actor != null && actor.Creature != null)
                ? LearnedValueStore.GetPowerAmountExact(actor.Creature, "HARD_TO_KILL_POWER", "HardToKillPower")
                : 0;
            int actorBuffer = ((actor != null && actor.Creature != null) ? LearnedValueStore.GetPowerAmountExact(actor.Creature, "BUFFER_POWER", "BufferPower") : 0)
                + (sim != null ? sim.SimActorBufferDelta : 0);

            double poweredIncoming = 0.0;
            double unpoweredIncoming = 0.0;
            int aliveEnemies = 0;
            bool infestedAlive = false;

            if (cs != null && cs.Enemies != null)
            {
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    Creature e = cs.Enemies[i];
                    if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                    int addedSimBlk = (sim != null && sim.SimEnemyAddedBlock.ContainsKey(e)) ? sim.SimEnemyAddedBlock[e] : 0;
                    int rawHp = e.CurrentHp + Math.Max(0, e.Block + addedSimBlk)
                        + (sim != null ? LearnedValueStore.GetSimSkittishBlock(e, sim) : 0)
                        + (sim != null ? LearnedValueStore.GetSimCrabRageBlock(e, sim) : 0);
                    int shellRem = LearnedValueStore.GetHardenedShellRemaining(e, sim);
                    if (shellRem >= 0 && shellRem < 900 && e.CurrentHp > shellRem) rawHp = 4096;
                    int extraDmg = (sim != null && sim.SimExtraDamage.ContainsKey(e)) ? sim.SimExtraDamage[e] : 0;
                    totalDamage += Math.Min(rawHp, extraDmg);

                    int totalDoom = LearnedValueStore.GetCreatureTotalDoom(e, sim);
                    int totalPoison = LearnedValueStore.EstimatePoisonDamageNextTurn(e, sim);
                    int remHp = rawHp - extraDmg;
                    bool doomed = (remHp <= 0) || (remHp > 0 && remHp <= (totalDoom + totalPoison));
                    if (doomed)
                    {
                        bool blocksDeath = false;
                        bool spawns = false;
                        double eds = 0.0;
                        LearnedValueStore.EvaluatePowerDeathImpact(cs, e, sim, out blocksDeath, out spawns, out eds);
                        if (blocksDeath || spawns)
                        {
                            infestedAlive = true;
                            doomed = false;
                        }
                    }
                    if (doomed)
                    {
                        if (!LearnedValueStore.HasIllusionPower(e)) kills++;
                        continue;
                    }
                    if (sim != null && sim.SimEnemyStunned.Contains(e)) continue;
                    aliveEnemies++;

                    bool existingWeak = LearnedValueStore.HasPowerEntry(e, "WEAK");
                    bool simWeak = sim != null && sim.SimAddedWeak.Contains(e) && !existingWeak;
                    int simStrGain = (sim != null && sim.SimEnemyStrengthDelta.ContainsKey(e)) ? sim.SimEnemyStrengthDelta[e] : 0;
                    int simCrabStr = sim != null ? LearnedValueStore.GetSimCrabRageStrength(e, sim) : 0;
                    bool simShrunk = sim != null && sim.SimEnemyShrunk.Contains(e);
                    try
                    {
                        if (e.Monster != null && e.Monster.NextMove != null && e.Monster.NextMove.Intents != null)
                        {
                            foreach (var intent in e.Monster.NextMove.Intents)
                            {
                                var ai = intent as MegaCrit.Sts2.Core.MonsterMoves.Intents.AttackIntent;
                                if (ai == null) continue;
                                int hits = Math.Max(1, ai.Repeats);
                                bool baseHasWeak = existingWeak && e.CombatState != null;
                                bool ignoreBack, forceBack;
                                Act2HiveSemantics.ResolveSimBackAttackFlags(cs, actor, e, sim, out ignoreBack, out forceBack);
                                double baseNoSimWeak = LearnedValueStore.ComputeEnemyAttackIntentDamageForActor(ai, actor, cs, e, false, true, ignoreBack, forceBack);
                                int actorTaintedOut = sim != null ? Math.Max(0, sim.SimActorTaintedAdded) : 0;
                                poweredIncoming += LearnedValueStore.ApplyCombatAttackIntentModifiers(
                                    baseNoSimWeak, hits, simCrabStr + simStrGain, simWeak, existingWeak, simShrunk, actorIntangible, actorHardToKill, baseHasWeak, actorTaintedOut);
                            }
                        }
                    }
                    catch { }
                }
            }

            bool boardCleared = (aliveEnemies == 0 && !infestedAlive);
            if (boardCleared)
            {
                remainingIncoming = 0.0;
                netLoss = 0.0;
                return;
            }

            remainingIncoming = poweredIncoming;
            if (actorBuffer > 0 && remainingIncoming > 0.0)
            {
                double bufSave = Math.Min(remainingIncoming, actorBuffer * 10.0);
                remainingIncoming = Math.Max(0.0, remainingIncoming - bufSave);
                poweredIncoming = Math.Max(0.0, poweredIncoming - bufSave);
            }
            if (actor != null && actor.Creature != null)
            {
                int constrictTerm = LearnedValueStore.GetConstrictAmount(actor.Creature);
                if (constrictTerm > 0) { remainingIncoming += constrictTerm; unpoweredIncoming += constrictTerm; }
                int disintTerm = LearnedValueStore.GetDisintegrationAmount(actor.Creature);
                if (disintTerm > 0) { remainingIncoming += disintTerm; unpoweredIncoming += disintTerm; }
                if (LearnedValueStore.HasPowerExact(actor.Creature, "GUARDED_POWER", "GuardedPower"))
                {
                    poweredIncoming = Math.Ceiling(poweredIncoming * 0.5);
                    unpoweredIncoming = Math.Ceiling(unpoweredIncoming * 0.5);
                    remainingIncoming = poweredIncoming + unpoweredIncoming;
                }
                Player coverMate = LearnedValueStore.FindTeammatePlayer(cs, actor);
                if (coverMate != null && coverMate.Creature != null && coverMate.Creature.IsAlive && coverMate.Creature.CurrentHp > 0
                    && LearnedValueStore.HasPowerExact(actor.Creature, "COVERED_POWER", "CoveredPower"))
                {
                    poweredIncoming = 0.0;
                    unpoweredIncoming = 0.0;
                    remainingIncoming = 0.0;
                }
            }

            if (sim != null)
            {
                int orbBlk = 0;
                double orbDmg = 0.0;
                double orbNext = 0.0;
                LearnedValueStore.ComputeEndOfTurnOrbPassives(actor, cs, sim, out orbBlk, out orbDmg, out orbNext);
                totalBlock += orbBlk;
                totalDamage += orbDmg;
            }
            int thornsSelf = (sim != null) ? Math.Max(0, sim.SimThornsSelfDamage) : 0;
            int thornsAbsorbedByBlk = Math.Min(totalBlock, thornsSelf);
            int effectiveBlk = Math.Max(0, totalBlock - thornsAbsorbedByBlk);
            int thornsDirectHpLoss = Math.Max(0, thornsSelf - thornsAbsorbedByBlk);

            double blockPool = effectiveBlk;
            double poweredUsedByBlk = Math.Min(poweredIncoming, blockPool);
            blockPool -= poweredUsedByBlk;
            double unpoweredUsedByBlk = Math.Min(unpoweredIncoming, blockPool);
            double unblockedPowered = Math.Max(0.0, poweredIncoming - poweredUsedByBlk);
            double unblockedUnpowered = Math.Max(0.0, unpoweredIncoming - unpoweredUsedByBlk);
            int ostyHp = (sim != null && sim.SimOstyAlive) ? Math.Max(0, sim.SimOstyHp) : 0;
            int ostyAbsorbed = (int)Math.Min(unblockedPowered, (double)ostyHp);
            netLoss = Math.Max(0.0, unblockedPowered - ostyAbsorbed) + unblockedUnpowered + thornsDirectHpLoss;
        }

        private static double ComputeDefenseSupportMetric(CombatState cs, Player p2, BeamNode node)
        {
            if (node == null || node.Sim == null) return 0.0;
            var sim = node.Sim;
            bool hasSynergy = HasBlockRetentionOrConversionSynergy(p2, sim);
            int baseBlk = (p2 != null && p2.Creature != null) ? Math.Max(0, p2.Creature.Block) : 0;
            double effectiveBlockGain;
            if (hasSynergy)
            {
                effectiveBlockGain = (double)sim.SimActorBlock;
            }
            else
            {
                double actorIncoming;
                double ignoredNet;
                bool ignoredFatal;
                double ignoredDmg;
                int ignoredKills;
                int ignoredBlk;
                ComputeActorCombatOutcomeSummary(cs, p2, sim, out actorIncoming, out ignoredNet, out ignoredFatal, out ignoredDmg, out ignoredKills, out ignoredBlk);
                effectiveBlockGain = ComputeEffectiveDefenseBlockCredit(actorIncoming, baseBlk, sim.SimActorBlock, false);
            }
            int singleAllyBlkMetric = 0;
            if (sim.SimAllyAddedBlock != null)
            {
                foreach (var abM in sim.SimAllyAddedBlock) singleAllyBlkMetric += Math.Max(0, abM.Value);
            }
            return effectiveBlockGain * 1.5
                + (sim.SimTeamBlockGained + singleAllyBlkMetric) * 2.0
                + sim.SimAllySupportValue * 3.0
                - sim.SimThornsSelfDamage * 2.0
                - sim.SimSelfHpLossFromCards * 2.0;
        }

        /// <summary>
        /// #5.226 Task 2: Deduplicates candidate BeamNodes by canonical terminal state and fills
        /// Top-K (default 12): Top-8 by NNUE/terminal score + up to 4 diversity slots
        /// (<= 2 Debuff/Weak/Vuln control + <= 2 Defense/Low-Damage/Ally-Support).
        /// </summary>
        public static List<BeamNode> SelectTopKDiverseCandidates(
            CombatState cs,
            Player p2,
            int startEnergy,
            List<BeamNode> allCandidateNodes,
            BeamNode rootNode,
            out List<double> outNnueScores,
            int k = 12)
        {
            outNnueScores = new List<double>();
            var dedup = new Dictionary<string, KeyValuePair<BeamNode, double>>(StringComparer.Ordinal);
            var pool = new List<BeamNode>();
            if (rootNode != null) pool.Add(rootNode);
            if (allCandidateNodes != null)
            {
                for (int i = 0; i < allCandidateNodes.Count; i++)
                {
                    if (allCandidateNodes[i] != null) pool.Add(allCandidateNodes[i]);
                }
            }
            for (int i = 0; i < pool.Count; i++)
            {
                var node = pool[i];
                double sc = GetCachedTerminalBeamScore(cs, p2, startEnergy, node);
                string key = BuildCanonicalRerankStateKey(cs, p2, node);
                KeyValuePair<BeamNode, double> existing;
                if (!dedup.TryGetValue(key, out existing) || sc > existing.Value)
                {
                    dedup[key] = new KeyValuePair<BeamNode, double>(node, sc);
                }
            }

            var ranked = new List<KeyValuePair<BeamNode, double>>(dedup.Values);
            ranked.Sort(delegate(KeyValuePair<BeamNode, double> a, KeyValuePair<BeamNode, double> b)
            {
                return b.Value.CompareTo(a.Value);
            });

            var selected = new List<BeamNode>();
            var usedIdx = new HashSet<int>();
            int coreLimit = Math.Min(Math.Min(8, k), ranked.Count);
            for (int i = 0; i < coreLimit; i++)
            {
                selected.Add(ranked[i].Key);
                outNnueScores.Add(ranked[i].Value);
                usedIdx.Add(i);
            }

            // Diversity slots: <= 2 Debuff/Control lines
            int debuffAdded = 0;
            while (selected.Count < k && debuffAdded < 2)
            {
                int bestI = -1;
                double bestM = 0.0;
                for (int i = 0; i < ranked.Count; i++)
                {
                    if (usedIdx.Contains(i)) continue;
                    double m = ComputeDebuffControlMetric(cs, ranked[i].Key);
                    if (m > bestM)
                    {
                        bestM = m;
                        bestI = i;
                    }
                }
                if (bestI < 0) break;
                usedIdx.Add(bestI);
                selected.Add(ranked[bestI].Key);
                outNnueScores.Add(ranked[bestI].Value);
                debuffAdded++;
            }

            // Diversity slots: <= 2 Defense/Low-Incoming/Ally-Support lines
            int defAdded = 0;
            while (selected.Count < k && defAdded < 2)
            {
                int bestI = -1;
                double bestM = 0.0;
                for (int i = 0; i < ranked.Count; i++)
                {
                    if (usedIdx.Contains(i)) continue;
                    double m = ComputeDefenseSupportMetric(cs, p2, ranked[i].Key);
                    if (m > bestM)
                    {
                        bestM = m;
                        bestI = i;
                    }
                }
                if (bestI < 0) break;
                usedIdx.Add(bestI);
                selected.Add(ranked[bestI].Key);
                outNnueScores.Add(ranked[bestI].Value);
                defAdded++;
            }

            // Fill remaining slots up to k by NNUE score
            for (int i = 0; i < ranked.Count && selected.Count < k; i++)
            {
                if (usedIdx.Contains(i)) continue;
                usedIdx.Add(i);
                selected.Add(ranked[i].Key);
                outNnueScores.Add(ranked[i].Value);
            }
            return selected;
        }

        public static string BuildHandEnchantmentLegendText(Player actor)
        {
            if (actor == null || actor.PlayerCombatState == null || actor.PlayerCombatState.Hand == null || actor.PlayerCombatState.Hand.Cards == null)
                return "";
            var cards = actor.PlayerCombatState.Hand.Cards;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<string>();
            for (int i = 0; i < cards.Count; i++)
            {
                var c = cards[i];
                if (c == null || c.Enchantment == null) continue;
                string summary = LearnedValueStore.GetLocalizedEnchantmentSummary(c.Enchantment);
                if (string.IsNullOrEmpty(summary)) continue;
                if (seen.Add(summary))
                {
                    list.Add(summary);
                }
            }
            if (list.Count == 0) return "";
            return string.Join("; ", list);
        }

        /// <summary>
        /// #5.163: true "nothing left to do" check. Zero energy is NOT the end of the turn while a
        /// 0-cost card is still playable in hand.
        /// </summary>
        private static bool HasAnyPlayableCard(Player actor)
        {
            if (actor == null || actor.PlayerCombatState == null) return false;
            var hand = actor.PlayerCombatState.Hand;
            if (hand == null || hand.Cards == null) return false;
            int energy = actor.PlayerCombatState.Energy;
            for (int i = 0; i < hand.Cards.Count; i++)
            {
                CardModel c = hand.Cards[i];
                if (c == null) continue;
                bool playable = false;
                try { playable = TestPlayableOverride != null ? TestPlayableOverride(c) : TurnCoordinator.CheckIsPlayable(c); }
                catch { }
                if (!playable) continue;
                int cost = 0;
                try { cost = Math.Max(0, LearnedValueStore.GetEffectiveCardEnergyCost(c, actor)); }
                catch { cost = c.EnergyCost != null && c.EnergyCost.CostsX ? 0 : 1; }
                if (cost <= energy) return true;
            }
            return false;
        }

        private static bool IsTurnReadyToEnd(CombatState cs, Player actor)
        {
            try
            {
                if (CombatManager.Instance != null && CombatManager.Instance.IsPlayerReadyToEndTurn(actor)) return true;
            }
            catch { }
            return !HasAnyPlayableCard(actor);
        }

        /// <summary>
        /// #5.163: Defect orb composition and Fool arrow/melody/Sorrow-Joy state must invalidate the
        /// live [F6] plan mid-turn, not only hand/energy/enemy changes.
        /// </summary>
        private static string BuildLiveExtraStateSignature(Player p)
        {
            var sb = new System.Text.StringBuilder();
            try { sb.Append("|Orb:").Append(LearnedValueStore.BuildOrbSummaryText(p)); }
            catch { }
            try
            {
                // The tracker is global, so note/arrow transitions must invalidate the live plan even
                // when the local player object has not yet been classified as Fool on a new page.
                FoolShadowState f = (p != null && FoolCombatTracker.IsFoolPlayer(p))
                    ? FoolCombatTracker.GetSnapshot(null, p) : FoolCombatTracker.GetSnapshot();
                if (f != null)
                {
                    sb.Append("|Fool:A").Append(f.ArrowsReady).Append('/').Append(f.ArrowsMax)
                      .Append(",D").Append(f.ArrowsDestroyed ? 1 : 0)
                      .Append(",W").Append(f.WahCount).Append(",C").Append(f.ChoCount).Append(",K").Append(f.KiCount)
                      .Append(",M").Append(f.MelodiesThisTurn)
                      .Append(",S").Append(f.SorrowHand).Append(",J").Append(f.JoyHand);
                }
                if (p != null && p.PlayerCombatState != null && p.PlayerCombatState.Arrows != null)
                {
                    for (int i = 0; i < p.PlayerCombatState.Arrows.Count; i++)
                    {
                        var slot = p.PlayerCombatState.Arrows[i];
                        sb.Append(",Slot").Append(i).Append('=').Append(slot == null ? "N" : slot.Status.ToString());
                    }
                }
            }
            catch { }
            return sb.ToString();
        }

        public static void SyncSnapshotLiveMetrics(SearchTreeDebugSnapshot snap, CombatState cs, Player actor)
        {
            SyncSnapshotLiveMetrics(snap, cs, actor, null);
        }

        public static void SyncSnapshotLiveMetrics(SearchTreeDebugSnapshot snap, CombatState cs, Player actor, string phaseStatus)
        {
            if (snap == null || cs == null || actor == null) return;
            EnsureRoundTracked(cs);
            bool isDead = (actor.Creature == null || !actor.Creature.IsAlive || actor.Creature.CurrentHp <= 0);
            int curEnergy = (actor.PlayerCombatState != null) ? actor.PlayerCombatState.Energy : 0;
            int curStars = LearnedValueStore.GetActorAvailableStars(actor, null);
            bool ostyAlive = LearnedValueStore.GetActorOstyAlive(actor, null);
            int ostyHp = LearnedValueStore.GetActorOstyHp(actor, null);
            int totalDoom = 0;
            if (cs.Enemies != null)
            {
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    if (cs.Enemies[i] != null && cs.Enemies[i].IsAlive) totalDoom += LearnedValueStore.GetCreatureTotalDoom(cs.Enemies[i], null);
                }
            }
            string newEnemySummary = BuildEnemySummaryText(cs);
            string newActorPowers = LearnedValueStore.BuildActorPowersSummaryText(actor);
            string newEnemyPowers = LearnedValueStore.BuildEnemyPowersExplainText(cs);
            string newHandEnchant = BuildHandEnchantmentLegendText(actor);
            string newOrbSummary = LearnedValueStore.BuildOrbSummaryText(actor);
            string newPhaseStatus = phaseStatus != null ? phaseStatus : (snap.PhaseStatus ?? "");
            bool newEndedOrDead;
            string newStatusNote;
            if (isDead)
            {
                newEndedOrDead = true;
                newStatusNote = "[已阵亡]";
            }
            else if (snap.TopLines.Count > 0 && IsTurnReadyToEnd(cs, actor))
            {
                // #5.163: 0 energy with a playable 0-cost card is NOT "turn complete".
                newEndedOrDead = true;
                newStatusNote = "[本回合行动已完成] (即将进入下回合)";
            }
            else
            {
                newEndedOrDead = false;
                newStatusNote = "";
            }

            bool changed = !object.ReferenceEquals(snap.CombatRef, cs)
                || snap.RoundNumber != cs.RoundNumber
                || snap.RemainingEnergy != curEnergy
                || snap.Stars != curStars
                || snap.OstyAlive != ostyAlive
                || snap.OstyHp != ostyHp
                || snap.TotalEnemyDoom != totalDoom
                || snap.IsDead != isDead
                || snap.IsEndedOrDead != newEndedOrDead
                || !string.Equals(snap.StatusNote ?? "", newStatusNote, StringComparison.Ordinal)
                || !string.Equals(snap.PhaseStatus ?? "", newPhaseStatus, StringComparison.Ordinal)
                || !string.Equals(snap.EnemySummaryText ?? "", newEnemySummary, StringComparison.Ordinal)
                || !string.Equals(snap.ActorPowersSummaryText ?? "", newActorPowers, StringComparison.Ordinal)
                || !string.Equals(snap.EnemyPowersExplainText ?? "", newEnemyPowers, StringComparison.Ordinal)
                || !string.Equals(snap.HandEnchantmentLegendText ?? "", newHandEnchant, StringComparison.Ordinal)
                || !string.Equals(snap.OrbSummaryText ?? "", newOrbSummary, StringComparison.Ordinal);

            snap.CombatRef = cs;
            snap.RemainingEnergy = curEnergy;
            snap.Stars = curStars;
            snap.OstyAlive = ostyAlive;
            snap.OstyHp = ostyHp;
            snap.TotalEnemyDoom = totalDoom;
            snap.EnemySummaryText = newEnemySummary;
            snap.ActorPowersSummaryText = newActorPowers;
            snap.EnemyPowersExplainText = newEnemyPowers;
            snap.HandEnchantmentLegendText = newHandEnchant;
            snap.OrbSummaryText = newOrbSummary;
            snap.PhaseStatus = newPhaseStatus;
            snap.IsDead = isDead;
            snap.IsEndedOrDead = newEndedOrDead;
            snap.StatusNote = newStatusNote;
            if (changed)
            {
                snap.CapturedAtTicks = DateTime.UtcNow.Ticks;
                System.Threading.Interlocked.Increment(ref SnapshotVersion);
            }
        }

        public static void PreviewLiveSnapshot(CombatState cs, Player actor)
        {
            if (cs == null || actor == null || actor.PlayerCombatState == null) return;
            EnsureRoundTracked(cs);
            string actorTag = ResolveActorTag(cs, actor);
            bool isDead = (actor.Creature == null || !actor.Creature.IsAlive || actor.Creature.CurrentHp <= 0);
            if (isDead)
            {
                var deadSnap = new SearchTreeDebugSnapshot
                {
                    CombatRef = cs,
                    ActorTag = actorTag,
                    CharacterId = (actor.Character != null && actor.Character.Id != null) ? (actor.Character.Id.Entry ?? "") : "",
                    CharacterTitle = LearnedValueStore.GetLocalizedCharacterTitle(actor),
                    RoundNumber = cs.RoundNumber,
                    IsDead = true,
                    IsEndedOrDead = true,
                    StatusNote = "[已阵亡]",
                    PhaseStatus = "已阵亡",
                    EnemySummaryText = BuildEnemySummaryText(cs),
                    ActorPowersSummaryText = LearnedValueStore.BuildActorPowersSummaryText(actor),
                    EnemyPowersExplainText = LearnedValueStore.BuildEnemyPowersExplainText(cs),
                    CapturedAtTicks = DateTime.UtcNow.Ticks
                };
                LatestSnapshotByPlayer[actorTag] = deadSnap;
                LatestSnapshot = deadSnap;
                System.Threading.Interlocked.Increment(ref SnapshotVersion);
                return;
            }

            var hand = actor.PlayerCombatState.Hand;
            int handCount = (hand != null && hand.Cards != null) ? hand.Cards.Count : 0;
            SearchTreeDebugSnapshot existingNonEmpty = null;
            bool hasSameRoundPlan = LastNonEmptySnapshotByPlayer.TryGetValue(actorTag, out existingNonEmpty)
                && existingNonEmpty != null && existingNonEmpty.CombatRef == cs && existingNonEmpty.RoundNumber == cs.RoundNumber;

            if (handCount == 0)
            {
                // #5.155 Never capture/cache an empty [本回合已结束] placeholder before draw!
                if (hasSameRoundPlan)
                {
                    SyncSnapshotLiveMetrics(existingNonEmpty, cs, actor);
                    existingNonEmpty.IsDead = false;
                    existingNonEmpty.IsEndedOrDead = true;
                    existingNonEmpty.StatusNote = "[本回合行动已完成]";
                    LatestSnapshotByPlayer[actorTag] = existingNonEmpty;
                }
                return;
            }

            int curEnergy = actor.PlayerCombatState.Energy;
            int curStars = LearnedValueStore.GetActorAvailableStars(actor, null);
            var handCardKeys = new List<string>(handCount);
            for (int hi = 0; hi < handCount; hi++)
            {
                handCardKeys.Add(BuildSingleCardKey(hand.Cards[hi], actor));
            }
            string enemiesSig = BuildEnemiesSignature(cs);
            string powersSig = BuildActorPowersSignature(actor);
            int execSteps = 0;
            ExecutedStepsThisTurnByPlayer.TryGetValue(actorTag, out execSteps);
            string prevSig = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(cs) + "|" + cs.RoundNumber
                + "|" + curEnergy + "|" + curStars + "|" + string.Join(";", handCardKeys) + "|" + enemiesSig + "|" + powersSig
                + "|S:" + execSteps + BuildLiveExtraStateSignature(actor);

            string lastPrevSig;
            SearchTreeDebugSnapshot existingLatest = null;
            if (_lastPreviewFingerprintByActor.TryGetValue(actorTag, out lastPrevSig)
                && string.Equals(lastPrevSig, prevSig, StringComparison.Ordinal)
                && LatestSnapshotByPlayer.TryGetValue(actorTag, out existingLatest)
                && existingLatest != null && existingLatest.CombatRef == cs && existingLatest.RoundNumber == cs.RoundNumber)
            {
                SyncSnapshotLiveMetrics(existingLatest, cs, actor);
                if (hasSameRoundPlan) SyncSnapshotLiveMetrics(existingNonEmpty, cs, actor);
                return;
            }

            _lastPreviewFingerprintByActor[actorTag] = prevSig;
            new NativeTacticalRlEngine().DecideLiveDetailedCore(cs, actor, true);
            if (LastNonEmptySnapshotByPlayer.TryGetValue(actorTag, out existingNonEmpty)
                && existingNonEmpty != null && existingNonEmpty.CombatRef == cs && existingNonEmpty.RoundNumber == cs.RoundNumber)
            {
                SyncSnapshotLiveMetrics(existingNonEmpty, cs, actor);
            }
        }

        public enum TimeSliceSearchStatus
        {
            Idle = 0,
            InProgress = 1,
            Completed = 2,
            Aborted = 3
        }

        public sealed class BeamTimeSliceState
        {
            // Invalidation / cache anchors
            public string ActorTag;
            public ulong BotNetId;
            public CombatState CombatRef;
            public int RoundNumber;
            public int CombatGen;
            public int CoopStateVersion;
            public string ExactSig;
            public string EnemiesSig;
            public string PowersSig;
            public string BbSig;
            public List<string> HandCardKeys;
            public int CurEnergy;
            public int CurStars;
            public int StartEnergy;
            public bool IsReadOnlyPreview;

            // Cross-frame restore context
            public LearnedValueStore.BeamRootEncounterCache RootCache;

            // Search cursor & intermediate state
            public int Depth;
            public int MaxDepth;
            public int Bi;
            public List<BeamNode> Beam;
            public List<BeamNode> NextBeam;
            public BeamNode RootNode;
            public BeamNode BestComplete;
            public double BestCompleteTerminal;
            public List<BeamNode> AllCandidateNodes;
            public Dictionary<long, double> VisitedStates;
            public int NodesEvaluated;
            public int MaxBeamNodes;
            public int MaxBeamWidth;
            public double SmoothTimeBudgetMs;
            public bool EnforceLegacyWallCap;
            public bool IsMobileSmooth;
            public bool BeamTimeBudgetHit;
            public double TotalElapsedMs;
            public int SliceCount;
            public int MaxTotalSlices;
            public double MaxTotalComputeMs;
            public bool HitBudgetOrCap;
            public double CreatedAtSec;
            public double LastTickAtSec;

            // Outputs
            public TimeSliceSearchStatus Status;
            public List<NativePlannedAction> ResultPlan;
        }

        private LearnedValueStore.SimCombatOverlay BuildRootSimOverlay(CombatState cs, Player p2)
        {
            var rootSim = new LearnedValueStore.SimCombatOverlay { SimEnergy = p2.PlayerCombatState.Energy };
            // #5.147: seed the Silent state from the live board so the very first simulated card
            // is already scored with Accelerant / Envenom / Accuracy / PhantomBlades / Burst live.
            try
            {
                if (p2.Creature != null)
                {
                    rootSim.SimPoisonExtraTicks = LearnedValueStore.GetPowerAmount(p2.Creature, "ACCELERANT");
                    rootSim.SimEnvenomAmount = LearnedValueStore.GetPowerAmount(p2.Creature, "ENVENOM");
                    rootSim.SimAccuracyAmount = LearnedValueStore.GetPowerAmount(p2.Creature, "ACCURACY");
                    rootSim.SimAfterimageAmount = LearnedValueStore.GetPowerAmount(p2.Creature, "AFTERIMAGE");
                    rootSim.SimPhantomBladesAmount = LearnedValueStore.GetPowerAmount(p2.Creature, "PHANTOM_BLADES");
                    // #5.176: seed the PhantomBlades gate from LIVE History.CardPlaysFinished so
                    // the first simulated Shiv already knows whether this turn's +Amount is spent.
                    int shivThisTurn, shivThisCombat;
                    LearnedValueStore.CountPlayedShivsFromHistory(p2, out shivThisTurn, out shivThisCombat);
                    rootSim.SimShivsPlayedThisTurn = shivThisTurn;
                    rootSim.SimShivsPlayedThisCombat = shivThisCombat;
                    if (!ObserverMode.IsObserverOnlyActive() && cs != null && cs.Players != null && cs.Players.Count >= 2)
                    {
                        int rootCardsTurn, rootAttacksTurn, rootSkillsTurn;
                        LearnedValueStore.CountPlayedCardsByTypeFromHistory(cs, p2, out rootCardsTurn, out rootAttacksTurn, out rootSkillsTurn);
                        rootSim.SimCardsPlayedThisTurn = rootCardsTurn;
                        rootSim.SimRootCardsPlayedThisTurn = rootCardsTurn;
                        rootSim.SimAttacksPlayedThisTurn = rootAttacksTurn;
                        rootSim.SimRootAttacksPlayedThisTurn = rootAttacksTurn;
                        rootSim.SimSkillsPlayedThisTurn = rootSkillsTurn;
                        rootSim.SimRootSkillsPlayedThisTurn = rootSkillsTurn;
                    }
                    rootSim.SimBurstRemaining = LearnedValueStore.GetPowerAmount(p2.Creature, "BURST");
                    rootSim.SimBurstActive = rootSim.SimBurstRemaining > 0;
                    rootSim.SimSeekingEdge = LearnedValueStore.HasPowerExact(p2.Creature, "SEEKING_EDGE_POWER", "SeekingEdgePower");
                    rootSim.SimFreeCardStacks = LearnedValueStore.GetPowerAmountExact(p2.Creature, "FREE_CARD_POWER", "FreeCardPower");
                    rootSim.SimSignalBoostLeft = LearnedValueStore.GetPowerAmountExact(p2.Creature, "SIGNAL_BOOST_POWER", "SignalBoostPower");
                    rootSim.SimKiVerseLeft = LearnedValueStore.GetPowerAmountExact(p2.Creature, "KI_VERSE_POWER", "KiVersePower");
                    var encPw = LearnedValueStore.FindPowerExact(p2.Creature, "EncorePower");
                    if (encPw != null && encPw.Amount > 0)
                    {
                        int playsRem = (int)LearnedValueStore.ReadPowerDynamicDouble(encPw, "PlaysRemaining", encPw.Amount);
                        rootSim.SimEncoreBudgetLeft = Math.Max(0, playsRem);
                    }
                }
                rootSim.SimStars = LearnedValueStore.GetActorAvailableStars(p2, null);
                rootSim.SimOstyAlive = LearnedValueStore.GetActorOstyAlive(p2, null);
                rootSim.SimOstyHp = LearnedValueStore.GetActorOstyHp(p2, null);
                // #5.191: seed the simulated MaxHp so PROTECTOR sees the live body plus any
                // summons this sequence performs; the growth counter starts at zero per turn.
                rootSim.SimOstyMaxHp = LearnedValueStore.GetActorOstyMaxHp(p2, null);
                rootSim.SimOstyGrowthThisTurn = 0;
                LearnedValueStore.EnsureSimOrbsInitialized(p2, rootSim);
            }
            catch { }
            if (FoolCombatTracker.IsFoolPlayer(p2))
            {
                var foolSnap = FoolCombatTracker.GetSnapshot(cs, p2);
                rootSim.SimFoolActive = true;
                rootSim.SimArrowsReady = foolSnap.ArrowsReady;
                rootSim.SimArrowsMax = foolSnap.ArrowsMax;
                rootSim.SimAtkSinceImpale = foolSnap.AttackCountSinceImpale;
                rootSim.SimArrowsDestroyed = foolSnap.ArrowsDestroyed;
                rootSim.SimPlayedWahThisTurn = foolSnap.WahCount;
                rootSim.SimPlayedChoThisTurn = foolSnap.ChoCount;
                rootSim.SimPlayedKiThisTurn = foolSnap.KiCount;
                rootSim.SimMelodiesThisTurn = foolSnap.MelodiesThisTurn > 0
                    ? foolSnap.MelodiesThisTurn
                    : foolSnap.WahCount + foolSnap.ChoCount + foolSnap.KiCount;
                rootSim.SimSorrowInHand = foolSnap.SorrowHand;
                rootSim.SimJoyInHand = foolSnap.JoyHand;
            }
            return rootSim;
        }

        private BeamTimeSliceState InitializeBeamSearchState(
            CombatState cs,
            Player p2,
            string actorTag,
            int curEnergy,
            int curStars,
            List<string> handCardKeys,
            string exactSig,
            string enemiesSig,
            string powersSig,
            string bbSig,
            bool isReadOnlyPreview)
        {
            return InitializeBeamSearchStateCore(
                cs, p2, actorTag, curEnergy, curStars, handCardKeys,
                exactSig, enemiesSig, powersSig, bbSig, isReadOnlyPreview,
                BuildRootSimOverlay(cs, p2));
        }

        private BeamTimeSliceState InitializeBeamSearchStateCore(
            CombatState cs,
            Player p2,
            string actorTag,
            int curEnergy,
            int curStars,
            List<string> handCardKeys,
            string exactSig,
            string enemiesSig,
            string powersSig,
            string bbSig,
            bool isReadOnlyPreview,
            LearnedValueStore.SimCombatOverlay rootSim)
        {
            var beam = new List<BeamNode>();
            beam.Add(new BeamNode
            {
                Energy = p2.PlayerCombatState.Energy,
                TotalScore = 0.0,
                Steps = new List<NativePlannedAction>(),
                Used = new HashSet<CardModel>(),
                UsedPotionSlots = new HashSet<int>(),
                Sim = rootSim
            });

            int startEnergy = p2.PlayerCombatState.Energy;
            BeamNode bestComplete = beam[0];
            // #5.169: the bare "play nothing" node, kept for the potion survival exemption.
            BeamNode rootNode = beam[0];
            double bestCompleteTerminal = GetCachedTerminalBeamScore(cs, p2, startEnergy, bestComplete);
            var allCandidateNodes = new List<BeamNode>();
            var visitedStates = new Dictionary<long, double>();
            visitedStates[BuildBeamStateHash(cs, p2, beam[0])] = bestCompleteTerminal;
            int nodesEvaluated = 1;
            int maxBeamNodes, maxBeamWidth;
            GetEffectiveBeamBudget(cs, out maxBeamNodes, out maxBeamWidth);
            double smoothTimeBudgetMs = GetEffectiveBeamTimeBudgetMs();
            bool enforceLegacyWallCap = !HeadlessClimbRuntime.IsHeadlessActive;
            bool isMobileSmooth = IsMobileSmoothCombatAiActive();
            int maxDepth = Math.Min(10, p2.PlayerCombatState.Hand.Cards.Count + (p2.PotionSlots != null ? p2.PotionSlots.Count : 0));

            BeamTimeSliceState state = new BeamTimeSliceState();
            state.ActorTag = actorTag;
            state.BotNetId = p2 != null ? p2.NetId : 0UL;
            state.CombatRef = cs;
            state.RoundNumber = cs != null ? cs.RoundNumber : 0;
            state.ExactSig = exactSig;
            state.EnemiesSig = enemiesSig;
            state.PowersSig = powersSig;
            state.BbSig = bbSig;
            state.HandCardKeys = handCardKeys;
            state.CurEnergy = curEnergy;
            state.CurStars = curStars;
            state.StartEnergy = startEnergy;
            state.IsReadOnlyPreview = isReadOnlyPreview;
            state.Depth = 0;
            state.MaxDepth = maxDepth;
            state.Bi = 0;
            state.Beam = beam;
            state.NextBeam = new List<BeamNode>();
            state.RootNode = rootNode;
            state.BestComplete = bestComplete;
            state.BestCompleteTerminal = bestCompleteTerminal;
            state.AllCandidateNodes = allCandidateNodes;
            state.VisitedStates = visitedStates;
            state.NodesEvaluated = nodesEvaluated;
            state.MaxBeamNodes = maxBeamNodes;
            state.MaxBeamWidth = maxBeamWidth;
            state.SmoothTimeBudgetMs = smoothTimeBudgetMs;
            state.EnforceLegacyWallCap = enforceLegacyWallCap;
            state.IsMobileSmooth = isMobileSmooth;
            state.BeamTimeBudgetHit = false;
            state.Status = TimeSliceSearchStatus.InProgress;
            return state;
        }

        private void ExpandAndScoreSingleBeamNode(
            CombatState cs,
            Player p2,
            BeamTimeSliceState state,
            BeamNode node,
            System.Diagnostics.Stopwatch sw,
            bool checkSmoothBudgetInsideNode)
        {
            int depth = state.Depth;
            bool isMobileSmooth = state.IsMobileSmooth;
            double smoothTimeBudgetMs = state.SmoothTimeBudgetMs;
            var cands = ExpandCandidates(cs, p2, node.Sim, node.Used, node.UsedPotionSlots, node.Steps.Count);
            if (cands.Count == 0)
            {
                double termNode = GetCachedTerminalBeamScore(cs, p2, state.StartEnergy, node);
                if (termNode > state.BestCompleteTerminal)
                {
                    state.BestCompleteTerminal = termNode;
                    state.BestComplete = node;
                }
                return;
            }

            var scored = new List<KeyValuePair<double, NativePlannedAction>>();
            for (int ci = 0; ci < cands.Count; ci++)
            {
                var cand = cands[ci];
                double s;
                double orderBonus = 0.0;
                bool candIsAmp = IsVulnerableOrAmpAction(cand);
                bool candHeavyAtk = false;
                double candDmg = 0.0;
                if (cand.Action != null && cand.Action.Kind == "use_potion" && cand.PotionModel != null)
                {
                    s = LearnedValueStore.ScoreCombatPotionUse(cs, p2, cand.PotionModel, cand.PotionSlot, cand.TargetCreature, node.Sim);
                    // #5.182: KeepTier tie-break from the full registry; hard vetoes
                    // were already applied when this candidate branch was expanded.
                    if (cand.PotionModel.Id != null)
                        s += (PotionTactics.RetentionTier(cand.PotionModel.Id.ToString()) - 50) * 0.05;
                }
                else
                {
                    s = LearnedValueStore.ScoreCombatCardPlay(cs, p2, cand.CardModel, cand.TargetCreature, node.Sim);
                    orderBonus = (depth == 0 ? GetCardOrderPriority(cand.CardModel) * 0.45 : 0.0);
                    candDmg = LearnedValueStore.EstimateCardEffectiveDamage(cand.CardModel, p2, cand.TargetCreature, 1, node.Sim, node.Energy);
                    candHeavyAtk = !candIsAmp && cand.CardModel != null && cand.CardModel.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack && candDmg >= 8.0;
                    // #5.183 Task 2.3: explicit 717-card ordering gate. ScoreCombatCardPlay
                    // already prices the card; this term only sharpens play order (enablers
                    // before payoffs) inside the beam so RADIATE/LUNAR_BLAST/Doom/Fool
                    // payoffs are not selected ahead of the cards that create their resource.
                    try
                    {
                        double c717Order = LearnedValueStore.ScoreCard717Tactics(cs, p2, cand.CardModel,
                            cand.TargetCreature, node.Sim, candDmg, 0.0,
                            LearnedValueStore.GetCardHitCount(cand.CardModel, p2, node.Sim, node.Energy),
                            LearnedValueStore.CountAliveEnemies(cs), node.Energy);
                        orderBonus += Math.Max(-10.0, Math.Min(18.0, c717Order * 0.18));
                    }
                    catch { }
                    // #5.139 SlowPower ordering: cheap light cards / utility first to pile up the
                    // +10%-per-card multiplier, heavy hits last so they eat the full bonus.
                    if (cand.CardModel != null && cand.TargetCreature != null && LearnedValueStore.EnemyHasSlowPower(cand.TargetCreature))
                    {
                        int candCost = 1;
                        try { if (cand.CardModel.EnergyCost != null) candCost = Math.Max(0, cand.CardModel.EnergyCost.GetWithModifiers(MegaCrit.Sts2.Core.Entities.Cards.CostModifiers.All)); } catch { }
                        int candHits = LearnedValueStore.GetCardHitCount(cand.CardModel, p2, node.Sim, node.Energy);
                        if (candHeavyAtk) orderBonus += 7.0 * depth;
                        else if (candCost <= 1 && candDmg > 0.0) orderBonus += 10.0;
                        else if (cand.CardModel.Type != MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack) orderBonus += 6.0;
                        if (candHits >= 2) orderBonus += 4.0 * Math.Min(4, candHits);
                    }
                }

                bool targetAlreadyAmped = cand.TargetCreature != null &&
                    (LearnedValueStore.HasPowerEntry(cand.TargetCreature, "VULNERABLE") ||
                     (node.Sim != null && node.Sim.SimAddedVulnerable.Contains(cand.TargetCreature)));
                bool priorHeavyAtk = false;
                for (int si = 0; si < node.Steps.Count; si++)
                {
                    var prevStep = node.Steps[si];
                    if (prevStep == null || prevStep.CardModel == null) continue;
                    if (!IsVulnerableOrAmpAction(prevStep) && prevStep.CardModel.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack &&
                        (cand.TargetCreature == null || prevStep.TargetCreature == null || prevStep.TargetCreature == cand.TargetCreature))
                    {
                        priorHeavyAtk = true;
                        break;
                    }
                }
                bool unusedAmpAvail = false;
                for (int oi = 0; oi < cands.Count; oi++)
                {
                    if (oi == ci) continue;
                    if (IsVulnerableOrAmpAction(cands[oi]) &&
                        (cands[oi].TargetCreature == null || cand.TargetCreature == null || cands[oi].TargetCreature == cand.TargetCreature))
                    {
                        unusedAmpAvail = true;
                        break;
                    }
                }
                bool candKillsTargetWithoutAmp = false;
                if (!candIsAmp && cand.CardModel != null && cand.CardModel.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack
                    && cand.TargetCreature != null)
                {
                    int tgtRemEff = GetSimRemainingDirectHp(cand.TargetCreature, node.Sim);
                    if (tgtRemEff > 0 && (int)Math.Floor(candDmg + 1e-6) >= tgtRemEff)
                    {
                        candKillsTargetWithoutAmp = true;
                    }
                }
                orderBonus += EvaluateSequenceOrderAdjustment(candIsAmp, candHeavyAtk, targetAlreadyAmped, priorHeavyAtk, unusedAmpAvail && !candKillsTargetWithoutAmp);

                // Directive #5.160 Defect sequencing rules: HelixDrill, FTL, Compact, Synchronize, SignalBoost, Barrage/Dualcast
                if (cand.CardModel != null && cand.CardModel.Id != null)
                {
                    string cIdUpper = GetCachedUpperEntry(cand.CardModel);
                    if (cIdUpper.Contains("HELIX_DRILL"))
                    {
                        if (node.Sim != null && node.Sim.SimEnergySpentThisTurn == 0) orderBonus -= 500.0;
                        else if (node.Sim != null && node.Sim.SimEnergySpentThisTurn >= 2) orderBonus += 25.0 + node.Sim.SimEnergySpentThisTurn * 5.0;
                    }
                    if (cIdUpper.Contains("FTL"))
                    {
                        int played = node.Sim != null ? node.Sim.SimCardsPlayedThisTurn : 0;
                        if (played < (cand.CardModel.IsUpgraded ? 4 : 3)) orderBonus += 25.0;
                        else orderBonus -= 15.0;
                    }
                    if (cIdUpper.Contains("COMPACT"))
                    {
                        int stHand = LearnedValueStore.CountStatusCardsInHand(p2);
                        if (stHand > 0) orderBonus += 18.0 * stHand;
                    }
                    if (cIdUpper.Contains("SYNCHRONIZE"))
                    {
                        orderBonus += 30.0;
                    }
                    else if (cIdUpper.Contains("DUALCAST") || cIdUpper.Contains("QUADCAST") || cIdUpper.Contains("MULTI_CAST") || cIdUpper.Contains("BARRAGE") || cand.CardModel.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack)
                    {
                        bool hasUnusedSync = false;
                        for (int oi = 0; oi < cands.Count; oi++)
                        {
                            if (oi == ci) continue;
                            if (cands[oi].CardModel != null && cands[oi].CardModel.Id != null && GetCachedUpperEntry(cands[oi].CardModel).Contains("SYNCHRONIZE"))
                            {
                                hasUnusedSync = true;
                                break;
                            }
                        }
                        if (hasUnusedSync) orderBonus -= 25.0;
                    }
                    if (cIdUpper.Contains("SIGNAL_BOOST"))
                    {
                        orderBonus += 20.0;
                    }
                    else if (cand.CardModel.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Power)
                    {
                        bool hasUnusedSig = false;
                        for (int oi = 0; oi < cands.Count; oi++)
                        {
                            if (oi == ci) continue;
                            if (cands[oi].CardModel != null && cands[oi].CardModel.Id != null && GetCachedUpperEntry(cands[oi].CardModel).Contains("SIGNAL_BOOST"))
                            {
                                hasUnusedSig = true;
                                break;
                            }
                        }
                        if (hasUnusedSig) orderBonus -= 25.0;
                    }
                    if (cIdUpper.Contains("BARRAGE") || cIdUpper.Contains("DUALCAST") || cIdUpper.Contains("QUADCAST") || cIdUpper.Contains("MULTI_CAST"))
                    {
                        if (node.Sim != null && (node.Sim.SimOrbs == null || node.Sim.SimOrbs.Count == 0))
                        {
                            orderBonus -= 500.0;
                        }
                    }
                }
                scored.Add(new KeyValuePair<double, NativePlannedAction>(s + orderBonus, cand));
                if (checkSmoothBudgetInsideNode && sw != null)
                {
                    bool stopScoringByBudget = smoothTimeBudgetMs > 0.0
                        && ((depth > 0 && ((ci + 1) & 15) == 0) || (isMobileSmooth && depth == 0 && ci >= 7 && ((ci + 1) & 3) == 0))
                        && sw.Elapsed.TotalMilliseconds >= smoothTimeBudgetMs;
                    if (stopScoringByBudget)
                    {
                        state.BeamTimeBudgetHit = true;
                        break;
                    }
                }
            }
            if (state.BeamTimeBudgetHit && (depth > 0 || scored.Count == 0)) return;
            scored.Sort(delegate(KeyValuePair<double, NativePlannedAction> a, KeyValuePair<double, NativePlannedAction> b)
            {
                return b.Key.CompareTo(a.Key);
            });

            int take = Math.Min(12, scored.Count);
            for (int ti = 0; ti < take; ti++)
            {
                var chosen = scored[ti].Value;
                var nextSim = AdvanceSimStateWithUsed(cs, p2, chosen, node.Sim, node.Used);
                var nextUsed = new HashSet<CardModel>(node.Used);
                if (chosen.CardModel != null) nextUsed.Add(chosen.CardModel);
                var nextUsedPots = new HashSet<int>(node.UsedPotionSlots);
                if (chosen.Action != null && chosen.Action.Kind == "use_potion" && chosen.PotionSlot >= 0)
                {
                    nextUsedPots.Add(chosen.PotionSlot);
                }
                var nextSteps = new List<NativePlannedAction>(node.Steps);
                nextSteps.Add(chosen);
                var child = new BeamNode
                {
                    Energy = nextSim.SimEnergy,
                    TotalScore = node.TotalScore + scored[ti].Key,
                    Steps = nextSteps,
                    Used = nextUsed,
                    UsedPotionSlots = nextUsedPots,
                    Sim = nextSim
                };
                state.NodesEvaluated++;
                double termChild = GetCachedTerminalBeamScore(cs, p2, state.StartEnergy, child);
                long stateKey = BuildBeamStateHash(cs, p2, child);
                double prevBest;
                // #5.169: a potion's payoff is DEFERRED — its own step terminal is negative
                // (it carries the conservation cost), so the greedy dominance check would
                // prune exactly the enabler nodes that set up Gigantification / Duplicator
                // / Blessing of the Forge. Never let dominance drop a potion branch.
                bool childUsedPotion = chosen.Action != null && chosen.Action.Kind == "use_potion";
                bool dominated = !childUsedPotion && state.VisitedStates.TryGetValue(stateKey, out prevBest)
                    && prevBest >= termChild - 0.001;
                if (!dominated)
                {
                    state.VisitedStates[stateKey] = termChild;
                    state.NextBeam.Add(child);
                }
                state.AllCandidateNodes.Add(child);
                if (termChild > state.BestCompleteTerminal)
                {
                    state.BestCompleteTerminal = termChild;
                    state.BestComplete = child;
                }
                if (checkSmoothBudgetInsideNode && sw != null)
                {
                    bool stopExpandByBudget = smoothTimeBudgetMs > 0.0
                        && ((depth > 0 && (state.NodesEvaluated & 15) == 0) || (isMobileSmooth && depth == 0 && ti >= 0))
                        && sw.Elapsed.TotalMilliseconds >= smoothTimeBudgetMs;
                    if (stopExpandByBudget)
                    {
                        state.BeamTimeBudgetHit = true;
                        break;
                    }
                }
            }
        }

        private void SortAndPruneNextBeam(CombatState cs, Player p2, BeamTimeSliceState state)
        {
            int startEnergy = state.StartEnergy;
            state.NextBeam.Sort(delegate(BeamNode a, BeamNode b)
            {
                return GetCachedTerminalBeamScore(cs, p2, startEnergy, b)
                    .CompareTo(GetCachedTerminalBeamScore(cs, p2, startEnergy, a));
            });
            if (state.NextBeam.Count > state.MaxBeamWidth)
            {
                state.NextBeam.RemoveRange(state.MaxBeamWidth, state.NextBeam.Count - state.MaxBeamWidth);
            }
            state.Beam = state.NextBeam;
            state.NextBeam = new List<BeamNode>();
        }

        private List<NativePlannedAction> FinalizeBeamSearchState(
            CombatState cs,
            Player p2,
            BeamTimeSliceState state,
            bool isReadOnlyPreview,
            double elapsedMs)
        {
            var result = new List<NativePlannedAction>();
            int startEnergy = state.StartEnergy;
            BeamNode rootNode = state.RootNode;
            BeamNode bestComplete = state.BestComplete;
            double bestCompleteTerminal = state.BestCompleteTerminal;
            List<BeamNode> allCandidateNodes = state.AllCandidateNodes;
            List<BeamNode> beam = state.Beam;
            long elapsedWholeMs = (long)elapsedMs;

            // ====================================================================================
            // #5.169 Potion survival exemption.
            // Conservation pricing says "do not spend a potion on a normal fight", which is the
            // right default — but it is catastrophic when the CARD-ONLY line dies and a
            // card+potion line lives. In that case the potion saves the run, so its opportunity
            // cost is waived and that line wins outright.
            // ====================================================================================
            bool potionSaveUsed5226 = false;
            if (!ActorHasEmergencySurvival(cs, p2))
            {
                BeamNode bestNoPotion = rootNode;
                double bestNoPotionScore = GetCachedTerminalBeamScore(cs, p2, startEnergy, rootNode);
                for (int ci = 0; ci < allCandidateNodes.Count; ci++)
                {
                    var cand0 = allCandidateNodes[ci];
                    if (cand0 == null) continue;
                    if (cand0.Sim != null && cand0.Sim.SimPotionsUsedCount > 0) continue;
                    double s0 = GetCachedTerminalBeamScore(cs, p2, startEnergy, cand0);
                    if (s0 > bestNoPotionScore)
                    {
                        bestNoPotionScore = s0;
                        bestNoPotion = cand0;
                    }
                }

                bool selfNoPotionDies = !DoesBeamNodeSurvive(cs, p2, bestNoPotion);
                bool anyAllyLethal5226 = false;
                double baseTeamHpRatio5226 = 1.0;
                double baseTeamUnblocked5226 = 0.0;
                if (cs != null && cs.Players != null && cs.Players.Count >= 2 && !ObserverMode.IsObserverOnlyActive())
                {
                    LearnedValueStore.ComputeTeamVitalityForPotion(
                        cs, p2, bestNoPotion.Sim, out anyAllyLethal5226, out baseTeamHpRatio5226, out baseTeamUnblocked5226);
                }

                if (selfNoPotionDies)
                {
                    BeamNode potionSave = null;
                    double potionSaveScore = double.MinValue;
                    for (int ci = 0; ci < allCandidateNodes.Count; ci++)
                    {
                        var cand1 = allCandidateNodes[ci];
                        if (cand1 == null || cand1.Sim == null || cand1.Sim.SimPotionsUsedCount <= 0) continue;
                        if (!DoesBeamNodeSurvive(cs, p2, cand1)) continue;
                        // Waive the conservation cost: this line is the one that lives.
                        double s1 = GetCachedTerminalBeamScore(cs, p2, startEnergy, cand1) + cand1.Sim.SimPotionOpportunityCost;
                        if (s1 > potionSaveScore)
                        {
                            potionSaveScore = s1;
                            potionSave = cand1;
                        }
                    }
                    if (potionSave != null)
                    {
                        bestComplete = potionSave;
                        bestCompleteTerminal = potionSaveScore;
                        potionSaveUsed5226 = true;
                        try
                        {
                            BattleTraceRecorder.SafePrint(string.Format(
                                "[AiTeammate][PotionSave] turn={0} actor={1} potions={2} score={3:F1} reason=card-only-line-dies",
                                cs != null ? cs.RoundNumber : 0,
                                ResolveActorTag(cs, p2),
                                potionSave.Sim != null ? potionSave.Sim.SimPotionsUsedCount : 0,
                                potionSaveScore));
                        }
                        catch (Exception exLog)
                        {
                            BattleTraceRecorder.SafePrintErr("[AiTeammate][PotionSave] log failed: " + exLog.Message);
                        }
                    }
                }
                else if (anyAllyLethal5226)
                {
                    BeamNode allySave = null;
                    double allySaveScore = bestNoPotionScore;
                    for (int ci = 0; ci < allCandidateNodes.Count; ci++)
                    {
                        var cand1 = allCandidateNodes[ci];
                        if (cand1 == null || cand1.Sim == null || cand1.Sim.SimPotionsUsedCount <= 0) continue;
                        if (!DoesBeamNodeSurvive(cs, p2, cand1)) continue;
                        bool helpsAlly = false;
                        bool candAllyLethal;
                        double candTeamHpRatio;
                        double candTeamUnblocked;
                        LearnedValueStore.ComputeTeamVitalityForPotion(
                            cs, p2, cand1.Sim, out candAllyLethal, out candTeamHpRatio, out candTeamUnblocked);
                        if (!candAllyLethal || candTeamUnblocked + 4.0 <= baseTeamUnblocked5226)
                        {
                            helpsAlly = true;
                        }
                        if (!helpsAlly && cand1.Steps != null)
                        {
                            for (int si = 0; si < cand1.Steps.Count; si++)
                            {
                                var st = cand1.Steps[si];
                                if (st != null && st.Action != null && st.Action.Kind == "use_potion"
                                    && st.TargetCreature != null && st.TargetCreature != p2.Creature
                                    && st.TargetCreature.Side == CombatSide.Player)
                                {
                                    helpsAlly = true;
                                    break;
                                }
                            }
                        }
                        if (!helpsAlly) continue;
                        double s1 = GetCachedTerminalBeamScore(cs, p2, startEnergy, cand1) + cand1.Sim.SimPotionOpportunityCost;
                        if (s1 > allySaveScore)
                        {
                            allySaveScore = s1;
                            allySave = cand1;
                        }
                    }
                    if (allySave != null)
                    {
                        bestComplete = allySave;
                        bestCompleteTerminal = allySaveScore;
                        potionSaveUsed5226 = true;
                        try
                        {
                            BattleTraceRecorder.SafePrint(string.Format(
                                "[AiTeammate][PotionSave] turn={0} actor={1} potions={2} score={3:F1} reason=ally-lethal-rescue",
                                cs != null ? cs.RoundNumber : 0,
                                ResolveActorTag(cs, p2),
                                allySave.Sim != null ? allySave.Sim.SimPotionsUsedCount : 0,
                                allySaveScore));
                        }
                        catch (Exception exLog)
                        {
                            BattleTraceRecorder.SafePrintErr("[AiTeammate][PotionSave] log failed: " + exLog.Message);
                        }
                    }
                }
            }

            // ====================================================================================
            // #5.168 "Last Stand" (殊死一搏) mode.
            // If NO searched sequence can survive this turn (and the actor has no potion /
            // Intangible / Buffer escape), the normal terminal model is actively harmful: it
            // spends the whole turn on personal Block that still ends in death. Re-rank every
            // candidate sequence by TEAM-WINNING impact instead (kills, damage, debuffs that
            // protect the surviving teammate, ally support), with all personal survival terms
            // dropped to 0.0.
            // ====================================================================================
            bool anySurvivingSequence = ActorHasEmergencySurvival(cs, p2);
            if (!anySurvivingSequence)
            {
                for (int ci = 0; ci < allCandidateNodes.Count; ci++)
                {
                    if (DoesBeamNodeSurvive(cs, p2, allCandidateNodes[ci])) { anySurvivingSequence = true; break; }
                }
            }
            if (!anySurvivingSequence)
            {
                for (int bi = 0; bi < beam.Count; bi++)
                {
                    if (DoesBeamNodeSurvive(cs, p2, beam[bi])) { anySurvivingSequence = true; break; }
                }
            }
            if (!anySurvivingSequence && DoesBeamNodeSurvive(cs, p2, beam.Count > 0 ? beam[0] : bestComplete))
            {
                anySurvivingSequence = true;
            }

            CombatCrossAttnReranker5_226.RerankTraceSummary xrayRerankTrace = null;
            List<BeamNode> xrayTopKCands = null;
            List<double> xrayTopKScores = null;
            bool traceCandidatesActive = !isReadOnlyPreview && BattleTraceRecorder.IsRecording;
            bool xrayEnabled = !isReadOnlyPreview && FlowCoordinator.IsDecisionXrayLogEffective();
            int decisionSeq = -1;
            if (!isReadOnlyPreview && (traceCandidatesActive || HeadlessClimbRuntime.IsHeadlessActive))
            {
                decisionSeq = NextDecisionSeqForTraceOrHeadless(cs, p2 != null ? p2.NetId : 0UL);
            }

            bool counterfactualForced = false;
            if (!isReadOnlyPreview && HeadlessClimbRuntime.IsHeadlessActive)
            {
                string forceRaw = null;
                try { forceRaw = System.Environment.GetEnvironmentVariable(EnvForceBranch); }
                catch { forceRaw = null; }
                if (!string.IsNullOrEmpty(forceRaw))
                {
                    CounterfactualBranchSpec forceSpec;
                    int curTurn = cs != null ? cs.RoundNumber : 0;
                    ulong curActorId = p2 != null ? p2.NetId : 0UL;
                    if (TryParseForceBranchSpec(forceRaw, out forceSpec)
                        && forceSpec.Turn == curTurn
                        && forceSpec.ActorNetId == curActorId
                        && forceSpec.DecisionSeq == decisionSeq)
                    {
                        List<double> cfScores;
                        int needK = Math.Max(12, forceSpec.CandRank + 1);
                        var cfCands = SelectTopKDiverseCandidates(cs, p2, startEnergy, allCandidateNodes, rootNode, out cfScores, needK);
                        BeamNode forcedNode;
                        int forcedRank;
                        if (TryMatchAndSelectCounterfactualBranch(
                            true, forceRaw, curTurn, curActorId, decisionSeq, cfCands, out forcedNode, out forcedRank))
                        {
                            bestComplete = forcedNode;
                            counterfactualForced = true;
                            if (xrayEnabled || traceCandidatesActive)
                            {
                                xrayTopKCands = cfCands;
                                xrayTopKScores = cfScores;
                            }
                            try
                            {
                                BattleTraceRecorder.SafePrint(string.Format(
                                    System.Globalization.CultureInfo.InvariantCulture,
                                    "[AiTeammate][Counterfactual] forced branch turn={0} actor={1} rank={2} chosen_steps={3} seq={4}",
                                    curTurn, curActorId, forcedRank, FormatBeamStepsForLog(cs, forcedNode), decisionSeq));
                            }
                            catch { }
                        }
                    }
                }
            }

            if (counterfactualForced)
            {
                // Counterfactual branch override selected; skip LastStand and CrossAttn rerank.
            }
            else if (!anySurvivingSequence)
            {
                BeamNode lastStandBest = bestComplete;
                double lastStandBestScore = EvaluateLastStandBeamScore(cs, p2, startEnergy, bestComplete);
                for (int ci = 0; ci < allCandidateNodes.Count; ci++)
                {
                    var cand = allCandidateNodes[ci];
                    if (cand == null) continue;
                    double s = EvaluateLastStandBeamScore(cs, p2, startEnergy, cand);
                    if (s > lastStandBestScore)
                    {
                        lastStandBestScore = s;
                        lastStandBest = cand;
                    }
                }
                bestComplete = lastStandBest;
                try
                {
                    BattleTraceRecorder.SafePrint(string.Format(
                        "[AiTeammate][LastStand] turn={0} actor={1} hp={2} candidates={3} best_score={4:F1} steps={5} reason=no-surviving-sequence",
                        cs != null ? cs.RoundNumber : 0,
                        ResolveActorTag(cs, p2),
                        p2 != null && p2.Creature != null ? p2.Creature.CurrentHp : 0,
                        allCandidateNodes.Count,
                        lastStandBestScore,
                        bestComplete != null && bestComplete.Steps != null ? bestComplete.Steps.Count : 0));
                }
                catch { }
            }
            else if (FlowCoordinator.IsHighPerformanceCombatAiEffective() && !potionSaveUsed5226)
            {
                if (PairwiseReranker5_315.IsEnabled())
                {
                    List<double> topKScores;
                    var topKCands = SelectTopKDiverseCandidates(cs, p2, startEnergy, allCandidateNodes, rootNode, out topKScores, 12);
                    if (topKCands.Count > 0)
                    {
                        BeamNode rerankedWinner;
                        if (xrayEnabled || traceCandidatesActive)
                        {
                            xrayTopKCands = topKCands;
                            xrayTopKScores = topKScores;
                            rerankedWinner = PairwiseReranker5_315.RerankTopKWithTrace(cs, p2, topKCands, topKScores, out xrayRerankTrace);
                        }
                        else
                        {
                            rerankedWinner = PairwiseReranker5_315.RerankTopK(cs, p2, topKCands, topKScores);
                        }
                        if (rerankedWinner != null) bestComplete = rerankedWinner;
                    }
                }
                else
                {
                    CombatCrossAttnReranker5_226.MaybeReload();
                    if (CombatCrossAttnReranker5_226.IsLoaded)
                    {
                        List<double> topKScores;
                        var topKCands = SelectTopKDiverseCandidates(cs, p2, startEnergy, allCandidateNodes, rootNode, out topKScores, 12);
                        if (topKCands.Count > 0)
                        {
                            BeamNode rerankedWinner;
                            if (xrayEnabled || traceCandidatesActive)
                            {
                                xrayTopKCands = topKCands;
                                xrayTopKScores = topKScores;
                                rerankedWinner = CombatCrossAttnReranker5_226.RerankTopKWithTrace(cs, p2, topKCands, topKScores, out xrayRerankTrace);
                            }
                            else
                            {
                                rerankedWinner = CombatCrossAttnReranker5_226.RerankTopK(cs, p2, topKCands, topKScores);
                            }
                            if (rerankedWinner != null) bestComplete = rerankedWinner;
                        }
                    }
                }
            }

            state.BestComplete = bestComplete;
            state.BestCompleteTerminal = bestCompleteTerminal;

            if (traceCandidatesActive)
            {
                try
                {
                    EmitBeamCandidatesToTrace(cs, p2, startEnergy, state.NodesEvaluated, elapsedWholeMs,
                        bestComplete, xrayTopKCands, xrayTopKScores, xrayRerankTrace, allCandidateNodes, rootNode, decisionSeq);
                }
                catch (Exception exTrace)
                {
                    BattleTraceRecorder.SafePrintErr("[AiTeammate][Trace] EmitBeamCandidatesToTrace failed: " + exTrace.Message);
                }
            }

            if (xrayEnabled)
            {
                try
                {
                    EmitDecisionXrayLog(cs, p2, state.ActorTag, startEnergy, state.CurStars, state.MaxBeamWidth, state.NodesEvaluated,
                        elapsedWholeMs, bestComplete, xrayTopKCands, xrayTopKScores, xrayRerankTrace,
                        allCandidateNodes, rootNode);
                }
                catch { }
            }

            for (int i = 0; i < bestComplete.Steps.Count; i++)
            {
                bestComplete.Steps[i].Action.Ord = i;
                result.Add(bestComplete.Steps[i]);
            }

            if (!isReadOnlyPreview && !ObserverMode.IsObserverOnlyActive() && cs != null && cs.Players != null && cs.Players.Count >= 2)
            {
                if (bestComplete != null && Math.Abs(bestComplete.LastEvalCrossTurnAdj) > 1e-6)
                {
                    BattleTraceRecorder.SafePrint(string.Format(
                        "[AiTeammate][CrossTurn] turn={0} actor={1} crossTurnAdj={2:F2} netHpLoss={3:F1} isBossOrElite={4}",
                        cs.RoundNumber,
                        state.ActorTag,
                        bestComplete.LastEvalCrossTurnAdj,
                        bestComplete.LastEvalNetHpLoss,
                        bestComplete.LastEvalIsBossOrElite ? 1 : 0));
                }
                CoopIntentBlackboard5_320.PublishPlanIntent(
                    cs, p2,
                    bestComplete != null ? bestComplete.Sim : null,
                    bestComplete != null ? bestComplete.Steps : null);
            }

            PerfDiagTracker.RecordBeamSearch(elapsedMs, state.NodesEvaluated);
            // #5.152 Capture SearchTreeDebugSnapshot for live Godot inspector UI
            SearchTreeDebugSnapshot capturedSnap = null;
            if (FlowCoordinator.ShowSearchTreeUi)
            {
                try
                {
                    capturedSnap = CaptureSearchTreeSnapshot(cs, p2, startEnergy, bestComplete, allCandidateNodes, state.NodesEvaluated, elapsedWholeMs);
                }
                catch { }
            }

            if (TestPlayableOverride == null)
            {
                var cachedList = new List<NativePlannedAction>(result.Count + 1);
                for (int i = 0; i < result.Count; i++) cachedList.Add(result[i]);
                cachedList.Add(new NativePlannedAction
                {
                    CardModel = null,
                    TargetCreature = null,
                    Action = new EngineAction { Kind = "end_turn", Card = null, Tgt = -1, Ord = result.Count }
                });
                _cachedPlansByActor[state.ActorTag] = new CachedTurnPlan
                {
                    CombatRef = cs,
                    RoundNumber = cs.RoundNumber,
                    ExactSig = state.ExactSig,
                    EnemiesSig = state.EnemiesSig,
                    PowersSig = state.PowersSig,
                    Energy = state.CurEnergy,
                    Stars = state.CurStars,
                    HandCardKeys = state.HandCardKeys,
                    PlannedActions = cachedList,
                    ConsumedSteps = 0,
                    Snapshot = capturedSnap
                };
            }

            state.ResultPlan = result;
            state.Status = TimeSliceSearchStatus.Completed;
            return result;
        }

        private static TimeSliceSearchStatus ExecuteTimeSliceStepCore(
            string actorTag,
            ulong botNetId,
            bool shouldSwitchLocalCtx,
            double nowSec,
            double sliceBudgetMs,
            Func<BeamTimeSliceState, bool> canReuseExisting,
            Func<LearnedValueStore.BeamRootEncounterCache> beginRootCacheAction,
            Func<BeamTimeSliceState> initStateAction,
            Action<BeamTimeSliceState, BeamNode> expandNodeAction,
            Action<BeamTimeSliceState> sortAndPruneAction,
            Func<BeamTimeSliceState, double, List<NativePlannedAction>> finalizeAction,
            Func<List<NativePlannedAction>> emergencyFallbackAction,
            out List<NativePlannedAction> completedPlan)
        {
            completedPlan = null;
            ulong? prevLocalCtxNetId = null;
            bool switchedLocalCtx = false;
            if (shouldSwitchLocalCtx)
            {
                prevLocalCtxNetId = MegaCrit.Sts2.Core.Context.LocalContext.NetId;
                MegaCrit.Sts2.Core.Context.LocalContext.NetId = botNetId;
                switchedLocalCtx = true;
            }
            LearnedValueStore.BeamRootEncounterCache prevRootCache = null;
            bool attachedRootCache = false;
            try
            {
                try
                {
                    BeamTimeSliceState state = null;
                    BeamTimeSliceState existing;
                    if (_activeTimeSliceByActor.TryGetValue(actorTag, out existing)
                        && existing != null
                        && existing.RootCache != null
                        && canReuseExisting != null
                        && canReuseExisting(existing))
                    {
                        state = existing;
                        prevRootCache = LearnedValueStore.RestoreBeamRootCache(state.RootCache);
                        attachedRootCache = true;
                    }
                    else
                    {
                        ClearTimeSliceSearchForBot(actorTag, "state-mismatch");
                        prevRootCache = beginRootCacheAction();
                        attachedRootCache = true;
                        state = initStateAction();
                        state.RootCache = LearnedValueStore.GetCurrentThreadBeamRootCacheForTest();
                        state.BotNetId = botNetId;
                        if (state.MaxTotalSlices <= 0) state.MaxTotalSlices = DefaultMobileSliceMaxFrames;
                        if (state.MaxTotalComputeMs <= 0.0) state.MaxTotalComputeMs = DefaultMobileSliceTotalComputeCapMs;
                        state.CreatedAtSec = nowSec;
                        state.LastTickAtSec = nowSec;
                        state.Status = TimeSliceSearchStatus.InProgress;
                        _activeTimeSliceByActor[actorTag] = state;
                    }

                    System.Diagnostics.Stopwatch sliceSw = System.Diagnostics.Stopwatch.StartNew();
                    int biProcessedThisFrame = 0;
                    bool frameElapsedAccounted = false;

                    while (state.Depth < state.MaxDepth)
                    {
                        if (state.Depth > 0 && (state.NodesEvaluated >= state.MaxBeamNodes || state.BeamTimeBudgetHit))
                        {
                            break;
                        }
                        if (state.Bi < state.Beam.Count)
                        {
                            expandNodeAction(state, state.Beam[state.Bi]);
                            state.Bi++;
                            biProcessedThisFrame++;

                            double frameElapsed = sliceSw.Elapsed.TotalMilliseconds;
                            if (state.TotalElapsedMs + frameElapsed >= state.MaxTotalComputeMs)
                            {
                                state.HitBudgetOrCap = true;
                                break;
                            }
                            if (biProcessedThisFrame >= 1 && frameElapsed >= sliceBudgetMs)
                            {
                                state.TotalElapsedMs += frameElapsed;
                                state.SliceCount++;
                                state.LastTickAtSec = nowSec;
                                frameElapsedAccounted = true;
                                if (state.SliceCount >= state.MaxTotalSlices)
                                {
                                    state.HitBudgetOrCap = true;
                                    break;
                                }
                                return TimeSliceSearchStatus.InProgress;
                            }
                        }
                        else
                        {
                            if (state.NextBeam == null || state.NextBeam.Count == 0)
                            {
                                break;
                            }
                            sortAndPruneAction(state);
                            state.Depth++;
                            state.Bi = 0;

                            double frameElapsed = sliceSw.Elapsed.TotalMilliseconds;
                            if (state.TotalElapsedMs + frameElapsed >= state.MaxTotalComputeMs)
                            {
                                state.HitBudgetOrCap = true;
                                break;
                            }
                            if (biProcessedThisFrame >= 1 && frameElapsed >= sliceBudgetMs && state.Depth < state.MaxDepth)
                            {
                                state.TotalElapsedMs += frameElapsed;
                                state.SliceCount++;
                                state.LastTickAtSec = nowSec;
                                frameElapsedAccounted = true;
                                if (state.SliceCount >= state.MaxTotalSlices)
                                {
                                    state.HitBudgetOrCap = true;
                                    break;
                                }
                                return TimeSliceSearchStatus.InProgress;
                            }
                        }
                    }

                    if (!frameElapsedAccounted)
                    {
                        state.TotalElapsedMs += sliceSw.Elapsed.TotalMilliseconds;
                        state.SliceCount++;
                        state.LastTickAtSec = nowSec;
                    }

                    List<NativePlannedAction> finalPlan = finalizeAction(state, state.TotalElapsedMs);
                    if (finalPlan == null) finalPlan = new List<NativePlannedAction>();
                    finalPlan.Add(new NativePlannedAction
                    {
                        CardModel = null,
                        TargetCreature = null,
                        Action = new EngineAction { Kind = "end_turn", Card = null, Tgt = -1, Ord = finalPlan.Count }
                    });
                    ClearTimeSliceSearchForBot(actorTag, "completed");
                    completedPlan = finalPlan;
                    return TimeSliceSearchStatus.Completed;
                }
                catch (Exception ex)
                {
                    ClearTimeSliceSearchForBot(actorTag, "exception");
                    BattleTraceRecorder.SafePrintErr(
                        "[AiTeammate][NativeP2] StepDecideLiveTimeSlice exception actor=" + (actorTag ?? "unknown")
                        + " ex=" + ex.GetType().Name + ": " + ex.Message);
                    List<NativePlannedAction> fb = null;
                    if (emergencyFallbackAction != null)
                    {
                        try
                        {
                            fb = emergencyFallbackAction();
                        }
                        catch (Exception fbEx)
                        {
                            BattleTraceRecorder.SafePrintErr(
                                "[AiTeammate][NativeP2] StepDecideLiveTimeSlice fallback exception: " + fbEx.GetType().Name + ": " + fbEx.Message);
                        }
                    }
                    if (fb == null || fb.Count == 0)
                    {
                        fb = new List<NativePlannedAction>();
                        fb.Add(new NativePlannedAction
                        {
                            CardModel = null,
                            TargetCreature = null,
                            Action = new EngineAction { Kind = "end_turn", Card = null, Tgt = -1, Ord = 0 }
                        });
                    }
                    completedPlan = fb;
                    return TimeSliceSearchStatus.Completed;
                }
            }
            finally
            {
                if (attachedRootCache)
                {
                    LearnedValueStore.EndBeamRootCache(prevRootCache);
                }
                if (switchedLocalCtx)
                {
                    MegaCrit.Sts2.Core.Context.LocalContext.NetId = prevLocalCtxNetId;
                }
            }
        }

        public static TimeSliceSearchStatus StepTimeSliceCoreForTest(
            string actorTag,
            ulong botNetId,
            bool shouldSwitchLocalCtx,
            double nowSec,
            double sliceBudgetMs,
            Func<BeamTimeSliceState, bool> canReuseExisting,
            Func<LearnedValueStore.BeamRootEncounterCache> beginRootCacheAction,
            Func<BeamTimeSliceState> initStateAction,
            Action<BeamTimeSliceState, BeamNode> expandNodeAction,
            Action<BeamTimeSliceState> sortAndPruneAction,
            Func<BeamTimeSliceState, double, List<NativePlannedAction>> finalizeAction,
            Func<List<NativePlannedAction>> emergencyFallbackAction,
            out List<NativePlannedAction> completedPlan)
        {
            return ExecuteTimeSliceStepCore(
                actorTag,
                botNetId,
                shouldSwitchLocalCtx,
                nowSec,
                sliceBudgetMs,
                canReuseExisting,
                beginRootCacheAction,
                initStateAction,
                expandNodeAction,
                sortAndPruneAction,
                finalizeAction,
                emergencyFallbackAction,
                out completedPlan);
        }

        public TimeSliceSearchStatus StepDecideLiveTimeSlice(
            CombatState cs,
            Player p2,
            bool isReadOnlyPreview,
            double nowSec,
            double sliceBudgetMs,
            out List<NativePlannedAction> completedPlan)
        {
            completedPlan = null;
            if (cs == null || p2 == null || p2.PlayerCombatState == null || p2.PlayerCombatState.Hand == null || p2.PlayerCombatState.Hand.Cards == null)
            {
                var emptyEnd = new List<NativePlannedAction>();
                emptyEnd.Add(new NativePlannedAction
                {
                    CardModel = null,
                    TargetCreature = null,
                    Action = new EngineAction { Kind = "end_turn", Card = null, Tgt = -1, Ord = 0 }
                });
                completedPlan = emptyEnd;
                return TimeSliceSearchStatus.Completed;
            }

            EnsureRoundTracked(cs);
            string actorTag = ResolveActorTag(cs, p2);
            if (p2.Creature == null || !p2.Creature.IsAlive || p2.Creature.CurrentHp <= 0)
            {
                ClearTimeSliceSearchForBot(actorTag, "actor-dead");
                var deadSnap = new SearchTreeDebugSnapshot
                {
                    CombatRef = cs,
                    ActorTag = actorTag,
                    CharacterId = (p2.Character != null && p2.Character.Id != null) ? (p2.Character.Id.Entry ?? "") : "",
                    CharacterTitle = LearnedValueStore.GetLocalizedCharacterTitle(p2),
                    RoundNumber = cs.RoundNumber,
                    IsDead = true,
                    IsEndedOrDead = true,
                    StatusNote = "[已阵亡]",
                    PhaseStatus = "已阵亡",
                    EnemySummaryText = BuildEnemySummaryText(cs),
                    ActorPowersSummaryText = LearnedValueStore.BuildActorPowersSummaryText(p2),
                    EnemyPowersExplainText = LearnedValueStore.BuildEnemyPowersExplainText(cs),
                    CapturedAtTicks = DateTime.UtcNow.Ticks
                };
                LatestSnapshotByPlayer[actorTag] = deadSnap;
                LatestSnapshot = deadSnap;
                System.Threading.Interlocked.Increment(ref SnapshotVersion);
                var deadResult = new List<NativePlannedAction>();
                deadResult.Add(new NativePlannedAction
                {
                    CardModel = null,
                    TargetCreature = null,
                    Action = new EngineAction { Kind = "end_turn", Card = null, Tgt = -1, Ord = 0 }
                });
                completedPlan = deadResult;
                return TimeSliceSearchStatus.Completed;
            }

            int curEnergy = p2.PlayerCombatState.Energy;
            int curStars = LearnedValueStore.GetActorAvailableStars(p2, null);
            int handCount = p2.PlayerCombatState.Hand.Cards.Count;
            if (handCount == 0)
            {
                ClearTimeSliceSearchForBot(actorTag, "empty-hand");
                SearchTreeDebugSnapshot existingPlan = null;
                if (LastNonEmptySnapshotByPlayer.TryGetValue(actorTag, out existingPlan)
                    && existingPlan != null && existingPlan.CombatRef == cs && existingPlan.RoundNumber == cs.RoundNumber)
                {
                    SyncSnapshotLiveMetrics(existingPlan, cs, p2);
                    existingPlan.IsDead = false;
                    existingPlan.IsEndedOrDead = true;
                    existingPlan.StatusNote = "[本回合行动已完成]";
                    LatestSnapshotByPlayer[actorTag] = existingPlan;
                }
                var emptyHandResult = new List<NativePlannedAction>();
                emptyHandResult.Add(new NativePlannedAction
                {
                    CardModel = null,
                    TargetCreature = null,
                    Action = new EngineAction { Kind = "end_turn", Card = null, Tgt = -1, Ord = 0 }
                });
                completedPlan = emptyHandResult;
                return TimeSliceSearchStatus.Completed;
            }

            var handCardKeys = new List<string>(handCount);
            for (int hi = 0; hi < handCount; hi++)
            {
                handCardKeys.Add(BuildSingleCardKey(p2.PlayerCombatState.Hand.Cards[hi], p2));
            }
            string enemiesSig = BuildEnemiesSignature(cs);
            string powersSig = BuildActorPowersSignature(p2);
            int execSteps = 0;
            ExecutedStepsThisTurnByPlayer.TryGetValue(actorTag, out execSteps);
            string bbSig5320 = CoopIntentBlackboard5_320.GetTeammateIntentVersionSignature(cs, p2.NetId);
            string exactSig = curEnergy + "|" + curStars + "|" + string.Join(";", handCardKeys) + "|" + enemiesSig + "|" + powersSig
                + "|S:" + execSteps + "|BB:" + bbSig5320 + BuildLiveExtraStateSignature(p2);
            int coopVer = LocalDuoHost.CoopPlanStateVersion;

            CachedTurnPlan cached;
            if (TestPlayableOverride == null && _cachedPlansByActor.TryGetValue(actorTag, out cached)
                && cached != null && cached.CombatRef == cs && cached.RoundNumber == cs.RoundNumber)
            {
                bool hitExact = (cached.ExactSig == exactSig && cached.ConsumedSteps < cached.PlannedActions.Count);
                if (hitExact && !HeadlessClimbRuntime.IsHeadlessActive && !isReadOnlyPreview && !FlowCoordinator.ShowSearchTreeUi
                    && cached.PlannedActions != null && cached.ConsumedSteps < cached.PlannedActions.Count)
                {
                    var fastResult = new List<NativePlannedAction>();
                    for (int ci = cached.ConsumedSteps; ci < cached.PlannedActions.Count; ci++)
                    {
                        fastResult.Add(cached.PlannedActions[ci]);
                    }
                    if (fastResult.Count > 0)
                    {
                        ClearTimeSliceSearchForBot(actorTag, "cache-hit");
                        completedPlan = fastResult;
                        return TimeSliceSearchStatus.Completed;
                    }
                }
            }

            bool shouldSwitchLocalCtx = !ObserverMode.IsObserverOnlyActive()
                && !HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(p2);
            LearnedValueStore.SimCombatOverlay rootSim = null;

            return ExecuteTimeSliceStepCore(
                actorTag,
                p2.NetId,
                shouldSwitchLocalCtx,
                nowSec,
                sliceBudgetMs > 0.0 ? sliceBudgetMs : DefaultMobileSliceBudgetMs,
                delegate(BeamTimeSliceState existing)
                {
                    return object.ReferenceEquals(existing.CombatRef, cs)
                        && existing.RoundNumber == cs.RoundNumber
                        && existing.BotNetId == p2.NetId
                        && existing.CoopStateVersion == coopVer
                        && string.Equals(existing.ExactSig, exactSig, StringComparison.Ordinal)
                        && existing.IsReadOnlyPreview == isReadOnlyPreview;
                },
                delegate()
                {
                    rootSim = BuildRootSimOverlay(cs, p2);
                    return LearnedValueStore.BeginBeamRootCache(cs, p2);
                },
                delegate()
                {
                    BeamTimeSliceState s = InitializeBeamSearchStateCore(
                        cs, p2, actorTag, curEnergy, curStars, handCardKeys,
                        exactSig, enemiesSig, powersSig, bbSig5320, isReadOnlyPreview, rootSim);
                    s.CoopStateVersion = coopVer;
                    s.MaxTotalSlices = DefaultMobileSliceMaxFrames;
                    s.MaxTotalComputeMs = DefaultMobileSliceTotalComputeCapMs;
                    return s;
                },
                delegate(BeamTimeSliceState s, BeamNode node)
                {
                    ExpandAndScoreSingleBeamNode(cs, p2, s, node, null, false);
                },
                delegate(BeamTimeSliceState s)
                {
                    SortAndPruneNextBeam(cs, p2, s);
                },
                delegate(BeamTimeSliceState s, double elapsedMs)
                {
                    return FinalizeBeamSearchState(cs, p2, s, isReadOnlyPreview, elapsedMs);
                },
                delegate()
                {
                    return BuildEmergencyReflectionFallbackPlan(cs, p2);
                },
                out completedPlan);
        }

        public List<NativePlannedAction> DecideLiveDetailed(CombatState cs, Player p2)
        {
            return DecideLiveDetailedCore(cs, p2, false);
        }

        private List<NativePlannedAction> DecideLiveDetailedCore(CombatState cs, Player p2, bool isReadOnlyPreview)
        {
            var result = new List<NativePlannedAction>();
            ulong? prevLocalCtxNetId = null;
            bool switchedLocalCtx = false;
            if (p2 != null && !ObserverMode.IsObserverOnlyActive() && !HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(p2))
            {
                prevLocalCtxNetId = MegaCrit.Sts2.Core.Context.LocalContext.NetId;
                MegaCrit.Sts2.Core.Context.LocalContext.NetId = p2.NetId;
                switchedLocalCtx = true;
            }
            try
            {
            if (cs != null && p2 != null && p2.PlayerCombatState != null && p2.PlayerCombatState.Hand != null && p2.PlayerCombatState.Hand.Cards != null)
            {
                EnsureRoundTracked(cs);
                string actorTag = ResolveActorTag(cs, p2);
                if (p2.Creature == null || !p2.Creature.IsAlive || p2.Creature.CurrentHp <= 0)
                {
                    var deadSnap = new SearchTreeDebugSnapshot
                    {
                        CombatRef = cs,
                        ActorTag = actorTag,
                        CharacterId = (p2.Character != null && p2.Character.Id != null) ? (p2.Character.Id.Entry ?? "") : "",
                        CharacterTitle = LearnedValueStore.GetLocalizedCharacterTitle(p2),
                        RoundNumber = cs.RoundNumber,
                        IsDead = true,
                        IsEndedOrDead = true,
                        StatusNote = "[已阵亡]",
                        PhaseStatus = "已阵亡",
                        EnemySummaryText = BuildEnemySummaryText(cs),
                        ActorPowersSummaryText = LearnedValueStore.BuildActorPowersSummaryText(p2),
                        EnemyPowersExplainText = LearnedValueStore.BuildEnemyPowersExplainText(cs),
                        CapturedAtTicks = DateTime.UtcNow.Ticks
                    };
                    LatestSnapshotByPlayer[actorTag] = deadSnap;
                    LatestSnapshot = deadSnap;
                    System.Threading.Interlocked.Increment(ref SnapshotVersion);
                    result.Add(new NativePlannedAction
                    {
                        CardModel = null,
                        TargetCreature = null,
                        Action = new EngineAction { Kind = "end_turn", Card = null, Tgt = -1, Ord = 0 }
                    });
                    return result;
                }

                int curEnergy = p2.PlayerCombatState.Energy;
                int curStars = LearnedValueStore.GetActorAvailableStars(p2, null);
                int handCount = p2.PlayerCombatState.Hand.Cards.Count;
                if (handCount == 0)
                {
                    SearchTreeDebugSnapshot existingPlan = null;
                    if (LastNonEmptySnapshotByPlayer.TryGetValue(actorTag, out existingPlan)
                        && existingPlan != null && existingPlan.CombatRef == cs && existingPlan.RoundNumber == cs.RoundNumber)
                    {
                        SyncSnapshotLiveMetrics(existingPlan, cs, p2);
                        existingPlan.IsDead = false;
                        existingPlan.IsEndedOrDead = true;
                        existingPlan.StatusNote = "[本回合行动已完成]";
                        LatestSnapshotByPlayer[actorTag] = existingPlan;
                    }
                    result.Add(new NativePlannedAction
                    {
                        CardModel = null,
                        TargetCreature = null,
                        Action = new EngineAction { Kind = "end_turn", Card = null, Tgt = -1, Ord = 0 }
                    });
                    return result;
                }

                var handCardKeys = new List<string>(handCount);
                for (int hi = 0; hi < handCount; hi++)
                {
                    handCardKeys.Add(BuildSingleCardKey(p2.PlayerCombatState.Hand.Cards[hi], p2));
                }
                string enemiesSig = BuildEnemiesSignature(cs);
                string powersSig = BuildActorPowersSignature(p2);
                int execSteps = 0;
                ExecutedStepsThisTurnByPlayer.TryGetValue(actorTag, out execSteps);
                string bbSig5320 = CoopIntentBlackboard5_320.GetTeammateIntentVersionSignature(cs, p2.NetId);
                string exactSig = curEnergy + "|" + curStars + "|" + string.Join(";", handCardKeys) + "|" + enemiesSig + "|" + powersSig
                    + "|S:" + execSteps + "|BB:" + bbSig5320 + BuildLiveExtraStateSignature(p2);

                CachedTurnPlan cached;
                if (TestPlayableOverride == null && _cachedPlansByActor.TryGetValue(actorTag, out cached)
                    && cached != null && cached.CombatRef == cs && cached.RoundNumber == cs.RoundNumber)
                {
                    bool hitExact = (cached.ExactSig == exactSig && cached.ConsumedSteps < cached.PlannedActions.Count);
                    bool hitStep = false;
                    if (!isReadOnlyPreview && !hitExact && cached.EnemiesSig == enemiesSig && cached.PowersSig == powersSig
                        && cached.ConsumedSteps < cached.PlannedActions.Count - 1)
                    {
                        var expectedStep = cached.PlannedActions[cached.ConsumedSteps];
                        if (expectedStep != null && expectedStep.CardModel != null && handCardKeys.Count == cached.HandCardKeys.Count - 1)
                        {
                            int stepCost = 0;
                            try { stepCost = LearnedValueStore.GetEffectiveCardEnergyCost(expectedStep.CardModel, p2); } catch { }
                            int stepStar = 0;
                            try { stepStar = LearnedValueStore.GetCardStarCost(expectedStep.CardModel); } catch { }
                            if (curEnergy == cached.Energy - stepCost && curStars == cached.Stars - stepStar)
                            {
                                string playedKey = BuildSingleCardKey(expectedStep.CardModel, p2);
                                var expectedRem = new List<string>(cached.HandCardKeys);
                                if (expectedRem.Remove(playedKey))
                                {
                                    expectedRem.Sort(StringComparer.Ordinal);
                                    var curSorted = new List<string>(handCardKeys);
                                    curSorted.Sort(StringComparer.Ordinal);
                                    if (expectedRem.Count == curSorted.Count)
                                    {
                                        bool same = true;
                                        for (int k = 0; k < curSorted.Count; k++)
                                        {
                                            if (expectedRem[k] != curSorted[k]) { same = false; break; }
                                        }
                                        if (same) hitStep = true;
                                    }
                                }
                            }
                        }
                    }
                    if (hitExact && !HeadlessClimbRuntime.IsHeadlessActive && !isReadOnlyPreview && !FlowCoordinator.ShowSearchTreeUi
                        && cached.PlannedActions != null && cached.ConsumedSteps < cached.PlannedActions.Count)
                    {
                        for (int ci = cached.ConsumedSteps; ci < cached.PlannedActions.Count; ci++)
                        {
                            result.Add(cached.PlannedActions[ci]);
                        }
                        if (result.Count > 0)
                        {
                            return result;
                        }
                    }
                    if (hitExact || hitStep)
                    {
                        if (hitStep && !isReadOnlyPreview)
                        {
                            cached.ConsumedSteps++;
                            cached.HandCardKeys = handCardKeys;
                            cached.Energy = curEnergy;
                            cached.Stars = curStars;
                            cached.ExactSig = exactSig;
                        }
                        // Directive #5.163: NEVER republish the frozen turn-start snapshot on a cache
                        // hit. It still contains already-played cards in 方案 #1/#2/#3 and stale
                        // planSteps/execDone. The remaining hand is smaller, so re-running Beam Search
                        // here is cheap (<3ms) and gives a genuinely live optimal continuation.
                        // Keep the cached bookkeeping above (it still records what was consumed), but
                        // discard the cached action list and fall through to a fresh search below.
                        result.Clear();
                    }
                }

                try
                {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var rootSim = BuildRootSimOverlay(cs, p2);
                var prevBeamRootCache = LearnedValueStore.BeginBeamRootCache(cs, p2);
                try
                {
                BeamTimeSliceState state = InitializeBeamSearchStateCore(
                    cs, p2, actorTag, curEnergy, curStars, handCardKeys,
                    exactSig, enemiesSig, powersSig, bbSig5320, isReadOnlyPreview, rootSim);
                for (state.Depth = 0; state.Depth < state.MaxDepth; state.Depth++)
                {
                    if (state.Depth > 0 && ((state.EnforceLegacyWallCap && sw.ElapsedMilliseconds >= 350) || state.NodesEvaluated >= state.MaxBeamNodes || state.BeamTimeBudgetHit)) break;
                    if (state.Depth > 0 && state.SmoothTimeBudgetMs > 0.0 && sw.Elapsed.TotalMilliseconds >= state.SmoothTimeBudgetMs) break;
                    state.NextBeam = new List<BeamNode>();
                    for (state.Bi = 0; state.Bi < state.Beam.Count; state.Bi++)
                    {
                        if (state.Depth > 0 && ((state.EnforceLegacyWallCap && sw.ElapsedMilliseconds >= 350) || state.NodesEvaluated >= state.MaxBeamNodes || state.BeamTimeBudgetHit)) break;
                        if (state.Depth > 0 && state.SmoothTimeBudgetMs > 0.0 && sw.Elapsed.TotalMilliseconds >= state.SmoothTimeBudgetMs)
                        {
                            state.BeamTimeBudgetHit = true;
                            break;
                        }
                        ExpandAndScoreSingleBeamNode(cs, p2, state, state.Beam[state.Bi], sw, true);
                    }
                    if (state.BeamTimeBudgetHit || state.NextBeam.Count == 0) break;
                    SortAndPruneNextBeam(cs, p2, state);
                }
                result = FinalizeBeamSearchState(cs, p2, state, isReadOnlyPreview, sw.Elapsed.TotalMilliseconds);
                }
                finally
                {
                    LearnedValueStore.EndBeamRootCache(prevBeamRootCache);
                }
                }
                catch (Exception ex)
                {
                    try
                    {
                        BattleTraceRecorder.SafePrint(string.Format(
                            "[AiTeammate][NativeP2] DecideLiveDetailedCore exception -> emergency reflection fallback actor={0} round={1} ex={2}: {3}",
                            actorTag, cs.RoundNumber, ex.GetType().Name, ex.Message));
                    }
                    catch { }
                    result.Clear();
                    var fbSteps = BuildEmergencyReflectionFallbackPlan(cs, p2);
                    if (fbSteps != null && fbSteps.Count > 0)
                    {
                        return fbSteps;
                    }
                }
            }

            result.Add(new NativePlannedAction
            {
                CardModel = null,
                TargetCreature = null,
                Action = new EngineAction { Kind = "end_turn", Card = null, Tgt = -1, Ord = result.Count }
            });
            return result;
            }
            finally
            {
                if (switchedLocalCtx)
                {
                    MegaCrit.Sts2.Core.Context.LocalContext.NetId = prevLocalCtxNetId;
                }
            }
        }

        private static float SafeReadDynamicVarFloat(CardModel c, string varName)
        {
            if (c == null || string.IsNullOrEmpty(varName)) return 0f;
            try
            {
                if (c.DynamicVars != null && c.DynamicVars.ContainsKey(varName) && c.DynamicVars[varName] != null)
                {
                    float val = (float)c.DynamicVars[varName].BaseValue;
                    if (!float.IsNaN(val) && !float.IsInfinity(val)) return val;
                }
            }
            catch { }
            return 0f;
        }

        public static Creature ResolveEmergencyFallbackTarget(CombatState cs, Player actor, CardModel card, out bool validTargetFound, out int tgtIdx)
        {
            validTargetFound = true;
            tgtIdx = -1;
            if (card == null || cs == null) return null;

            MegaCrit.Sts2.Core.Entities.Cards.TargetType tt = card.TargetType;
            if (tt == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyEnemy)
            {
                validTargetFound = false;
                if (cs.Enemies != null)
                {
                    for (int ei = 0; ei < cs.Enemies.Count; ei++)
                    {
                        Creature enemy = cs.Enemies[ei];
                        if (enemy == null || !enemy.IsAlive || enemy.CurrentHp <= 0) continue;
                        bool ok = true;
                        try { ok = card.IsValidTarget(enemy); } catch { ok = true; }
                        if (ok)
                        {
                            validTargetFound = true;
                            tgtIdx = ei;
                            return enemy;
                        }
                    }
                }
                return null;
            }

            if (tt == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyAlly
                || tt == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyPlayer)
            {
                validTargetFound = false;
                if (cs.Players != null)
                {
                    for (int pi = 0; pi < cs.Players.Count; pi++)
                    {
                        Player pl = cs.Players[pi];
                        if (pl == null || object.ReferenceEquals(pl, actor) || pl.Creature == null || !pl.Creature.IsAlive || pl.Creature.CurrentHp <= 0) continue;
                        bool ok = true;
                        try { ok = card.IsValidTarget(pl.Creature); } catch { ok = true; }
                        if (ok)
                        {
                            validTargetFound = true;
                            return pl.Creature;
                        }
                    }
                }
                if (tt == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyPlayer
                    && actor != null && actor.Creature != null && actor.Creature.IsAlive && actor.Creature.CurrentHp > 0)
                {
                    bool selfOk = true;
                    try { selfOk = card.IsValidTarget(actor.Creature); } catch { selfOk = true; }
                    if (selfOk)
                    {
                        validTargetFound = true;
                        return actor.Creature;
                    }
                }
                return null;
            }

            // Self, None, AllEnemies, AllAllies, RandomEnemy, TargetedNoCreature, Osty
            return null;
        }

        public static List<NativePlannedAction> BuildEmergencyReflectionFallbackPlan(CombatState cs, Player p2)
        {
            var plan = new List<NativePlannedAction>();
            if (cs != null && p2 != null && p2.PlayerCombatState != null && p2.PlayerCombatState.Hand != null && p2.PlayerCombatState.Hand.Cards != null)
            {
                var hand = p2.PlayerCombatState.Hand.Cards;
                var scored = new List<KeyValuePair<double, NativePlannedAction>>();
                int energy = Math.Max(0, p2.PlayerCombatState.Energy);
                int combatGen = ReloadGenerationWatchdog5_262.CombatGen;
                for (int i = 0; i < hand.Count; i++)
                {
                    CardModel c = hand[i];
                    if (c == null) continue;
                    try
                    {
                        if (CombatCardBlacklistAndWatchdog.IsCardBlacklisted(p2.NetId, c, cs.RoundNumber, combatGen)) continue;
                        if (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Curse
                            || c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Status)
                        {
                            continue;
                        }
                        if (!TurnCoordinator.CheckIsPlayable(c) || !TurnCoordinator.IsAffordable(c, p2)) continue;

                        int cost = 0;
                        try { if (c.EnergyCost != null) cost = Math.Max(0, c.EnergyCost.GetWithModifiers(MegaCrit.Sts2.Core.Entities.Cards.CostModifiers.All)); } catch { }
                        if (cost > energy) continue;

                        bool hasTgt;
                        int tgtIdx;
                        Creature tgt = ResolveEmergencyFallbackTarget(cs, p2, c, out hasTgt, out tgtIdx);
                        if (!hasTgt) continue;

                        float dmg = Math.Max(SafeReadDynamicVarFloat(c, "Damage"), SafeReadDynamicVarFloat(c, "CalculatedDamage"));
                        float blk = Math.Max(SafeReadDynamicVarFloat(c, "Block"), SafeReadDynamicVarFloat(c, "CalculatedBlock"));
                        double score = dmg * 1.4 + blk * 1.2 + (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Power ? 10.0 : 2.0) + (cost == 0 ? 4.0 : 0.0);
                        scored.Add(new KeyValuePair<double, NativePlannedAction>(score, new NativePlannedAction
                        {
                            CardModel = c,
                            TargetCreature = tgt,
                            Action = new EngineAction
                            {
                                Kind = "play_card",
                                Card = BattleTraceRecorder.FormatCard(c),
                                Tgt = tgtIdx,
                                Ord = scored.Count
                            }
                        }));
                    }
                    catch { }
                }

                scored.Sort(delegate(KeyValuePair<double, NativePlannedAction> a, KeyValuePair<double, NativePlannedAction> b)
                {
                    return b.Key.CompareTo(a.Key);
                });
                for (int i = 0; i < scored.Count; i++)
                {
                    scored[i].Value.Action.Ord = i;
                    plan.Add(scored[i].Value);
                }
            }

            plan.Add(new NativePlannedAction
            {
                CardModel = null,
                TargetCreature = null,
                Action = new EngineAction { Kind = "end_turn", Card = null, Tgt = -1, Ord = plan.Count }
            });
            return plan;
        }

        public sealed class PendingSimExpectation
        {
            public int Round;
            public string ActorTag;
            public string StepsText;
            public int ExpectedEnemyTotalHp;
            public int ExpectedActorBlock;
            public int ExpectedActorEnergy;
        }

        private static readonly Dictionary<ulong, PendingSimExpectation> _pendingSimExpectations = new Dictionary<ulong, PendingSimExpectation>();

        internal static string FormatXrayStepsText(BeamNode node)
        {
            if (node == null || node.Steps == null || node.Steps.Count == 0) return "END_TURN";
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < node.Steps.Count; i++)
            {
                if (i > 0) sb.Append("->");
                var st = node.Steps[i];
                if (st == null || st.Action == null) { sb.Append("?"); continue; }
                if (st.Action.Kind == "use_potion")
                {
                    string pid = (st.PotionModel != null && st.PotionModel.Id != null) ? st.PotionModel.Id.Entry : "POTION";
                    sb.Append("POT:").Append(pid);
                }
                else
                {
                    string cid = (st.CardModel != null && st.CardModel.Id != null) ? st.CardModel.Id.Entry : (st.Action.Card ?? "CARD");
                    sb.Append(cid);
                }
            }
            return sb.ToString();
        }

        internal static string FormatSimMismatchIfAny(
            int round,
            string actorTag,
            string stepsText,
            int predEnemyHp,
            int actualEnemyHp,
            int predBlock,
            int actualBlock,
            int predEnergy,
            int actualEnergy)
        {
            int dEnemy = actualEnemyHp - predEnemyHp;
            int dBlk = actualBlock - predBlock;
            int dEn = actualEnergy - predEnergy;
            if (dEnemy == 0 && dBlk == 0 && dEn == 0) return null;
            return string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "[AiTeammate][SimMismatch] turn={0} actor={1} plan=[{2}] enemyHp={3}->{4}(d={5:+0;-0;0}) block={6}->{7}(d={8:+0;-0;0}) energy={9}->{10}(d={11:+0;-0;0})",
                round, actorTag ?? "P2", stepsText ?? "END_TURN",
                predEnemyHp, actualEnemyHp, dEnemy,
                predBlock, actualBlock, dBlk,
                predEnergy, actualEnergy, dEn);
        }

        private static int ComputeLiveAliveEnemyTotalHp(CombatState cs)
        {
            if (cs == null || cs.Enemies == null) return 0;
            int sum = 0;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                Creature e = cs.Enemies[i];
                if (e != null && e.IsAlive && e.CurrentHp > 0) sum += e.CurrentHp;
            }
            return sum;
        }

        private static int ComputePredictedEnemyTotalHp(CombatState cs, LearnedValueStore.SimCombatOverlay sim)
        {
            if (cs == null || cs.Enemies == null) return 0;
            int sum = 0;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                Creature e = cs.Enemies[i];
                if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                int extra = (sim != null && sim.SimExtraDamage.ContainsKey(e)) ? sim.SimExtraDamage[e] : 0;
                int addedBlk = (sim != null && sim.SimEnemyAddedBlock.ContainsKey(e)) ? sim.SimEnemyAddedBlock[e] : 0;
                int blk = Math.Max(0, e.Block + addedBlk);
                int hpDmg = Math.Max(0, extra - blk);
                int remHp = Math.Max(0, e.CurrentHp - hpDmg);
                sum += remHp;
            }
            return sum;
        }

        public static void ReconcileAndClearSimExpectation(CombatState cs, Player actor)
        {
            if (cs == null || actor == null) return;
            PendingSimExpectation exp;
            if (!_pendingSimExpectations.TryGetValue(actor.NetId, out exp) || exp == null) return;
            _pendingSimExpectations.Remove(actor.NetId);
            if (exp.Round != cs.RoundNumber) return;
            int actualEnemyHp = ComputeLiveAliveEnemyTotalHp(cs);
            int actualBlk = (actor.Creature != null) ? Math.Max(0, actor.Creature.Block) : 0;
            int actualEn = (actor.PlayerCombatState != null) ? actor.PlayerCombatState.Energy : 0;
            string mismatch = FormatSimMismatchIfAny(
                cs.RoundNumber, exp.ActorTag, exp.StepsText,
                exp.ExpectedEnemyTotalHp, actualEnemyHp,
                exp.ExpectedActorBlock, actualBlk,
                exp.ExpectedActorEnergy, actualEn);
            if (!string.IsNullOrEmpty(mismatch))
            {
                BattleTraceRecorder.SafePrint(mismatch);
            }
        }

        public const string EnvForceBranch = "AITEAMMATE_FORCE_BRANCH";

        public struct CounterfactualBranchSpec
        {
            public int Turn;
            public ulong ActorNetId;
            public int DecisionSeq;
            public int CandRank;
        }

        private static readonly object _decisionSeqLock = new object();
        private static CombatState _lastDecisionSeqCombatRef;
        private static int _lastDecisionSeqRound = -1;
        private static readonly Dictionary<ulong, int> _decisionSeqByActor = new Dictionary<ulong, int>();

        public static void ResetDecisionSeqForTests()
        {
            lock (_decisionSeqLock)
            {
                _lastDecisionSeqCombatRef = null;
                _lastDecisionSeqRound = -1;
                _decisionSeqByActor.Clear();
            }
        }

        internal static int NextDecisionSeqForTraceOrHeadless(CombatState cs, ulong actorNetId)
        {
            int round = cs != null ? cs.RoundNumber : 0;
            lock (_decisionSeqLock)
            {
                if (!object.ReferenceEquals(_lastDecisionSeqCombatRef, cs) || _lastDecisionSeqRound != round)
                {
                    _lastDecisionSeqCombatRef = cs;
                    _lastDecisionSeqRound = round;
                    _decisionSeqByActor.Clear();
                }
                int seq = 0;
                if (_decisionSeqByActor.TryGetValue(actorNetId, out seq))
                {
                    _decisionSeqByActor[actorNetId] = seq + 1;
                    return seq;
                }
                _decisionSeqByActor[actorNetId] = 1;
                return 0;
            }
        }

        public static bool TryParseForceBranchSpec(string raw, out CounterfactualBranchSpec spec)
        {
            spec = default(CounterfactualBranchSpec);
            if (string.IsNullOrEmpty(raw)) return false;
            string trimmed = raw.Trim();
            if (trimmed.Length == 0) return false;
            string[] parts = trimmed.Split(':');
            if (parts.Length != 3 && parts.Length != 4) return false;
            var ic = System.Globalization.CultureInfo.InvariantCulture;
            int turn;
            ulong actorNetId;
            int decisionSeq = 0;
            int candRank;
            if (!int.TryParse(parts[0].Trim(), System.Globalization.NumberStyles.Integer, ic, out turn) || turn < 1) return false;
            if (!ulong.TryParse(parts[1].Trim(), System.Globalization.NumberStyles.Integer, ic, out actorNetId)) return false;
            if (parts.Length == 4)
            {
                if (!int.TryParse(parts[2].Trim(), System.Globalization.NumberStyles.Integer, ic, out decisionSeq) || decisionSeq < 0) return false;
                if (!int.TryParse(parts[3].Trim(), System.Globalization.NumberStyles.Integer, ic, out candRank) || candRank < 0) return false;
            }
            else
            {
                if (!int.TryParse(parts[2].Trim(), System.Globalization.NumberStyles.Integer, ic, out candRank) || candRank < 0) return false;
            }
            spec.Turn = turn;
            spec.ActorNetId = actorNetId;
            spec.DecisionSeq = decisionSeq;
            spec.CandRank = candRank;
            return true;
        }

        public static bool TryMatchAndSelectCounterfactualBranch(
            bool isHeadlessActive,
            string rawEnv,
            int turn,
            ulong actorNetId,
            int decisionSeq,
            IList<BeamNode> candidates,
            out BeamNode forcedNode,
            out int forcedRank)
        {
            forcedNode = null;
            forcedRank = -1;
            if (!isHeadlessActive) return false;
            CounterfactualBranchSpec spec;
            if (!TryParseForceBranchSpec(rawEnv, out spec)) return false;
            if (spec.Turn != turn || spec.ActorNetId != actorNetId || spec.DecisionSeq != decisionSeq) return false;
            if (candidates == null || spec.CandRank < 0 || spec.CandRank >= candidates.Count) return false;
            BeamNode chosen = candidates[spec.CandRank];
            if (chosen == null) return false;
            forcedNode = chosen;
            forcedRank = spec.CandRank;
            return true;
        }

        private static string FormatStepTokenWithTarget(CombatState cs, NativePlannedAction st)
        {
            if (st == null || st.Action == null) return "";
            int tgt = st.Action.Tgt;
            if (tgt < 0 && st.TargetCreature != null && cs != null && cs.Enemies != null)
            {
                for (int ei = 0; ei < cs.Enemies.Count; ei++)
                {
                    if (object.ReferenceEquals(cs.Enemies[ei], st.TargetCreature))
                    {
                        tgt = ei;
                        break;
                    }
                }
            }
            string baseName;
            if (st.Action.Kind == "use_potion")
            {
                string pid = (st.PotionModel != null && st.PotionModel.Id != null) ? st.PotionModel.Id.Entry : "POTION";
                baseName = "POT:" + pid;
            }
            else
            {
                baseName = (st.CardModel != null && st.CardModel.Id != null) ? st.CardModel.Id.Entry : (st.Action.Card ?? "CARD");
            }
            if (tgt >= 0)
            {
                return baseName + "@" + tgt.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            return baseName;
        }

        private static string FormatBeamStepsForLog(CombatState cs, BeamNode node)
        {
            if (node == null || node.Steps == null || node.Steps.Count == 0) return "END_TURN";
            var sb = new System.Text.StringBuilder(64);
            for (int i = 0; i < node.Steps.Count; i++)
            {
                string tok = FormatStepTokenWithTarget(cs, node.Steps[i]);
                if (string.IsNullOrEmpty(tok)) continue;
                if (sb.Length > 0) sb.Append("->");
                sb.Append(tok);
            }
            return sb.Length > 0 ? sb.ToString() : "END_TURN";
        }

        private static void EmitBeamCandidatesToTrace(
            CombatState cs,
            Player actor,
            int startEnergy,
            int nodesEvaluated,
            long elapsedMs,
            BeamNode winner,
            List<BeamNode> rerankCands,
            List<double> rerankScores,
            CombatCrossAttnReranker5_226.RerankTraceSummary rerankTrace,
            List<BeamNode> allCandidateNodes,
            BeamNode rootNode,
            int decisionSeq)
        {
            if (cs == null || actor == null || !BattleTraceRecorder.IsRecording) return;
            List<BeamNode> cands = rerankCands;
            List<double> scores = rerankScores;
            if (cands == null || cands.Count == 0)
            {
                cands = SelectTopKDiverseCandidates(cs, actor, startEnergy, allCandidateNodes, rootNode, out scores, 8);
            }
            if (cands == null || cands.Count == 0) return;

            int cap = Math.Min(8, cands.Count);
            var items = new List<BattleTraceRecorder.BeamCandidateTraceItem>(cap);
            bool nnueOn = CombatNnueEvaluator5_193.IsLoaded;

            float[] ctxFeat = new float[PostSimCandidateFeatures5_313.CtxFeatureDim];
            PostSimCandidateFeatures5_313.ExtractContextFeatures(cs, actor, ctxFeat);
            bool baselineAnyAllyLethal = PostSimCandidateFeatures5_313.ComputeBaselineAnyAllyLethal(cs, actor);

            for (int i = 0; i < cap; i++)
            {
                BeamNode cand = cands[i];
                if (cand == null) continue;

                float[] candFeat = new float[PostSimCandidateFeatures5_313.CandFeatureDim];
                PostSimCandidateFeatures5_313.PostSimCandidateSummary psSummary;
                PostSimCandidateFeatures5_313.ExtractCandidateFeatures(
                    cs, actor, cand, candFeat, out psSummary, startEnergy, baselineAnyAllyLethal);

                double preTotalScore = (scores != null && i < scores.Count) ? scores[i] : GetCachedTerminalBeamScore(cs, actor, startEnergy, cand);
                double nnueRaw = 0.0;
                double nnueW = 0.0;
                if (nnueOn)
                {
                    int selfLoss = (cand.Sim != null) ? cand.Sim.SimSelfHpLossFromCards : 0;
                    CombatNnueEvaluator5_193.TryComputeXrayBreakdown(
                        cs, actor, cand.Sim, cand.Energy,
                        psSummary.SelfNetLoss + selfLoss, psSummary.RemainingIncomingRaw + selfLoss,
                        psSummary.BoardCleared, psSummary.Kills > 0, preTotalScore, out nnueRaw, out nnueW);
                }
                double rerankRes = 0.0;
                double finalScore = preTotalScore;
                if (rerankTrace != null && i < rerankTrace.Entries.Count)
                {
                    rerankRes = rerankTrace.Entries[i].WeightedResidual;
                    finalScore = rerankTrace.Entries[i].FinalScore;
                }

                var item = new BattleTraceRecorder.BeamCandidateTraceItem
                {
                    Rank = i,
                    BaseScore = preTotalScore - nnueW,
                    PreTotalScore = preTotalScore,
                    HasPreTotalScore = true,
                    NnueRes = nnueW,
                    RerankRes = rerankRes,
                    FinalScore = finalScore,
                    SelfNetLoss = psSummary.SelfNetLoss,
                    AllyMaxNetLoss = psSummary.CoopSnap.AllyMaxNetIncoming,
                    EnemyDmgTotal = psSummary.EnemyDmgTotal,
                    Kills = psSummary.Kills,
                    CandFeatures = candFeat
                };
                if (cand.Steps != null && cand.Steps.Count > 0)
                {
                    for (int si = 0; si < cand.Steps.Count; si++)
                    {
                        string tok = FormatStepTokenWithTarget(cs, cand.Steps[si]);
                        if (!string.IsNullOrEmpty(tok)) item.Steps.Add(tok);
                    }
                    if (item.Steps.Count == 0) item.Steps.Add("END_TURN");
                }
                else
                {
                    item.Steps.Add("END_TURN");
                }
                items.Add(item);
            }

            if (items.Count == 0) return;

            int chosenIdx = 0;
            for (int i = 0; i < cap; i++)
            {
                if (object.ReferenceEquals(cands[i], winner))
                {
                    chosenIdx = i;
                    break;
                }
            }
            var chosenItemRef = (chosenIdx >= 0 && chosenIdx < items.Count) ? items[chosenIdx] : items[0];

            items.Sort(delegate(BattleTraceRecorder.BeamCandidateTraceItem a, BattleTraceRecorder.BeamCandidateTraceItem b)
            {
                return b.FinalScore.CompareTo(a.FinalScore);
            });
            int chosenRank = 0;
            for (int i = 0; i < items.Count; i++)
            {
                items[i].Rank = i;
                if (object.ReferenceEquals(items[i], chosenItemRef)) chosenRank = i;
            }
            double margin = items.Count >= 2 ? (items[0].FinalScore - items[1].FinalScore) : 0.0;
            string actorChar = (actor.Character != null && actor.Character.Id != null)
                ? (actor.Character.Id.Entry ?? actor.Character.Id.ToString())
                : "UNKNOWN";
            bool isRerankFlipped = (rerankTrace != null && rerankTrace.WinnerBeforeRank > 0);

            BattleTraceRecorder.RecordBeamCandidates(
                cs.RoundNumber, actor.NetId, actorChar, chosenRank, margin, nodesEvaluated, elapsedMs, items,
                decisionSeq, isRerankFlipped, ctxFeat, PostSimCandidateFeatures5_313.FeatureSchemaVersion);
        }

        private static void EmitDecisionXrayLog(
            CombatState cs,
            Player actor,
            string actorTag,
            int startEnergy,
            int startStars,
            int beamWidth,
            int nodesEvaluated,
            long elapsedMs,
            BeamNode winner,
            List<BeamNode> rerankCands,
            List<double> rerankScores,
            CombatCrossAttnReranker5_226.RerankTraceSummary rerankTrace,
            List<BeamNode> allCandidateNodes,
            BeamNode rootNode)
        {
            if (cs == null || actor == null || actor.Creature == null) return;
            double rootInc, rootNet, rootDmg;
            bool rootFatal;
            int rootKills, rootBlk;
            ComputeActorCombatOutcomeSummary(cs, actor, rootNode != null ? rootNode.Sim : null,
                out rootInc, out rootNet, out rootFatal, out rootDmg, out rootKills, out rootBlk);

            int hp = actor.Creature.CurrentHp;
            int maxHp = Math.Max(1, actor.Creature.MaxHp);
            int baseBlk = Math.Max(0, actor.Creature.Block);
            bool hiPerf = FlowCoordinator.IsHighPerformanceCombatAiEffective();
            bool nnueOn = CombatNnueEvaluator5_193.IsLoaded;
            bool rerankOn = rerankTrace != null && (CombatCrossAttnReranker5_226.IsLoaded || PairwiseReranker5_315.IsLoaded);
            string modeStr = TurnCoordinator.UseNativeCombatEngine ? "Native" : "Fallback";

            BattleTraceRecorder.SafePrint(string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "[AiTeammate][XRay] turn={0} actor={1} mode={2} hiPerf={3} beamW={4} nodes={5} ms={6} nnue={7} rerank={8} incoming={9:F0} hp={10}/{11} blk={12} en={13} stars={14} flip={15}",
                cs.RoundNumber, actorTag, modeStr, hiPerf ? 1 : 0, beamWidth, nodesEvaluated, elapsedMs,
                nnueOn ? 1 : 0, rerankOn ? 1 : 0, rootInc, hp, maxHp, baseBlk, startEnergy, startStars,
                rerankTrace != null ? rerankTrace.FlipReason : "off"));

            List<BeamNode> displayNodes;
            List<double> displayScores;
            if (rerankCands != null && rerankCands.Count > 0)
            {
                displayNodes = rerankCands;
                displayScores = rerankScores;
            }
            else
            {
                displayNodes = SelectTopKDiverseCandidates(cs, actor, startEnergy, allCandidateNodes, rootNode, out displayScores, 5);
            }

            double hpRatio = (double)hp / maxHp;
            int count = Math.Min(5, displayNodes != null ? displayNodes.Count : 0);
            for (int i = 0; i < count; i++)
            {
                BeamNode cand = displayNodes[i];
                if (cand == null) continue;
                double candInc, candNet, candDmg;
                bool candFatal;
                int candKills, candBlk;
                ComputeActorCombatOutcomeSummary(cs, actor, cand.Sim,
                    out candInc, out candNet, out candFatal, out candDmg, out candKills, out candBlk);
                bool hasSynergy = HasBlockRetentionOrConversionSynergy(actor, cand.Sim);
                int overBlk = Math.Max(0, candBlk - (int)Math.Ceiling(candInc));
                double blockedDmg = ComputeIncrementalBlockedDamage(candInc, baseBlk, candBlk);
                double blockWeight = (hpRatio < 0.60 || candInc >= hp * 0.35) ? 3.15 : 2.35;
                double hpLossWeight = (hpRatio < 0.40) ? 5.2 : (hpRatio < 0.60 ? 4.2 : 3.15);
                double dmgScore = candDmg * 1.22 + candKills * 85.0;
                double blkScore = blockedDmg * blockWeight;
                double hpPen = candNet * hpLossWeight;
                double ovBlkPen = ComputePureOverblockPenalty(candInc, baseBlk, candBlk, hasSynergy, false, 1);
                double remEnPen = (cand.Steps != null && cand.Steps.Count > 0) ? Math.Max(0, cand.Energy) * 6.0 : 0.0;
                double baseScore = (displayScores != null && i < displayScores.Count) ? displayScores[i] : GetCachedTerminalBeamScore(cs, actor, startEnergy, cand);

                double nnueRaw = 0.0;
                double nnueW = 0.0;
                if (nnueOn)
                {
                    int selfLoss = (cand.Sim != null) ? cand.Sim.SimSelfHpLossFromCards : 0;
                    CombatNnueEvaluator5_193.TryComputeXrayBreakdown(
                        cs, actor, cand.Sim, cand.Energy, candNet + selfLoss, candInc + selfLoss,
                        false, candKills > 0, baseScore, out nnueRaw, out nnueW);
                }

                string rerankPart = "";
                if (rerankTrace != null && i < rerankTrace.Entries.Count)
                {
                    var rt = rerankTrace.Entries[i];
                    rerankPart = string.Format(
                        System.Globalization.CultureInfo.InvariantCulture,
                        " caRaw={0:F4} caRes={1:F2} final={2:F2}",
                        rt.RawDelta, rt.WeightedResidual, rt.FinalScore);
                }
                else
                {
                    rerankPart = string.Format(
                        System.Globalization.CultureInfo.InvariantCulture,
                        " final={0:F2}", baseScore);
                }
                bool isWin = object.ReferenceEquals(cand, winner);
                BattleTraceRecorder.SafePrint(string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "[AiTeammate][XRay]   #{0}{1} [{2}] sim(dmg={3:F0} k={4} inc={5:F0} net={6:F0} ovBlk={7} remEn={8}) heur(dmg={9:F1} blk={10:F1} hpPen=-{11:F1} ovPen=-{12:F1} enPen=-{13:F1} nnue={14:F3}/{15:F2}) pre={16:F2}{17}",
                    i + 1, isWin ? "*WIN" : "", FormatXrayStepsText(cand),
                    candDmg, candKills, candInc, candNet, overBlk, cand.Energy,
                    dmgScore, blkScore, hpPen, ovBlkPen, remEnPen, nnueRaw, nnueW,
                    baseScore, rerankPart));
            }

            if (winner != null)
            {
                double wInc, wNet, wDmg;
                bool wFatal;
                int wKills, wBlk;
                ComputeActorCombatOutcomeSummary(cs, actor, winner.Sim,
                    out wInc, out wNet, out wFatal, out wDmg, out wKills, out wBlk);
                _pendingSimExpectations[actor.NetId] = new PendingSimExpectation
                {
                    Round = cs.RoundNumber,
                    ActorTag = actorTag,
                    StepsText = FormatXrayStepsText(winner),
                    ExpectedEnemyTotalHp = ComputePredictedEnemyTotalHp(cs, winner.Sim),
                    ExpectedActorBlock = wBlk,
                    ExpectedActorEnergy = winner.Energy
                };
            }
        }

        private static SearchTreeDebugSnapshot CaptureSearchTreeSnapshot(
            CombatState cs,
            Player actor,
            int startEnergy,
            BeamNode bestComplete,
            List<BeamNode> allCandidateNodes,
            int nodesEvaluated,
            long elapsedMs)
        {
            string actorTag = ResolveActorTag(cs, actor);
            string charId = "";
            try { if (actor != null && actor.Character != null && actor.Character.Id != null) charId = actor.Character.Id.Entry ?? ""; } catch { }
            string charTitle = LearnedValueStore.GetLocalizedCharacterTitle(actor);
            int totalDoom = 0;
            if (cs != null && cs.Enemies != null)
            {
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    if (cs.Enemies[i] != null && cs.Enemies[i].IsAlive) totalDoom += LearnedValueStore.GetCreatureTotalDoom(cs.Enemies[i], null);
                }
            }
            int remEnergy = (bestComplete != null && bestComplete.Sim != null) ? bestComplete.Sim.SimEnergy : startEnergy;
            bool isDead = (actor != null && actor.Creature != null && (!actor.Creature.IsAlive || actor.Creature.CurrentHp <= 0));
            var snap = new SearchTreeDebugSnapshot
            {
                CombatRef = cs,
                ActorTag = actorTag,
                CharacterId = charId,
                CharacterTitle = charTitle,
                RoundNumber = cs != null ? cs.RoundNumber : 0,
                Energy = startEnergy,
                RemainingEnergy = remEnergy,
                Stars = LearnedValueStore.GetActorAvailableStars(actor, null),
                OstyAlive = LearnedValueStore.GetActorOstyAlive(actor, null),
                OstyHp = LearnedValueStore.GetActorOstyHp(actor, null),
                TotalEnemyDoom = totalDoom,
                NodesEvaluated = nodesEvaluated,
                ElapsedMs = elapsedMs,
                IsDead = isDead,
                PhaseStatus = "出牌中",
                ExecutedStepsAtCapture = ExecutedStepsThisTurnByPlayer.ContainsKey(actorTag)
                    ? ExecutedStepsThisTurnByPlayer[actorTag] : 0,
                EnemySummaryText = BuildEnemySummaryText(cs),
                ActorPowersSummaryText = LearnedValueStore.BuildActorPowersSummaryText(actor),
                EnemyPowersExplainText = LearnedValueStore.BuildEnemyPowersExplainText(cs),
                HandEnchantmentLegendText = BuildHandEnchantmentLegendText(actor),
                OrbSummaryText = LearnedValueStore.BuildOrbSummaryText(actor),
                CapturedAtTicks = DateTime.UtcNow.Ticks
            };

            var pool = new List<BeamNode>();
            if (bestComplete != null && bestComplete.Steps != null) pool.Add(bestComplete);
            if (allCandidateNodes != null)
            {
                for (int i = 0; i < allCandidateNodes.Count; i++)
                {
                    var n = allCandidateNodes[i];
                    if (n != null && n.Steps != null && !pool.Contains(n)) pool.Add(n);
                }
            }
            pool.Sort(delegate(BeamNode a, BeamNode b)
            {
                return GetCachedTerminalBeamScore(cs, actor, startEnergy, b).CompareTo(GetCachedTerminalBeamScore(cs, actor, startEnergy, a));
            });

            int baseActorBlock = (actor != null && actor.Creature != null) ? actor.Creature.Block : 0;
            double totalEnemyIncomingRoot = ComputeTotalEnemyIncomingForActor(cs, actor);
            var seenSeqs = new HashSet<string>(StringComparer.Ordinal);
            var enemyNames = LearnedValueStore.BuildDisambiguatedEnemyNames(cs);
            for (int i = 0; i < pool.Count; i++)
            {
                var node = pool[i];
                string seqText = FormatBeamSteps(cs, actor, node, enemyNames);
                if (!seenSeqs.Add(seqText)) continue;
                if (snap.TopLines.Count >= 3) continue;

                double dmg = 0.0;
                int kills = 0;
                if (cs != null && cs.Enemies != null && node.Sim != null)
                {
                    for (int ei = 0; ei < cs.Enemies.Count; ei++)
                    {
                        var e = cs.Enemies[ei];
                        if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                        int ed = node.Sim.SimExtraDamage.ContainsKey(e) ? node.Sim.SimExtraDamage[e] : 0;
                        int td = LearnedValueStore.GetCreatureTotalDoom(e, node.Sim);
                        int tp = LearnedValueStore.EstimatePoisonDamageNextTurn(e, node.Sim);
                        int rem = e.CurrentHp + Math.Max(0, e.Block) - ed;
                        dmg += Math.Min(e.CurrentHp + Math.Max(0, e.Block), ed);
                        if (rem <= 0 || (td + tp > 0 && rem <= (td + tp))) kills++;
                    }
                }
                int orbBlk = 0;
                double orbDmg = 0.0;
                double orbInvest = 0.0;
                if (node.Sim != null)
                {
                    LearnedValueStore.ComputeEndOfTurnOrbPassives(actor, cs, node.Sim, out orbBlk, out orbDmg, out orbInvest);
                }
                int finalBlk = baseActorBlock + (node.Sim != null ? node.Sim.SimActorBlock : 0) + orbBlk;
                int blkGain = Math.Max(0, finalBlk - baseActorBlock);
                double netHpLoss = Math.Max(0.0, totalEnemyIncomingRoot - finalBlk);
                double termSc = GetCachedTerminalBeamScore(cs, actor, startEnergy, node);
                int lineRemE = (node.Sim != null) ? Math.Max(0, node.Sim.SimEnergy) : startEnergy;
                int lineSpentE = Math.Max(0, startEnergy - lineRemE);
                snap.TopLines.Add(new SearchTreeCandidateLine
                {
                    Rank = snap.TopLines.Count + 1,
                    TerminalScore = termSc,
                    SimDamage = dmg + orbDmg,
                    KillCount = kills,
                    FinalBlock = finalBlk,
                    BlockedDamage = blkGain,
                    ExpectedDamageTaken = netHpLoss,
                    NextTurnInvest = LearnedValueStore.NextTurnInvestValue(node.Sim, false, false) + orbInvest,
                    EnergySpent = lineSpentE,
                    RemainingEnergyAfter = lineRemE,
                    StepsText = seqText
                });
            }
            snap.TotalRoutesFound = Math.Max(seenSeqs.Count, snap.TopLines.Count);
            int handCardsNow = (actor != null && actor.PlayerCombatState != null && actor.PlayerCombatState.Hand != null && actor.PlayerCombatState.Hand.Cards != null)
                ? actor.PlayerCombatState.Hand.Cards.Count : 0;
            if (isDead)
            {
                snap.IsEndedOrDead = true;
                snap.StatusNote = "[已阵亡]";
            }
            else if (snap.TopLines.Count == 0 && startEnergy <= 0)
            {
                snap.IsEndedOrDead = true;
                snap.StatusNote = "[本回合行动已完成] (即将进入下回合)";
            }

            if (snap.TopLines.Count > 0)
            {
                LatestSnapshotByPlayer[actorTag] = snap;
                LatestSnapshot = snap;
                LastNonEmptySnapshotByPlayer[actorTag] = snap;
                System.Threading.Interlocked.Increment(ref SnapshotVersion);
            }
            else
            {
                SearchTreeDebugSnapshot prevNonEmpty = null;
                bool hasPrevNonEmpty = LastNonEmptySnapshotByPlayer.TryGetValue(actorTag, out prevNonEmpty)
                    && prevNonEmpty != null && prevNonEmpty.CombatRef == cs && prevNonEmpty.RoundNumber == snap.RoundNumber;
                if (isDead)
                {
                    LatestSnapshotByPlayer[actorTag] = snap;
                    LatestSnapshot = snap;
                    System.Threading.Interlocked.Increment(ref SnapshotVersion);
                }
                else if (hasPrevNonEmpty)
                {
                    prevNonEmpty.RemainingEnergy = startEnergy;
                    prevNonEmpty.Stars = snap.Stars;
                    prevNonEmpty.OstyAlive = snap.OstyAlive;
                    prevNonEmpty.OstyHp = snap.OstyHp;
                    prevNonEmpty.TotalEnemyDoom = snap.TotalEnemyDoom;
                    prevNonEmpty.EnemySummaryText = snap.EnemySummaryText;
                    if (startEnergy <= 0)
                    {
                        prevNonEmpty.IsEndedOrDead = true;
                        prevNonEmpty.StatusNote = "[本回合行动已完成] (即将进入下回合)";
                    }
                    LatestSnapshotByPlayer[actorTag] = snap;
                    LatestSnapshot = snap;
                    System.Threading.Interlocked.Increment(ref SnapshotVersion);
                }
                else if (handCardsNow > 0)
                {
                    // #5.155 Truly has cards in hand at turn start with 0 legal plays (no prior plan to wipe)
                    snap.IsEndedOrDead = false;
                    snap.StatusNote = "";
                    LatestSnapshotByPlayer[actorTag] = snap;
                    LatestSnapshot = snap;
                    System.Threading.Interlocked.Increment(ref SnapshotVersion);
                }
                // else: handCardsNow == 0 and no prior plan -> pre-draw setup, never write empty placeholder!
            }
            return snap;
        }

        private static double ComputeTotalEnemyIncomingForActor(CombatState cs, Player actor)
        {
            if (cs == null || cs.Enemies == null) return 0.0;
            double sum = 0.0;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                var e = cs.Enemies[i];
                if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                try
                {
                    if (e.Monster != null && e.Monster.NextMove != null && e.Monster.NextMove.Intents != null)
                    {
                        foreach (var intent in e.Monster.NextMove.Intents)
                        {
                            if (intent is MegaCrit.Sts2.Core.MonsterMoves.Intents.AttackIntent)
                            {
                                sum += Math.Max(0.0, LearnedValueStore.ComputeEnemyAttackIntentDamageForActor(
                                    (MegaCrit.Sts2.Core.MonsterMoves.Intents.AttackIntent)intent, actor, cs, e, false));
                            }
                        }
                    }
                }
                catch { }
            }
            return sum;
        }

        private static string BuildEnemySummaryText(CombatState cs)
        {
            if (cs == null || cs.Enemies == null) return "";
            var enemyNames = LearnedValueStore.BuildDisambiguatedEnemyNames(cs);
            var list = new List<string>();
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                var e = cs.Enemies[i];
                if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                string name = enemyNames.ContainsKey(e) ? enemyNames[e] : LearnedValueStore.GetLocalizedMonsterTitle(e);
                var pws = new List<string>();
                if (e.Powers != null)
                {
                    for (int pi = 0; pi < e.Powers.Count; pi++)
                    {
                        var pw = e.Powers[pi];
                        if (pw == null) continue;
                        string pTitle = LearnedValueStore.GetLocalizedPowerTitle(pw);
                        if (string.IsNullOrEmpty(pTitle)) continue;
                        pws.Add(pw.Amount != 0 ? (pTitle + pw.Amount) : pTitle);
                    }
                }
                int sh = LearnedValueStore.GetHardenedShellRemaining(e, null);
                if (sh >= 0 && sh < 900) pws.Add("硬壳余" + sh);
                int atk = 0;
                try
                {
                    if (e.Monster != null && e.Monster.NextMove != null && e.Monster.NextMove.Intents != null && cs.Players != null)
                    {
                        var pls = new List<Creature>();
                        for (int pi = 0; pi < cs.Players.Count; pi++) if (cs.Players[pi] != null && cs.Players[pi].Creature != null) pls.Add(cs.Players[pi].Creature);
                        foreach (var it in e.Monster.NextMove.Intents)
                        {
                            if (it is MegaCrit.Sts2.Core.MonsterMoves.Intents.AttackIntent)
                                atk += (int)Math.Round(LearnedValueStore.ComputeEnemyAttackIntentDamage((MegaCrit.Sts2.Core.MonsterMoves.Intents.AttackIntent)it, pls, e, false));
                        }
                    }
                }
                catch { }
                string pwStr = pws.Count > 0 ? " [" + string.Join(",", pws) + "]" : "";
                string blkStr = e.Block > 0 ? ("(+" + e.Block + "甲)") : "";
                list.Add(string.Format("{0} {1}/{2}{3} 攻={4}{5}", name, e.CurrentHp, e.MaxHp, blkStr, atk, pwStr));
            }
            return string.Join(" | ", list);
        }

        private static string FormatBeamSteps(CombatState cs, Player actor, BeamNode node, Dictionary<Creature, string> enemyNames)
        {
            if (node == null || node.Steps == null || node.Steps.Count == 0) return "(结束回合)";
            var parts = new List<string>(node.Steps.Count);
            for (int i = 0; i < node.Steps.Count; i++)
            {
                var st = node.Steps[i];
                if (st == null) continue;
                string prefix = "[" + (i + 1) + "]";
                string tgtSuffix = "";
                if (st.TargetCreature != null)
                {
                    if (enemyNames != null && enemyNames.ContainsKey(st.TargetCreature))
                    {
                        tgtSuffix = " → " + enemyNames[st.TargetCreature];
                    }
                    else if (cs != null && cs.Enemies != null)
                    {
                        int idx = -1;
                        for (int ei = 0; ei < cs.Enemies.Count; ei++)
                        {
                            if (cs.Enemies[ei] == st.TargetCreature) { idx = ei; break; }
                        }
                        if (idx >= 0) tgtSuffix = " → " + LearnedValueStore.GetLocalizedMonsterTitle(st.TargetCreature);
                    }
                }
                if (st.Action != null && st.Action.Kind == "use_potion" && st.PotionModel != null)
                {
                    string potTitle = LearnedValueStore.GetLocalizedPotionTitle(st.PotionModel);
                    parts.Add(string.Format("{0} [药水] {1}{2}", prefix, potTitle, tgtSuffix));
                    continue;
                }
                string cardTitle = st.CardModel != null
                    ? LearnedValueStore.GetLocalizedCardTitle(st.CardModel)
                    : (st.Action != null ? st.Action.Card : "?");
                if (st.CardModel != null && st.CardModel.Enchantment != null)
                {
                    string enchTag = LearnedValueStore.GetLocalizedEnchantmentShortTag(st.CardModel.Enchantment);
                    if (!string.IsNullOrEmpty(enchTag))
                    {
                        cardTitle += enchTag;
                    }
                }
                string costTag = "";
                string note = "";
                if (st.CardModel != null)
                {
                    int effCost = 0;
                    try { effCost = LearnedValueStore.GetEffectiveCardEnergyCost(st.CardModel, actor); } catch { }
                    if (LearnedValueStore.IsXCostCard(st.CardModel))
                    {
                        costTag = "[X费]";
                    }
                    else
                    {
                        int starCost = LearnedValueStore.GetCardStarCost(st.CardModel);
                        costTag = starCost > 0
                            ? string.Format("[{0}费/{1}星]", effCost, starCost)
                            : string.Format("[{0}费]", effCost);
                    }
                    string rawEntry = st.CardModel.Id != null ? (st.CardModel.Id.Entry ?? "") : "";
                    string u = SilentCardClassifier.NormalizeCardIdToken(rawEntry);
                    if (SilentCardClassifier.Classify(st.CardModel).IsDiscardEngine && node.Sim != null && node.Sim.SimSlyFreeCardsThisTurn > 0)
                        note = " (+奇巧)";
                    else if (LearnedValueStore.GetCardSummonAmount(st.CardModel) > 0)
                        note = " (+奥斯提)";
                    else if (LearnedValueStore.GetCardDoomAmount(st.CardModel) > 0)
                        note = " (+灾厄)";
                    else if (LearnedValueStore.GetCardForgeAmount(st.CardModel) > 0)
                        note = " (+锻造)";
                    else if (u == "SOVEREIGN_BLADE")
                        note = " (帝王剑)";
                    else if (u == "BASH" || rawEntry.IndexOf("VULNERABLE", StringComparison.OrdinalIgnoreCase) >= 0)
                        note = " (+易伤)";
                }
                parts.Add(string.Format("{0} {1} {2}{3}{4}", prefix, costTag, cardTitle, tgtSuffix, note));
            }
            return string.Join("  ", parts);
        }

        public List<EngineAction> DecideLive(CombatState cs, Player p2)
        {
            var detailed = DecideLiveDetailed(cs, p2);
            var actions = new List<EngineAction>(detailed.Count);
            for (int i = 0; i < detailed.Count; i++)
            {
                actions.Add(detailed[i].Action);
            }
            return actions;
        }

        public Task<List<EngineAction>> DecideAsync(string stateJson, int turn, CancellationToken ct)
        {
            CombatState cs = CombatManager.Instance != null ? CombatManager.Instance.DebugOnlyGetState() : null;
            Player p2 = null;
            if (cs != null && cs.Players != null && cs.Players.Count >= 2)
            {
                p2 = cs.Players[cs.Players.Count - 1];
            }
            return Task.FromResult(DecideLive(cs, p2));
        }
    }

    public static class P2DecisionEngineRegistry
    {
        private static readonly object _regLock = new object();
        private static readonly Dictionary<string, IP2DecisionEngine> _engines = new Dictionary<string, IP2DecisionEngine>(StringComparer.OrdinalIgnoreCase);
        private static readonly NativeTacticalRlEngine _nativeEngine = new NativeTacticalRlEngine();

        static P2DecisionEngineRegistry()
        {
            _engines[_nativeEngine.Name] = _nativeEngine;
        }

        public static void Register(IP2DecisionEngine engine)
        {
            if (engine == null || string.IsNullOrEmpty(engine.Name)) return;
            lock (_regLock)
            {
                _engines[engine.Name] = engine;
            }
        }

        public static IP2DecisionEngine Get(string name)
        {
            if (string.IsNullOrEmpty(name)) return _nativeEngine;
            lock (_regLock)
            {
                IP2DecisionEngine eng;
                if (_engines.TryGetValue(name, out eng) && eng != null) return eng;
                return _nativeEngine;
            }
        }

        public static NativeTacticalRlEngine GetNativeFallback()
        {
            return _nativeEngine;
        }

        public static List<IP2DecisionEngine> GetAll()
        {
            lock (_regLock)
            {
                return new List<IP2DecisionEngine>(_engines.Values);
            }
        }
    }
}
