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
    cs_src = os.path.join(tmp, "Test5199.cs")
    cs_exe = os.path.join(tmp, "Test5199.exe")
    with open(cs_src, "w", encoding="utf-8") as fh:
        fh.write(r'''using System;
using System.Collections.Generic;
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

class Test5199
{
    static int Passed = 0, Failed = 0;

    static int Main()
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object s, ResolveEventArgs e) {
            if (e.Name.StartsWith("AiTeammate")) return Assembly.LoadFrom(@"''' + MOD_DLL.replace("\\", "\\\\") + r'''");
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
        for (Type t = obj.GetType(); t != null; t = t.BaseType)
        {
            var f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (f != null) { f.SetValue(obj, val); return; }
            var p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (p != null && p.CanWrite) { p.SetValue(obj, val, null); return; }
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

    static CardModel MakeCard(Type cardType, string entry, CardType ct, TargetType tt, int cost, int dmg, int blk, int cardsVar, Player owner)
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
        if (blk > 0) dvList.Add(new BlockVar(blk, ValueProp.Move));
        if (cardsVar > 0) dvList.Add(new CardsVar(cardsVar));
        var dyn = new DynamicVarSet(dvList.ToArray());
        SetFieldOrProp(card, "_dynamicVars", dyn);
        SetFieldOrProp(card, "<DynamicVars>k__BackingField", dyn);
        var ec = (CardEnergyCost)FormatterServices.GetUninitializedObject(typeof(CardEnergyCost));
        SetFieldOrProp(ec, "_base", cost);
        SetFieldOrProp(card, "_energyCost", ec);
        return card;
    }

    static Player MakeFoolPlayer(ulong netId, int energy, List<CardModel> handCards)
    {
        var c = MakeCreature(60, 75, 0, CombatSide.Player);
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
        SetFieldOrProp(p, "<PlayerCombatState>k__BackingField", pcs);
        return p;
    }

    static CombatState MakeCombatState(List<Player> players, List<Creature> enemies)
    {
        var cs = (CombatState)FormatterServices.GetUninitializedObject(typeof(CombatState));
        SetFieldOrProp(cs, "_players", players);
        SetFieldOrProp(cs, "<Players>k__BackingField", players);
        var allies = new List<Creature>();
        foreach (var pl in players) allies.Add(pl.Creature);
        SetFieldOrProp(cs, "_allies", allies);
        SetFieldOrProp(cs, "_enemies", enemies);
        return cs;
    }

    static int RunTests()
    {
        string r;

        // 1. Sadness converter draft gate
        double mb0 = FoolDraftPolicy5_199.EvaluateFoolDraftAdjustment("MOURNING_BLOW", 14, 0, 0, 2, 1, 2, 0, 4, out r);
        Assert(mb0 <= -35.0 && r == "no_sadness_converter", "0 converters penalizes MOURNING_BLOW (-35)");
        double j0 = FoolDraftPolicy5_199.EvaluateFoolDraftAdjustment("JEST", 14, 0, 0, 2, 1, 2, 0, 4, out r);
        Assert(j0 <= -35.0 && r == "no_sadness_converter", "0 converters penalizes JEST (-35)");
        double mb1 = FoolDraftPolicy5_199.EvaluateFoolDraftAdjustment("MOURNING_BLOW", 15, 1, 1, 2, 1, 2, 0, 6, out r);
        Assert(mb1 > 0.0 && r == "sadness_synergy", "1 converter unlocks synergy on MOURNING_BLOW");
        double ec1 = FoolDraftPolicy5_199.EvaluateFoolDraftAdjustment("ECSTASY", 15, 0, 2, 2, 1, 2, 0, 6, out r);
        Assert(ec1 >= 18.0 && r == "need_sadness_converter", "Sadness creators without converter boost ECSTASY (+18)");

        // 2. Archery vs Note focusing gate
        double hsArch = FoolDraftPolicy5_199.EvaluateFoolDraftAdjustment("HEAVY_SHOT", 16, 0, 0, 4, 1, 3, 0, 8, out r);
        double kiFillerArch = FoolDraftPolicy5_199.EvaluateFoolDraftAdjustment("KI_REST", 16, 0, 0, 4, 1, 3, 0, 8, out r);
        Assert(hsArch >= 8.0 && kiFillerArch <= -8.0, "Archery deck boosts HEAVY_SHOT and penalizes off-archetype KI_REST");

        double choirNote = FoolDraftPolicy5_199.EvaluateFoolDraftAdjustment("VIOLENT_CHORD", 16, 0, 0, 1, 4, 3, 0, 8, out r);
        double shotFillerNote = FoolDraftPolicy5_199.EvaluateFoolDraftAdjustment("FOOLISH_SHOT", 16, 0, 0, 1, 4, 3, 0, 8, out r);
        Assert(choirNote >= 8.0 && shotFillerNote <= -8.0, "Note deck boosts VIOLENT_CHORD and penalizes off-archetype FOOLISH_SHOT");

        // 3. Sadness hand-clog tax pure unit checks
        double taxNorm = FoolDraftPolicy5_199.EvaluateSadnessHandTax(1, 1, false, false, false, false);
        double taxBoss = FoolDraftPolicy5_199.EvaluateSadnessHandTax(1, 2, false, false, false, true);
        double taxLethal = FoolDraftPolicy5_199.EvaluateSadnessHandTax(1, 2, false, true, false, true);
        double taxSave = FoolDraftPolicy5_199.EvaluateSadnessHandTax(1, 2, false, false, true, true);
        double taxConv = FoolDraftPolicy5_199.EvaluateSadnessHandTax(1, 2, true, false, false, true);
        Assert(taxNorm >= 14.0 && taxBoss >= 30.0 && taxLethal == 0.0 && taxSave == 0.0 && taxConv == 0.0,
            "Sadness hand-clog tax charges non-lethal normal/Boss and exempts lethal/lifesaving/converter");

        // 4. Beam combat checks
        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };

        // 4a. Non-lethal Boss turn: Beam skips 0-cost MOURNING_BLOW when no converter exists
        var pSad = MakeFoolPlayer(1UL, 0, new List<CardModel>());
        var bossEnemy = MakeCreature(100, 100, 0, CombatSide.Enemy);
        var csSad = MakeCombatState(new List<Player> { pSad }, new List<Creature> { bossEnemy });
        var mourning = MakeCard(typeof(MourningBlow), "MOURNING_BLOW", CardType.Attack, TargetType.AnyEnemy, 0, 10, 0, 0, pSad);
        ((IList<CardModel>)pSad.PlayerCombatState.Hand.Cards).Add(mourning);
        var planNoLethal = new NativeTacticalRlEngine().DecideLive(csSad, pSad);
        Assert(planNoLethal.Count == 1 && planNoLethal[0].Kind == "end_turn",
            "Beam skips 0-cost MOURNING_BLOW on non-lethal Boss turn without Sadness converter (count=" + planNoLethal.Count + ", first=" + (planNoLethal.Count > 0 ? planNoLethal[0].Kind : "none") + ")");

        // 4b. Lethal turn (10 HP enemy): Beam plays MOURNING_BLOW for the kill
        var weakEnemy = MakeCreature(10, 10, 0, CombatSide.Enemy);
        var csLethal = MakeCombatState(new List<Player> { pSad }, new List<Creature> { weakEnemy });
        var planLethal = new NativeTacticalRlEngine().DecideLive(csLethal, pSad);
        Assert(planLethal.Count >= 1 && planLethal[0].Card != null && planLethal[0].Card.Contains("MOURNING_BLOW"),
            "Beam plays MOURNING_BLOW when it clears the board (lethal)");

        // 4c. Beam strictly prefers FOOLISH_SHOT (impales) -> KI_HOP (draws 2) over KI_HOP -> FOOLISH_SHOT
        var pKi = MakeFoolPlayer(1UL, 2, new List<CardModel>());
        var eKi = MakeCreature(40, 40, 0, CombatSide.Enemy);
        var csKi = MakeCombatState(new List<Player> { pKi }, new List<Creature> { eKi });
        var kiHop = MakeCard(typeof(KiHop), "KI_HOP", CardType.Attack, TargetType.AnyEnemy, 1, 7, 0, 2, pKi);
        var foolishShot = MakeCard(typeof(FoolishShot), "FOOLISH_SHOT", CardType.Attack, TargetType.AnyEnemy, 1, 7, 0, 0, pKi);
        ((IList<CardModel>)pKi.PlayerCombatState.Hand.Cards).Add(kiHop);
        ((IList<CardModel>)pKi.PlayerCombatState.Hand.Cards).Add(foolishShot);
        var planKi = new NativeTacticalRlEngine().DecideLive(csKi, pKi);
        Assert(planKi.Count >= 2 && planKi[0].Card.Contains("FOOLISH_SHOT") && planKi[1].Card.Contains("KI_HOP"),
            "Beam sequences FOOLISH_SHOT (impale) -> KI_HOP (draw 2) ahead of KI_HOP -> FOOLISH_SHOT");

        // 4d. BLOSSOM_SHOT grants Stretch equal to unblocked damage, so Beam sequences BLOSSOM_SHOT -> DEFEND_FOOL when enemy attacks
        var pBl = MakeFoolPlayer(1UL, 3, new List<CardModel>());
        var eBl = MakeCreature(40, 40, 0, CombatSide.Enemy);
        var mBl = (MonsterModel)FormatterServices.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Models.Monsters.GremlinMerc));
        var atkIntent = new MegaCrit.Sts2.Core.MonsterMoves.Intents.SingleAttackIntent(16);
        var moveState = new MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine.MoveState("ATK", delegate { return System.Threading.Tasks.Task.CompletedTask; }, new MegaCrit.Sts2.Core.MonsterMoves.Intents.AbstractIntent[] { atkIntent });
        SetFieldOrProp(mBl, "<NextMove>k__BackingField", moveState);
        SetFieldOrProp(mBl, "_nextMove", moveState);
        SetFieldOrProp(eBl, "<Monster>k__BackingField", mBl);
        SetFieldOrProp(eBl, "_monster", mBl);
        var csBl = MakeCombatState(new List<Player> { pBl }, new List<Creature> { eBl });
        var defFool = MakeCard(typeof(DefendFool), "DEFEND_FOOL", CardType.Skill, TargetType.Self, 1, 0, 5, 0, pBl);
        var blossom = MakeCard(typeof(BlossomShot), "BLOSSOM_SHOT", CardType.Attack, TargetType.AnyEnemy, 2, 11, 0, 0, pBl);
        ((IList<CardModel>)pBl.PlayerCombatState.Hand.Cards).Add(defFool);
        ((IList<CardModel>)pBl.PlayerCombatState.Hand.Cards).Add(blossom);
        var planBl = new NativeTacticalRlEngine().DecideLive(csBl, pBl);
        Assert(planBl.Count >= 2 && planBl[0].Card != null && planBl[0].Card.Contains("BLOSSOM_SHOT") && planBl[1].Card != null && planBl[1].Card.Contains("DEFEND_FOOL"),
            "Beam sequences BLOSSOM_SHOT (grants Stretch) -> DEFEND_FOOL (cashes Stretch)");

        Console.WriteLine(string.Format("Summary: {0} passed, {1} failed", Passed, Failed));
        return Failed == 0 ? 0 : 1;
    }
}
''')
    refs = [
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

    tmp_exe = os.path.join(STS2_DIR, "_tmp_test_5_199.exe")
    tmp_rc = os.path.join(STS2_DIR, "_tmp_test_5_199.runtimeconfig.json")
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
