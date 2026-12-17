// Directive #5.175 - precise per-event / per-option option scoring.
// Companion to EventSemantics.cs. Every rule is keyed by the concrete EventModel type name
// and the EventOption TextKey tail recovered from sts2.dll IL (tests/probe_5_175c.cs).

using System;
using System.Collections;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Models;

namespace AiTeammate
{
    public static class EventDecisionEvaluator
    {
        private static bool Is(string key, params string[] names)
        {
            if (string.IsNullOrEmpty(key)) return false;
            for (int i = 0; i < names.Length; i++)
                if (string.Equals(key, names[i], StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static bool Has(string key, string token)
        {
            if (string.IsNullOrEmpty(key)) return false;
            return key.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // #5.180 Task 1.1: EventOption.Title / Description are LocString wrappers, so the key that
        // reaches us is frequently "<...>.options.OVERCOME.title" instead of "<...>.options.OVERCOME".
        // Taking only the LAST dotted segment turned every such key into "TITLE", which matched no
        // option rule at all and silently fell through to the self-harm branch (this is what made
        // SLIPPERY_BRIDGE score BOTH options as a 33 HP lethal and loop HOLD_ON_LOOP forever).
        private static readonly string[] LocKeySuffixes = new string[]
        {
            ".TITLE", ".DESCRIPTION", ".LABEL", ".TEXT"
        };

        private static string StripLocKeySuffixes(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            bool changed = true;
            while (changed)
            {
                changed = false;
                for (int i = 0; i < LocKeySuffixes.Length; i++)
                {
                    string suf = LocKeySuffixes[i];
                    if (s.Length > suf.Length && s.EndsWith(suf, StringComparison.Ordinal))
                    {
                        s = s.Substring(0, s.Length - suf.Length);
                        changed = true;
                    }
                }
            }
            return s;
        }

        /// <summary>Normalises raw TextKey tails (HOLD_ON_0 -> HOLD_ON, *_LOCKED -> base, *.title -> base).</summary>
        public static string CanonOptionKey(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string s = raw.Trim().ToUpperInvariant();
            s = StripLocKeySuffixes(s);
            int dot = s.LastIndexOf('.');
            if (dot >= 0 && dot < s.Length - 1) s = s.Substring(dot + 1);
            s = StripLocKeySuffixes(s);
            if (s.EndsWith("_LOCKED", StringComparison.Ordinal)) s = s.Substring(0, s.Length - 7);
            s = s.TrimEnd('_');
            while (s.Length > 1 && char.IsDigit(s[s.Length - 1]) && s[s.Length - 2] == '_')
                s = s.Substring(0, s.Length - 2).TrimEnd('_');
            return s;
        }

        private static EventOptionOutcome O(EventDecisionContext c, EventRiskClass risk, string summary)
        {
            EventOptionOutcome o = new EventOptionOutcome();
            o.Risk = risk;
            o.Summary = summary ?? "";
            return o;
        }

        private static bool Healthy(EventDecisionContext c)
        {
            return c != null && c.HpRatio >= 0.55 && c.MinTeamHpRatio >= 0.45;
        }

        /// <summary>Builds the structured outcome of one event option; never throws on unknown data.</summary>
        public static EventOptionOutcome OutcomeFor(string eventTypeName, string optionKey, EventDecisionContext c)
        {
            if (c == null) c = EventDecisionContext.Neutral();
            string ev = eventTypeName ?? "";
            string k = CanonOptionKey(optionKey);
            EventOptionOutcome o;
            int dmg;
            int loss;

            switch (ev)
            {
                // ================= High-risk traps & multi-stage chains =================
                case "AbyssalBaths":
                    if (Is(k, "ABSTAIN")) { o = O(c, EventRiskClass.Safe, "free +10 heal"); o.HealAmount = 10; return o; }
                    // #5.180: exits must always resolve to Safe no matter how the key is wrapped
                    // ("...options.EXIT_BATHS.title" -> EXIT_BATHS -> EXIT token).
                    if (Is(k, "EXIT_BATHS", "LEAVE", "EXIT", "LEAVE_BATHS") || Has(k, "EXIT_BATHS") || Has(k, "LEAVE"))
                    { o = O(c, EventRiskClass.Safe, "leave the baths"); return o; }
                    if (!Is(k, "IMMERGE", "LINGER", "BATHE", "SUBMERGE") && !Has(k, "IMMERGE")
                        && !Has(k, "LINGER") && !Has(k, "BATHE"))
                    {
                        // Unknown wrapper: never invent HP loss for an option we cannot identify.
                        o = O(c, EventRiskClass.Safe, "unrecognised bath option");
                        return o;
                    }
                    // IMMERGE / LINGER: escalating damage for a +2 MaxHP step.
                    o = O(c, EventRiskClass.SelfHarm, "bathe: HP -> +2 MaxHP");
                    dmg = c.Dyn("Damage", 5) + c.LingerCount * 2;
                    o.HpLoss = dmg;
                    o.MaxHpGain = 2;
                    if (c.CurrentHp - dmg <= Math.Max(8, c.MaxHp * 0.30)) o.SpecialBonus -= 120.0;
                    if (c.CurrentHp <= dmg) o.IsFatalOrAbandon = true;
                    return o;

                case "TabletOfTruth":
                    if (Is(k, "SMASH")) { o = O(c, EventRiskClass.Safe, "smash: +20 heal"); o.HealAmount = 20; return o; }
                    if (Is(k, "GIVE_UP", "LEAVE", "EXIT", "STOP") || Has(k, "GIVE_UP"))
                    { o = O(c, EventRiskClass.Safe, "stop deciphering"); return o; }
                    if (!Has(k, "DECIPHER"))
                    {
                        o = O(c, EventRiskClass.Safe, "unrecognised tablet option");
                        return o;
                    }
                    o = O(c, EventRiskClass.SelfHarm, "decipher: MaxHP loss");
                    loss = c.Dyn("DecipherMaxHpLoss", 6 + c.DecipherCount * 6);
                    o.MaxHpLoss = loss;
                    o.UpgradeAllDeck = c.DecipherCount >= 1;
                    if (c.WillKillPlayer) o.IsFatalOrAbandon = true;
                    if (c.MaxHp - loss < EventOptionOutcome.MaxHpFloor(c)) o.IsFatalOrAbandon = true;
                    return o;

                case "Trial":
                    if (Is(k, "ACCEPT")) { o = O(c, EventRiskClass.Safe, "accept the trial (never abandon)"); o.SpecialBonus = 50.0; return o; }
                    if (Is(k, "REJECT", "DOUBLE_DOWN"))
                    { o = O(c, EventRiskClass.Abandon, "reject / double down abandons the run"); o.IsFatalOrAbandon = true; return o; }
                    o = O(c, EventRiskClass.Safe, "verdict");
                    if (Is(k, "GUILTY"))
                    {
                        if (string.Equals(c.TrialDefendant, "NOBLE", StringComparison.OrdinalIgnoreCase))
                        {
                            o.HealAmount = 10;
                            o.Summary = "noble guilty: clean +10 heal";
                        }
                        else
                        {
                            o.RelictCountSafe(2);
                            o.Curse("Regret");
                            o.Summary = "guilty: 2 relics + Regret";
                        }
                    }
                    else if (Is(k, "INNOCENT"))
                    {
                        o.UpgradeCardCount = 2;
                        if (!string.Equals(c.TrialDefendant, "NOBLE", StringComparison.OrdinalIgnoreCase)) o.Curse("Shame");
                        o.Summary = "innocent: 2 upgrades (+Shame)";
                    }
                    else
                    {
                        o.SpecialBonus = c.UnupgradedKeyCount > 2 ? 12.0 : 6.0;
                        o.Summary = "nondescript verdict";
                    }
                    return o;

                case "SlipperyBridge":
                    // #5.180 Task 1.3: OVERCOME is the free exit — it only removes ONE random card
                    // and can never cost HP, whatever the shared context says. It has to match
                    // before the HOLD_ON branch and must stay EventRiskClass.Safe forever.
                    if (Is(k, "OVERCOME") || Has(k, "OVERCOME"))
                    {
                        o = O(c, EventRiskClass.Safe, "cross the bridge (remove 1 random card)");
                        o.HpLoss = 0;
                        o.MaxHpLoss = 0;
                        if (c.RandomCardToLoseJunk) { o.RemoveCardCount = 1; o.SpecialBonus = 18.0; o.Summary = "free junk removal"; }
                        else if (c.RandomCardToLoseKey) { o.RemoveSpecificCardValue = 42.0; o.Summary = "loses a key card"; }
                        else { o.RemoveCardCount = 1; o.Summary = "random card removed"; }
                        return o;
                    }
                    if (Is(k, "HOLD_ON") || Has(k, "HOLD_ON"))
                    {
                        o = O(c, EventRiskClass.SelfHarm, "hold on: reroll, escalating HP loss");
                        // sts2.dll keeps SlipperyBridge.DynamicVars["HpLoss"] == CurrentHpLoss, so
                        // adding HoldOnCount*2 on top of it double-charged the cost (a 19 HP event
                        // became a 33 HP option -> Net() = -10000 -> "lethal" -> infinite loop).
                        int dynHp = c.Dyn("HpLoss", -1);
                        o.HpLoss = dynHp > 0 ? dynHp : Math.Max(1, 3 + c.HoldOnCount);
                        if (c.RandomCardToLoseKey && Healthy(c)) o.SpecialBonus = 26.0;
                        // Hard cap rerolls: after two holds the card is never worth the HP.
                        bool hpFloor = c.CurrentHp - o.HpLoss <= Math.Max(10, (int)(c.MaxHp * 0.35));
                        if (c.HoldOnCount >= 2 || hpFloor || c.WillKillPlayer) o.SpecialBonus -= 200.0;
                        if (c.CurrentHp <= o.HpLoss || c.WillKillPlayer) o.IsFatalOrAbandon = true;
                        return o;
                    }
                    o = O(c, EventRiskClass.Safe, "unrecognised bridge option");
                    return o;

                case "ColossalFlower":
                    if (Is(k, "POLLINOUS_CORE"))
                    { o = O(c, EventRiskClass.Safe, "PollinousCore S-tier relic"); o.Relic("PollinousCore"); o.QuestChainBonus = 30.0; return o; }
                    if (Has(k, "EXTRACT"))
                    { o = O(c, EventRiskClass.Safe, "extract current prize"); o.GoldGain = c.Dyn("SmallChestGold", 35) + c.DigCount * 40; return o; }
                    o = O(c, EventRiskClass.Costly, "dig deeper");
                    o.GoldCost = c.Dyn("SmallChestGold", 35) + c.DigCount * 40;
                    o.HpLoss = 5 + c.DigCount;
                    o.QuestChainBonus = 14.0 + c.DigCount * 8.0;
                    if (c.CurrentHp - o.HpLoss < c.MaxHp * 0.45) o.SpecialBonus -= 110.0;
                    return o;

                case "WelcomeToWongos":
                    if (Is(k, "LEAVE"))
                    { o = O(c, EventRiskClass.Costly, "LEAVE downgrades a random card"); o.DowngradeCount = 1; return o; }
                    if (Is(k, "MYSTERY_BOX"))
                    {
                        o = O(c, EventRiskClass.Costly, "300g -> 3 relics after 5 fights");
                        o.GoldCost = c.Dyn("MysteryBoxCost", 300);
                        o.RelicCount = 3;
                        o.SpecialBonus = c.RoomsUntilBoss >= 5 ? 24.0 : -55.0;
                        return o;
                    }
                    if (Is(k, "FEATURED_ITEM"))
                    {
                        o = O(c, EventRiskClass.Costly, "200g featured relic");
                        o.GoldCost = c.Dyn("FeaturedItemCost", 200);
                        o.SpecialBonus = c.FeaturedRelicScore > 0 ? c.FeaturedRelicScore : 22.0;
                        return o;
                    }
                    o = O(c, EventRiskClass.Costly, "100g bargain bin");
                    o.GoldCost = c.Dyn("BargainBinCost", 100);
                    o.RelicCount = 1;
                    return o;

                case "RoundTeaParty":
                    if (Is(k, "CONTINUE_FIGHT")) { o = O(c, EventRiskClass.Safe, "continue the fight"); o.RelicCount = 1; return o; }
                    if (Is(k, "ENJOY_TEA"))
                    {
                        o = O(c, EventRiskClass.Costly, "full heal but RoyalPoison");
                        o.FullHeal = true;
                        o.NegativeRelicPenalty = EventOptionOutcome.HarmfulRelicPenalty("RoyalPoison");
                        return o;
                    }
                    o = O(c, EventRiskClass.SelfHarm, "pick a fight: HP -> good relic");
                    o.EntersCombat = true;
                    o.CombatDifficulty = 4.0;
                    o.HpLoss = Math.Max(2, c.Dyn("HpLoss", 5));
                    o.RelicCount = 1;
                    return o;

                case "HungryForMushrooms":
                    if (Has(k, "FRAGRANT"))
                    { o = O(c, EventRiskClass.SelfHarm, "one-time HP -> several upgrades"); o.HpLoss = Math.Max(2, c.Dyn("HpLoss", 5)); o.UpgradeCardCount = 3; return o; }
                    o = O(c, EventRiskClass.Safe, "BigMushroom: -1 draw every combat");
                    o.Relic("BigMushroom");
                    o.SpecialBonus -= 8.0;
                    return o;

                case "FieldOfManSizedHoles":
                    if (Is(k, "ENTER_YOUR_HOLE"))
                    { o = O(c, EventRiskClass.Safe, "free PerfectFit enchant"); o.EnchantmentId = "PerfectFit"; return o; }
                    o = O(c, EventRiskClass.SelfHarm, "RESIST adds Normality");
                    o.Curse("Normality");
                    return o;

                case "TeaMaster":
                    if (Is(k, "BONE_TEA")) { o = O(c, EventRiskClass.Safe, "opening hand upgrades"); o.UpgradeAllDeck = true; o.SpecialBonus = 10.0; return o; }
                    if (Is(k, "EMBER_TEA")) { o = O(c, EventRiskClass.Safe, "+Strength tea"); o.SpecialBonus = 20.0; return o; }
                    o = O(c, EventRiskClass.Costly, "TeaOfDiscourtesy stun relic");
                    o.NegativeRelicPenalty = EventOptionOutcome.HarmfulRelicPenalty("TeaOfDiscourtesy");
                    return o;

                case "Reflections":
                    if (Is(k, "TOUCH_A_MIRROR"))
                    {
                        o = O(c, EventRiskClass.Safe, "down 2 / upgrade 4");
                        o.UpgradeCardCount = 4;
                        o.DowngradeCount = 2;
                        o.SpecialBonus = c.UnupgradedKeyCount >= 4 ? 14.0 : 0.0;
                        return o;
                    }
                    o = O(c, EventRiskClass.SelfHarm, "duplicate deck + BadLuck");
                    o.CardRewardCount = c.DeckSize;
                    o.Curse("BadLuck");
                    if (c.DeckSize <= 12 && c.CurseCount == 0) o.SpecialBonus = 60.0;
                    return o;

                case "EndlessConveyor":
                    if (Is(k, "OBSERVE_CHEF")) { o = O(c, EventRiskClass.Safe, "free upgrade 1"); o.UpgradeCardCount = 1; return o; }
                    if (Is(k, "LEAVE")) { o = O(c, EventRiskClass.Safe, "walk away"); return o; }
                    o = O(c, EventRiskClass.Costly, "dish: " + c.CurrentDishTitle);
                    string dish = (c.CurrentDishTitle ?? "").ToUpperInvariant();
                    o.GoldCost = Has(dish, "GOLDEN_FYSH") ? 0 : 40;
                    if (Has(dish, "GOLDEN_FYSH")) { o.GoldGain = 75; o.SpecialBonus = 40.0; o.Summary = "free +75 gold"; }
                    else if (Has(dish, "CAVIAR")) { o.MaxHpGain = 4; o.SpecialBonus = 10.0; o.Summary = "40g -> +4 MaxHP"; }
                    else if (Has(dish, "CLAM_ROLL")) { o.HealAmount = 10; o.Summary = "40g -> heal 10"; }
                    else if (Has(dish, "JELLY_LIVER")) { o.TransformCardCount = 1; o.Summary = "40g -> transform"; }
                    else if (Has(dish, "SEAPUNK_SALAD")) { o.Card("FeedingFrenzy"); o.SpecialBonus = c.AttackCount >= 5 ? 14.0 : 0.0; o.Summary = "40g -> FeedingFrenzy"; }
                    else if (Has(dish, "SPICY_SNAPPY")) { o.SpecialBonus = 4.0; }
                    else if (Has(dish, "FRIED_EEL") || Has(dish, "SUSPICIOUS_CONDIMENT")) { o.SpecialBonus = -8.0; }
                    return o;

                // ================= Quest chains =================
                case "ByrdonisNest":
                    if (Is(k, "TAKE"))
                    {
                        o = O(c, EventRiskClass.Safe, "ByrdonisEgg evolution quest");
                        o.Card("ByrdonisEgg");
                        o.QuestChainBonus = c.ActIndex <= 1 ? 54.0 : (c.ActIndex == 2 ? 30.0 : -12.0);
                        return o;
                    }
                    o = O(c, EventRiskClass.Safe, "eat: +MaxHP");
                    o.MaxHpGain = 8;
                    if (c.HpRatio < 0.5) o.SpecialBonus = 14.0;
                    return o;

                case "TheLanternKey":
                    if (Is(k, "RETURN_THE_KEY"))
                    { o = O(c, EventRiskClass.Safe, "safe 100 gold"); o.GoldGain = 100; return o; }
                    if (Is(k, "FIGHT"))
                    { o = O(c, EventRiskClass.SelfHarm, "key fight"); o.EntersCombat = true; o.CombatDifficulty = 6.0; o.QuestChainBonus = 40.0; return o; }
                    o = O(c, EventRiskClass.Safe, "keep LanternKey quest");
                    o.Card("LanternKey");
                    o.QuestChainBonus = c.MinTeamHpRatio >= 0.55 ? 46.0 : -6.0;
                    return o;

                case "WarHistorianRepy":
                    if (Is(k, "UNLOCK_CAGE"))
                    {
                        o = O(c, EventRiskClass.Safe, "HistoryCourse relic");
                        o.Relic("HistoryCourse");
                        o.SpecialBonus = (c.HasLanternKey && c.AttackCount >= 5) ? 30.0 : 4.0;
                        return o;
                    }
                    o = O(c, EventRiskClass.Safe, "2 relics + 2 potions");
                    o.RelicCount = 2;
                    o.PotionCount = 2;
                    o.SpecialBonus = c.HasLanternKey ? 12.0 : 0.0;
                    return o;

                case "WuppyInTrouble":
                    if (Is(k, "IGNORE")) { o = O(c, EventRiskClass.Safe, "free potion"); o.PotionCount = 1; return o; }
                    if (Is(k, "HELP_IMMEDIATELY"))
                    { o = O(c, EventRiskClass.SelfHarm, "60 HP Wuppy + Injury"); o.HpLoss = 6; o.Curse("Injury"); o.WuppyHpGain = 60; o.SpecialBonus = 22.0; return o; }
                    o = O(c, EventRiskClass.SelfHarm, "30 HP Wuppy, no curse");
                    o.HpLoss = 4;
                    o.WuppyHpGain = 30;
                    o.SpecialBonus = 14.0;
                    return o;

                case "TheLegendsWereTrue":
                    if (Is(k, "NAB_THE_MAP"))
                    { o = O(c, EventRiskClass.Safe, "free SpoilsMap quest"); o.Card("SpoilsMap"); o.QuestChainBonus = 56.0; return o; }
                    o = O(c, EventRiskClass.SelfHarm, "8 HP -> potion");
                    o.HpLoss = 8;
                    o.PotionCount = 1;
                    return o;

                // ================= Relic / potion trades =================
                case "RelicTrader":
                    if (Is(k, "PROCEED", "LEAVE", "EXIT"))
                    { o = O(c, EventRiskClass.Safe, "no trade"); return o; }
                    o = O(c, EventRiskClass.Costly, "relic swap");
                    {
                        int oi = c.RelicOptionIndex;
                        double nw = c.NewRelicScore, own = c.OwnedRelicScore;
                        if (c.NewRelicScores != null && oi >= 0 && oi < c.NewRelicScores.Length) nw = c.NewRelicScores[oi];
                        if (c.OwnedRelicScores != null && oi >= 0 && oi < c.OwnedRelicScores.Length) own = c.OwnedRelicScores[oi];
                        double delta = nw - own;
                        o.SpecialBonus = delta - 8.0;   // only a net gain > +8 is worth the swap
                        o.Summary = "swap delta " + delta.ToString("F1");
                    }
                    return o;

                case "RanwidTheElder":
                    if (Is(k, "POTION"))
                    { o = O(c, EventRiskClass.Costly, "low-value potion -> relic"); o.LosePotionValue = (int)Math.Max(0, c.DrinkPotionValue); o.RelicCount = 1; o.SpecialBonus = c.DrinkPotionValue <= 8 ? 8.0 : -4.0; return o; }
                    if (Is(k, "GOLD"))
                    { o = O(c, EventRiskClass.Costly, "100 gold -> relic"); o.GoldCost = 100; o.RelicCount = 1; return o; }
                    if (Is(k, "RELIC"))
                    {
                        o = O(c, EventRiskClass.Costly, "sacrifice relic -> 2 relics");
                        o.LoseRelicValue = (int)Math.Max(0, c.OwnedRelicScore);
                        o.RelicCount = 2;
                        if (c.OwnedRelicScore > 22) o.SpecialBonus = -80.0;
                        return o;
                    }
                    o = O(c, EventRiskClass.Safe, "dialogue");
                    return o;

                case "DollRoom":
                    if (Is(k, "RANDOM")) { o = O(c, EventRiskClass.Safe, "random doll"); o.RelicCount = 1; return o; }
                    if (Is(k, "EXAMINE"))
                    { o = O(c, EventRiskClass.SelfHarm, "15 HP -> 3-choice doll"); o.HpLoss = 15; o.RelicCount = 1; o.SpecialBonus = c.HpRatio >= 0.95 ? 16.0 : -30.0; return o; }
                    o = O(c, EventRiskClass.SelfHarm, "5 HP -> 2-choice doll");
                    o.HpLoss = 5;
                    o.RelicCount = 1;
                    o.SpecialBonus = 18.0;
                    return o;

                case "MuseumOfTorture":
                    if (Is(k, "BREAK_OUT"))
                    { o = O(c, EventRiskClass.SelfHarm, "-10 MaxHP, no curse"); o.MaxHpLoss = 10; return o; }
                    if (Is(k, "TAKE"))
                    {
                        o = O(c, EventRiskClass.SelfHarm, "OfferedRelic + random curse");
                        o.SpecialBonus = c.OfferedRelicScore > 0 ? c.OfferedRelicScore : 22.0;
                        o.Curse("Decay");
                        return o;
                    }
                    o = O(c, EventRiskClass.Safe, "continue the torture");
                    o.SpecialBonus = 6.0;
                    return o;

                case "ThermaeNonupeipe":
                    if (Is(k, "DRINK_WATERS"))
                    { o = O(c, EventRiskClass.SelfHarm, "31 HP + 3 Guilt"); o.HpLoss = c.Dyn("DrinkHpLoss", 31); o.Curse("Guilty"); o.Curse("Guilty"); o.Curse("Guilty"); o.SpecialBonus = c.DrinkRelicScore; return o; }
                    if (Is(k, "PRIVATE_OASIS"))
                    { o = O(c, EventRiskClass.Costly, "spend remaining gold -> BathRobes"); o.GoldCost = Math.Max(1, c.Gold); o.Relic("BathRobes"); o.SpecialBonus = c.Gold <= 120 ? 16.0 : -18.0; return o; }
                    o = O(c, EventRiskClass.Costly, "88g BathTowel sustain relic");
                    o.GoldCost = c.Dyn("ThermalBathsCost", 88);
                    o.Relic("BathTowel");
                    o.SpecialBonus = 10.0;
                    return o;

                case "StoneOfAllTime":
                    if (Is(k, "PUSH"))
                    {
                        o = O(c, EventRiskClass.SelfHarm, "6 HP -> Vigorous enchant");
                        o.HpLoss = 6;
                        o.EnchantmentId = "Vigorous";
                        o.SpecialBonus = 10.0;
                        if (c.HpRatio < 0.55) o.SpecialBonus -= 60.0;
                        return o;
                    }
                    o = O(c, EventRiskClass.Costly, "lift: potion -> MaxHP");
                    o.LosePotionValue = (int)c.DrinkPotionValue;
                    o.MaxHpGain = 8;
                    o.SpecialBonus = c.DrinkPotionValue <= 10 ? 10.0 : -8.0;
                    return o;

                case "TheFutureOfPotions":
                    o = O(c, EventRiskClass.Costly, "potion -> MaxHP / upgrade");
                    o.LosePotionValue = (int)c.DrinkPotionValue;
                    if (c.UnupgradedKeyCount >= 2) o.UpgradeCardCount = 1; else o.MaxHpGain = 10;
                    o.SpecialBonus = c.DrinkPotionValue <= 10 ? 12.0 : -6.0;
                    return o;

                // ================= Enchantment / custom-card events =================
                case "SapphireSeed":
                    if (Is(k, "EAT"))
                    { o = O(c, EventRiskClass.Safe, "heal + upgrade"); o.HealAmount = 12; o.UpgradeCardCount = 1; o.SpecialBonus = c.HpRatio < 0.7 ? 14.0 : 0.0; return o; }
                    o = O(c, EventRiskClass.Safe, "Sown enchant: first play gives energy");
                    o.EnchantmentId = "Sown";
                    o.SpecialBonus = c.BasicCardCount >= 2 ? 12.0 : 0.0;
                    return o;

                case "SelfHelpBook":
                    o = O(c, EventRiskClass.Safe, "self-help enchant");
                    if (Has(k, "BACK")) { o.EnchantmentId = "Swift"; o.SpecialBonus = c.PowerCount >= 1 ? 12.0 : 0.0; }
                    else if (Has(k, "PASSAGE")) { o.EnchantmentId = c.AttackCount >= c.SkillCount ? "Sharp" : "Nimble"; }
                    else { o.EnchantmentId = c.AttackCount >= c.SkillCount ? "Sharp" : "Nimble"; o.UpgradeCardCount = 1; }
                    return o;

                case "SpiralingWhirlpool":
                    if (Is(k, "DRINK")) { o = O(c, EventRiskClass.Safe, "free heal"); o.HealAmount = Math.Max(8, c.MaxHp / 5); o.SpecialBonus = c.HpRatio < 0.7 ? 14.0 : 0.0; return o; }
                    o = O(c, EventRiskClass.Safe, "Spiral enchant on a basic");
                    o.EnchantmentId = "Spiral";
                    o.SpecialBonus = c.BasicCardCount >= 2 ? 12.0 : 0.0;
                    return o;

                case "Symbiote":
                    if (Is(k, "KILL_WITH_FIRE")) { o = O(c, EventRiskClass.Safe, "transform a junk card"); o.TransformCardCount = 1; return o; }
                    o = O(c, EventRiskClass.SelfHarm, "Corrupted +50% damage, -2 HP");
                    o.HpLoss = 2;
                    o.EnchantmentId = "Corrupted";
                    if (!Healthy(c) || c.AttackCount < 3) o.SpecialBonus -= 50.0;
                    return o;

                case "WaterloggedScriptorium":
                    if (Is(k, "BLOODY_INK")) { o = O(c, EventRiskClass.Safe, "free +6 MaxHP"); o.MaxHpGain = 6; return o; }
                    if (Is(k, "PRICKLY_SPONGE"))
                    { o = O(c, EventRiskClass.Costly, "120g -> 2 enchants"); o.GoldCost = c.Dyn("PricklySpongeGold", 120); o.EnchantmentId = "Steady"; o.SpecialBonus = 16.0; return o; }
                    o = O(c, EventRiskClass.Costly, "55g -> Steady retain enchant");
                    o.GoldCost = 55;
                    o.EnchantmentId = "Steady";
                    o.SpecialBonus = 10.0;
                    return o;

                case "WoodCarvings":
                    if (Is(k, "BIRD")) { o = O(c, EventRiskClass.Safe, "Peck 2x3, strength scaling"); o.Card("Peck"); o.SpecialBonus = c.AttackCount >= 5 ? 18.0 : 4.0; return o; }
                    if (Is(k, "TORUS")) { o = O(c, EventRiskClass.Safe, "ToricToughness 15 total block"); o.Card("ToricToughness"); o.SpecialBonus = c.HpRatio < 0.7 ? 14.0 : 4.0; return o; }
                    o = O(c, EventRiskClass.Safe, "Slither random 0-3 cost");
                    o.EnchantmentId = "Slither";
                    o.SpecialBonus = c.BasicCardCount >= 3 ? 4.0 : -14.0;
                    return o;

                case "TinkerTime":
                    o = O(c, EventRiskClass.Safe, "MadScience " + c.TinkerType + "/" + c.TinkerRider);
                    o.Card("MadScience");
                    o.SpecialBonus = 36.0;
                    string rider = (c.TinkerRider ?? "").ToUpperInvariant();
                    string ttype = (c.TinkerType ?? "").ToUpperInvariant();
                    if (Has(rider, "VIOLENCE") && c.AttackCount >= 4) o.SpecialBonus += 20.0;
                    if (Has(rider, "WISDOM") && c.SkillCount >= 4) o.SpecialBonus += 16.0;
                    if (Has(rider, "EXPERTISE")) o.SpecialBonus += 14.0;
                    if (Has(rider, "CURIOUS") && Has(ttype, "POWER")) o.SpecialBonus += 18.0;
                    if (Has(rider, "CHOKING") && c.AttackCount >= 6) o.SpecialBonus += 12.0;
                    if (Has(rider, "ENERGIZED") && c.PowerCount >= 2) o.SpecialBonus += 12.0;
                    return o;

                case "ColorfulPhilosophers":
                    o = O(c, EventRiskClass.Costly, "PrismaticGem mixed pool");
                    o.Relic("PrismaticGem");
                    if (Has(k, "EQUALITY")) o.SpecialBonus = 16.0;
                    // Cross-class cards are unplayable: penalise when the character relies on class-specific mechanics.
                    if (string.Equals(c.CharacterId, "IRONCLAD", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(c.CharacterId, "DEFECT", StringComparison.OrdinalIgnoreCase)) o.SpecialBonus -= 14.0;
                    return o;

                default:
                    return RemainingOutcome(ev, k, c);
            }
        }

        /// <summary>Remaining formal normal events + 8 ancient + placeholders, per directive 2.2/2.3.</summary>
        private static EventOptionOutcome RemainingOutcome(string ev, string k, EventDecisionContext c)
        {
            EventOptionOutcome o;
            int loss;
            switch (ev)
            {
                case "DoorsOfLightAndDark":
                    // #5.175: the old -50 "remove" string penalty made DARK (free delete) unusable.
                    if (Is(k, "DARK"))
                    {
                        o = O(c, EventRiskClass.Safe, "DARK: free card removal");
                        o.RemoveCardCount = 1;
                        if (c.CurseCount > 0 || c.BasicCardCount >= 4) o.SpecialBonus = 8.0;
                        return o;
                    }
                    o = O(c, EventRiskClass.Safe, "LIGHT: free upgrade");
                    o.UpgradeCardCount = 1;
                    o.SpecialBonus = c.UnupgradedKeyCount >= 3 ? 4.0 : 0.0;
                    return o;

                case "RoomFullOfCheese":
                    if (Is(k, "GORGE"))
                    { o = O(c, EventRiskClass.Safe, "8 HP -> 8-card pick 2"); o.HpLoss = 8; o.CardRewardCount = 2; return o; }
                    o = O(c, EventRiskClass.SelfHarm, "14 HP -> ChosenCheese growth relic");
                    o.HpLoss = 14;
                    o.Relic("ChosenCheese");
                    o.QuestChainBonus = 28.0;
                    if (c.CurrentHp - 14 < c.MaxHp * 0.45) o.SpecialBonus -= 100.0;
                    return o;

                case "SpiritGrafter":
                    if (Is(k, "REJECTION"))
                    { o = O(c, EventRiskClass.SelfHarm, "10 HP -> upgrade 1"); o.HpLoss = 10; o.UpgradeCardCount = 1; o.SpecialBonus = c.HpRatio >= 0.9 ? 10.0 : -24.0; return o; }
                    o = O(c, EventRiskClass.Safe, "let it in: heal 25 + flight");
                    o.HealAmount = 25;
                    o.SpecialBonus = 8.0;
                    return o;

                case "Amalgamator":
                    o = O(c, EventRiskClass.Safe, "fuse two basics");
                    if (Has(k, "DEFEND")) { o.UpgradeCardCount = c.BasicCardCount >= 4 ? 2 : 1; o.SpecialBonus = 8.0; }
                    else { o.UpgradeCardCount = c.BasicCardCount >= 4 ? 2 : 1; o.SpecialBonus = c.AttackCount >= 5 ? 8.0 : 0.0; }
                    return o;

                case "AromaOfChaos":
                    if (Is(k, "LET_GO")) { o = O(c, EventRiskClass.Safe, "transform a basic"); o.TransformCardCount = 1; return o; }
                    o = O(c, EventRiskClass.Safe, "upgrade a key card"); o.UpgradeCardCount = 1; o.SpecialBonus = c.UnupgradedKeyCount >= 2 ? 8.0 : 0.0; return o;

                case "BattlewornDummy":
                    o = O(c, EventRiskClass.SelfHarm, "shared fight tiers");
                    o.IsShared = true;
                    if (Is(k, "SETTING_1")) { o.RelicCount = 1; o.CombatDifficulty = 12.0; }
                    else if (Is(k, "SETTING_2")) { o.UpgradeCardCount = 2; o.CombatDifficulty = 6.0; }
                    else { o.PotionCount = 1; o.CombatDifficulty = 0.0; }
                    o.EntersCombat = true;
                    if (c.MinTeamHpRatio < 0.5) o.SpecialBonus -= 60.0;
                    else o.SpecialBonus += 10.0;
                    return o;

                case "BrainLeech":
                    if (Is(k, "RIP")) { o = O(c, EventRiskClass.SelfHarm, "5 HP -> colourless reward"); o.HpLoss = 5; o.CardRewardCount = 1; return o; }
                    o = O(c, EventRiskClass.Safe, "free class-card pick"); o.CardRewardCount = 1; o.SpecialBonus = 8.0; return o;

                case "Bugslayer":
                    if (Has(k, "EXTERMIN")) { o = O(c, EventRiskClass.Safe, "Exterminate 3x4 AOE"); o.Card("Exterminate"); o.SpecialBonus = 12.0; return o; }
                    o = O(c, EventRiskClass.Safe, "Squash 10 dmg + 2 vulnerable"); o.Card("Squash"); o.SpecialBonus = 6.0; return o;

                case "CrystalSphere":
                    if (Is(k, "PAYMENT_PLAN")) { o = O(c, EventRiskClass.Costly, "pay gold for foresight"); o.GoldCost = 75; o.SpecialBonus = 8.0; return o; }
                    o = O(c, EventRiskClass.SelfHarm, "Debt curse for foresight"); o.Curse("Debt"); return o;

                case "DenseVegetation":
                    // #5.189 Task 3.12: TRUDGE_ON is the default (8 HP + gold). The heal-then-fight
                    // branch (REST -> Wriggler combat) is only allowed when the TEAM brings at least
                    // two quality AoE cards; otherwise the Wriggler fight bleeds more than it heals.
                    o = O(c, EventRiskClass.SelfHarm, "shared vegetation");
                    o.IsShared = true;
                    {
                        bool aoeViable = DenseVegetationPolicy5_189.IsAoeRunViable(c.TeamAoeCount, c.MinTeamHpRatio);
                        if (Is(k, "TRUDGE_ON"))
                        {
                            o.HpLoss = 8;
                            o.GoldGain = 100;
                            o.SpecialBonus = aoeViable ? 20.0 : 34.0;
                        }
                        else if (Is(k, "FIGHT"))
                        {
                            o.EntersCombat = true;
                            o.CombatDifficulty = aoeViable ? 8.0 : 10.0;
                            o.SpecialBonus = aoeViable ? 4.0 : -40.0;
                        }
                        else
                        {
                            o.HealAmount = Math.Max(10, c.MaxHp / 3);
                            o.SpecialBonus = aoeViable ? 8.0 : -40.0;
                        }
                    }
                    return o;

                case "DrowningBeacon":
                    if (Is(k, "BOTTLE")) { o = O(c, EventRiskClass.Safe, "free glow potion"); o.PotionCount = 1; return o; }
                    o = O(c, EventRiskClass.SelfHarm, "MaxHP loss -> FresnelLens enchant");
                    o.MaxHpLoss = Math.Max(4, c.Dyn("MaxHpLoss", 6));
                    o.EnchantmentId = "Nimble";
                    return o;

                case "FakeMerchant":
                    o = O(c, EventRiskClass.Safe, "custom merchant"); o.SpecialBonus = 4.0; return o;

                case "GraveOfTheForgotten":
                    if (Is(k, "CONFRONT"))
                    { o = O(c, EventRiskClass.SelfHarm, "Decay -> SoulsPower"); o.Curse("Decay"); o.EnchantmentId = "SoulsPower"; o.SpecialBonus = c.BasicCardCount >= 4 ? 12.0 : -6.0; return o; }
                    o = O(c, EventRiskClass.Safe, "ForgottenSoul exhaust relic"); o.Relic("ForgottenSoul"); o.SpecialBonus = 10.0; return o;

                case "InfestedAutomaton":
                    if (Is(k, "STUDY")) { o = O(c, EventRiskClass.Safe, "random Power"); o.CardRewardCount = 1; o.SpecialBonus = c.PowerCount >= 1 ? 10.0 : 4.0; return o; }
                    o = O(c, EventRiskClass.Safe, "random 0-cost card"); o.CardRewardCount = 1; o.SpecialBonus = 6.0; return o;

                case "JungleMazeAdventure":
                    o = O(c, EventRiskClass.SelfHarm, "shared maze");
                    o.IsShared = true;
                    if (Is(k, "JOIN_FORCES")) { o.HpLoss = 18; o.GoldGain = c.Dyn("JoinForcesGold", 150); o.SpecialBonus = c.MinTeamHpRatio >= 0.6 ? 10.0 : -70.0; }
                    else { o.GoldGain = 50; o.SpecialBonus = 4.0; }
                    return o;

                case "LostWisp":
                    if (Is(k, "CLAIM")) { o = O(c, EventRiskClass.SelfHarm, "Decay -> AOE Power relic"); o.Curse("Decay"); o.RelicCount = 1; return o; }
                    o = O(c, EventRiskClass.Safe, "free gold"); o.GoldGain = 75; return o;

                case "LuminousChoir":
                    if (Is(k, "REACH_INTO_THE_FLESH"))
                    { o = O(c, EventRiskClass.SelfHarm, "remove 2 + SporeMind"); o.RemoveCardCount = 2; o.Curse("SporeMind"); return o; }
                    o = O(c, EventRiskClass.Costly, "149g relic"); o.GoldCost = 149; o.RelicCount = 1; return o;

                case "MorphicGrove":
                    if (Is(k, "LONER"))
                    { o = O(c, EventRiskClass.Safe, "+5 MaxHP, keep gold"); o.MaxHpGain = 5; return o; }
                    o = O(c, EventRiskClass.Costly, "lose all gold -> 2 transforms");
                    o.LoseAllGold = true;
                    o.TransformCardCount = 2;
                    o.SpecialBonus = c.Gold < 80 ? 12.0 : (c.Gold >= 150 ? -24.0 : 0.0);
                    return o;

                case "PotionCourier":
                    if (Is(k, "RANSACK")) { o = O(c, EventRiskClass.Safe, "1 rare potion"); o.PotionCount = 1; o.SpecialBonus = 8.0; return o; }
                    o = O(c, EventRiskClass.Safe, "3 tainted potions"); o.PotionCount = 3; o.SpecialBonus = c.OpenPotionSlots >= 3 ? 10.0 : -8.0; return o;

                case "PunchOff":
                    o = O(c, EventRiskClass.SelfHarm, "shared punch-off");
                    o.IsShared = true;
                    if (Is(k, "NAB")) { o.Curse("Injury"); o.RelicCount = 1; o.SpecialBonus = c.HpRatio < 0.5 ? 8.0 : -6.0; }
                    else if (Is(k, "FIGHT")) { o.EntersCombat = true; o.CombatDifficulty = 10.0; o.RelicCount = 1; o.SpecialBonus = c.HpRatio >= 0.6 ? 10.0 : -40.0; }
                    else { o.EntersCombat = true; o.CombatDifficulty = 6.0; }
                    return o;

                case "ShrineOfTheWarlord":
                    if (Is(k, "TAKE_WINGS"))
                    { o = O(c, EventRiskClass.SelfHarm, "Clumsy -> MightyWings"); o.Curse("Clumsy"); o.Relic("MightyWings"); o.SpecialBonus = 20.0; return o; }
                    if (Is(k, "TAKE_WEAPON")) { o = O(c, EventRiskClass.Safe, "MightyWeapon"); o.Relic("MightyWeapon"); o.SpecialBonus = c.AttackCount >= 4 ? 10.0 : 0.0; return o; }
                    o = O(c, EventRiskClass.Safe, "MightyShield"); o.Relic("MightyShield"); o.SpecialBonus = c.HpRatio < 0.7 ? 10.0 : 0.0; return o;

                case "SunkenStatue":
                    if (Is(k, "GRAB_SWORD"))
                    { o = O(c, EventRiskClass.Safe, "SwordOfStone elite-kill relic"); o.Relic("SwordOfStone"); o.SpecialBonus = c.ActIndex <= 1 ? 28.0 : 10.0; return o; }
                    o = O(c, EventRiskClass.SelfHarm, "dive: MaxHP -> relic/gold");
                    o.MaxHpLoss = Math.Max(5, c.Dyn("MaxHpLoss", 8));
                    o.GoldGain = 60;
                    return o;

                case "SunkenTreasury":
                    if (Is(k, "SECOND_CHEST"))
                    { o = O(c, EventRiskClass.SelfHarm, "333g + Greed"); o.GoldGain = 333; o.Curse("Greed"); o.SpecialBonus = 8.0; return o; }
                    o = O(c, EventRiskClass.Safe, "60g safe"); o.GoldGain = 60; return o;

                case "TheArchitect":
                    o = O(c, EventRiskClass.Safe, "dialogue -> WinRun"); o.SpecialBonus = 100.0; return o;

                case "ThisOrThat":
                    if (Is(k, "ORNATE")) { o = O(c, EventRiskClass.SelfHarm, "Clumsy -> relic"); o.Curse("Clumsy"); o.RelicCount = 1; o.SpecialBonus = 12.0; return o; }
                    o = O(c, EventRiskClass.SelfHarm, "HP -> gold"); o.HpLoss = 6; o.GoldGain = 90; return o;

                case "TrashHeap":
                    if (Is(k, "GRAB")) { o = O(c, EventRiskClass.SelfHarm, "8 HP -> old relic"); o.HpLoss = 8; o.RelicCount = 1; return o; }
                    o = O(c, EventRiskClass.Safe, "100 gold + old card"); o.GoldGain = 100; o.CardRewardCount = 1; return o;

                case "UnrestSite":
                    if (Is(k, "REST"))
                    { o = O(c, EventRiskClass.Safe, "full heal + PoorSleep"); o.FullHeal = true; o.Curse("PoorSleep"); o.SpecialBonus = c.HpRatio < 0.5 ? 20.0 : -8.0; return o; }
                    o = O(c, EventRiskClass.SelfHarm, "-8 MaxHP -> relic"); o.MaxHpLoss = 8; o.RelicCount = 1; return o;

                case "WaterfallOfObviousSecrets":
                    if (Is(k, "NEGOTIATE")) { o = O(c, EventRiskClass.Costly, "70g rare card"); o.GoldCost = c.Dyn("NegotiateCostKey", 70); o.CardRewardCount = 1; o.SpecialBonus = 10.0; return o; }
                    if (Is(k, "BEAT_UP")) { o = O(c, EventRiskClass.SelfHarm, "relic + 2 Guilt"); o.RelicCount = 1; o.Curse("Guilty"); o.Curse("Guilty"); return o; }
                    if (Is(k, "BE_NICE")) { o = O(c, EventRiskClass.Safe, "free DingyDagger"); o.Card("DingyDagger"); o.SpecialBonus = 6.0; return o; }
                    o = O(c, EventRiskClass.Safe, "enter"); o.SpecialBonus = 3.0; return o;

                case "Wellspring":
                    if (Is(k, "BATHE")) { o = O(c, EventRiskClass.SelfHarm, "remove 1 + Guilt"); o.RemoveCardCount = 1; o.Curse("Guilty"); o.SpecialBonus = c.CurseCount + c.BasicCardCount >= 2 ? 10.0 : -12.0; return o; }
                    o = O(c, EventRiskClass.Safe, "free potion"); o.PotionCount = 1; return o;

                case "WhisperingHollow":
                    if (Is(k, "GOLD")) { o = O(c, EventRiskClass.Costly, "35g -> 2 potions"); o.GoldCost = 35; o.PotionCount = 2; o.SpecialBonus = c.OpenPotionSlots >= 2 ? 12.0 : -10.0; return o; }
                    o = O(c, EventRiskClass.SelfHarm, "9 HP -> transform"); o.HpLoss = 9; o.TransformCardCount = 1; return o;

                case "ZenWeaver":
                    if (Has(k, "ARACHNID")) { o = O(c, EventRiskClass.Costly, "250g remove 2"); o.GoldCost = c.Dyn("ArachnidAcupunctureCost", 250); o.RemoveCardCount = 2; o.SpecialBonus = c.CurseCount + c.BasicCardCount >= 4 ? 16.0 : -12.0; return o; }
                    if (Has(k, "EMOTIONAL")) { o = O(c, EventRiskClass.Costly, "125g remove 1"); o.GoldCost = c.Dyn("EmotionalAwarenessCost", 125); o.RemoveCardCount = 1; o.SpecialBonus = c.CurseCount > 0 ? 10.0 : -6.0; return o; }
                    if (Has(k, "BREATHING")) { o = O(c, EventRiskClass.Costly, "25g Enlightenment"); o.GoldCost = c.Dyn("BreathingTechniquesCost", 25); o.Card("Enlightenment"); o.SpecialBonus = 14.0; return o; }
                    o = O(c, EventRiskClass.Safe, "dialogue"); return o;

                // ================= 8 Ancient (Neow-tier) events =================
                case "Neow":
                case "Darv":
                case "Nonupeipe":
                case "Orobas":
                case "Pael":
                case "Tanx":
                case "Tezcatara":
                case "Vakuu":
                case "Vakuus":
                    o = O(c, EventRiskClass.Safe, "ancient option: " + k);
                    // EventOption.Relic is the primary real payload for these events.
                    if (!string.IsNullOrEmpty(c.RelicId)) o.Relic(c.RelicId);
                    else if (Has(k, "RELIC")) o.RelicCount = 1;
                    // Real costs are read from live DynamicVars by EventRuntimeExtractor.
                    loss = c.Dyn("MaxHpLoss", 0);
                    if (loss > 0)
                    {
                        o.MaxHpLoss = loss;
                        if (c.MaxHp - loss < EventOptionOutcome.MaxHpFloor(c)) o.IsFatalOrAbandon = true;
                    }
                    if (c.Dyn("HpLoss", 0) > 0) o.HpLoss = c.Dyn("HpLoss", 0);
                    if (c.Gold > 0 && Has(k, "GOLD")) o.GoldGain = c.Dyn("Gold", 0);
                    if (Has(k, "CURSE") || Has(k, "SIN")) o.Curse("Regret");
                    if (Has(k, "REMOVE")) o.RemoveCardCount = 1;
                    if (Has(k, "UPGRADE")) o.UpgradeCardCount = 1;
                    if (c.RelicHarmful) o.NegativeRelicPenalty = 30.0;
                    return o;

                case "DeprecatedEvent":
                case "MockEventModel":
                case "DeprecatedAncientEvent":
                    o = O(c, EventRiskClass.Safe, "placeholder"); o.SpecialBonus = 1.0; return o;

                default:
                    return GenericOutcome(ev, k, c);
            }
        }

        /// <summary>Adds 2 relics without creating a misleading "specific relic" entry.</summary>
        private static void RelictCountSafe(this EventOptionOutcome o, int n) { o.RelicCount += n; }

        public static bool IsKnownVanillaEvent(string eventTypeName)
        {
            return EventSemanticRegistry.IsRegistered(eventTypeName);
        }

        private static EventOptionOutcome GenericOutcome(string ev, string k, EventDecisionContext c)
        {
            bool isKnownVanilla = IsKnownVanillaEvent(ev);
            string penaltyReasons = "";
            double modPenalty = (!isKnownVanilla && c != null)
                ? ModTextSemanticScorer.EvaluateThirdPartyPenaltyScore(c.OptionTitle, c.OptionDescription, out penaltyReasons)
                : 0.0;

            if (!isKnownVanilla && FlowCoordinator.UnknownModEventSafeFallback)
            {
                string optTitle = (c != null) ? (c.OptionTitle ?? "") : "";
                string optDesc = (c != null) ? (c.OptionDescription ?? "") : "";
                bool isProceed = (c != null && c.IsProceed);
                if (ModTextSemanticScorer.IsSafeExitOrDeclineOption(k, optTitle, optDesc, isProceed))
                {
                    EventOptionOutcome safeLeave = O(c, EventRiskClass.Safe, "mod-safe-fallback:leave");
                    safeLeave.SpecialBonus = 18.0;
                    return safeLeave;
                }
                if (modPenalty < 0.0)
                {
                    EventOptionOutcome penalized = O(c, EventRiskClass.SelfHarm, "mod-penalty-avoid:" + penaltyReasons);
                    penalized.SpecialBonus = modPenalty - 12.0;
                    return penalized;
                }
                EventOptionOutcome safeNeutral = O(c, EventRiskClass.Safe, "mod-safe-fallback:neutral");
                safeNeutral.SpecialBonus = 2.0;
                if (c != null && c.RelicHarmful) safeNeutral.NegativeRelicPenalty = 30.0;
                return safeNeutral;
            }

            EventOptionOutcome o = O(c, EventRiskClass.Safe, "generic " + k);
            // Clean fallback for unknown / mod events: reward words only, no blind -50 on "remove".
            bool matchedReward = false;
            if (Is(k, "LEAVE", "EXIT", "PROCEED", "ABSTAIN", "DEPART")) matchedReward = true;
            else if (Has(k, "HEAL") || Has(k, "REST")) { o.HealAmount = 10; matchedReward = true; }
            else if (Has(k, "MAXHP") || Has(k, "MAX_HP")) { o.MaxHpGain = 5; matchedReward = true; }
            else if (Has(k, "GOLD") || Has(k, "COIN")) { o.GoldGain = 60; matchedReward = true; }
            else if (Has(k, "RELIC")) { o.RelicCount = 1; matchedReward = true; }
            else if (Has(k, "UPGRADE")) { o.UpgradeCardCount = 1; matchedReward = true; }
            else if (Has(k, "REMOVE")) { o.RemoveCardCount = c.CurseCount > 0 ? 1 : 0; matchedReward = true; }
            else if (Has(k, "POTION")) { o.PotionCount = 1; matchedReward = true; }
            else if (Has(k, "FIGHT")) { o.EntersCombat = true; o.RelicCount = 1; matchedReward = true; }
            if (!matchedReward) o.SpecialBonus = 4.0;

            if (!isKnownVanilla && modPenalty < 0.0)
            {
                o.SpecialBonus += modPenalty;
                o.Summary = o.Summary + " [mod-penalty:" + penaltyReasons + "]";
                if (modPenalty <= -14.0) o.Risk = EventRiskClass.SelfHarm;
            }
            return o;
        }

        /// <summary>Net expected score of one option (the single entry point for P1 and P2).</summary>
        public static double ScoreOption(string eventTypeName, string optionKey, EventDecisionContext c)
        {
            EventOptionOutcome o = OutcomeFor(eventTypeName, optionKey, c);
            double score = o.Net(c);
            if (c != null && c.WillKillPlayer) score = -10000.0;
            return score;
        }

        /// <summary>Returns -1 only when every option is a hard lethal/abandon choice.</summary>
        public static int PickBest(string eventTypeName, IList optionKeys, EventDecisionContext c,
            out string reason, out double[] scores)
        {
            reason = "semantic";
            scores = new double[optionKeys == null ? 0 : optionKeys.Count];
            if (optionKeys == null || optionKeys.Count == 0) return -1;
            int best = -1;
            double bestScore = double.MinValue;
            int lethal = 0;
            for (int i = 0; i < optionKeys.Count; i++)
            {
                object raw = optionKeys[i];
                string key = Convert.ToString(raw);
                scores[i] = ScoreOption(eventTypeName, key, c);
                if (scores[i] <= -9000.0) { lethal++; continue; }
                if (scores[i] > bestScore) { bestScore = scores[i]; best = i; }
            }
            if (best < 0) { reason = "all_options_lethal_or_abandon"; return -1; }
            if (lethal > 0) reason = "vetoed_lethal";
            return best;
        }
    }
}
