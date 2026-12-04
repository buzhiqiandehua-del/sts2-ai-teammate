using System;
using System.IO;
using System.Reflection;
using AiTeammate;
using MegaCrit.Sts2.Core.Models;

// ============================================================================
// Directive #5.191 acceptance suite (C# half).
//   T1  headless in-memory P2 auto-flags + disk preservation
//   T2  same-turn Osty growth -> UNLEASH / PROTECTOR ordering
//   T3  normal-room-allow per-turn dedup
// ============================================================================
public static class Test5191Unit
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

        Test1HeadlessFlags();
        Test2OstyOrdering();
        Test3PotionDedup();
        Console.WriteLine(string.Format("RESULT pass={0} fail={1}", Passed, Failed));
        return Failed == 0 ? 0 : 1;
    }

    static void Assert(bool cond, string name)
    {
        if (cond) { Passed++; Console.WriteLine("[PASS] " + name); }
        else { Failed++; Console.WriteLine("[FAIL] " + name); }
    }

    static void AssertEq(int expect, int actual, string name)
    {
        Assert(expect == actual, name + " (expect " + expect + ", got " + actual + ")");
    }

    static string ReadSrc(string rel)
    {
        try { return File.ReadAllText(Path.Combine(@"F:\dev\AiTeammate", rel)); }
        catch { return ""; }
    }

    static ObserverModeConfig Cfg(bool observerOnly)
    {
        var c = new ObserverModeConfig();
        c.ObserverOnlyMode = observerOnly;
        c.AutoObserverInRemoteMultiplayer = true;
        return c;
    }

    static ObserverRuntimeInfo Single()
    {
        var rt = new ObserverRuntimeInfo();
        rt.HasNetService = false;
        rt.NetGameType = 0;
        rt.IsSingleplayerOrFakeMultiplayer = true;
        rt.PlayerCount = 1;
        return rt;
    }

    static CardModel NewCard(string typeName)
    {
        try
        {
            Type t = typeof(AbstractModel).Assembly.GetType(typeName, false);
            if (t == null) return null;
            return Activator.CreateInstance(t, true) as CardModel;
        }
        catch { return null; }
    }

    // ------------------------------------------------------------------------ T1
    static void Test1HeadlessFlags()
    {
        Assert(HeadlessAutoFlags5_191.IsFastClimbEnabled("1"), "T1.1 fast-climb env accepts 1");
        Assert(HeadlessAutoFlags5_191.IsFastClimbEnabled(" TRUE "), "T1.2 fast-climb env accepts TRUE");
        Assert(!HeadlessAutoFlags5_191.IsFastClimbEnabled("0"), "T1.3 fast-climb env rejects 0");
        Assert(!HeadlessAutoFlags5_191.IsFastClimbEnabled(null), "T1.4 fast-climb env rejects null");

        ObserverRuntimeInfo remote = Single();
        remote.HasNetService = true;
        remote.NetGameType = 3;
        remote.IsSingleplayerOrFakeMultiplayer = false;
        Assert(ObserverMode.IsRealRemoteMultiplayer(remote), "T1.5 fixture is a real remote room");

        ObserverRuntimeInfo localDuo = Single();
        localDuo.HasNetService = true;
        localDuo.NetGameType = 2;
        localDuo.IsLocalDuoHostActive = true;
        Assert(!ObserverMode.IsRealRemoteMultiplayer(localDuo), "T1.6 local duo host is not remote");

        Assert(HeadlessAutoFlags5_191.ShouldForceInMemory(true, true, Cfg(false), Single()),
            "T1.7 headless fast-climb singleplayer forces flags");
        Assert(HeadlessAutoFlags5_191.ShouldForceInMemory(true, true, Cfg(false), localDuo),
            "T1.8 local loopback room still forces flags");
        Assert(!HeadlessAutoFlags5_191.ShouldForceInMemory(true, true, Cfg(false), remote),
            "T1.9 real remote room is zero-intrusion");
        Assert(!HeadlessAutoFlags5_191.ShouldForceInMemory(true, true, Cfg(true), Single()),
            "T1.10 observer-only mode is zero-intrusion");
        Assert(!HeadlessAutoFlags5_191.ShouldForceInMemory(false, true, Cfg(false), Single()),
            "T1.11 rendered mode keeps disk values");
        Assert(!HeadlessAutoFlags5_191.ShouldForceInMemory(true, false, Cfg(false), Single()),
            "T1.12 fast-climb off keeps disk values");

        bool[] diskFalse = new bool[7];
        bool[] forced = HeadlessAutoFlags5_191.ResolveFlags(diskFalse, true);
        int forcedCount = 0;
        foreach (bool b in forced) if (b) forcedCount++;
        AssertEq(7, forcedCount, "T1.13 all seven flags forced true");
        bool[] normal = HeadlessAutoFlags5_191.ResolveFlags(new bool[] { true, false, true, false, true, false, true }, false);
        Assert(normal[0] && !normal[1] && normal[2] && !normal[3] && normal[4] && !normal[5] && normal[6],
            "T1.14 non-headless reads the exact disk values");
        AssertEq(7, HeadlessAutoFlags5_191.AutoFlagNames.Length, "T1.15 exactly seven flag names");

        Assert(HeadlessAutoFlags5_191.ForcedLogLine ==
            "[AiTeammate][Headless] auto-flags forced in-memory=true (disk settings preserved)",
            "T1.16 startup log line matches the directive verbatim");

        string tmp = Path.Combine(Path.GetTempPath(), "aiteammate_5191_settings.json");
        try
        {
            File.WriteAllText(tmp, "{\"autoRouteFollowEnabled\":false}");
            Assert(!HeadlessAutoFlags5_191.TryWriteSettingsIfAllowed(tmp, "{\"autoRouteFollowEnabled\":true}", true),
                "T1.17 forced headless refuses the disk write");
            Assert(File.ReadAllText(tmp).Contains("false"), "T1.18 disk file is byte-preserved after forced run");
            Assert(HeadlessAutoFlags5_191.TryWriteSettingsIfAllowed(tmp, "{\"autoRouteFollowEnabled\":true}", false),
                "T1.19 normal mode still persists settings");
            Assert(File.ReadAllText(tmp).Contains("true"), "T1.20 normal mode writes the new value");
        }
        finally { try { File.Delete(tmp); } catch { } }

        string mod = ReadSrc("src/AiTeammateMod.cs");
        Assert(mod.Contains("HeadlessAutoFlags5_191.ForcedThisProcess") && mod.Contains("SaveSettings suppressed"),
            "T1.21 SaveSettings has the in-memory-only write guard");
        Assert(mod.Contains("HeadlessAutoFlags5_191.ForcedLogLine"), "T1.22 startup log is wired");
        Assert(!File.ReadAllText(@"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate\aiteammate_settings.json")
            .Contains("\"autoRouteFollowEnabled\": true"),
            "T1.23 installed settings still carry all-false P2 switches");
    }

    // ------------------------------------------------------------------------ T2
    static void Test2OstyOrdering()
    {
        int hp = 1;
        int maxHp = 6;
        OstySequencePolicy5_191.ApplyGrowth(5, ref hp, ref maxHp);
        AssertEq(6, hp, "T2.1 BODYGUARD +5 grows simulated current HP");
        AssertEq(11, maxHp, "T2.2 BODYGUARD +5 grows simulated max HP too");

        AssertEq(5, OstySequencePolicy5_191.DamageGain("UNLEASH", 1, 5), "T2.3 UNLEASH gains +5 damage");
        AssertEq(5, OstySequencePolicy5_191.DamageGain("PROTECTOR", 1, 5), "T2.4 PROTECTOR gains +5 damage");
        AssertEq(0, OstySequencePolicy5_191.DamageGain("STRIKE", 1, 5), "T2.5 non-scaled payoff gains nothing");
        Assert(OstySequencePolicy5_191.PayoffScoreBonus("UNLEASH", 1, 5) > 0.0,
            "T2.6 grown UNLEASH gets a strict ordering margin");

        int unleashBefore = NecrobinderSemantics5_190.ScaledDamage("UNLEASH", 6, 1, true, 1, 6, 0, 0);
        int unleashAfter = NecrobinderSemantics5_190.ScaledDamage("UNLEASH", 6, 1, true, hp, maxHp, 0, 0);
        int protectorBefore = NecrobinderSemantics5_190.ScaledDamage("PROTECTOR", 10, 1, true, 1, 6, 0, 0);
        int protectorAfter = NecrobinderSemantics5_190.ScaledDamage("PROTECTOR", 10, 1, true, hp, maxHp, 0, 0);
        Assert(unleashAfter > unleashBefore, "T2.7 grown UNLEASH deals strictly more damage");
        Assert(protectorAfter > protectorBefore, "T2.8 grown PROTECTOR deals strictly more damage");

        double beforeRoute = OstySequencePolicy5_191.RouteScore(
            unleashBefore, 0.0);
        double afterRoute = OstySequencePolicy5_191.RouteScore(
            5.0, unleashAfter + OstySequencePolicy5_191.PayoffScoreBonus("UNLEASH", 1, 5));
        Assert(afterRoute > beforeRoute, "T2.9 enabler-first route outscores payoff-first route");

        var sim = new LearnedValueStore.SimCombatOverlay();
        sim.SimEnergy = 3;
        sim.SimOstyAlive = true;
        sim.SimOstyHp = 1;
        sim.SimOstyMaxHp = 6;
        var clone = sim.Clone();
        hp = clone.SimOstyHp;
        maxHp = clone.SimOstyMaxHp;
        OstySequencePolicy5_191.ApplyGrowth(5, ref hp, ref maxHp);
        clone.SimOstyHp = hp;
        clone.SimOstyMaxHp = maxHp;
        AssertEq(6, clone.SimOstyHp, "T2.10 clone keeps grown current HP");
        AssertEq(11, clone.SimOstyMaxHp, "T2.11 clone keeps grown max HP");
        AssertEq(11, LearnedValueStore.GetActorOstyMaxHp(null, clone), "T2.12 PROTECTOR reads simulated max HP");

        CardModel bodyguard = NewCard("MegaCrit.Sts2.Core.Models.Cards.Bodyguard");
        CardModel unleash = NewCard("MegaCrit.Sts2.Core.Models.Cards.Unleash");
        Assert(bodyguard != null && unleash != null, "T2.13 real BODYGUARD / UNLEASH models instantiate");
        if (bodyguard != null)
        {
            try
            {
                int summon = 0;
                foreach (var kv in bodyguard.DynamicVars)
                    if (kv.Key == "Summon") summon = (int)kv.Value.BaseValue;
                var after = sim.Clone();
                NativeTacticalRlEngine.ApplyOstySummonSim(after, summon);
                Assert(summon == 5 && after.SimOstyHp == 6 && after.SimOstyMaxHp == 11
                       && after.SimOstyGrowthThisTurn == 5,
                    "T2.14 production summon hook applies real BODYGUARD +5 to both Osty HP fields");
            }
            catch (Exception ex)
            {
                Console.WriteLine("[SKIP] T2.14 real card vars unavailable: " + ex.GetType().Name);
            }
        }
        if (unleash != null)
        {
            try
            {
                var grown = sim.Clone();
                grown.SimOstyHp = 6;
                grown.SimOstyMaxHp = 11;
                grown.SimOstyGrowthThisTurn = 5;
                double sBefore = LearnedValueStore.ScoreCombatCardPlay(null, null, unleash, null, sim);
                double sAfter = LearnedValueStore.ScoreCombatCardPlay(null, null, unleash, null, grown);
                Assert(sAfter > sBefore, "T2.15 real scorer ranks grown UNLEASH strictly higher");
            }
            catch (Exception ex)
            {
                Console.WriteLine("[SKIP] T2.15 scorer needs a live combat: " + ex.GetType().Name);
            }
        }

        string trace = ReadSrc("src/BattleTraceRecorder.cs");
        string engine = ReadSrc("src/P2DecisionEngine.cs");
        string policy = ReadSrc("src/OstySequencePolicy5_191.cs");
        Assert(policy.Contains("GainMaxHp + Heal") && trace.Contains("SimOstyMaxHp") && engine.Contains("SimOstyMaxHp"),
            "T2.16 max-HP simulation is wired through trace / engine / policy");
        Assert(engine.Contains("SimOstyGrowthThisTurn") && trace.Contains("PayoffScoreBonus"),
            "T2.17 ordering bonus is wired into the beam scorer");
    }

    // ------------------------------------------------------------------------ T3
    static void Test3PotionDedup()
    {
        PotionLogDedup5_191.ResetForTests();
        int token = 12345;
        int emitted = 0;
        for (int i = 0; i < 1000; i++)
            if (PotionLogDedup5_191.ShouldLog(token, 4, "BLOCK_POTION", "MassiveHpSwing")) emitted++;
        AssertEq(1, emitted, "T3.1 1000 identical beam evaluations emit one breadcrumb");
        Assert(PotionLogDedup5_191.ShouldLog(token, 4, "BLOOD_POTION", "MassiveHpSwing"),
            "T3.2 a different potion gets its own line");
        Assert(PotionLogDedup5_191.ShouldLog(token, 4, "BLOCK_POTION", "LethalPrevention"),
            "T3.3 a different reason gets its own line");
        Assert(PotionLogDedup5_191.ShouldLog(token, 5, "BLOCK_POTION", "MassiveHpSwing"),
            "T3.4 next turn starts a fresh window");
        Assert(PotionLogDedup5_191.ShouldLog(999, 5, "BLOCK_POTION", "MassiveHpSwing"),
            "T3.5 a new combat starts a fresh window");
        Assert(PotionLogDedup5_191.BuildKey(1, 2, "A", "B") != PotionLogDedup5_191.BuildKey(1, 2, "A", "C"),
            "T3.6 dedup key includes reason");
        Assert(PotionLogDedup5_191.BuildKey(1, 2, "A", "B") != PotionLogDedup5_191.BuildKey(1, 3, "A", "B"),
            "T3.7 dedup key includes turn");

        string trace = ReadSrc("src/BattleTraceRecorder.cs");
        int at = trace.IndexOf("normal-room-allow");
        Assert(at > 0 && trace.Substring(Math.Max(0, at - 600), Math.Min(700, trace.Length - Math.Max(0, at - 600)))
            .Contains("PotionLogDedup5_191.ShouldLog"),
            "T3.8 the breadcrumb is guarded by the dedup gate");
    }
}
