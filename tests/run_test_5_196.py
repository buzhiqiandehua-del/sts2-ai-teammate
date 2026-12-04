import os
import shutil
import subprocess
import sys
import tempfile

REPO = r"F:\dev\AiTeammate"
STS2_DIR = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
SRC_RC = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\scratch\test_battle_trace_unit.runtimeconfig.json"

with tempfile.TemporaryDirectory() as tmp:
    cs_src = os.path.join(tmp, "Test5196.cs")
    cs_exe = os.path.join(tmp, "Test5196.exe")
    with open(cs_src, "w", encoding="utf-8") as fh:
        fh.write(r'''using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.ValueProps;

public static class Test5196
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
                @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64",
                @"F:\dev\AiTeammate\mod"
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

    static void SetFieldOrProp(object obj, string name, object val)
    {
        if (obj == null) return;
        Type t = obj.GetType();
        while (t != null)
        {
            var f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (f != null) { f.SetValue(obj, val); return; }
            var p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (p != null && p.CanWrite) { p.SetValue(obj, val, null); return; }
            t = t.BaseType;
        }
    }

    static Creature MakeCreature(int hp, int maxHp, int block, CombatSide side)
    {
        var c = (Creature)FormatterServices.GetUninitializedObject(typeof(Creature));
        SetFieldOrProp(c, "_currentHp", hp);
        SetFieldOrProp(c, "_maxHp", maxHp);
        SetFieldOrProp(c, "_block", block);
        SetFieldOrProp(c, "_powers", new List<PowerModel>());
        SetFieldOrProp(c, "<Side>k__BackingField", side);
        SetFieldOrProp(c, "_side", side);
        return c;
    }

    static T MakePower<T>(int amount) where T : PowerModel
    {
        var pw = (T)FormatterServices.GetUninitializedObject(typeof(T));
        SetFieldOrProp(pw, "<Id>k__BackingField", new ModelId("POWER", typeof(T).Name.ToUpperInvariant()));
        SetFieldOrProp(pw, "_amount", amount);
        SetFieldOrProp(pw, "<Amount>k__BackingField", amount);
        return pw;
    }

    static void AddPower(Creature c, PowerModel pw)
    {
        var list = c.Powers as IList<PowerModel>;
        if (list == null) { list = new List<PowerModel>(); SetFieldOrProp(c, "_powers", list); }
        list.Add(pw);
    }

    static CardModel MakeCard(Type cardType, string entry, CardType ct, TargetType tt, int cost, int dmg, CardTag[] tags, Player owner)
    {
        var card = (CardModel)FormatterServices.GetUninitializedObject(cardType);
        SetFieldOrProp(card, "<Id>k__BackingField", new ModelId("CARD", entry));
        SetFieldOrProp(card, "<Type>k__BackingField", ct);
        SetFieldOrProp(card, "_type", ct);
        SetFieldOrProp(card, "<TargetType>k__BackingField", tt);
        SetFieldOrProp(card, "_targetType", tt);
        SetFieldOrProp(card, "<Owner>k__BackingField", owner);
        var dvList = new List<DynamicVar>();
        if (dmg > 0) dvList.Add(new DamageVar(dmg, ValueProp.Move));
        if (entry == "HEAVY_SHOT") dvList.Add(new DynamicVar("AimMultiplier", 2m));
        var dyn = new DynamicVarSet(dvList.ToArray());
        SetFieldOrProp(card, "_dynamicVars", dyn);
        SetFieldOrProp(card, "<DynamicVars>k__BackingField", dyn);
        var energyCost = (CardEnergyCost)FormatterServices.GetUninitializedObject(typeof(CardEnergyCost));
        SetFieldOrProp(energyCost, "_base", cost);
        SetFieldOrProp(card, "_energyCost", energyCost);
        if (tags != null && tags.Length > 0)
        {
            var hs = new HashSet<CardTag>();
            for (int i = 0; i < tags.Length; i++) hs.Add(tags[i]);
            SetFieldOrProp(card, "<Tags>k__BackingField", hs);
            SetFieldOrProp(card, "_tags", hs);
        }
        return card;
    }

    static Player MakePlayer(ulong netId, int energy, List<CardModel> handCards)
    {
        var c = MakeCreature(50, 70, 0, CombatSide.Player);
        var p = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        SetFieldOrProp(p, "<NetId>k__BackingField", netId);
        SetFieldOrProp(p, "<Creature>k__BackingField", c);
        SetFieldOrProp(c, "<Player>k__BackingField", p);
        var pcs = (PlayerCombatState)FormatterServices.GetUninitializedObject(typeof(PlayerCombatState));
        SetFieldOrProp(pcs, "_energy", energy);
        SetFieldOrProp(pcs, "<Energy>k__BackingField", energy);
        var hand = (CardPile)FormatterServices.GetUninitializedObject(typeof(CardPile));
        SetFieldOrProp(hand, "_cards", handCards ?? new List<CardModel>());
        SetFieldOrProp(hand, "<Cards>k__BackingField", handCards ?? new List<CardModel>());
        SetFieldOrProp(pcs, "<Hand>k__BackingField", hand);
        SetFieldOrProp(pcs, "_hand", hand);
        SetFieldOrProp(p, "<PlayerCombatState>k__BackingField", pcs);
        return p;
    }

    static CombatState MakeCombatState(List<Player> players, List<Creature> enemies)
    {
        var cs = (CombatState)FormatterServices.GetUninitializedObject(typeof(CombatState));
        var allies = new List<Creature>();
        for (int i = 0; i < players.Count; i++) if (players[i] != null && players[i].Creature != null) allies.Add(players[i].Creature);
        SetFieldOrProp(cs, "_allies", allies);
        SetFieldOrProp(cs, "<Allies>k__BackingField", allies);
        SetFieldOrProp(cs, "_players", players);
        SetFieldOrProp(cs, "<Players>k__BackingField", players);
        SetFieldOrProp(cs, "_enemies", enemies);
        SetFieldOrProp(cs, "<Enemies>k__BackingField", enemies);
        SetFieldOrProp(cs, "<RoundNumber>k__BackingField", 1);
        SetFieldOrProp(cs, "_roundNumber", 1);
        return cs;
    }

    static int RunTests()
    {
        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };

        var p1 = MakePlayer(1UL, 2, new List<CardModel>());
        var p2 = MakePlayer(2UL, 2, new List<CardModel>());
        var enemy = MakeCreature(50, 50, 0, CombatSide.Enemy);
        var cs = MakeCombatState(new List<Player> { p1, p2 }, new List<Creature> { enemy });

        // 1. AimPower(6): HeavyShot (20 + 6*2 = 32), StrikeFool (6 + 6 = 12)
        AddPower(p1.Creature, MakePower<AimPower>(6));
        var heavyShot = MakeCard(typeof(HeavyShot), "HEAVY_SHOT", CardType.Attack, TargetType.AnyEnemy, 2, 20, new CardTag[] { CardTag.Shoot }, p1);
        var strikeFool = MakeCard(typeof(StrikeFool), "STRIKE_FOOL", CardType.Attack, TargetType.AnyEnemy, 1, 6, new CardTag[] { CardTag.Strike }, p1);
        double heavyDmg = LearnedValueStore.EstimateCardEffectiveDamage(heavyShot, p1, enemy, 1, null, 2);
        double strikeDmg = LearnedValueStore.EstimateCardEffectiveDamage(strikeFool, p1, enemy, 1, null, 1);
        Assert(Math.Abs(heavyDmg - 32.0) < 0.01 && Math.Abs(strikeDmg - 12.0) < 0.01,
            "AimPower(6) gives HeavyShot +12 (32) and StrikeFool +6 (12)");

        // 2. WahHammer 2x on Impaled + RhythmStrike CalculatedHits
        var wahHammer = MakeCard(typeof(WahHammer), "WAH_HAMMER", CardType.Attack, TargetType.AnyEnemy, 1, 9, new CardTag[] { CardTag.Wah }, p1);
        var simNoImpale = new LearnedValueStore.SimCombatOverlay();
        var simImpaled = new LearnedValueStore.SimCombatOverlay();
        simImpaled.SimAddedImpaled.Add(enemy);
        double whBefore = LearnedValueStore.EstimateCardEffectiveDamage(wahHammer, p1, enemy, 1, simNoImpale, 1);
        double whAfter = LearnedValueStore.EstimateCardEffectiveDamage(wahHammer, p1, enemy, 1, simImpaled, 1);
        // Strip Aim from p1 so we test pure 9 -> 18 doubling
        ((IList<PowerModel>)p1.Creature.Powers).Clear();
        whBefore = LearnedValueStore.EstimateCardEffectiveDamage(wahHammer, p1, enemy, 1, simNoImpale, 1);
        whAfter = LearnedValueStore.EstimateCardEffectiveDamage(wahHammer, p1, enemy, 1, simImpaled, 1);
        Assert(Math.Abs(whBefore - 9.0) < 0.01 && Math.Abs(whAfter - 18.0) < 0.01,
            "WahHammer deals 9 unimpaled and 18 (2x) when target is Impaled");

        var rhythm = MakeCard(typeof(RhythmStrike), "RHYTHM_STRIKE", CardType.Attack, TargetType.AnyEnemy, 1, 4, null, p1);
        var simNotes = new LearnedValueStore.SimCombatOverlay { SimPlayedWahThisTurn = 1, SimPlayedChoThisTurn = 1 };
        int rHits = FoolSemantics5_196.GetRhythmStrikeHitCount(rhythm, simNotes);
        Assert(rHits == 3, "RhythmStrike scales CalculatedHits = 1 + notes played (3)");

        // 3. Beam Search same-turn play ordering: FoolishShot -> WahHammer strictly beats WahHammer -> FoolishShot
        var foolishShot = MakeCard(typeof(FoolishShot), "FOOLISH_SHOT", CardType.Attack, TargetType.AnyEnemy, 1, 15, new CardTag[] { CardTag.Shoot }, p1);
        ((IList<CardModel>)p1.PlayerCombatState.Hand.Cards).Add(wahHammer);
        ((IList<CardModel>)p1.PlayerCombatState.Hand.Cards).Add(foolishShot);
        var plan = new NativeTacticalRlEngine().DecideLive(cs, p1);
        Assert(plan.Count >= 2 && plan[0].Card != null && plan[0].Card.Contains("FOOLISH_SHOT") && plan[1].Card != null && plan[1].Card.Contains("WAH_HAMMER"),
            "Beam plans FoolishShot (impale) -> WahHammer (2x) strictly ahead of reverse order");

        // 4. CoveringFirePower team block + SongPathPower / ViolentChordPower / LullabyPower
        AddPower(p1.Creature, MakePower<CoveringFirePower>(8));
        AddPower(p1.Creature, MakePower<SongPathPower>(5));
        AddPower(p1.Creature, MakePower<ViolentChordPower>(6));
        AddPower(p1.Creature, MakePower<LullabyPower>(8));
        int cfBlk = FoolSemantics5_196.EstimateCoveringFireTeamBlock(p1.Creature, true, null, FoolSemantics5_196.CountAliveTeammates(cs, p1));
        int blk1, aoe1;
        FoolSemantics5_196.EstimateMelodyPowerBonuses(p1.Creature, FoolNoteKind.Wah, new LearnedValueStore.SimCombatOverlay(), out blk1, out aoe1);
        int blk2, aoe2;
        FoolSemantics5_196.EstimateMelodyPowerBonuses(p1.Creature, FoolNoteKind.Ki, new LearnedValueStore.SimCombatOverlay { SimPlayedWahThisTurn = 1, SimPlayedChoThisTurn = 1 }, out blk2, out aoe2);
        Assert(cfBlk == 8 && aoe1 == 6 && blk2 == 8,
            "CoveringFire grants +8 team block on Shot, ViolentChord +6 AoE, Lullaby +8 Block on 3rd note");

        // 5. SimCombatOverlay.Clone() round-trip
        var origSim = new LearnedValueStore.SimCombatOverlay
        {
            SimCoveringFireDelta = 8, SimSongPathDelta = 5, SimViolentChordDelta = 6,
            SimLullabyDelta = 8, SimLullabyProccd = true, SimTeamBlockGained = 16
        };
        var cloned = origSim.Clone();
        Assert(cloned.SimCoveringFireDelta == 8 && cloned.SimSongPathDelta == 5 && cloned.SimViolentChordDelta == 6
            && cloned.SimLullabyDelta == 8 && cloned.SimLullabyProccd && cloned.SimTeamBlockGained == 16,
            "SimCombatOverlay.Clone() preserves all #5.196 FOOL fields");

        // 6. FOOL draft scoring + DeepSets 18-dim feature alignment
        double sCF = FoolSemantics5_196.ScoreFoolDraftCard("COVERING_FIRE", 14, 3, 2, 2, 1, 2);
        double sHS = FoolSemantics5_196.ScoreFoolDraftCard("HEAVY_SHOT", 14, 3, 2, 2, 2, 2);
        double sBasic = FoolSemantics5_196.ScoreFoolDraftCard("STRIKE_FOOL", 14, 3, 2, 2, 1, 2);
        float[] f18 = new float[DeckDeepSetsEvaluator5_195.CardDim];
        DeckDeepSetsEvaluator5_195.ExtractCardFeaturesFromId("CARD.COVERING_FIRE+0", 0.0, f18);
        Assert(sCF > sBasic + 40.0 && sHS > sBasic + 40.0 && f18[3] == 1f && f18[15] == 1f,
            "FOOL draft bonuses & DeepSets 18-dim CardEntityFeatures recognize COVERING_FIRE / HEAVY_SHOT");

        NativeTacticalRlEngine.TestPlayableOverride = null;
        Console.WriteLine(string.Format("Summary: {0} passed, {1} failed", Passed, Failed));
        return Failed > 0 ? 1 : 0;
    }
}
''')
    refs = [
        os.path.join(STS2_DIR, "mscorlib.dll"),
        os.path.join(STS2_DIR, "netstandard.dll"),
        os.path.join(STS2_DIR, "System.Private.CoreLib.dll"),
        os.path.join(STS2_DIR, "System.Runtime.dll"),
        os.path.join(STS2_DIR, "System.Collections.dll"),
        os.path.join(STS2_DIR, "System.Console.dll"),
        os.path.join(STS2_DIR, "System.Runtime.Serialization.Formatters.dll"),
        os.path.join(STS2_DIR, "sts2.dll"),
        MOD_DLL,
    ]
    cmd = [
        CSC, "/nostdlib", "/noconfig", "/target:exe", "/nowarn:1685,1701,1702",
        "/utf8output", "/codepage:65001", "/out:" + cs_exe,
    ] + ["/r:" + r for r in refs if os.path.exists(r)] + [cs_src]
    res = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if res.returncode != 0:
        print(res.stdout)
        print(res.stderr)
        sys.exit(res.returncode)

    tmp_exe = os.path.join(STS2_DIR, "_tmp_test_5_196.exe")
    tmp_rc = os.path.join(STS2_DIR, "_tmp_test_5_196.runtimeconfig.json")
    try:
        shutil.copy2(cs_exe, tmp_exe)
        shutil.copy2(SRC_RC, tmp_rc)
        run = subprocess.run(["dotnet", tmp_exe], text=True, encoding="utf-8", errors="replace")
        sys.exit(run.returncode)
    finally:
        for p in (tmp_exe, tmp_rc):
            if os.path.exists(p):
                try:
                    os.remove(p)
                except Exception:
                    pass
