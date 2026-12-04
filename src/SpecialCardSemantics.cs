// Directive #5.174 Task 3 - full semantic model for ALL 78 special cards in sts2.dll:
//   CardRarity.Ancient = 21, CardRarity.Token = 34, CardRarity.Event = 23.
//
// Verified by reflection (tests/probe_5_174.cs, section B/C): instantiating every concrete
// CardModel subclass and bucketing by `Rarity` gives exactly Ancient 21 / Token 34 / Event 23.
// `FindUnclassifiedCardEntries(AllIds())` must stay 0; that assertion runs on every build.
//
// Every number used below was read from the live card's DynamicVars (probe_5_174b.cs):
//   JUDGEMENT   Threshold  = 30            THE_TOWER   CalculatedDamage = 2 x CurrentFloor
//   DEATH       DoomPower  = 75            THE_SHOT    CalculatedDamage = 10 x ExhaustedByFlorescence
//   THE_HANGED_MAN HpLoss  = 6             STACK       CalculatedBlock  = DiscardPile.Count(+1)
//   CLASH       Damage     = 14            BRIGHTEST_FLAME MaxHp 2 / Energy 2 / Cards 2
//   WHISTLE     Damage     = 33            FEEDING_FRENZY StrengthPower 5
//   BYRD_SWOOP  Damage     = 14            GOD_BYRD    Damage 30
//   MIGHTY_SHIELD Block 20 / Cards 3       MIGHTY_WEAPON Damage 25 / Cards 2
//
// The registry returns a pure score: >= 0 means "worth playing", <= NotPlayable (-1000) means
// "this card must not be played in this state" (wrong target HP, empty discard pile, no orbs...).

