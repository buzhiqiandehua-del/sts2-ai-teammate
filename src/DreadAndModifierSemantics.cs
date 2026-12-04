// Directive #5.184 Task 2 - FULL 12 Dread Dominions & 17 Modifiers semantics.
//
// Ground truth (read-only sts2.dll reflection, tests/probe_5_184_dread*.cs):
//   MegaCrit.Sts2.Core.Models.Dread.Dominions.* : 12 concrete DominionModel types
//     (+ 1 non-playable MegaCrit.Sts2.Core.Models.Dread.Mocks.MockDominion)
//   MegaCrit.Sts2.Core.Models.Modifiers.*        : 17 concrete ModifierModel types
//     (+ DeprecatedModifier flagged non-playable => 16 active modifiers)
//   RunState.Dominion  : Dread.DominionModel
//   RunState.Modifiers : IReadOnlyList<ModifierModel>
//   ModelDb.Contains(Type) is the safe membership oracle (AllX LINQ iterators are avoided).
//
// Architecture mirrors src/Act3GlorySemantics.cs and src/PotionFullRegistry.cs:
// Godot-free plain arithmetic + reflection-safe readers + offline registry audit.
// Every reader fails closed (0 / false / empty) so ObserverMode sampling stays zero-mutation.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Models;

namespace AiTeammate
{
    // =====================================================================================
    // Registry data
    // =====================================================================================

    public sealed class DreadDominionSpec
    {
        public string TypeName;
        public string Token;
        public string Tags;               // comma separated mechanic tags
        public int SlipperyStacks;
        public int ExplosiveAmount;
        public int Plating;
        public int RitualStrengthPerTurn;
        public int TurnEndSelfDamage;
        public int StrengthPerTurnLoss;
        public int WeakFrailOnTurn1;
        public bool DpsRace;
        public bool DefensiveOpener;
        public bool DrawCleanup;
        public bool ChoiceScorer;

