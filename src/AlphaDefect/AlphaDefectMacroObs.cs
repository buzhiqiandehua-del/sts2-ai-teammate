using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Enchantments;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Runs.History;
using MegaCrit.Sts2.Core.ValueProps;

namespace AiTeammate.AlphaDefect
{
    /// <summary>
    /// Thread-safe vocabulary lookup loaded from vocab_&lt;char&gt;_v28.json with alias resolution
    /// and OOV (UNK=1) telemetry tracking.
    /// </summary>
    public sealed class AlphaDefectVocab
    {
        public const int PadId = 0;
        public const int UnknownId = 1;

        private readonly Dictionary<string, int> _ids = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _aliases = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<int, List<string>> _reverseAliases = new Dictionary<int, List<string>>();
        private readonly List<string> _keys = new List<string>();

        public string GetKey(int index)
        {
            return (index >= 0 && index < _keys.Count) ? _keys[index] : "";
        }

        public bool ContainsKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            return _ids.ContainsKey(key) || _aliases.ContainsKey(key);
        }

        public IList<string> GetAliasNamesForId(int id)
        {
            List<string> list;
            return _reverseAliases.TryGetValue(id, out list) ? (IList<string>)list : null;
        }
        private readonly ConcurrentDictionary<string, int> _oovCounts = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        private long _totalLookups;
        private long _unkLookups;

        public int Count
        {
            get { return _keys.Count; }
        }

        public int UniqueUnknownCount
        {
            get { return _oovCounts.Count; }
        }