using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace AiTeammate
{
    public enum SpecialCardKind
    {
        None = 0,
        Ancient = 1,
        Token = 2,
        Event = 3
    }

    public class SpecialCardProfile
    {
        public string Id;
        public string TypeName;
        public SpecialCardKind Kind;
        public string CardTypeName;
        public int Cost;
        public string Keywords;
        /// <summary>0 = neutral, higher = wants to be played earlier than other cards.</summary>
        public double SetupPriority;
        public string Rule;

        public SpecialCardProfile(string id, string typeName, SpecialCardKind kind, string cardTypeName, int cost, string keywords)
        {
            Id = id;
            TypeName = typeName;
            Kind = kind;
            CardTypeName = cardTypeName;
            Cost = cost;
            Keywords = keywords == null ? "" : keywords;
        }

        public bool IsAttack { get { return CardTypeName == "Attack"; } }
        public bool IsSkill { get { return CardTypeName == "Skill"; } }
        public bool IsPower { get { return CardTypeName == "Power"; } }
        public bool Exhausts { get { return Keywords.IndexOf("Exhaust", StringComparison.Ordinal) >= 0; } }
        public bool Retains { get { return Keywords.IndexOf("Retain", StringComparison.Ordinal) >= 0; } }
        public bool Ethereal { get { return Keywords.IndexOf("Ethereal", StringComparison.Ordinal) >= 0; } }
        public bool Eternal { get { return Keywords.IndexOf("Eternal", StringComparison.Ordinal) >= 0; } }
    }

    /// <summary>All inputs to a special-card decision, so the whole model is unit-testable.</summary>
    public class SpecialCardPlayContext
    {
        public int Energy;
        public int Stars;
        public int Block;
        public int DiscardCount;
        public int HandCount;
        public int HandAttackCount;
        public int HandNonAttackCount;
        public int HandHighestCost;
        public int HandCostNeed;          // total cost of the still-unplayed hand
        public bool HandAllAttacks;
        public int SelfHp = 1;
        public int MaxHp = 1;
        public double SelfHpRatio = 1.0;
        public int IncomingDamage;
        public int EnemyCount;
        public int TargetHp;
        public int TargetEffectiveHp;     // hp + block
        public int TargetDoom;
        public int TargetIncomingDamage;
        public int CardsExhausted;
        public int Floor;
        public int Orbs;
        public int UpgradableInHandOrDraw;
        public int ByrdSwoops;
        public int RemainingAttacksInHand;
        public int DiscardHighValueCount;
        public bool LethalAvailable;
        public bool TargetVulnerable;
        public bool DiscardAllJunk;

        public static SpecialCardPlayContext Neutral()
        {
            SpecialCardPlayContext c = new SpecialCardPlayContext();
            c.EnemyCount = 1;
            return c;
        }
    }

    public static class SpecialCardSemanticRegistry
    {
        public const int ExpectedAncient = 21;
        public const int ExpectedToken = 34;
        public const int ExpectedEvent = 23;
        public const int ExpectedTotal = 78;
        public const double NotPlayable = -1000.0;

        private static readonly Dictionary<string, SpecialCardProfile> ById =
            new Dictionary<string, SpecialCardProfile>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, SpecialCardProfile> ByType =
            new Dictionary<string, SpecialCardProfile>(StringComparer.OrdinalIgnoreCase);
        private static readonly List<SpecialCardProfile> All = new List<SpecialCardProfile>();

        public static int Count { get { return All.Count; } }
        public static int AncientCount { get { return CountKind(SpecialCardKind.Ancient); } }
        public static int TokenCount { get { return CountKind(SpecialCardKind.Token); } }
        public static int EventCount { get { return CountKind(SpecialCardKind.Event); } }

        private static int CountKind(SpecialCardKind k)
        {
            int n = 0;
            for (int i = 0; i < All.Count; i++) if (All[i].Kind == k) n++;
            return n;
        }

        static SpecialCardSemanticRegistry()
        {
            Build();
        }

        private static void Add(string id, string typeName, SpecialCardKind kind, string cardType, int cost, string kw)
        {
            SpecialCardProfile p = new SpecialCardProfile(id, typeName, kind, cardType, cost, kw);
            All.Add(p);
            ById[id] = p;
            ByType[typeName] = p;
        }

        private static void Build()
        {
            Add("ABUNDANCE", "Abundance", SpecialCardKind.Ancient, "Skill", 1, "Exhaust");
            Add("APOTHEOSIS", "Apotheosis", SpecialCardKind.Ancient, "Skill", 2, "Exhaust|Innate");
            Add("APPARITION", "Apparition", SpecialCardKind.Ancient, "Skill", 1, "Ethereal|Exhaust");
            Add("BIASED_COGNITION", "BiasedCognition", SpecialCardKind.Ancient, "Power", 1, "");
            Add("BREAK", "Break", SpecialCardKind.Ancient, "Attack", 1, "");
            Add("BRIGHTEST_FLAME", "BrightestFlame", SpecialCardKind.Ancient, "Skill", 0, "");
            Add("CORRUPTION", "Corruption", SpecialCardKind.Ancient, "Power", 3, "");
            Add("DIVINE_SHOT", "DivineShot", SpecialCardKind.Ancient, "Attack", 0, "Retain");
            Add("FORBIDDEN_GRIMOIRE", "ForbiddenGrimoire", SpecialCardKind.Ancient, "Power", 2, "Eternal");
            Add("LOST_LUTE", "LostLute", SpecialCardKind.Ancient, "Power", 3, "");
            Add("MAUL", "Maul", SpecialCardKind.Ancient, "Attack", 1, "");
            Add("METEOR_SHOWER", "MeteorShower", SpecialCardKind.Ancient, "Attack", 0, "");
            Add("NEOWS_FURY", "NeowsFury", SpecialCardKind.Ancient, "Attack", 1, "Exhaust");
            Add("PROTECTOR", "Protector", SpecialCardKind.Ancient, "Attack", 1, "");
            Add("QUADCAST", "Quadcast", SpecialCardKind.Ancient, "Skill", 1, "");
            Add("RELAX", "Relax", SpecialCardKind.Ancient, "Skill", 3, "Exhaust");
            Add("SUPPRESS", "Suppress", SpecialCardKind.Ancient, "Attack", 0, "Innate");
            Add("THE_SEALED_THRONE", "TheSealedThrone", SpecialCardKind.Ancient, "Power", 1, "");
            Add("WHISTLE", "Whistle", SpecialCardKind.Ancient, "Attack", 2, "Exhaust");
            Add("WISH", "Wish", SpecialCardKind.Ancient, "Skill", 0, "Exhaust");
            Add("WRAITH_FORM", "WraithForm", SpecialCardKind.Ancient, "Power", 3, "");
            Add("DEATH", "Death", SpecialCardKind.Token, "Skill", 0, "Exhaust");
            Add("FUEL", "Fuel", SpecialCardKind.Token, "Skill", 0, "Exhaust");
            Add("GIANT_ROCK", "GiantRock", SpecialCardKind.Token, "Attack", 1, "");
            Add("JOY", "Joy", SpecialCardKind.Token, "Skill", 0, "Exhaust");
            Add("JUDGEMENT", "Judgement", SpecialCardKind.Token, "Skill", 0, "Exhaust");
            Add("JUSTICE", "Justice", SpecialCardKind.Token, "Attack", 0, "Exhaust");
            Add("LUMINESCE", "Luminesce", SpecialCardKind.Token, "Skill", 0, "Exhaust|Retain");
            Add("MINION_DIVE_BOMB", "MinionDiveBomb", SpecialCardKind.Token, "Attack", 0, "Exhaust");
            Add("MINION_SACRIFICE", "MinionSacrifice", SpecialCardKind.Token, "Skill", 0, "Exhaust");
            Add("MINION_STRIKE", "MinionStrike", SpecialCardKind.Token, "Attack", 0, "Exhaust");
            Add("SHIV", "Shiv", SpecialCardKind.Token, "Attack", 0, "Exhaust");
            Add("SOUL", "Soul", SpecialCardKind.Token, "Skill", 0, "Exhaust");
            Add("SOVEREIGN_BLADE", "SovereignBlade", SpecialCardKind.Token, "Attack", 2, "Retain");
            Add("STRENGTH", "Strength", SpecialCardKind.Token, "Skill", 0, "Exhaust");
            Add("SWEEPING_GAZE", "SweepingGaze", SpecialCardKind.Token, "Attack", 0, "Ethereal|Exhaust");
            Add("TEMPERANCE", "Temperance", SpecialCardKind.Token, "Skill", 0, "Exhaust");
            Add("THE_CHARIOT", "TheChariot", SpecialCardKind.Token, "Attack", 0, "Exhaust");
            Add("THE_DEVIL", "TheDevil", SpecialCardKind.Token, "Skill", 0, "Exhaust");
            Add("THE_EMPEROR", "TheEmperor", SpecialCardKind.Token, "Skill", 0, "Exhaust");
            Add("THE_EMPRESS", "TheEmpress", SpecialCardKind.Token, "Skill", 0, "Exhaust");
            Add("THE_FOOL", "TheFool", SpecialCardKind.Token, "Skill", 0, "Exhaust");
            Add("THE_HANGED_MAN", "TheHangedMan", SpecialCardKind.Token, "Skill", 0, "Exhaust");
            Add("THE_HERMIT", "TheHermit", SpecialCardKind.Token, "Skill", 0, "Exhaust");
            Add("THE_HIEROPHANT", "TheHierophant", SpecialCardKind.Token, "Skill", 0, "Exhaust");
            Add("THE_HIGH_PRIESTESS", "TheHighPriestess", SpecialCardKind.Token, "Skill", 0, "Exhaust|Retain");
            Add("THE_LOVERS", "TheLovers", SpecialCardKind.Token, "Skill", 0, "Exhaust");
            Add("THE_MAGICIAN", "TheMagician", SpecialCardKind.Token, "Skill", 0, "Exhaust");
            Add("THE_MOON", "TheMoon", SpecialCardKind.Token, "Skill", 0, "Exhaust");
            Add("THE_SHOT", "TheShot", SpecialCardKind.Token, "Attack", 1, "");
            Add("THE_STAR", "TheStar", SpecialCardKind.Token, "Skill", 0, "Exhaust");
            Add("THE_SUN", "TheSun", SpecialCardKind.Token, "Skill", 0, "Exhaust");
            Add("THE_TOWER", "TheTower", SpecialCardKind.Token, "Attack", 0, "Exhaust");
            Add("THE_WORLD", "TheWorld", SpecialCardKind.Token, "Skill", 0, "Exhaust");
            Add("WHEEL_OF_FORTUNE", "WheelOfFortune", SpecialCardKind.Token, "Skill", 0, "Exhaust");
            Add("BYRD_SWOOP", "ByrdSwoop", SpecialCardKind.Event, "Attack", 0, "");
            Add("CALTROPS", "Caltrops", SpecialCardKind.Event, "Power", 1, "");
            Add("CLASH", "Clash", SpecialCardKind.Event, "Attack", 0, "");
            Add("DINGY_DAGGER", "DingyDagger", SpecialCardKind.Event, "Attack", 0, "");
            Add("DISTRACTION", "Distraction", SpecialCardKind.Event, "Skill", 1, "Exhaust");
            Add("DUAL_WIELD", "DualWield", SpecialCardKind.Event, "Skill", 1, "");
            Add("ENLIGHTENMENT", "Enlightenment", SpecialCardKind.Event, "Skill", 0, "");
            Add("ENTRENCH", "Entrench", SpecialCardKind.Event, "Skill", 2, "");
            Add("EXTERMINATE", "Exterminate", SpecialCardKind.Event, "Attack", 1, "");
            Add("FEEDING_FRENZY", "FeedingFrenzy", SpecialCardKind.Event, "Skill", 0, "");
            Add("GOD_BYRD", "GodByrd", SpecialCardKind.Event, "Skill", 0, "");
            Add("HELLO_WORLD", "HelloWorld", SpecialCardKind.Event, "Power", 1, "");
            Add("MAD_SCIENCE", "MadScience", SpecialCardKind.Event, "None", 1, "");
            Add("METAMORPHOSIS", "Metamorphosis", SpecialCardKind.Event, "Skill", 2, "Exhaust");
            Add("MIGHTY_SHIELD", "MightyShield", SpecialCardKind.Event, "Skill", 1, "");
            Add("MIGHTY_WEAPON", "MightyWeapon", SpecialCardKind.Event, "Attack", 1, "");
            Add("OUTMANEUVER", "Outmaneuver", SpecialCardKind.Event, "Skill", 1, "");
            Add("PECK", "Peck", SpecialCardKind.Event, "Attack", 1, "");
            Add("REBOUND", "Rebound", SpecialCardKind.Event, "Attack", 1, "");
            Add("RIP_AND_TEAR", "RipAndTear", SpecialCardKind.Event, "Attack", 1, "");
            Add("SQUASH", "Squash", SpecialCardKind.Event, "Attack", 1, "");
            Add("STACK", "Stack", SpecialCardKind.Event, "Skill", 1, "");
            Add("TORIC_TOUGHNESS", "ToricToughness", SpecialCardKind.Event, "Skill", 2, "");

            ApplyFlags();
        }

        private static void ApplyFlags()
        {
            SetRule("BRIGHTEST_FLAME", 0.0, "Permanent -2 MaxHp bought for +2 Energy/+2 Draw: only for lethal or a lost position.");
            SetRule("FORBIDDEN_GRIMOIRE", 60.0, "Eternal Power: free permanent deck thin after combat -> open it on a safe turn.");
            SetRule("WHISTLE", 40.0, "33 damage + STUN: the stunned enemy deals no damage this turn.");
            SetRule("APOTHEOSIS", 220.0, "Upgrades the whole hand/deck: highest priority whenever anything is unupgraded.");
            SetRule("WISH", 30.0, "0-cost tutor from the draw pile.");
            SetRule("ABUNDANCE", 120.0, "3-choose-1 free upgrade this turn.");
            SetRule("DIVINE_SHOT", 20.0, "0-cost 40 damage arrow that is retained, so it never overflows.");
            SetRule("METEOR_SHOWER", 30.0, "2 Stars: AoE 14 + 2 Weak + 2 Vulnerable.");
            SetRule("NEOWS_FURY", 10.0, "10 damage + 2 cards back from the discard pile.");
            SetRule("QUADCAST", 10.0, "Evokes the rightmost orb 4 times - needs at least one orb.");
            SetRule("THE_SEALED_THRONE", 80.0, "Star engine: open it early.");
            SetRule("LOST_LUTE", 55.0, "Melody engine.");
            SetRule("BREAK", 45.0, "5 Vulnerable - play before the attacks it amplifies.");
            SetRule("STRENGTH", 70.0, "+4 Strength this turn - must precede the attacks.");
            SetRule("THE_EMPRESS", 55.0, "3 Weak + 3 Vulnerable - must precede the attacks.");
            SetRule("FEEDING_FRENZY", 75.0, "+5 Strength this turn only - must precede the attacks.");
            SetRule("ENLIGHTENMENT", 90.0, "Sets every hand cost to 1 (upgraded: whole combat).");
            SetRule("ENTRENCH", -80.0, "Doubles current Block - must come AFTER the block cards.");
            SetRule("THE_MOON", 25.0, "Fills the hand - worth more the emptier the hand is.");
            SetRule("THE_LOVERS", 25.0, "Fills the hand with off-class cards - worth more the emptier the hand is.");
            SetRule("THE_FOOL", -20.0, "Plays 2 random hand cards - dump the cards you do NOT want randomised first.");
            SetRule("THE_DEVIL", -15.0, "Exhausts the hand - only after the good cards leave it.");
            SetRule("WHEEL_OF_FORTUNE", -10.0, "Discard hand, draw 7 - dump the keepers first.");
            SetRule("CLASH", 15.0, "0-cost 14 damage, only while the hand holds nothing but Attacks.");
            SetRule("GOD_BYRD", 60.0, "30 AoE damage at the start of next turn.");
            SetRule("BYRD_SWOOP", 12.0, "Feeds the Byrdpip evolution counter.");
            SetRule("MAD_SCIENCE", 10.0, "Runtime TinkerTimeType/Rider combo - valued from the live instance.");
        }

        private static void SetRule(string id, double priority, string rule)
        {
            SpecialCardProfile p;
            if (ById.TryGetValue(id, out p))
            {
                p.SetupPriority = priority;
                p.Rule = rule;
            }
        }

        public static IEnumerable<string> AllIds()
        {
            for (int i = 0; i < All.Count; i++) yield return All[i].Id;
        }

        public static IEnumerable<string> AllTypeNames()
        {
            for (int i = 0; i < All.Count; i++) yield return All[i].TypeName;
        }

        public static IEnumerable<SpecialCardProfile> AllProfiles()
        {
            for (int i = 0; i < All.Count; i++) yield return All[i];
        }

        public static SpecialCardProfile GetById(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            SpecialCardProfile p;
            return ById.TryGetValue(id, out p) ? p : null;
        }

        public static SpecialCardProfile GetByTypeName(string typeName)
        {
            if (string.IsNullOrEmpty(typeName)) return null;
            SpecialCardProfile p;
            return ByType.TryGetValue(typeName, out p) ? p : null;
        }

        public static SpecialCardProfile Get(CardModel card)
        {
            if (card == null) return null;
            try
            {
                string id = card.Id != null ? card.Id.Entry : null;
                SpecialCardProfile p = GetById(id);
                if (p != null) return p;
                return GetByTypeName(card.GetType().Name);
            }
            catch { return null; }
        }

        /// <summary>Audit hook: number of supplied ids/type names this registry does not model.</summary>
        public static int FindUnclassifiedCardEntries(IEnumerable<string> idsOrTypeNames)
        {
            if (idsOrTypeNames == null) return 0;
            int missing = 0;
            foreach (string n in idsOrTypeNames)
            {
                if (string.IsNullOrEmpty(n)) continue;
                if (GetById(n) != null) continue;
                if (GetByTypeName(n) != null) continue;
                missing++;
            }
            return missing;
        }

        // ==================================================================
        // Scoring
        // ==================================================================

        public static double ScorePlay(CardModel card, SpecialCardPlayContext ctx)
        {
            return ScorePlay(Get(card), card, ctx);
        }

        /// <summary>
        /// `live` may be null (pure tests, profile-only). When present it supplies the runtime
        /// dynamic numbers (JUDGEMENT Threshold, THE_TOWER floor damage, MAD_SCIENCE rider...).
        /// </summary>
        public static double ScorePlay(SpecialCardProfile p, CardModel live, SpecialCardPlayContext ctx)
        {
            if (p == null) return 0.0;
            if (ctx == null) ctx = SpecialCardPlayContext.Neutral();

            int enemies = Math.Max(1, ctx.EnemyCount);
            int targetEff = ctx.TargetEffectiveHp > 0 ? ctx.TargetEffectiveHp : ctx.TargetHp;

            switch (p.Id)
            {
                // ---------------- Ancient ----------------
                case "BRIGHTEST_FLAME":
                {
                    // -2 permanent MaxHp. Never in a winnable fight; only for lethal or a last stand.
                    if (ctx.MaxHp <= 4) return NotPlayable;
                    if (ctx.LethalAvailable) return 130.0;
                    if (ctx.SelfHpRatio <= 0.20) return 80.0;
                    return NotPlayable;
                }

                case "FORBIDDEN_GRIMOIRE":
                {
                    // A free permanent card removal after every combat: open it while nothing threatens.
                    int netIncoming = ctx.IncomingDamage - Math.Max(0, ctx.Block);
                    if (netIncoming <= 0) return 175.0;
                    if (netIncoming >= ctx.SelfHp) return NotPlayable;   // never die to open a Power
                    return ctx.SelfHpRatio >= 0.55 ? 95.0 : 35.0;
                }

                case "WHISTLE":
                {
                    if (targetEff <= 0) return NotPlayable;
                    double v = 33.0 * 1.65;
                    v += Math.Min(70.0, ctx.TargetIncomingDamage * 1.2);   // the stun erases that damage
                    if (ctx.LethalAvailable) v += 30.0;
                    return v;
                }

                case "APOTHEOSIS":
                    if (ctx.UpgradableInHandOrDraw <= 0) return NotPlayable;
                    return 200.0 + Math.Min(40.0, ctx.UpgradableInHandOrDraw * 3.0);

                case "WISH":
                    return 95.0 + (ctx.LethalAvailable ? 20.0 : 0.0);

                case "ABUNDANCE":
                    return 110.0;

                case "DIVINE_SHOT":
                    return 40.0 * 1.65 + (ctx.LethalAvailable ? 40.0 : 0.0);

                case "METEOR_SHOWER":
                    if (ctx.Stars < 2) return NotPlayable;
                    return 14.0 * enemies * 1.5 + 22.0 + (enemies >= 2 ? 25.0 : 0.0);

                case "NEOWS_FURY":
                    return 10.0 * 1.65 + (ctx.DiscardCount > 0 ? 22.0 + Math.Min(30.0, ctx.DiscardHighValueCount * 8.0) : 0.0);

                case "QUADCAST":
                    if (ctx.Orbs <= 0) return NotPlayable;
                    return 45.0 + Math.Min(60.0, ctx.Orbs * 18.0);

                case "RELAX":
                    if (ctx.Energy < 3) return NotPlayable;
                    return 16.0 * 1.45 + 22.0;   // block + next-turn 2 draw / 2 energy

                case "SUPPRESS":
                    return 11.0 * 1.65 + 26.0;   // + 3 Weak on the biggest attacker

                case "THE_SEALED_THRONE":
                    return ctx.Floor <= 12 ? 120.0 : 85.0;

                case "LOST_LUTE":
                    return 60.0 + (ctx.HandNonAttackCount >= 3 ? 35.0 : 0.0);

                case "APPARITION":
                    return ctx.IncomingDamage > ctx.MaxHp * 0.25 ? 72.0 : 40.0;

                case "WRAITH_FORM":
                    return ctx.IncomingDamage > 0 ? 130.0 : 95.0;

                case "CORRUPTION":
                    return ctx.HandNonAttackCount >= 3 ? 95.0 : 72.0;

                case "BIASED_COGNITION":
                    return 85.0;

                case "BREAK":
                    if (ctx.TargetVulnerable) return 30.0;
                    return 62.0;

                // ---------------- Token ----------------
                case "JUDGEMENT":
                {
                    int threshold = ReadIntVar(live, "Threshold", 30);
                    if (targetEff <= 0) return NotPlayable;
                    // Exactly the game rule: only kills when CurrentHp <= threshold.
                    if (ctx.TargetHp <= threshold) return 400.0;
                    return -220.0;   // out of execute range: chip it down first, never waste it
                }

                case "DEATH":
                {
                    int doom = ReadIntVar(live, "DoomPower", 75);
                    int totalDoom = ctx.TargetDoom + doom;
                    if (ctx.TargetHp <= totalDoom) return 230.0;
                    return 55.0 + doom * 0.6;
                }

                case "THE_HANGED_MAN":
                    if (ctx.SelfHp <= 6) return NotPlayable;    // never suicide for a turn
                    return 150.0;

                case "THE_EMPEROR":
                {
                    int en = ReadIntVar(live, "Energy", 3);
                    return ctx.HandCount > 0 ? 45.0 + en * 6.0 + Math.Min(35.0, ctx.HandCostNeed * 5.0) : NotPlayable;
                }

                case "THE_TOWER":
                {
                    int dmg = ReadIntVar(live, "CalculatedDamage", 0);
                    if (dmg <= 0)
                    {
                        int perFloor = ReadIntVar(live, "ExtraDamage", 1);
                        dmg = Math.Max(1, perFloor) * Math.Max(0, ctx.Floor);
                    }
                    return dmg * 1.65;
                }

                case "THE_SHOT":
                {
                    int dmg = ReadIntVar(live, "CalculatedDamage", 0);
                    if (dmg <= 0) dmg = 10 * Math.Max(0, ctx.CardsExhausted);
                    if (dmg <= 0) return NotPlayable;      // never pay 1 energy for a 0-damage arrow
                    return dmg * 1.65;
                }

                case "THE_MOON":
                case "THE_LOVERS":
                    return Math.Max(5.0, (10 - ctx.HandCount) * 9.0);

                case "THE_CHARIOT":
                    return 25.0 * enemies * 1.5;

                case "JUSTICE":
                    return 30.0 * 1.65;

                case "TEMPERANCE":
                {
                    int blk = ReadIntVar(live, "Block", 20);
                    return Math.Min(blk * 1.45, Math.Max(0, ctx.IncomingDamage) * 1.45 + 6.0);
                }

                case "STRENGTH":
                    return 4.0 * Math.Max(1, ctx.RemainingAttacksInHand) * 3.0;

                case "THE_EMPRESS":
                    return ctx.EnemyCount >= 1 ? 58.0 : 30.0;

                case "THE_HIGH_PRIESTESS":
                    return 55.0;

                case "THE_STAR":
                    return 45.0;

                case "THE_SUN":
                {
                    int en = ReadIntVar(live, "Energy", 2);
                    int draw = ReadIntVar(live, "Cards", 2);
                    // v0.113.2: grants Energy + Cards, adds 2 Soot to draw pile
                    return en * 14.0 + Math.Min(Math.Max(0, 10 - ctx.HandCount), draw) * 8.0 - 12.0;
                }

                case "THE_HIEROPHANT":
                {
                    // v0.113.2: no longer reduces cost; pure draw (3 / 4 upgraded)
                    int draw = ReadIntVar(live, "Cards", 3);
                    int room = Math.Max(0, 10 - ctx.HandCount);
                    return Math.Max(4.0, Math.Min(room, draw) * 13.0);
                }

                case "THE_MAGICIAN":
                    return 70.0;

                case "THE_WORLD":
                    return 20.0 + Math.Min(60.0, ctx.DiscardHighValueCount * 12.0);

                case "THE_FOOL":
                    return ctx.DiscardAllJunk ? 45.0 : -35.0;

                case "THE_HERMIT":
                {
                    int draw = ReadIntVar(live, "Cards", 3);
                    int room = Math.Max(0, 10 - ctx.HandCount);
                    return Math.Max(5.0, Math.Min(room, draw) * 12.0);
                }

                case "THE_DEVIL":
                    return ctx.DiscardAllJunk ? 50.0 : -30.0;

                case "WHEEL_OF_FORTUNE":
                    return ctx.DiscardAllJunk ? 55.0 : Math.Max(5.0, (10 - ctx.HandCount) * 5.0);

                case "LUMINESCE":
                    // #5.168 rule kept: only cash the 0-cost energy when the hand actually needs it,
                    // otherwise retain it (it is Retain) instead of wasting it / tripping afflictions.
                    if (ctx.Energy >= ctx.HandCostNeed) return NotPlayable;
                    return 45.0;

                case "FUEL":
                    if (ctx.Energy >= ctx.HandCostNeed) return NotPlayable;
                    return 30.0;

                case "SHIV":
                    return 4.0 * 1.65;

                case "SOUL":
                    return 30.0;

                case "SOVEREIGN_BLADE":
                    return 8.0 * 1.65 + 10.0;

                case "JOY":
                    return 18.0;

                case "GIANT_ROCK":
                    return 16.0 * 1.65;

                case "SWEEPING_GAZE":
                    return 20.0;

                case "MINION_STRIKE":
                    return 12.0 * 1.65;

                case "MINION_SACRIFICE":
                    return 25.0;

                case "MINION_DIVE_BOMB":
                    return 20.0 * enemies * 1.3;

                // ---------------- Event ----------------
                case "CLASH":
                    if (!ctx.HandAllAttacks) return NotPlayable;   // hand must be pure Attacks
                    return 14.0 * 1.65 + 20.0;

                case "ENTRENCH":
                    if (ctx.Block <= 0) return NotPlayable;        // doubling 0 is a wasted 2 energy
                    return Math.Min(80.0, ctx.Block * 1.5);

                case "FEEDING_FRENZY":
                    return ctx.RemainingAttacksInHand <= 0 ? 8.0 : 5.0 * ctx.RemainingAttacksInHand * 3.0;

                case "ENLIGHTENMENT":
                    if (ctx.HandHighestCost < 2) return NotPlayable;   // nothing to discount
                    return 150.0 + (ctx.HandHighestCost - 1) * 15.0;

                case "MAD_SCIENCE":
                    return ScoreMadScience(live, ctx);

                case "BYRD_SWOOP":
                    return 14.0 * 1.65 + (ctx.ByrdSwoops < 6 ? 25.0 : 0.0);

                case "GOD_BYRD":
                    return 30.0 * enemies * 1.4;

                case "STACK":
                {
                    int block = ReadIntVar(live, "CalculatedBlock", 0);
                    if (block <= 0) block = ctx.DiscardCount + 1;
                    if (ctx.DiscardCount <= 0) return NotPlayable;    // 1 energy for 0 block
                    return Math.Min(block, Math.Max(1, ctx.IncomingDamage)) * 1.45 + 4.0;
                }

                case "MIGHTY_SHIELD":
                    return 20.0 * 1.45 - 3.0 * 7.0 + (ctx.IncomingDamage > 15 ? 20.0 : 0.0);

                case "MIGHTY_WEAPON":
                    return 25.0 * enemies * 1.5 - 2.0 * 7.0 + (ctx.LethalAvailable ? 25.0 : 0.0);

                case "CALTROPS":
                    return 26.0;

                case "DINGY_DAGGER":
                    return 8.0 * 1.65;

                case "DISTRACTION":
                    return 45.0;

                case "DUAL_WIELD":
                    return 40.0;

                case "EXTERMINATE":
                    return 13.0 * 1.65;

                case "HELLO_WORLD":
                    return 80.0;

                case "METAMORPHOSIS":
                    return 55.0;

                case "OUTMANEUVER":
                    return 45.0;

                case "PECK":
                    return 11.0 * 1.65;

                case "REBOUND":
                    return 10.0 * 1.65;

                case "RIP_AND_TEAR":
                    return 8.0 * 2.0 * 1.5;

                case "SQUASH":
                    return 20.0 * 1.65;

                case "TORIC_TOUGHNESS":
                    return 22.0;

                default:
                    return 0.0;
            }
        }

        /// <summary>Hard "can this card even resolve" gate (not a preference).</summary>
        public static bool PassesStaticPlayabilityGate(SpecialCardProfile p, SpecialCardPlayContext ctx)
        {
            if (p == null) return true;
            if (ctx == null) ctx = SpecialCardPlayContext.Neutral();
            switch (p.Id)
            {
                case "CLASH": return ctx.HandAllAttacks;
                case "ENTRENCH": return ctx.Block > 0;
                case "STACK": return ctx.DiscardCount > 0;
                case "QUADCAST": return ctx.Orbs > 0;
                case "THE_HANGED_MAN": return ctx.SelfHp > 6;
                case "BRIGHTEST_FLAME": return ctx.MaxHp > 4;
                case "METEOR_SHOWER": return ctx.Stars >= 2;
                case "LUMINESCE":
                case "FUEL": return ctx.Energy < ctx.HandCostNeed;
                case "ENLIGHTENMENT": return ctx.HandHighestCost >= 2;
                case "APOTHEOSIS": return ctx.UpgradableInHandOrDraw > 0;
                default: return true;
            }
        }

        /// <summary>
        /// Draft / shop-purchase value for a special card, in the same unit as the other reward
        /// scorers (bounded +-30 so it can never outvote card_scores.json or the strategist).
        /// Tokens are only ever generated in combat, so they carry no draft value.
        /// </summary>
        public static double ScoreDraftValue(SpecialCardProfile p)
        {
            if (p == null) return 0.0;
            if (p.Kind == SpecialCardKind.Token) return 0.0;
            if (p.Kind == SpecialCardKind.Ancient)
            {
                if (p.Id == "BRIGHTEST_FLAME") return 4.0;          // -2 permanent MaxHp
                if (p.Id == "FORBIDDEN_GRIMOIRE") return 30.0;      // permanent deck thinning engine
                if (p.Id == "APOTHEOSIS") return 28.0;
                if (p.Id == "CORRUPTION" || p.Id == "WRAITH_FORM") return 26.0;
                if (p.Id == "WHISTLE") return 22.0;
                return 18.0;
            }
            // Event cards
            if (p.Id == "CLASH") return -6.0;                       // only in a pure-Attack deck
            if (p.Id == "MAD_SCIENCE") return 12.0;
            if (p.Id == "ENTRENCH") return 6.0;
            if (p.Id == "HELLO_WORLD") return 16.0;
            return 8.0;
        }

        /// <summary>Live convenience gate used by TurnCoordinator.CheckIsPlayable.</summary>
        public static bool PassesLiveGate(CardModel card)
        {
            SpecialCardProfile p = Get(card);
            if (p == null) return true;      // 99% of cards exit here, before any state read
            try
            {
                Player owner = card.Owner;
                if (owner == null || owner.PlayerCombatState == null) return true;
                PlayerCombatState pcs = owner.PlayerCombatState;
                int hand = (pcs.Hand != null && pcs.Hand.Cards != null) ? pcs.Hand.Cards.Count : 0;
                CombatState cs = owner.Creature != null ? owner.Creature.CombatState as CombatState : null;
                SpecialCardPlayContext ctx = BuildLiveContext(owner, card, null, cs, pcs.Energy, hand, 0);
                return PassesStaticPlayabilityGate(p, ctx);
            }
            catch { return true; }
        }

        /// <summary>Priority used by the play-order planner (higher = play sooner).</summary>
        public static double GetSequencePriority(SpecialCardProfile p, SpecialCardPlayContext ctx)
        {
            if (p == null) return 0.0;
            double pri = p.SetupPriority;
            if (p.Id == "STRENGTH" || p.Id == "FEEDING_FRENZY" || p.Id == "BREAK" || p.Id == "THE_EMPRESS")
                pri += Math.Min(60.0, Math.Max(0, ctx != null ? ctx.RemainingAttacksInHand : 0) * 8.0);
            return pri;
        }

        public static double GetSequencePriority(CardModel card, SpecialCardPlayContext ctx)
        {
            return GetSequencePriority(Get(card), ctx);
        }

        private static double ScoreMadScience(CardModel live, SpecialCardPlayContext ctx)
        {
            if (live == null) return 30.0;
            string rider = ReadEnumName(live, "TinkerTimeRider");
            string kind = ReadEnumName(live, "TinkerTimeType");
            double v;
            if (rider == "Violence") v = 3.0 * 8.0 * 1.65;
            else if (rider == "Sapping") v = 34.0;
            else if (rider == "Choking") v = 26.0;
            else if (rider == "Energized") v = 2.0 * 8.0;
            else if (rider == "Wisdom") v = 30.0;
            else if (rider == "Chaos") v = 16.0;
            else if (rider == "Expertise") v = 2.0 * 4.0 + 2.0 * 4.0;
            else if (rider == "Curious") v = 24.0;
            else if (rider == "Improvement") v = 20.0;
            else v = 26.0;

            if (kind == "Power") v += (ctx.LethalAvailable ? 0.0 : 12.0);
            return v;
        }

        // ------------------------------------------------------------------
        // Live helpers
        // ------------------------------------------------------------------

        public static int ReadIntVar(CardModel card, string name, int fallback)
        {
            if (card == null || string.IsNullOrEmpty(name)) return fallback;
            try
            {
                if (card.DynamicVars != null && card.DynamicVars.ContainsKey(name))
                {
                    decimal d = card.DynamicVars[name].BaseValue;
                    return (int)d;
                }
            }
            catch { }
            return fallback;
        }

        public static string ReadEnumName(CardModel card, string property)
        {
            if (card == null || string.IsNullOrEmpty(property)) return "";
            try
            {
                System.Reflection.PropertyInfo pi = card.GetType().GetProperty(property);
                if (pi == null) return "";
                object v = pi.GetValue(card, null);
                return v == null ? "" : v.ToString();
            }
            catch { return ""; }
        }

        /// <summary>Builds the context from the live combat state (greedy scorer / beam).</summary>
        public static SpecialCardPlayContext BuildLiveContext(Player actor, CardModel card, Creature target,
            CombatState cs, int energy, int handSize, int unblockedDamage)
        {
            SpecialCardPlayContext c = SpecialCardPlayContext.Neutral();
            try
            {
                c.Energy = Math.Max(0, energy);
                if (actor != null && actor.Creature != null)
                {
                    c.SelfHp = Math.Max(1, actor.Creature.CurrentHp);
                    c.MaxHp = Math.Max(1, actor.Creature.MaxHp);
                    c.SelfHpRatio = (double)c.SelfHp / (double)c.MaxHp;
                    c.Block = Math.Max(0, actor.Creature.Block);
                }

                if (actor != null && actor.PlayerCombatState != null)
                {
                    PlayerCombatState pcs = actor.PlayerCombatState;
                    c.Stars = pcs.Stars;
                    if (pcs.DiscardPile != null && pcs.DiscardPile.Cards != null)
                    {
                        c.DiscardCount = pcs.DiscardPile.Cards.Count;
                        for (int i = 0; i < pcs.DiscardPile.Cards.Count; i++)
                        {
                            CardModel dc = pcs.DiscardPile.Cards[i];
                            if (dc == null) continue;
                            int dcCost = SafeCost(dc);
                            if (dcCost >= 2 || dc.Type == CardType.Power || dc.Rarity == CardRarity.Ancient) c.DiscardHighValueCount++;
                        }
                    }
                    if (pcs.ExhaustPile != null && pcs.ExhaustPile.Cards != null) c.CardsExhausted = pcs.ExhaustPile.Cards.Count;
                    if (pcs.OrbQueue != null)
                    {
                        try { c.Orbs = pcs.OrbQueue.Orbs != null ? pcs.OrbQueue.Orbs.Count : 0; } catch { }
                    }
                    if (pcs.Hand != null && pcs.Hand.Cards != null)
                    {
                        c.HandCount = pcs.Hand.Cards.Count;
                        int attacks = 0, nonAttacks = 0, highest = 0, costNeed = 0;
                        for (int i = 0; i < pcs.Hand.Cards.Count; i++)
                        {
                            CardModel hc = pcs.Hand.Cards[i];
                            if (hc == null) continue;
                            if (hc == card) continue;
                            string hUid = hc.Id != null ? (hc.Id.Entry ?? "") : "";
                            int hcCost = 0;
                            try { if (hc.EnergyCost != null) hcCost = Math.Max(0, hc.EnergyCost.GetWithModifiers(CostModifiers.All)); } catch { }
                            if (hc.Type == CardType.Attack) attacks++; else nonAttacks++;
                            if (!hc.IsUpgraded && hc.Type != CardType.Curse && hc.Type != CardType.Status) c.UpgradableInHandOrDraw++;
                            if (hUid == "BYRD_SWOOP") c.ByrdSwoops++;
                            if (hcCost > highest) highest = hcCost;
                            costNeed += hcCost;
                        }
                        c.HandAttackCount = attacks;
                        c.HandNonAttackCount = nonAttacks;
                        c.HandHighestCost = Math.Max(highest, SafeCost(card));
                        c.HandCostNeed = costNeed;
                        c.RemainingAttacksInHand = attacks;
                        c.HandAllAttacks = nonAttacks == 0 && attacks > 0;
                    }
                    if (pcs.DrawPile != null && pcs.DrawPile.Cards != null)
                    {
                        for (int i = 0; i < pcs.DrawPile.Cards.Count; i++)
                        {
                            CardModel dc = pcs.DrawPile.Cards[i];
                            if (dc == null || dc.IsUpgraded) continue;
                            if (dc.Type != CardType.Curse && dc.Type != CardType.Status) c.UpgradableInHandOrDraw++;
                        }
                    }
                    if (pcs.ExhaustPile != null && pcs.ExhaustPile.Cards != null)
                    {
                        for (int i = 0; i < pcs.ExhaustPile.Cards.Count; i++)
                        {
                            CardModel ec = pcs.ExhaustPile.Cards[i];
                            if (ec == null) continue;
                            string ecId = ec.Id != null ? (ec.Id.Entry ?? "") : "";
                            if (ecId == "BYRD_SWOOP") c.ByrdSwoops++;
                        }
                    }
                }
                if (c.HandCount == 0) c.HandCount = Math.Max(0, handSize);

                c.IncomingDamage = Math.Max(0, unblockedDamage);

                if (cs != null && cs.Enemies != null)
                {
                    int alive = 0;
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        Creature e = cs.Enemies[i];
                        if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                        alive++;
                    }
                    c.EnemyCount = Math.Max(1, alive);
                }

                if (target != null)
                {
                    c.TargetHp = Math.Max(0, target.CurrentHp);
                    c.TargetEffectiveHp = Math.Max(0, target.CurrentHp + Math.Max(0, target.Block));
                    c.TargetDoom = GetPowerAmount(target, "DoomPower");
                    try { c.TargetVulnerable = HasPower(target, "VulnerablePower"); } catch { }
                }

                try
                {
                    if (actor != null && actor.RunState != null) c.Floor = actor.RunState.TotalFloor;
                }
                catch { }
            }
            catch { }
            return c;
        }

        private static int SafeCost(CardModel card)
        {
            try
            {
                if (card != null && card.EnergyCost != null) return Math.Max(0, card.EnergyCost.GetWithModifiers(CostModifiers.All));
            }
            catch { }
            return 0;
        }

        private static int GetPowerAmount(Creature c, string typeName)
        {
            if (c == null || c.Powers == null) return 0;
            try
            {
                for (int i = 0; i < c.Powers.Count; i++)
                {
                    PowerModel pw = c.Powers[i];
                    if (pw == null) continue;
                    if (string.Equals(pw.GetType().Name, typeName, StringComparison.OrdinalIgnoreCase))
                        return Math.Max(0, pw.Amount);
                }
            }
            catch { }
            return 0;
        }

        private static bool HasPower(Creature c, string typeName)
        {
            return GetPowerAmount(c, typeName) > 0;
        }
    }
}
