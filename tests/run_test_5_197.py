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
    cs_src = os.path.join(tmp, "Test5197.cs")
    cs_exe = os.path.join(tmp, "Test5197.exe")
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

public static class Test5197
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

    static CardModel MakeCard(Type cardType, string entry, CardType ct, TargetType tt, int cost, int dmg, int hits, int cardsVar, Player owner)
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
        if (hits > 1) dvList.Add(new DynamicVar("HitCount", hits));
        if (cardsVar > 0) dvList.Add(new CardsVar(cardsVar));
        var dyn = new DynamicVarSet(dvList.ToArray());
        SetFieldOrProp(card, "_dynamicVars", dyn);
        SetFieldOrProp(card, "<DynamicVars>k__BackingField", dyn);
        var energyCost = (CardEnergyCost)FormatterServices.GetUninitializedObject(typeof(CardEnergyCost));
        SetFieldOrProp(energyCost, "_base", cost);
        SetFieldOrProp(card, "_energyCost", energyCost);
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
        // 1. Air-synergy gates
        string r;
        double pb0 = SilentDraftPolicy5_197.EvaluateSilentDraftAdjustment("PHANTOM_BLADES", 0, 4, 0, 1, 0, 1, 1, out r);
        Assert(pb0 <= -32.0 && r == "no_shiv_source", "0 Shiv generators penalizes PHANTOM_BLADES (-32)");
        double acc0 = SilentDraftPolicy5_197.EvaluateSilentDraftAdjustment("ACCURACY", 0, 4, 0, 1, 0, 1, 1, out r);
        Assert(acc0 <= -32.0 && r == "no_shiv_source", "0 Shiv generators penalizes ACCURACY (-32)");
        double pb1 = SilentDraftPolicy5_197.EvaluateSilentDraftAdjustment("PHANTOM_BLADES", 0, 4, 2, 1, 0, 1, 1, out r);
        Assert(pb1 > 0.0 && r == "shiv_synergy", "2 Shiv generators unlocks positive synergy on PHANTOM_BLADES");

        double ref0 = SilentDraftPolicy5_197.EvaluateSilentDraftAdjustment("REFLEX", 0, 4, 0, 1, 0, 1, 1, out r);
        Assert(ref0 <= -38.0 && r == "low_discard_source", "1 Discard source (starter Survivor) penalizes REFLEX (-38)");
        double tac0 = SilentDraftPolicy5_197.EvaluateSilentDraftAdjustment("TACTICIAN", 0, 4, 0, 1, 0, 1, 1, out r);
        Assert(tac0 <= -38.0 && r == "low_discard_source", "1 Discard source penalizes TACTICIAN (-38)");
        double ref3 = SilentDraftPolicy5_197.EvaluateSilentDraftAdjustment("REFLEX", 0, 4, 0, 3, 0, 1, 1, out r);
        Assert(ref3 > 0.0 && r == "discard_synergy", "3 Discard sources unlocks positive synergy on REFLEX");

        double accel0 = SilentDraftPolicy5_197.EvaluateSilentDraftAdjustment("ACCELERANT", 0, 4, 0, 1, 0, 1, 1, out r);
        Assert(accel0 <= -30.0 && r == "no_poison_source", "0 Poison sources penalizes ACCELERANT (-30)");
        double accel2 = SilentDraftPolicy5_197.EvaluateSilentDraftAdjustment("ACCELERANT", 0, 4, 0, 1, 2, 1, 1, out r);
        Assert(accel2 > 0.0 && r == "poison_synergy", "2 Poison sources unlocks positive synergy on ACCELERANT");

        // 2. Act-1 Attack/Defense Rebalance
        string rDmg, rDef;
        double dmgBoost = SilentDraftPolicy5_197.EvaluateSilentDraftAdjustment("PREDATOR", 0, 8, 0, 1, 0, 1, 2, out rDmg);
        double defCap = SilentDraftPolicy5_197.EvaluateSilentDraftAdjustment("BACKFLIP", 0, 8, 0, 1, 0, 1, 2, out rDef);
        Assert(dmgBoost >= 14.0 && defCap <= -14.0 && dmgBoost > defCap + 25.0,
            "Act-1 low-damage deck boosts PREDATOR (+17) and caps duplicate BACKFLIP (-14)");

        // 3. Combat checks: BLADE_DANCE, PREDATOR, RICOCHET, SNAKEBITE
        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };
        var p1 = MakePlayer(1UL, 1, new List<CardModel>());
        var enemy1 = MakeCreature(12, 12, 0, CombatSide.Enemy);
        var cs1 = MakeCombatState(new List<Player> { p1 }, new List<Creature> { enemy1 });

        var bladeDance = MakeCard(typeof(BladeDance), "BLADE_DANCE", CardType.Skill, TargetType.Self, 1, 0, 1, 3, p1);
        var strikeS = MakeCard(typeof(StrikeSilent), "STRIKE_SILENT", CardType.Attack, TargetType.AnyEnemy, 1, 6, 1, 0, p1);
        ((IList<CardModel>)p1.PlayerCombatState.Hand.Cards).Add(strikeS);
        ((IList<CardModel>)p1.PlayerCombatState.Hand.Cards).Add(bladeDance);
        var planBD = new NativeTacticalRlEngine().DecideLive(cs1, p1);
        Assert(planBD.Count >= 1 && planBD[0].Card != null && planBD[0].Card.Contains("BLADE_DANCE"),
            "Beam prefers BLADE_DANCE (3 Shivs) over STRIKE_SILENT on 1-energy turn (got: " + (planBD.Count > 0 ? planBD[0].Card : "EMPTY") + ")");

        // Predator vs 2x StrikeSilent on 2-energy turn (enemy HP=40)
        var pPred = MakePlayer(1UL, 2, new List<CardModel>());
        var enemy40 = MakeCreature(40, 40, 0, CombatSide.Enemy);
        var cs40 = MakeCombatState(new List<Player> { pPred }, new List<Creature> { enemy40 });
        var predator = MakeCard(typeof(Predator), "PREDATOR", CardType.Attack, TargetType.AnyEnemy, 2, 15, 1, 0, pPred);
        var s1 = MakeCard(typeof(StrikeSilent), "STRIKE_SILENT", CardType.Attack, TargetType.AnyEnemy, 1, 6, 1, 0, pPred);
        var s2 = MakeCard(typeof(StrikeSilent), "STRIKE_SILENT", CardType.Attack, TargetType.AnyEnemy, 1, 6, 1, 0, pPred);
        ((IList<CardModel>)pPred.PlayerCombatState.Hand.Cards).Add(s1);
        ((IList<CardModel>)pPred.PlayerCombatState.Hand.Cards).Add(s2);
        ((IList<CardModel>)pPred.PlayerCombatState.Hand.Cards).Add(predator);
        var planPred = new NativeTacticalRlEngine().DecideLive(cs40, pPred);
        Assert(planPred.Count >= 1 && planPred[0].Card != null && planPred[0].Card.Contains("PREDATOR"),
            "Beam picks PREDATOR (15 dmg +2 draw) over 2x STRIKE_SILENT (12 dmg)");

        // Ricochet (TargetType.RandomEnemy, 3x4=12) kills 12-HP enemy on 2-energy turn
        var pRic = MakePlayer(1UL, 2, new List<CardModel>());
        var enemy12 = MakeCreature(12, 12, 0, CombatSide.Enemy);
        var cs12 = MakeCombatState(new List<Player> { pRic }, new List<Creature> { enemy12 });
        var ricochet = MakeCard(typeof(Ricochet), "RICOCHET", CardType.Attack, TargetType.RandomEnemy, 2, 3, 4, 0, pRic);
        var defendS = MakeCard(typeof(DefendSilent), "DEFEND_SILENT", CardType.Skill, TargetType.Self, 1, 0, 1, 0, pRic);
        ((IList<CardModel>)pRic.PlayerCombatState.Hand.Cards).Add(defendS);
        ((IList<CardModel>)pRic.PlayerCombatState.Hand.Cards).Add(ricochet);
        var planRic = new NativeTacticalRlEngine().DecideLive(cs12, pRic);
        Assert(planRic.Count >= 1 && planRic[0].Card != null && planRic[0].Card.Contains("RICOCHET"),
            "Beam plays RICOCHET (TargetType.RandomEnemy 3x4=12) for lethal instead of skipping/blocking");

        // Snakebite applies >= 7 Poison in AdvanceSimStateWithUsed
        var pSnk = MakePlayer(1UL, 2, new List<CardModel>());
        var csSnk = MakeCombatState(new List<Player> { pSnk }, new List<Creature> { enemy40 });
        var snakebite = MakeCard(typeof(Snakebite), "SNAKEBITE", CardType.Skill, TargetType.AnyEnemy, 2, 0, 1, 0, pSnk);
        var chosenSnk = new NativePlannedAction
        {
            CardModel = snakebite,
            TargetCreature = enemy40,
            Action = new EngineAction { Kind = "play_card", Card = "SNAKEBITE", Tgt = 0, Ord = 0 }
        };
        var miAdv = typeof(NativeTacticalRlEngine).GetMethod("AdvanceSimStateWithUsed", BindingFlags.Static | BindingFlags.NonPublic);
        var simSnk = (LearnedValueStore.SimCombatOverlay)miAdv.Invoke(null, new object[] { csSnk, pSnk, chosenSnk, new LearnedValueStore.SimCombatOverlay { SimEnergy = 2 }, null });
        int poisAdded = simSnk.SimPoisonAdded.ContainsKey(enemy40) ? simSnk.SimPoisonAdded[enemy40] : 0;
        Assert(poisAdded >= 7, "Snakebite applies >= 7 Poison in SimCombatOverlay (got " + poisAdded + ")");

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

    tmp_exe = os.path.join(STS2_DIR, "_tmp_test_5_197.exe")
    tmp_rc = os.path.join(STS2_DIR, "_tmp_test_5_197.runtimeconfig.json")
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
