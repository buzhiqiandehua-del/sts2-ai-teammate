using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using AiTeammate;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Afflictions;

// ============================================================================
// Directive #5.174 acceptance suite.
//   T1 - Mend rest-site black-screen regression + Harmony patch wiring.
//   T2 - all 7 AfflictionModel subclasses audited + behaviour checks.
//   T3 - all 78 Ancient / Token / Event cards audited + core behaviour checks.
// ============================================================================
public static class Test5174Unit
{
    static int Passed = 0;
    static int Failed = 0;

    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object s, ResolveEventArgs a)
        {
            string shortName = new AssemblyName(a.Name).Name + ".dll";
            string[] dirs = new string[]
            {
                @"F:\dev\AiTeammate\mod",
                @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate",
                @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
            };
            foreach (string d in dirs)
            {
                string candidate = Path.Combine(d, shortName);
                if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
            }
            return null;
        };
        return RunTests();
    }

    static void Assert(bool cond, string name)
    {
        if (cond) { Passed++; Console.WriteLine("[PASS] " + name); }
        else { Failed++; Console.WriteLine("[FAIL] " + name); }
    }

    static void AssertGt(double a, double b, string name)
    {
        Assert(a > b, string.Format("{0} (left={1:F2} > right={2:F2})", name, a, b));
    }

    static void SetFieldOrProp(object obj, string name, object val)
    {
        if (obj == null) return;
        Type t = obj.GetType();
        while (t != null)
        {
            FieldInfo f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (f != null) { f.SetValue(obj, val); return; }
            PropertyInfo p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (p != null && p.CanWrite) { p.SetValue(obj, val, null); return; }
            t = t.BaseType;
        }
    }

    static Type[] StsTypes()
    {
        try { return typeof(CardModel).Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(x => x != null).ToArray(); }
    }

    static object Uninit(Type t)
    {
        try { return Activator.CreateInstance(t, true); }
        catch { return FormatterServices.GetUninitializedObject(t); }
    }

    static CardModel RealCard(string typeName)
    {
        Type t = StsTypes().FirstOrDefault(x => x.Name == typeName && typeof(CardModel).IsAssignableFrom(x));
        if (t == null) throw new InvalidOperationException("card type not found: " + typeName);
        return (CardModel)Uninit(t);
    }

    static Creature MakeCreature(int hp, int maxHp, int block)
    {
        var c = (Creature)FormatterServices.GetUninitializedObject(typeof(Creature));
        SetFieldOrProp(c, "_currentHp", hp);
        SetFieldOrProp(c, "_maxHp", maxHp);
        SetFieldOrProp(c, "_block", block);
        FieldInfo fAlive = typeof(Creature).GetField("<IsAlive>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (fAlive != null) fAlive.SetValue(c, hp > 0);
        SetFieldOrProp(c, "<Side>k__BackingField", MegaCrit.Sts2.Core.Combat.CombatSide.Player);
        var powers = new List<PowerModel>();
        SetFieldOrProp(c, "<Powers>k__BackingField", powers);
        SetFieldOrProp(c, "_powers", powers);
        return c;
    }

    static Player MakeRunPlayer(int hp, int maxHp)
    {
        var c = MakeCreature(hp, maxHp, 0);
        var p = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        SetFieldOrProp(p, "<NetId>k__BackingField", 2UL);
        SetFieldOrProp(p, "<Creature>k__BackingField", c);
        SetFieldOrProp(c, "<Player>k__BackingField", p);
        var pile = (CardPile)FormatterServices.GetUninitializedObject(typeof(CardPile));
        var cards = new List<CardModel> { RealCard("StrikeIronclad") };
        SetFieldOrProp(pile, "_cards", cards);
        SetFieldOrProp(pile, "<Cards>k__BackingField", cards);
        SetFieldOrProp(p, "_deck", pile);
        SetFieldOrProp(p, "<Deck>k__BackingField", pile);
        return p;
    }

    static string P1Pick(string[] kinds, Player p1, Player p2, double p1Hp, double p2Hp)
    {
        var cands = new List<RestSiteOptionCandidate>();
        for (int i = 0; i < kinds.Length; i++) cands.Add(new RestSiteOptionCandidate(i, kinds[i], true));
        string evalKind;
        int idx = RestSiteDecisionEvaluator.SelectBestIndex(cands, p1, p2, null, p1Hp, p2Hp, 3, 0.0, out evalKind);
        return idx < 0 ? "<none>" : (evalKind == null ? "<none>" : evalKind.ToLowerInvariant());
    }

    static string P2Pick(string[] typeNames, Player actor, Player mate, double actorHp, double mateHp)
    {
        var cands = new List<RestSiteOptionCandidate>();
        for (int i = 0; i < typeNames.Length; i++)
        {
            string sem = FlowCoordinator.GetRestOptionSemanticByName(typeNames[i], null);
            cands.Add(new RestSiteOptionCandidate(i, sem, true));
        }
        string evalKind;
        int idx = RestSiteDecisionEvaluator.SelectBestIndex(cands, actor, mate, null, actorHp, mateHp, 3, 0.0, out evalKind);
        return idx < 0 ? "<none>" : evalKind;
    }

    // ==================================================================
    // T1: Mend regressions
    // ==================================================================
    static void T1_01_BleedingPlayersNeverMendEachOther()
    {
        Player p2 = MakeRunPlayer(33, 70);   // 0.47
        Player p1 = MakeRunPlayer(39, 70);   // 0.56
        double mendP2 = RestSiteDecisionEvaluator.ScoreRestSiteOption("mend", p2, p1, null, 0.47, 0.56, 3, 0.0);
        double mendP1 = RestSiteDecisionEvaluator.ScoreRestSiteOption("mend", p1, p2, null, 0.56, 0.47, 3, 0.0);
        string pickP2 = P2Pick(new[] { "HealRestSiteOption", "SmithRestSiteOption", "MendRestSiteOption" }, p2, p1, 0.47, 0.56);
        string pickP1 = P1Pick(new[] { "Heal", "Smith", "Mend" }, p1, p2, 0.56, 0.47);
        Console.WriteLine("  P2 0.47 / P1 0.56 => mendP2=" + mendP2 + " mendP1=" + mendP1 + " picks=" + pickP2 + "/" + pickP1);
        Assert(mendP2 == -1000.0, "T1.1 P2 at 0.47 HP refuses to mend a 0.56-HP partner");
        Assert(mendP1 == -1000.0, "T1.1 P1 at 0.56 HP refuses to mend a 0.47-HP partner");
        Assert(pickP2 == "heal", "T1.1 low-HP P2 heals itself instead of mending (" + pickP2 + ")");
        Assert(pickP1 == "heal", "T1.1 low-HP P1 heals itself instead of mending (" + pickP1 + ")");
    }

    static void T1_02_HealthyPlayerMayMendCriticalPartner()
    {
        Player p1 = MakeRunPlayer(60, 70);   // 0.857
        Player p2 = MakeRunPlayer(21, 70);   // 0.30
        double mendP1 = RestSiteDecisionEvaluator.ScoreRestSiteOption("mend", p1, p2, null, 0.857, 0.30, 3, 0.0);
        double healP2 = RestSiteDecisionEvaluator.ScoreRestSiteOption("heal", p2, p1, null, 0.30, 0.857, 3, 0.0);
        string pickP1 = P1Pick(new[] { "Heal", "Smith", "Mend" }, p1, p2, 0.857, 0.30);
        Console.WriteLine("  P1 0.857 / P2 0.30 => mend=" + mendP1.ToString("F1") + " healP2=" + healP2.ToString("F1") + " pick=" + pickP1);
        Assert(mendP1 > 0.0, "T1.2 healthy P1 may mend the critical P2");
        Assert(pickP1 == "mend", "T1.2 P1 actually selects mend for the 0.30-HP partner (" + pickP1 + ")");
        Assert(RestSiteDecisionEvaluator.ScoreRestSiteOption("mend", p2, p1, null, 0.30, 0.857, 3, 0.0) == -1000.0,
            "T1.2 the critical P2 can never mend back (no mutual mend)");
    }

    static void T1_03_MendNeverUsedAsLowHpSelfHeal()
    {
        string src = File.ReadAllText(@"F:\dev\AiTeammate\src\AiTeammateMod.cs");
        int at = src.IndexOf("p2-low-hp-safety-override", StringComparison.Ordinal);
        Assert(at > 0, "T1.3 low-HP survival branch located in AiTeammateMod.cs");
        string window = at > 0 ? src.Substring(Math.Max(0, at - 900), Math.Min(1000, src.Length - Math.Max(0, at - 900))) : "";
        Assert(!window.Contains("mendIdx >= 0 && pickAction"), "T1.3 survival branch no longer co-opts mend as a heal");
        Assert(window.Contains("if (preferHeal && hpRatio <= 0.45 && healIdx >= 0"),
            "T1.3 survival branch is heal-only");
        Assert(RestSiteDecisionEvaluator.ScoreRestSiteOption("mend", null, MakeRunPlayer(50, 70), null, 0.44, 0.80, 3, 0.0) == -1000.0,
            "T1.3 even with mendIdx present, a 0.44-HP owner scores mend as forbidden");
    }

    static void T1_04_HarmonyPrefixesAreWired()
    {
        MethodInfo mendOnSelect = typeof(MendRestSiteOption).GetMethod("OnSelect", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        MethodInfo evolveOnSelect = typeof(EvolveRestSiteOption).GetMethod("OnSelect", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        MethodInfo mendPrefix = typeof(MendRestSiteOptionAutoTarget).GetMethod("Prefix", BindingFlags.Public | BindingFlags.Static);
        MethodInfo evolvePrefix = typeof(EvolveRestSiteOptionAi).GetMethod("Prefix", BindingFlags.Public | BindingFlags.Static);
        Console.WriteLine("  mend=" + (mendOnSelect != null) + " mendPrefix=" + (mendPrefix != null)
            + " evolve=" + (evolveOnSelect != null) + " evolvePrefix=" + (evolvePrefix != null));
        Assert(mendOnSelect != null, "T1.4 MendRestSiteOption.OnSelect exists in sts2.dll");
        Assert(evolveOnSelect != null, "T1.4 EvolveRestSiteOption.OnSelect exists in sts2.dll");
        Assert(mendPrefix != null && mendPrefix.GetParameters().Length == 2
            && mendPrefix.GetParameters()[0].ParameterType == typeof(MendRestSiteOption)
            && mendPrefix.GetParameters()[1].ParameterType.IsByRef,
            "T1.4 Mend Harmony Prefix signature (__instance, ref Task<bool>) matches");
        Assert(evolvePrefix != null && evolvePrefix.GetParameters().Length == 2
            && evolvePrefix.GetParameters()[0].ParameterType == typeof(EvolveRestSiteOption),
            "T1.4 Evolve Harmony Prefix signature matches");
        Assert(typeof(RestSiteOptionPatches).GetMethod("Init", BindingFlags.Public | BindingFlags.Static) != null,
            "T1.4 rest-site patch group entry point exists");
        Assert(typeof(RestTargetWatchdog).GetMethod("Tick", BindingFlags.Public | BindingFlags.Static) != null,
            "T1.4 NTargetManager watchdog tick exists");
        // The native Mend body must never be reachable from an AI-driven prefix: it always returns false.
        Assert(typeof(MendRestSiteOptionAutoTarget).GetMethod("ExecuteAsync", BindingFlags.NonPublic | BindingFlags.Static) != null
            && typeof(Task<bool>).IsAssignableFrom(typeof(MendRestSiteOptionAutoTarget)
                .GetMethod("ExecuteAsync", BindingFlags.NonPublic | BindingFlags.Static).ReturnType),
            "T1.4 AI takeover returns Task<bool> without touching the native UI path");
    }

    // ==================================================================
    // T2: afflictions
    // ==================================================================
    static List<string> AllAfflictionNames()
    {
        var result = new List<string>();
        Type baseT = StsTypes().FirstOrDefault(x => x.Name == "AfflictionModel");
        if (baseT == null) return result;
        foreach (Type t in StsTypes())
        {
            if (t == null || !t.IsClass || t.IsAbstract || t.ContainsGenericParameters) continue;
            if (!baseT.IsAssignableFrom(t)) continue;
            if (t.Name.StartsWith("Mock", StringComparison.OrdinalIgnoreCase)) continue;  // test-only fixtures in sts2.dll
            if (!result.Contains(t.Name)) result.Add(t.Name);
        }
        return result;
    }

    static CardModel MakeAfflictedCard(string affTypeName, int amount)
    {
        Type t = StsTypes().FirstOrDefault(x => x.Name == affTypeName && x.Namespace != null && x.Namespace.Contains("Afflictions"));
        if (t == null) throw new InvalidOperationException("affliction not found: " + affTypeName);
        CardModel card = RealCard("StrikeIronclad");
        var aff = (AfflictionModel)FormatterServices.GetUninitializedObject(t);
        SetFieldOrProp(aff, "<Id>k__BackingField", new ModelId("AFFLICTION", affTypeName.ToUpperInvariant()));
        SetFieldOrProp(aff, "<Amount>k__BackingField", amount);
        SetFieldOrProp(aff, "_amount", amount);
        SetFieldOrProp(card, "<Affliction>k__BackingField", aff);
        SetFieldOrProp(card, "_affliction", aff);
        return card;
    }

    static void T2_01_AllSevenAfflictionsAudited()
    {
        List<string> names = AllAfflictionNames();
        int missing = AfflictionSemanticRegistry.FindUnclassified(names);
        Console.WriteLine("  AfflictionModel subclasses in sts2.dll = " + names.Count + " [" + string.Join(",", names.ToArray()) + "]");
        Assert(names.Count == 7, "T2.1 sts2.dll exposes exactly 7 AfflictionModel subclasses, got " + names.Count);
        Assert(missing == 0, "T2.1 FindUnclassified returns 0 (7/7 modelled), got " + missing);
        Assert(AfflictionSemanticRegistry.Count == 7, "T2.1 registry Count == 7");
    }

    static void T2_02_BoundOnePerTurn()
    {
        CardModel card = MakeAfflictedCard("Bound", 1);
        AfflictionTurnState live = AfflictionTurnState.Empty();
        Assert(!AfflictionSemanticRegistry.IsPlayBlocked(card, live), "T2.2 first Bound card is playable");
        AfflictionTurnState after = live.WithSim(1, 0, 1, 0);
        Assert(AfflictionSemanticRegistry.IsPlayBlocked(card, after), "T2.2 second Bound card is blocked in the search tree");
        Assert(!AfflictionSemanticRegistry.IsPlayBlocked(RealCard("StrikeIronclad"), after),
            "T2.2 a clean card is unaffected by the Bound budget");
    }

    static void T2_03_GalvanizedSelfDamageAndSuicideGuard()
    {
        CardModel card = MakeAfflictedCard("Galvanized", 5);
        Assert(AfflictionSemanticRegistry.GetSelfDamageOnPlay(AfflictionSemanticRegistry.Get(card), 5) == 5,
            "T2.3 Galvanized self-damage == Amount");
        AfflictionPlayContext ctx = AfflictionPlayContext.Neutral();
        ctx.SelfHp = 4; ctx.SelfHpRatio = 0.06; ctx.SelfBlock = 0;
        double suicide = AfflictionSemanticRegistry.ScorePlayAdjustment(card, AfflictionTurnState.Empty(), ctx);
        Assert(suicide <= -900.0, "T2.3 lethal self-damage is rejected (" + suicide.ToString("F1") + ")");
        ctx.LethalAvailable = true;
        double lethal = AfflictionSemanticRegistry.ScorePlayAdjustment(card, AfflictionTurnState.Empty(), ctx);
        AssertGt(lethal, suicide, "T2.3 a winning last card waives the suicide guard");
        ctx.LethalAvailable = false; ctx.SelfBlock = 5;
        double blocked = AfflictionSemanticRegistry.ScorePlayAdjustment(card, AfflictionTurnState.Empty(), ctx);
        Assert(blocked > -5.0, "T2.3 Block absorbs Galvanized self-damage");
    }

    static void T2_04_TaintedMultiHitMath()
    {
        Assert(AfflictionSemanticRegistry.PendingTaintedExtraDamage(3, 0, 3) == 9,
            "T2.4 Tainted 3 x 3 powered hits = 9 extra incoming damage");
        Assert(AfflictionSemanticRegistry.PendingTaintedExtraDamage(3, 2, 3) == 15,
            "T2.4 existing TaintedPower stacks are added");
        Assert(AfflictionSemanticRegistry.PendingTaintedExtraDamage(3, 0, 0) == 0,
            "T2.4 enemy that does not attack costs nothing");
        Assert(AfflictionSemanticRegistry.TaintedPlayIsNetLoss(5, 9),
            "T2.4 5 Block for 9 extra damage is a net loss");
        CardModel card = MakeAfflictedCard("Tainted", 3);
        AfflictionPlayContext ctx = AfflictionPlayContext.Neutral();
        ctx.SelfHp = 30; ctx.SelfBlock = 0; ctx.PoweredAttackHits = 3; ctx.IncomingDamage = 20;
        Assert(AfflictionSemanticRegistry.ScorePlayAdjustment(card, AfflictionTurnState.Empty(), ctx) < -10.0,
            "T2.4 AI prices the polluted defensive card as a loss");
        ctx.PoweredAttackHits = 0;
        Assert(AfflictionSemanticRegistry.ScorePlayAdjustment(card, AfflictionTurnState.Empty(), ctx) == 0.0,
            "T2.4 the same card is free when no powered attack is telegraphed");
    }

    static void T2_05_HexedEntangledSmogRinging()
    {
        CardModel hexed = MakeAfflictedCard("Hexed", 1);
        Assert(AfflictionSemanticRegistry.GrantsEthereal(AfflictionSemanticRegistry.Get(hexed)),
            "T2.5 Hexed profile grants Ethereal");
        Assert(AfflictionSemanticRegistry.CardHasEtherealAffliction(hexed),
            "T2.5 CardHasEthereal sees Hexed");

        CardModel tangled = MakeAfflictedCard("Entangled", 2);
        Assert(AfflictionSemanticRegistry.GetEffectiveCostDelta(tangled) == 2,
            "T2.5 Entangled adds Amount to energy cost");

        CardModel skill = RealCard("DefendIronclad");
        AfflictionTurnState st = AfflictionTurnState.Empty();
        Assert(!AfflictionSemanticRegistry.IsPlayBlocked(skill, st, true), "T2.5 SmoggyPower: first Skill is playable");
        st.SkillsPlayedThisTurn = 1;
        Assert(AfflictionSemanticRegistry.IsPlayBlocked(skill, st, true), "T2.5 SmoggyPower: later Skills are blocked");
        Assert(!AfflictionSemanticRegistry.IsPlayBlocked(RealCard("StrikeIronclad"), st, true),
            "T2.5 SmoggyPower does not block Attacks");

        CardModel ringing = MakeAfflictedCard("Ringing", 1);
        Assert(!AfflictionSemanticRegistry.IsPlayBlocked(ringing, AfflictionTurnState.Empty()),
            "T2.5 Ringing: first card is playable");
        Assert(AfflictionSemanticRegistry.IsPlayBlocked(ringing, AfflictionTurnState.Empty().WithSim(1, 0, 0, 1)),
            "T2.5 Ringing: only one card per turn");
        Assert(AfflictionSemanticRegistry.IsPlayBlocked(ringing, AfflictionTurnState.Empty().WithSim(1, 0, 0, 0)),
            "T2.5 RingingPower consumes the turn even for a clean card");
    }

    // ==================================================================
    // T3: special cards
    // ==================================================================
    static List<string[]> AllSpecialCards()
    {
        var rows = new List<string[]>();
        foreach (Type t in StsTypes())
        {
            if (t == null || !t.IsClass || t.IsAbstract || t.ContainsGenericParameters) continue;
            if (!typeof(CardModel).IsAssignableFrom(t)) continue;
            CardModel c;
            try { c = (CardModel)Uninit(t); } catch { continue; }
            if (c == null || c.Id == null) continue;
            CardRarity r;
            try { r = c.Rarity; } catch { continue; }
            string kind = r == CardRarity.Ancient ? "Ancient" : (r == CardRarity.Token ? "Token" : (r == CardRarity.Event ? "Event" : ""));
            if (kind == "") continue;
            rows.Add(new[] { kind, c.Id.Entry, t.Name });
        }
        return rows;
    }

    static void T3_01_All78CardsAudited()
    {
        List<string[]> rows = AllSpecialCards();
        int ancient = rows.Count(r => r[0] == "Ancient");
        int token = rows.Count(r => r[0] == "Token");
        int ev = rows.Count(r => r[0] == "Event");
        var names = rows.Select(r => r[1]).Concat(rows.Select(r => r[2])).ToList();
        int missing = SpecialCardSemanticRegistry.FindUnclassifiedCardEntries(names);
        Console.WriteLine("  special cards = " + rows.Count + " (Ancient=" + ancient + " Token=" + token + " Event=" + ev + ") missing=" + missing);
        Assert(ancient == 21, "T3.1 21 Ancient cards in sts2.dll, got " + ancient);
        Assert(token == 34, "T3.1 34 Token cards in sts2.dll, got " + token);
        Assert(ev == 23, "T3.1 23 Event cards in sts2.dll, got " + ev);
        Assert(rows.Count == 78, "T3.1 78 special cards total, got " + rows.Count);
        Assert(missing == 0, "T3.1 FindUnclassifiedCardEntries == 0 (78/78), got " + missing);
        Assert(SpecialCardSemanticRegistry.Count == 78, "T3.1 registry Count == 78");
    }

    static void T3_02_JudgementExecuteWindow()
    {
        SpecialCardProfile p = SpecialCardSemanticRegistry.GetById("JUDGEMENT");
        SpecialCardPlayContext ctx = SpecialCardPlayContext.Neutral();
        ctx.TargetHp = 30; ctx.TargetEffectiveHp = 30 + 4;
        Assert(SpecialCardSemanticRegistry.ScorePlay(p, null, ctx) >= 400.0,
            "T3.2 JUDGEMENT executes CurrentHp <= 30 even through Block");
        ctx.TargetHp = 31;
        Assert(SpecialCardSemanticRegistry.ScorePlay(p, null, ctx) < 0.0,
            "T3.2 JUDGEMENT is never wasted on a target above the threshold");
        ctx.TargetHp = 40;
        Assert(SpecialCardSemanticRegistry.ScorePlay(p, null, ctx) < 0.0,
            "T3.2 upgraded threshold is not assumed for the unupgraded card");
    }

    static void T3_03_BrightestFlameAndGrimoire()
    {
        SpecialCardProfile flame = SpecialCardSemanticRegistry.GetById("BRIGHTEST_FLAME");
        SpecialCardProfile grimoire = SpecialCardSemanticRegistry.GetById("FORBIDDEN_GRIMOIRE");
        SpecialCardPlayContext ctx = SpecialCardPlayContext.Neutral();
        ctx.MaxHp = 70; ctx.SelfHp = 55; ctx.SelfHpRatio = 55.0 / 70.0;
        Assert(SpecialCardSemanticRegistry.ScorePlay(flame, null, ctx) <= SpecialCardSemanticRegistry.NotPlayable,
            "T3.3 BRIGHTEST_FLAME is refused in a winnable fight (-2 MaxHp)");
        ctx.LethalAvailable = true;
        AssertGt(SpecialCardSemanticRegistry.ScorePlay(flame, null, ctx), 100.0,
            "T3.3 BRIGHTEST_FLAME is allowed for a lethal turn");

        ctx = SpecialCardPlayContext.Neutral();
        ctx.IncomingDamage = 0;
        AssertGt(SpecialCardSemanticRegistry.ScorePlay(grimoire, null, ctx), 150.0,
            "T3.3 FORBIDDEN_GRIMOIRE is opened on a safe turn");
        ctx.IncomingDamage = 80; ctx.SelfHp = 40;
        Assert(SpecialCardSemanticRegistry.ScorePlay(grimoire, null, ctx) <= SpecialCardSemanticRegistry.NotPlayable,
            "T3.3 FORBIDDEN_GRIMOIRE never kills the owner to open a Power");
    }

    static void T3_04_WhistleStunAndSetupOrdering()
    {
        SpecialCardProfile whistle = SpecialCardSemanticRegistry.GetById("WHISTLE");
        SpecialCardPlayContext ctx = SpecialCardPlayContext.Neutral();
        ctx.TargetEffectiveHp = 80; ctx.TargetIncomingDamage = 0;
        double quiet = SpecialCardSemanticRegistry.ScorePlay(whistle, null, ctx);
        ctx.TargetIncomingDamage = 45;
        double loud = SpecialCardSemanticRegistry.ScorePlay(whistle, null, ctx);
        AssertGt(loud, quiet, "T3.4 WHISTLE prioritises the enemy with the biggest telegraphed attack");

        AssertGt(SpecialCardSemanticRegistry.GetSequencePriority(SpecialCardSemanticRegistry.GetById("APOTHEOSIS"), ctx),
            SpecialCardSemanticRegistry.GetSequencePriority(SpecialCardSemanticRegistry.GetById("BREAK"), ctx),
            "T3.4 APOTHEOSIS is ordered before an attack enhancer");
        AssertGt(SpecialCardSemanticRegistry.GetSequencePriority(SpecialCardSemanticRegistry.GetById("FEEDING_FRENZY"), ctx),
            SpecialCardSemanticRegistry.GetSequencePriority(SpecialCardSemanticRegistry.GetById("THE_FOOL"), ctx),
            "T3.4 FEEDING_FRENZY precedes the random-play Fool");
    }

    static void T3_05_ClashAndEntrenchGates()
    {
        SpecialCardProfile clash = SpecialCardSemanticRegistry.GetById("CLASH");
        SpecialCardProfile entrench = SpecialCardSemanticRegistry.GetById("ENTRENCH");
        SpecialCardPlayContext ctx = SpecialCardPlayContext.Neutral();
        ctx.HandAllAttacks = false; ctx.HandAttackCount = 2; ctx.HandNonAttackCount = 1;
        Assert(!SpecialCardSemanticRegistry.PassesStaticPlayabilityGate(clash, ctx),
            "T3.5 CLASH is blocked while a non-Attack is in hand");
        ctx.HandAllAttacks = true; ctx.HandNonAttackCount = 0;
        Assert(SpecialCardSemanticRegistry.PassesStaticPlayabilityGate(clash, ctx),
            "T3.5 CLASH unlocks once non-Attacks are gone");

        ctx = SpecialCardPlayContext.Neutral();
        ctx.Block = 0;
        Assert(!SpecialCardSemanticRegistry.PassesStaticPlayabilityGate(entrench, ctx),
            "T3.5 ENTRENCH never doubles zero Block");
        ctx.Block = 20;
        Assert(SpecialCardSemanticRegistry.PassesStaticPlayabilityGate(entrench, ctx),
            "T3.5 ENTRENCH is playable after a Block card");
        Assert(SpecialCardSemanticRegistry.GetSequencePriority(entrench, ctx) < 0.0,
            "T3.5 ENTRENCH is ordered AFTER the Block cards it doubles");
    }

    static void T3_06_EnergyCardsAreNotWasted()
    {
        SpecialCardProfile lum = SpecialCardSemanticRegistry.GetById("LUMINESCE");
        SpecialCardProfile fuel = SpecialCardSemanticRegistry.GetById("FUEL");
        SpecialCardProfile enlightenment = SpecialCardSemanticRegistry.GetById("ENLIGHTENMENT");
        SpecialCardPlayContext ctx = SpecialCardPlayContext.Neutral();
        ctx.Energy = 3; ctx.HandCostNeed = 2;
        Assert(SpecialCardSemanticRegistry.ScorePlay(lum, null, ctx) <= SpecialCardSemanticRegistry.NotPlayable,
            "T3.6 LUMINESCE is retained when the hand needs no energy");
        Assert(SpecialCardSemanticRegistry.ScorePlay(fuel, null, ctx) <= SpecialCardSemanticRegistry.NotPlayable,
            "T3.6 FUEL is not cashed in when the hand needs no energy");
        ctx.Energy = 1;
        AssertGt(SpecialCardSemanticRegistry.ScorePlay(lum, null, ctx), 0.0,
            "T3.6 LUMINESCE is cashed in when it unlocks another card");
        ctx = SpecialCardPlayContext.Neutral();
        ctx.HandHighestCost = 1;
        Assert(!SpecialCardSemanticRegistry.PassesStaticPlayabilityGate(enlightenment, ctx),
            "T3.6 ENLIGHTENMENT is not played without a >=2 cost card");
        ctx.HandHighestCost = 3;
        Assert(SpecialCardSemanticRegistry.PassesStaticPlayabilityGate(enlightenment, ctx),
            "T3.6 ENLIGHTENMENT is top priority when expensive cards are in hand");
    }

    static void T3_07_DynamicNumbers()
    {
        CardModel tower = RealCard("TheTower");
        int towerDamage = SpecialCardSemanticRegistry.ReadIntVar(tower, "CalculatedDamage", -1);
        Console.WriteLine("  THE_TOWER CalculatedDamage = " + towerDamage);
        Assert(towerDamage >= 0, "T3.7 THE_TOWER reads its live CalculatedDamage dynamic var");
        SpecialCardPlayContext ctx = SpecialCardPlayContext.Neutral();
        ctx.Floor = 10;
        AssertGt(SpecialCardSemanticRegistry.ScorePlay(SpecialCardSemanticRegistry.GetById("THE_TOWER"), tower, ctx), 20.0,
            "T3.7 THE_TOWER is not scored as a zero-damage card");

        CardModel shot = RealCard("TheShot");
        Assert(SpecialCardSemanticRegistry.ReadIntVar(shot, "CalculatedDamage", -1) >= 0,
            "T3.7 THE_SHOT reads CalculatedDamage (10 x exhausted-by-Florescence)");
        SpecialCardPlayContext shotCtx = SpecialCardPlayContext.Neutral();
        shotCtx.TargetHp = 60; shotCtx.TargetEffectiveHp = 60;
        Assert(SpecialCardSemanticRegistry.ScorePlay(SpecialCardSemanticRegistry.GetById("THE_SHOT"), shot, shotCtx)
            <= SpecialCardSemanticRegistry.NotPlayable,
            "T3.7 THE_SHOT refuses to spend 1 energy on a zero-damage arrow");
        shotCtx.CardsExhausted = 3;
        AssertGt(SpecialCardSemanticRegistry.ScorePlay(SpecialCardSemanticRegistry.GetById("THE_SHOT"), shot, shotCtx), 40.0,
            "T3.7 THE_SHOT scales with CardsExhaustedByFlorescence");

        Assert(!SpecialCardSemanticRegistry.PassesStaticPlayabilityGate(SpecialCardSemanticRegistry.GetById("STACK"),
            SpecialCardPlayContext.Neutral()), "T3.7 STACK is refused with an empty discard pile");
        SpecialCardPlayContext stackCtx = SpecialCardPlayContext.Neutral();
        stackCtx.DiscardCount = 5;
        Assert(SpecialCardSemanticRegistry.PassesStaticPlayabilityGate(SpecialCardSemanticRegistry.GetById("STACK"), stackCtx),
            "T3.7 STACK uses DiscardPile.Count as CalculatedBlock");

        Assert(!SpecialCardSemanticRegistry.PassesStaticPlayabilityGate(
                SpecialCardSemanticRegistry.GetById("QUADCAST"), SpecialCardPlayContext.Neutral()),
            "T3.7 QUADCAST without orbs does not pretend to be free value");
    }

    static void T3_08_MadScienceRiders()
    {
        CardModel mad = RealCard("MadScience");
        PropertyInfo riderProp = mad.GetType().GetProperty("TinkerTimeRider", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        PropertyInfo typeProp = mad.GetType().GetProperty("TinkerTimeType", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        Console.WriteLine("  MAD_SCIENCE rider property = " + (riderProp == null ? "<missing>" : riderProp.PropertyType.Name)
            + " type property = " + (typeProp == null ? "<missing>" : typeProp.PropertyType.Name));
        Assert(riderProp != null && typeProp != null, "T3.8 MAD_SCIENCE exposes runtime TinkerTimeRider/Type");
        SpecialCardPlayContext ctx = SpecialCardPlayContext.Neutral();
        ctx.LethalAvailable = false;
        SetFieldOrProp(mad, "_tinkerTimeRider", Enum.Parse(riderProp.PropertyType, "Violence"));
        SetFieldOrProp(mad, "_tinkerTimeType", Enum.Parse(typeProp.PropertyType, "Attack"));
        string rider1 = SpecialCardSemanticRegistry.ReadEnumName(mad, "TinkerTimeRider");
        double violence = SpecialCardSemanticRegistry.ScorePlay(SpecialCardSemanticRegistry.GetById("MAD_SCIENCE"), mad, ctx);
        SetFieldOrProp(mad, "_tinkerTimeRider", Enum.Parse(riderProp.PropertyType, "Wisdom"));
        string rider2 = SpecialCardSemanticRegistry.ReadEnumName(mad, "TinkerTimeRider");
        double wisdom = SpecialCardSemanticRegistry.ScorePlay(SpecialCardSemanticRegistry.GetById("MAD_SCIENCE"), mad, ctx);
        Console.WriteLine("  MAD_SCIENCE riders " + rider1 + " score=" + violence.ToString("F1")
            + " / " + rider2 + " score=" + wisdom.ToString("F1"));
        Assert(rider1 == "Violence" && rider2 == "Wisdom", "T3.8 rider is read from the live card instance");
        Assert(Math.Abs(violence - wisdom) > 0.5, "T3.8 different Riders are valued differently");
    }

    // ==================================================================
    public static int RunTests()
    {
        Console.WriteLine("=====================================================");
        Console.WriteLine("=== DIRECTIVE #5.174 ACCEPTANCE UNIT SUITE ===");
        Console.WriteLine("=====================================================");

        T1_01_BleedingPlayersNeverMendEachOther();
        T1_02_HealthyPlayerMayMendCriticalPartner();
        T1_03_MendNeverUsedAsLowHpSelfHeal();
        T1_04_HarmonyPrefixesAreWired();

        T2_01_AllSevenAfflictionsAudited();
        T2_02_BoundOnePerTurn();
        T2_03_GalvanizedSelfDamageAndSuicideGuard();
        T2_04_TaintedMultiHitMath();
        T2_05_HexedEntangledSmogRinging();

        T3_01_All78CardsAudited();
        T3_02_JudgementExecuteWindow();
        T3_03_BrightestFlameAndGrimoire();
        T3_04_WhistleStunAndSetupOrdering();
        T3_05_ClashAndEntrenchGates();
        T3_06_EnergyCardsAreNotWasted();
        T3_07_DynamicNumbers();
        T3_08_MadScienceRiders();

        Console.WriteLine("=====================================================");
        Console.WriteLine("Directive #5.174 Test Summary: Passed=" + Passed + ", Failed=" + Failed);
        Console.WriteLine("=====================================================");
        return Failed == 0 ? 0 : 1;
    }
}