        public static AlphaDefectVocab LoadFromFile(string jsonPath)
        {
            AlphaDefectVocab vocab = new AlphaDefectVocab();
            string text = File.ReadAllText(jsonPath);
            JsonDocument doc = JsonDocument.Parse(text);
            try
            {
                JsonElement root = doc.RootElement;
                JsonElement keysElem;
                if (root.TryGetProperty("keys", out keysElem) && keysElem.ValueKind == JsonValueKind.Array)
                {
                    int idx = 0;
                    foreach (JsonElement item in keysElem.EnumerateArray())
                    {
                        string k = item.GetString() ?? "";
                        vocab._keys.Add(k);
                        if (!vocab._ids.ContainsKey(k)) vocab._ids[k] = idx;
                        idx++;
                    }
                }
                JsonElement aliasElem;
                if (root.TryGetProperty("aliases", out aliasElem) && aliasElem.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty prop in aliasElem.EnumerateObject())
                    {
                        string oldKey = prop.Value.GetString();
                        int oldId;
                        if (!string.IsNullOrEmpty(oldKey) && vocab._ids.TryGetValue(oldKey, out oldId))
                        {
                            vocab._aliases[prop.Name] = oldId;
                            List<string> revList;
                            if (!vocab._reverseAliases.TryGetValue(oldId, out revList))
                            {
                                revList = new List<string>();
                                vocab._reverseAliases[oldId] = revList;
                            }
                            revList.Add(prop.Name);
                        }
                    }
                }
            }
            finally
            {
                doc.Dispose();
            }
            return vocab;
        }

        public int Id(string key, ref int frameOovCounter)
        {
            if (key == null) return PadId;
            Interlocked.Increment(ref _totalLookups);
            int aliasId;
            if (_aliases.TryGetValue(key, out aliasId)) return aliasId;
            int id;
            if (_ids.TryGetValue(key, out id)) return id;

            Interlocked.Increment(ref _unkLookups);
            _oovCounts.AddOrUpdate(key, 1, delegate(string k, int prev) { return prev + 1; });
            frameOovCounter++;
            return UnknownId;
        }

        public int IdQuiet(string key)
        {
            if (key == null) return PadId;
            int aliasId;
            if (_aliases.TryGetValue(key, out aliasId)) return aliasId;
            int id;
            return _ids.TryGetValue(key, out id) ? id : UnknownId;
        }

        public int IdModel(AbstractModel model, ref int frameOovCounter)
        {
            if (model == null) return PadId;
            return Id(ModelKey(model), ref frameOovCounter);
        }

        public static string ModelKey(AbstractModel model)
        {
            if (model == null || model.Id == null) return "";
            return model.Id.Category + "." + model.Id.Entry;
        }

        public const string ShopRemovalKey = "SHOP:CARD_REMOVAL";
        public const string BridgePoolKey = "CARDMOD:BRIDGE_POOL";
        public static string EventOptionKey(string textKey) { return "EVENTOPT:" + (textKey ?? ""); }
        public static string RestKey(string optionId) { return "REST:" + (optionId ?? ""); }
        public static string AltKey(string optionId) { return "ALT:" + (optionId ?? "").ToUpperInvariant(); }
        public static string RewardKey(string typeName) { return "REWARD:" + (typeName ?? ""); }
        public static string MapNodeKey(string pointTypeName) { return "MAPNODE:" + (pointTypeName ?? ""); }

        public void ResetTelemetry()
        {
            Interlocked.Exchange(ref _totalLookups, 0);
            Interlocked.Exchange(ref _unkLookups, 0);
            _oovCounts.Clear();
        }

        public void GetOovStats(out long totalLookups, out long unkLookups, out List<KeyValuePair<string, int>> topUnknowns)
        {
            totalLookups = Interlocked.Read(ref _totalLookups);
            unkLookups = Interlocked.Read(ref _unkLookups);
            topUnknowns = new List<KeyValuePair<string, int>>(_oovCounts);
            topUnknowns.Sort(delegate(KeyValuePair<string, int> a, KeyValuePair<string, int> b)
            {
                int cmp = b.Value.CompareTo(a.Value);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.Key, b.Key);
            });
        }

        public string FormatOovSummary()
        {
            return FormatOovSummary(null);
        }

        public string FormatOovSummary(string charKey)
        {
            long lookups, unk;
            List<KeyValuePair<string, int>> top;
            GetOovStats(out lookups, out unk, out top);
            double pct = lookups > 0 ? (100.0 * unk / lookups) : 0.0;
            List<string> topParts = new List<string>();
            int limit = Math.Min(8, top.Count);
            for (int i = 0; i < limit; i++)
            {
                topParts.Add(top[i].Key + ":" + top[i].Value.ToString(CultureInfo.InvariantCulture));
            }
            if (!string.IsNullOrEmpty(charKey))
            {
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "[AiTeammate][AlphaDefect] oov_summary char={0} lookups={1} unk={2} ({3:F2}%) top_unk=[{4}]",
                    charKey, lookups, unk, pct, string.Join(", ", topParts.ToArray()));
            }
            return string.Format(
                CultureInfo.InvariantCulture,
                "[AiTeammate][AlphaDefect] oov_summary lookups={0} unk={1} ({2:F2}%) top_unk=[{3}]",
                lookups, unk, pct, string.Join(", ", topParts.ToArray()));
        }
    }

    public sealed class MacroEncodedFrame
    {
        public long[] Header;
        public long[] TokInts;
        public float[] TokFeats;
        public long[] CandInts;
        public float[] CandFeats;
        public int NumTokens;
        public int NumCands;
        public int FrameOovCount;
        public string[] CandidateLabels;
        public int ObsFormat;
        public int TokFeatsStride;
        public int CandFeatsStride;
    }

    /// <summary>
    /// Directive #5.248 Task 2:
    /// Ports the macro-only subset (format 28, in_combat = 0) of Sts2Headless.Observation
    /// (Header, Global, Creature, Deck Cards, Relics, Potions, SelectPrompt, EncounterPool,
    /// CardReward, Treasure/RelicChoice, RestSite, CardSelect UpgradePreview, Event/Ancient)
    /// into standalone C# 5 for live sts2.dll state encoding.
    /// </summary>
    public sealed class AlphaDefectMacroObs
    {
        public const int ObsFormatV28 = 28;
        public const int HeaderInts = 34;
        public const int TokIntsStride = 5;
        public const int TokFeatsStride = 22;
        public const int CandIntsStride = 5;
        public const int CandFeatsStride = 14;

        // DecisionKind enum values matching Sts2Headless/protocol.py
        public const int DecisionCardSelect = 2;
        public const int DecisionCardReward = 3;
        public const int DecisionRewards = 5;
        public const int DecisionEvent = 6;
        public const int DecisionRestSite = 7;
        public const int DecisionShop = 8;
        public const int DecisionTreasure = 9;
        public const int DecisionMap = 11;

        // ActionKind enum values matching Sts2Headless/protocol.py
        public const int ActionSelectCard = 5;
        public const int ActionConfirmSelection = 6;
        public const int ActionPickCardReward = 7;
        public const int ActionCardRewardAlt = 8;
        public const int ActionTakeReward = 10;
        public const int ActionLeave = 11;
        public const int ActionEventOption = 12;
        public const int ActionRestOption = 13;
        public const int ActionBuy = 14;
        public const int ActionMapMove = 15;
        public const int ActionPickRelic = 16;
        public const int ActionSkipRelic = 17;

        // TokenKind enum values
        public const int TokPad = 0;
        public const int TokGlobal = 1;
        public const int TokCreature = 2;
        public const int TokPower = 3;
        public const int TokCard = 4;
        public const int TokRelic = 5;
        public const int TokPotion = 6;
        public const int TokMapNode = 8;
        public const int TokOption = 9;
        public const int TokSelectPrompt = 12;
        public const int TokRouteSummary = 14;
        public const int TokEncounterPool = 16;

        // Zone enum values
        public const int ZoneNone = 0;
        public const int ZoneAlly = 1;
        public const int ZoneDeck = 7;
        public const int ZoneOffer = 8;
        public const int ZoneUpgradePreview = 12;
        public const int ZoneRewardGroup1 = 13;

        private sealed class RefEqComparer : IEqualityComparer<object>
        {
            public static readonly RefEqComparer Instance = new RefEqComparer();
            public new bool Equals(object x, object y) { return object.ReferenceEquals(x, y); }
            public int GetHashCode(object obj) { return RuntimeHelpers.GetHashCode(obj); }
        }

        public sealed class ShopOfferItem
        {
            public object EntryObject; // MerchantEntry or key
            public int Category;       // 1=Card, 2=Relic, 3=Potion, 4=Removal
            public CardModel Card;
            public RelicModel Relic;
            public PotionModel Potion;
            public int Cost;
            public bool IsStocked;
            public string Label;
        }

        private sealed class CandEntry
        {
            public int Kind;
            public object A;
            public object B;
            public string Key;
            public string Label;
            public float F0, F1, F2, F3, F4, F5, F6;
        }

        private sealed class RouteSummaryKey
        {
            public readonly MapPoint Node;
            public RouteSummaryKey(MapPoint node) { Node = node; }
        }

        private static readonly string[] GenericSelectPrompts = new string[]
        {
            "TO_TRANSFORM", "TO_EXHAUST", "TO_REMOVE", "TO_ENCHANT", "TO_DISCARD", "TO_UPGRADE"
        };

        private static readonly FieldInfo RoomsField = typeof(ActModel).GetField("_rooms", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly PropertyInfo WeakCountProp = typeof(ActModel).GetProperty("NumberOfWeakEncounters", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly PropertyInfo AscensionProp = typeof(RunState).GetProperty("AscensionLevel", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly PropertyInfo OddsProp = typeof(RunState).GetProperty("Odds", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly PropertyInfo UnlockStateProp = typeof(RunState).GetProperty("UnlockState", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly PropertyInfo HoverTipsProp = typeof(EventOption).GetProperty("HoverTips", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly PropertyInfo ConveyorGrabsProp = typeof(MegaCrit.Sts2.Core.Models.Events.EndlessConveyor).GetProperty("NumOfGrabs", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly PropertyInfo FuturePotionTypesProp = typeof(MegaCrit.Sts2.Core.Models.Events.TheFutureOfPotions).GetProperty("PotionToCardType", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly MethodInfo FuturePotionRarityMethod = typeof(MegaCrit.Sts2.Core.Models.Events.TheFutureOfPotions).GetMethod("GetCardRarity", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly PropertyInfo BridgeCurrentProp = typeof(MegaCrit.Sts2.Core.Models.Events.SlipperyBridge).GetProperty("CurrentCard", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly PropertyInfo BridgeSkippedProp = typeof(MegaCrit.Sts2.Core.Models.Events.SlipperyBridge).GetProperty("SkippedCards", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly object _reflLock = new object();
        private static readonly Dictionary<Type, FieldInfo[]> _combatFlags = new Dictionary<Type, FieldInfo[]>();
        private static readonly Dictionary<Type, FieldInfo[]> _turnFlags = new Dictionary<Type, FieldInfo[]>();

        private readonly AlphaDefectVocab _vocab;
        private readonly int _obsFormat;
        private readonly int _tokFeatsStride;
        private readonly int _candFeatsStride;
        private readonly Dictionary<object, int> _index = new Dictionary<object, int>(128, RefEqComparer.Instance);
        private readonly long[] _header = new long[HeaderInts];
        private readonly List<long> _ti = new List<long>(128 * TokIntsStride);
        private readonly List<float> _tf;
        private readonly List<long> _ci = new List<long>(16 * CandIntsStride);
        private readonly List<float> _cf;
        private readonly List<string> _labels = new List<string>();
        private readonly float[] _f = new float[20];
        private readonly float[] _x = new float[2];
        private int _frameOov;
        private EventModel _activeEvent;
        private HashSet<CardModel> _bridgePoolCards;
        private readonly Dictionary<MapPoint, int> _route = new Dictionary<MapPoint, int>();

        private AlphaDefectMacroObs(AlphaDefectVocab vocab, int obsFormat)
        {
            _vocab = vocab;
            _obsFormat = obsFormat > 0 ? obsFormat : ObsFormatV28;
            _tokFeatsStride = _obsFormat >= 27 ? 22 : 20;
            _candFeatsStride = _obsFormat >= 26 ? 14 : 12;
            _tf = new List<float>(128 * _tokFeatsStride);
            _cf = new List<float>(16 * _candFeatsStride);
        }

        // ================================================================ Public Frame Builders

        public static MacroEncodedFrame BuildCardRewardFrame(
            Player player,
            RunState runState,
            IReadOnlyList<CardModel> offeredCards,
            IReadOnlyList<string> altOptionIds,
            AlphaDefectVocab vocab,
            IReadOnlyList<Reward> unclaimedOtherRewards,
            CardReward activeReward,
            int obsFormat = ObsFormatV28)
        {
            AlphaDefectMacroObs obs = new AlphaDefectMacroObs(vocab, obsFormat);
            List<CandEntry> cands = new List<CandEntry>();
            if (offeredCards != null)
            {
                for (int i = 0; i < offeredCards.Count; i++)
                {
                    CardModel c = offeredCards[i];
                    if (c == null) continue;
                    CandEntry ch = new CandEntry();
                    ch.Kind = ActionPickCardReward;
                    ch.A = c;
                    ch.Label = "pick:" + (c.Id != null ? c.Id.Entry : "?");
                    cands.Add(ch);
                }
            }
            if (altOptionIds != null && altOptionIds.Count > 0)
            {
                for (int i = 0; i < altOptionIds.Count; i++)
                {
                    string alt = altOptionIds[i];
                    if (string.IsNullOrEmpty(alt)) continue;
                    CandEntry ch = new CandEntry();
                    ch.Kind = ActionCardRewardAlt;
                    ch.Key = AlphaDefectVocab.AltKey(alt);
                    ch.Label = alt;
                    cands.Add(ch);
                }
            }
            else
            {
                CandEntry skipCh = new CandEntry();
                skipCh.Kind = ActionCardRewardAlt;
                skipCh.Key = AlphaDefectVocab.AltKey("SKIP");
                skipCh.Label = "SKIP";
                cands.Add(skipCh);
            }

            int unclaimedCardRewardCount = 0;
            if (unclaimedOtherRewards != null)
            {
                for (int i = 0; i < unclaimedOtherRewards.Count; i++)
                {
                    if (unclaimedOtherRewards[i] is CardReward && !object.ReferenceEquals(unclaimedOtherRewards[i], activeReward))
                    {
                        unclaimedCardRewardCount++;
                    }
                }
            }

            obs.EncodeMacro(
                runState, player, DecisionCardReward, 0, cands,
                delegate
                {
                    if (unclaimedOtherRewards != null)
                    {
                        obs.AddShownRewards(unclaimedOtherRewards, activeReward);
                    }
                },
                null,
                unclaimedCardRewardCount);
            return obs.ToFrame();
        }

        public static MacroEncodedFrame BuildRelicChoiceFrame(
            Player player,
            RunState runState,
            IReadOnlyList<RelicModel> relics,
            bool includeSkip,
            AlphaDefectVocab vocab,
            int obsFormat = ObsFormatV28)
        {
            AlphaDefectMacroObs obs = new AlphaDefectMacroObs(vocab, obsFormat);
            List<CandEntry> cands = new List<CandEntry>();
            if (relics != null)
            {
                for (int i = 0; i < relics.Count; i++)
                {
                    RelicModel r = relics[i];
                    if (r == null) continue;
                    CandEntry ch = new CandEntry();
                    ch.Kind = ActionPickRelic;
                    ch.A = r;
                    ch.Label = "relic:" + (r.Id != null ? r.Id.Entry : "?");
                    cands.Add(ch);
                }
            }
            if (includeSkip)
            {
                CandEntry skipCh = new CandEntry();
                skipCh.Kind = ActionSkipRelic;
                skipCh.Label = "SKIP";
                cands.Add(skipCh);
            }
            obs.EncodeMacro(runState, player, DecisionTreasure, 0, cands, null, null, 0);
            return obs.ToFrame();
        }

        public static MacroEncodedFrame BuildAncientEventFrame(
            Player player,
            RunState runState,
            EventModel ev,
            IReadOnlyList<EventOption> options,
            AlphaDefectVocab vocab,
            int obsFormat = ObsFormatV28)
        {
            return BuildEventFrame(player, runState, ev, options, vocab, obsFormat);
        }

        public static MacroEncodedFrame BuildEventFrame(
            Player player,
            RunState runState,
            EventModel ev,
            IReadOnlyList<EventOption> options,
            AlphaDefectVocab vocab,
            int obsFormat = ObsFormatV28)
        {
            AlphaDefectMacroObs obs = new AlphaDefectMacroObs(vocab, obsFormat);
            List<CandEntry> cands = new List<CandEntry>();
            List<EventOption> lockedOpts = new List<EventOption>();
            if (options != null)
            {
                for (int i = 0; i < options.Count; i++)
                {
                    EventOption opt = options[i];
                    if (opt == null) continue;
                    if (string.Equals(opt.TextKey, "TRIAL.pages.REJECT.options.DOUBLE_DOWN", StringComparison.Ordinal)) continue;
                    if (opt.IsLocked)
                    {
                        lockedOpts.Add(opt);
                        continue;
                    }
                    CandEntry ch = new CandEntry();
                    ch.Kind = ActionEventOption;
                    ch.A = opt;
                    ch.B = ExtractHoverObject(opt);
                    ch.Label = opt.TextKey ?? ("opt_" + i);
                    cands.Add(ch);
                }
            }
            obs.EncodeMacro(
                runState, player, DecisionEvent, 0, cands,
                delegate
                {
                    for (int li = 0; li < lockedOpts.Count; li++)
                    {
                        EventOption lo = lockedOpts[li];
                        if (!obs._index.ContainsKey(lo))
                        {
                            obs.AddEventOption(lo, player, runState, ev);
                        }
                    }
                },
                ev,
                0);
            return obs.ToFrame();
        }

        public static MacroEncodedFrame BuildShopFrame(
            Player player,
            RunState runState,
            IReadOnlyList<ShopOfferItem> offers,
            AlphaDefectVocab vocab,
            int obsFormat = ObsFormatV28)
        {
            AlphaDefectMacroObs obs = new AlphaDefectMacroObs(vocab, obsFormat);
            List<CandEntry> cands = new List<CandEntry>();
            List<ShopOfferItem> lockedOffers = new List<ShopOfferItem>();

            int gold = player != null ? player.Gold : 0;
            bool hasOpenPotionSlot = player != null && player.HasOpenPotionSlots;
            bool ownsMemberCard = false;
            if (player != null && player.Relics != null)
            {
                for (int i = 0; i < player.Relics.Count; i++)
                {
                    RelicModel rm = player.Relics[i];
                    if (rm != null && rm.Id != null && rm.Id.Entry == "MEMBERSHIP_CARD")
                    {
                        ownsMemberCard = true;
                        break;
                    }
                }
            }

            bool memberOffer = false;
            if (!ownsMemberCard && offers != null)
            {
                for (int i = 0; i < offers.Count; i++)
                {
                    ShopOfferItem it = offers[i];
                    if (it != null && it.IsStocked && it.Category == 2 && it.Relic != null && it.Relic.Id != null && it.Relic.Id.Entry == "MEMBERSHIP_CARD")
                    {
                        memberOffer = true;
                        break;
                    }
                }
            }

            if (offers != null)
            {
                for (int i = 0; i < offers.Count; i++)
                {
                    ShopOfferItem it = offers[i];
                    if (it == null || !it.IsStocked) continue;

                    bool slotOk = it.Category != 3 || hasOpenPotionSlot;
                    bool goldOk = it.Cost <= gold;
                    if (goldOk && slotOk)
                    {
                        bool isMemberCard = it.Category == 2 && it.Relic != null && it.Relic.Id != null && it.Relic.Id.Entry == "MEMBERSHIP_CARD";
                        float discPrice = (memberOffer && !isMemberCard) ? (float)Math.Floor(it.Cost * 0.5) : (float)it.Cost;
                        object targetObj = null;
                        if (it.Category == 1) targetObj = it.Card;
                        else if (it.Category == 2) targetObj = it.Relic;
                        else if (it.Category == 3) targetObj = it.Potion;
                        else targetObj = it.EntryObject ?? (object)it;

                        if (targetObj == null) continue;

                        CandEntry ch = new CandEntry();
                        ch.Kind = ActionBuy;
                        ch.A = targetObj;
                        ch.Label = !string.IsNullOrEmpty(it.Label) ? it.Label : ("shop_" + i);
                        ch.F0 = it.Cost;
                        ch.F1 = it.Category;
                        ch.F4 = discPrice;
                        ch.F5 = isMemberCard ? 1f : 0f;
                        ch.F6 = memberOffer ? 1f : 0f;
                        cands.Add(ch);
                    }
                    else if (!goldOk)
                    {
                        lockedOffers.Add(it);
                    }
                }
            }

            CandEntry leave = new CandEntry();
            leave.Kind = ActionLeave;
            leave.Label = "LEAVE";
            cands.Add(leave);

            obs.EncodeMacro(
                runState, player, DecisionShop, 0, cands,
                delegate
                {
                    for (int li = 0; li < lockedOffers.Count; li++)
                    {
                        ShopOfferItem lo = lockedOffers[li];
                        int vocabId = 0;
                        if (lo.Category == 1 && lo.Card != null) vocabId = obs._vocab.IdModel(lo.Card, ref obs._frameOov);
                        else if (lo.Category == 2 && lo.Relic != null) vocabId = obs._vocab.IdModel(lo.Relic, ref obs._frameOov);
                        else if (lo.Category == 3 && lo.Potion != null) vocabId = obs._vocab.IdModel(lo.Potion, ref obs._frameOov);
                        else if (lo.Category == 4) vocabId = obs._vocab.Id(AlphaDefectVocab.ShopRemovalKey, ref obs._frameOov);
                        obs.BeginToken();
                        obs._f[0] = lo.Cost;
                        obs._f[1] = Math.Max(0, lo.Cost - gold);
                        obs._f[2] = lo.Category;
                        obs._f[17] = 1f;
                        obs.Emit(null, TokPower, vocabId, ZoneOffer, 0, 0);
                    }
                },
                null,
                0);
            return obs.ToFrame();
        }

        public static MacroEncodedFrame BuildMapRouteFrame(
            Player player,
            RunState runState,
            IReadOnlyList<MapPoint> travelableNodes,
            AlphaDefectVocab vocab,
            int obsFormat = ObsFormatV28)
        {
            AlphaDefectMacroObs obs = new AlphaDefectMacroObs(vocab, obsFormat);
            List<CandEntry> cands = new List<CandEntry>();
            List<MapPoint> nodes = travelableNodes != null ? new List<MapPoint>(travelableNodes) : TravelableNodes(runState);
            for (int i = 0; i < nodes.Count; i++)
            {
                MapPoint mp = nodes[i];
                if (mp == null) continue;
                CandEntry ch = new CandEntry();
                ch.Kind = ActionMapMove;
                ch.A = mp;
                ch.B = new RouteSummaryKey(mp);
                ch.Label = string.Format(CultureInfo.InvariantCulture, "map:{0}({1},{2})", mp.PointType, mp.coord.col, mp.coord.row);
                cands.Add(ch);
            }
            obs.EncodeMacro(
                runState, player, DecisionMap, 0, cands,
                delegate
                {
                    obs.AddMap(runState, nodes);
                },
                null,
                0);
            return obs.ToFrame();
        }

        public static MacroEncodedFrame BuildRestSiteFrame(
            Player player,
            RunState runState,
            IReadOnlyList<RestSiteOption> options,
            bool restChosenAlready,
            AlphaDefectVocab vocab,
            int obsFormat = ObsFormatV28)
        {
            AlphaDefectMacroObs obs = new AlphaDefectMacroObs(vocab, obsFormat);
            List<CandEntry> cands = new List<CandEntry>();
            if (options != null)
            {
                bool canSmith = false;
                for (int i = 0; i < options.Count; i++)
                {
                    if (options[i] is SmithRestSiteOption && options[i].IsEnabled) { canSmith = true; break; }
                }
                int healActual, healNominal, healExtra;
                ComputeRestHealInfo(player, out healActual, out healNominal, out healExtra);
                bool vocabHasRestore = vocab != null && vocab.ContainsKey("REST:RESTORE");

                for (int i = 0; i < options.Count; i++)
                {
                    RestSiteOption ro = options[i];
                    if (ro == null || !ro.IsEnabled) continue;
                    if (ro is MendRestSiteOption || string.Equals(ro.OptionId, "MEND", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!vocabHasRestore && (ro is RestoreRestSiteOption || string.Equals(ro.OptionId, "RESTORE", StringComparison.OrdinalIgnoreCase))) continue;
                    if (ro is HealRestSiteOption && canSmith && healActual == 0 && healExtra == 0) continue;
                    CandEntry ch = new CandEntry();
                    ch.Kind = ActionRestOption;
                    ch.A = ro;
                    ch.Label = ro.OptionId ?? ("rest_" + i);
                    cands.Add(ch);
                }
            }
            if (restChosenAlready)
            {
                CandEntry leave = new CandEntry();
                leave.Kind = ActionLeave;
                leave.Label = "LEAVE";
                cands.Add(leave);
            }
            obs.EncodeMacro(runState, player, DecisionRestSite, 0, cands, null, null, 0);
            return obs.ToFrame();
        }

        public static MacroEncodedFrame BuildCardSelectUpgradeFrame(
            Player player,
            RunState runState,
            IReadOnlyList<CardModel> options,
            int minSelect,
            int maxSelect,
            bool cancelable,
            IReadOnlyList<int> selectedIndices,
            AlphaDefectVocab vocab,
            int obsFormat = ObsFormatV28)
        {
            return BuildCardSelectDeckFrame(player, runState, options, 5 /* TO_UPGRADE */, minSelect, maxSelect, cancelable, selectedIndices, vocab, obsFormat);
        }

        public static MacroEncodedFrame BuildCardSelectRemovalFrame(
            Player player,
            RunState runState,
            IReadOnlyList<CardModel> options,
            int minSelect,
            int maxSelect,
            bool cancelable,
            IReadOnlyList<int> selectedIndices,
            AlphaDefectVocab vocab,
            int obsFormat = ObsFormatV28)
        {
            return BuildCardSelectDeckFrame(player, runState, options, 2 /* TO_REMOVE */, minSelect, maxSelect, cancelable, selectedIndices, vocab, obsFormat);
        }

        public static MacroEncodedFrame BuildCardSelectDeckFrame(
            Player player,
            RunState runState,
            IReadOnlyList<CardModel> options,
            int promptIndex,
            int minSelect,
            int maxSelect,
            bool cancelable,
            IReadOnlyList<int> selectedIndices,
            AlphaDefectVocab vocab,
            int obsFormat = ObsFormatV28)
        {
            AlphaDefectMacroObs obs = new AlphaDefectMacroObs(vocab, obsFormat);
            HashSet<int> selectedSet = new HashSet<int>();
            if (selectedIndices != null)
            {
                for (int i = 0; i < selectedIndices.Count; i++) selectedSet.Add(selectedIndices[i]);
            }

            string prefix = (promptIndex >= 0 && promptIndex < GenericSelectPrompts.Length) ? GenericSelectPrompts[promptIndex] : "SELECT";
            List<CandEntry> cands = new List<CandEntry>();
            if (options != null)
            {
                for (int i = 0; i < options.Count; i++)
                {
                    if (selectedSet.Contains(i)) continue;
                    CardModel c = options[i];
                    if (c == null) continue;
                    CandEntry ch = new CandEntry();
                    ch.Kind = ActionSelectCard;
                    ch.A = c;
                    ch.B = promptIndex == 5 ? CreateUpgradedPreviewCopy(c) : null;
                    ch.Label = prefix + ":" + (c.Id != null ? c.Id.Entry : "?");
                    cands.Add(ch);
                }
            }
            int selCount = selectedIndices != null ? selectedIndices.Count : 0;
            if (selCount >= minSelect && maxSelect > 1)
            {
                CandEntry conf = new CandEntry();
                conf.Kind = ActionConfirmSelection;
                conf.Label = "CONFIRM";
                cands.Add(conf);
            }
            int optCount = options != null ? options.Count : 0;
            obs.EncodeMacro(
                runState, player, DecisionCardSelect, selCount, cands,
                delegate
                {
                    obs.AddSelectPrompt(promptIndex, minSelect, maxSelect, selCount, cancelable, optCount, true);
                },
                null,
                0);
            return obs.ToFrame();
        }

        // ================================================================ Core Encoding

        private void EncodeMacro(
            RunState s,
            Player me,
            int decisionKind,
            int selectedCount,
            List<CandEntry> cands,
            Action emitContextTokens,
            EventModel activeEvent,
            int unclaimedCardRewards)
        {
            _activeEvent = activeEvent;
            _bridgePoolCards = ComputeBridgePool(me, activeEvent);
            AddGlobal(s, me, decisionKind, selectedCount);
            AddOutOfCombat(me);

            if (me != null && me.Relics != null)
            {
                for (int i = 0; i < me.Relics.Count; i++)
                {
                    if (me.Relics[i] != null) AddRelic(me.Relics[i], me, ZoneAlly);
                }
            }
            if (me != null && me.PotionSlots != null)
            {
                for (int i = 0; i < me.PotionSlots.Count; i++)
                {
                    if (me.PotionSlots[i] != null) AddPotion(me.PotionSlots[i], ZoneAlly, i, 0f);
                }
            }

            if (emitContextTokens != null) emitContextTokens();

            // Choices & Zone.UpgradePreview / Zone.Offer emissions matching Candidates.cs
            for (int i = 0; i < cands.Count; i++)
            {
                CandEntry ch = cands[i];
                if (ch.Kind == ActionSelectCard && ch.B != null)
                {
                    CardModel up = ch.B as CardModel;
                    if (up != null && !_index.ContainsKey(up))
                    {
                        AddCard(up, ZoneUpgradePreview);
                    }
                }
                int a = RefObj(ch.A, me, s, activeEvent);
                int b = RefObj(ch.B, me, s, activeEvent);
                int keyVocab = ch.Key != null ? _vocab.Id(ch.Key, ref _frameOov) : 0;
                _ci.Add(ch.Kind);
                _ci.Add(a);
                _ci.Add(b);
                _ci.Add(keyVocab);
                _ci.Add(0);

                _cf.Add(ch.F0); _cf.Add(ch.F1); _cf.Add(ch.F2); _cf.Add(ch.F3);
                _cf.Add(ch.F4); _cf.Add(ch.F5); _cf.Add(ch.F6); _cf.Add(0f);
                // 8..11 Combat survival = 0; 12..13 Combat energy/draw = 0 (v26+)
                int padCount = _candFeatsStride - 8;
                for (int pad = 0; pad < padCount; pad++) _cf.Add(0f);
                _labels.Add(ch.Label ?? "");
            }

            if (decisionKind != DecisionMap && s != null && s.Map != null)
            {
                AddRoutesAhead(s);
            }
            if (s != null) AddEncounterPool(s);
            FillHeader(s, me, decisionKind, unclaimedCardRewards);
        }

        public static float SanitizeFeature(float v, float min, float max)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return 0f;
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }

        private void BeginToken()
        {
            Array.Clear(_f, 0, _f.Length);
            Array.Clear(_x, 0, _x.Length);
        }

        private int Emit(object key, int kind, int vocabId, int zone, int owner, int aux)
        {
            int idx = _ti.Count / TokIntsStride;
            _ti.Add(kind);
            _ti.Add(vocabId);
            _ti.Add(zone);
            _ti.Add(owner);
            _ti.Add(aux);
            for (int i = 0; i < _f.Length; i++) _tf.Add(_f[i]);
            if (_tokFeatsStride >= 22)
            {
                _tf.Add(_x[0]);
                _tf.Add(_x[1]);
            }
            if (key != null) _index[key] = idx;
            return idx;
        }

        private void AddGlobal(RunState s, Player me, int decisionKind, int selected)
        {
            BeginToken();
            _f[0] = s != null ? s.CurrentActIndex : 0;
            _f[1] = s != null ? s.TotalFloor : 0;
            int ascLevel = 0;
            try
            {
                if (s != null && AscensionProp != null)
                {
                    object ascObj = AscensionProp.GetValue(s, null);
                    if (ascObj != null) ascLevel = Convert.ToInt32(ascObj);
                }
            }
            catch { }
            _f[2] = ascLevel;
            _f[3] = SanitizeFeature(me != null ? me.Gold : 0, 0f, 99999f);
            _f[4] = SanitizeFeature((me != null && me.Creature != null) ? me.Creature.CurrentHp : 0, 0f, 9999f);
            _f[5] = SanitizeFeature((me != null && me.Creature != null) ? me.Creature.MaxHp : 0, 0f, 9999f);
            // _f[6..10] = 0 out of combat
            _f[11] = (me != null && me.PotionSlots != null) ? me.PotionSlots.Count : 0;
            _f[12] = (me != null && me.Deck != null && me.Deck.Cards != null) ? me.Deck.Cards.Count : 0;
            _f[13] = 0f; // inCombat = 0
            try
            {
                _f[14] = (s != null && s.CurrentRoom != null) ? (float)(int)s.CurrentRoom.RoomType : 0f;
            }
            catch { _f[14] = 0f; }
            _f[15] = selected;
            try
            {
                if (s != null && OddsProp != null)
                {
                    object oddsObj = OddsProp.GetValue(s, null);
                    if (oddsObj != null)
                    {
                        PropertyInfo pUnk = oddsObj.GetType().GetProperty("UnknownMapPoint", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        object uo = pUnk != null ? pUnk.GetValue(oddsObj, null) : null;
                        if (uo != null)
                        {
                            PropertyInfo pMon = uo.GetType().GetProperty("MonsterOdds", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                            PropertyInfo pTr = uo.GetType().GetProperty("TreasureOdds", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                            PropertyInfo pSh = uo.GetType().GetProperty("ShopOdds", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                            if (pMon != null) _f[16] = Math.Max(0f, Convert.ToSingle(pMon.GetValue(uo, null)));
                            if (pTr != null) _f[17] = Math.Max(0f, Convert.ToSingle(pTr.GetValue(uo, null)));
                            if (pSh != null) _f[18] = Math.Max(0f, Convert.ToSingle(pSh.GetValue(uo, null)));
                        }
                    }
                }
                if (me != null && me.PlayerOdds != null && me.PlayerOdds.PotionReward != null)
                {
                    _f[19] = Convert.ToSingle(me.PlayerOdds.PotionReward.CurrentValue);
                }
            }
            catch { }

            int charId = (me != null && me.Character != null) ? _vocab.IdModel(me.Character, ref _frameOov) : 0;
            int actId = 0;
            try
            {
                if (s != null && s.Act != null) actId = _vocab.IdModel(s.Act, ref _frameOov);
            }
            catch { actId = 0; }
            Emit(null, TokGlobal, charId, ZoneNone, -1, actId);
        }

        private void AddOutOfCombat(Player me)
        {
            if (me == null) return;
            BeginToken();
            _f[0] = SanitizeFeature(me.Creature != null ? me.Creature.CurrentHp : 0, 0f, 9999f);
            _f[1] = SanitizeFeature(me.Creature != null ? me.Creature.MaxHp : 0, 0f, 9999f);
            _f[3] = 1f;
            _f[5] = 1f;
            int charId = me.Character != null ? _vocab.IdModel(me.Character, ref _frameOov) : 0;
            Emit(me.Creature, TokCreature, charId, ZoneAlly, -1, 0);

            if (me.Deck != null && me.Deck.Cards != null)
            {
                for (int i = 0; i < me.Deck.Cards.Count; i++)
                {
                    CardModel c = me.Deck.Cards[i];
                    if (c != null) AddCard(c, ZoneDeck);
                }
            }
        }

        private void AddCard(CardModel c, int zone)
        {
            BeginToken();
            try
            {
                if (c.EnergyCost != null)
                {
                    _f[0] = SanitizeFeature(c.EnergyCost.CostsX ? 0f : (float)c.EnergyCost.GetWithModifiers(CostModifiers.Local), -1f, 15f);
                    _f[1] = c.EnergyCost.CostsX ? 1f : 0f;
                }
            }
            catch { }
            try
            {
                _f[2] = SanitizeFeature(c.CurrentStarCost, 0f, 15f);
                if (c.HasStarCostX) { _f[1] = 2f; _f[2] = 0f; }
            }
            catch { }
            _f[3] = SanitizeFeature(c.CurrentUpgradeLevel, 0f, 99f);
            _f[4] = 0f; // not in hand

            int other = 0;
            if (c.DynamicVars != null)
            {
                bool[] passes = new bool[] { true, false };
                for (int p = 0; p < 2; p++)
                {
                    bool pass = passes[p];
                    foreach (KeyValuePair<string, DynamicVar> kv in c.DynamicVars)
                    {
                        string name = kv.Key;
                        DynamicVar v = kv.Value;
                        if (v == null) continue;
                        if (name == "Damage" || name == "CalculatedDamage" || name == "OstyDamage")
                        {
                            if (pass) _f[5] = SanitizeFeature((float)v.BaseValue, 0f, 999f);
                        }
                        else if (name == "Block" || name == "CalculatedBlock")
                        {
                            if (pass) _f[6] = SanitizeFeature((float)v.BaseValue, 0f, 999f);
                        }
                        else if (name == "CalculationBase" || name == "CalculationExtra")
                        {
                        }
                        else if (name != null && name.StartsWith("Calculated", StringComparison.Ordinal) == pass && other < 2)
                        {
                            _f[7 + other++] = SanitizeFeature((float)v.BaseValue, -999f, 999f);
                        }
                    }
                }
            }

            MegaCrit.Sts2.Core.Models.Cards.MadScience ms = c as MegaCrit.Sts2.Core.Models.Cards.MadScience;
            if (ms != null)
            {
                if (ms.TinkerTimeType != CardType.Attack) _f[5] = 0f;
                if (ms.TinkerTimeType != CardType.Skill) _f[6] = 0f;
                float ta, tb;
                GetTinkerValues(ms, out ta, out tb);
                _f[7] = ta;
                _f[8] = tb;
            }

            IReadOnlySet<CardKeyword> kw = null;
            try { kw = c.GetKeywordsWithSources(KeywordSources.Local); }
            catch { }
            bool hasEthereal = kw != null && kw.Contains(CardKeyword.Ethereal);
            bool hasRetain = kw != null && kw.Contains(CardKeyword.Retain);
            bool hasExhaust = kw != null && kw.Contains(CardKeyword.Exhaust);
            bool hasUnplayable = kw != null && kw.Contains(CardKeyword.Unplayable);
            bool hasInnate = kw != null && kw.Contains(CardKeyword.Innate);
            bool hasSly = kw != null && kw.Contains(CardKeyword.Sly);
            bool hasEternal = kw != null && kw.Contains(CardKeyword.Eternal);

            bool retain1 = false;
            bool sly1 = false;
            try
            {
                retain1 = !hasRetain && c.ShouldRetainThisTurn;
                sly1 = !hasSly && c.IsSlyThisTurn;
            }
            catch { }

            _f[9] = hasEthereal ? 1f : 0f;
            _f[10] = (hasRetain || retain1) ? 1f : 0f;
            _f[11] = hasExhaust ? 1f : 0f;
            _f[12] = hasUnplayable ? 1f : 0f;
            _f[13] = c.Enchantment != null ? c.Enchantment.Amount : 0f;
            _f[14] = c.Affliction != null ? c.Affliction.Amount : 0f;
            _f[15] = hasInnate ? 1f : 0f;
            _f[16] = _f[5];
            _f[17] = _f[6];
            if (ms != null)
            {
                if (ms.TinkerTimeType != CardType.Attack) _f[16] = 0f;
                if (ms.TinkerTimeType != CardType.Skill) _f[17] = 0f;
            }
            _f[18] = (hasSly || sly1) ? 1f : 0f;
            _f[19] = hasEternal ? 1f : 0f;

            if (c.Enchantment != null)
            {
                try
                {
                    if (_f[16] > 0f)
                    {
                        decimal d16 = (decimal)_f[16];
                        _f[16] = (float)((d16 + c.Enchantment.EnchantDamageAdditive(d16, ValueProp.Move)) * c.Enchantment.EnchantDamageMultiplicative(d16, ValueProp.Move));
                    }
                    if (_f[17] > 0f)
                    {
                        decimal d17 = (decimal)_f[17];
                        _f[17] = (float)((d17 + c.Enchantment.EnchantBlockAdditive(d17)) * c.Enchantment.EnchantBlockMultiplicative(d17));
                    }
                }
                catch { }
            }

            int cardId = _vocab.IdModel(c, ref _frameOov);
            int enchId = c.Enchantment != null ? _vocab.IdModel(c.Enchantment, ref _frameOov) : 0;
            int cardTok = Emit(c, TokCard, cardId, zone, -1, enchId);

            if (c.Affliction != null)
            {
                BeginToken();
                _f[0] = c.Affliction.Amount;
                _f[1] = 1f;
                Emit(null, TokPower, _vocab.IdModel(c.Affliction, ref _frameOov), zone, cardTok, 0);
            }
            if (c.Enchantment != null && c.Enchantment.Status == EnchantmentStatus.Disabled)
            {
                BeginToken();
                _f[0] = c.Enchantment.Amount;
                _f[3] = 1f;
                Emit(null, TokPower, _vocab.IdModel(c.Enchantment, ref _frameOov), zone, cardTok, 0);
            }
            int replay = 0;
            try { replay = c.GetEnchantedReplayCount(); }
            catch { }
            if (replay > 0)
            {
                BeginToken();
                _f[0] = replay;
                Emit(null, TokPower, _vocab.Id("CARDMOD:REPLAY", ref _frameOov), zone, cardTok, 0);
            }
            if (_bridgePoolCards != null && zone == ZoneDeck && _bridgePoolCards.Contains(c))
            {
                BeginToken();
                Emit(null, TokPower, _vocab.Id(AlphaDefectVocab.BridgePoolKey, ref _frameOov), zone, cardTok, 0);
            }
            if (ms != null)
            {
                BeginToken();
                Emit(null, TokPower, _vocab.Id("TINKER:TYPE." + ms.TinkerTimeType.ToString().ToUpperInvariant(), ref _frameOov), zone, cardTok, 0);
                if (ms.TinkerTimeRider != MegaCrit.Sts2.Core.Models.Events.TinkerTime.RiderEffect.None)
                {
                    float ta, tb;
                    GetTinkerValues(ms, out ta, out tb);
                    BeginToken();
                    _f[0] = ta;
                    Emit(null, TokPower, _vocab.Id("TINKER:RIDER." + ms.TinkerTimeRider.ToString().ToUpperInvariant(), ref _frameOov), zone, cardTok, 0);
                }
            }
        }

        private static void GetTinkerValues(MegaCrit.Sts2.Core.Models.Cards.MadScience ms, out float a, out float b)
        {
            a = 0f;
            b = 0f;
            try
            {
                switch (ms.TinkerTimeRider)
                {
                    case MegaCrit.Sts2.Core.Models.Events.TinkerTime.RiderEffect.Sapping:
                        a = SafeVar(ms, "SappingWeak"); b = SafeVar(ms, "SappingVulnerable"); break;
                    case MegaCrit.Sts2.Core.Models.Events.TinkerTime.RiderEffect.Violence:
                        a = SafeVar(ms, "ViolenceHits"); break;
                    case MegaCrit.Sts2.Core.Models.Events.TinkerTime.RiderEffect.Choking:
                        a = SafeVar(ms, "ChokingDamage"); break;
                    case MegaCrit.Sts2.Core.Models.Events.TinkerTime.RiderEffect.Energized:
                        a = SafeVar(ms, "EnergizedEnergy"); break;
                    case MegaCrit.Sts2.Core.Models.Events.TinkerTime.RiderEffect.Wisdom:
                        a = SafeVar(ms, "WisdomCards"); break;
                    case MegaCrit.Sts2.Core.Models.Events.TinkerTime.RiderEffect.Chaos:
                        a = 1f; break;
                    case MegaCrit.Sts2.Core.Models.Events.TinkerTime.RiderEffect.Expertise:
                        a = SafeVar(ms, "ExpertiseStrength"); b = SafeVar(ms, "ExpertiseDexterity"); break;
                    case MegaCrit.Sts2.Core.Models.Events.TinkerTime.RiderEffect.Curious:
                        a = SafeVar(ms, "CuriousReduction"); break;
                    case MegaCrit.Sts2.Core.Models.Events.TinkerTime.RiderEffect.Improvement:
                        a = 1f; break;
                }
            }
            catch { }
        }

        private static float SafeVar(CardModel c, string k)
        {
            try
            {
                DynamicVar dv;
                return (c.DynamicVars != null && c.DynamicVars.TryGetValue(k, out dv) && dv != null) ? (float)dv.BaseValue : 0f;
            }
            catch { return 0f; }
        }

        private void AddRelic(RelicModel r, Player me, int zone)
        {
            BeginToken();
            try
            {
                _f[0] = SanitizeFeature(r.DisplayAmount, -99f, 999f);
                _f[1] = r.ShowCounter ? 1f : 0f;
                _f[2] = r.IsUsedUp ? 1f : 0f;
            }
            catch { }
            try
            {
                _f[3] = r.IsWax ? 1f : 0f;
                _f[4] = (r.IsMelted || r.Status == RelicStatus.Disabled) ? 1f : 0f;
                _f[5] = r.Status == RelicStatus.Active ? 1f : 0f;
                _f[6] = HasTrueBoolSuffixFlag(r, _combatFlags, "ThisCombat") ? 1f : 0f;
                if (r.IsWax && !r.IsMelted && zone == ZoneAlly && r.Owner != null && r.Owner.Relics != null)
                {
                    int before = 0;
                    for (int i = 0; i < r.Owner.Relics.Count; i++)
                    {
                        RelicModel x = r.Owner.Relics[i];
                        if (object.ReferenceEquals(x, r)) break;
                        if (x != null && x.IsWax && !x.IsMelted) before++;
                    }
                    _f[7] = 1 + before;
                }
                _f[8] = HasTrueBoolSuffixFlag(r, _turnFlags, "ThisTurn") ? 1f : 0f;
                if (r.Id != null && string.Equals(r.Id.Entry, "WUPPY", StringComparison.Ordinal))
                {
                    PropertyInfo pMax = r.GetType().GetProperty("MaxHp", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (pMax != null) _f[9] = Convert.ToSingle(pMax.GetValue(r, null));
                }
            }
            catch { }
            Emit(r, TokRelic, _vocab.IdModel(r, ref _frameOov), zone, -1, 0);
        }

        private static bool HasTrueBoolSuffixFlag(RelicModel r, Dictionary<Type, FieldInfo[]> cache, string suffix)
        {
            Type t = r.GetType();
            FieldInfo[] fields;
            lock (_reflLock)
            {
                if (!cache.TryGetValue(t, out fields))
                {
                    FieldInfo[] all = t.GetFields(BindingFlags.Instance | BindingFlags.NonPublic);
                    List<FieldInfo> filtered = new List<FieldInfo>();
                    for (int i = 0; i < all.Length; i++)
                    {
                        if (all[i].FieldType == typeof(bool) && all[i].Name.EndsWith(suffix, StringComparison.Ordinal))
                        {
                            filtered.Add(all[i]);
                        }
                    }
                    fields = filtered.ToArray();
                    cache[t] = fields;
                }
            }
            for (int i = 0; i < fields.Length; i++)
            {
                object val = fields[i].GetValue(r);
                if (val is bool && (bool)val) return true;
            }
            return false;
        }

        private void AddPotion(PotionModel p, int zone, int slot, float price)
        {
            BeginToken();
            _f[0] = slot;
            _f[1] = p.Usage == PotionUsage.AnyTime ? 1f : 0f;
            _f[2] = price;
            Emit(p, TokPotion, _vocab.IdModel(p, ref _frameOov), zone, -1, 0);
        }

        private void AddSelectPrompt(int genericPromptIndex, int min, int max, int selectedCount, bool cancelable, int optionCount, bool fromDeck)
        {
            BeginToken();
            if (genericPromptIndex >= 0 && genericPromptIndex < GenericSelectPrompts.Length)
            {
                _f[genericPromptIndex] = 1f;
            }
            int effMax = Math.Min(max, optionCount);
            _f[7] = Math.Min(min, effMax);
            _f[8] = effMax;
            _f[9] = selectedCount;
            _f[10] = cancelable ? 1f : 0f;
            _f[11] = optionCount;
            if (fromDeck) _f[14] = 1f;
            Emit(null, TokSelectPrompt, 0, ZoneNone, -1, 0);
        }

        private void AddShownRewards(IReadOnlyList<Reward> unclaimedOtherRewards, CardReward activeReward)
        {
            List<CardReward> cardRewards = new List<CardReward>();
            for (int i = 0; i < unclaimedOtherRewards.Count; i++)
            {
                CardReward cr = unclaimedOtherRewards[i] as CardReward;
                if (cr != null) cardRewards.Add(cr);
            }
            for (int i = 0; i < unclaimedOtherRewards.Count; i++)
            {
                Reward r = unclaimedOtherRewards[i];
                if (r == null || object.ReferenceEquals(r, activeReward) || _index.ContainsKey(r)) continue;
                PotionReward pr = r as PotionReward;
                if (pr != null && pr.Potion != null)
                {
                    AddPotion(pr.Potion, ZoneOffer, -1, 0f);
                    _index[pr] = (_ti.Count / TokIntsStride) - 1;
                    continue;
                }
                RelicReward rr = r as RelicReward;
                if (rr != null && rr.Relic != null)
                {
                    AddRelic(rr.Relic, r.Player, ZoneOffer);
                    _index[rr] = (_ti.Count / TokIntsStride) - 1;
                    continue;
                }
                GoldReward gr = r as GoldReward;
                if (gr != null)
                {
                    AddGenericOption(gr, AlphaDefectVocab.RewardKey("GoldReward"), 0, gr.Amount, 0f, ZoneOffer);
                    continue;
                }
                CardReward otherCr = r as CardReward;
                if (otherCr != null)
                {
                    int groupIdx = Math.Max(0, cardRewards.IndexOf(otherCr));
                    int rz = ZoneRewardGroup1 + Math.Min(groupIdx, 2);
                    AddGenericOption(otherCr, AlphaDefectVocab.RewardKey("CardReward"), 0, 0f, 0f, rz);
                    foreach (CardModel cm in otherCr.Cards)
                    {
                        if (cm != null && !_index.ContainsKey(cm)) AddCard(cm, rz);
                    }
                    continue;
                }
                AddGenericOption(r, AlphaDefectVocab.RewardKey(r.GetType().Name), 0, 0f, 0f, ZoneOffer);
            }
        }

        private void AddGenericOption(object key, string vocabKey, int aux, float v0, float v1, int zone)
        {
            BeginToken();
            _f[0] = v0;
            _f[1] = v1;
            Emit(key, TokOption, _vocab.Id(vocabKey, ref _frameOov), zone, -1, aux);
        }

        private void AddRestOption(RestSiteOption ro, Player me)
        {
            BeginToken();
            int maxHp = (me != null && me.Creature != null) ? Math.Max(1, me.Creature.MaxHp) : 1;
            if (ro is HealRestSiteOption)
            {
                int actual, nominal, extra;
                ComputeRestHealInfo(me, out actual, out nominal, out extra);
                _f[2] = (float)actual / maxHp;
                _f[3] = (float)nominal / maxHp;
                _f[4] = extra;

                int up = 0;
                if (me != null && me.Relics != null)
                {
                    for (int i = 0; i < me.Relics.Count; i++)
                    {
                        RelicModel r = me.Relics[i];
                        if (r == null || r.Id == null) continue;
                        try
                        {
                            string eid = r.Id.Entry;
                            if (eid == "BLOOD_VIAL" || eid == "FAKE_BLOOD_VIAL" || eid == "BATH_TOWEL")
                            {
                                up += r.DynamicVars.Heal.IntValue;
                            }
                            else if (eid == "PANTOGRAPH" && r.Status == RelicStatus.Active)
                            {
                                up += r.DynamicVars.Heal.IntValue;
                            }
                            else if (eid == "BATH_ROBES" && r.Status == RelicStatus.Active)
                            {
                                up += maxHp;
                            }
                        }
                        catch { }
                    }
                }
                int hp = (me != null && me.Creature != null) ? me.Creature.CurrentHp : 0;
                _f[12] = (float)up / maxHp;
                _f[13] = (float)(Math.Min(hp + actual + up, maxHp) - Math.Min(hp + up, maxHp)) / maxHp;
            }
            else if (ro is SmithRestSiteOption)
            {
                int deckCount = (me != null && me.Deck != null && me.Deck.Cards != null) ? me.Deck.Cards.Count : 0;
                int upCount = 0;
                try { upCount = me != null && me.Deck != null ? me.Deck.UpgradableCardCount : 0; }
                catch
                {
                    if (me != null && me.Deck != null && me.Deck.Cards != null)
                    {
                        for (int i = 0; i < me.Deck.Cards.Count; i++)
                        {
                            CardModel cm = me.Deck.Cards[i];
                            if (cm != null && cm.IsUpgradable && !cm.IsUpgraded) upCount++;
                        }
                    }
                }
                _f[2] = (float)upCount / Math.Max(1, deckCount);
            }
            else if (string.Equals(ro.OptionId, "EVOLVE", StringComparison.OrdinalIgnoreCase) && me != null && me.Deck != null && me.Deck.Cards != null)
            {
                int totalSwoop = 0;
                int upSwoop = 0;
                for (int i = 0; i < me.Deck.Cards.Count; i++)
                {
                    CardModel cm = me.Deck.Cards[i];
                    if (cm != null && cm.Id != null && string.Equals(cm.Id.Entry, "BYRD_SWOOP", StringComparison.Ordinal))
                    {
                        totalSwoop++;
                        if (cm.IsUpgraded) upSwoop++;
                    }
                }
                _f[2] = totalSwoop;
                _f[3] = upSwoop;
            }
            else if (string.Equals(ro.OptionId, "RESTORE", StringComparison.OrdinalIgnoreCase) && me != null && me.Relics != null)
            {
                for (int i = 0; i < me.Relics.Count; i++)
                {
                    RelicModel r = me.Relics[i];
                    if (r != null && r.Id != null && string.Equals(r.Id.Entry, "WUPPY", StringComparison.Ordinal))
                    {
                        try
                        {
                            PropertyInfo pMax = r.GetType().GetProperty("MaxHp", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                            PropertyInfo pCur = r.GetType().GetProperty("CurrentHp", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                            if (pMax != null && pCur != null)
                            {
                                int wMax = Convert.ToInt32(pMax.GetValue(r, null));
                                int wCur = Convert.ToInt32(pCur.GetValue(r, null));
                                int miss = Math.Max(0, wMax - wCur);
                                _f[2] = (float)miss / Math.Max(1, wMax);
                                _f[3] = miss;
                            }
                        }
                        catch { }
                        break;
                    }
                }
            }
            Emit(ro, TokOption, _vocab.Id(AlphaDefectVocab.RestKey(ro.OptionId), ref _frameOov), ZoneOffer, -1, 0);
        }

        private void AddEventOption(EventOption ev, Player me, RunState s, EventModel activeEvent)
        {
            BeginToken();
            _f[0] = ev.IsLocked ? 1f : 0f;
            _f[1] = ev.IsProceed ? 1f : 0f;
            try
            {
                if (ev.Description != null && ev.Description.Variables != null)
                {
                    int k = 2;
                    foreach (object v in ev.Description.Variables.Values)
                    {
                        if (k > 7) break;
                        DynamicVar dv = v as DynamicVar;
                        if (dv != null) { _f[k++] = (float)dv.BaseValue; continue; }
                        if (v is decimal) { _f[k++] = (float)(decimal)v; continue; }
                        if (v is int) { _f[k++] = (int)v; continue; }
                        if (v is bool) { _f[k++] = ((bool)v) ? 1f : 0f; continue; }
                    }
                }
            }
            catch { }

            EventModel em = activeEvent;
            try
            {
                if (em == null && RunManager.Instance != null && RunManager.Instance.EventSynchronizer != null)
                {
                    em = RunManager.Instance.EventSynchronizer.GetLocalEvent();
                }
            }
            catch { }

            try
            {
                if (!string.IsNullOrEmpty(ev.TextKey))
                {
                    if (ev.TextKey == "THE_FUTURE_OF_POTIONS.pages.INITIAL.options.POTION")
                    {
                        float fpType, fpRarity;
                        GetFuturePotionInfo(ev, em, out fpType, out fpRarity);
                        _f[12] = fpType;
                        _f[13] = fpRarity;
                    }
                    else if (ev.TextKey.StartsWith("ENDLESS_CONVEYOR.", StringComparison.Ordinal))
                    {
                        MegaCrit.Sts2.Core.Models.Events.EndlessConveyor ec = em as MegaCrit.Sts2.Core.Models.Events.EndlessConveyor;
                        if (ec != null && ConveyorGrabsProp != null)
                        {
                            object grabsObj = ConveyorGrabsProp.GetValue(ec, null);
                            if (grabsObj != null) _f[14] = Convert.ToSingle(grabsObj);
                        }
                    }
                    else if (ev.TextKey.StartsWith("RELIC_TRADER.pages.INITIAL.options.", StringComparison.Ordinal))
                    {
                        if (HoverTipsProp != null)
                        {
                            IEnumerable tips = HoverTipsProp.GetValue(ev, null) as IEnumerable;
                            if (tips != null)
                            {
                                List<RelicModel> rel = new List<RelicModel>();
                                foreach (object tipObj in tips)
                                {
                                    if (tipObj is HoverTip)
                                    {
                                        HoverTip ht = (HoverTip)tipObj;
                                        RelicModel rm = ht.CanonicalModel as RelicModel;
                                        if (rm != null && !rel.Contains(rm)) rel.Add(rm);
                                    }
                                }
                                if (rel.Count >= 2) _f[15] = _vocab.IdModel(rel[1], ref _frameOov);
                            }
                        }
                    }
                }
            }
            catch { }

            try
            {
                if (em != null && em.DynamicVars != null)
                {
                    int j = 0;
                    foreach (DynamicVar dv in em.DynamicVars.Values)
                    {
                        if (j >= 8) break;
                        if (dv == null) continue;
                        int slot = j < 4 ? (8 + j) : (12 + j);
                        _f[slot] = (float)dv.BaseValue;
                        j++;
                    }
                }
            }
            catch { }

            int optRelic = ev.Relic != null ? _vocab.IdModel(ev.Relic, ref _frameOov) : 0;
            if (ev.Relic == null && !string.IsNullOrEmpty(ev.TextKey))
            {
                if (ev.TextKey == "THERMAE_NONUPEIPE.pages.INITIAL.options.THERMAL_BATHS")
                    optRelic = _vocab.Id("RELIC.BATH_TOWEL", ref _frameOov);
                else if (ev.TextKey == "THERMAE_NONUPEIPE.pages.INITIAL.options.PRIVATE_OASIS")
                    optRelic = _vocab.Id("RELIC.BATH_ROBES", ref _frameOov);
                else if (ev.TextKey == "WUPPY_IN_TROUBLE.pages.INITIAL.options.HELP_IMMEDIATELY"
                    || ev.TextKey == "WUPPY_IN_TROUBLE.pages.INITIAL.options.BE_CAUTIOUS")
                    optRelic = _vocab.Id("RELIC.WUPPY", ref _frameOov);
            }

            string optKey = AlphaDefectVocab.EventOptionKey(ev.TextKey);
            bool quiet = ev.TextKey == "PROCEED"
                || (em is AncientEventModel && !(em is MegaCrit.Sts2.Core.Models.Events.Neow))
                || (em != null && em.Id != null && (em.Id.Entry == "THE_ARCHITECT" || em.Id.Entry == "DOLL_ROOM"));
            int optId = quiet ? _vocab.IdQuiet(optKey) : _vocab.Id(optKey, ref _frameOov);
            Emit(ev, TokOption, optId, ZoneOffer, -1, optRelic);
        }

        private int RefObj(object o, Player me, RunState s, EventModel activeEvent)
        {
            if (o == null) return -1;
            int idx;
            if (_index.TryGetValue(o, out idx)) return idx;

            CardModel card = o as CardModel;
            if (card != null) { AddCard(card, ZoneOffer); return _index[o]; }

            RelicModel relic = o as RelicModel;
            if (relic != null) { AddRelic(relic, me, ZoneOffer); return _index[o]; }

            PotionModel potion = o as PotionModel;
            if (potion != null) { AddPotion(potion, ZoneOffer, -1, 0f); return _index[o]; }

            EventOption eo = o as EventOption;
            if (eo != null) { AddEventOption(eo, me, s, activeEvent); return _index[o]; }

            RestSiteOption ro = o as RestSiteOption;
            if (ro != null) { AddRestOption(ro, me); return _index[o]; }

            Reward rw = o as Reward;
            if (rw != null)
            {
                AddGenericOption(o, AlphaDefectVocab.RewardKey(rw.GetType().Name), 0, 0f, 0f, ZoneOffer);
                return _index[o];
            }
            if (o is MegaCrit.Sts2.Core.Entities.Merchant.MerchantCardRemovalEntry)
            {
                AddGenericOption(o, AlphaDefectVocab.ShopRemovalKey, 0, 0f, 0f, ZoneOffer);
                return _index[o];
            }
            ShopOfferItem soi = o as ShopOfferItem;
            if (soi != null && soi.Category == 4)
            {
                AddGenericOption(o, AlphaDefectVocab.ShopRemovalKey, 0, 0f, 0f, ZoneOffer);
                return _index[o];
            }
            MapPoint mp = o as MapPoint;
            if (mp != null)
            {
                int aux = (mp.Quests != null && mp.Quests.Count > 0) ? _vocab.IdModel(mp.Quests[0], ref _frameOov) : 0;
                BeginToken();
                _f[0] = mp.coord.row;
                _f[1] = mp.coord.col;
                _f[3] = 1f;
                Emit(mp, TokMapNode, _vocab.Id(AlphaDefectVocab.MapNodeKey(mp.PointType.ToString()), ref _frameOov), ZoneNone, -1, aux);
                return _index[o];
            }
            RouteSummaryKey rsk = o as RouteSummaryKey;
            if (rsk != null)
            {
                int rIdx;
                return _route.TryGetValue(rsk.Node, out rIdx) ? rIdx : -1;
            }

            AddGenericOption(o, "OBJ:" + o.GetType().Name, 0, 0f, 0f, ZoneOffer);
            return _index[o];
        }

        private void AddEncounterPool(RunState s)
        {
            try
            {
                if (s.Act == null || RoomsField == null) return;
                RoomSet rs = RoomsField.GetValue(s.Act) as RoomSet;
                if (rs == null) return;
                int nWeak = 0;
                if (WeakCountProp != null)
                {
                    object wObj = WeakCountProp.GetValue(s.Act, null);
                    if (wObj is int) nWeak = (int)wObj;
                }
                List<EncounterModel> normal = TakePrefix(rs.normalEncounters, Math.Min(rs.normalEncountersVisited, rs.normalEncounters.Count));
                List<EncounterModel> elite = TakePrefix(rs.eliteEncounters, Math.Min(rs.eliteEncountersVisited, rs.eliteEncounters.Count));
                List<EncounterModel> weakPool = new List<EncounterModel>(s.Act.AllWeakEncounters);
                List<EncounterModel> regPool = new List<EncounterModel>(s.Act.AllRegularEncounters);
                List<EncounterModel> elitePool = new List<EncounterModel>(s.Act.AllEliteEncounters);

                bool inWeak = normal.Count < nWeak;
                EncounterModel lastN = normal.Count > 0 ? normal[normal.Count - 1] : null;
                EncounterModel lastE = elite.Count > 0 ? elite[elite.Count - 1] : null;

                EmitEncounterPoolGroup(weakPool, 0, normal, inWeak ? ComputeBag(weakPool, TakePrefix(normal, nWeak)) : null, lastN);
                EmitEncounterPoolGroup(regPool, 1, normal, inWeak ? null : ComputeBag(regPool, SkipPrefix(normal, nWeak)), lastN);
                EmitEncounterPoolGroup(elitePool, 2, elite, ComputeBag(elitePool, elite), lastE);
            }
            catch { }
        }

        private void EmitEncounterPoolGroup(List<EncounterModel> pool, int slot, List<EncounterModel> drawn, List<EncounterModel> bag, EncounterModel last)
        {
            List<EncounterModel> next = null;
            if (bag != null)
            {
                next = new List<EncounterModel>();
                for (int i = 0; i < bag.Count; i++)
                {
                    EncounterModel e = bag[i];
                    if (e == null) continue;
                    bool sameAsLast = last != null && e.Id == last.Id;
                    bool shares = last != null && e.SharesTagsWith(last);
                    if (!sameAsLast && !shares) next.Add(e);
                }
            }
            for (int i = 0; i < pool.Count; i++)
            {
                EncounterModel e = pool[i];
                if (e == null) continue;
                BeginToken();
                _f[slot] = 1f;
                int drawnCnt = 0;
                for (int d = 0; d < drawn.Count; d++)
                {
                    if (drawn[d] != null && drawn[d].Id == e.Id) drawnCnt++;
                }
                _f[3] = drawnCnt;
                if (bag != null)
                {
                    bool inBag = false;
                    for (int b = 0; b < bag.Count; b++)
                    {
                        if (bag[b] != null && bag[b].Id == e.Id) { inBag = true; break; }
                    }
                    _f[4] = inBag ? 1f : 0f;

                    bool inNext = false;
                    for (int n = 0; n < next.Count; n++)
                    {
                        if (next[n] != null && next[n].Id == e.Id) { inNext = true; break; }
                    }
                    _f[5] = (next.Count > 0 && inNext) ? (1f / next.Count) : 0f;
                }
                Emit(null, TokEncounterPool, _vocab.IdModel(e, ref _frameOov), ZoneNone, -1, 0);
            }
        }

        private static List<EncounterModel> ComputeBag(List<EncounterModel> pool, List<EncounterModel> drawn)
        {
            List<EncounterModel> bag = new List<EncounterModel>();
            for (int d = 0; d < drawn.Count; d++)
            {
                EncounterModel e = drawn[d];
                if (bag.Count == 0) bag.AddRange(pool);
                if (e != null)
                {
                    for (int i = 0; i < bag.Count; i++)
                    {
                        if (bag[i] != null && bag[i].Id == e.Id) { bag.RemoveAt(i); break; }
                    }
                }
            }
            if (bag.Count == 0) bag.AddRange(pool);
            return bag;
        }

        private static List<EncounterModel> TakePrefix(IList<EncounterModel> src, int count)
        {
            List<EncounterModel> list = new List<EncounterModel>();
            if (src == null) return list;
            int lim = Math.Min(count, src.Count);
            for (int i = 0; i < lim; i++) list.Add(src[i]);
            return list;
        }

        private static List<EncounterModel> SkipPrefix(IList<EncounterModel> src, int skip)
        {
            List<EncounterModel> list = new List<EncounterModel>();
            if (src == null) return list;
            for (int i = Math.Max(0, skip); i < src.Count; i++) list.Add(src[i]);
            return list;
        }

        private void FillHeader(RunState s, Player me, int decisionKind, int unclaimedCardRewards)
        {
            int numTokens = _ti.Count / TokIntsStride;
            int numCands = _ci.Count / CandIntsStride;

            _header[0] = _obsFormat;
            _header[1] = decisionKind;
            _header[2] = numTokens;
            _header[3] = numCands;
            _header[4] = 0;
            _header[5] = 0;
            _header[6] = s != null ? s.CurrentActIndex : 0;
            _header[7] = s != null ? s.TotalFloor : 0;
            _header[8] = (me != null && me.Creature != null) ? me.Creature.CurrentHp : 0;
            _header[9] = (me != null && me.Creature != null) ? me.Creature.MaxHp : 0;
            _header[10] = me != null ? me.Gold : 0;
            _header[11] = 0; // inCombat = 0
            _header[12] = CountCombatsWon(s);
            _header[13] = 0;
            _header[14] = _vocab.UniqueUnknownCount;
            _header[15] = 0;
            _header[26] = 1;
            _header[27] = 0;

            if (me != null)
            {
                try
                {
                    int remUsed = me.ExtraFields != null ? me.ExtraFields.CardShopRemovalsUsed : 0;
                    _header[28] = remUsed;
                    _header[29] = ComputeRemovalPrice(me, remUsed);
                }
                catch { }
            }
            _header[30] = (decisionKind == DecisionCardReward || decisionKind == DecisionRewards) ? unclaimedCardRewards : 0;
            _header[31] = 0;
            _header[32] = 0;
            _header[33] = 0;

            if (s != null && s.Act != null)
            {
                try
                {
                    _header[16] = s.Act.BossEncounter != null ? _vocab.IdModel(s.Act.BossEncounter, ref _frameOov) : 0;
                    _header[17] = s.Act.SecondBossEncounter != null ? _vocab.IdModel(s.Act.SecondBossEncounter, ref _frameOov) : 0;
                }
                catch { }

                try
                {
                    if (RoomsField != null)
                    {
                        RoomSet rs = RoomsField.GetValue(s.Act) as RoomSet;
                        if (rs != null)
                        {
                            _header[18] = rs.normalEncountersVisited;
                            _header[19] = rs.eliteEncountersVisited;
                            if (WeakCountProp != null)
                            {
                                object wObj = WeakCountProp.GetValue(s.Act, null);
                                if (wObj is int) _header[20] = Math.Max(0, (int)wObj - rs.normalEncountersVisited);
                            }
                        }
                    }
                }
                catch { }

                try
                {
                    if (s.MapPointHistory != null && s.CurrentActIndex >= 0 && s.CurrentActIndex < s.MapPointHistory.Count)
                    {
                        var actHist = s.MapPointHistory[s.CurrentActIndex];
                        if (actHist != null)
                        {
                            for (int ei = 0; ei < actHist.Count; ei++)
                            {
                                var e = actHist[ei];
                                if (e == null || e.Rooms == null) continue;
                                foreach (var room in e.Rooms)
                                {
                                    if (room == null || room.ModelId == null) continue;
                                    if (room.RoomType == RoomType.Monster)
                                        _header[21] = _vocab.IdModel(ModelDb.GetById<EncounterModel>(room.ModelId), ref _frameOov);
                                    else if (room.RoomType == RoomType.Elite)
                                        _header[22] = _vocab.IdModel(ModelDb.GetById<EncounterModel>(room.ModelId), ref _frameOov);
                                }
                            }
                        }
                    }
                }
                catch { }

                try
                {
                    int totalBosses = s.Act.SecondBossEncounter != null ? 2 : 1;
                    int bossRooms = 0;
                    if (s.MapPointHistory != null && s.CurrentActIndex >= 0 && s.CurrentActIndex < s.MapPointHistory.Count)
                    {
                        var actHist = s.MapPointHistory[s.CurrentActIndex];
                        if (actHist != null)
                        {
                            for (int ei = 0; ei < actHist.Count; ei++)
                            {
                                var e = actHist[ei];
                                if (e == null || e.Rooms == null) continue;
                                foreach (var room in e.Rooms)
                                {
                                    if (room != null && room.RoomType == RoomType.Boss) bossRooms++;
                                }
                            }
                        }
                    }
                    int done = Math.Max(0, bossRooms);
                    _header[24] = Math.Min(done, totalBosses);
                    _header[25] = Math.Max(0, totalBosses - done);
                }
                catch { }
            }
        }

        private static long CountCombatsWon(RunState s)
        {
            long count = 0;
            try
            {
                if (s == null || s.MapPointHistory == null) return 0;
                for (int ai = 0; ai < s.MapPointHistory.Count; ai++)
                {
                    var actHist = s.MapPointHistory[ai];
                    if (actHist == null) continue;
                    for (int ei = 0; ei < actHist.Count; ei++)
                    {
                        var e = actHist[ei];
                        if (e == null || e.Rooms == null) continue;
                        foreach (var room in e.Rooms)
                        {
                            if (room != null && (room.RoomType == RoomType.Monster || room.RoomType == RoomType.Elite || room.RoomType == RoomType.Boss))
                            {
                                count++;
                            }
                        }
                    }
                }
            }
            catch { }
            return count;
        }

        private static int ComputeRemovalPrice(Player me, int removalsUsed)
        {
            try
            {
                if (me.RunState != null)
                {
                    MerchantCardRemovalEntry entry = new MerchantCardRemovalEntry(me);
                    int p = entry.Cost;
                    if (!(me.RunState.CurrentRoom is MerchantRoom))
                    {
                        p = (int)Hook.ModifyMerchantPrice(me.RunState, me, entry, p);
                    }
                    return p;
                }
            }
            catch { }
            return 75 + 25 * Math.Max(0, removalsUsed);
        }

        // ================================================================ Helpers

        public static void ComputeRestHealInfo(Player p, out int actual, out int nominal, out int extra)
        {
            actual = 0;
            nominal = 0;
            extra = 0;
            if (p == null || p.Creature == null) return;
            try
            {
                nominal = (int)HealRestSiteOption.GetHealAmount(p);
                int missing = Math.Max(0, p.Creature.MaxHp - p.Creature.CurrentHp);
                actual = Math.Max(0, Math.Min(nominal, missing));
                if (p.RunState != null)
                {
                    MegaCrit.Sts2.Core.Localization.LocString[] emptyLoc = new MegaCrit.Sts2.Core.Localization.LocString[0];
                    foreach (AbstractModel m in p.RunState.IterateHookListeners(null))
                    {
                        if (m == null) continue;
                        try
                        {
                            int n = m.ModifyExtraRestSiteHealText(p, emptyLoc).Count;
                            if (n > 0 && m.ModifyRestSiteHealAmount(p.Creature, 100m) == 100m)
                            {
                                extra += n;
                            }
                        }
                        catch { }
                    }
                }
            }
            catch
            {
                int fallbackNom = (int)Math.Floor(p.Creature.MaxHp * 0.3);
                nominal = fallbackNom;
                actual = Math.Max(0, Math.Min(fallbackNom, p.Creature.MaxHp - p.Creature.CurrentHp));
            }
        }

        private static readonly FieldInfo MutableField = typeof(AbstractModel).GetField("<IsMutable>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);

        public static CardModel CreateUpgradedPreviewCopy(CardModel c)
        {
            if (c == null) return null;
            try
            {
                if (!c.IsUpgradable) return null;
                CardModel copy = null;
                try
                {
                    copy = (CardModel)c.ClonePreservingMutability();
                }
                catch
                {
                    copy = null;
                }
                if (copy == null || !copy.IsMutable)
                {
                    // Fallback when c is canonical or ModelDb._contentById is uninitialized in offline unit tests
                    CardModel fresh = Activator.CreateInstance(c.GetType(), true) as CardModel;
                    if (fresh != null)
                    {
                        if (MutableField != null) MutableField.SetValue(fresh, true);
                        for (int u = 0; u < c.CurrentUpgradeLevel && fresh.IsUpgradable; u++)
                        {
                            fresh.UpgradeInternal();
                        }
                        copy = fresh;
                    }
                }
                if (copy == null) return null;
                if (!copy.IsMutable && MutableField != null)
                {
                    MutableField.SetValue(copy, true);
                }
                copy.UpgradeInternal();
                return copy;
            }
            catch
            {
                return null;
            }
        }

        public static object ExtractHoverObject(EventOption opt)
        {
            if (opt == null || HoverTipsProp == null) return null;
            IEnumerable tips = HoverTipsProp.GetValue(opt, null) as IEnumerable;
            if (tips == null) return null;
            foreach (object tipObj in tips)
            {
                CardHoverTip ct = tipObj as CardHoverTip;
                if (ct != null && ct.Card != null) return ct.Card;
                if (tipObj is HoverTip)
                {
                    HoverTip ht = (HoverTip)tipObj;
                    object m = ht.CanonicalModel;
                    if (m is CardModel || m is PotionModel) return m;
                    RelicModel rm = m as RelicModel;
                    if (rm != null && (opt.Relic == null || rm.Id != opt.Relic.Id)) return rm;
                }
            }
            return null;
        }

        private sealed class RouteInfo
        {
            public const int Kinds = 5;
            public double Paths;
            public readonly int[] Min = new int[Kinds];
            public readonly int[] Max = new int[Kinds];
            public readonly int[] RestByElite = new int[] { 0, -1, -1, -1 };
            public readonly int[] Covered = new int[2];
            public readonly int[] AllCovered = new int[2];
            public int ToRest = -1;
            public int ToShop = -1;
            public int ElitesToRest;
            public int FightsToRest;
        }

        private static int RouteKind(MapPointType t)
        {
            if (t == MapPointType.Monster) return 0;
            if (t == MapPointType.Elite) return 1;
            if (t == MapPointType.Unknown) return 2;
            if (t == MapPointType.Shop) return 3;
            if (t == MapPointType.RestSite) return 4;
            return -1;
        }

        public static List<MapPoint> TravelableNodes(RunState s)
        {
            List<MapPoint> result = new List<MapPoint>();
            if (s == null || s.Map == null) return result;
            try
            {
                if (s.CurrentMapPoint == null)
                {
                    MapPoint start = s.Map.StartingMapPoint;
                    if (start != null)
                    {
                        bool startVisited = false;
                        if (s.VisitedMapCoords != null)
                        {
                            for (int i = 0; i < s.VisitedMapCoords.Count; i++)
                            {
                                if (s.VisitedMapCoords[i].Equals(start.coord)) { startVisited = true; break; }
                            }
                        }
                        if (startVisited && start.Children != null)
                        {
                            foreach (MapPoint ch in start.Children)
                            {
                                if (ch != null) result.Add(ch);
                            }
                        }
                        else
                        {
                            result.Add(start);
                        }
                    }
                }
                else if (s.CurrentMapPoint.Children != null)
                {
                    foreach (MapPoint ch in s.CurrentMapPoint.Children)
                    {
                        if (ch != null) result.Add(ch);
                    }
                }
            }
            catch { }
            return result;
        }

        private static void UnknownRoomProbs(RunState s, MapPoint p, out float m, out float t, out float sh)
        {
            m = -1f; t = -1f; sh = -1f;
            try
            {
                if (s == null) return;
                object unlockObj = UnlockStateProp != null ? UnlockStateProp.GetValue(s, null) : null;
                int numRuns = -1;
                if (unlockObj != null)
                {
                    PropertyInfo pNumRuns = unlockObj.GetType().GetProperty("NumberOfRuns", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (pNumRuns != null)
                    {
                        object nrVal = pNumRuns.GetValue(unlockObj, null);
                        if (nrVal != null) numRuns = Convert.ToInt32(nrVal);
                    }
                }
                if (numRuns == 0 && s.MapPointHistory != null)
                {
                    int seen = 0;
                    for (int ai = 0; ai < s.MapPointHistory.Count; ai++)
                    {
                        var hist = s.MapPointHistory[ai];
                        if (hist == null) continue;
                        for (int hi = 0; hi < hist.Count; hi++)
                        {
                            if (hist[hi] != null && hist[hi].MapPointType == MapPointType.Unknown) seen++;
                        }
                    }
                    if (seen < 2) { m = 0f; t = 0f; sh = 0f; return; }
                    if (seen == 2) { m = 1f; t = 0f; sh = 0f; return; }
                }
                object oddsObj = OddsProp != null ? OddsProp.GetValue(s, null) : null;
                if (oddsObj == null) return;
                PropertyInfo pUnk = oddsObj.GetType().GetProperty("UnknownMapPoint", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                object uo = pUnk != null ? pUnk.GetValue(oddsObj, null) : null;
                if (uo == null) return;
                PropertyInfo pMon = uo.GetType().GetProperty("MonsterOdds", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                PropertyInfo pEli = uo.GetType().GetProperty("EliteOdds", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                PropertyInfo pTr = uo.GetType().GetProperty("TreasureOdds", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                PropertyInfo pSh = uo.GetType().GetProperty("ShopOdds", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                float fMon = pMon != null ? Convert.ToSingle(pMon.GetValue(uo, null)) : 0f;
                float fEli = pEli != null ? Convert.ToSingle(pEli.GetValue(uo, null)) : 0f;
                float fTr = pTr != null ? Convert.ToSingle(pTr.GetValue(uo, null)) : 0f;
                float fSh = pSh != null ? Convert.ToSingle(pSh.GetValue(uo, null)) : 0f;
                var black = RunManager.BuildRoomTypeBlacklist(s.CurrentMapPointHistoryEntry, p.Children);
                HashSet<RoomType> types = new HashSet<RoomType>();
                RoomType[] allRt = new RoomType[] { RoomType.Monster, RoomType.Elite, RoomType.Treasure, RoomType.Shop, RoomType.Event };
                for (int i = 0; i < allRt.Length; i++)
                {
                    if (black == null || !black.Contains(allRt[i])) types.Add(allRt[i]);
                }
                IReadOnlySet<RoomType> modTypes = MegaCrit.Sts2.Core.Hooks.Hook.ModifyUnknownMapPointRoomTypes(s, types);
                Dictionary<RoomType, float> pr = new Dictionary<RoomType, float>();
                float cum = 0f;
                RoomType[] orderRt = new RoomType[] { RoomType.Monster, RoomType.Elite, RoomType.Treasure, RoomType.Shop };
                float[] orderOdds = new float[] { fMon, fEli, fTr, fSh };
                for (int i = 0; i < orderRt.Length; i++)
                {
                    RoomType rt = orderRt[i];
                    float o = orderOdds[i];
                    if (modTypes == null || !modTypes.Contains(rt) || o < 0f) continue;
                    float hi = Math.Min(1f, cum + o);
                    pr[rt] = Math.Max(0f, hi - Math.Min(1f, cum));
                    cum += o;
                }
                m = pr.ContainsKey(RoomType.Monster) ? pr[RoomType.Monster] : 0f;
                t = pr.ContainsKey(RoomType.Treasure) ? pr[RoomType.Treasure] : 0f;
                sh = pr.ContainsKey(RoomType.Shop) ? pr[RoomType.Shop] : 0f;
            }
            catch
            {
                m = -1f; t = -1f; sh = -1f;
            }
        }

        private static System.Collections.BitArray ComputeDesc(MapPoint q, Dictionary<MapPoint, System.Collections.BitArray> desc, Dictionary<MapPoint, int> idx, int count)
        {
            System.Collections.BitArray b;
            if (desc.TryGetValue(q, out b)) return b;
            b = new System.Collections.BitArray(count);
            int qi;
            if (idx.TryGetValue(q, out qi)) b[qi] = true;
            if (q.Children != null)
            {
                foreach (MapPoint ch in q.Children)
                {
                    if (ch != null) b.Or(ComputeDesc(ch, desc, idx, count));
                }
            }
            desc[q] = b;
            return b;
        }

        private void AddMap(RunState s, List<MapPoint> travelableList)
        {
            if (s == null || s.Map == null) return;
            ActMap map = s.Map;
            HashSet<MapPoint> travelable = new HashSet<MapPoint>(travelableList);
            HashSet<MapCoord> visited = new HashSet<MapCoord>();
            if (s.VisitedMapCoords != null)
            {
                for (int i = 0; i < s.VisitedMapCoords.Count; i++) visited.Add(s.VisitedMapCoords[i]);
            }

            List<MapPoint> all = new List<MapPoint>();
            HashSet<MapPoint> seenPts = new HashSet<MapPoint>();
            foreach (MapPoint p in map.GetAllMapPoints())
            {
                if (p != null && seenPts.Add(p)) all.Add(p);
            }
            if (map.StartingMapPoint != null && seenPts.Add(map.StartingMapPoint)) all.Add(map.StartingMapPoint);
            if (map.BossMapPoint != null && seenPts.Add(map.BossMapPoint)) all.Add(map.BossMapPoint);
            if (map.SecondBossMapPoint != null && seenPts.Add(map.SecondBossMapPoint)) all.Add(map.SecondBossMapPoint);

            Dictionary<MapPoint, int> idx = new Dictionary<MapPoint, int>();
            for (int i = 0; i < all.Count; i++) idx[all[i]] = i;

            List<MapPoint> descOrder = new List<MapPoint>(all);
            descOrder.Sort(delegate(MapPoint a, MapPoint b) { return b.coord.row.CompareTo(a.coord.row); });
            Dictionary<MapPoint, System.Collections.BitArray> desc = new Dictionary<MapPoint, System.Collections.BitArray>();
            for (int i = 0; i < descOrder.Count; i++)
            {
                ComputeDesc(descOrder[i], desc, idx, all.Count);
            }

            System.Collections.BitArray reachable = new System.Collections.BitArray(all.Count);
            foreach (MapPoint t in travelable)
            {
                reachable.Or(ComputeDesc(t, desc, idx, all.Count));
            }

            List<MapPoint> next = new List<MapPoint>(travelable);
            next.Sort(delegate(MapPoint a, MapPoint b)
            {
                int cmp = a.coord.col.CompareTo(b.coord.col);
                return cmp != 0 ? cmp : a.coord.row.CompareTo(b.coord.row);
            });
            if (next.Count > 7) next.RemoveRange(7, next.Count - 7);

            List<System.Collections.BitArray> from = new List<System.Collections.BitArray>();
            for (int k = 0; k < next.Count; k++)
            {
                from.Add(ComputeDesc(next[k], desc, idx, all.Count));
            }

            for (int i = 0; i < all.Count; i++)
            {
                MapPoint p = all[i];
                int pi = idx[p];
                BeginToken();
                _f[0] = p.coord.row;
                _f[1] = p.coord.col;
                _f[2] = visited.Contains(p.coord) ? 1f : 0f;
                _f[3] = travelable.Contains(p) ? 1f : 0f;
                _f[4] = s.CurrentMapCoord == p.coord ? 1f : 0f;
                _f[5] = reachable[pi] ? 1f : 0f;

                if (p.Children != null)
                {
                    List<MapPoint> chSorted = new List<MapPoint>(p.Children);
                    chSorted.Sort(delegate(MapPoint a, MapPoint b) { return a.coord.col.CompareTo(b.coord.col); });
                    int c = 0;
                    for (int ci = 0; ci < chSorted.Count && c < 3; ci++)
                    {
                        if (chSorted[ci] != null) _f[6 + c++] = chSorted[ci].coord.col + 1;
                    }
                }
                for (int k = 0; k < from.Count; k++)
                {
                    _f[9 + k] = from[k][pi] ? 1f : 0f;
                }
                if (p.PointType == MapPointType.Unknown && travelable.Contains(p))
                {
                    float um, ut, ush;
                    UnknownRoomProbs(s, p, out um, out ut, out ush);
                    _f[16] = um; _f[17] = ut; _f[18] = ush;
                }
                int aux = (p.Quests != null && p.Quests.Count > 0) ? _vocab.IdModel(p.Quests[0], ref _frameOov) : 0;
                Emit(p, TokMapNode, _vocab.Id(AlphaDefectVocab.MapNodeKey(p.PointType.ToString()), ref _frameOov), ZoneNone, -1, aux);
            }

            EmitRoutes(s, next);
        }

        private void AddRoutesAhead(RunState s)
        {
            try
            {
                if (s == null || s.Map == null) return;
                List<MapPoint> next = TravelableNodes(s);
                next.Sort(delegate(MapPoint a, MapPoint b)
                {
                    int cmp = a.coord.col.CompareTo(b.coord.col);
                    return cmp != 0 ? cmp : a.coord.row.CompareTo(b.coord.row);
                });
                if (next.Count > 7) next.RemoveRange(7, next.Count - 7);
                if (next.Count > 0) EmitRoutes(s, next);
            }
            catch { }
        }

        private void EmitRoutes(RunState s, List<MapPoint> next)
        {
            if (s == null || s.Map == null || next == null) return;
            ActMap map = s.Map;
            int fire = 0;
            if (s.VisitedMapCoords != null)
            {
                for (int i = 0; i < s.VisitedMapCoords.Count; i++)
                {
                    MapPoint vp = map.GetPoint(s.VisitedMapCoords[i]);
                    if (vp != null)
                    {
                        if (vp.PointType == MapPointType.RestSite) fire = 1;
                        else if (vp.PointType == MapPointType.Elite) fire = 0;
                    }
                }
            }
            Dictionary<MapPoint, RouteInfo> memo = new Dictionary<MapPoint, RouteInfo>();
            int bossRow = map.BossMapPoint != null ? map.BossMapPoint.coord.row : 0;
            for (int i = 0; i < next.Count; i++)
            {
                MapPoint t = next[i];
                RouteInfo r = RouteFrom(t, map, memo);
                BeginToken();
                _f[0] = bossRow - t.coord.row;
                _f[1] = (float)(Math.Log(r.Paths + 1.0) / Math.Log(2.0));
                for (int k = 0; k < RouteInfo.Kinds; k++) _f[2 + k] = r.Max[k];
                _f[7] = r.Min[0];
                _f[8] = r.Min[1];
                _f[9] = r.Min[4];
                _f[10] = r.Covered[fire];
                _f[11] = r.AllCovered[fire];
                for (int e = 0; e < 4; e++) _f[12 + e] = r.RestByElite[e];
                _f[16] = r.ToRest;
                _f[17] = r.ToShop;
                _f[18] = r.ElitesToRest;
                _f[19] = r.FightsToRest;
                int tokIdx = Emit(new RouteSummaryKey(t), TokRouteSummary, _vocab.Id(AlphaDefectVocab.MapNodeKey(t.PointType.ToString()), ref _frameOov), ZoneNone, -1, 0);
                _route[t] = tokIdx;
            }
        }

        private static RouteInfo RouteFrom(MapPoint p, ActMap map, Dictionary<MapPoint, RouteInfo> memo)
        {
            RouteInfo r;
            if (memo.TryGetValue(p, out r)) return r;
            r = new RouteInfo();
            if (p == map.BossMapPoint || p == map.SecondBossMapPoint || p.Children == null || p.Children.Count == 0)
            {
                r.Paths = 1.0;
                memo[p] = r;
                return r;
            }

            bool first = true;
            int[] tab = new int[] { -1, -1, -1, -1 };
            foreach (MapPoint ch in p.Children)
            {
                if (ch == null) continue;
                RouteInfo c = RouteFrom(ch, map, memo);
                r.Paths += c.Paths;
                for (int k = 0; k < RouteInfo.Kinds; k++)
                {
                    r.Min[k] = first ? c.Min[k] : Math.Min(r.Min[k], c.Min[k]);
                    r.Max[k] = first ? c.Max[k] : Math.Max(r.Max[k], c.Max[k]);
                }
                for (int e = 0; e < 4; e++) tab[e] = Math.Max(tab[e], c.RestByElite[e]);
                first = false;
            }

            int own = RouteKind(p.PointType);
            for (int f = 0; f < 2; f++)
            {
                int fin = own == 4 ? 1 : (own == 1 ? 0 : f);
                int cov = -1;
                int all = -1;
                foreach (MapPoint ch in p.Children)
                {
                    if (ch == null) continue;
                    RouteInfo c = memo[ch];
                    cov = Math.Max(cov, c.Covered[fin]);
                    all = Math.Max(all, c.AllCovered[fin]);
                }
                bool elite = own == 1;
                r.Covered[f] = cov + (elite && f == 1 ? 1 : 0);
                r.AllCovered[f] = (elite && f == 0) || all < 0 ? -1 : (all + (elite ? 1 : 0));
            }
            if (own >= 0) { r.Min[own]++; r.Max[own]++; }

            int bestRest = -1;
            int bestShop = -1;
            int minElites = int.MaxValue;
            int minFights = int.MaxValue;
            foreach (MapPoint ch in p.Children)
            {
                if (ch == null) continue;
                RouteInfo mc = memo[ch];
                if (mc.ToRest >= 0 && (bestRest < 0 || mc.ToRest < bestRest)) bestRest = mc.ToRest;
                if (mc.ToShop >= 0 && (bestShop < 0 || mc.ToShop < bestShop)) bestShop = mc.ToShop;
                if (mc.ElitesToRest < minElites) minElites = mc.ElitesToRest;
                if (mc.FightsToRest < minFights) minFights = mc.FightsToRest;
            }
            r.ToRest = own == 4 ? 1 : (bestRest < 0 ? -1 : bestRest + 1);
            r.ToShop = own == 3 ? 1 : (bestShop < 0 ? -1 : bestShop + 1);
            if (own == 4)
            {
                r.ElitesToRest = 0;
                r.FightsToRest = 0;
            }
            else
            {
                r.ElitesToRest = (minElites == int.MaxValue ? 0 : minElites) + (own == 1 ? 1 : 0);
                r.FightsToRest = (minFights == int.MaxValue ? 0 : minFights) + ((own == 0 || own == 1) ? 1 : 0);
            }

            for (int e = 0; e < 4; e++) r.RestByElite[e] = -1;
            for (int e = 0; e < 4; e++)
            {
                if (tab[e] < 0) continue;
                int ne = own == 1 ? Math.Min(e + 1, 3) : e;
                int nr = tab[e] + (own == 4 ? 1 : 0);
                r.RestByElite[ne] = Math.Max(r.RestByElite[ne], nr);
            }
            memo[p] = r;
            return r;
        }

        private static HashSet<CardModel> ComputeBridgePool(Player me, EventModel activeEvent)
        {
            try
            {
                MegaCrit.Sts2.Core.Models.Events.SlipperyBridge sb = activeEvent as MegaCrit.Sts2.Core.Models.Events.SlipperyBridge;
                if (sb == null && RunManager.Instance != null && RunManager.Instance.EventSynchronizer != null)
                {
                    sb = RunManager.Instance.EventSynchronizer.GetLocalEvent() as MegaCrit.Sts2.Core.Models.Events.SlipperyBridge;
                }
                if (sb == null || me == null || me.Deck == null || me.Deck.Cards == null) return null;
                CardModel cur = BridgeCurrentProp != null ? BridgeCurrentProp.GetValue(sb, null) as CardModel : null;
                HashSet<CardModel> skipped = BridgeSkippedProp != null ? BridgeSkippedProp.GetValue(sb, null) as HashSet<CardModel> : null;
                if (cur == null) return null;
                HashSet<CardModel> ex = skipped != null ? new HashSet<CardModel>(skipped) : new HashSet<CardModel>();
                ex.Add(cur);
                HashSet<CardModel> pool = new HashSet<CardModel>();
                for (int i = 0; i < me.Deck.Cards.Count; i++)
                {
                    CardModel c = me.Deck.Cards[i];
                    if (c != null && c.GetType() != cur.GetType() && c.IsRemovable && !ex.Contains(c)) pool.Add(c);
                }
                if (pool.Count > 0) return pool;
                for (int i = 0; i < me.Deck.Cards.Count; i++)
                {
                    CardModel c = me.Deck.Cards[i];
                    if (c != null && c.IsRemovable) pool.Add(c);
                }
                return pool;
            }
            catch
            {
                return null;
            }
        }

        private static void GetFuturePotionInfo(EventOption ev, EventModel activeEvent, out float typeVal, out float rarityVal)
        {
            typeVal = 0f;
            rarityVal = 0f;
            try
            {
                MegaCrit.Sts2.Core.Models.Events.TheFutureOfPotions fp = activeEvent as MegaCrit.Sts2.Core.Models.Events.TheFutureOfPotions;
                if (fp == null && RunManager.Instance != null && RunManager.Instance.EventSynchronizer != null)
                {
                    fp = RunManager.Instance.EventSynchronizer.GetLocalEvent() as MegaCrit.Sts2.Core.Models.Events.TheFutureOfPotions;
                }
                if (fp == null || FuturePotionTypesProp == null || FuturePotionRarityMethod == null) return;
                int idx = -1;
                if (fp.CurrentOptions != null)
                {
                    int curIdx = 0;
                    foreach (EventOption co in fp.CurrentOptions)
                    {
                        if (object.ReferenceEquals(co, ev)) { idx = curIdx; break; }
                        curIdx++;
                    }
                }
                if (idx < 0 || fp.Owner == null || fp.Owner.Potions == null) return;
                List<PotionModel> pots = new List<PotionModel>(fp.Owner.Potions);
                if (idx >= pots.Count) return;
                IDictionary map = FuturePotionTypesProp.GetValue(fp, null) as IDictionary;
                if (map == null || !map.Contains(pots[idx])) return;
                CardType ct = (CardType)map[pots[idx]];
                CardRarity cr = (CardRarity)FuturePotionRarityMethod.Invoke(fp, new object[] { pots[idx] });
                typeVal = ct == CardType.Attack ? 1f : (ct == CardType.Skill ? 2f : (ct == CardType.Power ? 3f : 4f));
                rarityVal = cr == CardRarity.Common ? 1f : (cr == CardRarity.Uncommon ? 2f : (cr == CardRarity.Rare ? 3f : 4f));
            }
            catch
            {
                typeVal = 0f; rarityVal = 0f;
            }
        }

        private MacroEncodedFrame ToFrame()
        {
            MacroEncodedFrame frame = new MacroEncodedFrame();
            frame.Header = (long[])_header.Clone();
            frame.TokInts = _ti.ToArray();
            float[] tf = _tf.ToArray();
            for (int i = 0; i < tf.Length; i++)
            {
                if (float.IsNaN(tf[i]) || float.IsInfinity(tf[i])) tf[i] = 0f;
            }
            frame.TokFeats = tf;
            frame.CandInts = _ci.ToArray();
            float[] cf = _cf.ToArray();
            for (int i = 0; i < cf.Length; i++)
            {
                if (float.IsNaN(cf[i]) || float.IsInfinity(cf[i])) cf[i] = 0f;
            }
            frame.CandFeats = cf;
            frame.NumTokens = _ti.Count / TokIntsStride;
            frame.NumCands = _ci.Count / CandIntsStride;
            frame.FrameOovCount = _frameOov;
            frame.CandidateLabels = _labels.ToArray();
            frame.ObsFormat = _obsFormat;
            frame.TokFeatsStride = _tokFeatsStride;
            frame.CandFeatsStride = _candFeatsStride;
            return frame;
        }
    }
}
