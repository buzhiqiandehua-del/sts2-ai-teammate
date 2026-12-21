// Directive #5.170 Task 3 - RelicSemanticRegistry.
//
// A single, auditable knowledge base for EVERY non-abstract, non-Deprecated RelicModel in sts2.dll
// (315 entries, see RelicSemanticsData.cs). Nothing here inspects the mod DLLs: the ids are the real
// `RelicModel.Id.Entry` values (`RELIC.<NAME>`) and the combat behaviour is read from the live
// `Player.Relics` collection, so online and offline paths agree.
//
// Two consumers:
//   * macro:  ScoreRelicForDraft(...) drives shop / treasure / boss / Neow / Ancient picks.
//   * combat: BuildCombatContext + ScoreCombatCardRelicAdjustment + ScoreTerminalRelicAdjustment
//             feed the beam search so cards are ordered around real relic windows
//             (Throwing Axe opener, Pen Nib counter, Orichalcum free Block, Kunai 3rd Attack, ...).
using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace AiTeammate
{
    public enum RelicCategory
    {
        CombatModifier,
        CounterTrigger,
        TurnEndRule,
        DamageDefense,
        EnergyDraw,
        ArchetypePayoff,
        EconomyMeta,
        AncientEnergyTradeoff,
        OneShotPickup,
        TrapOrFake
    }

    public sealed class RelicProfile
    {
        public string RelicId;
        public RelicCategory Category;
        public string[] ArchetypeTags;
        public double BaseMacroTier;
        public string Note;

        public bool HasTag(string tag)
        {
            if (ArchetypeTags == null || tag == null) return false;
            for (int i = 0; i < ArchetypeTags.Length; i++)
            {
                if (string.Equals(ArchetypeTags[i], tag, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
    }

    /// <summary>Deck/run shape used by the macro evaluator. Built once per decision.</summary>
    public sealed class RelicDeckProfile
    {
        public int DeckSize;
        public int AttackCount;
        public int SkillCount;
        public int PowerCount;
        public int CurseCount;
        public int ZeroCostCount;
        public int HighCostCount;
        public int XCostCount;
        public int ThreePlusCostCount;
        public int NonBasicDefenseCount;
        public int UpgradedCount;
        public int BasicStrikeDefendCount;
        public int StrikeCount;
        public int MultiHitCount;
        public int BlockCardCount;
        public int DrawCardCount;
        public int PotionSlotCount;
        public double AvgCost = 1.0;
        public bool HasShiv;
        public bool HasPoison;
        public bool HasDiscard;
        public bool HasExhaust;
        public bool HasOrbs;
        public bool HasOsty;
        public bool HasStar;
        public bool HasFool;
        public bool HasStrengthScaling;
        public double HpRatio = 1.0;
        public int ActIndex;
        public int TotalFloor;
        public string ActorClass = "";
        public int PartySize = 1;
        public int ActorMaxEnergy = 3;
        public int TeamWeakOrStrDownCount;
        public int TeamDefenseSupportCount;
        public bool IsHybridHumanRoom;
    }

    /// <summary>Snapshot of the actor's relics for one combat.</summary>
    public sealed class CombatRelicContext
    {
        private readonly HashSet<string> _ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public bool UseEnhancedCounters;
        public int PenNibCounter;
        public int NunchakuCounter;
        public int PocketwatchCounter;
        public int TuningForkCounter;
        public int TuningForkThreshold = 10;
        public int HappyFlowerCounter;
        public bool HappyFlowerNextTurnEnergy;
        public int IronClubCounter;
        public int BrilliantScarfCounter;
        public int StoneCalendarCounter;
        public int AttackCounter;
        public int CardsPlayedThisCombat;
        public bool PaelsLegionReady = true;
        public int PotionCount;

        public void Add(string id)
        {
            if (!string.IsNullOrEmpty(id)) _ids.Add(id);
        }

        public bool Has(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            return _ids.Contains(id);
        }

        public int Count { get { return _ids.Count; } }

        public IEnumerable<string> Ids { get { return _ids; } }
    }

    public static partial class RelicSemanticRegistry
    {
        static readonly Dictionary<string, RelicProfile> Map = new Dictionary<string, RelicProfile>(StringComparer.OrdinalIgnoreCase);
        static bool _seeded;

        // Implemented by the generated partial (RelicSemanticsData.cs).
        static partial void SeedGenerated(Dictionary<string, RelicProfile> m);

        static void Add(Dictionary<string, RelicProfile> m, string id, RelicCategory cat, string[] tags, double tier, string note)
        {
            if (string.IsNullOrEmpty(id)) return;
            var p = new RelicProfile();
            p.RelicId = id;
            p.Category = cat;
            p.ArchetypeTags = tags ?? new string[0];
            p.BaseMacroTier = tier;
            p.Note = note ?? "";
            m[id] = p;
        }

        static void EnsureSeeded()
        {
            if (_seeded) return;
            lock (Map)
            {
                if (_seeded) return;
                SeedManual(Map);
                SeedGenerated(Map);
                _seeded = true;
            }
        }

        // Hand-written entries that supersede the generated defaults (kept in sync by the generator,
        // listed here so the S/A tier calibration is reviewable next to the archetype rules).
        static void SeedManual(Dictionary<string, RelicProfile> m)
        {
            Add(m, "TUNGSTEN_ROD", RelicCategory.DamageDefense, new[] { "HP", "MultiHit", "Universal" }, 76.0, "Blanket -1 HP per HP-loss event; the safest relic in the pool.");
            Add(m, "BAG_OF_PREPARATION", RelicCategory.EnergyDraw, new[] { "Draw", "TurnOne", "Universal" }, 64.0, "Draw 2 on turn 1.");
            Add(m, "ANCHOR", RelicCategory.DamageDefense, new[] { "Block", "TurnOne", "Universal" }, 58.0, "10 Block at combat start.");
            Add(m, "HORN_CLEAT", RelicCategory.DamageDefense, new[] { "Block", "TurnTwo", "Universal" }, 58.0, "14 Block on turn 2.");
            Add(m, "CAPTAINS_WHEEL", RelicCategory.DamageDefense, new[] { "Block", "TurnThree", "Universal" }, 60.0, "18 Block on turn 3.");
            Add(m, "DIAMOND_DIADEM", RelicCategory.DamageDefense, new[] { "Block", "Dex", "Universal" }, 54.0, "Defensive scaling.");
            Add(m, "SAI", RelicCategory.CombatModifier, new[] { "Dex", "Universal" }, 58.0, "Dex at combat start.");
            Add(m, "LIZARD_TAIL", RelicCategory.DamageDefense, new[] { "Survival", "Universal" }, 68.0, "Negates one lethal hit.");
            Add(m, "MEAT_ON_THE_BONE", RelicCategory.DamageDefense, new[] { "Heal", "Sustain", "Universal" }, 64.0, "Heal 12 when ending a fight at or below 50% HP.");
            Add(m, "PANTOGRAPH", RelicCategory.DamageDefense, new[] { "Heal", "Boss", "Universal" }, 58.0, "Heal 25 before bosses.");
            Add(m, "GAMBLING_CHIP", RelicCategory.EnergyDraw, new[] { "Draw", "TurnOne", "Universal" }, 62.0, "Draw 3 / discard 3 on turn 1.");
            Add(m, "ICE_CREAM", RelicCategory.EnergyDraw, new[] { "Energy", "Carryover", "Universal" }, 72.0, "Unspent Energy carries over.");
            Add(m, "MUMMIFIED_HAND", RelicCategory.EnergyDraw, new[] { "Power", "ZeroCost", "Universal" }, 68.0, "Powers make a random card free.");
            Add(m, "PEN_NIB", RelicCategory.CounterTrigger, new[] { "Attack", "Damage", "Double", "Universal" }, 68.0, "Every 10th Attack deals double damage.");
            Add(m, "AKABEKO", RelicCategory.CombatModifier, new[] { "MultiHit", "Strength", "TurnOne", "Universal" }, 62.0, "+8 Vigor on the first Attack: open with a multi-hit.");
            Add(m, "VAMBRACE", RelicCategory.CombatModifier, new[] { "Block", "Double", "Universal" }, 56.0, "First Block card of the combat grants double Block.");
            Add(m, "THROWING_AXE", RelicCategory.CombatModifier, new[] { "FirstCard", "Double", "Universal" }, 64.0, "First card each turn resolves twice.");
            Add(m, "UNSETTLING_LAMP", RelicCategory.CombatModifier, new[] { "Debuff", "Double", "Universal" }, 52.0, "First debuff card applies double stacks.");
            Add(m, "POCKETWATCH", RelicCategory.EnergyDraw, new[] { "Draw", "CardCount", "Universal" }, 62.0, "<=3 cards played -> draw 3 next turn.");
            Add(m, "WHITE_BEAST_STATUE", RelicCategory.EconomyMeta, new[] { "Potion", "Universal" }, 66.0, "Guaranteed potion drops.");
            Add(m, "MEMBERSHIP_CARD", RelicCategory.EconomyMeta, new[] { "Shop", "Discount", "Universal" }, 62.0, "30% shop discount, best Act 1-2.");
            Add(m, "THE_COURIER", RelicCategory.EconomyMeta, new[] { "Shop", "Restock", "Universal" }, 58.0, "Shop restock.");
            Add(m, "MOLTEN_EGG", RelicCategory.EconomyMeta, new[] { "Upgrade", "Attack", "Universal" }, 52.0, "Upgrades Attacks on pickup: better early.");
            Add(m, "TOXIC_EGG", RelicCategory.EconomyMeta, new[] { "Upgrade", "Skill", "Universal" }, 52.0, "Upgrades Skills on pickup: better early.");
            Add(m, "FROZEN_EGG", RelicCategory.EconomyMeta, new[] { "Upgrade", "Power", "Universal" }, 52.0, "Upgrades Powers on pickup: better early.");
            Add(m, "PRAYER_WHEEL", RelicCategory.EconomyMeta, new[] { "CardReward", "Universal" }, 55.0, "Extra card rewards.");
            Add(m, "BLACK_STAR", RelicCategory.EconomyMeta, new[] { "Elite", "Relic", "Universal" }, 62.0, "Elites drop an extra relic.");
            Add(m, "LORDS_PARASOL", RelicCategory.EconomyMeta, new[] { "Gold", "Elite", "Universal" }, 56.0, "Elite gold.");
            Add(m, "PAELS_BLOOD", RelicCategory.AncientEnergyTradeoff, new[] { "Energy", "HP" }, 62.0, "Paels energy pact.");
            Add(m, "RUNIC_PYRAMID", RelicCategory.EnergyDraw, new[] { "Retain", "Combo", "Universal" }, 76.0, "Retain the whole hand.");
        }

        static string Norm(string id)
        {
            if (string.IsNullOrEmpty(id)) return "";
            string s = id.Trim().ToUpperInvariant();
            if (s.StartsWith("RELIC.", StringComparison.Ordinal)) s = s.Substring(6);
            return s;
        }

        public static string NormalizeRelicId(string id) { return Norm(id); }

        public static int Count
        {
            get { EnsureSeeded(); return Map.Count; }
        }

        public static IEnumerable<string> AllRelicIds
        {
            get { EnsureSeeded(); return new List<string>(Map.Keys); }
        }

        public static bool IsRegistered(string id)
        {
            EnsureSeeded();
            string k = Norm(id);
            return !string.IsNullOrEmpty(k) && Map.ContainsKey(k);
        }

        public static RelicProfile Get(string id)
        {
            EnsureSeeded();
            string k = Norm(id);
            RelicProfile p;
            if (!string.IsNullOrEmpty(k) && Map.TryGetValue(k, out p)) return p;
            return null;
        }

        public static RelicProfile Get(RelicModel relic)
        {
            if (relic == null || relic.Id == null) return null;
            return Get(relic.Id.Entry);
        }

        // ------------------------------------------------------------------
        // Unclassified audit (Task 4 reflection test)
        // ------------------------------------------------------------------
        public static List<string> FindUnclassified(IEnumerable<string> relicIds)
        {
            var missing = new List<string>();
            if (relicIds == null) return missing;
            foreach (string id in relicIds)
            {
                if (!IsRegistered(id)) missing.Add(Norm(id));
            }
            missing.Sort(StringComparer.Ordinal);
            return missing;
        }

        // ------------------------------------------------------------------
        // 3A. Deck / run shape
        // ------------------------------------------------------------------
        public static RelicDeckProfile BuildDeckProfile(Player actor, IRunState runState)
        {
            var d = new RelicDeckProfile();
            if (actor == null) return d;
            try { d.ActorClass = DeckSynergyEvaluator.ResolveActorCharacterClass(actor); } catch { }
            try
            {
                if (actor.Creature != null)
                {
                    int maxHp = Math.Max(1, actor.Creature.MaxHp);
                    d.HpRatio = (double)actor.Creature.CurrentHp / maxHp;
                }
            }
            catch { }
            try { d.PotionSlotCount = actor.PotionSlots != null ? actor.PotionSlots.Count : 0; } catch { }
            try
            {
                if (runState != null)
                {
                    d.ActIndex = runState.CurrentActIndex;
                    d.TotalFloor = runState.TotalFloor;
                }
            }
            catch { }

            double costSum = 0.0;
            int costCount = 0;
            try
            {
                var deck = actor.Deck;
                var cards = deck != null ? deck.Cards : null;
                if (cards != null)
                {
                    d.DeckSize = cards.Count;
                    for (int i = 0; i < cards.Count; i++)
                    {
                        CardModel c = cards[i];
                        if (c == null) continue;
                        string u = c.Id != null && c.Id.Entry != null ? c.Id.Entry.ToUpperInvariant() : "";
                        int cost = 0;
                        try { cost = c.EnergyCost != null ? Math.Max(0, c.EnergyCost.GetWithModifiers(CostModifiers.All)) : 0; }
                        catch { cost = 0; }
                        costSum += cost;
                        costCount++;
                        if (cost == 0) d.ZeroCostCount++;
                        if (cost >= 2) d.HighCostCount++;
                        if (cost >= 3) d.ThreePlusCostCount++;
                        bool isXCost = false;
                        try { isXCost = c.EnergyCost != null && c.EnergyCost.CostsX; } catch { }
                        if (!isXCost && (u == "HEAVENLY_DRILL" || u == "WHIRLWIND" || u == "SKEWER" || u == "TEMPEST" || u == "MULTI_CAST" || u == "STARDUST" || u == "MALAISE")) isXCost = true;
                        if (isXCost) d.XCostCount++;
                        if (DeckSynergyEvaluator.IsNonBasicDefenseCard(c)) d.NonBasicDefenseCount++;
                        if (c.IsUpgraded) d.UpgradedCount++;
                        if (u == "STRIKE" || u.StartsWith("STRIKE_", StringComparison.Ordinal)
                            || u == "DEFEND" || u.StartsWith("DEFEND_", StringComparison.Ordinal))
                        {
                            d.BasicStrikeDefendCount++;
                        }
                        if (c.Type == CardType.Attack) d.AttackCount++;
                        else if (c.Type == CardType.Skill) d.SkillCount++;
                        else if (c.Type == CardType.Power) d.PowerCount++;
                        if (c.Type == CardType.Curse || c.Type == CardType.Status) d.CurseCount++;
                        if (u.Contains("STRIKE")) d.StrikeCount++;
                        if (u.Contains("DEFEND") || u.Contains("BLOCK") || u.Contains("SURVIVOR") || u.Contains("SHRUG")) d.BlockCardCount++;
                        if (u.Contains("DRAW") || u.Contains("SKIM") || u.Contains("ACROBATICS") || u.Contains("COOLHEADED") || u.Contains("BATTLE_TRANCE")) d.DrawCardCount++;
                        if (u.Contains("BLADE_DANCE") || u.Contains("CLOAK_AND_DAGGER") || u.Contains("INFINITE_BLADES") || u.Contains("SHIV")) d.HasShiv = true;
                        if (u.Contains("POISON") || u.Contains("CATALYST") || u.Contains("NOXIOUS") || u.Contains("DEADLY")) d.HasPoison = true;
                        if (u.Contains("DISCARD") || u.Contains("ACROBATICS") || u.Contains("PREPARED") || u.Contains("CALCULATED")) d.HasDiscard = true;
                        if (u.Contains("EXHAUST") || u.Contains("FEEL_NO_PAIN") || u.Contains("CORRUPTION") || u.Contains("DARK_EMBRACE")) d.HasExhaust = true;
                        if (u.Contains("ORB") || u.Contains("ZAP") || u.Contains("FOCUS") || u.Contains("CHANNEL") || u.Contains("LIGHTNING") || u.Contains("FROST")) d.HasOrbs = true;
                        if (u.Contains("OSTY") || u.Contains("SUMMON") || u.Contains("MINION")) d.HasOsty = true;
                        if (u.Contains("STAR")) d.HasStar = true;
                        if (u.Contains("ARROW") || u.Contains("NOTE") || u.Contains("AIM") || u.Contains("STRETCH") || u.Contains("IMPALE")) d.HasFool = true;
                        if (u.Contains("INFLAME") || u.Contains("FLEX") || u.Contains("LIMIT_BREAK") || u.Contains("SPOT_WEAKNESS") || u.Contains("DEMON_FORM")) d.HasStrengthScaling = true;
                        bool multiHit = false;
                        try
                        {
                            if (c.DynamicVars != null && (c.DynamicVars.ContainsKey("Hits") || c.DynamicVars.ContainsKey("HitCount") || c.DynamicVars.ContainsKey("Repeat")))
                            {
                                multiHit = true;
                            }
                        }
                        catch { }
                        if (u.Contains("TWIN_STRIKE") || u.Contains("DAGGER_SPRAY") || u.Contains("PUMMEL") || u.Contains("WHIRLWIND") || u.Contains("BARRAGE") || u.Contains("SWORD")) multiHit = true;
                        if (multiHit) d.MultiHitCount++;
                    }
                }
            }
            catch { }
            if (costCount > 0) d.AvgCost = costSum / costCount;
            // Class-implied engines are real even when the deck list is unavailable.
            if (string.Equals(d.ActorClass, "SILENT", StringComparison.OrdinalIgnoreCase)) d.HasDiscard = true;
            if (string.Equals(d.ActorClass, "DEFECT", StringComparison.OrdinalIgnoreCase)) d.HasOrbs = true;
            if (string.Equals(d.ActorClass, "NECROBINDER", StringComparison.OrdinalIgnoreCase)) d.HasOsty = true;
            if (string.Equals(d.ActorClass, "REGENT", StringComparison.OrdinalIgnoreCase)) d.HasStar = true;

            try
            {
                if (actor.MaxEnergy > 0) d.ActorMaxEnergy = actor.MaxEnergy;
            }
            catch (Exception exEn)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Relic] read ActorMaxEnergy failed: " + exEn.Message);
            }

            if (!ObserverMode.IsObserverOnlyActive() && runState != null && runState.Players != null && runState.Players.Count >= 2)
            {
                d.PartySize = runState.Players.Count;
                try
                {
                    bool hasHuman = false;
                    bool hasBot = false;
                    if (HybridRoomRoster.HasHybridRealMultiplayerBots())
                    {
                        hasBot = true;
                        for (int pi = 0; pi < runState.Players.Count; pi++)
                        {
                            Player pl = runState.Players[pi];
                            if (pl != null && !HybridRoomRoster.IsHybridRealMultiplayerBot(pl.NetId))
                            {
                                hasHuman = true;
                                break;
                            }
                        }
                        if (!hasHuman) hasHuman = true;
                    }
                    else if (!LocalDuoHost.IsAutoClimbP1Active)
                    {
                        for (int pi = 0; pi < runState.Players.Count; pi++)
                        {
                            Player pl = runState.Players[pi];
                            if (pl == null) continue;
                            if (LocalSquadManager5_209.IsAiBot(pl)) hasBot = true;
                            else hasHuman = true;
                        }
                    }
                    d.IsHybridHumanRoom = hasHuman && hasBot;
                }
                catch (Exception exHyb)
                {
                    BattleTraceRecorder.SafePrintErr("[AiTeammate][Relic] BuildDeckProfile hybrid check failed: " + exHyb.Message);
                    d.IsHybridHumanRoom = false;
                }

                try
                {
                    for (int pi = 0; pi < runState.Players.Count; pi++)
                    {
                        Player pl = runState.Players[pi];
                        if (pl == null || pl.Deck == null || pl.Deck.Cards == null) continue;
                        var pCards = pl.Deck.Cards;
                        for (int ci = 0; ci < pCards.Count; ci++)
                        {
                            CardModel pc = pCards[ci];
                            if (pc == null) continue;
                            if (IsTeamWeakOrStrDownCard(pc)) d.TeamWeakOrStrDownCount++;
                            if (IsTeamDefenseSupportCard(pc)) d.TeamDefenseSupportCount++;
                        }
                    }
                }
                catch (Exception exTeam)
                {
                    BattleTraceRecorder.SafePrintErr("[AiTeammate][Relic] BuildDeckProfile team hedge scan failed: " + exTeam.Message);
                }
            }
            return d;
        }

        private static bool IsTeamWeakOrStrDownCard(CardModel c)
        {
            if (c == null) return false;
            try
            {
                if (c.DynamicVars != null)
                {
                    if (c.DynamicVars.ContainsKey("Weak") && c.DynamicVars["Weak"] != null && c.DynamicVars["Weak"].BaseValue > 0) return true;
                    if (c.DynamicVars.ContainsKey("WeakPower") && c.DynamicVars["WeakPower"] != null && c.DynamicVars["WeakPower"].BaseValue > 0) return true;
                    if (c.DynamicVars.ContainsKey("StrengthLoss") && c.DynamicVars["StrengthLoss"] != null && c.DynamicVars["StrengthLoss"].BaseValue > 0) return true;
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Relic] IsTeamWeakOrStrDownCard var probe failed: " + ex.Message);
            }
            string u = (c.Id != null && c.Id.Entry != null) ? c.Id.Entry.ToUpperInvariant() : "";
            if (u.StartsWith("CARD.", StringComparison.Ordinal)) u = u.Substring(5);
            int plus = u.IndexOf('+');
            if (plus >= 0) u = u.Substring(0, plus);
            return u == "NEUTRALIZE" || u == "SUCKER_PUNCH" || u == "CLOTHESLINE" || u == "UPPERCUT"
                || u == "GO_FOR_THE_EYES" || u == "LEG_SWEEP" || u == "PIERCING_WAIL" || u == "DARK_SHACKLES"
                || u == "DISARM" || u == "MALAISE" || u == "BLIND" || u == "SUPPRESS" || u == "VITRIOL"
                || u == "HAZE" || u == "ENFEEBLING_TOUCH" || u == "MANGLE" || u == "SHARED_FATE"
                || u == "CRUSH_UNDER";
        }

        private static bool IsTeamDefenseSupportCard(CardModel c)
        {
            if (c == null) return false;
            if (c.TargetType == TargetType.AllAllies || c.TargetType == TargetType.AnyAlly || c.TargetType == TargetType.AnyPlayer)
            {
                if (c.Type == CardType.Skill || c.Type == CardType.Power) return true;
            }
            string u = (c.Id != null && c.Id.Entry != null) ? c.Id.Entry.ToUpperInvariant() : "";
            if (u.StartsWith("CARD.", StringComparison.Ordinal)) u = u.Substring(5);
            int plus = u.IndexOf('+');
            if (plus >= 0) u = u.Substring(0, plus);
            return u == "RALLY" || u == "HUDDLE" || u == "LIFT" || u == "IMPERVIOUS"
                || u == "AFTERIMAGE" || u == "WRAITH_FORM" || u == "APPARITION" || u == "BUFFER"
                || u == "DEMONIC_SHIELD" || u == "BEACON_OF_HOPE" || u == "LEG_SWEEP";
        }

        private static bool IsExtremeBrimstone3P(RelicDeckProfile d)
        {
            return d != null && d.AttackCount >= 12 && d.AvgCost <= 1.2 && d.TeamWeakOrStrDownCount >= 4;
        }

        public static double ComputePhilosophersStoneCoopDelta(RelicDeckProfile d)
        {
            if (d == null || d.PartySize < 2) return 0.0;
            double delta = 0.0;
            if (d.PartySize == 2) delta -= 10.0;
            else if (d.PartySize == 3) delta -= 20.0;
            else delta -= 30.0;

            if (d.ActIndex <= 1 && d.NonBasicDefenseCount < 3) delta -= 14.0;
            if (d.HpRatio < 0.55) delta -= 24.0;

            int hedgeCount = Math.Max(0, d.TeamWeakOrStrDownCount) + Math.Max(0, d.TeamDefenseSupportCount);
            if (hedgeCount > 0) delta += Math.Min(14.0, hedgeCount * 3.5);

            int maxEn = d.ActorMaxEnergy > 0 ? d.ActorMaxEnergy : 3;
            if (maxEn <= 3)
            {
                bool highLeverage = d.AvgCost >= 1.30
                    || d.HighCostCount >= 3
                    || d.DrawCardCount >= 2
                    || d.TeamDefenseSupportCount >= 2;
                if (highLeverage)
                {
                    double lev = 10.0;
                    if (d.AvgCost >= 1.45) lev += 4.0;
                    else if (d.AvgCost >= 1.30) lev += 2.0;
                    if (d.DrawCardCount >= 2 || d.TeamDefenseSupportCount >= 2) lev += 2.0;
                    delta += Math.Min(16.0, lev);
                }
            }
            else if (maxEn >= 4)
            {
                delta -= 14.0;
            }
            return delta;
        }

        static bool Owns(Player actor, string id)
        {
            if (actor == null) return false;
            try
            {
                var relics = actor.Relics;
                if (relics == null) return false;
                for (int i = 0; i < relics.Count; i++)
                {
                    var r = relics[i];
                    if (r == null || r.Id == null) continue;
                    if (string.Equals(Norm(r.Id.Entry), id, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch { }
            return false;
        }

        public static bool ActorOwnsRelic(Player actor, string id) { return Owns(actor, Norm(id)); }

        // ------------------------------------------------------------------
        // 3A. Dynamic macro value
        // ------------------------------------------------------------------
        public static double EvaluateMacroValue(RelicModel relic, Player actor, IRunState runState)
        {
            if (relic == null) return 0.0;
            string id = Norm(relic != null && relic.Id != null ? relic.Id.Entry : null);
            RelicDeckProfile d = BuildDeckProfile(actor, runState);
            return EvaluateMacroValueWithProfile(id, d, actor);
        }

        public static double EvaluateMacroValueWithProfile(string id, RelicDeckProfile d, Player actor = null)
        {
            string k = Norm(id);
            RelicProfile p = Get(k);
            if (p == null) return 35.0;
            if (d == null) d = new RelicDeckProfile();
            double v = p.BaseMacroTier;

            bool isAct1 = d.ActIndex <= 0;
            bool isLate = d.ActIndex >= 2;

            // ---- archetype tags drive the context bonus/penalty ----
            if (p.HasTag("Shiv")) v += d.HasShiv ? 14.0 : -16.0;
            if (p.HasTag("Poison")) v += d.HasPoison ? 14.0 : -14.0;
            if (p.HasTag("Discard")) v += d.HasDiscard ? 15.0 : -16.0;
            if (p.HasTag("Exhaust")) v += d.HasExhaust ? 13.0 : -12.0;
            if (p.HasTag("Orbs")) v += d.HasOrbs ? 15.0 : -22.0;
            if (p.HasTag("Osty") || p.HasTag("Necrobinder")) v += d.HasOsty ? 15.0 : -20.0;
            if (p.HasTag("Star") || p.HasTag("Regent")) v += d.HasStar ? 13.0 : -16.0;
            if (p.HasTag("FoolArrow") || p.HasTag("Fool") || p.HasTag("Arrow") || p.HasTag("Note"))
                v += d.HasFool ? 13.0 : -18.0;
            if (p.HasTag("Defect")) v += d.HasOrbs ? 12.0 : -18.0;
            if (p.HasTag("Strength")) v += d.AttackCount >= 8 ? 7.0 : -4.0;
            if (p.HasTag("MultiHit")) v += d.MultiHitCount >= 3 ? 8.0 : -3.0;
            if (p.HasTag("Block")) v += d.BlockCardCount >= 4 ? 5.0 : 0.0;
            if (p.HasTag("Strike")) v += d.StrikeCount >= 4 ? 12.0 : -10.0;
            if (p.HasTag("Heal") || p.HasTag("Sustain") || p.HasTag("Survival"))
                v += d.HpRatio <= 0.5 ? 10.0 : (d.HpRatio <= 0.7 ? 4.0 : 0.0);
            if (p.HasTag("Power")) v += Math.Min(10.0, d.PowerCount * 1.4) - (d.PowerCount == 0 ? 8.0 : 0.0);
            if (p.HasTag("Upgrade")) v += isAct1 ? 8.0 : 2.0;
            if (p.HasTag("Shop") || p.HasTag("Discount")) v += isAct1 ? 10.0 : (isLate ? 4.0 : 6.0);
            if (p.HasTag("Elite")) v += isAct1 ? 4.0 : 8.0;
            if (p.HasTag("Potion")) v += d.PotionSlotCount >= 2 ? 6.0 : 2.0;
            if (p.HasTag("CurseRisk")) v -= 14.0;
            if (p.HasTag("ZeroCost") && d.ZeroCostCount >= 6) v += 8.0;

            // ---- hard conditional rules (traps, downside tradeoffs, variance gambles, dead relics) ----
            switch (k)
            {
                case "VELVET_CHOKER":
                    if (d.HasShiv || d.ZeroCostCount >= 6 || d.AvgCost < 1.15)
                        v = Math.Min(v, 18.0) - 12.0;
                    else if (d.AvgCost >= 1.4 && d.HighCostCount >= 4)
                        v += 14.0;
                    break;
                case "SNECKO_EYE":
                    if (d.AvgCost < 1.35 || d.HighCostCount < 3) v -= 55.0;
                    else if (d.AvgCost >= 1.50 && d.HighCostCount >= 4) v += 28.0;
                    break;
                case "PANDORAS_BOX":
                    v -= (d.UpgradedCount == 0 && d.BasicStrikeDefendCount >= 8) ? 6.0 : 12.0;
                    break;
                case "CALLING_BELL":
                case "ASTROLABE":
                case "ARCHAIC_TOOTH":
                case "TOUCH_OF_OROBAS":
                case "LARGE_CAPSULE":
                    v -= 6.0;
                    break;
                case "PHILOSOPHERS_STONE":
                    if (!ObserverMode.IsObserverOnlyActive() && d.PartySize >= 2)
                    {
                        double psDelta = ComputePhilosophersStoneCoopDelta(d);
                        if (psDelta <= -30.0) return psDelta;
                        v += psDelta;
                    }
                    else
                    {
                        if ((d.ActIndex <= 1 && d.NonBasicDefenseCount < 3) || d.HpRatio < 0.55) v -= 24.0;
                    }
                    break;
                case "ECTOPLASM":
                    if (d.ActIndex <= 0) v -= 26.0;
                    break;
                case "PAELS_BLOOD":
                case "TORMENTOUS_COLLAR":
                    if (d.HpRatio < 0.65) v -= 22.0;
                    break;
                case "HEFTY_TABLET":
                    if (d.DrawCardCount < 2) v -= 20.0;
                    break;
                case "CHEMICAL_X":
                    if (d.XCostCount <= 0) v -= 48.0;
                    break;
                case "IVORY_TILE":
                    if (d.ThreePlusCostCount <= 0) v -= 40.0;
                    break;
                case "INTIMIDATING_HELMET":
                    if (d.HighCostCount < 2) v -= 32.0;
                    break;
                case "MUMMIFIED_HAND":
                    if (d.PowerCount < 2) v -= 28.0;
                    break;
                case "SNECKO_SKULL":
                    if (!d.HasPoison) v = Math.Min(v, p.BaseMacroTier - 36.0);
                    break;
                case "TINGSHA":
                    if (!d.HasDiscard) v = Math.Min(v, p.BaseMacroTier - 36.0);
                    break;
                case "SOZU":
                    if (Owns(actor, "WHITE_BEAST_STATUE") || Owns(actor, "DELICATE_FROND") ||
                        Owns(actor, "REPTILE_TRINKET") || Owns(actor, "POTION_BELT") ||
                        Owns(actor, "ALCHEMICAL_COFFER")) v -= 30.0;
                    break;
                case "SPIKED_GAUNTLETS":
                    v += d.PowerCount >= 4 ? 18.0 : -12.0;
                    break;
                case "FIDDLE":
                    if (d.DrawCardCount >= 3) v -= 26.0;
                    break;
                case "BRIMSTONE":
                    if (!ObserverMode.IsObserverOnlyActive() && d.PartySize >= 2)
                    {
                        if (d.IsHybridHumanRoom) return Math.Min(v - 150.0, -100.0);
                        v += (d.AttackCount >= 10 && d.AvgCost <= 1.3) ? 10.0 : -12.0;
                        if (d.PartySize >= 3)
                        {
                            if (IsExtremeBrimstone3P(d))
                            {
                                v -= 45.0;
                            }
                            else
                            {
                                return Math.Min(v - 95.0, -35.0);
                            }
                        }
                        else
                        {
                            v -= 38.0;
                            if (d.AttackCount >= 10 && d.AvgCost <= 1.25 && d.TeamWeakOrStrDownCount >= 2)
                            {
                                v += 18.0 + Math.Min(8.0, (d.TeamWeakOrStrDownCount - 2) * 4.0);
                            }
                            if (v < 0.0) return v;
                        }
                    }
                    else
                    {
                        v += (d.AttackCount >= 10 && d.AvgCost <= 1.3) ? 10.0 : -12.0;
                    }
                    break;
                case "BREAD":
                    v -= isAct1 ? 14.0 : 6.0;
                    break;
                case "KALEIDOSCOPE":
                case "PRISMATIC_GEM":
                    v -= 8.0;
                    break;
                case "BIG_MUSHROOM":
                case "TEA_OF_DISCOURTESY":
                    v -= 8.0;
                    break;
                case "RUNIC_PYRAMID":
                    if (d.CurseCount >= 4) v -= 18.0;
                    break;
                case "BAG_OF_PREPARATION":
                case "RING_OF_THE_SNAKE":
                case "RINGING_TRIANGLE":
                    v += isAct1 ? 4.0 : 0.0;
                    break;
                case "NEOWS_SACRIFICE":
                case "NEOWS_BONES":
                {
                    bool hasCurseSynergy = d.HasExhaust || Owns(actor, "OMAMORI")
                        || Owns(actor, "DU_VU_DOLL") || Owns(actor, "DARKSTONE_PERIAPT");
                    if (!hasCurseSynergy) v -= 14.0;
                    break;
                }
                case "BOWLER_HAT":
                    if (d.TotalFloor >= 10 || d.ActIndex >= 1 || d.HpRatio < 0.70) v -= 12.0;
                    break;
                case "MAW_BANK":
                    if (d.TotalFloor >= 10 || d.ActIndex >= 1 || d.HpRatio < 0.70) v -= 10.0;
                    break;
                case "LUCKY_FYSH":
                    if (d.DeckSize >= 22 || d.ActIndex >= 1 || d.HpRatio < 0.70) v -= 8.0;
                    break;
            }
            return Math.Max(0.0, Math.Min(100.0, v));
        }

        public static double LastStaticRelicScore;
        public static double LastDsRelicDelta;
        public static double LastCaRelicDelta;
        public static double LastNnRelicScore;
        public static double LastFinalRelicScore;
        public static double LastRawRelicScore;
        public static double LastRelicEmaBonus;
        public static bool LastRelicWasFatalVeto;

        public static void SetLastRelicAttribution(double staticScore, double nnCenteredScore, double dsDelta, double caDelta, double finalScore)
        {
            LastStaticRelicScore = staticScore;
            LastNnRelicScore = nnCenteredScore;
            LastDsRelicDelta = dsDelta;
            LastCaRelicDelta = caDelta;
            LastFinalRelicScore = finalScore;
        }

        private static double CombineRelicWithResidual(
            double staticBase, double rawStatic, double emaBonus,
            double nnDelta, bool fatalVeto)
        {
            if (fatalVeto)
            {
                double cappedNn = Math.Min(0.0, nnDelta + emaBonus);
                double f = (rawStatic <= -30.0) ? Math.Min(rawStatic, rawStatic + cappedNn) : Math.Min(rawStatic, staticBase + cappedNn);
                if (rawStatic < 0.0 && f >= 0.0) f = Math.Min(rawStatic, -1.0);
                return f;
            }
            return staticBase + nnDelta + emaBonus;
        }

        /// <summary>
        /// #5.245 Task 1: Screen-relative NN mean-centering across offered relics.
        /// includeSkipBaseline=false for forced picks (treasure/ancient), true for shop.
        /// </summary>
        public static double[] ScoreRelicScreenCandidates(
            IReadOnlyList<RelicModel> relics, Player actor, IRunState runState, string context, bool includeSkipBaseline,
            out double[] staticBases, out double[] centeredNn, out double[] rawDs, out double[] rawCa)
        {
            int n = relics != null ? relics.Count : 0;
            staticBases = new double[n];
            centeredNn = new double[n];
            rawDs = new double[n];
            rawCa = new double[n];
            double[] scores = new double[n];
            if (n == 0) return scores;

            bool legacy = DeckDeepSetsEvaluator5_195.IsLegacyDraftMode();
            double[] rawNn = new double[n];
            double[] rawStatics = new double[n];
            double[] emaBonuses = new double[n];
            bool[] fatals = new bool[n];

            for (int i = 0; i < n; i++)
            {
                RelicModel rm = relics[i];
                if (rm == null)
                {
                    scores[i] = double.MinValue;
                    continue;
                }
                double s = ScoreRelicForDraft(rm, actor, runState, context);
                staticBases[i] = LastStaticRelicScore;
                rawStatics[i] = LastRawRelicScore;
                rawDs[i] = LastDsRelicDelta;
                rawCa[i] = LastCaRelicDelta;
                rawNn[i] = LastNnRelicScore;
                emaBonuses[i] = LastRelicEmaBonus;
                fatals[i] = LastRelicWasFatalVeto;
                if (legacy)
                {
                    string rid = rm.Id != null ? rm.Id.Entry : "";
                    if (string.Equals(context, "treasure", StringComparison.OrdinalIgnoreCase))
                    {
                        s += LearnedValueStore.GetRelicBonus(rid) * 1.5;
                    }
                    if (ModAdaptiveLedger.Enabled && !IsRegistered(rid) && ModTextSemanticScorer.IsThirdPartyModEntity(rm))
                    {
                        s += ModAdaptiveLedger.ScoreModRelicOrRune(rm);
                    }
                    centeredNn[i] = rawNn[i];
                    scores[i] = s;
                }
            }
            if (legacy) return scores;

            centeredNn = DeckDeepSetsEvaluator5_195.CenterNeuralResiduals(rawNn, includeSkipBaseline);
            for (int i = 0; i < n; i++)
            {
                RelicModel rm = relics[i];
                if (rm == null) continue;
                double combined = CombineRelicWithResidual(
                    staticBases[i], rawStatics[i], emaBonuses[i], centeredNn[i], fatals[i]);
                if (ModAdaptiveLedger.Enabled && ModTextSemanticScorer.IsThirdPartyModEntity(rm))
                {
                    string rid = rm.Id != null ? rm.Id.Entry : "";
                    if (!IsRegistered(rid))
                    {
                        combined += ModAdaptiveLedger.ScoreModRelicOrRune(rm);
                    }
                }
                scores[i] = combined;
            }
            return scores;
        }

        /// <summary>
        /// Task 3C entry point. `context` is "shop" | "treasure" | "boss" | "ancient" | "event".
        /// </summary>
        public static double ScoreRelicForDraft(RelicModel relic, Player actor, IRunState runState, string context)
        {
            if (relic == null)
            {
                LastStaticRelicScore = 0.0;
                LastDsRelicDelta = 0.0;
                LastCaRelicDelta = 0.0;
                LastNnRelicScore = 0.0;
                LastFinalRelicScore = 0.0;
                LastRawRelicScore = 0.0;
                LastRelicEmaBonus = 0.0;
                LastRelicWasFatalVeto = false;
                return 0.0;
            }
            string id = Norm(relic.Id != null ? relic.Id.Entry : null);
            double v = EvaluateMacroValue(relic, actor, runState);
            RelicProfile dup = Get(id);
            bool harmfulDuplicate = Owns(actor, id) && (dup == null || dup.Category != RelicCategory.TrapOrFake);
            if (harmfulDuplicate)
            {
                // Stackable relics (Circlet / Fake*) are the only duplicates worth taking.
                v -= 100.0;
            }
            string ctx = (context ?? "").ToLowerInvariant();
            if (ctx == "shop")
            {
                v -= 3.0; // opportunity cost of gold
                if (id == "MEMBERSHIP_CARD" || id == "THE_COURIER") v += 6.0;
            }
            else if (ctx == "treasure" || ctx == "boss")
            {
                v += 2.0;
            }
            else if (ctx == "ancient")
            {
                // Ancient options compete with guaranteed strong relics; variance is punished.
                if (id == "KALEIDOSCOPE" || id == "PRISMATIC_GEM") v -= 6.0;
            }

            if (DeckDeepSetsEvaluator5_195.IsLegacyDraftMode())
            {
                double dsLegacy = MacroDeepSets5_198.ScoreRelicMarginalResidual(id, actor, runState);
                LastStaticRelicScore = v;
                LastRawRelicScore = v;
                LastDsRelicDelta = dsLegacy;
                LastCaRelicDelta = 0.0;
                LastNnRelicScore = dsLegacy;
                LastRelicEmaBonus = 0.0;
                LastRelicWasFatalVeto = (v <= -30.0) || harmfulDuplicate || IsHarmfulForActor(relic, actor, runState);
                LastFinalRelicScore = v + dsLegacy;
                return LastFinalRelicScore;
            }

            MegaCrit.Sts2.Core.Runs.RunState rsLive = runState as MegaCrit.Sts2.Core.Runs.RunState;
            double dsDelta = DeckDeepSetsEvaluator5_195.ScoreRelicMarginalResidual(relic, actor, rsLive);
            double caDelta = CrossAttnDraftEvaluator5_208.ScoreRelicMarginalResidual(relic, actor, rsLive);
            double nnDelta = dsDelta + caDelta;
            double emaBonus = 0.0;
            try { emaBonus = LearnedValueStore.GetRelicBonus(id) * 1.5; } catch { }

            bool fatalVeto = (v <= -30.0) || harmfulDuplicate || IsHarmfulForActor(relic, actor, runState);
            double staticBase = (v <= -30.0 || fatalVeto) ? v : (40.0 + (v - 40.0) * 0.55);
            double finalScore = CombineRelicWithResidual(staticBase, v, emaBonus, nnDelta, fatalVeto);

            LastStaticRelicScore = staticBase;
            LastRawRelicScore = v;
            LastDsRelicDelta = dsDelta;
            LastCaRelicDelta = caDelta;
            LastNnRelicScore = nnDelta;
            LastRelicEmaBonus = emaBonus;
            LastRelicWasFatalVeto = fatalVeto;
            LastFinalRelicScore = finalScore;
            return finalScore;
        }

        /// <summary>True when relic is an anti-synergy or dead relic against the supplied deck profile (#5.243).</summary>
        public static bool IsAntiSynergy(string id, RelicDeckProfile d)
        {
            string k = Norm(id);
            if (d == null) d = new RelicDeckProfile();
            if (k == "VELVET_CHOKER" && (d.HasShiv || d.ZeroCostCount >= 6)) return true;
            if (k == "SNECKO_EYE" && (d.AvgCost < 1.35 || d.HighCostCount < 3)) return true;
            if (k == "FIDDLE" && d.DrawCardCount >= 3) return true;
            if (k == "ECTOPLASM" && d.ActIndex <= 0) return true;
            if (k == "CHEMICAL_X" && d.XCostCount <= 0) return true;
            if (k == "IVORY_TILE" && d.ThreePlusCostCount <= 0) return true;
            if (k == "INTIMIDATING_HELMET" && d.HighCostCount < 2) return true;
            if (k == "MUMMIFIED_HAND" && d.PowerCount < 2) return true;
            if (k == "SNECKO_SKULL" && !d.HasPoison) return true;
            if (k == "TINGSHA" && !d.HasDiscard) return true;
            if (!ObserverMode.IsObserverOnlyActive() && d.PartySize >= 2)
            {
                if (k == "BRIMSTONE")
                {
                    if (d.IsHybridHumanRoom) return true;
                    if (d.PartySize >= 3 && !IsExtremeBrimstone3P(d)) return true;
                }
                else if (k == "PHILOSOPHERS_STONE")
                {
                    if (ComputePhilosophersStoneCoopDelta(d) <= -30.0) return true;
                }
            }
            return false;
        }

        /// <summary>True when the relic is a net liability for this actor (used to allow skipping).</summary>
        public static bool IsHarmfulForActor(RelicModel relic, Player actor, IRunState runState)
        {
            if (relic == null) return false;
            string id = Norm(relic.Id != null ? relic.Id.Entry : null);
            RelicProfile p = Get(id);
            if (p != null && p.Category == RelicCategory.TrapOrFake && p.BaseMacroTier <= 26.0) return true;
            RelicDeckProfile d = BuildDeckProfile(actor, runState);
            if (IsAntiSynergy(id, d)) return true;
            if (id == "SOZU" && (Owns(actor, "WHITE_BEAST_STATUE") || Owns(actor, "POTION_BELT"))) return true;
            if (!ObserverMode.IsObserverOnlyActive() && d.PartySize >= 2 && (id == "BRIMSTONE" || id == "PHILOSOPHERS_STONE"))
            {
                if (EvaluateMacroValueWithProfile(id, d, actor) <= -30.0) return true;
            }
            return false;
        }

        /// <summary>Side-effect-free coop veto check for shop / treasure / ancient entry points.</summary>
        public static bool IsVetoedForCoopActor(RelicModel relic, Player actor, IRunState runState, string context)
        {
            if (ObserverMode.IsObserverOnlyActive() || relic == null || runState == null || runState.Players == null || runState.Players.Count < 2)
                return false;
            string id = Norm(relic.Id != null ? relic.Id.Entry : null);
            RelicDeckProfile d = BuildDeckProfile(actor, runState);
            if (IsAntiSynergy(id, d)) return true;
            if (id == "SOZU" && (Owns(actor, "WHITE_BEAST_STATUE") || Owns(actor, "POTION_BELT"))) return true;
            if (EvaluateMacroValueWithProfile(id, d, actor) <= -30.0) return true;
            return false;
        }

        // ------------------------------------------------------------------
        // 3B. Combat state
        // ------------------------------------------------------------------
        static int TryReadCounter(RelicModel r)
        {
            if (r == null) return 0;
            try { return r.DisplayAmount; }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Relic] TryReadCounter failed: " + ex.Message);
            }
            return 0;
        }

        static int TryReadIntPropertyOrField(RelicModel r, string propName, string fieldName, int fallback)
        {
            if (r == null) return fallback;
            System.Type t = r.GetType();
            const System.Reflection.BindingFlags flags =
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            if (!string.IsNullOrEmpty(propName))
            {
                try
                {
                    System.Reflection.PropertyInfo p = t.GetProperty(propName, flags);
                    if (p != null)
                    {
                        object v = p.GetValue(r, null);
                        if (v != null) return Convert.ToInt32(v);
                    }
                }
                catch (Exception exProp)
                {
                    BattleTraceRecorder.SafePrintErr("[AiTeammate][Relic] read prop " + propName + " failed: " + exProp.Message);
                }
            }
            if (!string.IsNullOrEmpty(fieldName))
            {
                try
                {
                    System.Reflection.FieldInfo f = t.GetField(fieldName, flags);
                    if (f != null)
                    {
                        object v = f.GetValue(r);
                        if (v != null) return Convert.ToInt32(v);
                    }
                }
                catch (Exception exFld)
                {
                    BattleTraceRecorder.SafePrintErr("[AiTeammate][Relic] read field " + fieldName + " failed: " + exFld.Message);
                }
            }
            return fallback;
        }

        // The beam scores thousands of cards per turn, so the relic snapshot is cached per thread
        // and keyed on player identity, NetId, CombatGen, RoundNumber, enhanced flag, and live counters.
        [ThreadStatic] static Player _cachedCtxPlayer;
        [ThreadStatic] static ulong _cachedCtxNetId;
        [ThreadStatic] static int _cachedCtxCombatGen;
        [ThreadStatic] static int _cachedCtxRound;
        [ThreadStatic] static bool _cachedCtxEnhanced;
        [ThreadStatic] static int _cachedCtxSignature;
        [ThreadStatic] static CombatRelicContext _cachedCtx;

        public static void InvalidateThreadCache()
        {
            _cachedCtxPlayer = null;
            _cachedCtxNetId = 0UL;
            _cachedCtxCombatGen = -1;
            _cachedCtxRound = -1;
            _cachedCtxEnhanced = false;
            _cachedCtxSignature = 0;
            _cachedCtx = null;
        }

        static int ReadRelicCounterForId(RelicModel r, string id)
        {
            int display = TryReadCounter(r);
            if (id == "PEN_NIB") return TryReadIntPropertyOrField(r, "AttacksPlayed", "_attacksPlayed", display);
            if (id == "NUNCHAKU") return TryReadIntPropertyOrField(r, "AttacksPlayed", "_attacksPlayed", display);
            if (id == "POCKETWATCH") return TryReadIntPropertyOrField(r, "", "_cardsPlayedThisTurn", display);
            if (id == "TUNING_FORK") return TryReadIntPropertyOrField(r, "SkillsPlayed", "_skillsPlayed", display);
            if (id == "HAPPY_FLOWER") return TryReadIntPropertyOrField(r, "TurnsSeen", "_turnsSeen", display);
            if (id == "IRON_CLUB") return TryReadIntPropertyOrField(r, "CardsPlayed", "_cardsPlayed", display);
            if (id == "BRILLIANT_SCARF") return TryReadIntPropertyOrField(r, "CardsPlayedThisTurn", "_cardsPlayedThisTurn", display);
            return display;
        }

        static int ComputeRelicSignature(Player actor)
        {
            int sig = 17;
            try
            {
                var relics = actor.Relics;
                if (relics == null) return sig;
                sig = sig * 31 + relics.Count;
                for (int i = 0; i < relics.Count; i++)
                {
                    RelicModel r = relics[i];
                    if (r == null) { sig = sig * 31 + 7; continue; }
                    string id = (r.Id != null && r.Id.Entry != null) ? Norm(r.Id.Entry) : "";
                    sig = sig * 31 + id.GetHashCode();
                    sig = sig * 31 + ReadRelicCounterForId(r, id);
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Relic] ComputeRelicSignature failed: " + ex.Message);
            }
            return sig;
        }

        public static CombatRelicContext BuildCombatContext(Player actor)
        {
            return BuildCombatContext(actor, null);
        }

        public static CombatRelicContext BuildCombatContext(Player actor, CombatState cs)
        {
            if (actor == null) return new CombatRelicContext();
            bool enhanced = (!ObserverMode.IsObserverOnlyActive() && cs != null && cs.Players != null && cs.Players.Count >= 2);
            int round = cs != null ? cs.RoundNumber : -1;
            int combatGen = TurnCoordinator.CombatGeneration;
            ulong netId = actor.NetId;
            int sig = ComputeRelicSignature(actor);
            if (ReferenceEquals(actor, _cachedCtxPlayer)
                && netId == _cachedCtxNetId
                && combatGen == _cachedCtxCombatGen
                && round == _cachedCtxRound
                && enhanced == _cachedCtxEnhanced
                && sig == _cachedCtxSignature
                && _cachedCtx != null)
            {
                return _cachedCtx;
            }
            var ctx = new CombatRelicContext();
            ctx.UseEnhancedCounters = enhanced;
            try
            {
                ctx.PotionCount = actor.PotionSlots != null ? actor.PotionSlots.Count : 0;
            }
            catch (Exception exPot)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Relic] read PotionSlots failed: " + exPot.Message);
            }
            try
            {
                var relics = actor.Relics;
                if (relics != null)
                {
                    for (int i = 0; i < relics.Count; i++)
                    {
                        RelicModel r = relics[i];
                        if (r == null || r.Id == null) continue;
                        string id = Norm(r.Id.Entry);
                        ctx.Add(id);
                        if (id == "PEN_NIB")
                        {
                            ctx.PenNibCounter = enhanced ? ReadRelicCounterForId(r, id) : TryReadCounter(r);
                        }
                        else if (enhanced && id == "NUNCHAKU")
                        {
                            ctx.NunchakuCounter = ReadRelicCounterForId(r, id);
                        }
                        else if (enhanced && id == "POCKETWATCH")
                        {
                            ctx.PocketwatchCounter = ReadRelicCounterForId(r, id);
                        }
                        else if (enhanced && id == "TUNING_FORK")
                        {
                            ctx.TuningForkCounter = ReadRelicCounterForId(r, id);
                            int thresh = TryReadIntPropertyOrField(r, "SkillsThreshold", "", 10);
                            ctx.TuningForkThreshold = thresh > 0 ? thresh : 10;
                        }
                        else if (enhanced && id == "HAPPY_FLOWER")
                        {
                            ctx.HappyFlowerCounter = ReadRelicCounterForId(r, id);
                            ctx.HappyFlowerNextTurnEnergy = (ctx.HappyFlowerCounter >= 0 && (ctx.HappyFlowerCounter % 3) == 2);
                        }
                        else if (enhanced && id == "IRON_CLUB")
                        {
                            ctx.IronClubCounter = ReadRelicCounterForId(r, id);
                        }
                        else if (enhanced && id == "BRILLIANT_SCARF")
                        {
                            ctx.BrilliantScarfCounter = ReadRelicCounterForId(r, id);
                        }
                        else if (enhanced && id == "STONE_CALENDAR")
                        {
                            ctx.StoneCalendarCounter = TryReadCounter(r);
                        }
                        if (id == "PAELS_LEGION")
                        {
                            try
                            {
                                string st = r.Status.ToString();
                                ctx.PaelsLegionReady = st.IndexOf("Ready", StringComparison.OrdinalIgnoreCase) >= 0
                                    || st.IndexOf("Active", StringComparison.OrdinalIgnoreCase) >= 0
                                    || st.IndexOf("None", StringComparison.OrdinalIgnoreCase) >= 0;
                            }
                            catch (Exception exPl)
                            {
                                BattleTraceRecorder.SafePrintErr("[AiTeammate][Relic] read PAELS_LEGION status failed: " + exPl.Message);
                            }
                        }
                    }
                }
            }
            catch (Exception exRelics)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Relic] BuildCombatContext failed: " + exRelics.Message);
            }
            _cachedCtxPlayer = actor;
            _cachedCtxNetId = netId;
            _cachedCtxCombatGen = combatGen;
            _cachedCtxRound = round;
            _cachedCtxEnhanced = enhanced;
            _cachedCtxSignature = sig;
            _cachedCtx = ctx;
            return ctx;
        }

        /// <summary>Velvet Choker hard cap: 6 cards per turn, otherwise unlimited.</summary>
        public static int GetMaxCardsPerTurn(Player actor)
        {
            if (actor == null) return int.MaxValue;
            return Owns(actor, "VELVET_CHOKER") ? 6 : int.MaxValue;
        }

        /// <summary>Chemical X: every X-cost card is evaluated at X + 2.</summary>
        public static int GetXCostBonus(Player actor)
        {
            if (actor == null) return 0;
            return Owns(actor, "CHEMICAL_X") ? 2 : 0;
        }

        static bool IsAttack(CardModel c) { return c != null && c.Type == CardType.Attack; }
        static bool IsSkill(CardModel c) { return c != null && c.Type == CardType.Skill; }
        static bool IsPower(CardModel c) { return c != null && c.Type == CardType.Power; }

        static int SimCards(LearnedValueStore.SimCombatOverlay sim)
        {
            return sim != null ? sim.SimCardsPlayedThisTurn : 0;
        }

        static int SimAttacks(LearnedValueStore.SimCombatOverlay sim)
        {
            return sim != null ? sim.SimAttacksPlayedThisTurn : 0;
        }

        static int SimSkills(LearnedValueStore.SimCombatOverlay sim)
        {
            return sim != null ? sim.SimSkillsPlayedThisTurn : 0;
        }

        /// <summary>
        /// Ordering / trigger adjustment for one card play inside the beam search.
        /// Returns a DELTA on top of the base score. Values are deliberately relative: the point is
        /// to move the right card to the front of the sequence, not to re-price the whole fight.
        /// </summary>
        public static double ScoreCombatCardRelicAdjustment(CombatState cs, Player actor, CardModel card,
            Creature target, LearnedValueStore.SimCombatOverlay sim, double baseScore)
        {
            if (card == null || actor == null) return 0.0;
            return ScoreCombatCardRelicAdjustment(cs, actor, card, target, sim, baseScore, BuildCombatContext(actor, cs));
        }

        /// <summary>Overload that takes an explicit context (used by the unit suite).</summary>
        public static double ScoreCombatCardRelicAdjustment(CombatState cs, Player actor, CardModel card,
            Creature target, LearnedValueStore.SimCombatOverlay sim, double baseScore, CombatRelicContext ctx)
        {
            if (card == null || actor == null || ctx == null) return 0.0;
            double adj = 0.0;
            try
            {
                string u = card.Id != null && card.Id.Entry != null ? card.Id.Entry.ToUpperInvariant() : "";
                int cardsPlayed = SimCards(sim);
                int attacksPlayed = SimAttacks(sim);
                int skillsPlayed = SimSkills(sim);
                int simCardsDelta = sim != null ? Math.Max(0, sim.SimCardsPlayedThisTurn - sim.SimRootCardsPlayedThisTurn) : 0;
                int simAttacksDelta = sim != null ? Math.Max(0, sim.SimAttacksPlayedThisTurn - sim.SimRootAttacksPlayedThisTurn) : 0;
                int simSkillsDelta = sim != null ? Math.Max(0, sim.SimSkillsPlayedThisTurn - sim.SimRootSkillsPlayedThisTurn) : 0;
                int energyAvailable = sim != null ? sim.SimEnergy : (actor.PlayerCombatState != null ? actor.PlayerCombatState.Energy : 0);
                int curBlock = (actor.Creature != null ? actor.Creature.Block : 0) + (sim != null ? sim.SimActorBlock : 0);
                bool firstCardOfTurn = cardsPlayed == 0;

                // ---- Velvet Choker: hard 6-card cap ----
                if (ctx.Has("VELVET_CHOKER") && cardsPlayed >= 6) return -5000.0;

                // ---- Chemical X: X-cost cards are live (and worth more) at any energy ----
                int xBonus = ctx.Has("CHEMICAL_X") ? 2 : 0;
                bool isX = false;
                try { isX = LearnedValueStore.IsXCostCard(card); } catch { }
                if (isX && xBonus > 0)
                {
                    adj += 12.0 + xBonus * 4.0;
                    if (energyAvailable <= 0) adj += 10.0; // playable at X = 2 with zero Energy
                }

                // ---- FIRST CARD OF THE TURN: Throwing Axe doubles it ----
                if (ctx.Has("THROWING_AXE") && firstCardOfTurn)
                {
                    double dmg = 0.0;
                    try { dmg = LearnedValueStore.EstimateCardEffectiveDamage(card, actor, target, 1, sim, energyAvailable); }
                    catch { }
                    if (IsPower(card)) adj += 26.0;
                    else if (dmg >= 1.0) adj += Math.Min(40.0, 14.0 + dmg * 0.5);
                    else if (IsSkill(card) && curBlock <= 0) adj += 16.0;
                }

                if (IsAttack(card))
                {
                    int hits = 1;
                    try { hits = Math.Max(1, LearnedValueStore.GetCardHitCount(card, actor, sim, energyAvailable)); }
                    catch { }

                    // ---- Akabeko: first Attack gets +8 per hit -> multi-hit opener ----
                    if (ctx.Has("AKABEKO") && attacksPlayed == 0)
                    {
                        adj += Math.Min(48.0, 8.0 * hits);
                    }

                    // ---- Pen Nib: counter 9 means this Attack doubles ----
                    if (ctx.Has("PEN_NIB"))
                    {
                        if (ctx.UseEnhancedCounters)
                        {
                            int effPenNib = ((ctx.PenNibCounter + simAttacksDelta) % 10 + 10) % 10;
                            if (effPenNib == 9)
                            {
                                double dmg = 0.0;
                                try { dmg = LearnedValueStore.EstimateCardEffectiveDamage(card, actor, target, 1, sim, energyAvailable); }
                                catch (Exception exPn) { BattleTraceRecorder.SafePrintErr("[AiTeammate][Relic] PenNib dmg probe failed: " + exPn.Message); }
                                adj += 10.0 + Math.Min(60.0, dmg * 0.55);
                                if (dmg > 0.0 && dmg <= 6.0 && energyAvailable >= 1)
                                {
                                    adj -= 8.0; // avoid wasting 9-stack Pen Nib on tiny chip damage
                                }
                            }
                        }
                        else if (ctx.PenNibCounter >= 9)
                        {
                            double dmg = 0.0;
                            try { dmg = LearnedValueStore.EstimateCardEffectiveDamage(card, actor, target, 1, sim, energyAvailable); }
                            catch (Exception exPnLegacy) { BattleTraceRecorder.SafePrintErr("[AiTeammate][Relic] PenNib legacy dmg probe failed: " + exPnLegacy.Message); }
                            adj += 10.0 + Math.Min(60.0, dmg * 0.55);
                        }
                    }

                    // ---- 3-Attack triggers: finish the cycle ----
                    if ((attacksPlayed % 3) == 2)
                    {
                        if (ctx.Has("KUNAI")) adj += 18.0;
                        if (ctx.Has("SHURIKEN")) adj += 18.0;
                        if (ctx.Has("ORNAMENTAL_FAN") && curBlock <= 0) adj += 10.0;
                        if (ctx.Has("KUSARIGAMA")) adj += 8.0;
                    }
                    else if ((attacksPlayed % 3) == 0 && (ctx.Has("KUNAI") || ctx.Has("SHURIKEN")) && attacksPlayed > 0)
                    {
                        // Cheap fuel for the next cycle beats an idle turn.
                        adj += 3.0;
                    }

                    // ---- Nunchaku: 10th Attack grants Energy ----
                    if (ctx.Has("NUNCHAKU"))
                    {
                        if (ctx.UseEnhancedCounters)
                        {
                            int effNunchaku = ((ctx.NunchakuCounter + simAttacksDelta) % 10 + 10) % 10;
                            if (effNunchaku == 9) adj += 12.0;
                        }
                        else if (((attacksPlayed + 1) % 10) == 0)
                        {
                            adj += 12.0;
                        }
                    }

                    // ---- Undying Sigil: push an attacker across its Doom threshold ----
                    if (ctx.Has("UNDYING_SIGIL") && target != null && target.IsAlive)
                    {
                        try
                        {
                            int doom = LearnedValueStore.GetCreatureTotalDoom(target, sim);
                            double dmgNow = LearnedValueStore.EstimateCardEffectiveDamage(card, actor, target, 1, sim, energyAvailable);
                            int effHp = target.CurrentHp + Math.Max(0, target.Block);
                            if (doom > 0 && effHp - dmgNow <= doom) adj += 14.0;
                        }
                        catch { }
                    }

                    // ---- Shiv ordering: Helical Dart makes Shivs grant Dex this turn ----
                    if (ctx.Has("HELICAL_DART") && u.Contains("SHIV") && curBlock <= 0) adj += 9.0;

                    // ---- Damage modifiers that were previously invisible to the beam ----
                    if (ctx.Has("STRIKE_DUMMY") && u.Contains("STRIKE")) adj += 6.0;
                    if (ctx.Has("FAKE_STRIKE_DUMMY") && u.Contains("STRIKE")) adj += 2.0;
                    if (ctx.Has("MINIATURE_CANNON") && hits >= 1 && card.IsUpgraded) adj += 5.0;
                    if (ctx.Has("THUMBSCREW") && hits >= 2) adj += 7.0;
                    if (ctx.Has("MYSTIC_LIGHTER") && card.Enchantment != null) adj += 6.0;
                    if (ctx.Has("VITRUVIAN_MINION") && u.Contains("MINION")) adj += 6.0;
                }

                if (IsSkill(card))
                {
                    int blockGain = 0;
                    try { blockGain = (int)Math.Round(LearnedValueStore.EstimateCardEffectiveBlock(card, actor, sim)); }
                    catch { }

                    // ---- Vambrace / Paels Legion: double Block on the FIRST Block card ----
                    if (blockGain > 0)
                    {
                        if (ctx.Has("VAMBRACE") && curBlock <= 0 && cardsPlayed == 0) adj += Math.Min(30.0, 8.0 + blockGain * 0.5);
                        if (ctx.Has("PAELS_LEGION") && ctx.PaelsLegionReady) adj += Math.Min(26.0, 6.0 + blockGain * 0.4);

                        // ---- Orichalcum: free 6 Block makes a small Defend a waste ----
                        if ((ctx.Has("ORICHALCUM") || ctx.Has("FAKE_ORICHALCUM")) && curBlock <= 0 && blockGain <= 6)
                        {
                            double freeBlock = ctx.Has("ORICHALCUM") ? 6.0 : 3.0;
                            adj -= 8.0 + Math.Max(0.0, freeBlock - blockGain) * 2.5;
                        }
                    }

                    // ---- Letter Opener: 3rd Skill hits all enemies ----
                    if (ctx.Has("LETTER_OPENER") && ((skillsPlayed % 3) == 2)) adj += 13.0;
                    if (ctx.Has("TUNING_FORK"))
                    {
                        if (ctx.UseEnhancedCounters)
                        {
                            int tfThresh = ctx.TuningForkThreshold > 0 ? ctx.TuningForkThreshold : 10;
                            int effTf = ((ctx.TuningForkCounter + simSkillsDelta) % tfThresh + tfThresh) % tfThresh;
                            if (effTf == tfThresh - 1) adj += 12.0;
                        }
                        else if (((skillsPlayed + 1) % 10) == 0)
                        {
                            adj += 12.0;
                        }
                    }
                }

                if (IsPower(card))
                {
                    // ---- Power-first relics: the free/draw/block riders only pay out in order ----
                    if (ctx.Has("MUMMIFIED_HAND")) adj += 22.0;
                    if (ctx.Has("GAME_PIECE")) adj += 10.0;
                    if (ctx.Has("PERMAFROST") && curBlock <= 0) adj += 10.0;
                    if (ctx.Has("LOST_WISP")) adj += 8.0;
                    if (ctx.Has("RAINBOW_RING")) adj += 6.0;
                    if (ctx.Has("CHANDELIER") || ctx.Has("CANDELABRA")) adj += 2.0;
                }

                // ---- Brilliant Scarf: the 6th card of the turn is free ----
                if (ctx.Has("BRILLIANT_SCARF"))
                {
                    int effBs = ctx.UseEnhancedCounters ? Math.Max(ctx.BrilliantScarfCounter + simCardsDelta, cardsPlayed) : cardsPlayed;
                    if (effBs == 5)
                    {
                        int cost = 0;
                        try { cost = card.EnergyCost != null ? Math.Max(0, card.EnergyCost.GetWithModifiers(CostModifiers.All)) : 0; }
                        catch (Exception exBs) { BattleTraceRecorder.SafePrintErr("[AiTeammate][Relic] BrilliantScarf cost probe failed: " + exBs.Message); }
                        adj += 10.0 + cost * 8.0;
                    }
                }

                // ---- Iron Club: every 4th card draws ----
                if (ctx.Has("IRON_CLUB"))
                {
                    if (ctx.UseEnhancedCounters)
                    {
                        int effIc = ((ctx.IronClubCounter + simCardsDelta) % 4 + 4) % 4;
                        if (effIc == 3) adj += 6.0;
                    }
                    else if (((cardsPlayed + 1) % 4) == 0)
                    {
                        adj += 6.0;
                    }
                }

                // ---- Pocketwatch: avoid breaking <= 3 card draw-3 window with a low-value 4th card ----
                if (ctx.UseEnhancedCounters && ctx.Has("POCKETWATCH"))
                {
                    int effPw = Math.Max(ctx.PocketwatchCounter + simCardsDelta, cardsPlayed);
                    if (effPw == 3 && baseScore < 18.0) adj -= 10.0;
                }

                // ---- Fiddle: no draw during the turn, so pure draw cards are dead energy ----
                if (ctx.Has("FIDDLE") && (u.Contains("DRAW") || u.Contains("SKIM") || u.Contains("ACROBATICS")
                    || u.Contains("COOLHEADED") || u.Contains("BATTLE_TRANCE")))
                {
                    adj -= 22.0;
                }

                // ---- Runic Pyramid / Ringing Triangle: holding is free, so setup cards keep value ----
                if ((ctx.Has("RUNIC_PYRAMID") || (ctx.Has("RINGING_TRIANGLE") && cardsPlayed == 0)) && IsPower(card))
                {
                    adj += 6.0;
                }

                // ---- Poison / Vulnerable / low-damage multipliers ----
                if (ctx.Has("SNECKO_SKULL") && u.Contains("POISON")) adj += 8.0;
                if (ctx.Has("PAPER_PHROG") && (u.Contains("UPPERCUT") || u.Contains("BASH") || u.Contains("VULNERABLE"))) adj += 6.0;
                if (ctx.Has("THE_BOOT") && IsAttack(card))
                {
                    double perHit = 0.0;
                    try
                    {
                        double dmg = LearnedValueStore.EstimateCardEffectiveDamage(card, actor, target, 1, sim, energyAvailable);
                        int hits = Math.Max(1, LearnedValueStore.GetCardHitCount(card, actor, sim, energyAvailable));
                        perHit = dmg / hits;
                    }
                    catch { }
                    if (perHit > 0 && perHit <= 5.0) adj += 9.0;   // Boot raises every hit to 5
                }

                // ---- Lava Lamp: clean blocks upgrade card rewards ----
                if (ctx.Has("LAVA_LAMP") && IsSkill(card) && u.Contains("BLOCK")) adj += 3.0;

                // ---- Pinkelle-type debuff openers ----
                if (ctx.Has("UNSETTLING_LAMP") && cardsPlayed == 0 && IsSkill(card) && u.Contains("POISON")) adj += 14.0;

                // ---- Reptile Trinket / Belt Buckle potion economy ----
                if (ctx.Has("BELT_BUCKLE") && ctx.PotionCount == 0 && IsSkill(card) && u.Contains("BLOCK")) adj += 4.0;

                // ---- Self-damage cards are free with Tungsten Rod / Demon Tongue ----
                if ((ctx.Has("TUNGSTEN_ROD") || ctx.Has("DEMON_TONGUE")) &&
                    (u.Contains("OFFERING") || u.Contains("BLOODLETTING") || u.Contains("HEMOKINESIS")))
                {
                    adj += 8.0;
                }
            }
            catch { }
            return adj;
        }

        /// <summary>
        /// Turn-end relic value. Folded into EvaluateTerminalBeamScore so the beam prefers lines that
        /// keep Orichalcum/Art of War/Pocketwatch windows alive.
        /// </summary>
        public static double ScoreTerminalRelicAdjustment(Player actor, CombatState cs, int energyLeft,
            int cardsPlayed, int attacksPlayed, int skillsPlayed, int endBlock, int cardsInHand)
        {
            if (actor == null) return 0.0;
            return ScoreTerminalRelicAdjustment(actor, cs, energyLeft, cardsPlayed, attacksPlayed, skillsPlayed, endBlock, cardsInHand,
                cardsPlayed, attacksPlayed, skillsPlayed, BuildCombatContext(actor, cs));
        }

        public static double ScoreTerminalRelicAdjustment(Player actor, CombatState cs, int energyLeft,
            int cardsPlayed, int attacksPlayed, int skillsPlayed, int endBlock, int cardsInHand,
            int simCardsDelta, int simAttacksDelta, int simSkillsDelta)
        {
            if (actor == null) return 0.0;
            return ScoreTerminalRelicAdjustment(actor, cs, energyLeft, cardsPlayed, attacksPlayed, skillsPlayed, endBlock, cardsInHand,
                simCardsDelta, simAttacksDelta, simSkillsDelta, BuildCombatContext(actor, cs));
        }

        /// <summary>Overload that takes an explicit context (used by the unit suite).</summary>
        public static double ScoreTerminalRelicAdjustment(Player actor, CombatState cs, int energyLeft,
            int cardsPlayed, int attacksPlayed, int skillsPlayed, int endBlock, int cardsInHand, CombatRelicContext ctx)
        {
            return ScoreTerminalRelicAdjustment(actor, cs, energyLeft, cardsPlayed, attacksPlayed, skillsPlayed, endBlock, cardsInHand,
                cardsPlayed, attacksPlayed, skillsPlayed, ctx);
        }

        public static double ScoreTerminalRelicAdjustment(Player actor, CombatState cs, int energyLeft,
            int cardsPlayed, int attacksPlayed, int skillsPlayed, int endBlock, int cardsInHand,
            int simCardsDelta, int simAttacksDelta, int simSkillsDelta, CombatRelicContext ctx)
        {
            if (actor == null || ctx == null) return 0.0;
            return ScoreTerminalRelicAdjustmentCore(cs, energyLeft, cardsPlayed, attacksPlayed, skillsPlayed, endBlock, cardsInHand,
                simCardsDelta, simAttacksDelta, simSkillsDelta, ctx);
        }

        /// <summary>Pure testable evaluator for turn-end relic adjustments (no live Player required).</summary>
        public static double EvaluateTerminalRelicPure(CombatRelicContext ctx, int turn, int energyLeft,
            int cardsPlayed, int attacksPlayed, int skillsPlayed, int endBlock, int cardsInHand,
            int simCardsDelta, int simAttacksDelta, int simSkillsDelta)
        {
            if (ctx == null) return 0.0;
            return ScoreTerminalRelicAdjustmentCore(null, energyLeft, cardsPlayed, attacksPlayed, skillsPlayed, endBlock, cardsInHand,
                simCardsDelta, simAttacksDelta, simSkillsDelta, ctx, turn);
        }

        static double ScoreTerminalRelicAdjustmentCore(CombatState cs, int energyLeft,
            int cardsPlayed, int attacksPlayed, int skillsPlayed, int endBlock, int cardsInHand,
            int simCardsDelta, int simAttacksDelta, int simSkillsDelta, CombatRelicContext ctx, int explicitTurn = -1)
        {
            if (ctx == null) return 0.0;
            double v = 0.0;
            try
            {

                // Energy carry-over: the generic "-6 per wasted Energy" term is wrong for these.
                if (ctx.Has("ICE_CREAM") && energyLeft > 0) v += energyLeft * 6.0;
                if (ctx.Has("PAELS_TEARS") && energyLeft >= 1) v += 18.0;

                // Retained Block.
                if (ctx.Has("STURDY_CLAMP") && endBlock > 0) v += Math.Min(endBlock, 10) * 1.4;
                if (ctx.Has("SELF_FORMING_CLAY") && endBlock <= 0) v += 2.0;

                // End-of-turn Block grants.
                if (ctx.Has("ORICHALCUM") && endBlock <= 0) v += 12.0;
                if (ctx.Has("FAKE_ORICHALCUM") && endBlock <= 0) v += 6.0;
                if (ctx.Has("CLOAK_CLASP") && cardsInHand > 0) v += cardsInHand * 1.6;
                if (ctx.Has("PARRYING_SHIELD") && endBlock >= 10) v += 14.0;
                if (ctx.Has("SCREAMING_FLAGON") && cardsInHand == 0) v += 24.0;
                if (ctx.Has("OBSIDIAN_VICE") && cardsInHand > 0) v += cardsInHand * 1.1;
                if (ctx.Has("UNCEASING_TOP") && cardsInHand == 0) v += 9.0;

                // No-Attack payoffs.
                if (ctx.Has("ART_OF_WAR") && attacksPlayed == 0) v += 16.0;
                if (ctx.Has("RIPPLE_BASIN") && attacksPlayed == 0) v += 9.0;

                // Low card count payoffs.
                if (ctx.Has("POCKETWATCH"))
                {
                    if (ctx.UseEnhancedCounters)
                    {
                        int endPw = Math.Max(ctx.PocketwatchCounter + simCardsDelta, cardsPlayed);
                        if (endPw <= 3) v += 13.0;
                        else if (endPw == 4) v -= 6.0;
                    }
                    else if (cardsPlayed <= 3)
                    {
                        v += 13.0;
                    }
                }

                // Cycle-completion counters that land exactly at turn end.
                if (ctx.UseEnhancedCounters)
                {
                    if (ctx.Has("PEN_NIB"))
                    {
                        int endPenNib = ((ctx.PenNibCounter + simAttacksDelta) % 10 + 10) % 10;
                        if (endPenNib == 9) v += 11.0;
                    }
                    if (ctx.Has("NUNCHAKU"))
                    {
                        int endNunchaku = ((ctx.NunchakuCounter + simAttacksDelta) % 10 + 10) % 10;
                        if (endNunchaku == 9) v += 10.0;
                    }
                    if (ctx.Has("TUNING_FORK"))
                    {
                        int tfThresh = ctx.TuningForkThreshold > 0 ? ctx.TuningForkThreshold : 10;
                        int endTf = ((ctx.TuningForkCounter + simSkillsDelta) % tfThresh + tfThresh) % tfThresh;
                        if (endTf == tfThresh - 1) v += 9.0;
                    }
                    if (ctx.Has("HAPPY_FLOWER") && ctx.HappyFlowerNextTurnEnergy)
                    {
                        v += 3.5;
                    }
                }
                else
                {
                    if (ctx.Has("NUNCHAKU") && ((attacksPlayed % 10) == 9)) v += 10.0;
                    if (ctx.Has("TUNING_FORK") && ((skillsPlayed % 10) == 9)) v += 9.0;
                }

                // Paels Eye: a zero-card turn exhausts the hand and grants a fresh turn.
                if (ctx.Has("PAELS_EYE") && cardsPlayed == 0 && cardsInHand > 0) v += 45.0;

                // Stone Calendar countdown: surviving to turn 7 is worth a lot.
                int turn = explicitTurn >= 0 ? explicitTurn : 0;
                if (explicitTurn < 0)
                {
                    try { turn = cs != null ? cs.RoundNumber : 0; }
                    catch (Exception exTurn) { BattleTraceRecorder.SafePrintErr("[AiTeammate][Relic] StoneCalendar round read failed: " + exTurn.Message); }
                }
                int scTurn = (ctx.UseEnhancedCounters && ctx.StoneCalendarCounter > 0) ? ctx.StoneCalendarCounter : turn;
                if (ctx.Has("STONE_CALENDAR") && (scTurn == 6 || scTurn == 7)) v += 10.0;
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Relic] ScoreTerminalRelicAdjustmentCore failed: " + ex.Message);
            }
            return v;
        }

        /// <summary>Pure testable helper for Pen Nib / Nunchaku / Tuning Fork counter step triggers.</summary>
        public static double EvaluateCounterAttackTriggerPure(CombatRelicContext ctx, int simAttacksDelta, double attackDmg, int energyAvailable)
        {
            if (ctx == null || !ctx.UseEnhancedCounters) return 0.0;
            double adj = 0.0;
            if (ctx.Has("PEN_NIB"))
            {
                int effPenNib = ((ctx.PenNibCounter + simAttacksDelta) % 10 + 10) % 10;
                if (effPenNib == 9)
                {
                    adj += 10.0 + Math.Min(60.0, Math.Max(0.0, attackDmg) * 0.55);
                    if (attackDmg > 0.0 && attackDmg <= 6.0 && energyAvailable >= 1) adj -= 8.0;
                }
            }
            if (ctx.Has("NUNCHAKU"))
            {
                int effNunchaku = ((ctx.NunchakuCounter + simAttacksDelta) % 10 + 10) % 10;
                if (effNunchaku == 9) adj += 12.0;
            }
            return adj;
        }

        public static double EvaluateCounterSkillTriggerPure(CombatRelicContext ctx, int simSkillsDelta)
        {
            if (ctx == null || !ctx.UseEnhancedCounters) return 0.0;
            double adj = 0.0;
            if (ctx.Has("TUNING_FORK"))
            {
                int tfThresh = ctx.TuningForkThreshold > 0 ? ctx.TuningForkThreshold : 10;
                int effTf = ((ctx.TuningForkCounter + simSkillsDelta) % tfThresh + tfThresh) % tfThresh;
                if (effTf == tfThresh - 1) adj += 12.0;
            }
            return adj;
        }

        /// <summary>
        /// Extra Block that lands at end of turn and therefore still blocks this turn's incoming.
        /// Added to `totalBlk` BEFORE `netHpLoss` is computed.
        /// </summary>
        public static int GetTurnEndBlockBonus(Player actor, int currentBlock, int cardsInHand)
        {
            if (actor == null) return 0;
            int bonus = 0;
            try
            {
                var ctx = BuildCombatContext(actor);
                if (currentBlock <= 0)
                {
                    if (ctx.Has("ORICHALCUM")) bonus += 6;
                    else if (ctx.Has("FAKE_ORICHALCUM")) bonus += 3;
                }
                if (ctx.Has("CLOAK_CLASP") && cardsInHand > 0) bonus += cardsInHand;
                if (ctx.Has("PARRYING_SHIELD") && (currentBlock + bonus) >= 10) bonus += 0;
            }
            catch { }
            return bonus;
        }

        /// <summary>Potion-side relic value (Reptile Trinket / Belt Buckle / potion belt relics).</summary>
        public static double ScorePotionRelicAdjustment(Player actor, PotionModel potion)
        {
            if (actor == null) return 0.0;
            return ScorePotionRelicAdjustment(actor, potion, BuildCombatContext(actor));
        }

        /// <summary>Overload that takes an explicit context (used by the unit suite).</summary>
        public static double ScorePotionRelicAdjustment(Player actor, PotionModel potion, CombatRelicContext ctx)
        {
            if (actor == null || ctx == null) return 0.0;
            double v = 0.0;
            try
            {
                if (ctx.Has("REPTILE_TRINKET")) v += 14.0;   // +3 Strength this turn
                if (ctx.Has("BELT_BUCKLE") && ctx.PotionCount <= 1) v += 12.0; // drinking it turns on +2 Dex
                if (ctx.Has("WHITE_BEAST_STATUE")) v += 2.0;
            }
            catch { }
            return v;
        }

        /// <summary>Human-readable score line for the decision log.</summary>
        public static string Describe(string id, double score)
        {
            RelicProfile p = Get(id);
            if (p == null) return string.Format("{0}:{1:F1}(unclassified)", Norm(id), score);
            return string.Format("{0}:{1:F1}[{2}#{3:F0}]", Norm(id), score, p.Category, p.BaseMacroTier);
        }
    }
}
