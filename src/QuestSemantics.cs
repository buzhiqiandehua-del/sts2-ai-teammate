using System;
using System.Collections.Generic;
using System.Reflection;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace AiTeammate
{
    // ============================================================================================
    // Directive #5.173 — Quest-card semantics (4 CardType.Quest cards) + 11 RestSiteOption kinds.
    //
    // Ground truth (sts2.dll reflection, tests\probe_5_173*.cs):
    //   CardType          = None,Attack,Skill,Power,Status,Curse,Quest
    //   Quest cards       = ByrdonisEgg(BYRDONIS_EGG), Dowsing(DOWSING, Rooms=4),
    //                       LanternKey(LANTERN_KEY), SpoilsMap(SPOILS_MAP, Gold=600)  [+ MOCK_QUEST_CARD]
    //   Dowsing           = int RoomsEntered; BeforeRoomEntered(AbstractRoom);
    //                       ModifyUnknownMapPointRoomTypes(IReadOnlySet<RoomType>)
    //   LanternKey        = ModifyUnknownMapPointRoomTypes + ModifyNextEvent(EventModel);
    //                       reads IRunState.CurrentActIndex
    //   SpoilsMap         = int SpoilsActIndex; Nullable<MapCoord> SpoilsCoord; Gold=600;
    //                       ModifyGeneratedMapLate -> SpoilsCoord = marked Point.coord;
    //                       AfterMapGenerated -> ActMap.GetPoint(coord).AddQuest(this)
    //   MapPoint          = PointType(MapPointType), Quests(IReadOnlyList<CardModel>), coord(MapCoord),
    //                       Children, AddQuest(CardModel)
    //   MapPointType      = Unassigned,Unknown,Shop,Treasure,RestSite,Monster,Elite,Boss,Ancient
    //   RestSiteOption    = 11 concrete subclasses, OptionId = HEAL, MEND, SMITH, HATCH, EVOLVE,
    //                       LIFT, DIG, COOK, KINDLE, CLONE, RESTORE
    //     Heal    -> CreatureCmd.Heal(GetHealAmount) + Hook.ModifyRestSiteHealRewards
    //     Mend    -> NTargetManager picks a teammate, CreatureCmd.Heal(GetHealAmount)
    //     Smith   -> CardSelectCmd.FromDeckForUpgrade + CardCmd.Upgrade
    //     Hatch   -> RelicCmd.Obtain (Byrdpip)
    //     Evolve  -> Byrdpip -> Byrdine (RelicCmd.Replace), Hair copied from Skin
    //     Lift    -> Girya.TimesLifted++ (max 3)
    //     Dig     -> RelicFactory.PullNextRelicForRewardFromFront + RelicCmd.Obtain
    //     Cook    -> CardSelectCmd.FromDeckForRemoval + CardPileCmd.RemoveFromDeck + GainMaxHp
    //     Kindle  -> Owner.GetRelic<PumpkinCandle>().Rekindle()
    //     Clone   -> ICardScope.CloneCard + CardPileCmd.Add (duplicate a deck card)
    //     Restore -> Owner.Relics -> Wuppy.CurrentHp = Wuppy.MaxHp
    // ============================================================================================

    public enum QuestKind
    {
        None = 0,
        ByrdonisEgg = 1,
        Dowsing = 2,
        LanternKey = 3,
        SpoilsMap = 4
    }

    public sealed class QuestCardProfile
    {
        public string Id;            // BYRDONIS_EGG
        public string TypeName;      // ByrdonisEgg
        public string DisplayName;   // 多尼斯异鸟蛋
        public QuestKind Kind;
        public string Goal;
        public string Reward;
        public int Rooms;            // Dowsing: 4
        public int Gold;             // SpoilsMap: 600
        public bool NeverRemove = true;
        public bool RemovesItself;   // SpoilsMap removes itself on completion
    }

    /// <summary>#5.173 Task 1: registry over every CardType.Quest card in sts2.dll.</summary>
    public static class QuestCardSemanticRegistry
    {
        public const int ExpectedQuestCardCount = 4;

        static readonly Dictionary<string, QuestCardProfile> _byId =
            new Dictionary<string, QuestCardProfile>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, QuestCardProfile> _byType =
            new Dictionary<string, QuestCardProfile>(StringComparer.OrdinalIgnoreCase);
        static readonly List<QuestCardProfile> _all = new List<QuestCardProfile>();

        static QuestCardSemanticRegistry()
        {
            Add(new QuestCardProfile
            {
                Id = "BYRDONIS_EGG",
                TypeName = "ByrdonisEgg",
                DisplayName = "多尼斯异鸟蛋",
                Kind = QuestKind.ByrdonisEgg,
                Goal = "在休息处孵化 (HatchRestSiteOption)",
                Reward = "BYRDPIP 伙伴遗物 + BYRD_SWOOP;6 次 Swoop 后 Evolve 成 BYRDINE",
                NeverRemove = true
            });
            Add(new QuestCardProfile
            {
                Id = "DOWSING",
                TypeName = "Dowsing",
                DisplayName = "探寻",
                Kind = QuestKind.Dowsing,
                Goal = "进入 4 个 ? (Unknown) 房间",
                Reward = "转化为 ABUNDANCE(富足):任选 3 张已升级 Power 免费入手",
                Rooms = 4,
                NeverRemove = true
            });
            Add(new QuestCardProfile
            {
                Id = "LANTERN_KEY",
                TypeName = "LanternKey",
                DisplayName = "灯火钥匙",
                Kind = QuestKind.LanternKey,
                Goal = "在下一个 Act 的 ? (Unknown) 房间解锁特殊事件",
                Reward = "ModifyNextEvent 专属事件",
                NeverRemove = true
            });
            Add(new QuestCardProfile
            {
                Id = "SPOILS_MAP",
                TypeName = "SpoilsMap",
                DisplayName = "藏宝图",
                Kind = QuestKind.SpoilsMap,
                Goal = "走到下一 Act 地图上被标记的节点 (MapPoint.Quests)",
                Reward = "+600 金币,完成后自动移除",
                Gold = 600,
                NeverRemove = true,
                RemovesItself = true
            });
        }

        static void Add(QuestCardProfile p)
        {
            if (p == null || string.IsNullOrEmpty(p.Id)) return;
            _byId[p.Id] = p;
            if (!string.IsNullOrEmpty(p.TypeName)) _byType[p.TypeName] = p;
            _all.Add(p);
        }

        public static int Count { get { return _all.Count; } }
        public static IList<QuestCardProfile> All { get { return _all; } }

        public static QuestCardProfile Get(string cardId)
        {
            if (string.IsNullOrEmpty(cardId)) return null;
            string norm = NormalizeQuestId(cardId);
            QuestCardProfile p;
            if (_byId.TryGetValue(norm, out p)) return p;
            if (_byId.TryGetValue(cardId, out p)) return p;
            return null;
        }

        public static QuestCardProfile Get(CardModel card)
        {
            if (card == null) return null;
            try
            {
                if (card.Id != null) return Get(card.Id.Entry);
            }
            catch { }
            try
            {
                QuestCardProfile p;
                if (_byType.TryGetValue(card.GetType().Name, out p)) return p;
            }
            catch { }
            return null;
        }

        public static bool IsRegistered(string cardId) { return Get(cardId) != null; }

        /// <summary>True for any CardType.Quest card (registered or not, e.g. MOCK_QUEST_CARD).</summary>
        public static bool IsQuestType(CardModel card)
        {
            if (card == null) return false;
            try { return card.Type == CardType.Quest; }
            catch { return false; }
        }

        public static bool IsQuestCard(CardModel card) { return Get(card) != null; }

        /// <summary>Audit hook: every Quest id in sts2.dll must be registered (excludes the mock).</summary>
        public static List<string> FindUnclassified(IEnumerable<string> ids)
        {
            var missing = new List<string>();
            if (ids == null) return missing;
            foreach (string id in ids)
            {
                if (string.IsNullOrEmpty(id)) continue;
                if (id.IndexOf("MOCK", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (Get(id) == null) missing.Add(id);
            }
            return missing;
        }

        public static string NormalizeQuestId(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string s = raw.Trim().ToUpperInvariant();
            int dot = s.LastIndexOf('.');
            if (dot >= 0 && dot + 1 < s.Length) s = s.Substring(dot + 1);
            return s;
        }

        // ---------------------------------------------------------------- live run state helpers

        public static IList<CardModel> SafeDeck(Player p)
        {
            var outp = new List<CardModel>();
            if (p == null) return outp;
            try
            {
                CardPile deck = p.Deck;
                if (deck == null || deck.Cards == null) return outp;
                for (int i = 0; i < deck.Cards.Count; i++)
                {
                    if (deck.Cards[i] != null) outp.Add(deck.Cards[i]);
                }
            }
            catch { }
            return outp;
        }

        public static bool DeckHasQuest(Player p, QuestKind kind)
        {
            IList<CardModel> deck = SafeDeck(p);
            for (int i = 0; i < deck.Count; i++)
            {
                QuestCardProfile prof = Get(deck[i]);
                if (prof != null && prof.Kind == kind) return true;
            }
            return false;
        }

        public static bool DeckHasAnyQuest(Player p)
        {
            IList<CardModel> deck = SafeDeck(p);
            for (int i = 0; i < deck.Count; i++)
            {
                if (IsQuestType(deck[i])) return true;
            }
            return false;
        }

        public static int CountDeckQuests(Player p)
        {
            int n = 0;
            IList<CardModel> deck = SafeDeck(p);
            for (int i = 0; i < deck.Count; i++)
            {
                if (IsQuestType(deck[i])) n++;
            }
            return n;
        }

        public static bool HasRelic(Player p, string relicTypeName)
        {
            return FindRelic(p, relicTypeName) != null;
        }

        public static RelicModel FindRelic(Player p, string relicTypeName)
        {
            if (p == null || string.IsNullOrEmpty(relicTypeName)) return null;
            try
            {
                var relics = p.Relics;
                if (relics != null)
                {
                    for (int i = 0; i < relics.Count; i++)
                    {
                        RelicModel r = relics[i];
                        if (r == null) continue;
                        if (string.Equals(r.GetType().Name, relicTypeName, StringComparison.OrdinalIgnoreCase)) return r;
                        try
                        {
                            if (r.Id != null && string.Equals(r.Id.Entry, relicTypeName, StringComparison.OrdinalIgnoreCase)) return r;
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return null;
        }

        static int ReadIntProperty(object target, string propName, int fallback)
        {
            if (target == null) return fallback;
            try
            {
                PropertyInfo p = target.GetType().GetProperty(propName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p == null) return fallback;
                object v = p.GetValue(target, null);
                if (v == null) return fallback;
                return Convert.ToInt32(v);
            }
            catch { return fallback; }
        }

        static bool ReadBoolProperty(object target, string propName)
        {
            if (target == null) return false;
            try
            {
                PropertyInfo p = target.GetType().GetProperty(propName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p == null) return false;
                object v = p.GetValue(target, null);
                return v is bool && (bool)v;
            }
            catch { return false; }
        }

        /// <summary>Dowsing.RoomsEntered (0 when the card is absent).</summary>
        public static int DowsingRoomsEntered(Player p)
        {
            IList<CardModel> deck = SafeDeck(p);
            for (int i = 0; i < deck.Count; i++)
            {
                QuestCardProfile prof = Get(deck[i]);
                if (prof == null || prof.Kind != QuestKind.Dowsing) continue;
                int v = ReadIntProperty(deck[i], "RoomsEntered", 0);
                return Math.Max(0, Math.Min(prof.Rooms, v));
            }
            return 0;
        }

        /// <summary>Rooms still needed: max(1, 4 - RoomsEntered) while Dowsing is held, else 0.</summary>
        public static int DowsingRoomsRemaining(Player p)
        {
            if (!DeckHasQuest(p, QuestKind.Dowsing)) return 0;
            return Math.Max(1, 4 - DowsingRoomsEntered(p));
        }

        /// <summary>Byrdpip.SwoopsPlayed (0 when the relic is absent).</summary>
        public static int ByrdpipSwoopsPlayed(Player p)
        {
            RelicModel pip = FindRelic(p, "Byrdpip");
            if (pip == null) return 0;
            return ReadIntProperty(pip, "SwoopsPlayed", ReadIntProperty(pip, "DisplayAmount", 0));
        }

        /// <summary>Byrdpip evolves after 6 ByrdSwoop plays (verified: EvolveRestSiteOption).</summary>
        public static bool ByrdpipReadyToEvolve(Player p)
        {
            if (HasRelic(p, "Byrdine")) return false;
            return ByrdpipSwoopsPlayed(p) >= 6;
        }

        public static bool HasByrdpip(Player p) { return HasRelic(p, "Byrdpip"); }

        /// <summary>Girya: 3 lifts per run (LiftRestSiteOption stops being offered afterwards).</summary>
        public static int GiryaLiftsRemaining(Player p)
        {
            RelicModel g = FindRelic(p, "Girya");
            if (g == null) return 0;
            int lifted = ReadIntProperty(g, "TimesLifted", 0);
            return Math.Max(0, 3 - lifted);
        }

        /// <summary>PumpkinCandle is "extinguished" when its KindleCount has been spent.</summary>
        public static bool PumpkinCandleExtinguished(Player p)
        {
            RelicModel c = FindRelic(p, "PumpkinCandle");
            if (c == null) return false;
            return ReadIntProperty(c, "KindleCount", 0) <= 0;
        }

        public static double GetWuppyHpRatio(Player p)
        {
            RelicModel w = FindRelic(p, "Wuppy");
            if (w == null) return 1.0;
            int max = ReadIntProperty(w, "MaxHp", 0);
            if (max <= 0) return 1.0;
            int cur = ReadIntProperty(w, "CurrentHp", max);
            if (cur <= 0) return 0.0;
            if (cur >= max) return 1.0;
            return (double)cur / (double)max;
        }

        public static bool HasWuppyNeedsRestore(Player p)
        {
            RelicModel w = FindRelic(p, "Wuppy");
            if (w == null) return false;
            int max = ReadIntProperty(w, "MaxHp", 0);
            int cur = ReadIntProperty(w, "CurrentHp", max);
            return max > 0 && cur < max;
        }

        public static bool HasMiniatureTent(Player p) { return HasRelic(p, "MiniatureTent"); }
    }

    // ============================================================================================
    // Task 2.3 — map routing. Pure: unit tests can assert exact node preference without a scene.
    // ============================================================================================

    public sealed class QuestMapContext
    {
        public int ActIndex;
        public bool DowsingActive;
        public int DowsingRoomsRemaining;
        public bool LanternKeyActive;
        public bool EggUnhatched;
        public bool ByrdpipReady;
        public bool SpoilsJustCollected;
        public bool NodeHasSpoilsQuest;
        public bool NodeMatchesSpoilsCoord;
        public double TeamMinHpRatio = 1.0;
        public bool LowHp;
        /// <summary>Player whose deck holds the SpoilsMap card (used to read SpoilsCoord).</summary>
        public Player SpoilsHolder;

        public QuestMapContext Clone()
        {
            var c = new QuestMapContext();
            c.ActIndex = ActIndex;
            c.DowsingActive = DowsingActive;
            c.DowsingRoomsRemaining = DowsingRoomsRemaining;
            c.LanternKeyActive = LanternKeyActive;
            c.EggUnhatched = EggUnhatched;
            c.ByrdpipReady = ByrdpipReady;
            c.SpoilsJustCollected = SpoilsJustCollected;
            c.NodeHasSpoilsQuest = NodeHasSpoilsQuest;
            c.NodeMatchesSpoilsCoord = NodeMatchesSpoilsCoord;
            c.TeamMinHpRatio = TeamMinHpRatio;
            c.LowHp = LowHp;
            c.SpoilsHolder = SpoilsHolder;
            return c;
        }
    }

    public static class QuestMapRouting
    {
        public const double SpoilsNodeBonus = 180.0;
        public const double DowsingBonusEarly = 45.0;
        public const double DowsingBonusLate = 65.0;
        public const double LanternKeyBonus = 40.0;
        public const double EggRestSiteBonus = 35.0;
        public const double ByrdpipEvolveRestSiteBonus = 45.0;
        public const double PostSpoilsShopBonus = 18.0;

        /// <summary>Reads BOTH players' decks + relics into a routing context.</summary>
        public static QuestMapContext BuildContext(Player p1, Player p2, IRunState run)
        {
            var ctx = new QuestMapContext();
            if (run != null)
            {
                try { ctx.ActIndex = run.CurrentActIndex; }
                catch { ctx.ActIndex = 0; }
            }
            ctx.DowsingActive = QuestCardSemanticRegistry.DeckHasQuest(p1, QuestKind.Dowsing)
                || QuestCardSemanticRegistry.DeckHasQuest(p2, QuestKind.Dowsing);
            int roomsLeft1 = QuestCardSemanticRegistry.DowsingRoomsRemaining(p1);
            int roomsLeft2 = QuestCardSemanticRegistry.DowsingRoomsRemaining(p2);
            ctx.DowsingRoomsRemaining = roomsLeft1 > 0 ? roomsLeft1 : roomsLeft2;
            ctx.LanternKeyActive = QuestCardSemanticRegistry.DeckHasQuest(p1, QuestKind.LanternKey)
                || QuestCardSemanticRegistry.DeckHasQuest(p2, QuestKind.LanternKey);
            ctx.EggUnhatched = QuestCardSemanticRegistry.DeckHasQuest(p1, QuestKind.ByrdonisEgg)
                || QuestCardSemanticRegistry.DeckHasQuest(p2, QuestKind.ByrdonisEgg);
            bool pipReady = QuestCardSemanticRegistry.ByrdpipReadyToEvolve(p1)
                || QuestCardSemanticRegistry.ByrdpipReadyToEvolve(p2);
            ctx.ByrdpipReady = pipReady;
            // A hatched egg leaves Byrdpip in the relic bar; RestSite is still the evolution door.
            if (!ctx.EggUnhatched && QuestCardSemanticRegistry.HasByrdpip(p1)) ctx.EggUnhatched = false;
            return ctx;
        }

        /// <summary>Pure node bonus for one map node type (see the constants above).</summary>
        public static double ScoreQuestMapNodeBonus(QuestMapContext ctx, string pointType)
        {
            if (ctx == null || string.IsNullOrEmpty(pointType)) return 0.0;
            double bonus = 0.0;
            string pt = pointType;

            bool isSpoilsNode = ctx.NodeHasSpoilsQuest || ctx.NodeMatchesSpoilsCoord;
            if (isSpoilsNode)
            {
                // 600 gold buys 2-3 relics + removals at the next shop: worth more than any single
                // normal node. Still refuse to walk into a lethal Elite while the party is low.
                if (ctx.LowHp && string.Equals(pt, "Elite", StringComparison.OrdinalIgnoreCase)) bonus += 40.0;
                else bonus += SpoilsNodeBonus;
            }

            if (string.Equals(pt, "Unknown", StringComparison.OrdinalIgnoreCase))
            {
                if (ctx.DowsingActive)
                {
                    bonus += ctx.DowsingRoomsRemaining > 0 && ctx.DowsingRoomsRemaining <= 2
                        ? DowsingBonusLate
                        : DowsingBonusEarly;
                }
                if (ctx.LanternKeyActive && ctx.ActIndex >= 1) bonus += LanternKeyBonus;
            }

            if (string.Equals(pt, "RestSite", StringComparison.OrdinalIgnoreCase))
            {
                if (ctx.EggUnhatched) bonus += EggRestSiteBonus;
                if (ctx.ByrdpipReady) bonus += ByrdpipEvolveRestSiteBonus;
            }

            if (ctx.SpoilsJustCollected && string.Equals(pt, "Shop", StringComparison.OrdinalIgnoreCase))
            {
                bonus += PostSpoilsShopBonus;
            }
            return bonus;
        }

        // ------------------------------------------------------------------ MapPoint plumbing

        public static bool NodeHasSpoilsQuest(MapPoint pt)
        {
            if (pt == null) return false;
            try
            {
                var quests = pt.Quests;
                if (quests == null) return false;
                for (int i = 0; i < quests.Count; i++)
                {
                    CardModel qc = quests[i] as CardModel;
                    QuestCardProfile prof = QuestCardSemanticRegistry.Get(qc);
                    if (prof != null && prof.Kind == QuestKind.SpoilsMap) return true;
                }
            }
            catch { }
            return false;
        }

        public static string NodeQuestsSummary(MapPoint pt)
        {
            if (pt == null) return "";
            try
            {
                var quests = pt.Quests;
                if (quests == null || quests.Count == 0) return "";
                var parts = new List<string>();
                for (int i = 0; i < quests.Count; i++)
                {
                    CardModel q = quests[i] as CardModel;
                    if (q == null || q.Id == null) continue;
                    parts.Add(q.Id.Entry);
                }
                return string.Join(",", parts.ToArray());
            }
            catch { return ""; }
        }

        static int ReadCoordField(object coord, string fieldName, string propName, int fallback)
        {
            if (coord == null) return fallback;
            try
            {
                FieldInfo f = coord.GetType().GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null)
                {
                    object v = f.GetValue(coord);
                    if (v != null) return Convert.ToInt32(v);
                }
                PropertyInfo p = coord.GetType().GetProperty(propName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p != null)
                {
                    object v = p.GetValue(coord, null);
                    if (v != null) return Convert.ToInt32(v);
                }
            }
            catch { }
            return fallback;
        }

        /// <summary>Node coord (col,row) via the private MapPoint.coord field.</summary>
        public static bool TryGetNodeCoord(MapPoint pt, out int col, out int row)
        {
            col = -1; row = -1;
            if (pt == null) return false;
            try
            {
                FieldInfo f = typeof(MapPoint).GetField("coord", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f == null) return false;
                object coord = f.GetValue(pt);
                if (coord == null) return false;
                col = ReadCoordField(coord, "col", "Col", -1);
                row = ReadCoordField(coord, "row", "Row", -1);
                return col >= 0 && row >= 0;
            }
            catch { return false; }
        }

        /// <summary>True when this node is the node SpoilsMap marked in the CURRENT act.</summary>
        public static bool NodeMatchesSpoilsCoord(MapPoint pt, Player holder, int actIndex)
        {
            if (pt == null || holder == null) return false;
            IList<CardModel> deck = QuestCardSemanticRegistry.SafeDeck(holder);
            for (int i = 0; i < deck.Count; i++)
            {
                QuestCardProfile prof = QuestCardSemanticRegistry.Get(deck[i]);
                if (prof == null || prof.Kind != QuestKind.SpoilsMap) continue;
                CardModel spoils = deck[i];
                int spoilsAct = -1;
                try
                {
                    PropertyInfo actProp = spoils.GetType().GetProperty("SpoilsActIndex");
                    if (actProp != null)
                    {
                        object v = actProp.GetValue(spoils, null);
                        if (v != null) spoilsAct = Convert.ToInt32(v);
                    }
                }
                catch { }
                if (actIndex >= 0 && spoilsAct >= 0 && spoilsAct != actIndex) continue;
                object coord = null;
                try
                {
                    PropertyInfo coordProp = spoils.GetType().GetProperty("SpoilsCoord");
                    if (coordProp != null) coord = coordProp.GetValue(spoils, null);
                }
                catch { }
                if (coord == null) continue;
                int cCol = ReadCoordField(coord, "col", "Col", -1);
                int cRow = ReadCoordField(coord, "row", "Row", -1);
                int nCol, nRow;
                if (!TryGetNodeCoord(pt, out nCol, out nRow)) continue;
                if (cCol == nCol && cRow == nRow) return true;
            }
            return false;
        }

        /// <summary>Game-side helper: contexts + MapPoint in one call (returns the bonus only).</summary>
        public static double ScoreQuestMapNodeBonus(QuestMapContext ctx, MapPoint pt)
        {
            if (ctx == null || pt == null) return 0.0;
            string pt2 = "";
            try { pt2 = pt.PointType.ToString(); } catch { }
            QuestMapContext local = ctx.Clone();
            local.NodeHasSpoilsQuest = NodeHasSpoilsQuest(pt);
            local.NodeMatchesSpoilsCoord = false;
            if (!local.NodeHasSpoilsQuest && local.SpoilsHolder != null)
            {
                try { local.NodeMatchesSpoilsCoord = NodeMatchesSpoilsCoord(pt, local.SpoilsHolder, local.ActIndex); }
                catch { local.NodeMatchesSpoilsCoord = false; }
            }
            return ScoreQuestMapNodeBonus(local, pt2);
        }
    }

    // ============================================================================================
    // Task 3 — one shared pure evaluator for all 11 RestSiteOption kinds (P1 + P2).
    // ============================================================================================

    public sealed class RestSiteOptionCandidate
    {
        public int Index;
        public string Kind;        // normalized: heal/mend/smith/hatch/evolve/lift/dig/cook/kindle/clone/restore
        public string RawKind;     // original label (kept for blacklist keys + logging)
        public string OptionId;    // HEAL/MEND/... when available
        public bool IsEnabled = true;

        public RestSiteOptionCandidate() { }

        public RestSiteOptionCandidate(int index, string kind, bool enabled)
        {
            Index = index;
            Kind = kind;
            RawKind = kind;
            IsEnabled = enabled;
        }
    }

    public sealed class RestSiteState
    {
        public bool HasByrdonisEgg;
        public bool ByrdpipReadyToEvolve;
        public bool HasByrdpip;
        public int GiryaLiftsRemaining;
        public bool HasShovel;
        public bool HasMeatCleaver;
        public bool PumpkinCandleExtinguished;
        public bool WuppyNeedsRestore;
        public double WuppyHpRatio = 1.0;
        public bool HasMiniatureTent;
        public bool TeammateExists;
        public int DeckSize;
        public int DeckJunkCount;   // curses/status/basic Strike-Defend: Cook food

        public static RestSiteState Empty()
        {
            return new RestSiteState();
        }
    }

    public static class RestSiteDecisionEvaluator
    {
        /// <summary>All 11 concrete RestSiteOption kinds verified in sts2.dll.</summary>
        public static readonly string[] KnownKinds = new string[]
        {
            "heal", "mend", "smith", "hatch", "evolve", "lift",
            "dig", "cook", "kindle", "clone", "restore"
        };

        public static int ExpectedOptionKindCount { get { return KnownKinds.Length; } }

        public static bool IsKnownKind(string kind)
        {
            if (string.IsNullOrEmpty(kind)) return false;
            string k = kind.Trim().ToLowerInvariant();
            for (int i = 0; i < KnownKinds.Length; i++)
            {
                if (KnownKinds[i] == k) return true;
            }
            return false;
        }

        /// <summary>Type-name -> canonical kind (GetRestOptionSemantic's pure core).</summary>
        public static string NormalizeKind(string typeNameOrKind)
        {
            if (string.IsNullOrEmpty(typeNameOrKind)) return "unknown";
            string s = typeNameOrKind.Trim();
            string lower = s.ToLowerInvariant();
            for (int i = 0; i < KnownKinds.Length; i++)
            {
                if (KnownKinds[i] == lower) return lower;
            }
            // Type names are "<Kind>RestSiteOption"; match exact prefix before "restsiteoption" only,
            // never broad StartsWith (which misclassifies e.g. SmithForgeRestSiteOption as vanilla "smith").
            if (lower.EndsWith("restsiteoption", StringComparison.Ordinal))
            {
                string core = lower.Substring(0, lower.Length - "restsiteoption".Length);
                for (int i = 0; i < KnownKinds.Length; i++)
                {
                    if (KnownKinds[i] == core) return core;
                }
            }
            return "unknown";
        }

        /// <summary>OptionId ("HEAL"/"MEND"/...) -> canonical kind.</summary>
        public static string NormalizeKindFromOptionId(string optionId)
        {
            if (string.IsNullOrEmpty(optionId)) return "unknown";
            string k = optionId.Trim().ToLowerInvariant();
            if (k == "upgrade") return "smith";
            return IsKnownKind(k) ? k : "unknown";
        }

        /// <summary>Audit hook: every RestSiteOption type name must map to a known kind.</summary>
        public static List<string> FindUnclassifiedTypeNames(IEnumerable<string> typeNames)
        {
            var missing = new List<string>();
            if (typeNames == null) return missing;
            foreach (string tn in typeNames)
            {
                if (string.IsNullOrEmpty(tn)) continue;
                if (NormalizeKind(tn) == "unknown") missing.Add(tn);
            }
            return missing;
        }

        public static RestSiteState ReadState(Player actor, Player teammate)
        {
            var st = new RestSiteState();
            if (actor == null) return st;
            try
            {
                st.HasByrdonisEgg = QuestCardSemanticRegistry.DeckHasQuest(actor, QuestKind.ByrdonisEgg);
                st.ByrdpipReadyToEvolve = QuestCardSemanticRegistry.ByrdpipReadyToEvolve(actor);
                st.HasByrdpip = QuestCardSemanticRegistry.HasByrdpip(actor);
                st.GiryaLiftsRemaining = QuestCardSemanticRegistry.GiryaLiftsRemaining(actor);
                st.HasShovel = QuestCardSemanticRegistry.HasRelic(actor, "Shovel");
                st.HasMeatCleaver = QuestCardSemanticRegistry.HasRelic(actor, "MeatCleaver");
                st.PumpkinCandleExtinguished = QuestCardSemanticRegistry.PumpkinCandleExtinguished(actor);
                st.WuppyNeedsRestore = QuestCardSemanticRegistry.HasWuppyNeedsRestore(actor);
                st.WuppyHpRatio = QuestCardSemanticRegistry.GetWuppyHpRatio(actor);
                st.HasMiniatureTent = QuestCardSemanticRegistry.HasMiniatureTent(actor);
                st.TeammateExists = teammate != null;
                IList<CardModel> deck = QuestCardSemanticRegistry.SafeDeck(actor);
                st.DeckSize = deck.Count;
                int junk = 0;
                for (int i = 0; i < deck.Count; i++)
                {
                    CardModel c = deck[i];
                    if (c == null) continue;
                    try
                    {
                        if (c.Type == CardType.Curse || c.Type == CardType.Status) junk++;
                    }
                    catch { }
                    string u = c.Id != null ? (c.Id.Entry ?? "").ToUpperInvariant() : "";
                    if (u.StartsWith("STRIKE", StringComparison.Ordinal) || u.StartsWith("DEFEND", StringComparison.Ordinal)) junk++;
                }
                st.DeckJunkCount = junk;
            }
            catch { }
            return st;
        }

        /// <summary>
        /// Best single upgrade in the deck, 0..35 - feeds the Smith option.
        /// #5.176: driven by the real OnUpgrade diff (CardUpgradeDiffEvaluator) so a genuine
        /// transformation smith (Apotheosis / Corruption / TrueGrit / WellLaidPlans / Afterimage)
        /// clearly outranks a plain +3-damage basic Strike. Rarity/type remain a small tie-break.
        /// </summary>
        public static double EstimateBestUpgradeValue(Player actor)
        {
            if (actor == null) return 0.0;
            double best = 0.0;
            RunState rs = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
            IList<CardModel> deck = QuestCardSemanticRegistry.SafeDeck(actor);
            for (int i = 0; i < deck.Count; i++)
            {
                CardModel c = deck[i];
                if (c == null) continue;
                try
                {
                    if (!c.IsUpgradable || c.IsUpgraded) continue;
                    if (c.Type == CardType.Quest || c.Type == CardType.Curse || c.Type == CardType.Status) continue;

                    double real = CardUpgradeDiffEvaluator.UpgradeQualityScore(
                        CardUpgradeDiffEvaluator.GetDiff(c), c, actor, rs);
                    if (real <= 0.0) continue;

                    double typeBias = 0.0;
                    if (c.Type == CardType.Power) typeBias = 3.0;
                    else if (c.Rarity == CardRarity.Rare) typeBias = 2.0;
                    else if (c.Rarity == CardRarity.Basic) typeBias = -1.0;

                    double v = Math.Min(35.0, real + typeBias);
                    if (v > best) best = v;
                }
                catch { continue; }
            }
            return Math.Min(35.0, best);
        }

        /// <summary>
        /// THE shared pure evaluator. Higher = better. -1000 means "not available / must not pick".
        /// </summary>
        public static double ScoreRestSiteOption(
            string optionKind,
            Player actor,
            Player teammate,
            IRunState runState,
            double selfHpRatio,
            double teammateHpRatio,
            int upgradableCount,
            double bestUpgradeValue,
            bool isBeforeBoss = false,
            int selfCurrentHp = -1)
        {
            RestSiteState st = ReadState(actor, teammate);
            if (teammate != null) st.TeammateExists = true;
            if (!isBeforeBoss) isBeforeBoss = IsBossAhead(runState);
            if (selfCurrentHp <= 0 && actor != null && actor.Creature != null)
                selfCurrentHp = actor.Creature.CurrentHp;
            int restActIdx = (runState != null) ? runState.CurrentActIndex : 0;
            return ScoreRestSiteOptionWithState(optionKind, st, selfHpRatio, teammateHpRatio,
                upgradableCount, bestUpgradeValue, isBeforeBoss, selfCurrentHp, restActIdx);
        }

        /// <summary>
        /// #5.186 Task 2: is the campfire the last node before the act boss? True when the current map
        /// point only leads to a Boss node (or leads nowhere, i.e. we sit on the final row). Fails
        /// closed, so an unknown map state never inflates a Heal.
        /// </summary>
        public static bool IsBossAhead(IRunState runState)
        {
            try
            {
                if (runState == null) return false;
                MapPoint cur = runState.CurrentMapPoint;
                if (cur == null) return false;
                var children = cur.Children;
                if (children == null || children.Count == 0) return true;   // final row: boss is next
                foreach (MapPoint ch in children)
                {
                    if (ch == null) continue;
                    try { if (ch.PointType.ToString() == "Boss") return true; } catch { }
                }
                return false;
            }
            catch { return false; }
        }

        public static double ScoreRestSiteOptionWithState(
            string optionKind,
            RestSiteState st,
            double selfHpRatio,
            double teammateHpRatio,
            int upgradableCount,
            double bestUpgradeValue,
            bool isBeforeBoss = false,
            int selfCurrentHp = -1,
            int actIndex = 0,
            int missingHp = -1,
            int fullHealAmount = -1,
            bool isCoopParty = false)
        {
            string kind = NormalizeKind(optionKind);
            if (st == null) st = RestSiteState.Empty();
            if (selfHpRatio < 0.0) selfHpRatio = 0.0;
            if (selfHpRatio > 1.0) selfHpRatio = 1.0;
            if (teammateHpRatio < 0.0) teammateHpRatio = 0.0;
            if (teammateHpRatio > 1.0) teammateHpRatio = 1.0;

            double s;
            switch (kind)
            {
                case "heal":
                    // Directive #5.186 Task 2 & #5.239 Task 3.1:
                    // Act 1 keeps #5.186 aggressive Smith priority intact.
                    // Act 2+ (actIndex >= 1):
                    //   - Before Boss (isBeforeBoss) with selfHpRatio <= 0.58: Heal >= 108.0 (beats S-tier Smith 100.0).
                    //   - Mid-act (!isBeforeBoss) with selfHpRatio <= 0.45: Heal >= 96.0 (yields only to S-tier transformation Smith).
                    s = 34.0 + (1.0 - selfHpRatio) * 60.0;
                    if (isBeforeBoss)
                    {
                        if (selfHpRatio <= 0.45) s += 24.0;   // Heal > ordinary Smith (80)
                        if (selfHpRatio <= 0.35) s += 14.0;   // Heal > S-tier Smith (100)
                        if (actIndex == 1 && selfHpRatio <= 0.66)
                        {
                            s = Math.Max(s, 108.0 + (0.66 - selfHpRatio) * 40.0);
                        }
                        if (actIndex >= 2 && isBeforeBoss)
                        {
                            if (selfHpRatio <= 0.65)
                                s = Math.Max(s, 108.0 + (0.72 - selfHpRatio) * 40.0);
                            else if (selfHpRatio <= 0.72)
                                s = Math.Max(s, 96.0 + (0.72 - selfHpRatio) * 35.0);
                        }
                    }
                    else
                    {
                        if (selfHpRatio <= 0.38)
                        {
                            s += 14.0;
                        }
                        if (actIndex >= 1 && selfHpRatio <= 0.45)
                        {
                            s = Math.Max(s + 16.0, 96.0 + (0.45 - selfHpRatio) * 20.0);
                            // Keep top S-tier transformation upgrades (~100) slightly ahead at 45% edge,
                            // while < 40% swings strictly toward survival.
                            if (selfHpRatio > 0.40 && s >= 99.0) s = 97.5;
                        }
                    }
                    if (selfHpRatio <= 0.32 || (selfCurrentHp > 0 && selfCurrentHp <= 22)) s += 45.0;
                    // #5.240 & #5.274 Task 1.2 & v1.6.0-routeA-pr3: Anti-overflow & co-op calibrated Heal suppression
                    // aligned with AlphaDefectMacroEngine.ShouldBlockRestHealForSmith.
                    bool blockOverflow = isCoopParty
                        ? (missingHp >= 0 && fullHealAmount > 0 && missingHp < fullHealAmount * 0.25)
                        : ((selfHpRatio >= 0.75) || (missingHp >= 0 && fullHealAmount > 0 && missingHp < fullHealAmount * 0.50));
                    bool blockCoopCalibrated = false;
                    if (isCoopParty)
                    {
                        if (actIndex <= 0)
                        {
                            if ((!isBeforeBoss && selfHpRatio >= 0.65) || (isBeforeBoss && selfHpRatio >= 0.75))
                            {
                                blockCoopCalibrated = true;
                            }
                        }
                        else
                        {
                            double beforeBossSuppressCeiling = (actIndex >= 2) ? 0.88 : 0.82;
                            if ((!isBeforeBoss && selfHpRatio >= 0.70) || (isBeforeBoss && selfHpRatio >= beforeBossSuppressCeiling))
                            {
                                blockCoopCalibrated = true;
                            }
                        }
                    }
                    if ((blockOverflow || blockCoopCalibrated) && upgradableCount > 0)
                    {
                        s = Math.Min(s, 35.0);
                    }
                    else if (isCoopParty)
                    {
                        // PR-A5: smooth missing-HP co-op transition instead of an unconditional 86.0 floor.
                        // At hpRatio >= 0.55 high-value Smith (78~95) wins naturally; at hpRatio <= 0.45
                        // survival Heal remains high priority (and <= 0.40 cleanly outscores Smith).
                        double coopSmoothFloor;
                        if (selfHpRatio <= 0.45)
                        {
                            coopSmoothFloor = 94.0 + (0.45 - selfHpRatio) * 140.0;
                        }
                        else if (selfHpRatio < 0.55)
                        {
                            double t = (0.55 - selfHpRatio) / 0.10;
                            coopSmoothFloor = 76.0 + t * 18.0;
                        }
                        else
                        {
                            coopSmoothFloor = Math.Max(48.0, 76.0 - (selfHpRatio - 0.55) * 90.0);
                        }
                        s = Math.Max(s, coopSmoothFloor);
                    }
                    break;

                case "mend":
                    // Directive #5.174 Task 1.1 - `mend` heals the TEAMMATE, never the owner.
                    // Verified from sts2.dll IL (MendRestSiteOption.OnSelect): the only heal call is
                    // `CreatureCmd.Heal(target.Creature, GetHealAmount(target))` where `target` comes
                    // from `PlayerChoiceResult.AsPlayerId()` and the local branch explicitly leaves
                    // `<target>` null, so the owner gains exactly ZERO HP by mending.
                    //
                    // Before #5.174 the score was `60 + (1-mateHp)*100` with only a -25 nudge when
                    // self <= 0.35, so a 0.47-HP P2 (mend 113.0) beat Heal (91.3) and a 0.56-HP P1
                    // (mend 104.0) beat Smith too: two bleeding players would mend each other and
                    // never heal. The four gates below make that structurally impossible.
                    if (!st.TeammateExists) return -1000.0;
                    if (selfHpRatio < 0.68) return -1000.0;            // I need the campfire myself
                    if (teammateHpRatio >= 0.55) return -1000.0;       // partner is not in danger
                    if ((selfHpRatio - teammateHpRatio) < 0.20) return -1000.0;  // too close: at most one side can ever mend
                    s = 55.0 + (0.60 - teammateHpRatio) * 140.0;
                    if (teammateHpRatio <= 0.35) s += 35.0;
                    break;

                case "smith":
                    if (upgradableCount <= 0) return -1000.0;
                    s = 50.0 + 20.0;
                    if (bestUpgradeValue > 0.0) s += Math.Min(30.0, bestUpgradeValue);
                    break;

                case "hatch":
                    if (!st.HasByrdonisEgg) return -1000.0;
                    if (selfHpRatio < 0.40) return -1000.0;   // only yields to emergency Heal/Mend
                    s = 120.0;
                    break;

                case "evolve":
                    if (!st.ByrdpipReadyToEvolve) return -1000.0;
                    if (selfHpRatio < 0.40) return -1000.0;
                    s = 118.0;
                    break;

                case "kindle":
                    if (!st.PumpkinCandleExtinguished) return -1000.0;
                    if (selfHpRatio < 0.45) return -400.0;
                    // +1 Energy/turn for 5 combats: an S-tier tempo investment.
                    s = 116.0;
                    break;

                case "lift":
                    if (st.GiryaLiftsRemaining <= 0) return -1000.0;
                    if (selfHpRatio < 0.50) return -500.0;
                    // Permanent +1 Strength, 3 times per run.
                    s = 90.0;
                    break;

                case "dig":
                    if (!st.HasShovel) return -1000.0;
                    if (selfHpRatio < 0.55) return -300.0;
                    // A free random relic - above a weak Smith, below a top-tier one.
                    s = 85.0;
                    break;

                case "cook":
                    if (!st.HasMeatCleaver) return -1000.0;
                    if (selfHpRatio < 0.55) return -200.0;
                    // Remove one deck card AND gain MaxHp; better the junkier the deck is.
                    s = 78.0 + Math.Min(12.0, st.DeckJunkCount * 2.0);
                    break;

                case "clone":
                    if (selfHpRatio < 0.55) return -200.0;
                    // Duplicate one card: strong but redundant when HP is the binding constraint.
                    s = 70.0;
                    break;

                case "restore":
                    if (!st.WuppyNeedsRestore) return -1000.0;
                    if (selfHpRatio < 0.45) return -300.0;
                    if ((!isBeforeBoss && st.WuppyHpRatio >= 0.55) || (isBeforeBoss && st.WuppyHpRatio >= 0.65))
                    {
                        s = 28.0;
                    }
                    else if (st.WuppyHpRatio <= 0.35)
                    {
                        s = isBeforeBoss ? 96.0 : 92.0;
                    }
                    else
                    {
                        s = 68.0;
                    }
                    break;

                default:
                    return -1000.0;
            }

            // Bounded learned rider (clamped to +-15 by LearnedValueStore) - never flips a class.
            // #5.186: for the heal/smith/mend family the structural HP / upgrade-tier bands above are
            // only ~12-20 points wide, so the learned rider is additionally clamped to +-3 there. The
            // EMA may break a genuine tie, it may not re-open the "sleep at 45% HP" bug.
            try
            {
                double minRatio = Math.Min(selfHpRatio, teammateHpRatio);
                double rider = LearnedValueStore.GetRestOptionBonus(minRatio, kind);
                bool structural = kind == "heal" || kind == "smith" || kind == "mend";
                if (structural) rider = Math.Max(-3.0, Math.Min(3.0, rider));
                s += rider;
            }
            catch { }
            double hardHealCapRatio = (actIndex >= 2 && isBeforeBoss)
                ? 0.88
                : ((actIndex == 1 && isBeforeBoss) ? 0.82 : 0.78);
            if (kind == "heal" && selfHpRatio >= hardHealCapRatio && upgradableCount > 0 && s > 35.0)
            {
                s = 35.0;
            }
            return s;
        }

        /// <summary>Picks the best enabled candidate; returns -1 when nothing is pickable.</summary>
        public static int SelectBestIndex(
            IList<RestSiteOptionCandidate> cands,
            Player actor,
            Player teammate,
            IRunState runState,
            double selfHpRatio,
            double teammateHpRatio,
            int upgradableCount,
            double bestUpgradeValue,
            out string chosenKind,
            bool isBeforeBoss = false,
            int selfCurrentHp = -1)
        {
            chosenKind = "Option0";
            if (cands == null || cands.Count == 0) return -1;
            RestSiteState st = ReadState(actor, teammate);
            if (teammate != null) st.TeammateExists = true;
            if (!isBeforeBoss) isBeforeBoss = IsBossAhead(runState);
            if (selfCurrentHp <= 0 && actor != null && actor.Creature != null)
                selfCurrentHp = actor.Creature.CurrentHp;

            int bestIdx = -1;
            double bestScore = double.MinValue;
            int restActIdx = (runState != null) ? runState.CurrentActIndex : 0;
            int missingHp = -1;
            int fullHealAmt = -1;
            bool isCoopParty = st.TeammateExists || (runState != null && runState.Players != null && runState.Players.Count >= 2);
            if (actor != null && actor.Creature != null && actor.Creature.MaxHp > 0)
            {
                missingHp = Math.Max(0, actor.Creature.MaxHp - actor.Creature.CurrentHp);
                int hAct, hNom, hExt;
                AlphaDefect.AlphaDefectMacroObs.ComputeRestHealInfo(actor, out hAct, out hNom, out hExt);
                fullHealAmt = Math.Max(1, hNom + hExt);
            }
            for (int i = 0; i < cands.Count; i++)
            {
                RestSiteOptionCandidate c = cands[i];
                if (c == null || !c.IsEnabled) continue;
                double sc = ScoreRestSiteOptionWithState(c.Kind, st, selfHpRatio, teammateHpRatio,
                    upgradableCount, bestUpgradeValue, isBeforeBoss, selfCurrentHp, restActIdx,
                    missingHp, fullHealAmt, isCoopParty);
                if (sc <= -999.0) continue;
                if (sc > bestScore)
                {
                    bestScore = sc;
                    bestIdx = c.Index;
                    chosenKind = string.IsNullOrEmpty(c.RawKind) ? c.Kind : c.RawKind;
                }
            }
            return bestIdx;
        }

        /// <summary>MiniatureTent: "you may choose ANY number of rest-site options".</summary>
        public static bool CanPickAnotherOption(Player actor)
        {
            return QuestCardSemanticRegistry.HasMiniatureTent(actor);
        }
    }
}
