// Directive #5.175 - reflection-safe live extractor: Player / IRunState / EventModel / EventOption
// -> EventDecisionContext. Never throws; every read is guarded so a Mod-added option or a null
// run-state cannot break P1/P2 event automation.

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
    public static class EventRuntimeExtractor
    {
        private static object Get(object obj, string name)
        {
            if (obj == null) return null;
            try
            {
                PropertyInfo p = obj.GetType().GetProperty(name,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
                if (p != null) return p.GetValue(obj, null);
                FieldInfo f = obj.GetType().GetField(name,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
                if (f != null) return f.GetValue(obj);
            }
            catch { }
            return null;
        }

        private static int ToInt(object v, int fallback)
        {
            if (v == null) return fallback;
            try { return Convert.ToInt32(v); } catch { return fallback; }
        }

        private static double ToDouble(object v, double fallback)
        {
            if (v == null) return fallback;
            try { return Convert.ToDouble(v); } catch { return fallback; }
        }

        private static string ToStr(object v)
        {
            if (v == null) return "";
            try { return Convert.ToString(v); } catch { return ""; }
            }

        private static object FindField(Type t, string name)
        {
            for (Type cur = t; cur != null && cur != typeof(object); cur = cur.BaseType)
            {
                FieldInfo f = cur.GetField(name,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                if (f != null) return f;
            }
            return null;
        }

        private static object ReadField(object inst, Type t, string name)
        {
            object f = FindField(t, name);
            if (f is FieldInfo) { try { return ((FieldInfo)f).GetValue(inst); } catch { } }
            return null;
        }

        private static string RelicId(object relic)
        {
            if (relic == null) return "";
            try
            {
                object id = Get(relic, "Id");
                string s = ToStr(Get(id, "Entry"));
                if (!string.IsNullOrEmpty(s)) return s;
                return ToStr(id);
            }
            catch { return ""; }
        }

        private static string CardId(object card)
        {
            if (card == null) return "";
            try
            {
                object id = Get(card, "Id");
                return ToStr(Get(id, "Entry"));
            }
            catch { return ""; }
        }

        /// <summary>Builds the context from real game objects; safe to call with any null.</summary>
        public static EventDecisionContext FromLive(Player actor, IRunState rs, EventModel ev, EventOption opt)
        {
            EventDecisionContext c = EventDecisionContext.Neutral();
            try
            {
                if (actor != null)
                {
                    object cr = Get(actor, "Creature");
                    c.CurrentHp = Math.Max(1, ToInt(Get(cr, "CurrentHp"), 1));
                    c.MaxHp = Math.Max(1, ToInt(Get(cr, "MaxHp"), 1));
                    c.InitialMaxHp = Math.Max(1, ToInt(Get(actor, "StartingMaxHp"),
                        ToInt(Get(actor, "InitialMaxHp"), c.MaxHp)));
                    c.HpRatio = (double)c.CurrentHp / c.MaxHp;
                    c.Gold = Math.Max(0, ToInt(Get(actor, "Gold"), 0));
                    c.CharacterId = ToStr(Get(Get(actor, "Character"), "Id"));
                    if (string.IsNullOrEmpty(c.CharacterId))
                    {
                        Type at = actor.GetType();
                        if (at.Name.IndexOf("Ironclad", StringComparison.OrdinalIgnoreCase) >= 0) c.CharacterId = "IRONCLAD";
                        else if (at.Name.IndexOf("Defect", StringComparison.OrdinalIgnoreCase) >= 0) c.CharacterId = "DEFECT";
                    }

                    object slots = Get(actor, "PotionSlots");
                    IList sl = slots as IList;
                    if (sl != null)
                    {
                        for (int i = 0; i < sl.Count; i++) if (sl[i] == null) c.OpenPotionSlots++;
                        c.PotionCount = sl.Count - c.OpenPotionSlots;
                    }
                    else
                    {
                        object pots = Get(actor, "Potions");
                        IEnumerable en = pots as IEnumerable;
                        if (en != null) foreach (object x in en) if (x != null) c.PotionCount++;
                        c.OpenPotionSlots = Math.Max(0, 3 - c.PotionCount);
                    }

                    object deck = Get(actor, "Deck");
                    object cards = Get(deck, "Cards");
                    IList dl = cards as IList;
                    if (dl != null)
                    {
                        c.DeckSize = dl.Count;
                        for (int i = 0; i < dl.Count; i++)
                        {
                            object cm = dl[i];
                            if (cm == null) continue;
                            string cid = CardId(cm);
                            string typeName = ToStr(Get(Get(cm, "Type"), "Name"));
                            if (string.IsNullOrEmpty(typeName)) typeName = ToStr(Get(cm, "Type"));
                            if (typeName.IndexOf("Curse", StringComparison.OrdinalIgnoreCase) >= 0) c.CurseCount++;
                            if (cid.IndexOf("STRIKE", StringComparison.OrdinalIgnoreCase) >= 0
                                || cid.IndexOf("DEFEND", StringComparison.OrdinalIgnoreCase) >= 0) c.BasicCardCount++;
                            bool upgr = ToBool(Get(cm, "IsUpgraded"), false);
                            bool canUp = ToBool(Get(cm, "IsUpgradable"), false);
                            if (canUp && !upgr)
                            {
                                c.UpgradableCount++;
                                if (typeName.IndexOf("Attack", StringComparison.OrdinalIgnoreCase) >= 0
                                    || typeName.IndexOf("Power", StringComparison.OrdinalIgnoreCase) >= 0) c.UnupgradedKeyCount++;
                            }
                            if (typeName.IndexOf("Attack", StringComparison.OrdinalIgnoreCase) >= 0) c.AttackCount++;
                            else if (typeName.IndexOf("Skill", StringComparison.OrdinalIgnoreCase) >= 0) c.SkillCount++;
                            else if (typeName.IndexOf("Power", StringComparison.OrdinalIgnoreCase) >= 0) c.PowerCount++;
                        }
                    }
                }
            }
            catch { }

            double minRatio = c.HpRatio;
            double mateRatio = c.HpRatio;
            try
            {
                if (rs != null)
                {
                    c.ActIndex = Math.Max(0, ToInt(Get(rs, "CurrentActIndex"), 0));
                    c.TotalFloor = Math.Max(0, ToInt(Get(rs, "TotalFloor"), 0));
                    object players = Get(rs, "Players");
                    IList pl = players as IList;
                    if (pl != null)
                    {
                        for (int i = 0; i < pl.Count; i++)
                        {
                            object p = pl[i];
                            if (p == null) continue;
                            object cr = Get(p, "Creature");
                            int hp = ToInt(Get(cr, "CurrentHp"), 1);
                            int mx = Math.Max(1, ToInt(Get(cr, "MaxHp"), 1));
                            double r = (double)hp / mx;
                            if (r < minRatio) minRatio = r;
                            if (actor != null && !object.ReferenceEquals(p, actor)) mateRatio = r;
                            // #5.189: team-wide AoE census for DENSE_VEGETATION (TRUDGE_ON vs REST).
                            try
                            {
                                object pdeck = Get(p, "Deck");
                                object pcards = Get(pdeck, "Cards");
                                IList pdl = pcards as IList;
                                if (pdl != null)
                                {
                                    for (int di = 0; di < pdl.Count; di++)
                                    {
                                        object cm2 = pdl[di];
                                        if (cm2 == null) continue;
                                        string tt = ToStr(Get(cm2, "TargetType"));
                                        if (tt.IndexOf("AllEnemies", StringComparison.OrdinalIgnoreCase) >= 0)
                                            c.TeamAoeCount++;
                                    }
                                }
                            }
                            catch { }
                        }
                    }
                }
            }
            catch { }
            c.MinTeamHpRatio = minRatio;
            c.TeammateHpRatio = mateRatio;

            if (ev != null)
            {
                try
                {
                    c.IsThirdPartyModEvent = ModTextSemanticScorer.IsThirdPartyModEntity(ev);
                    c.IsSharedEvent = ToBool(Get(ev, "IsShared"), false);
                    object vars = Get(ev, "DynamicVars");
                    IEnumerable keys = Get(vars, "Keys") as IEnumerable;
                    if (keys != null)
                    {
                        foreach (object keyObj in keys)
                        {
                            string key = ToStr(keyObj);
                            if (string.IsNullOrEmpty(key)) continue;
                            object dyn = null;
                            try
                            {
                                PropertyInfo idx = vars.GetType().GetProperty("Item", new Type[] { typeof(string) });
                                if (idx != null) dyn = idx.GetValue(vars, new object[] { key });
                            }
                            catch { }
                            if (dyn == null) continue;
                            string sv = ToStr(Get(dyn, "StringValue"));
                            if (!string.IsNullOrEmpty(sv)) c.SetDynStr(key, sv);
                            c.SetDyn(key, ToInt(Get(dyn, "IntValue"), ToInt(Get(dyn, "BaseValue"), 0)));
                        }
                    }
                    // Per-event live fields discovered by probe_5_175.cs.
                    Type evt = ev.GetType();
                    c.LingerCount = ToInt(ReadField(ev, evt, "_lingerCount"), 0);
                    c.DecipherCount = ToInt(ReadField(ev, evt, "_decipherCount"), 0);
                    c.HoldOnCount = ToInt(ReadField(ev, evt, "_numberOfHoldOns"), 0);
                    c.DigCount = ToInt(ReadField(ev, evt, "_numberOfDigs"), 0);
                    object randomCard = ReadField(ev, evt, "_randomCardToLose");
                    if (randomCard != null)
                    {
                        string rid = CardId(randomCard);
                        c.RandomCardToLoseId = rid;
                        string rt = ToStr(Get(Get(randomCard, "Type"), "Name"));
                        c.RandomCardToLoseJunk = rt.IndexOf("Curse", StringComparison.OrdinalIgnoreCase) >= 0
                            || rid.IndexOf("STRIKE", StringComparison.OrdinalIgnoreCase) >= 0
                            || rid.IndexOf("DEFEND", StringComparison.OrdinalIgnoreCase) >= 0;
                        c.RandomCardToLoseKey = rid.IndexOf("RARE", StringComparison.OrdinalIgnoreCase) >= 0
                            || rid.IndexOf("APOTHEOSIS", StringComparison.OrdinalIgnoreCase) >= 0
                            || rid.IndexOf("POWER", StringComparison.OrdinalIgnoreCase) >= 0;
                    }
                    object offered = ReadField(ev, evt, "_offeredRelic");
                    c.OfferedRelicId = RelicId(offered);
                    object drinkRelic = ReadField(ev, evt, "_drinkRelic");
                    c.DrinkRelicId = RelicId(drinkRelic);
                    object liftPot = ReadField(ev, evt, "_drinkAndLiftPotion");
                    c.DrinkPotionId = RelicId(liftPot);
                    object featured = ReadField(ev, evt, "_featuredItem");
                    c.FeaturedRelicId = RelicId(featured);
                    object dish = ReadField(ev, evt, "_currentDish");
                    if (dish != null)
                    {
                        c.CurrentDishTitle = ToStr(Get(dish, "Title"));
                        if (string.IsNullOrEmpty(c.CurrentDishTitle)) c.CurrentDishTitle = ToStr(dish);
                        if (string.IsNullOrEmpty(c.CurrentDishTitle))
                            c.CurrentDishTitle = ToStr(ReadField(ev, evt, "_lastDishId"));
                    }
                    if (string.IsNullOrEmpty(c.CurrentDishTitle))
                        c.CurrentDishTitle = ToStr(ReadField(ev, evt, "_lastDishId"));
                    object owned = ReadField(ev, evt, "_ownedRelics");
                    object news = ReadField(ev, evt, "_newRelics");
                    IList ol = owned as IList;
                    IList nl = news as IList;
                    if (nl != null)
                    {
                        c.NewRelicScores = new double[nl.Count];
                        for (int i = 0; i < nl.Count; i++) { bool harmful; c.NewRelicScores[i] = RelicMacroScore(nl[i], actor, rs, out harmful); }
                    }
                    if (ol != null)
                    {
                        c.OwnedRelicScores = new double[ol.Count];
                        for (int i = 0; i < ol.Count; i++) { bool harmful; c.OwnedRelicScores[i] = RelicMacroScore(ol[i], actor, rs, out harmful); }
                    }
                    object tinker = ReadField(ev, evt, "_chosenCardType");
                    if (tinker != null) c.TinkerType = ToStr(tinker);
                }
                catch { }
            }

            if (opt != null) ApplyOption(c, opt, actor, rs);
            return c;
        }

        private static bool ToBool(object v, bool fallback)
        {
            if (v == null) return fallback;
            try { return Convert.ToBoolean(v); } catch { return fallback; }
        }

        private static double RelicMacroScore(object relic, Player actor, IRunState rs, out bool harmful)
        {
            harmful = false;
            if (relic == null) return 0.0;
            string id = RelicId(relic);
            RelicProfile p = RelicSemanticRegistry.Get(id);
            if (p == null) return 20.0;
            RelicModel rm = relic as RelicModel;
            harmful = RelicSemanticRegistry.IsHarmfulForActor(rm, actor, rs);
            if (!ObserverMode.IsObserverOnlyActive() && rs != null && rs.Players != null && rs.Players.Count >= 2 && rm != null)
            {
                return RelicSemanticRegistry.EvaluateMacroValue(rm, actor, rs) * 6.0;
            }
            return p.BaseMacroTier * 6.0;
        }

        /// <summary>Copies EventOption metadata (Relic, WillKillPlayer, IsLocked, IsProceed, TextKey).</summary>
        public static void ApplyOption(EventDecisionContext c, EventOption opt, Player actor)
        {
            ApplyOption(c, opt, actor, null);
        }

        /// <summary>Copies EventOption metadata with run state for conditional multiplayer relic scoring.</summary>
        public static void ApplyOption(EventDecisionContext c, EventOption opt, Player actor, IRunState rs)
        {
            if (c == null || opt == null) return;
            try { c.TextKey = opt.TextKey ?? ""; } catch { }
            try
            {
                string optTitle;
                string optDesc;
                if (ModTextSemanticScorer.TryExtractLocalizedText(opt, out optTitle, out optDesc))
                {
                    c.OptionTitle = optTitle ?? "";
                    c.OptionDescription = optDesc ?? "";
                }
            }
            catch { }
            try { c.IsLocked = opt.IsLocked; } catch { }
            try { c.IsProceed = opt.IsProceed; } catch { }
            try
            {
                c.RelicId = RelicId(opt.Relic);
                if (!string.IsNullOrEmpty(c.RelicId))
                {
                    RelicProfile prof = RelicSemanticRegistry.Get(c.RelicId);
                    bool coopEval = !ObserverMode.IsObserverOnlyActive() && rs != null && rs.Players != null && rs.Players.Count >= 2;
                    if (coopEval && opt.Relic != null)
                    {
                        c.RelicScore = RelicSemanticRegistry.EvaluateMacroValue(opt.Relic, actor, rs) * 6.0;
                        c.RelicHarmful = EventOptionOutcome.HarmfulRelicPenalty(c.RelicId) > 0
                            || (prof != null && prof.Category == RelicCategory.TrapOrFake)
                            || RelicSemanticRegistry.IsHarmfulForActor(opt.Relic, actor, rs);
                    }
                    else
                    {
                        c.RelicScore = prof != null ? prof.BaseMacroTier * 6.0 : 20.0;
                        c.RelicHarmful = EventOptionOutcome.HarmfulRelicPenalty(c.RelicId) > 0
                            || (prof != null && prof.Category == RelicCategory.TrapOrFake);
                    }
                }
            }
            catch { }
            try
            {
                Delegate wk = opt.WillKillPlayer;
                if (wk != null)
                {
                    if (actor != null)
                    {
                        object r = wk.DynamicInvoke(new object[] { actor });
                        c.WillKillPlayer = r is bool && (bool)r;
                    }
                }
            }
            catch { }
        }
    }
}
