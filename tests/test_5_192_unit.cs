using System;
using System.IO;
using System.Reflection;
using AiTeammate;

// ============================================================================
// Directive #5.192 acceptance suite (C# half - pure policy math, no live combat).
// ============================================================================
public static class Test5192Unit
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
                @"F:\dev\AiTeammate\scratch\bin",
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

        Test1SixMonsters();
        Test2DynamicSkipAndRemoval();
        Console.WriteLine(string.Format("RESULT pass={0} fail={1}", Passed, Failed));
        return Failed == 0 ? 0 : 1;
    }

    static void Assert(bool cond, string name)
    {
        if (cond) { Passed++; Console.WriteLine("[PASS] " + name); }
        else { Failed++; Console.WriteLine("[FAIL] " + name); }
    }

    static void Near(double expect, double actual, string name)
    {
        Assert(Math.Abs(expect - actual) < 0.001, name + " (expect " + expect + ", got " + actual + ")");
    }

    static void Test1SixMonsters()
    {
        // 1. ENTOMANCER - multi-hit scrape is punished, high single-hit / non-Attack is not.
        double scrape = Act2Tactics5_192.HivePollutionPenalty(4, 2, 5.0, 1, true);
        double burst = Act2Tactics5_192.HivePollutionPenalty(1, 2, 22.0, 2, true);
        Assert(scrape < burst && scrape < -40.0, "T1.1 hive: 4x5 scrape penalised far harder than 1x22 burst");
        Assert(Act2Tactics5_192.HivePollutionPenalty(4, 3, 5.0, 1, true) < scrape,
            "T1.2 hive: penalty scales with PERSONAL_HIVE_POWER layers");
        Assert(Act2Tactics5_192.NonAttackOutputBonus("POISON_BOMB", false) > 0.0
            && Act2Tactics5_192.NonAttackOutputBonus("STRIKE", true) == 0.0,
            "T1.3 hive: poison / orb / Doom output pays no Dazed tax");

        // 2. THE_OBSCURA / PARAFRIGHT - only a kill inside the T2+ high-threat window matters.
        Assert(Act2Tactics5_192.IsHighThreatIllusion(3, 20.0, 0), "T2.1 illusion: T3 intent 20 is high threat");
        Assert(Act2Tactics5_192.IsHighThreatIllusion(2, 10.0, 1), "T2.2 illusion: any Strength growth is high threat");
        Assert(!Act2Tactics5_192.IsHighThreatIllusion(1, 20.0, 0), "T2.3 illusion: T1 is not the kill window");
        Assert(Act2Tactics5_192.IllusionKillBonus(true, true, true) > 0.0
            && Act2Tactics5_192.IllusionKillBonus(true, false, true) == 0.0
            && Act2Tactics5_192.IllusionKillBonus(false, true, true) == 0.0,
            "T2.4 illusion: only Parafright killable high-threat earns the bonus");
        Assert(Act2Tactics5_192.LeaderTempoBonus(true, 3) > Act2Tactics5_192.LeaderTempoBonus(false, 3),
            "T2.5 illusion: leader tempo outranks add farming");

        // 3. EXOSKELETON - real per-hit cap + multi-hit preference.
        Near(9.0, Act2Tactics5_192.CappedPerHit(30.0, 9), "T3.1 hard-to-kill clamps 30 -> 9");
        Near(5.0, Act2Tactics5_192.CappedPerHit(5.0, 9), "T3.2 hard-to-kill leaves 5 untouched");
        double nukeBias = Act2Tactics5_192.HardToKillBias(30.0, 1, 9, 2);
        double multiBias = Act2Tactics5_192.HardToKillBias(5.0, 4, 9, 1);
        Assert(nukeBias < 0.0 && multiBias > nukeBias, "T3.3 hard-to-kill: 4x5 outranks a 30 nuke");
        Assert(Act2Tactics5_192.CappedPerHit(30.0, 0) == 30.0, "T3.4 no cap means no clamp");

        // 4. TUNNELER - block first, break stun, then burst on the DIZZY turn.
        double defend = Act2Tactics5_192.TunnelerBias(true, false, false, true, 22.0, 18.0, 0.0, 1, 3, false, false);
        double breakNow = Act2Tactics5_192.TunnelerBias(true, false, true, false, 22.0, 18.0, 20.0, 2, 3, true, true);
        double poke = Act2Tactics5_192.TunnelerBias(true, false, true, false, 22.0, 18.0, 4.0, 2, 3, false, false);
        Assert(defend > 0.0 && breakNow > defend && breakNow > poke,
            "T4.1 burrow: full block break stun outranks defend and hopeless poke");
        Assert(poke < 0.0, "T4.2 burrow: expensive small poke into intact shell is punished");
        Assert(Act2Tactics5_192.TunnelerBias(true, true, true, false, 22.0, 0.0, 14.0, 2, 3, false, false) > 0.0,
            "T4.3 burrow: DIZZY turn is a burst window");
        Assert(Act2Tactics5_192.TunnelerBias(false, false, true, false, 8.0, 0.0, 14.0, 2, 2, false, false)
             > Act2Tactics5_192.TunnelerBias(false, false, true, false, 8.0, 0.0, 14.0, 2, 4, false, false),
            "T4.4 burrow: T2 pre-burrow is the damage race");

        // 5. CHOMPERS_NORMAL - single-target focus.
        double focusKill = Act2Tactics5_192.ChomperFocusBias(2, false, 20.0, 20.0, true);
        double aoeSpread = Act2Tactics5_192.ChomperFocusBias(2, true, 20.0, 20.0, false);
        Assert(focusKill > 0.0 && aoeSpread < 0.0 && focusKill > aoeSpread,
            "T5 chomper: kill-focused single target strictly beats AoE spread");
        Assert(Act2Tactics5_192.ChomperFocusBias(1, false, 20.0, 20.0, true) == 0.0,
            "T5b chomper: focus rule disengages after the first kill");

        // 6. HUNTER_KILLER - steady block-first stance.
        double hkBlock = Act2Tactics5_192.HunterKillerDefenseBias(20.0, 12.0, 0.0, true, false, 0.8);
        double hkSell = Act2Tactics5_192.HunterKillerDefenseBias(20.0, 4.0, 15.0, false, true, 0.4);
        Assert(hkBlock > 0.0 && hkSell < 0.0,
            "T6 hunter-killer: blocking is rewarded, selling HP for damage is punished");
        Assert(Act2Tactics5_192.HunterKillerDefenseBias(20.0, 22.0, 10.0, false, true, 0.8) > 0.0,
            "T6b hunter-killer: grind damage only after the telegraph is covered");
    }

    static void Test2DynamicSkipAndRemoval()
    {
        double t12 = DeckDietPolicy5_192.SkipThreshold(12, 0.0);
        double t16 = DeckDietPolicy5_192.SkipThreshold(16, 0.0);
        double t18 = DeckDietPolicy5_192.SkipThreshold(18, 0.0);
        double t21 = DeckDietPolicy5_192.SkipThreshold(21, 0.0);
        double t25 = DeckDietPolicy5_192.SkipThreshold(25, 0.0);
        Near(20.0, t12, "T7.1 skip: 12-card anchor stays 20");
        Assert(t12 < t16 && t16 < t18 && t18 < t21 && t21 < t25,
            "T7.2 skip: threshold rises monotonically with deck size");
        Assert(Math.Abs(t16 - 46.0) < 0.001 && Math.Abs(t25 - 78.0) < 0.001,
            "T7.3 skip: #5.194 Task2 mid-range anchors 46.0 (16 cards) / 78 (25 cards)");
        double th;
        Assert(!DeckDietPolicy5_192.ShouldSkip(12, 45.0, 0.0, out th)
            && DeckDietPolicy5_192.ShouldSkip(22, 50.0, 0.0, out th)
            && !DeckDietPolicy5_192.ShouldSkip(22, 95.0, 0.0, out th),
            "T7.4 skip: thin deck keeps 45, thick deck drops 50, core 95 survives");

        Assert(DeckDietPolicy5_192.MediocrityPenalty(25, 50.0) < DeckDietPolicy5_192.MediocrityPenalty(16, 50.0),
            "T8.1 mediocrity penalty decays with deck thickness");
        Assert(DeckDietPolicy5_192.MediocrityPenalty(25, 95.0) == 0.0
            && DeckDietPolicy5_192.MediocrityPenalty(12, 50.0) == 0.0,
            "T8.2 cores and thin decks are untouched");

        double curse = DeckDietPolicy5_192.RemovalUrgency(true, false, false, false, 0, 0, 0, 0, "IRONCLAD");
        double redundantStrike = DeckDietPolicy5_192.RemovalUrgency(false, false, true, false, 8, 3, 10, 4, "IRONCLAD");
        double lastStrike = DeckDietPolicy5_192.RemovalUrgency(false, false, true, false, 8, 3, 9, 4, "IRONCLAD");
        double redundantDefend = DeckDietPolicy5_192.RemovalUrgency(false, false, false, true, 3, 8, 10, 12, "IRONCLAD");
        Assert(curse > redundantStrike && redundantStrike > 0.0,
            "T9.1 shop removal: curse > redundant basic Strike");
        Assert(lastStrike == 0.0, "T9.2 shop removal: never strip the last real attackers");
        Assert(redundantDefend > DeckDietPolicy5_192.RemovalUrgency(false, false, false, true, 8, 3, 10, 12, "IRONCLAD"),
            "T9.3 shop removal: remove the over-represented basic side");
        double necroDefend = DeckDietPolicy5_192.RemovalUrgency(false, false, false, true, 3, 8, 10, 12, "NECROBINDER");
        Assert(necroDefend > redundantDefend, "T9.4 shop removal: Necrobinder DEFEND is earlier to cut");
        Assert(DeckDietPolicy5_192.PlanRemovalBoost(22, curse) > DeckDietPolicy5_192.PlanRemovalBoost(22, redundantStrike),
            "T9.5 shop removal: curse gets the larger purchase boost");
        Assert(DeckDietPolicy5_192.NativeRemovalScore(22, redundantStrike) > 58.0,
            "T9.6 shop removal: native loop now clears its 58 gate for basics");
    }
}
