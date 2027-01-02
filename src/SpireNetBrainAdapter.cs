using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using SpireHost;
using SpireHost.Driver;
using SpireHost.Driver.Combat;
using SpireHost.Driver.Rooms;
using SpireHost.Obs;
using SpireHost.Obs.Encoding;
using SpireHost.Obs.Schema;
using SpireHost.Obs.Vocab;
using SpireNet.Brain;
using Helpers = SpireNet.Brain.Team;

namespace AiTeammate
{
    /// <summary>
    /// Phase 2A adapter bridging AiTeammate's 4P combat and macro execution loops to SpireNet (18.7M pure C# neural brain).
    /// Activated only when environment variable AITEAMMATE_BRAIN=spirenet (default: legacy).
    /// All ObsEncoder + Scorer calls are serialized under a single lock for 100% determinism and zero buffer races.
    /// </summary>
    public static class SpireNetBrainAdapter
    {
        private const int CatalogHash = 435026937;

        private static readonly object _inferLock = new object();
        private static int _enabledChecked = -1;
        private static string _configuredBrain = "spirenet";
        private static bool _initialized;
        private static bool _initFailed;
        private static bool _loggedInitFallback;
        private static bool _hooksInstalled;
        private static long _lastThirdPartyLogTicks;

        private static VocabSet _vocab;
        private static ObsEncoder _enc;
        private static CanonicalCardClasses _classes;
        private static int _encFlags = -1;
        private static Scorer _scorer;
        private static RunContext _ctx;
        private static int _stepId;

        private static readonly Dictionary<string, int> _hitsByKind = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly Dictionary<string, int> _fallbacksByKind = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly Dictionary<string, int> _fallbackReasons = new Dictionary<string, int>(StringComparer.Ordinal);
        private static int _fallbackLogCount;

        // Cached Mend target seat per actor NetId from the latest Rest decision (for MendRestSiteOption execution).
        private static readonly Dictionary<ulong, int> _lastMendTargetSeatByPlayer = new Dictionary<ulong, int>();

        // Intra-turn cross-seat switch telemetry for 4P joint combat scheduling.
        private static int _jointLastRound = -1;
        private static int _jointLastCombatGen = -1;
        private static int _jointLastSeat = -1;
        private static int _jointTotalSteps;
        private static int _jointCrossSeatSwitches;

        public static void RecordJointSeatStep(int round, int combatGen, int seat)
        {
            lock (_inferLock)
            {
                _jointTotalSteps++;
                if (_jointLastRound == round && _jointLastCombatGen == combatGen && _jointLastSeat >= 0 && _jointLastSeat != seat)
                {
                    _jointCrossSeatSwitches++;
                }
                _jointLastRound = round;
                _jointLastCombatGen = combatGen;
                _jointLastSeat = seat;
            }
        }

        public static string ConfiguredBrain => _configuredBrain;

        public static void ConfigureFromSettings(string brainSetting)
        {
            string norm = string.IsNullOrWhiteSpace(brainSetting) ? "spirenet" : brainSetting.Trim().ToLowerInvariant();
            _configuredBrain = (norm == "legacy") ? "legacy" : "spirenet";
            _enabledChecked = -1;
        }

