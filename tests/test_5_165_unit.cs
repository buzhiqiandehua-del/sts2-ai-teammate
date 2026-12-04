using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;

// ============================================================================
// Directive #5.165 - Acceptance unit suite
//   T1: Act 2/3 starting Ancient room entry (map vote target + EventRoom lock)
//   T2: tiered curse removal priority in DeckSynergyEvaluator.ScoreCardForRemoval
// ============================================================================
public static class Test5165Unit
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

    // ---------------- infrastructure ----------------

    static void Assert(bool cond, string name)
    {
        if (cond) { Passed++; Console.WriteLine("[PASS] " + name); }
        else { Failed++; Console.WriteLine("[FAIL] " + name); }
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

    static void SetModelId(object model, string entry)
    {
        Type t = model.GetType();
        while (t != null)
        {
            FieldInfo f = t.GetField("<Id>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (f != null) { f.SetValue(model, new ModelId("sts2", entry)); return; }
            t = t.BaseType;
        }
    }

    static CardModel MakeCard(Type type, string id, CardType cardType, int cost)
    {
        CardModel card = (CardModel)FormatterServices.GetUninitializedObject(type);
        SetModelId(card, id);
        SetFieldOrProp(card, "<Type>k__BackingField", cardType);
        SetFieldOrProp(card, "<CanonicalEnergyCost>k__BackingField", cost);
        return card;
    }

    static CardModel MakeCurse(string typeName, string id)
    {
        Type t = typeof(CardModel).Assembly.GetType("MegaCrit.Sts2.Core.Models.Cards." + typeName);
        if (t == null) throw new InvalidOperationException("curse type not found: " + typeName);
        return MakeCard(t, id, CardType.Curse, -1);
    }

    static MapCoord MakeCoord(int col, int row)
    {
        object coord = Activator.CreateInstance(typeof(MapCoord));
        SetFieldOrProp(coord, "col", col);
        SetFieldOrProp(coord, "row", row);
        return (MapCoord)coord;
    }

    static MapPoint MakeMapPoint(int col, int row, MapPointType type)
    {
        MapPoint pt = (MapPoint)FormatterServices.GetUninitializedObject(typeof(MapPoint));
        SetFieldOrProp(pt, "coord", MakeCoord(col, row));
        SetFieldOrProp(pt, "<PointType>k__BackingField", type);
        SetFieldOrProp(pt, "<Children>k__BackingField", new HashSet<MapPoint>());
        return pt;
    }

    static void AddChild(MapPoint parent, MapPoint child)
    {
        ICollection<MapPoint> kids = parent.Children as ICollection<MapPoint>;
        if (kids != null) kids.Add(child);
    }

    static double CurseScore(CardModel curse)
    {
        return DeckSynergyEvaluator.ScoreCardForRemoval(curse, null, null, null);
    }

    // ---------------- entry point ----------------

    static int RunTests()
    {
        Console.WriteLine("==================================================");
        Console.WriteLine("=== DIRECTIVE #5.165 ACCEPTANCE UNIT SUITE ===");
        Console.WriteLine("==================================================");

        Test_01_StartingAncientVoteTarget();
        Test_02_NoBlockingOnceAncientCurrent();
        Test_03_NoStartingPointAndNonAncient();
        Test_04_EventRoomMapVoteBlock();
        Test_05_StaleEventStateReset();
        Test_06_CurseTierOrdering();
        Test_07_TierConstants();
        Test_08_EternalNeverRemovable();
        Test_09_GuiltyCombatsSeen();
        Test_10_EnchantmentAndPoolBonusRegression();

        Console.WriteLine("==================================================");
        Console.WriteLine("Directive #5.165 Test Summary: Passed=" + Passed + ", Failed=" + Failed);
        Console.WriteLine("==================================================");
        return Failed == 0 ? 0 : 1;
    }

    // ---------------- T1: starting Ancient room ----------------

    static void Test_01_StartingAncientVoteTarget()
    {
        Console.WriteLine("\n--- Test 01: Act 2/3 (col,0) Ancient start is voted instead of Row 1 ---");

        MapPoint start = MakeMapPoint(2, 0, MapPointType.Ancient);
        MapPoint row1a = MakeMapPoint(1, 1, MapPointType.Monster);
        MapPoint row1b = MakeMapPoint(3, 1, MapPointType.Monster);
        AddChild(start, row1a);
        AddChild(start, row1b);

        Assert(start.PointType == MapPointType.Ancient, "fixture: StartingMapPoint.PointType == Ancient");
        Assert(start.coord.row == 0 && start.coord.col == 2, "fixture: StartingMapPoint coord == (2,0)");
        Assert(start.Children != null && start.Children.Count == 2, "fixture: StartingMapPoint has 2 Row-1 children");

        // rs.CurrentMapPoint == null, rs.CurrentMapCoord == null, nothing visited yet.
        LocalDuoHost.MapVoteTarget target = LocalDuoHost.DecideMapVoteTarget(
            false, false, true, start.PointType == MapPointType.Ancient, false, 0);

        Assert(target == LocalDuoHost.MapVoteTarget.StartingAncient,
            "#5.165 CurrentMapPoint==null + Ancient + unvisited -> StartingAncient (got " + target + ")");
        Assert(target != LocalDuoHost.MapVoteTarget.Children,
            "#5.165 must NOT fall through to StartingMapPoint.Children (Row 1)");

        // The coordinate actually voted is StartingMapPoint.coord, never a Row-1 child.
        int votedCol = start.coord.col;
        int votedRow = start.coord.row;
        Assert(votedRow == 0, "#5.165 voted coord row == 0 (Ancient), got row=" + votedRow + " col=" + votedCol);
        bool anyChildMatches = false;
        foreach (MapPoint child in start.Children)
        {
            if (child.coord.col == votedCol && child.coord.row == votedRow) anyChildMatches = true;
        }
        Assert(!anyChildMatches, "#5.165 voted coord (2,0) is not any Row-1 child coordinate");
    }

    static void Test_02_NoBlockingOnceAncientCurrent()
    {
        Console.WriteLine("\n--- Test 02: Ancient already current / visited -> Row 1 votes stay valid ---");

        MapPoint start = MakeMapPoint(2, 0, MapPointType.Ancient);
        AddChild(start, MakeMapPoint(1, 1, MapPointType.Monster));

        // Once the Ancient room is entered, rs.CurrentMapPoint / CurrentMapCoord are set.
        LocalDuoHost.MapVoteTarget asCurrent = LocalDuoHost.DecideMapVoteTarget(
            true, true, true, true, true, 1);
        Assert(asCurrent == LocalDuoHost.MapVoteTarget.Children,
            "#5.165 StartingMapPoint already CurrentMapPoint -> Children (got " + asCurrent + ")");

        // CurrentMapPoint still null but the coord is already in VisitedMapCoords.
        LocalDuoHost.MapVoteTarget visitedOnly = LocalDuoHost.DecideMapVoteTarget(
            false, false, true, true, true, 1);
        Assert(visitedOnly == LocalDuoHost.MapVoteTarget.Children,
            "#5.165 Ancient coord already visited -> Children, Row 1 voting not blocked (got " + visitedOnly + ")");

        // Any non-empty visited list also means the act start is no longer untouched.
        LocalDuoHost.MapVoteTarget hasVisits = LocalDuoHost.DecideMapVoteTarget(
            false, false, true, true, false, 3);
        Assert(hasVisits == LocalDuoHost.MapVoteTarget.Children,
            "#5.165 non-empty VisitedMapCoords -> Children (got " + hasVisits + ")");

        // Mid-act normal floor: current point present.
        LocalDuoHost.MapVoteTarget midAct = LocalDuoHost.DecideMapVoteTarget(
            true, true, true, true, true, 7);
        Assert(midAct == LocalDuoHost.MapVoteTarget.Children,
            "#5.165 mid-act with CurrentMapPoint -> Children (got " + midAct + ")");
    }

    static void Test_03_NoStartingPointAndNonAncient()
    {
        Console.WriteLine("\n--- Test 03: no starting point / non-Ancient start behave as before ---");

        LocalDuoHost.MapVoteTarget none = LocalDuoHost.DecideMapVoteTarget(
            false, false, false, false, false, 0);
        Assert(none == LocalDuoHost.MapVoteTarget.None, "#5.165 no StartingMapPoint -> None (got " + none + ")");

        LocalDuoHost.MapVoteTarget monsterStart = LocalDuoHost.DecideMapVoteTarget(
            false, false, true, false, false, 0);
        Assert(monsterStart == LocalDuoHost.MapVoteTarget.Children,
            "#5.165 non-Ancient untouched start keeps legacy Children behaviour (got " + monsterStart + ")");
    }

    static void Test_04_EventRoomMapVoteBlock()
    {
        Console.WriteLine("\n--- Test 04: EventRoom map-vote lock ---");

        Assert(!LocalDuoHost.EvaluateEventRoomMapVoteBlock(false, false, false),
            "#5.165 not an EventRoom -> never blocked");
        Assert(LocalDuoHost.EvaluateEventRoomMapVoteBlock(true, false, true),
            "#5.165 EventRoom + event NOT finished -> blocked even with map screen ready");
        Assert(LocalDuoHost.EvaluateEventRoomMapVoteBlock(true, true, false),
            "#5.165 EventRoom + event finished but map screen not ready -> still blocked");
        Assert(!LocalDuoHost.EvaluateEventRoomMapVoteBlock(true, true, true),
            "#5.165 EventRoom + event finished + map ready -> vote allowed (proceed transition)");

        MethodInfo mGate = typeof(LocalDuoHost).GetMethod("CanVoteMapNodeNow",
            BindingFlags.Public | BindingFlags.Static);
        Assert(mGate != null, "#5.165 CanVoteMapNodeNow still exists for the EventRoom lock");
        MethodInfo mVote = typeof(LocalDuoHost).GetMethod("VoteBestMapNode",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert(mVote != null, "#5.165 VoteBestMapNode exists (private static)");
    }

    static void Test_05_StaleEventStateReset()
    {
        Console.WriteLine("\n--- Test 05: stale Act 0/1 event state cleared on act change / room exit ---");

        Assert(LocalDuoHost.ShouldClearStaleEventState(0, 1, true, 5, 5),
            "#5.165 act change 0->1 clears carry-over (DoorsOfLightAndDark must not leak into Act 2)");
        Assert(LocalDuoHost.ShouldClearStaleEventState(0, 0, false, 5, 5),
            "#5.165 non-Event room clears carry-over");
        Assert(!LocalDuoHost.ShouldClearStaleEventState(0, 0, true, 5, 5),
            "#5.165 same act / same event floor keeps live event state");
        Assert(LocalDuoHost.ShouldClearStaleEventState(0, 0, true, 5, 6),
            "#5.165 new event floor inside the same act clears carry-over");

        MethodInfo mSync = typeof(LocalDuoHost).GetMethod("SyncEventCarryOverState",
            BindingFlags.Public | BindingFlags.Static);
        Assert(mSync != null, "#5.165 SyncEventCarryOverState wired for the climb tick");
        bool safe = true;
        try { LocalDuoHost.SyncEventCarryOverState(null); }
        catch (Exception ex) { safe = false; Console.WriteLine("SyncEventCarryOverState(null) threw: " + ex.Message); }
        Assert(safe, "#5.165 SyncEventCarryOverState(null) is a safe no-op");
    }

    // ---------------- T2: tiered curse removal ----------------

    static void Test_06_CurseTierOrdering()
    {
        Console.WriteLine("\n--- Test 06: curse removal tier ordering ---");

        CardModel strike = MakeCard(typeof(MegaCrit.Sts2.Core.Models.Cards.StrikeIronclad), "STRIKE_IRONCLAD", CardType.Attack, 1);
        CardModel defend = MakeCard(typeof(MegaCrit.Sts2.Core.Models.Cards.DefendIronclad), "DEFEND_IRONCLAD", CardType.Skill, 1);

        double strikeScore = DeckSynergyEvaluator.ScoreCardForRemoval(strike, null, null, null);
        double defendScore = DeckSynergyEvaluator.ScoreCardForRemoval(defend, null, null, null);

        double normality = CurseScore(MakeCurse("Normality", "NORMALITY"));
        double regret = CurseScore(MakeCurse("Regret", "REGRET"));
        double doubt = CurseScore(MakeCurse("Doubt", "DOUBT"));
        double shame = CurseScore(MakeCurse("Shame", "SHAME"));
        double decay = CurseScore(MakeCurse("Decay", "DECAY"));
        double debt = CurseScore(MakeCurse("Debt", "DEBT"));
        double poorSleep = CurseScore(MakeCurse("PoorSleep", "POOR_SLEEP"));
        double writhe = CurseScore(MakeCurse("Writhe", "WRITHE"));
        double injury = CurseScore(MakeCurse("Injury", "INJURY"));
        double clumsy = CurseScore(MakeCurse("Clumsy", "CLUMSY"));
        double sporeMind = CurseScore(MakeCurse("SporeMind", "SPORE_MIND"));

        CardModel guiltyFresh = MakeCurse("Guilty", "GUILTY");
        SetFieldOrProp(guiltyFresh, "_combatsSeen", 0);            // rem = 5
        double guilty5 = CurseScore(guiltyFresh);

        CardModel guiltyLate = MakeCurse("Guilty", "GUILTY");
        SetFieldOrProp(guiltyLate, "_combatsSeen", 4);             // rem = 1
        double guilty1 = CurseScore(guiltyLate);

        Console.WriteLine(string.Format(
            "Strike={0:F1} Defend={1:F1} | Normality={2:F1} Regret={3:F1} Doubt={4:F1} Shame={5:F1} Decay={6:F1} Debt={7:F1} PoorSleep={8:F1} Writhe={9:F1} Injury={10:F1} Clumsy={11:F1} SporeMind={12:F1} Guilty5={13:F1} Guilty1={14:F1}",
            strikeScore, defendScore, normality, regret, doubt, shame, decay, debt, poorSleep, writhe, injury, clumsy, sporeMind, guilty5, guilty1));

        Assert(normality < regret, "Normality (-1200) < Regret (-1100)");
        Assert(regret < doubt && regret < shame, "Regret < Doubt and Regret < Shame");
        Assert(doubt == shame, "Doubt == Shame tier (-1050)");
        Assert(decay == debt, "Decay == Debt tier (-1000)");
        Assert(doubt < decay && shame < decay, "Doubt/Shame < Decay/Debt");
        Assert(decay < poorSleep, "Decay/Debt < PoorSleep");
        Assert(poorSleep < writhe, "PoorSleep (-950) < Writhe (-900)");
        Assert(writhe < injury, "Writhe (-900) < Injury (-300)");
        Assert(injury < strikeScore, "Injury (-300) < unenchanted basic Strike - remove curse first");
        Assert(strikeScore < clumsy, "Strike (" + strikeScore.ToString("F1") + ") < Clumsy (" + clumsy.ToString("F1") + ")");
        Assert(strikeScore < sporeMind, "Strike < SporeMind (" + sporeMind.ToString("F1") + ")");
        Assert(clumsy < sporeMind, "Clumsy < SporeMind");
        Assert(sporeMind < guilty5, "SporeMind < Guilty(rem=5)=" + guilty5.ToString("F1"));
        Assert(guilty5 < guilty1, "Guilty(rem=5)=" + guilty5.ToString("F1") + " < Guilty(rem=1)=" + guilty1.ToString("F1"));
        Assert(strikeScore < defendScore, "fixture sanity: plain Strike (<) plain Defend");
        Assert(defendScore < clumsy, "plain Defend (" + defendScore.ToString("F1") + ") < Clumsy - kept over Defend too");
        Assert(guilty1 >= 160.0, "Guilty(rem<=2) >= 160 (almost never spend removal on it), got " + guilty1.ToString("F1"));
        Assert(guilty5 >= 40.0, "Guilty(rem>=3) >= 40 (worse removal target than Strike), got " + guilty5.ToString("F1"));
    }

    static void Test_07_TierConstants()
    {
        Console.WriteLine("\n--- Test 07: tier-1/2 constants are exact, tier-3 is floored above Strike ---");

        Assert(CurseScore(MakeCurse("Normality", "NORMALITY")) == -1200.0, "Normality == -1200.0");
        Assert(CurseScore(MakeCurse("Regret", "REGRET")) == -1100.0, "Regret == -1100.0");
        Assert(CurseScore(MakeCurse("Doubt", "DOUBT")) == -1050.0, "Doubt == -1050.0");
        Assert(CurseScore(MakeCurse("Shame", "SHAME")) == -1050.0, "Shame == -1050.0");
        Assert(CurseScore(MakeCurse("Decay", "DECAY")) == -1000.0, "Decay == -1000.0");
        Assert(CurseScore(MakeCurse("Debt", "DEBT")) == -1000.0, "Debt == -1000.0");
        Assert(CurseScore(MakeCurse("PoorSleep", "POOR_SLEEP")) == -950.0, "PoorSleep == -950.0");
        Assert(CurseScore(MakeCurse("Writhe", "WRITHE")) == -900.0, "Writhe == -900.0");
        Assert(CurseScore(MakeCurse("Injury", "INJURY")) == -300.0, "Injury == -300.0");

        // Unknown harmful curse keeps the Tier-2 default.
        CardModel unknown = MakeCurse("Clumsy", "SOME_UNKNOWN_CURSE");
        Assert(CurseScore(unknown) == -300.0, "unknown curse id -> -300.0 (Tier 2 default)");

        // No more flat -1000 for every curse: the tiering must actually differentiate.
        bool sawDistinct = CurseScore(MakeCurse("Normality", "NORMALITY")) != CurseScore(MakeCurse("Clumsy", "CLUMSY"));
        Assert(sawDistinct, "curse scores are no longer a single flat value");

        Assert(DeckSynergyEvaluator.NormalizeCurseId("SPORE_MIND", "SporeMind") == "SPOREMIND",
            "NormalizeCurseId(SPORE_MIND) == SPOREMIND");
        Assert(DeckSynergyEvaluator.NormalizeCurseId("POOR_SLEEP", "PoorSleep") == "POORSLEEP",
            "NormalizeCurseId(POOR_SLEEP) == POORSLEEP");
        Assert(DeckSynergyEvaluator.NormalizeCurseId(null, "Clumsy") == "CLUMSY",
            "NormalizeCurseId falls back to the type name");

        // Tier 3 must stay strictly above the plain-Strike reference used by the scorer.
        double floor = DeckSynergyEvaluator.PlainBasicStrikeWorstCaseRemovalScore;
        Assert(CurseScore(MakeCurse("Clumsy", "CLUMSY")) > floor, "Clumsy > plain-basic-Strike reference");
        Assert(CurseScore(MakeCurse("SporeMind", "SPORE_MIND")) > floor, "SporeMind > plain-basic-Strike reference");
    }

    static void Test_08_EternalNeverRemovable()
    {
        Console.WriteLine("\n--- Test 08: Eternal defense-in-depth ---");

        Assert(!DeckSynergyEvaluator.HasEternalKeyword(null), "HasEternalKeyword(null) == false");

        CardModel curses = MakeCurse("Normality", "NORMALITY");
        Assert(!DeckSynergyEvaluator.HasEternalKeyword(curses), "plain Normality is not Eternal");
        Assert(CurseScore(curses) == -1200.0, "non-Eternal Normality still scores -1200.0");

        CardModel eternal = MakeCurse("Clumsy", "CLUMSY");
        SetFieldOrProp(eternal, "_keywords", new HashSet<CardKeyword> { CardKeyword.Eternal });
        Assert(DeckSynergyEvaluator.HasEternalKeyword(eternal), "injected CardKeyword.Eternal is detected");
        Assert(CurseScore(eternal) == 9999.0, "Eternal curse returns +9999.0 and can never win a removal comparison");

        CardModel eternalStrike = MakeCard(typeof(MegaCrit.Sts2.Core.Models.Cards.StrikeIronclad), "STRIKE_IRONCLAD", CardType.Attack, 1);
        SetFieldOrProp(eternalStrike, "_keywords", new HashSet<CardKeyword> { CardKeyword.Eternal });
        Assert(DeckSynergyEvaluator.ScoreCardForRemoval(eternalStrike, null, null, null) == 9999.0,
            "Eternal non-curse card is protected the same way");
    }

    static void Test_09_GuiltyCombatsSeen()
    {
        Console.WriteLine("\n--- Test 09: Guilty self-clearing countdown ---");

        CardModel g0 = MakeCurse("Guilty", "GUILTY");
        SetFieldOrProp(g0, "_combatsSeen", 0);
        Assert(DeckSynergyEvaluator.ReadCurseCombatsSeen(g0) == 0, "ReadCurseCombatsSeen reads 0");
        Assert(DeckSynergyEvaluator.ScoreGuiltyCurseForRemoval(g0) == 40.0, "Guilty(0 fights seen, rem=5) == +40.0");

        CardModel g2 = MakeCurse("Guilty", "GUILTY");
        SetFieldOrProp(g2, "_combatsSeen", 2);
        Assert(DeckSynergyEvaluator.ScoreGuiltyCurseForRemoval(g2) == 40.0, "Guilty(rem=3) == +40.0");

        CardModel g3 = MakeCurse("Guilty", "GUILTY");
        SetFieldOrProp(g3, "_combatsSeen", 3);
        Assert(DeckSynergyEvaluator.ScoreGuiltyCurseForRemoval(g3) == 160.0, "Guilty(rem=2) == +160.0");

        CardModel g4 = MakeCurse("Guilty", "GUILTY");
        SetFieldOrProp(g4, "_combatsSeen", 4);
        Assert(DeckSynergyEvaluator.ScoreGuiltyCurseForRemoval(g4) == 160.0, "Guilty(rem=1) == +160.0");

        CardModel g9 = MakeCurse("Guilty", "GUILTY");
        SetFieldOrProp(g9, "_combatsSeen", 9);
        Assert(DeckSynergyEvaluator.ScoreGuiltyCurseForRemoval(g9) == 160.0, "Guilty(rem clamped to 0) == +160.0");

        Assert(DeckSynergyEvaluator.ReadCurseCombatsSeen(null) == 0, "ReadCurseCombatsSeen(null) == 0");
    }

    static void Test_10_EnchantmentAndPoolBonusRegression()
    {
        Console.WriteLine("\n--- Test 10: no regression in enchantment protection / pool utility bonus ---");

        CardModel plain = MakeCard(typeof(MegaCrit.Sts2.Core.Models.Cards.StrikeIronclad), "STRIKE_IRONCLAD", CardType.Attack, 1);
        CardModel upgraded = MakeCard(typeof(MegaCrit.Sts2.Core.Models.Cards.StrikeIronclad), "STRIKE_IRONCLAD", CardType.Attack, 1);
        SetFieldOrProp(upgraded, "_currentUpgradeLevel", 1);

        CardModel enchanted = MakeCard(typeof(MegaCrit.Sts2.Core.Models.Cards.StrikeIronclad), "STRIKE_IRONCLAD", CardType.Attack, 1);
        object sharp = FormatterServices.GetUninitializedObject(
            typeof(MegaCrit.Sts2.Core.Models.Enchantments.Sharp));
        SetFieldOrProp(sharp, "<Amount>k__BackingField", 3);
        SetFieldOrProp(sharp, "<Status>k__BackingField",
            MegaCrit.Sts2.Core.Entities.Enchantments.EnchantmentStatus.Normal);
        SetFieldOrProp(enchanted, "<Enchantment>k__BackingField", sharp);

        double sPlain = DeckSynergyEvaluator.ScoreCardForRemoval(plain, null, null, null);
        double sUpgraded = DeckSynergyEvaluator.ScoreCardForRemoval(upgraded, null, null, null);
        double sEnchanted = DeckSynergyEvaluator.ScoreCardForRemoval(enchanted, null, null, null);
        Console.WriteLine(string.Format("Enchantment protection: plain={0:F1} upgraded={1:F1} enchanted={2:F1}", sPlain, sUpgraded, sEnchanted));
        Assert(sPlain < sUpgraded, "plain Strike < upgraded Strike (upgrades stay protected)");
        Assert(sPlain < sEnchanted, "plain Strike < enchanted Strike (enchantments stay protected)");
        Assert(sEnchanted - sPlain >= 40.0, "enchantment keep margin >= 40.0 preserved");

        // Enchanted curse: a Sharp'd Clumsy must still be identified as the curse for scoring purposes.
        CardModel enchantedCurse = MakeCurse("Clumsy", "CLUMSY");
        SetFieldOrProp(enchantedCurse, "<Enchantment>k__BackingField", sharp);
        Assert(CurseScore(enchantedCurse) == CurseScore(MakeCurse("Clumsy", "CLUMSY")),
            "curse tiering is decided by curse mechanics, not by enchantment value");

        // poolHasTrashOrBasic utility bonus must still lift non-basic keepers.
        CardModel bash = MakeCard(typeof(MegaCrit.Sts2.Core.Models.Cards.Bash), "BASH", CardType.Attack, 2);
        double bashAlone = DeckSynergyEvaluator.ScoreCardForRemoval(bash, null, null, null);
        List<CardModel> pool = new List<CardModel>();
        pool.Add(plain);
        pool.Add(MakeCurse("Clumsy", "CLUMSY"));
        double bashWithPool = DeckSynergyEvaluator.ScoreCardForRemoval(bash, null, null, pool);
        Console.WriteLine(string.Format("Pool utility bonus: bash alone={0:F1}, bash with trash/basic pool={1:F1}", bashAlone, bashWithPool));
        Assert(bashWithPool - bashAlone >= 100.0,
            "poolHasTrashOrBasic utility bonus (+200) still applied to non-basic keepers");
    }
}