        public bool HasTag(string tag)
        {
            if (Tags == null || tag == null) return false;
            return Tags.IndexOf(tag, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }

    public sealed class DreadModifierSpec
    {
        public string TypeName;
        public string Token;
        public string Tags;
        public bool Playable;
        public double Weight;

        public bool HasTag(string tag)
        {
            if (Tags == null || tag == null) return false;
            return Tags.IndexOf(tag, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }

    public sealed class DreadModifierAuditResult
    {
        public int LiveDominionCount;
        public int LiveModifierCount;
        public readonly List<string> Unclassified = new List<string>();
        public readonly List<string> Missing = new List<string>();

        public bool Pass
        {
            get
            {
                return LiveDominionCount == 12 && LiveModifierCount == 17
                    && Unclassified.Count == 0 && Missing.Count == 0;
            }
        }

        public override string ToString()
        {
            return string.Format("dominions={0}/12 modifiers={1}/17 unclassified={2} missing={3} pass={4}",
                LiveDominionCount, LiveModifierCount, Unclassified.Count, Missing.Count, Pass);
        }
    }

    /// <summary>Immutable read-only snapshot of the run rules. Never mutates game state.</summary>
    public sealed class RunRuleContext
    {
        public string DominionToken = "";
        public string DominionTypeName = "";
        public readonly List<string> ModifierTokens = new List<string>();
        public readonly List<string> ModifierTypeNames = new List<string>();

        public bool HasDominion(string token)
        {
            return string.Equals(DominionToken, token, StringComparison.OrdinalIgnoreCase);
        }

        public bool HasModifier(string token)
        {
            for (int i = 0; i < ModifierTokens.Count; i++)
                if (string.Equals(ModifierTokens[i], token, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public bool HasAny(params string[] tokens)
        {
            if (tokens == null) return false;
            for (int i = 0; i < tokens.Length; i++) if (HasModifier(tokens[i])) return true;
            return false;
        }

        public override string ToString()
        {
            return string.Format("dominion={0} modifiers=[{1}]", DominionToken, string.Join(",", ModifierTokens.ToArray()));
        }

        /// <summary>
        /// Reflection-only reader. Accepts any RunState-like object; safe in ObserverMode because
        /// it only calls getters and never invokes setters / mutators.
        /// </summary>
        public static RunRuleContext FromRunState(object rs)
        {
            RunRuleContext ctx = new RunRuleContext();
            if (rs == null) return ctx;
            try
            {
                PropertyInfo dp = FindProperty(rs.GetType(), "Dominion");
                object dominion = dp != null ? SafeGet(dp, rs) : null;
                if (dominion != null)
                {
                    ctx.DominionTypeName = dominion.GetType().Name;
                    DreadDominionSpec spec = DreadModifierRegistry.GetDominionByTypeName(ctx.DominionTypeName);
                    ctx.DominionToken = spec != null ? spec.Token : ctx.DominionTypeName;
                }
            }
            catch { }

            try
            {
                PropertyInfo mp = FindProperty(rs.GetType(), "Modifiers");
                object mods = mp != null ? SafeGet(mp, rs) : null;
                IEnumerable seq = mods as IEnumerable;
                if (seq != null)
                {
                    foreach (object mod in seq)
                    {
                        if (mod == null) continue;
                        string tn = mod.GetType().Name;
                        ctx.ModifierTypeNames.Add(tn);
                        DreadModifierSpec spec = DreadModifierRegistry.GetModifierByTypeName(tn);
                        ctx.ModifierTokens.Add(spec != null ? spec.Token : tn);
                    }
                }
            }
            catch { }
            return ctx;
        }

        private static PropertyInfo FindProperty(Type t, string name)
        {
            try
            {
                PropertyInfo[] all = t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                for (int i = 0; i < all.Length; i++)
                    if (string.Equals(all[i].Name, name, StringComparison.Ordinal)) return all[i];
            }
            catch { }
            return null;
        }

        private static object SafeGet(PropertyInfo p, object o)
        {
            try { return p.GetValue(o, null); }
            catch { return null; }
        }
    }

    /// <summary>
    /// Authoritative 12 dominions + 17 modifiers and the read-only ModelDb audit.
    /// </summary>
    public static class DreadModifierRegistry
    {
        private static readonly DreadDominionSpec[] DOMINIONS = new DreadDominionSpec[]
        {
            new DreadDominionSpec { TypeName="VantomDominion", Token="VANTOM", Tags="slippery,hit_order,multihit_first",
                SlipperyStacks=1 },
            new DreadDominionSpec { TypeName="WaterfallGiantDominion", Token="WATERFALL_GIANT", Tags="explosive,anti_suicide,block",
                ExplosiveAmount=7, DefensiveOpener=true },
            new DreadDominionSpec { TypeName="CeremonialBeastDominion", Token="CEREMONIAL_BEAST", Tags="ritual,dps_race",
                RitualStrengthPerTurn=1, DpsRace=true },
            new DreadDominionSpec { TypeName="InsatiableDominion", Token="INSATIABLE", Tags="turn_end_damage,dps_race,block",
                TurnEndSelfDamage=3, DpsRace=true, DefensiveOpener=true },
            new DreadDominionSpec { TypeName="LagavulinMatriarchDominion", Token="LAGAVULIN_MATRIARCH", Tags="str_loss,dex_loss,dps_race",
                StrengthPerTurnLoss=1, DpsRace=true },
            new DreadDominionSpec { TypeName="KaiserCrabDominion", Token="KAISER_CRAB", Tags="plating,multihit,poison,doom,orb",
                Plating=7 },
            new DreadDominionSpec { TypeName="KinDominion", Token="KIN", Tags="turn1_weak,turn1_frail,defense,artifact",
                WeakFrailOnTurn1=2, DefensiveOpener=true },
            new DreadDominionSpec { TypeName="QueenDominion", Token="QUEEN", Tags="you_are_mine,weak,vuln,frail,defense,artifact",
                WeakFrailOnTurn1=3, DefensiveOpener=true },
            new DreadDominionSpec { TypeName="TestSubjectDominion", Token="TEST_SUBJECT", Tags="enemy_strength,weak,str_down,defense",
                DefensiveOpener=true },
            new DreadDominionSpec { TypeName="AeonglassDominion", Token="AEONGLASS", Tags="wither,draw,cleanup",
                DrawCleanup=true },
            new DreadDominionSpec { TypeName="SoulFyshDominion", Token="SOULFYSH", Tags="beckon,draw,cleanup",
                DrawCleanup=true },
            new DreadDominionSpec { TypeName="KnowledgeDemonDominion", Token="KNOWLEDGE_DEMON", Tags="amnesia,sloth,choice",
                ChoiceScorer=true },
        };

        private static readonly DreadModifierSpec[] MODIFIERS = new DreadModifierSpec[]
        {
            new DreadModifierSpec { TypeName="Flight", Token="FLIGHT", Tags="route_unlock_all", Playable=true, Weight=1 },
            new DreadModifierSpec { TypeName="Hoarder", Token="HOARDER", Tags="draft_triples,no_shop_removal,draft_gate", Playable=true, Weight=1 },
            new DreadModifierSpec { TypeName="Midas", Token="MIDAS", Tags="gold_x2,no_smith,shop_weight", Playable=true, Weight=1 },
            new DreadModifierSpec { TypeName="NightTerrors", Token="NIGHT_TERRORS", Tags="heal_full_cost_maxhp,floor", Playable=true, Weight=1 },
            new DreadModifierSpec { TypeName="Terminal", Token="TERMINAL", Tags="maxhp_loss,plating_per_combat", Playable=true, Weight=1 },
            new DreadModifierSpec { TypeName="Murderous", Token="MURDEROUS", Tags="strength_all,multihit,str_down,weak,block", Playable=true, Weight=1 },
            new DreadModifierSpec { TypeName="BigGameHunter", Token="BIG_GAME_HUNTER", Tags="elite_ready,potion_priority", Playable=true, Weight=1 },
            new DreadModifierSpec { TypeName="DeadlyEvents", Token="DEADLY_EVENTS", Tags="event_danger,elite_ready", Playable=true, Weight=1 },
            new DreadModifierSpec { TypeName="CursedRun", Token="CURSED_RUN", Tags="removal,exhaust,discard", Playable=true, Weight=1 },
            new DreadModifierSpec { TypeName="Vintage", Token="VINTAGE", Tags="shop_buy,event_card,relic_drops", Playable=true, Weight=1 },
            new DreadModifierSpec { TypeName="Draft", Token="DRAFT", Tags="draft_support", Playable=true, Weight=1 },
            new DreadModifierSpec { TypeName="SealedDeck", Token="SEALED_DECK", Tags="draft_support", Playable=true, Weight=1 },
            new DreadModifierSpec { TypeName="AllStar", Token="ALL_STAR", Tags="draft_support", Playable=true, Weight=1 },
            new DreadModifierSpec { TypeName="Insanity", Token="INSANITY", Tags="draft_support", Playable=true, Weight=1 },
            new DreadModifierSpec { TypeName="Specialized", Token="SPECIALIZED", Tags="draft_support", Playable=true, Weight=1 },
            new DreadModifierSpec { TypeName="CharacterCards", Token="CHARACTER_CARDS", Tags="draft_support", Playable=true, Weight=1 },
            new DreadModifierSpec { TypeName="DeprecatedModifier", Token="DEPRECATED", Tags="non_playable", Playable=false, Weight=0 },
        };

        public static int DominionCount { get { return DOMINIONS.Length; } }
        public static int ModifierCount { get { return MODIFIERS.Length; } }
        public static int ActiveModifierCount
        {
            get
            {
                int n = 0;
                for (int i = 0; i < MODIFIERS.Length; i++) if (MODIFIERS[i].Playable) n++;
                return n;
            }
        }

        public static DreadDominionSpec[] AllDominions { get { return (DreadDominionSpec[])DOMINIONS.Clone(); } }
        public static DreadModifierSpec[] AllModifiers { get { return (DreadModifierSpec[])MODIFIERS.Clone(); } }

        public static DreadDominionSpec GetDominion(string token)
        {
            for (int i = 0; i < DOMINIONS.Length; i++)
                if (string.Equals(DOMINIONS[i].Token, token, StringComparison.OrdinalIgnoreCase)) return DOMINIONS[i];
            return null;
        }

        public static DreadModifierSpec GetModifier(string token)
        {
            for (int i = 0; i < MODIFIERS.Length; i++)
                if (string.Equals(MODIFIERS[i].Token, token, StringComparison.OrdinalIgnoreCase)) return MODIFIERS[i];
            return null;
        }

        public static DreadDominionSpec GetDominionByTypeName(string typeName)
        {
            for (int i = 0; i < DOMINIONS.Length; i++)
                if (string.Equals(DOMINIONS[i].TypeName, typeName, StringComparison.OrdinalIgnoreCase)) return DOMINIONS[i];
            return null;
        }

        public static DreadModifierSpec GetModifierByTypeName(string typeName)
        {
            for (int i = 0; i < MODIFIERS.Length; i++)
                if (string.Equals(MODIFIERS[i].TypeName, typeName, StringComparison.OrdinalIgnoreCase)) return MODIFIERS[i];
            return null;
        }

        /// <summary>
        /// Offline audit against sts2.dll. Uses ModelDb.Contains(Type) only; never enumerates
        /// the LINQ AllX iterators (they crash the offline dotnet host with Unsafe version skew).
        /// </summary>
        public static DreadModifierAuditResult Audit()
        {
            DreadModifierAuditResult result = new DreadModifierAuditResult();
            try
            {
                Assembly asm = typeof(AbstractModel).Assembly;
                Type db = asm.GetType("MegaCrit.Sts2.Core.Models.ModelDb");
                MethodInfo contains = db != null
                    ? db.GetMethod("Contains", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                    : null;
                Bootstrap(db, asm);
                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException ex)
                {
                    var partial = new List<Type>();
                    for (int k = 0; k < ex.Types.Length; k++) if (ex.Types[k] != null) partial.Add(ex.Types[k]);
                    types = partial.ToArray();
                }
                Type dominionBase = typeof(MegaCrit.Sts2.Core.Models.Dread.DominionModel);
                Type modifierBase = typeof(MegaCrit.Sts2.Core.Models.ModifierModel);

                int dominionCount = 0;
                int modifierCount = 0;
                for (int i = 0; i < types.Length; i++)
                {
                    Type t = types[i];
                    if (t == null || t.IsAbstract || t.IsInterface || t.IsGenericTypeDefinition) continue;
                    string ns = t.Namespace ?? "";
                    bool inDom = string.Equals(ns, "MegaCrit.Sts2.Core.Models.Dread.Dominions", StringComparison.Ordinal)
                        && dominionBase.IsAssignableFrom(t);
                    bool inMod = string.Equals(ns, "MegaCrit.Sts2.Core.Models.Modifiers", StringComparison.Ordinal)
                        && modifierBase.IsAssignableFrom(t);
                    if (!inDom && !inMod) continue;
                    bool live = contains != null && IsLive(contains, t);
                    if (inDom)
                    {
                        dominionCount++;
                        if (GetDominionByTypeName(t.Name) == null) result.Unclassified.Add("D:" + t.Name);
                    }
                    if (inMod)
                    {
                        modifierCount++;
                        if (GetModifierByTypeName(t.Name) == null) result.Unclassified.Add("M:" + t.Name);
                    }
                    if (!live) result.Missing.Add(t.Name);
                }
                result.LiveDominionCount = dominionCount;
                result.LiveModifierCount = modifierCount;
            }
            catch (Exception ex)
            {
                result.Missing.Add("AUDIT_EXCEPTION:" + ex.GetType().Name + ":" + ex.Message);
            }
            return result;
        }

        private static void Bootstrap(Type db, Assembly asm)
        {
            try
            {
                Type abstractModel = asm.GetType("MegaCrit.Sts2.Core.Models.AbstractModel");
                if (abstractModel == null || db == null) return;
                MethodInfo contains = db.GetMethod("Contains", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (contains != null && IsLive(contains, abstractModel)) return;
                Type[] all = asm.GetTypes();
                var subs = new List<Type>();
                for (int i = 0; i < all.Length; i++)
                    if (all[i] != null && !all[i].IsAbstract && !all[i].IsGenericTypeDefinition
                        && abstractModel.IsAssignableFrom(all[i])) subs.Add(all[i]);
                MethodInfo init = db.GetMethod("Init", BindingFlags.Public | BindingFlags.Static);
                if (init != null) init.Invoke(null, new object[] { subs.ToArray() });
            }
            catch (TargetInvocationException) { /* already bootstrapped by the host */ }
            catch { }
        }

        private static bool IsLive(MethodInfo contains, Type t)
        {
            try { object v = contains.Invoke(null, new object[] { t }); return v is bool && (bool)v; }
            catch { return false; }
        }
    }

    // =====================================================================================
    // Pure tactical evaluators - Godot-free, unit-testable offline
    // =====================================================================================

    /// <summary>One candidate card play used by the deterministic ordering simulators.</summary>
    public sealed class DreadCardPlay
    {
        public string CardId = "";
        public int Cost;
        public int Damage;
        public int Hits = 1;
        public bool IsAttack;
        public bool IsShiv;
        public bool IsBlock;
        public bool IsPoison;
        public bool IsDoom;
        public bool IsOrb;
        public bool IsExhaust;
        public bool IsDiscard;

        public bool IsCheapStripper { get { return Damage <= 4 && Cost == 0; } }
    }

    public sealed class DreadCombatContext
    {
        public RunRuleContext Rules = new RunRuleContext();
        public int EnemySlipperyStacks;
        public int EnemyExplosiveAmount;
        public int EnemyPlating;
        public int EnemyCurrentHp;
        public int Block;
        public int PlayerHp;
        public int TurnNumber = 1;
        public int TurnEndSelfDamage;
        public int EnemyStrength;
        public bool EnemyAttacking = true;
    }

    /// <summary>
    /// VantomDominion / SlipperyPower: each hit into an active Slippery is capped at 1 while
    /// stacks remain. Cheap multi-hit strippers must be played BEFORE a big single-hit Attack.
    /// </summary>
    public static class SlipperyCombatTactics
    {
        public static int CappedDamage(int rawDamage, int stacks)
        {
            if (stacks <= 0) return rawDamage;
            return Math.Min(rawDamage, 1);
        }

        public static double ScorePlay(DreadCardPlay card, int slipperyStacks)
        {
            if (card == null) return 0.0;
            if (slipperyStacks <= 0) return 0.0;
            double score = 0.0;
            // Stripping value = number of stacks this card can remove cheaply.
            int strips = Math.Min(slipperyStacks, Math.Max(1, card.Hits));
            if (card.IsCheapStripper) score += 55.0 + 18.0 * strips;
            else if (card.IsShiv) score += 48.0 + 12.0 * strips;
            else if (card.Hits > 1) score += 20.0 + 8.0 * strips;
            if (card.IsAttack && card.Damage >= 15 && card.Hits == 1 && card.Cost > 0)
                score -= 45.0 + 4.0 * card.Damage;   // firing the heavy into Slippery is a waste
            if (card.Cost == 0 && !card.IsAttack) score += 12.0;
            return score;
        }

        public static int BestFirstPlayIndex(DreadCardPlay[] hand, int slipperyStacks)
        {
            if (hand == null || hand.Length == 0) return -1;
            int best = 0;
            double bestScore = double.NegativeInfinity;
            for (int i = 0; i < hand.Length; i++)
            {
                double s = ScorePlay(hand[i], slipperyStacks);
                if (s > bestScore) { bestScore = s; best = i; }
            }
            return best;
        }
    }

    /// <summary>
    /// WaterfallGiantDominion / ExplosivePower: lethal on an explosive enemy adds the power's
    /// Amount to incoming damage this turn. Never take lethal if the explosion would kill us.
    /// </summary>
    public static class ExplosiveCombatTactics
    {
        public static int RequiredBlock(int explosiveAmount, int currentBlock)
        {
            int need = explosiveAmount - currentBlock;
            return need > 0 ? need : 0;
        }

        public static bool CanSafeLethal(int enemyHp, int incomingDamage, int explosiveAmount, int block, int playerHp)
        {
            if (incomingDamage < enemyHp) return false;   // not lethal
            int need = RequiredBlock(explosiveAmount, block);
            return need == 0 || playerHp > need;
        }

        public static double BlockCardBoost(int explosiveAmount, int block)
        {
            int need = RequiredBlock(explosiveAmount, block);
            if (need <= 0) return 0.0;
            return 18.0 + 6.0 * need;
        }

        /// <summary>Postpone a lethal that we cannot survive; safe lethal is fully accepted.</summary>
        public static double LethalDecisionScore(int enemyHp, int incomingDamage, int explosiveAmount, int block, int playerHp)
        {
            if (incomingDamage < enemyHp) return 0.0;
            return CanSafeLethal(enemyHp, incomingDamage, explosiveAmount, block, playerHp) ? 60.0 : -140.0;
        }
    }

    /// <summary>Ritual / escalating turn-end damage / Str+Dex loss => a faster kill is safer.</summary>
    public static class DreadDpsRace
    {
        public static double UrgencyMultiplier(RunRuleContext rules)
        {
            if (rules == null) return 1.0;
            DreadDominionSpec d = DreadModifierRegistry.GetDominion(rules.DominionToken);
            if (d == null || !d.DpsRace) return 1.0;
            double m = 1.0;
            if (rules.HasDominion("CEREMONIAL_BEAST")) m += 0.20;
            if (rules.HasDominion("INSATIABLE")) m += 0.35;
            if (rules.HasDominion("LAGAVULIN_MATRIARCH")) m += 0.25;
            return m;
        }

        public static int RequiredBlock(DreadCombatContext ctx)
        {
            if (ctx == null) return 0;
            int need = ctx.TurnEndSelfDamage;
            if (ctx.Rules != null && ctx.Rules.HasDominion("INSATIABLE"))
                need += DreadModifierRegistry.GetDominion("INSATIABLE").TurnEndSelfDamage;
            return need > ctx.Block ? need - ctx.Block : 0;
        }

        public static double BurstBonus(RunRuleContext rules)
        {
            return (UrgencyMultiplier(rules) - 1.0) * 80.0;
        }
    }

    /// <summary>KaiserCrab / Plating(7): single chip attacks lose their damage; multi-hit wins.</summary>
    public static class PlatingCombatTactics
    {
        public static int EffectiveDamage(int rawDamage, int hits, int plating)
        {
            if (plating <= 0) return rawDamage * Math.Max(1, hits);
            if (hits <= 0) hits = 1;
            int total = 0;
            for (int i = 0; i < hits; i++)
            {
                int per = rawDamage - plating;
                if (per > 0) total += per;
            }
            return total;
        }

        public static double ScorePlay(DreadCardPlay card, int plating)
        {
            if (card == null || plating <= 0) return 0.0;
            if (card.IsPoison || card.IsDoom || card.IsOrb) return 32.0;
            if (card.IsShiv || card.Hits > 1) return 24.0 + 4.0 * card.Hits;
            if (card.IsAttack && card.Damage <= plating) return -35.0;
            return 0.0;
        }
    }

    /// <summary>Turn-1 Weak/Frail and enemy Strength: defensive margin / mitigation / non-Str scaling.</summary>
    public static class DebuffDominionTactics
    {
        public static double DefensiveOpenerBonus(RunRuleContext rules)
        {
            if (rules == null) return 0.0;
            DreadDominionSpec d = DreadModifierRegistry.GetDominion(rules.DominionToken);
            if (d == null || !d.DefensiveOpener) return 0.0;
            return 22.0 + (rules.HasDominion("QUEEN") ? 8.0 : 0.0);
        }

        public static double MitigationBonus(DreadCardPlay card, RunRuleContext rules)
        {
            if (card == null || rules == null) return 0.0;
            bool weak = rules.HasDominion("KIN") || rules.HasDominion("QUEEN");
            bool str = rules.HasDominion("TEST_SUBJECT") || rules.HasModifier("MURDEROUS");
            double b = 0.0;
            string id = (card.CardId ?? "").ToUpperInvariant();
            if (weak && (id.IndexOf("WEAK") >= 0 || id.IndexOf("PIERCING_WAIL") >= 0 || id.IndexOf("MALAISE") >= 0)) b += 26.0;
            if (str && (id.IndexOf("SHACKLING") >= 0 || id.IndexOf("STRENGTH_DOWN") >= 0)) b += 32.0;
            if ((weak || str) && (id.IndexOf("ARTIFACT") >= 0)) b += 18.0;
            if ((weak || str) && (card.IsPoison || card.IsDoom || card.IsOrb)) b += 14.0;
            return b;
        }
    }

    /// <summary>Aeonglass / SoulFysh: Wither on draw pile and Beckon hand clearing.</summary>
    public static class DrawCleanupTactics
    {
        public static double ScorePlay(DreadCardPlay card, RunRuleContext rules)
        {
            if (card == null || rules == null) return 0.0;
            DreadDominionSpec d = DreadModifierRegistry.GetDominion(rules.DominionToken);
            if (d == null || !d.DrawCleanup) return 0.0;
            double b = 0.0;
            string id = (card.CardId ?? "").ToUpperInvariant();
            if (id.IndexOf("DRAW") >= 0 || id.IndexOf("SCRYE") >= 0) b += 20.0;
            if (card.IsExhaust) b += 14.0;
            if (card.IsDiscard) b += 10.0;
            // Beckon cleans the hand at turn end: avoid over-drawing a hand we cannot keep.
            if (rules.HasDominion("SOULFYSH") && card.Cost > 1) b -= 6.0;
            return b;
        }
    }

    /// <summary>KnowledgeDemon / BeforeHandDraw Amnesia vs Sloth choice scorer (AI-driven only).</summary>
    public static class KnowledgeDemonChoice
    {
        public sealed class DeckProfile
        {
            public double AverageCost = 1.0;
            public int ZeroCostCards;
            public int ShivCards;
            public int ComboCards;
            public int TotalCards;
        }

        public static string Choose(DeckProfile deck)
        {
            if (deck == null) return "AMNESIA";
            // Sloth caps plays per turn: brutal for 0-cost / Shiv / combo spam decks.
            double slothPenalty = deck.ZeroCostCards * 3.0 + deck.ShivCards * 4.0 + deck.ComboCards * 2.0;
            if (deck.TotalCards > 0) slothPenalty /= Math.Max(1.0, deck.TotalCards / 10.0);
            if (deck.AverageCost <= 1.0 || slothPenalty >= 8.0) return "AMNESIA";
            return "SLOTH";
        }

        public static double SlothPenalty(DeckProfile deck)
        {
            if (deck == null) return 0.0;
            return deck.ZeroCostCards * 3.0 + deck.ShivCards * 4.0 + deck.ComboCards * 2.0;
        }
    }

    // =====================================================================================
    // Modifier policies - route / shop / rest / draft / combat
    // =====================================================================================

    public static class DreadModifierPolicy
    {
        public const double MaxHpFloor = 40.0;

        /// <summary>Flight: ignore parent-child edges, unlock every node on the next row.</summary>
        public static bool FlightUnlocksAllNodes(RunRuleContext rules)
        {
            return rules != null && rules.HasModifier("FLIGHT");
        }

        /// <summary>Flight removes the connectivity penalty: the best node on the row wins.</summary>
        public static double FlightUnlockBonus(RunRuleContext rules)
        {
            return FlightUnlocksAllNodes(rules) ? 45.0 : 0.0;
        }

        /// <summary>Hoarder: every pick adds 3 copies, so only versatile high-value cards are drafted.</summary>
        public static double DraftSkipThreshold(RunRuleContext rules, double baseThreshold)
        {
            if (rules != null && rules.HasModifier("HOARDER")) return baseThreshold + 18.0;
            return baseThreshold;
        }

        /// <summary>Hoarder disables shop card-removal entirely.</summary>
        public static bool ShouldAllowMerchantCardRemoval(RunRuleContext rules)
        {
            return rules == null || !rules.HasModifier("HOARDER");
        }

        /// <summary>Midas disables Smith at rest sites.</summary>
        public static bool RestSiteSmithAllowed(RunRuleContext rules)
        {
            return rules == null || !rules.HasModifier("MIDAS");
        }

        /// <summary>Midas doubles gold and therefore raises Shop route value.</summary>
        public static double ShopRouteMultiplier(RunRuleContext rules)
        {
            if (rules != null && rules.HasModifier("MIDAS")) return 2.0;
            return 1.0;
        }

        /// <summary>Midas: when healthy, RestSite is worth much less than a 200%-gold shop.</summary>
        public static double RestSiteRouteMultiplier(RunRuleContext rules, double hpRatio)
        {
            if (rules == null || !rules.HasModifier("MIDAS")) return 1.0;
            return hpRatio >= 0.7 ? 0.35 : 1.0;
        }

        /// <summary>
        /// NightTerrors: heal/mend restores full HP at -5 MaxHP. Only acceptable when truly low
        /// AND the post-cost MaxHp stays above the survival floor.
        /// </summary>
        public static bool NightTerrorsHealAllowed(int hp, int maxHp)
        {
            if (maxHp <= 0) return false;
            double ratio = (double)hp / (double)maxHp;
            return ratio <= 0.45 && (maxHp - 5) >= MaxHpFloor;
        }

        public static bool RestSiteHealAllowed(RunRuleContext rules, int hp, int maxHp)
        {
            if (rules == null || !rules.HasModifier("NIGHT_TERRORS")) return true;
            return NightTerrorsHealAllowed(hp, maxHp);
        }

        /// <summary>Terminal: -1 MaxHP per room and +5 Plating per combat.</summary>
        public static double TerminalRoutePenalty(RunRuleContext rules, int roomsEntered)
        {
            if (rules == null || !rules.HasModifier("TERMINAL")) return 0.0;
            return -2.0 * roomsEntered;
        }

        public static int TerminalCombatPlating(RunRuleContext rules)
        {
            return rules != null && rules.HasModifier("TERMINAL") ? 5 : 0;
        }

        /// <summary>Murderous: +3 Str to everyone => multihit, Strength-down, Weak and T1 Block.</summary>
        public static double MurderousCardBonus(RunRuleContext rules, DreadCardPlay card)
        {
            if (rules == null || !rules.HasModifier("MURDEROUS") || card == null) return 0.0;
            double b = 0.0;
            if (card.Hits > 1) b += 10.0 * (card.Hits - 1);
            if (card.IsBlock) b += 12.0;
            string id = (card.CardId ?? "").ToUpperInvariant();
            if (id.IndexOf("WEAK") >= 0 || id.IndexOf("SHACKLING") >= 0 || id.IndexOf("MALAISE") >= 0) b += 20.0;
            return b;
        }

        public static bool PreferStrengthDownPotion(RunRuleContext rules)
        {
            return rules != null && rules.HasModifier("MURDEROUS");
        }

        /// <summary>BigGameHunter / DeadlyEvents: earlier elite readiness and low-HP '?' avoidance.</summary>
        public static double EliteReadinessBonus(RunRuleContext rules)
        {
            if (rules == null) return 0.0;
            if (rules.HasModifier("BIG_GAME_HUNTER")) return 28.0;
            if (rules.HasModifier("DEADLY_EVENTS")) return 14.0;
            return 0.0;
        }

        public static double DeadlyEventPenalty(RunRuleContext rules, double hpRatio, string pointType)
        {
            if (rules == null || !rules.HasModifier("DEADLY_EVENTS")) return 0.0;
            bool isEvent = pointType != null && pointType.IndexOf("Event", StringComparison.OrdinalIgnoreCase) >= 0;
            if (!isEvent || hpRatio >= 0.7) return 0.0;
            return -120.0 * (0.7 - hpRatio);
        }

        /// <summary>CursedRun: removal / Exhaust / Discard gain draft and combat value.</summary>
        public static double CursedRunCardBonus(RunRuleContext rules, DreadCardPlay card)
        {
            if (rules == null || !rules.HasModifier("CURSED_RUN") || card == null) return 0.0;
            if (card.IsExhaust) return 22.0;
            if (card.IsDiscard) return 16.0;
            string id = (card.CardId ?? "").ToUpperInvariant();
            if (id.IndexOf("REMOVE") >= 0 || id.IndexOf("PURGE") >= 0) return 26.0;
            return 0.0;
        }

        /// <summary>Vintage: normal fights drop Relics, so shop purchase / card-giving events matter.</summary>
        public static double VintageShopBonus(RunRuleContext rules)
        {
            return rules != null && rules.HasModifier("VINTAGE") ? 24.0 : 0.0;
        }

        public static double VintageEventCardBonus(RunRuleContext rules)
        {
            return rules != null && rules.HasModifier("VINTAGE") ? 18.0 : 0.0;
        }

        /// <summary>All 16 active modifiers must be registered with non-blocking draft support.</summary>
        public static bool SupportsNonBlockingDraft(RunRuleContext rules)
        {
            if (rules == null) return true;
            for (int i = 0; i < rules.ModifierTokens.Count; i++)
            {
                DreadModifierSpec spec = DreadModifierRegistry.GetModifier(rules.ModifierTokens[i]);
                if (spec == null || !spec.Playable) continue;
                if (!spec.HasTag("draft_support") && spec.Token != "DRAFT") return false;
            }
            return true;
        }
    }

    /// <summary>Live reflection helpers shared by the score-path integrations. All reads only.</summary>
    public static class DreadLiveBridge
    {
        public static RunRuleContext CurrentRules()
        {
            try
            {
                var rmType = typeof(MegaCrit.Sts2.Core.Runs.RunManager);
                var p = rmType.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                object rm = p != null ? p.GetValue(null, null) : null;
                if (rm == null) return new RunRuleContext();
                var sp = rmType.GetProperty("State", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return RunRuleContext.FromRunState(sp != null ? sp.GetValue(rm, null) : null);
            }
            catch { return new RunRuleContext(); }
        }

        /// <summary>Build a pure card descriptor from a live CardModel using reflection only.</summary>
        public static DreadCardPlay FromCard(object card, int damage, int hits)
        {
            DreadCardPlay p = new DreadCardPlay();
            if (card == null) return p;
            try
            {
                object id = card.GetType().GetProperty("Id", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                string entry = id != null ? id.GetType().Name : "";
                try
                {
                    object idVal = card.GetType().GetProperty("Id", BindingFlags.Public | BindingFlags.Instance).GetValue(card, null);
                    if (idVal != null)
                    {
                        var ep = idVal.GetType().GetProperty("Entry", BindingFlags.Public | BindingFlags.Instance);
                        if (ep != null && ep.GetValue(idVal, null) != null) entry = ep.GetValue(idVal, null).ToString();
                    }
                }
                catch { }
                p.CardId = entry ?? "";
                var cp = card.GetType().GetProperty("Cost", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (cp != null)
                {
                    object cv = cp.GetValue(card, null);
                    if (cv != null) p.Cost = Convert.ToInt32(cv);
                }
                var tp = card.GetType().GetProperty("Type", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                string typeName = tp != null && tp.GetValue(card, null) != null ? tp.GetValue(card, null).ToString() : "";
                p.IsAttack = typeName.IndexOf("Attack", StringComparison.OrdinalIgnoreCase) >= 0;
                var bp = card.GetType().GetProperty("Block", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                p.IsBlock = bp != null;
            }
            catch { }
            p.Damage = damage;
            p.Hits = hits > 0 ? hits : 1;
            string u = (p.CardId ?? "").ToUpperInvariant();
            p.IsShiv = u.IndexOf("SHIV") >= 0;
            p.IsPoison = u.IndexOf("POISON") >= 0;
            p.IsDoom = u.IndexOf("DOOM") >= 0;
            p.IsOrb = u.IndexOf("ORB") >= 0 || u.IndexOf("GLASS") >= 0;
            p.IsExhaust = u.IndexOf("EXHAUST") >= 0;
            p.IsDiscard = u.IndexOf("DISCARD") >= 0;
            return p;
        }

        /// <summary>One-call draft adjustment for the existing draft score path.</summary>
        public static double DraftAdjustment(object card)
        {
            try { return DreadCombatTactics.ScoreDraft(FromCard(card, 0, 1), CurrentRules()); }
            catch { return 0.0; }
        }

        /// <summary>One-call combat adjustment for the existing play-score path.</summary>
        public static double CombatAdjustment(object card, int damage, int hits, int enemySlippery,
            int enemyExplosive, int enemyPlating, int block, int hp, bool lethal)
        {
            try
            {
                DreadCombatContext ctx = new DreadCombatContext();
                ctx.Rules = CurrentRules();
                ctx.EnemySlipperyStacks = enemySlippery;
                ctx.EnemyExplosiveAmount = enemyExplosive;
                ctx.EnemyPlating = enemyPlating;
                ctx.Block = block;
                ctx.PlayerHp = hp;
                double s = DreadCombatTactics.ScorePlay(FromCard(card, damage, hits), ctx);
                if (lethal && enemyExplosive > 0)
                    s += ExplosiveCombatTactics.LethalDecisionScore(1, 1, enemyExplosive, block, hp);
                return s;
            }
            catch { return 0.0; }
        }
    }

    /// <summary>One-call combat adjustment used by BattleTraceRecorder score paths.</summary>
    public static class DreadCombatTactics
    {
        public static double ScorePlay(DreadCardPlay card, DreadCombatContext ctx)
        {
            if (card == null || ctx == null) return 0.0;
            double s = 0.0;
            s += SlipperyCombatTactics.ScorePlay(card, ctx.EnemySlipperyStacks);
            s += ExplosiveCombatTactics.BlockCardBoost(ctx.EnemyExplosiveAmount, ctx.Block);
            s += PlatingCombatTactics.ScorePlay(card, ctx.EnemyPlating);
            s += DebuffDominionTactics.DefensiveOpenerBonus(ctx.Rules);
            s += DebuffDominionTactics.MitigationBonus(card, ctx.Rules);
            s += DrawCleanupTactics.ScorePlay(card, ctx.Rules);
            s += DreadDpsRace.BurstBonus(ctx.Rules);
            s += DreadModifierPolicy.MurderousCardBonus(ctx.Rules, card);
            s += DreadModifierPolicy.CursedRunCardBonus(ctx.Rules, card);
            return s;
        }

        public static double ScoreDraft(DreadCardPlay card, RunRuleContext rules)
        {
            if (card == null || rules == null) return 0.0;
            double s = 0.0;
            if (rules.HasDominion("KAISER_CRAB")) s += PlatingCombatTactics.ScorePlay(card, 7);
            if (rules.HasDominion("KIN") || rules.HasDominion("QUEEN") || rules.HasDominion("TEST_SUBJECT"))
                s += DebuffDominionTactics.MitigationBonus(card, rules);
            if (rules.HasModifier("CURSED_RUN")) s += DreadModifierPolicy.CursedRunCardBonus(rules, card);
            if (rules.HasModifier("MURDEROUS")) s += DreadModifierPolicy.MurderousCardBonus(rules, card);
            if (rules.HasModifier("BIG_GAME_HUNTER") || rules.HasModifier("DEADLY_EVENTS"))
                s += DreadModifierPolicy.EliteReadinessBonus(rules) * 0.25;
            if (rules.HasModifier("VINTAGE")) s += DreadModifierPolicy.VintageShopBonus(rules) * 0.5;
            return s;
        }
    }
}