        public static bool IsEnabled
        {
            get
            {
                if (_initFailed) return false;
                if (_enabledChecked < 0)
                {
                    string env = System.Environment.GetEnvironmentVariable("AITEAMMATE_BRAIN");
                    string effective = !string.IsNullOrWhiteSpace(env) ? env.Trim() : _configuredBrain;
                    _enabledChecked = string.Equals(effective, "spirenet", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                    if (_enabledChecked == 1)
                    {
                        SpireCoach.Settings.Enabled = true;
                    }
                }
                return _enabledChecked == 1;
            }
        }

        public static void ResetForNewRun()
        {
            lock (_inferLock)
            {
                _ctx = null;
                RunContext.Current = null;
                _lastMendTargetSeatByPlayer.Clear();
                _jointLastRound = -1;
                _jointLastCombatGen = -1;
                _jointLastSeat = -1;
            }
        }

        private static bool HasUnsupportedSeatCount(RunState run, string kind)
        {
            if (run == null || run.Players == null || run.Players.Count == 0) return true;
            if (run.Players.Count > 4)
            {
                LogThirdPartyDelegation(kind, "seats=" + run.Players.Count + ">4");
                return true;
            }
            return false;
        }

        private static void LogThirdPartyDelegation(string kind, string detail)
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            if (nowTicks - _lastThirdPartyLogTicks >= TimeSpan.TicksPerSecond * 5)
            {
                _lastThirdPartyLogTicks = nowTicks;
                LogLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "[AiTeammate][SpireNet] third-party mod entity detected (kind={0}, detail={1}) -> delegating to C# ModAdaptiveLedger/legacy",
                    kind ?? "unknown",
                    detail ?? "mod"));
            }
        }

        public static bool HasThirdPartyCombatEntities(RunState run, CombatState cs, Player actor)
        {
            if (actor == null) return false;
            try
            {
                if (actor.Character != null && ModTextSemanticScorer.IsThirdPartyModEntity(actor.Character))
                {
                    LogThirdPartyDelegation("Combat", "character:" + actor.Character.GetType().Name);
                    return true;
                }
                var hand = actor.PlayerCombatState != null ? actor.PlayerCombatState.Hand : null;
                var cards = hand != null ? hand.Cards : null;
                if (cards != null)
                {
                    for (int i = 0; i < cards.Count; i++)
                    {
                        if (cards[i] != null && ModTextSemanticScorer.IsThirdPartyModEntity(cards[i]))
                        {
                            LogThirdPartyDelegation("Combat", "hand-card:" + cards[i].GetType().Name);
                            return true;
                        }
                    }
                }
                var potions = actor.PotionSlots;
                if (potions != null)
                {
                    for (int i = 0; i < potions.Count; i++)
                    {
                        if (potions[i] != null && ModTextSemanticScorer.IsThirdPartyModEntity(potions[i]))
                        {
                            LogThirdPartyDelegation("Combat", "potion:" + potions[i].GetType().Name);
                            return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        public static bool HasThirdPartyCards(IReadOnlyList<CardModel> cards)
        {
            if (cards == null) return false;
            try
            {
                for (int i = 0; i < cards.Count; i++)
                {
                    if (cards[i] != null && ModTextSemanticScorer.IsThirdPartyModEntity(cards[i]))
                    {
                        LogThirdPartyDelegation("Cards", cards[i].GetType().Name);
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        public static bool HasThirdPartyCards(IReadOnlyList<CardCreationResult> options)
        {
            if (options == null) return false;
            try
            {
                for (int i = 0; i < options.Count; i++)
                {
                    var card = options[i] != null ? options[i].Card : null;
                    if (card != null && ModTextSemanticScorer.IsThirdPartyModEntity(card))
                    {
                        LogThirdPartyDelegation("CardReward", card.GetType().Name);
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        public static bool HasThirdPartyRelics(IReadOnlyList<RelicModel> relics)
        {
            if (relics == null) return false;
            try
            {
                for (int i = 0; i < relics.Count; i++)
                {
                    if (relics[i] != null && ModTextSemanticScorer.IsThirdPartyModEntity(relics[i]))
                    {
                        LogThirdPartyDelegation("Treasure", relics[i].GetType().Name);
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        public static bool HasThirdPartyEvent(EventModel ev)
        {
            if (ev == null) return false;
            try
            {
                if (ModTextSemanticScorer.IsThirdPartyModEntity(ev))
                {
                    LogThirdPartyDelegation("Event", ev.GetType().Name);
                    return true;
                }
            }
            catch { }
            return false;
        }

        public static bool HasThirdPartyShopItems(MerchantInventory inv)
        {
            if (inv == null) return false;
            try
            {
                if (inv.CardEntries != null)
                {
                    foreach (var ce in inv.CardEntries)
                    {
                        var c = ce != null && ce.CreationResult != null ? ce.CreationResult.Card : null;
                        if (c != null && ModTextSemanticScorer.IsThirdPartyModEntity(c))
                        {
                            LogThirdPartyDelegation("Shop", "card:" + c.GetType().Name);
                            return true;
                        }
                    }
                }
                if (inv.RelicEntries != null)
                {
                    foreach (var re in inv.RelicEntries)
                    {
                        if (re != null && re.Model != null && ModTextSemanticScorer.IsThirdPartyModEntity(re.Model))
                        {
                            LogThirdPartyDelegation("Shop", "relic:" + re.Model.GetType().Name);
                            return true;
                        }
                    }
                }
                if (inv.PotionEntries != null)
                {
                    foreach (var pe in inv.PotionEntries)
                    {
                        if (pe != null && pe.Model != null && ModTextSemanticScorer.IsThirdPartyModEntity(pe.Model))
                        {
                            LogThirdPartyDelegation("Shop", "potion:" + pe.Model.GetType().Name);
                            return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        public static bool IsReady => IsEnabled && _initialized && !_initFailed && _enc != null && _scorer != null;

        public static bool TryInitialize(Harmony harmony)
        {
            if (!IsEnabled) return false;
            lock (_inferLock)
            {
                if (_initialized) return !_initFailed;
                if (_initFailed) return false;
                try
                {
                    long t0 = Stopwatch.GetTimestamp();
                    SpireCoach.Settings.Enabled = true;

                    if (harmony != null && !_hooksInstalled)
                    {
                        InstallReadOnlyHooks(harmony);
                        _hooksInstalled = true;
                    }

                    string weightsDir = ResolveWeightsDir();
                    if (string.IsNullOrEmpty(weightsDir) || !Directory.Exists(weightsDir))
                    {
                        throw new DirectoryNotFoundException("spirenet weights directory not found");
                    }

                    string namesPath = Path.Combine(weightsDir, "names.txt");
                    if (!File.Exists(namesPath))
                    {
                        throw new FileNotFoundException("names.txt missing", namesPath);
                    }
                    string namesText = File.ReadAllText(namesPath, Encoding.UTF8);
                    _vocab = VocabSet.FromJson(CanonicalJson.Parse(namesText));
                    _enc = ObsRuntime.NewEncoder(_vocab, CatalogHash);
                    _classes = _enc.CanonicalClasses;

                    var parts = new List<byte[]>();
                    while (true)
                    {
                        string partPath = Path.Combine(weightsDir, "net-" + (parts.Count + 1) + ".bin");
                        if (!File.Exists(partPath)) break;
                        parts.Add(File.ReadAllBytes(partPath));
                    }
                    if (parts.Count == 0)
                    {
                        throw new FileNotFoundException("net-1.bin missing in " + weightsDir);
                    }

                    var netFile = new NetFile(parts.ToArray());
                    Func<string, string, int> idLookup = BuildNameLookup(namesText);
                    var net = new Net(netFile, new Helpers(Helpers.Most - 1), new Mechs(netFile, idLookup));

                    NetFile sideFile = null;
                    string sidePath = Path.Combine(weightsDir, "side.bin");
                    if (File.Exists(sidePath))
                    {
                        try { sideFile = new NetFile(File.ReadAllBytes(sidePath)); } catch { sideFile = null; }
                    }

                    CardPoints points = null;
                    string pointsPath = Path.Combine(weightsDir, "points.txt");
                    if (File.Exists(pointsPath))
                    {
                        try { points = new CardPoints(File.ReadAllText(pointsPath, Encoding.UTF8), idLookup); } catch { points = null; }
                    }

                    TurnPlan plan = null;
                    Winners winners = null;
                    if (sideFile != null)
                    {
                        try { string _; plan = TurnPlan.For(netFile, sideFile, out _); } catch { plan = null; }
                        try { winners = new Winners(sideFile, idLookup); } catch { winners = null; }
                    }

                    _scorer = new Scorer(netFile, net, new Rules(idLookup), points, plan, winners);
                    _scorer.Warm();
                    _encFlags = _scorer.ResetFlags;
                    _enc.Options = EncoderOptions.FromResetFlags(_encFlags, 0, -1);

                    _initialized = true;
                    double elapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    string msg = string.Format(
                        CultureInfo.InvariantCulture,
                        "[AiTeammate][SpireNet] initialized ok vocabHash={0:X8} resetFlags={1} loadMs={2:0} parts={3} dir={4}",
                        _vocab.Hash,
                        _scorer.ResetFlags,
                        elapsedMs,
                        parts.Count,
                        weightsDir);
                    LogLine(msg);
                    return true;
                }
                catch (Exception ex)
                {
                    _initFailed = true;
                    if (!_loggedInitFallback)
                    {
                        _loggedInitFallback = true;
                        LogLine("[AiTeammate][SpireNet] weights missing/init failed, falling back to legacy brain: " + ex.GetType().Name + ": " + ex.Message);
                    }
                    return false;
                }
            }
        }

        private static bool EnsureInitialized()
        {
            if (!IsEnabled) return false;
            if (_initialized) return !_initFailed;
            if (_initFailed) return false;
            return TryInitialize(null);
        }

        private static void InstallReadOnlyHooks(Harmony harmony)
        {
            try { ListenerScope.Install(harmony); } catch (Exception ex) { LogLine("[AiTeammate][SpireNet] hook ListenerScope warn: " + ex.Message); }
            try { EnemyTurns.Install(harmony); } catch (Exception ex) { LogLine("[AiTeammate][SpireNet] hook EnemyTurns warn: " + ex.Message); }
            try { SpireCoach.DrawKnowledge.Install(harmony); } catch (Exception ex) { LogLine("[AiTeammate][SpireNet] hook DrawKnowledge warn: " + ex.Message); }
            try { SelectionCapture.Install(harmony); } catch (Exception ex) { LogLine("[AiTeammate][SpireNet] hook SelectionCapture warn: " + ex.Message); }
        }

        private static string ResolveWeightsDir()
        {
            string envDir = System.Environment.GetEnvironmentVariable("AITEAMMATE_SPIRENET_DIR");
            if (!string.IsNullOrEmpty(envDir) && Directory.Exists(envDir)) return envDir;

            try
            {
                string asmPath = typeof(SpireNetBrainAdapter).Assembly.Location;
                if (!string.IsNullOrEmpty(asmPath))
                {
                    string asmDir = Path.GetDirectoryName(asmPath);
                    if (!string.IsNullOrEmpty(asmDir))
                    {
                        string candidate = Path.Combine(asmDir, "spirenet");
                        if (Directory.Exists(candidate)) return candidate;
                    }
                }
            }
            catch { }

            string[] fallbacks =
            {
                Path.Combine(AppContext.BaseDirectory ?? "", "spirenet"),
                @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate-v1.1.1-core\spirenet",
                @"F:\dev\AiTeammate\mod\spirenet",
                @"F:\dev\ref\spire-coach\mod\SpireCoach",
            };
            for (int i = 0; i < fallbacks.Length; i++)
            {
                if (!string.IsNullOrEmpty(fallbacks[i]) && Directory.Exists(fallbacks[i]))
                {
                    return fallbacks[i];
                }
            }
            return null;
        }

        private static Func<string, string, int> BuildNameLookup(string json)
        {
            var ids = new Dictionary<(string Kind, string Name), int>();
            using (JsonDocument doc = JsonDocument.Parse(json))
            {
                foreach (JsonProperty kind in doc.RootElement.GetProperty("categories").EnumerateObject())
                {
                    int number = 0;
                    foreach (JsonElement name in kind.Value.GetProperty("entries").EnumerateArray())
                    {
                        ids[(kind.Name, name.GetString())] = number++;
                    }
                }
            }
            return (kind, name) => ids.TryGetValue((kind, name), out int number) ? number : -1;
        }

        private static RunContext GetRunContext(RunState run)
        {
            if (_ctx == null || !ReferenceEquals(_ctx.Run, run))
            {
                RunContext.Current = _ctx = new RunContext(run) { CanonicalCardClasses = _classes };
            }
            return _ctx;
        }

        public static int SeatOf(RunState run, Player player)
        {
            if (run == null || run.Players == null || player == null) return -1;
            for (int i = 0; i < run.Players.Count; i++)
            {
                if (ReferenceEquals(run.Players[i], player) || run.Players[i].NetId == player.NetId)
                {
                    return i;
                }
            }
            return -1;
        }

        public static int ConsumeMendTargetSeat(Player actor)
        {
            if (actor == null) return -1;
            lock (_inferLock)
            {
                if (_lastMendTargetSeatByPlayer.TryGetValue(actor.NetId, out int seat))
                {
                    _lastMendTargetSeatByPlayer.Remove(actor.NetId);
                    return seat;
                }
            }
            return -1;
        }

        // =========================================================================
        //  1A. COMBAT JOINT (4P exact per-seat evaluation + confidence arbitration)
        // =========================================================================
        public static bool TryDecideCombatJoint(RunManager rm, out LegalAction chosen, out List<LegalAction> rankedFallback)
        {
            chosen = default;
            rankedFallback = null;
            if (!EnsureInitialized()) return RecordFallback("CombatJoint", "not-initialized");
            if (rm == null || rm.State == null || rm.State.Players == null || rm.State.Players.Count == 0)
            {
                return RecordFallback("CombatJoint", "invalid-run");
            }
            if (HasUnsupportedSeatCount(rm.State, "CombatJoint")) return false;
            try
            {
                lock (_inferLock)
                {
                    RunState run = rm.State;
                    CombatManager cm = CombatManager.Instance;
                    if (cm == null || !cm.IsInProgress)
                    {
                        return RecordFallback("CombatJoint", "no-combat");
                    }
                    CombatState csCheck = cm.DebugOnlyGetState();
                    for (int sCheck = 0; sCheck < run.Players.Count; sCheck++)
                    {
                        Player pCheck = run.Players[sCheck];
                        if (pCheck == null || pCheck.Creature == null || !pCheck.Creature.IsAlive) continue;
                        if (HasThirdPartyCombatEntities(run, csCheck, pCheck))
                        {
                            return false;
                        }
                    }
                    RunContext ctx = GetRunContext(run);
                    var seatCandidates = new List<(int Seat, LegalAction TopAction, float TopProb, List<LegalAction> Ranked)>(run.Players.Count);

                    for (int s = 0; s < run.Players.Count; s++)
                    {
                        Player p = run.Players[s];
                        if (p == null || p.Creature == null || !p.Creature.IsAlive) continue;
                        bool readyToEnd = true;
                        try { readyToEnd = cm.IsPlayerReadyToEndTurn(p); } catch { readyToEnd = true; }
                        if (readyToEnd) continue;

                        var info = new CombatContext();
                        Decision d = new Decision().Reset(DecisionKind.Combat, actingSeat: s, context: info);
                        ctx.OfferUndoEndTurn = false;
                        // Pass run.Players[0] as local seat so P2..P4 are not rejected by ActionsDisabledLocally after P1 ends turn,
                        // while actingSeat: s ensures ObsEncoder encodes seat s's exact private view (no seat=0 contamination).
                        NotReady why = CombatHandler.Enumerate(cm, rm, run.Players, run.Players[0], info, d, ctx, whileOthersAct: false);
                        if (why != NotReady.Ready) continue;
                        d.Actions.RemoveAll(a => a.Seat != s);
                        if (d.Actions.Count == 0) continue;
                        d.ActingSeat = s;
                        d.Seal(allowAbandon: false);
                        d.Episode = ctx;

                        if (InferLockedNoRecord(d,
                            static a => a.Verb != Verb.UndoEndTurn && a.Verb != Verb.DiscardPotion,
                            out LegalAction seatChosen, out float seatProb, out List<LegalAction> seatRanked))
                        {
                            seatCandidates.Add((s, seatChosen, seatProb, seatRanked));
                        }
                    }

                    if (seatCandidates.Count == 0)
                    {
                        return RecordFallback("CombatJoint", "no-active-seat-candidates");
                    }

                    // Arbitration: prefer seats whose top action is NOT EndTurn (highest topProb first);
                    // only if all seats want EndTurn, pick the highest-confidence EndTurn seat.
                    seatCandidates.Sort((a, b) =>
                    {
                        bool aEnd = a.TopAction.Verb == Verb.EndTurn;
                        bool bEnd = b.TopAction.Verb == Verb.EndTurn;
                        if (aEnd != bEnd) return aEnd ? 1 : -1;
                        return b.TopProb.CompareTo(a.TopProb);
                    });

                    var combined = new List<LegalAction>(16);
                    for (int i = 0; i < seatCandidates.Count; i++)
                    {
                        combined.AddRange(seatCandidates[i].Ranked);
                    }
                    chosen = combined[0];
                    rankedFallback = combined;
                    RecordHit("CombatJoint");
                    return true;
                }
            }
            catch (Exception ex)
            {
                return RecordFallback("CombatJoint", "ex:" + ex.GetType().Name + ":" + ex.Message);
            }
        }

        // =========================================================================
        //  1A-LIVE. COMBAT JOINT FOR BOTS ONLY (live human+AI multi-bot arbitration)
        // =========================================================================
        public static bool TryDecideCombatJointForBotsOnly(
            RunManager rm,
            Func<Player, bool> isEligibleBot,
            Func<Player, LegalAction, bool> isActionAllowed,
            out LegalAction chosen,
            out List<LegalAction> rankedFallback)
        {
            chosen = default;
            rankedFallback = null;
            if (!EnsureInitialized()) return RecordFallback("CombatJointBots", "not-initialized");
            if (rm == null || rm.State == null || rm.State.Players == null || rm.State.Players.Count == 0)
            {
                return RecordFallback("CombatJointBots", "invalid-run");
            }
            if (HasUnsupportedSeatCount(rm.State, "CombatJointBots")) return false;
            try
            {
                lock (_inferLock)
                {
                    RunState run = rm.State;
                    CombatManager cm = CombatManager.Instance;
                    if (cm == null || !cm.IsInProgress)
                    {
                        return RecordFallback("CombatJointBots", "no-combat");
                    }
                    CombatState csCheck = cm.DebugOnlyGetState();
                    RunContext ctx = GetRunContext(run);
                    var seatCandidates = new List<(int Seat, LegalAction TopAction, float TopProb, List<LegalAction> Ranked)>(run.Players.Count);

                    for (int s = 0; s < run.Players.Count; s++)
                    {
                        Player p = run.Players[s];
                        if (p == null || p.Creature == null || !p.Creature.IsAlive) continue;
                        if (isEligibleBot != null && !isEligibleBot(p)) continue;
                        bool readyToEnd = true;
                        try { readyToEnd = cm.IsPlayerReadyToEndTurn(p); } catch { readyToEnd = true; }
                        if (readyToEnd) continue;
                        if (HasThirdPartyCombatEntities(run, csCheck, p)) continue;

                        var info = new CombatContext();
                        Decision d = new Decision().Reset(DecisionKind.Combat, actingSeat: s, context: info);
                        ctx.OfferUndoEndTurn = false;
                        NotReady why = CombatHandler.Enumerate(cm, rm, run.Players, run.Players[0], info, d, ctx, whileOthersAct: false);
                        if (why != NotReady.Ready) continue;
                        d.Actions.RemoveAll(a => a.Seat != s);
                        if (d.Actions.Count == 0) continue;
                        d.ActingSeat = s;
                        d.Seal(allowAbandon: false);
                        d.Episode = ctx;

                        Player capturedBot = p;
                        if (InferLockedNoRecord(d,
                            a => a.Verb != Verb.UndoEndTurn
                                && a.Verb != Verb.DiscardPotion
                                && (isActionAllowed == null || isActionAllowed(capturedBot, a)),
                            out LegalAction seatChosen, out float seatProb, out List<LegalAction> seatRanked))
                        {
                            seatCandidates.Add((s, seatChosen, seatProb, seatRanked));
                        }
                    }

                    if (seatCandidates.Count == 0)
                    {
                        return false;
                    }

                    // Arbitration: prefer seats whose top action is NOT EndTurn (highest topProb first);
                    // only if all eligible bots want EndTurn, pick the highest-confidence EndTurn seat.
                    seatCandidates.Sort((a, b) =>
                    {
                        bool aEnd = a.TopAction.Verb == Verb.EndTurn;
                        bool bEnd = b.TopAction.Verb == Verb.EndTurn;
                        if (aEnd != bEnd) return aEnd ? 1 : -1;
                        return b.TopProb.CompareTo(a.TopProb);
                    });

                    var combined = new List<LegalAction>(16);
                    for (int i = 0; i < seatCandidates.Count; i++)
                    {
                        combined.AddRange(seatCandidates[i].Ranked);
                    }
                    chosen = combined[0];
                    rankedFallback = combined;
                    RecordHit("CombatJointBots");
                    return true;
                }
            }
            catch (Exception ex)
            {
                return RecordFallback("CombatJointBots", "ex:" + ex.GetType().Name + ":" + ex.Message);
            }
        }

        // =========================================================================
        //  1B. COMBAT (single-seat, for solo / hybrid co-op)
        // =========================================================================
        public static bool TryDecideCombat(RunManager rm, int seat, out LegalAction chosen, out List<LegalAction> rankedFallback)
        {
            chosen = default;
            rankedFallback = null;
            if (!EnsureInitialized()) return RecordFallback("Combat", "not-initialized");
            if (rm == null || rm.State == null || rm.State.Players == null || seat < 0 || seat >= rm.State.Players.Count)
            {
                return RecordFallback("Combat", "invalid-seat");
            }
            if (HasUnsupportedSeatCount(rm.State, "Combat")) return false;
            try
            {
                lock (_inferLock)
                {
                    RunState run = rm.State;
                    Player seatPlayer = run.Players[seat];
                    CombatState csSingle = CombatManager.Instance != null ? CombatManager.Instance.DebugOnlyGetState() : null;
                    if (HasThirdPartyCombatEntities(run, csSingle, seatPlayer))
                    {
                        return false;
                    }
                    RunContext ctx = GetRunContext(run);
                    var info = new CombatContext();
                    Decision d = new Decision().Reset(DecisionKind.Combat, actingSeat: seat, context: info);
                    ctx.OfferUndoEndTurn = false;
                    NotReady why = CombatHandler.Enumerate(CombatManager.Instance, rm, run.Players, run.Players[0], info, d, ctx, whileOthersAct: false);
                    if (why != NotReady.Ready)
                    {
                        return RecordFallback("Combat", "not-ready:" + why);
                    }
                    d.Actions.RemoveAll(a => a.Seat != seat);
                    if (d.Actions.Count == 0)
                    {
                        return RecordFallback("Combat", "no-seat-actions");
                    }
                    d.ActingSeat = seat;
                    d.Seal(allowAbandon: false);
                    d.Episode = ctx;

                    // Phase 2A guardrails: forbid UndoEndTurn (prevents 4P undo-loop deadlock)
                    // and DiscardPotion (prevents discarding good potions).
                    return InferLocked("Combat", d,
                        static a => a.Verb != Verb.UndoEndTurn && a.Verb != Verb.DiscardPotion,
                        out chosen, out rankedFallback);
                }
            }
            catch (Exception ex)
            {
                return RecordFallback("Combat", "ex:" + ex.GetType().Name + ":" + ex.Message);
            }
        }

        // =========================================================================
        //  2. CARD REWARD
        // =========================================================================
        public static bool TryDecideCardReward(
            RunState run,
            int seat,
            CardReward reward,
            IReadOnlyList<CardCreationResult> options,
            IReadOnlyList<CardRewardAlternative> alts,
            out LegalAction chosen,
            out List<LegalAction> rankedFallback)
        {
            chosen = default;
            rankedFallback = null;
            if (!EnsureInitialized()) return RecordFallback("CardReward", "not-initialized");
            if (run == null || seat < 0 || options == null || options.Count == 0)
            {
                return RecordFallback("CardReward", "invalid-args");
            }
            if (HasUnsupportedSeatCount(run, "CardReward")) return false;
            if (HasThirdPartyCards(options)
                || (run.Players != null && seat < run.Players.Count && run.Players[seat] != null
                    && run.Players[seat].Character != null && ModTextSemanticScorer.IsThirdPartyModEntity(run.Players[seat].Character)))
            {
                LogThirdPartyDelegation("CardReward", "mod-entity");
                return false;
            }
            try
            {
                lock (_inferLock)
                {
                    RunContext ctx = GetRunContext(run);
                    IReadOnlyList<CardRewardAlternative> safeAlts = alts ?? Array.Empty<CardRewardAlternative>();
                    var context = new CardRewardContext
                    {
                        Reward = reward,
                        Options = options.ToList(),
                        Alternatives = safeAlts,
                    };
                    Decision d = new Decision().Reset(DecisionKind.CardReward, actingSeat: seat, context: context);
                    for (int i = 0; i < options.Count; i++)
                    {
                        if (options[i] != null && options[i].Card != null)
                        {
                            d.Add(Verb.PickOfferCard, seat, GameRef.OfCard(options[i].Card, i));
                        }
                    }
                    for (int k = 0; k < safeAlts.Count; k++)
                    {
                        if (safeAlts[k] != null)
                        {
                            d.Add(Verb.ChooseOption, seat, GameRef.OfCardRewardAlt(safeAlts[k], k));
                        }
                    }
                    if (d.Actions.Count == 0)
                    {
                        return RecordFallback("CardReward", "no-actions");
                    }
                    d.Seal(allowAbandon: false);
                    d.Episode = ctx;
                    return InferLocked("CardReward", d,
                        static a => a.Verb == Verb.PickOfferCard || a.Verb == Verb.ChooseOption || a.Verb == Verb.Skip,
                        out chosen, out rankedFallback);
                }
            }
            catch (Exception ex)
            {
                return RecordFallback("CardReward", "ex:" + ex.GetType().Name + ":" + ex.Message);
            }
        }

        public static bool TryDecideCardRewardFromModels(
            RunState run,
            int seat,
            IReadOnlyList<CardModel> cards,
            bool allowSkip,
            out LegalAction chosen,
            out List<LegalAction> rankedFallback)
        {
            chosen = default;
            rankedFallback = null;
            if (!EnsureInitialized()) return RecordFallback("CardReward", "not-initialized");
            if (run == null || seat < 0 || cards == null || cards.Count == 0)
            {
                return RecordFallback("CardReward", "invalid-models");
            }
            if (HasUnsupportedSeatCount(run, "CardReward")) return false;
            if (HasThirdPartyCards(cards)
                || (run.Players != null && seat < run.Players.Count && run.Players[seat] != null
                    && run.Players[seat].Character != null && ModTextSemanticScorer.IsThirdPartyModEntity(run.Players[seat].Character)))
            {
                LogThirdPartyDelegation("CardReward", "mod-entity");
                return false;
            }
            try
            {
                var results = new List<CardCreationResult>(cards.Count);
                for (int i = 0; i < cards.Count; i++)
                {
                    if (cards[i] != null)
                    {
                        results.Add(new CardCreationResult(cards[i]));
                    }
                }
                if (results.Count == 0) return RecordFallback("CardReward", "empty-models");

                lock (_inferLock)
                {
                    RunContext ctx = GetRunContext(run);
                    var alts = new List<CardRewardAlternative>(1);
                    if (allowSkip)
                    {
                        alts.Add(new CardRewardAlternative("SKIP", MegaCrit.Sts2.Core.Entities.Rewards.PostAlternateCardRewardAction.EndSelectionAndDoNotCompleteReward));
                    }
                    var context = new CardRewardContext
                    {
                        Reward = null,
                        Options = results,
                        Alternatives = alts,
                    };
                    Decision d = new Decision().Reset(DecisionKind.CardReward, actingSeat: seat, context: context);
                    for (int i = 0; i < results.Count; i++)
                    {
                        d.Add(Verb.PickOfferCard, seat, GameRef.OfCard(results[i].Card, i));
                    }
                    for (int k = 0; k < alts.Count; k++)
                    {
                        d.Add(Verb.ChooseOption, seat, GameRef.OfCardRewardAlt(alts[k], k));
                    }
                    d.Seal(allowAbandon: false);
                    d.Episode = ctx;
                    return InferLocked("CardReward", d,
                        static a => a.Verb == Verb.PickOfferCard || a.Verb == Verb.Skip || a.Verb == Verb.ChooseOption,
                        out chosen, out rankedFallback);
                }
            }
            catch (Exception ex)
            {
                return RecordFallback("CardReward", "ex:" + ex.GetType().Name + ":" + ex.Message);
            }
        }

        // =========================================================================
        //  3. MAP
        // =========================================================================
        public static bool TryDecideMap(
            RunManager rm,
            int seat,
            IReadOnlyList<MapPoint> travelable,
            out LegalAction chosen,
            out List<LegalAction> rankedFallback)
        {
            chosen = default;
            rankedFallback = null;
            if (!EnsureInitialized()) return RecordFallback("Map", "not-initialized");
            if (rm == null || rm.State == null || rm.State.Map == null || travelable == null || travelable.Count == 0)
            {
                return RecordFallback("Map", "invalid-args");
            }
            if (HasUnsupportedSeatCount(rm.State, "Map")) return false;
            int mapCheckSeat = (seat >= 0 && seat < rm.State.Players.Count) ? seat : 0;
            if (rm.State.Players[mapCheckSeat] != null && rm.State.Players[mapCheckSeat].Character != null
                && ModTextSemanticScorer.IsThirdPartyModEntity(rm.State.Players[mapCheckSeat].Character))
            {
                LogThirdPartyDelegation("Map", "character:" + rm.State.Players[mapCheckSeat].Character.GetType().Name);
                return false;
            }
            if (travelable.Count == 1)
            {
                chosen = new LegalAction(Verb.Travel, Math.Max(0, seat), GameRef.OfMapPoint(travelable[0]));
                rankedFallback = new List<LegalAction> { chosen };
                RecordHit("Map");
                return true;
            }
            try
            {
                lock (_inferLock)
                {
                    RunState run = rm.State;
                    int safeSeat = (seat >= 0 && seat < run.Players.Count) ? seat : 0;
                    RunContext ctx = GetRunContext(run);
                    var ms = rm.MapSelectionSynchronizer;
                    var context = new MapContext { Map = run.Map };
                    context.Travelable.AddRange(travelable);
                    context.SeatVotes.Clear();
                    foreach (Player p in run.Players)
                    {
                        var v = ms != null ? ms.GetVote(p) : null;
                        context.SeatVotes.Add(v != null && ms != null && v.Value.mapGenerationCount == ms.MapGenerationCount
                            && travelable.Any(t => t.coord == v.Value.coord) ? run.Map.GetPoint(v.Value.coord) : null);
                    }
                    Decision d = new Decision().Reset(DecisionKind.Map, actingSeat: safeSeat, context: context);
                    for (int i = 0; i < travelable.Count; i++)
                    {
                        d.Add(Verb.Travel, safeSeat, GameRef.OfMapPoint(travelable[i]));
                    }
                    OutOfCombatPotions.Extend(ctx, d);
                    d.Seal(allowAbandon: false);
                    d.Episode = ctx;
                    return InferLocked("Map", d, static a => a.Verb == Verb.Travel, out chosen, out rankedFallback);
                }
            }
            catch (Exception ex)
            {
                return RecordFallback("Map", "ex:" + ex.GetType().Name + ":" + ex.Message);
            }
        }

        // =========================================================================
        //  4. REST SITE (including MendRestSiteOption target seat in Aux)
        // =========================================================================
        public static bool TryDecideRest(
            RunManager rm,
            int seat,
            Player me,
            IReadOnlyList<RestSiteOption> optionsOverride,
            out LegalAction chosen,
            out List<LegalAction> rankedFallback)
        {
            chosen = default;
            rankedFallback = null;
            if (!EnsureInitialized()) return RecordFallback("Rest", "not-initialized");
            if (rm == null || rm.State == null || me == null)
            {
                return RecordFallback("Rest", "invalid-args");
            }
            if (HasUnsupportedSeatCount(rm.State, "Rest")) return false;
            if (me.Character != null && ModTextSemanticScorer.IsThirdPartyModEntity(me.Character))
            {
                LogThirdPartyDelegation("Rest", "character:" + me.Character.GetType().Name);
                return false;
            }
            try
            {
                lock (_inferLock)
                {
                    RunState run = rm.State;
                    int safeSeat = seat >= 0 ? seat : SeatOf(run, me);
                    if (safeSeat < 0) return RecordFallback("Rest", "seat-not-found");
                    var rs = rm.RestSiteSynchronizer;
                    IReadOnlyList<RestSiteOption> options = optionsOverride ?? (rs != null ? rs.GetOptionsForPlayer(me) : null) ?? Array.Empty<RestSiteOption>();
                    for (int oi = 0; oi < options.Count; oi++)
                    {
                        if (options[oi] != null && options[oi].GetType().Assembly != typeof(CardModel).Assembly)
                        {
                            LogThirdPartyDelegation("Rest", "option:" + options[oi].GetType().Name);
                            return false;
                        }
                    }
                    RunContext ctx = GetRunContext(run);
                    int done = run.CurrentMapPointHistoryEntry?.PlayerStats?.FirstOrDefault(e => e.PlayerId == me.NetId)?.RestSiteChoices?.Count ?? 0;
                    var context = new RestContext { Options = options, Successes = done };
                    int seats = run.Players.Count;
                    Decision d = new Decision().Reset(DecisionKind.Rest, actingSeat: safeSeat, context: context);
                    for (int i = 0; i < options.Count; i++)
                    {
                        if (options[i] == null || !options[i].IsEnabled) continue;
                        if (options[i] is MendRestSiteOption)
                        {
                            for (int t = 0; t < seats; t++)
                            {
                                if (t != safeSeat && run.Players[t] != null && run.Players[t].Creature != null && run.Players[t].Creature.IsAlive)
                                {
                                    d.Add(Verb.ChooseOption, safeSeat, GameRef.OfRestOption(options[i], i), aux: t);
                                }
                            }
                            continue;
                        }
                        d.Add(Verb.ChooseOption, safeSeat, GameRef.OfRestOption(options[i], i));
                    }
                    if (done > 0)
                    {
                        d.Add(Verb.Proceed, safeSeat);
                    }
                    if (d.Actions.Count == 0)
                    {
                        return RecordFallback("Rest", "no-enabled-options");
                    }
                    OutOfCombatPotions.Extend(ctx, d);
                    d.Seal(allowAbandon: false);
                    d.Episode = ctx;
                    bool ok = InferLocked("Rest", d,
                        static a => a.Verb == Verb.ChooseOption || a.Verb == Verb.Proceed,
                        out chosen, out rankedFallback);
                    if (ok && chosen.Verb == Verb.ChooseOption && chosen.Source.Kind == RefKind.RestOption && chosen.Source.RestOption is MendRestSiteOption)
                    {
                        _lastMendTargetSeatByPlayer[me.NetId] = chosen.Aux;
                    }
                    return ok;
                }
            }
            catch (Exception ex)
            {
                return RecordFallback("Rest", "ex:" + ex.GetType().Name + ":" + ex.Message);
            }
        }

        // =========================================================================
        //  5. SHOP
        // =========================================================================
        public static bool TryDecideShop(
            RunManager rm,
            int seat,
            Player me,
            MerchantInventory inventoryOverride,
            out LegalAction chosen,
            out List<LegalAction> rankedFallback)
        {
            chosen = default;
            rankedFallback = null;
            if (!EnsureInitialized()) return RecordFallback("Shop", "not-initialized");
            if (rm == null || rm.State == null || me == null)
            {
                return RecordFallback("Shop", "invalid-args");
            }
            if (HasUnsupportedSeatCount(rm.State, "Shop")) return false;
            try
            {
                lock (_inferLock)
                {
                    RunState run = rm.State;
                    int safeSeat = seat >= 0 ? seat : SeatOf(run, me);
                    if (safeSeat < 0) return RecordFallback("Shop", "seat-not-found");
                    MerchantInventory inventory = inventoryOverride ?? Versions.ShopOf(rm, me);
                    if (inventory == null) return RecordFallback("Shop", "no-inventory");
                    if ((me.Character != null && ModTextSemanticScorer.IsThirdPartyModEntity(me.Character))
                        || HasThirdPartyShopItems(inventory))
                    {
                        LogThirdPartyDelegation("Shop", "mod-entity");
                        return false;
                    }
                    RunContext ctx = GetRunContext(run);
                    var context = new ShopContext { Inventory = inventory, FakeMerchant = false };
                    Decision d = new Decision().Reset(DecisionKind.Shop, actingSeat: safeSeat, context: context);
                    var entries = Versions.Entries(inventory);
                    for (int i = 0; i < entries.Count; i++)
                    {
                        if (IsShopEntryPurchasable(entries[i], me, run))
                        {
                            d.Add(Verb.ChooseOption, safeSeat, GameRef.OfShopEntry(entries[i], i));
                        }
                    }
                    d.Add(Verb.Proceed, safeSeat);
                    OutOfCombatPotions.Extend(ctx, d);
                    d.Seal(allowAbandon: false);
                    d.Episode = ctx;
                    return InferLocked("Shop", d,
                        static a => a.Verb == Verb.ChooseOption || a.Verb == Verb.Proceed,
                        out chosen, out rankedFallback);
                }
            }
            catch (Exception ex)
            {
                return RecordFallback("Shop", "ex:" + ex.GetType().Name + ":" + ex.Message);
            }
        }

        private static bool IsShopEntryPurchasable(MerchantEntry e, Player player, RunState run)
        {
            if (e == null || !e.IsStocked || !e.EnoughGold) return false;
            if (e is MerchantPotionEntry pe)
            {
                return pe.Model != null && player.HasOpenPotionSlots
                    && Hook.ShouldProcurePotion(run, player.Creature.CombatState, pe.Model, player);
            }
            if (e is MerchantCardRemovalEntry)
            {
                return player.Deck.Cards.Any(c => c.IsRemovable);
            }
            return true;
        }

        // =========================================================================
        //  6. EVENT
        // =========================================================================
        public static bool TryDecideEvent(
            RunManager rm,
            int seat,
            Player me,
            EventModel eventOverride,
            out LegalAction chosen,
            out List<LegalAction> rankedFallback)
        {
            chosen = default;
            rankedFallback = null;
            if (!EnsureInitialized()) return RecordFallback("Event", "not-initialized");
            if (rm == null || rm.State == null || me == null)
            {
                return RecordFallback("Event", "invalid-args");
            }
            if (HasUnsupportedSeatCount(rm.State, "Event")) return false;
            try
            {
                lock (_inferLock)
                {
                    RunState run = rm.State;
                    int safeSeat = seat >= 0 ? seat : SeatOf(run, me);
                    if (safeSeat < 0) return RecordFallback("Event", "seat-not-found");
                    var es = rm.EventSynchronizer;
                    EventModel ev = eventOverride ?? (es != null ? es.GetEventForPlayer(me) : null);
                    if (ev == null || ev.IsFinished || ev.CurrentOptions == null || ev.CurrentOptions.Count == 0)
                    {
                        return RecordFallback("Event", "no-active-event");
                    }
                    if ((me.Character != null && ModTextSemanticScorer.IsThirdPartyModEntity(me.Character))
                        || HasThirdPartyEvent(ev))
                    {
                        LogThirdPartyDelegation("Event", "mod-entity");
                        return false;
                    }
                    bool shared = es != null && es.IsShared;
                    RunContext ctx = GetRunContext(run);
                    var context = new EventContext();
                    context.BeginPage(ev);
                    context.SeatVotes.Clear();
                    if (shared && es != null)
                    {
                        foreach (Player p in run.Players)
                        {
                            uint? v = es.GetPlayerVote(p);
                            context.SeatVotes.Add(v.HasValue ? (int)v.Value : -1);
                        }
                    }
                    Decision d = new Decision().Reset(DecisionKind.Event, actingSeat: safeSeat, context: context);
                    bool multi = run.Players.Count > 1;
                    var options = ev.CurrentOptions;
                    for (int i = 0; i < options.Count; i++)
                    {
                        var o = options[i];
                        bool willKill = o.WillKillPlayer != null && o.WillKillPlayer(me);
                        EventOptionInfo view = context.AddOption(o, i, willKill);
                        if (o.IsLocked || (o.WasChosen && o.DisableOnChosen) || (multi && willKill) || o.IsProceed)
                        {
                            continue;
                        }
                        view.Legal = true;
                        d.Add(Verb.ChooseOption, safeSeat, GameRef.OfEventOption(o, i));
                    }
                    if (d.Actions.Count == 0)
                    {
                        return RecordFallback("Event", "no-legal-options");
                    }
                    if (d.Actions.Count == 1)
                    {
                        chosen = d.Actions[0];
                        rankedFallback = new List<LegalAction> { chosen };
                        RecordHit("Event");
                        return true;
                    }
                    OutOfCombatPotions.Extend(ctx, d);
                    d.Seal(allowAbandon: false);
                    d.Episode = ctx;
                    return InferLocked("Event", d, static a => a.Verb == Verb.ChooseOption, out chosen, out rankedFallback);
                }
            }
            catch (Exception ex)
            {
                return RecordFallback("Event", "ex:" + ex.GetType().Name + ":" + ex.Message);
            }
        }

        // =========================================================================
        //  7. TREASURE RELIC
        // =========================================================================
        public static bool TryDecideTreasure(
            RunManager rm,
            int seat,
            Player me,
            IReadOnlyList<RelicModel> relicsOverride,
            out LegalAction chosen,
            out List<LegalAction> rankedFallback)
        {
            chosen = default;
            rankedFallback = null;
            if (!EnsureInitialized()) return RecordFallback("Treasure", "not-initialized");
            if (rm == null || rm.State == null || me == null)
            {
                return RecordFallback("Treasure", "invalid-args");
            }
            if (HasUnsupportedSeatCount(rm.State, "Treasure")) return false;
            try
            {
                lock (_inferLock)
                {
                    RunState run = rm.State;
                    int safeSeat = seat >= 0 ? seat : SeatOf(run, me);
                    if (safeSeat < 0) return RecordFallback("Treasure", "seat-not-found");
                    var trs = rm.TreasureRoomRelicSynchronizer;
                    IReadOnlyList<RelicModel> relics = relicsOverride ?? trs?.CurrentRelics;
                    if (relics == null || relics.Count == 0)
                    {
                        return RecordFallback("Treasure", "no-relics");
                    }
                    if ((me.Character != null && ModTextSemanticScorer.IsThirdPartyModEntity(me.Character))
                        || HasThirdPartyRelics(relics))
                    {
                        LogThirdPartyDelegation("Treasure", "mod-entity");
                        return false;
                    }
                    if (relics.Count == 1 && run.Players.Count > 1)
                    {
                        chosen = new LegalAction(Verb.ChooseOption, safeSeat, GameRef.OfTreasureRelic(relics[0], 0));
                        rankedFallback = new List<LegalAction> { chosen };
                        RecordHit("Treasure");
                        return true;
                    }
                    RunContext ctx = GetRunContext(run);
                    var context = new TreasureContext
                    {
                        Room = run.CurrentRoom as TreasureRoom,
                        Relics = relics,
                    };
                    bool alone = run.Players.Count == 1;
                    if (!alone && trs != null)
                    {
                        foreach (Player p in run.Players)
                        {
                            var v = trs.GetPlayerVote(p);
                            context.SeatVotes.Add(v != null && v.voteReceived && v.index.HasValue ? v.index.Value : -1);
                        }
                    }
                    Decision d = new Decision().Reset(DecisionKind.Treasure, actingSeat: safeSeat, subKind: (int)TreasurePhase.Relic, context: context);
                    for (int i = 0; i < relics.Count; i++)
                    {
                        if (relics[i] != null)
                        {
                            d.Add(Verb.ChooseOption, safeSeat, GameRef.OfTreasureRelic(relics[i], i));
                        }
                    }
                    if (alone)
                    {
                        d.Add(Verb.Skip, safeSeat);
                    }
                    if (d.Actions.Count == 0) return RecordFallback("Treasure", "no-actions");
                    OutOfCombatPotions.Extend(ctx, d);
                    d.Seal(allowAbandon: false);
                    d.Episode = ctx;
                    return InferLocked("Treasure", d,
                        static a => a.Verb == Verb.ChooseOption || a.Verb == Verb.Skip,
                        out chosen, out rankedFallback);
                }
            }
            catch (Exception ex)
            {
                return RecordFallback("Treasure", "ex:" + ex.GetType().Name + ":" + ex.Message);
            }
        }

        // =========================================================================
        //  8. CARD SELECT (Deck Upgrade / Removal / Transform / Enchant / Hand Select)
        // =========================================================================
        public static bool TryDecideCardSelect(
            RunState run,
            int seat,
            Player me,
            CardSelectKind kind,
            IReadOnlyList<CardModel> candidates,
            bool canSkip,
            bool inCombat,
            out LegalAction chosen,
            out List<LegalAction> rankedFallback)
        {
            return TryDecideCardSelect(
                run, seat, me, kind, candidates,
                canSkip ? 0 : 1, 1, null, inCombat,
                out chosen, out rankedFallback);
        }

        public static bool TryDecideCardSelect(
            RunState run,
            int seat,
            Player me,
            CardSelectKind kind,
            IReadOnlyList<CardModel> candidates,
            int minSelect,
            int maxSelect,
            IReadOnlyList<int> alreadyPickedIndices,
            bool inCombat,
            out LegalAction chosen,
            out List<LegalAction> rankedFallback)
        {
            chosen = default;
            rankedFallback = null;
            if (!EnsureInitialized()) return RecordFallback("CardSelect", "not-initialized");
            if (run == null || me == null || candidates == null || candidates.Count == 0)
            {
                return RecordFallback("CardSelect", "invalid-args");
            }
            if (HasUnsupportedSeatCount(run, "CardSelect")) return false;
            if ((me.Character != null && ModTextSemanticScorer.IsThirdPartyModEntity(me.Character))
                || HasThirdPartyCards(candidates))
            {
                LogThirdPartyDelegation("CardSelect", "mod-entity");
                return false;
            }
            try
            {
                lock (_inferLock)
                {
                    int safeSeat = seat >= 0 ? seat : SeatOf(run, me);
                    if (safeSeat < 0) return RecordFallback("CardSelect", "seat-not-found");
                    int safeMin = Math.Max(0, minSelect);
                    int safeMax = Math.Max(safeMin, Math.Max(1, maxSelect));
                    int[] optionPicked = new int[candidates.Count];
                    int pickedCount = 0;
                    var pickedSet = new HashSet<int>();
                    if (alreadyPickedIndices != null)
                    {
                        for (int pi = 0; pi < alreadyPickedIndices.Count; pi++)
                        {
                            int idx = alreadyPickedIndices[pi];
                            if (idx >= 0 && idx < candidates.Count && pickedSet.Add(idx))
                            {
                                optionPicked[idx] = 1;
                                pickedCount++;
                            }
                        }
                    }
                    bool canSkipNow = pickedCount >= safeMin;

                    RunContext ctx = GetRunContext(run);
                    var context = new CardSelectContext
                    {
                        Kind = kind,
                        Player = me,
                        Options = candidates,
                        MinSelect = safeMin,
                        MaxSelect = safeMax,
                        CanSkip = safeMin == 0,
                        Cancelable = false,
                        InCombat = inCombat,
                        RawMin = safeMin,
                        RawMax = safeMax,
                        InstanceCount = candidates.Count,
                        OptionPicked = optionPicked,
                    };
                    if (alreadyPickedIndices != null)
                    {
                        for (int pi = 0; pi < alreadyPickedIndices.Count; pi++)
                        {
                            int idx = alreadyPickedIndices[pi];
                            if (idx >= 0 && idx < candidates.Count && candidates[idx] != null)
                            {
                                context.Picked.Add(candidates[idx]);
                                context.PickedOrdinals.Add(idx);
                            }
                        }
                    }

                    Decision d = new Decision().Reset(DecisionKind.CardSelect, actingSeat: safeSeat, subKind: (int)kind, context: context);
                    if (pickedCount < safeMax)
                    {
                        for (int i = 0; i < candidates.Count; i++)
                        {
                            if (candidates[i] != null && !pickedSet.Contains(i))
                            {
                                d.Add(Verb.SelectCard, safeSeat, GameRef.OfCard(candidates[i], i));
                            }
                        }
                    }
                    if (canSkipNow)
                    {
                        d.Add(pickedCount > 0 ? Verb.ConfirmSelection : Verb.Skip, safeSeat);
                    }
                    if (d.Actions.Count == 0) return RecordFallback("CardSelect", "no-actions");
                    d.Seal(allowAbandon: false);
                    d.Episode = ctx;
                    return InferLocked("CardSelect", d,
                        static a => a.Verb == Verb.SelectCard || a.Verb == Verb.Skip || a.Verb == Verb.ConfirmSelection,
                        out chosen, out rankedFallback);
                }
            }
            catch (Exception ex)
            {
                return RecordFallback("CardSelect", "ex:" + ex.GetType().Name + ":" + ex.Message);
            }
        }

        public static bool TryDecideCardSelectMulti(
            RunState run,
            Player me,
            CardSelectKind kind,
            IReadOnlyList<CardModel> candidates,
            int minSelect,
            int maxSelect,
            bool inCombat,
            out List<CardModel> selected)
        {
            selected = null;
            if (!IsEnabled || run == null || me == null || candidates == null || candidates.Count == 0)
            {
                return false;
            }
            int seat = SeatOf(run, me);
            if (seat < 0) return false;
            int safeMin = Math.Max(0, Math.Min(minSelect, candidates.Count));
            int safeMax = Math.Max(safeMin, Math.Min(Math.Max(1, maxSelect), candidates.Count));
            var pickedIndices = new List<int>(safeMax);
            var pickedCards = new List<CardModel>(safeMax);

            for (int step = 0; step < safeMax; step++)
            {
                if (!TryDecideCardSelect(run, seat, me, kind, candidates, safeMin, safeMax, pickedIndices, inCombat, out LegalAction chosen, out List<LegalAction> ranked))
                {
                    if (pickedCards.Count >= safeMin) break;
                    return false;
                }
                if (chosen.Verb == Verb.Skip || chosen.Verb == Verb.ConfirmSelection)
                {
                    if (pickedCards.Count >= safeMin) break;
                    // Model wanted skip before safeMin; fall through to best SelectCard in ranked
                    bool found = false;
                    for (int ri = 0; ri < ranked.Count; ri++)
                    {
                        var rAct = ranked[ri];
                        if (rAct.Verb == Verb.SelectCard && rAct.Source.Index >= 0 && rAct.Source.Index < candidates.Count
                            && !pickedIndices.Contains(rAct.Source.Index) && candidates[rAct.Source.Index] != null)
                        {
                            pickedIndices.Add(rAct.Source.Index);
                            pickedCards.Add(candidates[rAct.Source.Index]);
                            found = true;
                            break;
                        }
                    }
                    if (!found) break;
                }
                else if (chosen.Verb == Verb.SelectCard && chosen.Source.Index >= 0 && chosen.Source.Index < candidates.Count
                    && !pickedIndices.Contains(chosen.Source.Index) && candidates[chosen.Source.Index] != null)
                {
                    pickedIndices.Add(chosen.Source.Index);
                    pickedCards.Add(candidates[chosen.Source.Index]);
                }
                else
                {
                    break;
                }
            }

            if (pickedCards.Count < safeMin) return false;
            selected = pickedCards;
            return true;
        }

        // =========================================================================
        //  Core Inference + Telemetry
        // =========================================================================
        private static bool InferLockedNoRecord(
            Decision d,
            Func<LegalAction, bool> allowAction,
            out LegalAction chosen,
            out float topProb,
            out List<LegalAction> rankedFallback)
        {
            chosen = default;
            topProb = 0f;
            rankedFallback = null;

            _enc.GiveUp();
            if (_encFlags != _scorer.ResetFlags)
            {
                _encFlags = _scorer.ResetFlags;
                _enc.Options = EncoderOptions.FromResetFlags(_encFlags, 0, -1);
            }
            d.Episode.Fights.Read(d.Episode.Run);
            int step = ++_stepId;
            _enc.EncodeDecision(d, 1, step, 0);
            byte[] frame = _enc.Payload.ToArray();

            Answer ans = _scorer.Score(frame);
            if (ans == null || ans.Row < 0)
            {
                return false;
            }

            var ranked = new List<LegalAction>(Math.Max(4, ans.Top.Count + 1));
            var seenRows = new HashSet<int>();
            float bestProb = 0f;

            for (int i = 0; i < ans.Top.Count; i++)
            {
                int r = ans.Top[i].Row;
                if (r < 0 || r >= d.Actions.Count || !seenRows.Add(r)) continue;
                LegalAction act = d.Actions[r];
                if (allowAction == null || allowAction(act))
                {
                    if (ranked.Count == 0) bestProb = ans.Top[i].P;
                    ranked.Add(act);
                }
            }

            if (ans.Row >= 0 && ans.Row < d.Actions.Count && seenRows.Add(ans.Row))
            {
                LegalAction top0 = d.Actions[ans.Row];
                if (allowAction == null || allowAction(top0))
                {
                    ranked.Insert(0, top0);
                    if (bestProb <= 0f) bestProb = 1f;
                }
            }

            for (int i = 0; i < d.Actions.Count; i++)
            {
                if (!seenRows.Add(i)) continue;
                LegalAction act = d.Actions[i];
                if (allowAction == null || allowAction(act))
                {
                    ranked.Add(act);
                }
            }

            if (ranked.Count == 0)
            {
                return false;
            }

            chosen = ranked[0];
            topProb = bestProb;
            rankedFallback = ranked;
            return true;
        }

        private static bool InferLocked(
            string kindTag,
            Decision d,
            Func<LegalAction, bool> allowAction,
            out LegalAction chosen,
            out List<LegalAction> rankedFallback)
        {
            chosen = default;
            rankedFallback = null;

            _enc.GiveUp();
            if (_encFlags != _scorer.ResetFlags)
            {
                _encFlags = _scorer.ResetFlags;
                _enc.Options = EncoderOptions.FromResetFlags(_encFlags, 0, -1);
            }
            d.Episode.Fights.Read(d.Episode.Run);
            int step = ++_stepId;
            _enc.EncodeDecision(d, 1, step, 0);
            byte[] frame = _enc.Payload.ToArray();

            Answer ans = _scorer.Score(frame);
            if (ans == null || ans.Row < 0)
            {
                return RecordFallback(kindTag, "row<0");
            }

            var ranked = new List<LegalAction>(Math.Max(4, ans.Top.Count + 1));
            var seenRows = new HashSet<int>();

            if (ans.Row >= 0 && ans.Row < d.Actions.Count)
            {
                LegalAction top0 = d.Actions[ans.Row];
                if (allowAction == null || allowAction(top0))
                {
                    ranked.Add(top0);
                    seenRows.Add(ans.Row);
                }
            }

            for (int i = 0; i < ans.Top.Count; i++)
            {
                int r = ans.Top[i].Row;
                if (r < 0 || r >= d.Actions.Count || !seenRows.Add(r)) continue;
                LegalAction act = d.Actions[r];
                if (allowAction == null || allowAction(act))
                {
                    ranked.Add(act);
                }
            }

            // Append remaining legal allowed actions as tail fallback so caller never stalls
            for (int i = 0; i < d.Actions.Count; i++)
            {
                if (!seenRows.Add(i)) continue;
                LegalAction act = d.Actions[i];
                if (allowAction == null || allowAction(act))
                {
                    ranked.Add(act);
                }
            }

            if (ranked.Count == 0)
            {
                return RecordFallback(kindTag, "all-filtered");
            }

            chosen = ranked[0];
            rankedFallback = ranked;
            RecordHit(kindTag);
            return true;
        }

        private static void RecordHit(string kindTag)
        {
            lock (_inferLock)
            {
                _hitsByKind.TryGetValue(kindTag, out int c);
                _hitsByKind[kindTag] = c + 1;
            }
        }

        public static bool RecordFallback(string kindTag, string reason)
        {
            lock (_inferLock)
            {
                _fallbacksByKind.TryGetValue(kindTag, out int c);
                _fallbacksByKind[kindTag] = c + 1;
                string key = kindTag + ":" + (reason ?? "unknown");
                _fallbackReasons.TryGetValue(key, out int rc);
                _fallbackReasons[key] = rc + 1;
                if (_fallbackLogCount < 60)
                {
                    _fallbackLogCount++;
                    LogLine(string.Format("[AiTeammate][SpireNet] fallback kind={0} reason={1}", kindTag, reason ?? "unknown"));
                }
            }
            return false;
        }

        public static void FlushStats()
        {
            if (!IsEnabled) return;
            lock (_inferLock)
            {
                var kinds = new[] { "CombatJoint", "Combat", "CardReward", "Map", "Rest", "Shop", "Event", "Treasure", "CardSelect" };
                var sb = new StringBuilder("[AiTeammate][SpireNet] stats");
                for (int i = 0; i < kinds.Length; i++)
                {
                    string k = kinds[i];
                    _hitsByKind.TryGetValue(k, out int h);
                    _fallbacksByKind.TryGetValue(k, out int f);
                    sb.Append(' ').Append(k).Append('=').Append(h).Append('/').Append(h + f);
                }
                sb.Append(" JointSwitches=").Append(_jointCrossSeatSwitches).Append('/').Append(_jointTotalSteps);
                LogLine(sb.ToString());
                if (_fallbackReasons.Count > 0)
                {
                    var top = _fallbackReasons.OrderByDescending(kv => kv.Value).Take(8)
                        .Select(kv => kv.Key + "(" + kv.Value + ")");
                    LogLine("[AiTeammate][SpireNet] top-fallbacks " + string.Join(", ", top));
                }
            }
        }

        private static void LogLine(string line)
        {
            try { HeadlessClimbRuntime.Log(line); } catch { }
            try { GD.Print(line); } catch { }
        }
    }
}
