using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace AiTeammate
{
    public sealed class ModAdaptiveEntry
    {
        public string Id;
        public string DisplayName;
        public double ColdStartScore;
        public int ObservedPlayCount;
        public double EmaDamage;
        public double EmaBlock;
        public double EmaDraw;
        public double EmaEnergy;
        public double EmaAoeRate;
        public double EmaPowerBonus;
        public double EmaSelfHpLost;
        public int HumanPicked;
        public int HumanSeen;
        public int CombatWins;
        public int CombatTotal;
        public double FinalBonus;
        public string UpdatedUtc;
    }

    /// <summary>
    /// Directive #5.269 Module 3:
    /// Third-party Mod adaptive preference ledger with:
    /// - Pairwise Bayesian human imitation (m=3, p0=0.333)
    /// - Slow win/floor outcome attribution (m=6)
    /// - Probe EMA proxy storage (alpha=0.35)
    /// - Human-readable atomic JSON persistence (blocked in Headless, throttled outside combat)
    /// Strict C# 5 compatible.
    /// </summary>
    public static class ModAdaptiveLedger
    {
        public const double ProbeEmaAlpha = 0.35;
        public const double BayesianPriorM = 3.0;
        public const double BayesianPriorP0 = 0.333;
        public const double OutcomePriorM = 6.0;
        public const double OutcomePriorP0 = 0.75;
        public const double SaveThrottleSeconds = 3.0;

        public static volatile bool Enabled = true;
        public static string ExplicitLedgerPathForTests = null;

        private static readonly object _sync = new object();
        private static readonly Dictionary<string, ModAdaptiveEntry> _cards =
            new Dictionary<string, ModAdaptiveEntry>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, ModAdaptiveEntry> _relics =
            new Dictionary<string, ModAdaptiveEntry>(StringComparer.OrdinalIgnoreCase);

        private static bool _loaded;
        private static bool _dirty;
        private static DateTime _lastSaveUtc = DateTime.MinValue;

        public static string GetDefaultLedgerPath()
        {
            if (!string.IsNullOrEmpty(ExplicitLedgerPathForTests))
            {
                return ExplicitLedgerPathForTests;
            }
            string appData = "";
            try
            {
                appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            }
            catch { }
            if (string.IsNullOrEmpty(appData))
            {
                appData = ".";
            }
            return Path.Combine(appData, "SlayTheSpire2", "logs", "AiTeammate", "mod_learned_profile.json");
        }

        public static bool EnsureLoaded()
        {
            lock (_sync)
            {
                if (_loaded) return true;
                return LoadFromDiskLocked();
            }
        }

        public static bool LoadFromDisk()
        {
            lock (_sync)
            {
                return LoadFromDiskLocked();
            }
        }

        private static bool LoadFromDiskLocked()
        {
            _cards.Clear();
            _relics.Clear();
            _dirty = false;
            _loaded = true;

            string path = GetDefaultLedgerPath();
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                {
                    return true;
                }

                string raw = File.ReadAllText(path, Encoding.UTF8);
                if (string.IsNullOrEmpty(raw) || raw.Trim().Length == 0)
                {
                    return true;
                }

                using (JsonDocument doc = JsonDocument.Parse(raw))
                {
                    JsonElement root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        BattleTraceRecorder.SafePrint("[AiTeammate][ModAdaptive] Corrupt ledger root kind; rebuilt empty ledger.");
                        return false;
                    }

                    JsonElement cardsEl;
                    if (root.TryGetProperty("cards", out cardsEl) && cardsEl.ValueKind == JsonValueKind.Object)
                    {
                        ParseCategoryMap(cardsEl, _cards);
                    }
                    JsonElement relicsEl;
                    if (root.TryGetProperty("relics", out relicsEl) && relicsEl.ValueKind == JsonValueKind.Object)
                    {
                        ParseCategoryMap(relicsEl, _relics);
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                _cards.Clear();
                _relics.Clear();
                BattleTraceRecorder.SafePrint("[AiTeammate][ModAdaptive] Failed loading ledger (" + ex.GetType().Name + "); rebuilt empty ledger.");
                return false;
            }
        }

        private static void ParseCategoryMap(JsonElement obj, Dictionary<string, ModAdaptiveEntry> target)
        {
            foreach (JsonProperty prop in obj.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                JsonElement el = prop.Value;
                string id = ReadJsonString(el, "id", prop.Name);
                if (string.IsNullOrEmpty(id)) continue;

                ModAdaptiveEntry e = new ModAdaptiveEntry();
                e.Id = id;
                e.DisplayName = ReadJsonString(el, "displayName", id);
                e.ColdStartScore = ReadJsonDouble(el, "coldStartScore", 0.0);
                e.ObservedPlayCount = ReadJsonInt(el, "observedPlayCount", 0);
                e.EmaDamage = ReadJsonDouble(el, "emaDamage", 0.0);
                e.EmaBlock = ReadJsonDouble(el, "emaBlock", 0.0);
                e.EmaDraw = ReadJsonDouble(el, "emaDraw", 0.0);
                e.EmaEnergy = ReadJsonDouble(el, "emaEnergy", 0.0);
                e.EmaAoeRate = ReadJsonDouble(el, "emaAoeRate", 0.0);
                e.EmaPowerBonus = ReadJsonDouble(el, "emaPowerBonus", 0.0);
                e.EmaSelfHpLost = ReadJsonDouble(el, "emaSelfHpLost", 0.0);
                e.HumanPicked = ReadJsonInt(el, "humanPicked", 0);
                e.HumanSeen = ReadJsonInt(el, "humanSeen", 0);
                e.CombatWins = ReadJsonInt(el, "combatWins", 0);
                e.CombatTotal = ReadJsonInt(el, "combatTotal", 0);
                e.UpdatedUtc = ReadJsonString(el, "updatedUtc", "");
                e.FinalBonus = ComputeFinalBonus(e);
                target[id] = e;
            }
        }

        public static bool FlushIfDirty(string reason, bool force)
        {
            if (HeadlessClimbRuntime.IsHeadlessActive)
            {
                return false;
            }

            lock (_sync)
            {
                if (!_loaded) _loaded = true;
                if (!_dirty) return false;

                DateTime now = DateTime.UtcNow;
                if (!force && _lastSaveUtc != DateTime.MinValue && (now - _lastSaveUtc).TotalSeconds < SaveThrottleSeconds)
                {
                    return false;
                }

                string path = GetDefaultLedgerPath();
                if (string.IsNullOrEmpty(path)) return false;

                try
                {
                    string dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    string json = SerializeLedgerJsonLocked(now);
                    string tmpPath = path + ".tmp";
                    File.WriteAllText(tmpPath, json, new UTF8Encoding(false));
                    if (File.Exists(path))
                    {
                        File.Copy(tmpPath, path, true);
                        try { File.Delete(tmpPath); } catch { }
                    }
                    else
                    {
                        File.Move(tmpPath, path);
                    }

                    _dirty = false;
                    _lastSaveUtc = now;
                    return true;
                }
                catch (Exception ex)
                {
                    BattleTraceRecorder.SafePrint(string.Format(
                        CultureInfo.InvariantCulture,
                        "[AiTeammate][ModAdaptive] Save ledger failed ({0}): {1}",
                        reason ?? "unknown", ex.Message));
                    return false;
                }
            }
        }

        // --- Scoring & Bayesian math ---

        public static double ComputeHumanImitationBonus(int humanPicked, int humanSeen)
        {
            if (humanSeen <= 0 && humanPicked <= 0) return 0.0;
            double p = Math.Max(0, humanPicked);
            double n = Math.Max(p, humanSeen);
            double smoothedRate = (p + BayesianPriorM * BayesianPriorP0) / (n + BayesianPriorM);
            return Clamp((smoothedRate - BayesianPriorP0) * 36.0, -10.0, 18.0);
        }

        public static double ComputeOutcomeResidual(int combatWins, int combatTotal)
        {
            if (combatTotal <= 0) return 0.0;
            double w = Math.Max(0, combatWins);
            double t = Math.Max(w, combatTotal);
            double rate = (w + OutcomePriorM * OutcomePriorP0) / (t + OutcomePriorM);
            return Clamp((rate - OutcomePriorP0) * 16.0, -4.0, 6.0);
        }

        public static double ComputeFinalBonus(ModAdaptiveEntry entry)
        {
            if (entry == null) return 0.0;
            double hum = ComputeHumanImitationBonus(entry.HumanPicked, entry.HumanSeen);
            double outRes = ComputeOutcomeResidual(entry.CombatWins, entry.CombatTotal);
            return Clamp(hum + outRes, -12.0, 22.0);
        }

        public static double ScoreModCard(CardModel card)
        {
            if (!Enabled || !ModTextSemanticScorer.IsThirdPartyModEntity(card)) return 0.0;
            EnsureLoaded();

            string id = ExtractModelId(card);
            if (string.IsNullOrEmpty(id)) return 0.0;
            double cold = ModTextSemanticScorer.GetOrComputeCardScore(card);

            lock (_sync)
            {
                ModAdaptiveEntry e;
                if (_cards.TryGetValue(id, out e) && e != null)
                {
                    e.ColdStartScore = cold;
                    e.FinalBonus = ComputeFinalBonus(e);
                    return cold + e.FinalBonus;
                }
            }
            return cold;
        }

        public static double ScoreModRelicOrRune(AbstractModel relicOrRune)
        {
            if (!Enabled || !ModTextSemanticScorer.IsThirdPartyModEntity(relicOrRune)) return 0.0;
            EnsureLoaded();

            string id = ExtractModelId(relicOrRune);
            if (string.IsNullOrEmpty(id)) return 0.0;
            double cold = ModTextSemanticScorer.GetOrComputeRelicOrRuneScore(relicOrRune);

            lock (_sync)
            {
                ModAdaptiveEntry e;
                if (_relics.TryGetValue(id, out e) && e != null)
                {
                    e.ColdStartScore = cold;
                    e.FinalBonus = ComputeFinalBonus(e);
                    return cold + e.FinalBonus;
                }
            }
            return cold;
        }

        public static double GetAdaptiveScoreById(string kind, string id, double fallbackColdStart)
        {
            if (string.IsNullOrEmpty(id)) return fallbackColdStart;
            EnsureLoaded();
            Dictionary<string, ModAdaptiveEntry> map = IsCardKind(kind) ? _cards : _relics;
            lock (_sync)
            {
                ModAdaptiveEntry e;
                if (map.TryGetValue(id, out e) && e != null)
                {
                    double cold = Math.Abs(e.ColdStartScore) > 0.0001 ? e.ColdStartScore : fallbackColdStart;
                    return cold + ComputeFinalBonus(e);
                }
            }
            return fallbackColdStart;
        }

        public static void SetColdStartScoreForId(string kind, string id, string displayName, double coldStartScore)
        {
            if (string.IsNullOrEmpty(id)) return;
            EnsureLoaded();
            lock (_sync)
            {
                ModAdaptiveEntry e = GetOrCreateEntryLocked(IsCardKind(kind) ? _cards : _relics, id, displayName);
                e.ColdStartScore = coldStartScore;
                e.FinalBonus = ComputeFinalBonus(e);
                e.UpdatedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                _dirty = true;
            }
        }

        // --- Observations (Combat Probe EMA + Human Pairwise Imitation + Combat Outcomes) ---

        public static void RecordCombatProbeObservation(
            string cardId,
            string displayName,
            double coldStartScore,
            double clampedDmg,
            double clampedBlk,
            double clampedDraw,
            double clampedEnergy,
            double aoeHitFlag,
            double clampedPowerDelta,
            double clampedSelfHpLost)
        {
            if (!Enabled || string.IsNullOrEmpty(cardId)) return;
            EnsureLoaded();

            lock (_sync)
            {
                ModAdaptiveEntry e = GetOrCreateEntryLocked(_cards, cardId, displayName);
                if (Math.Abs(e.ColdStartScore) < 0.0001 && Math.Abs(coldStartScore) > 0.0001)
                {
                    e.ColdStartScore = coldStartScore;
                }

                if (e.ObservedPlayCount <= 0)
                {
                    e.EmaDamage = clampedDmg;
                    e.EmaBlock = clampedBlk;
                    e.EmaDraw = clampedDraw;
                    e.EmaEnergy = clampedEnergy;
                    e.EmaAoeRate = aoeHitFlag;
                    e.EmaPowerBonus = clampedPowerDelta;
                    e.EmaSelfHpLost = clampedSelfHpLost;
                }
                else
                {
                    e.EmaDamage = UpdateEma(e.EmaDamage, clampedDmg);
                    e.EmaBlock = UpdateEma(e.EmaBlock, clampedBlk);
                    e.EmaDraw = UpdateEma(e.EmaDraw, clampedDraw);
                    e.EmaEnergy = UpdateEma(e.EmaEnergy, clampedEnergy);
                    e.EmaAoeRate = UpdateEma(e.EmaAoeRate, aoeHitFlag);
                    e.EmaPowerBonus = UpdateEma(e.EmaPowerBonus, clampedPowerDelta);
                    e.EmaSelfHpLost = UpdateEma(e.EmaSelfHpLost, clampedSelfHpLost);
                }

                e.ObservedPlayCount++;
                e.FinalBonus = ComputeFinalBonus(e);
                e.UpdatedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                _dirty = true;
            }
        }

        /// <summary>
        /// Typed human P1 pairwise choice wrapper: strictly filters to IsThirdPartyModEntity models
        /// so vanilla cards/relics never enter the adaptive ledger.
        /// </summary>
        public static void RecordHumanPairwiseModelChoice(
            string kind,
            AbstractModel pickedModel,
            IList<AbstractModel> offeredModels)
        {
            if (!Enabled || HeadlessClimbRuntime.IsHeadlessActive) return;

            bool pickedIsThirdParty = ModTextSemanticScorer.IsThirdPartyModEntity(pickedModel);
            List<string> modIds = new List<string>();
            List<string> modNames = new List<string>();
            List<double> modColdScores = new List<double>();
            bool isCard = IsCardKind(kind);

            if (offeredModels != null)
            {
                for (int i = 0; i < offeredModels.Count; i++)
                {
                    AbstractModel m = offeredModels[i];
                    if (!ModTextSemanticScorer.IsThirdPartyModEntity(m)) continue;
                    string id = ExtractModelId(m);
                    if (string.IsNullOrEmpty(id)) continue;
                    string title, desc;
                    ModTextSemanticScorer.TryExtractLocalizedText(m, out title, out desc);
                    modIds.Add(id);
                    modNames.Add(title);
                    double cold = isCard
                        ? ModTextSemanticScorer.GetOrComputeCardScore(m as CardModel)
                        : ModTextSemanticScorer.GetOrComputeRelicOrRuneScore(m);
                    modColdScores.Add(cold);
                }
            }

            if (modIds.Count == 0 && !pickedIsThirdParty) return;

            string pickedId = "";
            string pickedName = "";
            double pickedCold = 0.0;
            if (pickedIsThirdParty)
            {
                pickedId = ExtractModelId(pickedModel);
                string t, d;
                ModTextSemanticScorer.TryExtractLocalizedText(pickedModel, out t, out d);
                pickedName = t;
                pickedCold = isCard
                    ? ModTextSemanticScorer.GetOrComputeCardScore(pickedModel as CardModel)
                    : ModTextSemanticScorer.GetOrComputeRelicOrRuneScore(pickedModel);
            }

            RecordHumanPairwiseChoice(kind, pickedId, pickedName, modIds, modNames);

            lock (_sync)
            {
                Dictionary<string, ModAdaptiveEntry> map = isCard ? _cards : _relics;
                for (int i = 0; i < modIds.Count; i++)
                {
                    ModAdaptiveEntry e;
                    if (map.TryGetValue(modIds[i], out e) && e != null)
                    {
                        e.ColdStartScore = modColdScores[i];
                        e.FinalBonus = ComputeFinalBonus(e);
                    }
                }
                if (!string.IsNullOrEmpty(pickedId))
                {
                    ModAdaptiveEntry pe;
                    if (map.TryGetValue(pickedId, out pe) && pe != null)
                    {
                        pe.ColdStartScore = pickedCold;
                        pe.FinalBonus = ComputeFinalBonus(pe);
                    }
                }
            }
        }

        public static void RecordHumanPairwiseChoice(
            string kind,
            string pickedId,
            string pickedName,
            IList<string> offeredIds,
            IList<string> offeredNames)
        {
            if (!Enabled || HeadlessClimbRuntime.IsHeadlessActive) return;
            bool hasPicked = !string.IsNullOrEmpty(pickedId);
            bool hasOffered = offeredIds != null && offeredIds.Count > 0;
            if (!hasPicked && !hasOffered) return;

            EnsureLoaded();
            Dictionary<string, ModAdaptiveEntry> map = IsCardKind(kind) ? _cards : _relics;
            string nowStr = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);

            lock (_sync)
            {
                HashSet<string> seenSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (offeredIds != null)
                {
                    for (int i = 0; i < offeredIds.Count; i++)
                    {
                        string oid = offeredIds[i];
                        if (string.IsNullOrEmpty(oid) || !seenSet.Add(oid)) continue;
                        string oname = (offeredNames != null && i < offeredNames.Count) ? offeredNames[i] : oid;
                        ModAdaptiveEntry oe = GetOrCreateEntryLocked(map, oid, oname);
                        oe.HumanSeen++;
                        if (hasPicked && string.Equals(oid, pickedId, StringComparison.OrdinalIgnoreCase))
                        {
                            oe.HumanPicked++;
                        }
                        oe.FinalBonus = ComputeFinalBonus(oe);
                        oe.UpdatedUtc = nowStr;
                    }
                }

                if (hasPicked && !seenSet.Contains(pickedId))
                {
                    ModAdaptiveEntry pe = GetOrCreateEntryLocked(map, pickedId, pickedName);
                    pe.HumanSeen++;
                    pe.HumanPicked++;
                    pe.FinalBonus = ComputeFinalBonus(pe);
                    pe.UpdatedUtc = nowStr;
                }

                _dirty = true;
            }
        }

        public static void RecordCombatOutcomeForRun(RunState runState, bool isVictory)
        {
            if (!Enabled || HeadlessClimbRuntime.IsHeadlessActive || runState == null || runState.Players == null) return;
            EnsureLoaded();

            try
            {
                List<AbstractModel> modRelics = new List<AbstractModel>();
                for (int pi = 0; pi < runState.Players.Count; pi++)
                {
                    Player p = runState.Players[pi];
                    if (p == null || p.Relics == null) continue;
                    for (int ri = 0; ri < p.Relics.Count; ri++)
                    {
                        RelicModel rm = p.Relics[ri];
                        if (ModTextSemanticScorer.IsThirdPartyModEntity(rm))
                        {
                            modRelics.Add(rm);
                        }
                    }
                }

                if (modRelics.Count == 0) return;

                string nowStr = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                lock (_sync)
                {
                    HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < modRelics.Count; i++)
                    {
                        AbstractModel m = modRelics[i];
                        string id = ExtractModelId(m);
                        if (string.IsNullOrEmpty(id) || !seen.Add(id)) continue;
                        string title, desc;
                        ModTextSemanticScorer.TryExtractLocalizedText(m, out title, out desc);
                        ModAdaptiveEntry e = GetOrCreateEntryLocked(_relics, id, title);
                        e.ColdStartScore = ModTextSemanticScorer.GetOrComputeRelicOrRuneScore(m);
                        e.CombatTotal++;
                        if (isVictory) e.CombatWins++;
                        e.FinalBonus = ComputeFinalBonus(e);
                        e.UpdatedUtc = nowStr;
                        _dirty = true;
                    }
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][ModAdaptive] RecordCombatOutcome error: " + ex.Message);
            }
        }

        public static bool TryGetEntry(string kind, string id, out ModAdaptiveEntry snapshot)
        {
            snapshot = null;
            if (string.IsNullOrEmpty(id)) return false;
            EnsureLoaded();
            Dictionary<string, ModAdaptiveEntry> map = IsCardKind(kind) ? _cards : _relics;
            lock (_sync)
            {
                ModAdaptiveEntry e;
                if (!map.TryGetValue(id, out e) || e == null) return false;
                snapshot = CloneEntry(e);
                return true;
            }
        }

        public static int CardCount
        {
            get { lock (_sync) { return _cards.Count; } }
        }

        public static int RelicCount
        {
            get { lock (_sync) { return _relics.Count; } }
        }

        public static bool IsDirty
        {
            get { lock (_sync) { return _dirty; } }
        }

        public static void ResetForTests()
        {
            lock (_sync)
            {
                _cards.Clear();
                _relics.Clear();
                _loaded = true;
                _dirty = false;
                _lastSaveUtc = DateTime.MinValue;
            }
        }

        // --- Helpers & Human-Readable JSON Serializer ---

        public static string ExtractModelId(AbstractModel model)
        {
            if (model == null) return "";
            try
            {
                if (model.Id != null)
                {
                    string entry = model.Id.Entry;
                    if (!string.IsNullOrEmpty(entry)) return entry;
                    return model.Id.ToString() ?? "";
                }
            }
            catch { }
            return model.GetType().Name;
        }

        private static bool IsCardKind(string kind)
        {
            return string.Equals(kind, "card", StringComparison.OrdinalIgnoreCase)
                || string.Equals(kind, "card_reward", StringComparison.OrdinalIgnoreCase);
        }

        private static double UpdateEma(double prev, double sample)
        {
            return prev + ProbeEmaAlpha * (sample - prev);
        }

        private static ModAdaptiveEntry GetOrCreateEntryLocked(Dictionary<string, ModAdaptiveEntry> map, string id, string displayName)
        {
            ModAdaptiveEntry e;
            if (!map.TryGetValue(id, out e) || e == null)
            {
                e = new ModAdaptiveEntry();
                e.Id = id;
                e.DisplayName = string.IsNullOrEmpty(displayName) ? id : displayName;
                map[id] = e;
            }
            else if (string.IsNullOrEmpty(e.DisplayName) || string.Equals(e.DisplayName, e.Id, StringComparison.Ordinal))
            {
                if (!string.IsNullOrEmpty(displayName))
                {
                    e.DisplayName = displayName;
                }
            }
            return e;
        }

        private static ModAdaptiveEntry CloneEntry(ModAdaptiveEntry e)
        {
            ModAdaptiveEntry copy = new ModAdaptiveEntry();
            copy.Id = e.Id;
            copy.DisplayName = e.DisplayName;
            copy.ColdStartScore = e.ColdStartScore;
            copy.ObservedPlayCount = e.ObservedPlayCount;
            copy.EmaDamage = e.EmaDamage;
            copy.EmaBlock = e.EmaBlock;
            copy.EmaDraw = e.EmaDraw;
            copy.EmaEnergy = e.EmaEnergy;
            copy.EmaAoeRate = e.EmaAoeRate;
            copy.EmaPowerBonus = e.EmaPowerBonus;
            copy.EmaSelfHpLost = e.EmaSelfHpLost;
            copy.HumanPicked = e.HumanPicked;
            copy.HumanSeen = e.HumanSeen;
            copy.CombatWins = e.CombatWins;
            copy.CombatTotal = e.CombatTotal;
            copy.FinalBonus = e.FinalBonus;
            copy.UpdatedUtc = e.UpdatedUtc;
            return copy;
        }

        private static string SerializeLedgerJsonLocked(DateTime nowUtc)
        {
            StringBuilder sb = new StringBuilder(2048);
            sb.Append("{\n");
            sb.Append("  \"version\": 1,\n");
            sb.Append("  \"updatedUtc\": \"").Append(EscapeJson(nowUtc.ToString("o", CultureInfo.InvariantCulture))).Append("\",\n");
            sb.Append("  \"cards\": ");
            AppendCategoryJson(sb, _cards);
            sb.Append(",\n");
            sb.Append("  \"relics\": ");
            AppendCategoryJson(sb, _relics);
            sb.Append("\n}\n");
            return sb.ToString();
        }

        private static void AppendCategoryJson(StringBuilder sb, Dictionary<string, ModAdaptiveEntry> map)
        {
            if (map.Count == 0)
            {
                sb.Append("{}");
                return;
            }

            List<string> keys = new List<string>(map.Keys);
            keys.Sort(StringComparer.OrdinalIgnoreCase);

            sb.Append("{\n");
            for (int i = 0; i < keys.Count; i++)
            {
                ModAdaptiveEntry e = map[keys[i]];
                if (e == null) continue;
                sb.Append("    \"").Append(EscapeJson(e.Id)).Append("\": {\n");
                sb.Append("      \"id\": \"").Append(EscapeJson(e.Id)).Append("\",\n");
                sb.Append("      \"displayName\": \"").Append(EscapeJson(e.DisplayName ?? e.Id)).Append("\",\n");
                sb.Append("      \"coldStartScore\": ").Append(FmtD(e.ColdStartScore)).Append(",\n");
                sb.Append("      \"observedPlayCount\": ").Append(e.ObservedPlayCount.ToString(CultureInfo.InvariantCulture)).Append(",\n");
                sb.Append("      \"emaDamage\": ").Append(FmtD(e.EmaDamage)).Append(",\n");
                sb.Append("      \"emaBlock\": ").Append(FmtD(e.EmaBlock)).Append(",\n");
                sb.Append("      \"emaDraw\": ").Append(FmtD(e.EmaDraw)).Append(",\n");
                sb.Append("      \"emaEnergy\": ").Append(FmtD(e.EmaEnergy)).Append(",\n");
                sb.Append("      \"emaAoeRate\": ").Append(FmtD(e.EmaAoeRate)).Append(",\n");
                sb.Append("      \"emaPowerBonus\": ").Append(FmtD(e.EmaPowerBonus)).Append(",\n");
                sb.Append("      \"emaSelfHpLost\": ").Append(FmtD(e.EmaSelfHpLost)).Append(",\n");
                sb.Append("      \"humanPicked\": ").Append(e.HumanPicked.ToString(CultureInfo.InvariantCulture)).Append(",\n");
                sb.Append("      \"humanSeen\": ").Append(e.HumanSeen.ToString(CultureInfo.InvariantCulture)).Append(",\n");
                sb.Append("      \"combatWins\": ").Append(e.CombatWins.ToString(CultureInfo.InvariantCulture)).Append(",\n");
                sb.Append("      \"combatTotal\": ").Append(e.CombatTotal.ToString(CultureInfo.InvariantCulture)).Append(",\n");
                sb.Append("      \"finalBonus\": ").Append(FmtD(e.FinalBonus)).Append(",\n");
                sb.Append("      \"updatedUtc\": \"").Append(EscapeJson(e.UpdatedUtc ?? "")).Append("\"\n");
                sb.Append("    }");
                if (i < keys.Count - 1) sb.Append(",");
                sb.Append("\n");
            }
            sb.Append("  }");
        }

        private static string FmtD(double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) v = 0.0;
            return v.ToString("0.####", CultureInfo.InvariantCulture);
        }

        private static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            StringBuilder sb = new StringBuilder(s.Length + 8);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\\') sb.Append("\\\\");
                else if (c == '"') sb.Append("\\\"");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\t') sb.Append("\\t");
                else if (c < 0x20) sb.AppendFormat(CultureInfo.InvariantCulture, "\\u{0:x4}", (int)c);
                else sb.Append(c);
            }
            return sb.ToString();
        }

        private static string ReadJsonString(JsonElement obj, string propName, string fallback)
        {
            JsonElement v;
            if (obj.TryGetProperty(propName, out v) && v.ValueKind == JsonValueKind.String)
            {
                return v.GetString() ?? fallback;
            }
            return fallback;
        }

        private static int ReadJsonInt(JsonElement obj, string propName, int fallback)
        {
            JsonElement v;
            int res;
            if (obj.TryGetProperty(propName, out v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out res))
            {
                return res;
            }
            return fallback;
        }

        private static double ReadJsonDouble(JsonElement obj, string propName, double fallback)
        {
            JsonElement v;
            double res;
            if (obj.TryGetProperty(propName, out v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out res))
            {
                return (double.IsNaN(res) || double.IsInfinity(res)) ? fallback : res;
            }
            return fallback;
        }

        private static double Clamp(double v, double lo, double hi)
        {
            if (v < lo) return lo;
            if (v > hi) return hi;
            return v;
        }
    }
}
