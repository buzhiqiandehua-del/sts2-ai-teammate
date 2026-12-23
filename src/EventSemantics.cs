// Directive #5.175 - full semantic engine for EVERY EventModel in sts2.dll.
//
// Ground truth (sts2.dll reflection only, tests/probe_5_175*.cs):
//   concrete EventModel subclasses = 74
//     63 formal normal events + 8 formal AncientEventModel (Neow/Darv/Nonupeipe/Orobas/
//     Pael/Tanx/Tezcatara/Vakuu) + 3 placeholders (DeprecatedEvent, MockEventModel,
//     DeprecatedAncientEvent)  => FindUnclassifiedEventTypeNames == 0.
//   EventModel  : DynamicVars(DynamicVarSet), CurrentOptions(IReadOnlyList<EventOption>),
//                 IsShared, Owner, Id(ModelId), CanonicalInstance, InitialPageKey.
//   EventOption : TextKey, Title/Description(LocString), IsLocked, IsProceed, Relic(RelicModel),
//                 WillKillPlayer(Func<Player,bool>), OnChosen, BeforeChosen.
//   DynamicVarSet: Keys, Item[string](DynamicVar), typed vars; DynamicVar.IntValue / BaseValue.
//   Runtime state read reflectively (fail-safe): SlipperyBridge._randomCardToLose,
//     RelicTrader._ownedRelics/_newRelics, MuseumOfTorture._offeredRelic,
//     ThermaeNonupeipe._drinkRelic, StoneOfAllTime._drinkAndLiftPotion,
//     WelcomeToWongos._featuredItem, EndlessConveyor._currentDish/_lastDishId,
//     TabletOfTruth._decipherCount, AbyssalBaths._lingerCount, TinkerTime._chosenCardType.
//
// Godot-free: every type below is plain data + pure math, so unit tests can construct a
// context with no live game objects and assert exact option orderings.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace AiTeammate
{
    public enum EventCategory
    {
        Normal = 0,
        Ancient = 1,
        Placeholder = 2
    }

    public enum EventRiskClass
    {
        Safe = 0,
        Costly = 1,
        SelfHarm = 2,
        Lethal = 3,
        Abandon = 4
    }

    public sealed class EventProfile
    {
        public string TypeName;
        public string IdEntry;
        public EventCategory Category;
        public bool IsShared;
        public string Note;

        public EventProfile(string typeName, string id, EventCategory category, bool shared, string note)
        {
            TypeName = typeName;
            IdEntry = id == null ? "" : id;
            Category = category;
            IsShared = shared;
            Note = note == null ? "" : note;
        }
    }

    /// <summary>Registry over all 74 concrete EventModel subclasses found in sts2.dll.</summary>
    public static class EventSemanticRegistry
    {
        public const int ExpectedEventTypeCount = 74;

        private static readonly Dictionary<string, EventProfile> Map =
            new Dictionary<string, EventProfile>(StringComparer.OrdinalIgnoreCase);

        static EventSemanticRegistry()
        {
            // 63 formal normal events.
            Add("AbyssalBaths", "ABYSSAL_BATHS", false, "Damage/MaxHp ladder; ABSTAIN free heal; EXIT_BATHS safe");
            Add("Amalgamator", "AMALGAMATOR", false, "two Strikes/Defends -> upgraded ultimate");
            Add("AromaOfChaos", "AROMA_OF_CHAOS", false, "upgrade a key card vs transform a basic");
            Add("BattlewornDummy", "BATTLEWORN_DUMMY", true, "shared fight; 3 gear tiers / 2 upgrades / potion");
            Add("BrainLeech", "BRAIN_LEECH", false, "5 HP for colourless reward vs free class-card pick");
            Add("Bugslayer", "BUGSLAYER", false, "Exterminate multi-hit AOE vs Squash 10 dmg 2 vulnerable");
            Add("ByrdonisNest", "BYRDONIS_NEST", false, "ByrdonisEgg quest chain vs MaxHP");
            Add("ColorfulPhilosophers", "COLORFUL_PHILOSOPHERS", false, "PrismaticGem mixed-pool +1 energy");
            Add("ColossalFlower", "COLOSSAL_FLOWER", false, "3-stage 18 HP investment -> PollinousCore");
            Add("CrystalSphere", "CRYSTAL_SPHERE", false, "pay gold or take Debt curse for foresight");
            Add("DenseVegetation", "DENSE_VEGETATION", true, "shared: REST->FIGHT heal 30% vs TRUDGE_ON 8 HP+gold");
            Add("DollRoom", "DOLL_ROOM", false, "5 HP 2-choice / 15 HP 3-choice relic dolls");
            Add("DoorsOfLightAndDark", "DOORS_OF_LIGHT_AND_DARK", false, "DARK free remove / LIGHT free upgrade (no HP cost!)");
            Add("DrowningBeacon", "DROWNING_BEACON", false, "free glow potion vs MaxHP loss for FresnelLens enchant");
            Add("EndlessConveyor", "ENDLESS_CONVEYOR", false, "8 dish titles; OBSERVE_CHEF free upgrade; LEAVE");
            Add("FakeMerchant", "FAKE_MERCHANT", false, "custom shop, keep flow reachable");
            Add("FieldOfManSizedHoles", "FIELD_OF_MAN_SIZED_HOLES", false, "PerfectFit enchant vs Normality curse");
            Add("GraveOfTheForgotten", "GRAVE_OF_THE_FORGOTTEN", false, "ForgottenSoul exhaust relic vs Decay+SoulsPower");
            Add("HungryForMushrooms", "HUNGRY_FOR_MUSHROOMS", false, "Fragrant (HP->upgrades) vs BigMushroom (-1 draw/turn)");
            Add("InfestedAutomaton", "INFESTED_AUTOMATON", false, "random Power vs random 0-cost card");
            Add("JungleMazeAdventure", "JUNGLE_MAZE_ADVENTURE", true, "shared: 18 HP for 150 gold vs free 50 gold");
            Add("LostWisp", "LOST_WISP", false, "Decay curse -> AOE Power relic vs free gold");
            Add("LuminousChoir", "LUMINOUS_CHOIR", false, "149 gold relic vs remove 2 + SporeMind curse");
            Add("MorphicGrove", "MORPHIC_GROVE", true, "lose all gold -> 2 transforms vs LONER +5 MaxHP");
            Add("MuseumOfTorture", "MUSEUM_OF_TORTURE", false, "OfferedRelic + random curse vs -10 MaxHP");
            Add("PotionCourier", "POTION_COURIER", false, "3 tainted potions vs 1 rare potion");
            Add("PunchOff", "PUNCH_OFF", true, "shared: fight for better reward vs NAB Injury->relic");
            Add("RanwidTheElder", "RANWID_THE_ELDER", false, "potion/100 gold/relic -> relic(s)");
            Add("Reflections", "REFLECTIONS", false, "down2/up4 vs deck double + BadLuck");
            Add("RelicTrader", "RELIC_TRADER", false, "TOP/MIDDLE/BOTTOM: swap relic if net > +8");
            Add("RoomFullOfCheese", "ROOM_FULL_OF_CHEESE", false, "14 HP -> per-combat MaxHP growth vs 8 HP 8-choice-2");
            Add("RoundTeaParty", "ROUND_TEA_PARTY", false, "PICK_FIGHT vs RoyalPoison full-heal tea");
            Add("SapphireSeed", "SAPPHIRE_SEED", false, "EAT heal+upgrade vs PLANT Sown enchant");
            Add("SelfHelpBook", "SELF_HELP_BOOK", false, "Sharp/Nimble/Swift enchant selection");
            Add("ShrineOfTheWarlord", "SHRINE_OF_THE_WARLORD", false, "Clumsy->MightyWings vs weapon/shield");
            Add("SlipperyBridge", "SLIPPERY_BRIDGE", false, "OVERCOME removes RandomCardToLose; HOLD_ON rerolls");
            Add("SpiralingWhirlpool", "SPIRALING_WHIRLPOOL", false, "Spiral enchant vs free heal");
            Add("SpiritGrafter", "SPIRIT_GRAFTER", false, "heal 25 + flight vs -10 HP upgrade");
            Add("StoneOfAllTime", "STONE_OF_ALL_TIME", false, "6 HP Vigorous enchant vs lift potion");
            Add("SunkenStatue", "SUNKEN_STATUE", false, "SwordOfStone elite-kill relic vs MaxHP dive");
            Add("SunkenTreasury", "SUNKEN_TREASURY", false, "60 gold safe vs 333 gold + Greed");
            Add("Symbiote", "SYMBIOTE", false, "Corrupted +50% dmg -2 HP vs transform junk");
            Add("TabletOfTruth", "TABLET_OF_TRUTH", false, "DecipherMaxHpLoss floor; SMASH heal; GIVE_UP");
            Add("TeaMaster", "TEA_MASTER", false, "BoneTea/EmberTea vs TeaOfDiscourtesy stun relic");
            Add("TheArchitect", "THE_ARCHITECT", false, "dialogue -> WinRun, auto-advance");
            Add("TheFutureOfPotions", "THE_FUTURE_OF_POTIONS", false, "sacrifice potion -> MaxHP / upgrade");
            Add("TheLanternKey", "THE_LANTERN_KEY", false, "LanternKey quest vs 100 gold");
            Add("TheLegendsWereTrue", "THE_LEGENDS_WERE_TRUE", false, "free SpoilsMap quest vs 8 HP+potion");
            Add("ThermaeNonupeipe", "THERMAE_NONUPEIPE", false, "BathTowel 88 g vs BathRobes vs 31 HP+3 Guilt");
            Add("ThisOrThat", "THIS_OR_THAT", false, "Clumsy->relic vs HP->gold");
            Add("TinkerTime", "TINKER_TIME", false, "MadScience Type/Rider customisation");
            Add("TrashHeap", "TRASH_HEAP", false, "8 HP old relic vs free 100 gold + old card");
            Add("Trial", "TRIAL", false, "ACCEPT always; REJECT/DOUBLE_DOWN abandon the run");
            Add("UnrestSite", "UNREST_SITE", false, "full heal + PoorSleep vs -8 MaxHP relic");
            Add("WarHistorianRepy", "WAR_HISTORIAN_REPY", false, "HistoryCourse vs 2 relics + 2 potions");
            Add("WaterfallOfObviousSecrets", "WATERFALL_OF_OBVIOUS_SECRETS", false, "NEGOTIATE rare / BE_NICE dagger / BEAT_UP relic+2 guilt");
            Add("WaterloggedScriptorium", "WATERLOGGED_SCRIPTORIUM", false, "Steady enchant(s) vs +6 MaxHP");
            Add("WelcomeToWongos", "WELCOME_TO_WONGOS", false, "LEAVE downgrades a card; boxes/relics cost gold");
            Add("Wellspring", "WELLSPRING", false, "free potion vs remove 1 + Guilt");
            Add("WhisperingHollow", "WHISPERING_HOLLOW", false, "35 gold 2 potions vs 9 HP transform");
            Add("WoodCarvings", "WOOD_CARVINGS", false, "Peck / ToricToughness / Slither");
            Add("WuppyInTrouble", "WUPPY_IN_TROUBLE", false, "shared Wuppy 30/60 HP absorb chain");
            Add("ZenWeaver", "ZEN_WEAVER", false, "Enlightenment / remove 1 / remove 2 by gold");

            // 8 formal Ancient (Neow-tier) events.
            Add("Neow", "NEOW", true, "ancient: relic/curse/MaxHP trade-offs");
            Add("Darv", "DARV", true, "ancient: relic + gold/Curse trade-offs");
            Add("Nonupeipe", "NONUPEIPE", true, "ancient: relic + potion/gold trade-offs");
            Add("Orobas", "OROBAS", true, "ancient: PrismaticGem mixed-pool trade-off");
            Add("Pael", "PAEL", true, "ancient: dragon relic chain");
            Add("Tanx", "TANX", true, "ancient: relic/gold trade-offs");
            Add("Tezcatara", "TEZCATARA", true, "ancient: nutrition soup relic chain");
            Add("Vakuu", "VAKUUS", true, "ancient: relic/Curse trade-offs");

            // 3 placeholders (still concrete -> audit must know them).
            Add("DeprecatedEvent", "DEPRECATED_EVENT", false, "placeholder");
            Add("MockEventModel", "MOCK_EVENT", false, "placeholder/test fixture");
            Add("DeprecatedAncientEvent", "DEPRECATED_ANCIENT_EVENT", false, "placeholder");
        }

        private static void Add(string typeName, string id, bool shared, string note)
        {
            if (string.IsNullOrEmpty(typeName)) return;
            EventCategory cat = EventCategory.Normal;
            if (typeName.IndexOf("Deprecated", StringComparison.Ordinal) >= 0 ||
                typeName.IndexOf("Mock", StringComparison.Ordinal) >= 0)
                cat = EventCategory.Placeholder;
            else if (typeName == "Neow" || typeName == "Darv" || typeName == "Nonupeipe" ||
                     typeName == "Orobas" || typeName == "Pael" || typeName == "Tanx" ||
                     typeName == "Tezcatara" || typeName == "Vakuu")
                cat = EventCategory.Ancient;
            Map[typeName] = new EventProfile(typeName, id, cat, shared, note);
        }

        public static int Count { get { return Map.Count; } }

        public static EventProfile Get(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            EventProfile p;
            return Map.TryGetValue(name, out p) ? p : null;
        }

        public static bool IsRegistered(string name) { return Get(name) != null; }

        /// <summary>Returns every supplied type name that has no semantic profile (audit expects 0).</summary>
        public static List<string> FindUnclassifiedEventTypeNames(IEnumerable<string> typeNames)
        {
            List<string> missing = new List<string>();
            if (typeNames == null) return missing;
            foreach (string n in typeNames)
            {
                if (string.IsNullOrEmpty(n)) continue;
                if (!Map.ContainsKey(n) && !missing.Contains(n)) missing.Add(n);
            }
            missing.Sort(StringComparer.Ordinal);
            return missing;
        }
    }

    /// <summary>
    /// Pure-data snapshot of everything option scoring needs. Can be built by hand in a unit test
    /// or by EventRuntimeExtractor.FromLive() from Player / IRunState / EventModel / EventOption.
    /// </summary>
    public sealed class EventDecisionContext
    {
        public int CurrentHp = 1;
        public int MaxHp = 1;
        public int InitialMaxHp = 70;
        public double HpRatio = 1.0;
        public double TeammateHpRatio = 1.0;
        public double MinTeamHpRatio = 1.0;
        public int Gold;
        public int ActIndex;
        public int TotalFloor;
        public int DeckSize;
        public int CurseCount;
        public int BasicCardCount;
        public int UpgradableCount;
        public int UnupgradedKeyCount;
        public int OpenPotionSlots;
        public int PotionCount;
        public int AttackCount;
        public int SkillCount;
        public int PowerCount;
        /// <summary>#5.189: total AoE (AllEnemies) cards across BOTH decks. Used by DenseVegetation.</summary>
        public int TeamAoeCount;
        public string CharacterId = "";
        public bool IsSharedEvent;

        // Per-page dynamic variables read from EventModel.DynamicVars.
        private readonly Dictionary<string, int> _dyn = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _dynStr = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public int Dyn(string name, int fallback)
        {
            if (string.IsNullOrEmpty(name)) return fallback;
            int v;
            return _dyn.TryGetValue(name, out v) ? v : fallback;
        }

        public string DynStr(string name, string fallback)
        {
            if (string.IsNullOrEmpty(name)) return fallback;
            string v;
            return _dynStr.TryGetValue(name, out v) ? v : fallback;
        }

        public void SetDyn(string name, int value) { if (!string.IsNullOrEmpty(name)) _dyn[name] = value; }
        public void SetDynStr(string name, string value) { if (!string.IsNullOrEmpty(name)) _dynStr[name] = value ?? ""; }

        // Current EventOption metadata.
        public string TextKey = "";
        public string OptionTitle = "";
        public string OptionDescription = "";
        public bool IsThirdPartyModEvent;
        public string RelicId = "";
        public double RelicScore;
        public bool RelicHarmful;
        public bool WillKillPlayer;
        public bool IsLocked;
        public bool IsProceed;

        // Special per-event runtime state (reflected from live instances; settable in tests).
        public string RandomCardToLoseId = "";
        public bool RandomCardToLoseJunk;
        public bool RandomCardToLoseKey;
        public double OwnedRelicScore;
        public double NewRelicScore;
        public double[] OwnedRelicScores;
        public double[] NewRelicScores;
        public int RelicOptionIndex = -1;
        public string OfferedRelicId = "";
        public double OfferedRelicScore;
        public string DrinkRelicId = "";
        public double DrinkRelicScore;
        public string DrinkPotionId = "";
        public double DrinkPotionValue;
        public string FeaturedRelicId = "";
        public double FeaturedRelicScore;
        public string CurrentDishTitle = "";
        public int RoomsUntilBoss = 99;
        public int LingerCount;
        public int DecipherCount;
        public int HoldOnCount;
        public int DigCount;
        public bool HasLanternKey;
        public bool HasByrdonisEgg;
        public bool HasSpoilsMap;
        public string TrialDefendant = "NONDESCRIPT";
        public double RemoveSpecificCardValue;
        public int WuppyHpGain;
        public string TinkerType = "";
        public string TinkerRider = "";

        public static EventDecisionContext Neutral()
        {
            EventDecisionContext c = new EventDecisionContext();
            c.CurrentHp = 70;
            c.MaxHp = 70;
            c.InitialMaxHp = 70;
            c.HpRatio = 1.0;
            c.MinTeamHpRatio = 1.0;
            c.TeammateHpRatio = 1.0;
            c.Gold = 100;
            c.DeckSize = 10;
            c.UnupgradedKeyCount = 4;
            c.OpenPotionSlots = 3;
            c.RoomsUntilBoss = 99;
            return c;
        }
    }

    /// <summary>
    /// Exact structured cost/benefit of one option. Net() converts every field into a single
    /// comparable score using the shared exchange rates; this replaces blind keyword matching.
    /// </summary>
    public sealed class EventOptionOutcome
    {
        // ---- costs ----
        public int HpLoss;
        public int MaxHpLoss;
        public int GoldCost;
        public bool LoseAllGold;
        public readonly List<string> CurseIds = new List<string>();
        public int DowngradeCount;
        public double RemoveSpecificCardValue;
        public int LosePotionValue;
        public int LoseRelicValue;
        public bool EntersCombat;
        public double CombatDifficulty;
        public bool IsShared;
        public bool IsFatalOrAbandon;
        public double NegativeRelicPenalty;

        // ---- benefits ----
        public int HealAmount;
        public bool FullHeal;
        public int MaxHpGain;
        public int GoldGain;
        public int RelicCount;
        public readonly List<string> SpecificRelicIds = new List<string>();
        public int RemoveCardCount;
        public int UpgradeCardCount;
        public bool UpgradeAllDeck;
        public int TransformCardCount;
        public string EnchantmentId = "";
        public readonly List<string> SpecificCardIds = new List<string>();
        public int CardRewardCount;
        public int PotionCount;
        public double QuestChainBonus;
        public double SpecialBonus;
        public int WuppyHpGain;

        // ---- classification aids ----
        public EventRiskClass Risk = EventRiskClass.Safe;
        public string Summary = "";

        public EventOptionOutcome Curse(string id)
        {
            if (!string.IsNullOrEmpty(id)) CurseIds.Add(id);
            return this;
        }

        public EventOptionOutcome Relic(string id)
        {
            if (!string.IsNullOrEmpty(id)) SpecificRelicIds.Add(id);
            return this;
        }

        public EventOptionOutcome Card(string id)
        {
            if (!string.IsNullOrEmpty(id)) SpecificCardIds.Add(id);
            return this;
        }

        /// <summary>Hard lethal floor used by both P1 and P2 (MaxHP must never drop below it).</summary>
        public const int MinAllowedMaxHp = 35;

        public static int MaxHpFloor(EventDecisionContext c)
        {
            int init = c != null && c.InitialMaxHp > 0 ? c.InitialMaxHp : 70;
            return Math.Max(MinAllowedMaxHp, (int)Math.Ceiling(init * 0.55));
        }

        public static double CurseSeverity(string id)
        {
            string s = (id ?? "").ToUpperInvariant();
            if (s.Contains("NORMALITY")) return 95.0;
            if (s.Contains("REGRET")) return 34.0;
            if (s.Contains("DECAY") || s.Contains("PAIN")) return 30.0;
            if (s.Contains("DOUBT") || s.Contains("SHAME")) return 28.0;
            if (s.Contains("BADLUCK") || s.Contains("BAD_LUCK")) return 26.0;
            if (s.Contains("SPOREMIND") || s.Contains("SPORE_MIND") || s.Contains("GUILTY")) return 22.0;
            if (s.Contains("CLUMSY") || s.Contains("INJURY") || s.Contains("POORSLEEP") || s.Contains("POOR_SLEEP") || s.Contains("DEBT")) return 12.0;
            return 20.0;
        }

        public static double HarmfulRelicPenalty(string id)
        {
            string s = (id ?? "").ToUpperInvariant();
            if (s.Contains("ROYALPOISON") || s.Contains("ROYAL_POISON")) return 38.0;
            if (s.Contains("BIGMUSHROOM") || s.Contains("BIG_MUSHROOM")) return 44.0;
            if (s.Contains("TEAOFDISCOURTESY") || s.Contains("TEA_OF_DISCOURTESY")) return 30.0;
            return 0.0;
        }

        public static double EnchantmentValue(string id, EventDecisionContext c)
        {
            string s = (id ?? "").ToUpperInvariant();
            if (s.Contains("PERFECTFIT") || s.Contains("PERFECT_FIT")) return 22.0;
            if (s.Contains("SOULSPOWER") || s.Contains("SOULS_POWER")) return 26.0;
            if (s.Contains("CORRUPTED")) return 24.0 + (c != null ? Math.Min(20.0, c.AttackCount * 2.0) : 0.0);
            if (s.Contains("SPIRAL")) return 18.0;
            if (s.Contains("VIGOROUS")) return 20.0;
            if (s.Contains("SOWN")) return 22.0 + (c != null ? Math.Min(16.0, c.BasicCardCount * 2.0) : 0.0);
            if (s.Contains("SHARP")) return 20.0;
            if (s.Contains("NIMBLE")) return 18.0;
            if (s.Contains("SWIFT")) return 18.0;
            if (s.Contains("STEADY")) return 18.0;
            if (s.Contains("SLITHER")) return c != null && c.BasicCardCount >= 3 ? 12.0 : 2.0;
            return 12.0;
        }

        /// <summary>Converts the structured outcome into one net expected score.</summary>
        public double Net(EventDecisionContext c)
        {
            if (IsFatalOrAbandon) return -10000.0;
            if (c == null) c = EventDecisionContext.Neutral();

            double hpRatio = c.MaxHp > 0 ? Math.Max(0.0, Math.Min(1.0, c.CurrentHp / (double)c.MaxHp)) : 0.5;
            double score = 0.0;

            // --- HP loss: cheap at full, punishing when hurt, fatal if it would kill ---
            if (HpLoss > 0)
            {
                int after = c.CurrentHp - HpLoss;
                if (after <= 0 && !FullHeal && HealAmount < HpLoss) return -10000.0;
                double urgency = 1.0 + (1.0 - hpRatio) * 2.5;
                score -= HpLoss * urgency;
                if (after > 0 && after <= 8) score -= 20.0;
            }

            // --- MaxHP loss: hard survival floor, then linear cost ---
            if (MaxHpLoss > 0)
            {
                int afterMax = c.MaxHp - MaxHpLoss;
                if (afterMax <= 1 || afterMax < MaxHpFloor(c)) return -10000.0;
                score -= MaxHpLoss * 2.4;
            }

            // --- Gold ---
            if (GoldCost > 0)
            {
                if (c.Gold < GoldCost) return -900.0;
                score -= GoldCost * 0.085;
            }
            if (LoseAllGold) score -= Math.Max(6.0, c.Gold * 0.08);
            score += GoldGain * 0.085;

            // --- Curses (Normality is effectively run-ending) ---
            for (int i = 0; i < CurseIds.Count; i++) score -= CurseSeverity(CurseIds[i]);

            // --- Relics ---
            score += RelicCount * 22.0;
            for (int i = 0; i < SpecificRelicIds.Count; i++)
            {
                string rid = SpecificRelicIds[i];
                bool matchesCtx = c.RelicId != null && string.Equals(c.RelicId, rid, StringComparison.OrdinalIgnoreCase);
                double val = matchesCtx ? c.RelicScore : 0.0;
                RelicProfile prof = RelicSemanticRegistry.Get(rid);
                if (prof != null && val == 0.0 && !(matchesCtx && c.RelicHarmful)) val = prof.BaseMacroTier * 6.0;
                if (val == 0.0 && !(matchesCtx && c.RelicHarmful)) val = 20.0;
                val -= HarmfulRelicPenalty(rid);
                score += val;
            }
            score -= LoseRelicValue;
            score -= NegativeRelicPenalty;

            // --- Healing / MaxHP gain ---
            if (HealAmount > 0 || FullHeal)
            {
                int healed = FullHeal ? Math.Max(0, c.MaxHp - c.CurrentHp) : Math.Min(HealAmount, Math.Max(0, c.MaxHp - c.CurrentHp));
                double need = 0.45 + (1.0 - hpRatio) * 2.2;
                score += healed * need;
                if (hpRatio >= 0.98 && healed <= 0) score -= 6.0;
                if (hpRatio <= 0.35) score += 12.0;
            }
            score += MaxHpGain * 2.2;

            // --- Deck operations ---
            if (RemoveCardCount > 0)
            {
                double removeValue = c.CurseCount > 0 || c.BasicCardCount >= 3 ? 11.0 : 5.0;
                score += RemoveCardCount * removeValue;
            }
            score -= RemoveSpecificCardValue > 0 ? RemoveSpecificCardValue : c.RemoveSpecificCardValue;
            if (DowngradeCount > 0) score -= DowngradeCount * 14.0;
            if (UpgradeCardCount > 0)
            {
                double upValue = c.UnupgradedKeyCount > 0 ? 12.0 : 7.0;
                score += UpgradeCardCount * upValue;
            }
            if (UpgradeAllDeck) score += Math.Max(0, c.UnupgradedKeyCount) * 10.0;
            if (TransformCardCount > 0)
                score += TransformCardCount * (c.BasicCardCount > 0 ? 10.0 : 5.0);
            if (!string.IsNullOrEmpty(EnchantmentId)) score += EnchantmentValue(EnchantmentId, c);
            score += CardRewardCount * 16.0;
            if (PotionCount > 0)
            {
                double p = 9.0;
                if (c.OpenPotionSlots <= 0) p = 2.0;
                score += PotionCount * p;
            }
            score -= LosePotionValue;

            // --- Combat / shared events ---
            if (EntersCombat)
            {
                score -= 10.0 + (1.0 - hpRatio) * 26.0 + CombatDifficulty;
                if (c.MinTeamHpRatio > 0 && c.MinTeamHpRatio <= 0.35) score -= 24.0;
            }
            if (IsShared) score += 2.0;

            score += QuestChainBonus;
            score += SpecialBonus;

            if (c.IsLocked) score -= 1000.0;
            if (c.WillKillPlayer) score = -10000.0;
            return score;
        }

        public EventRiskClass GetRisk(EventDecisionContext c)
        {
            if (IsFatalOrAbandon || (c != null && c.WillKillPlayer)) return EventRiskClass.Abandon;
            if (MaxHpLoss > 0 || HpLoss > 0 || CurseIds.Count > 0 || EntersCombat) return EventRiskClass.SelfHarm;
            if (GoldCost > 0 || DowngradeCount > 0 || LoseAllGold || NegativeRelicPenalty > 0) return EventRiskClass.Costly;
            return EventRiskClass.Safe;
        }
    }
}
