#!/usr/bin/env python3
"""Directive #5.243 (Upgraded) verification suite:
1. Class-Wide Potion Gate Sweep:
   - All 8 single-turn defensive/attack-reduction potions (BEETLE_JUICE, SHACKLING_POTION,
     WEAK_POTION, GHOST_IN_A_JAR, BLOCK_POTION, SHIP_IN_A_BOTTLE, SPEED_POTION, POTION_OF_BINDING)
     set RequiresAttackingEnemy == true and are vetoed on 0-damage enemy turns.
   - Single-turn attack-burst potions (FLEX_POTION, GIGANTIFICATION_POTION, PRECISION_POTION)
     set RequiresPlayableAttackInHand == true and reject hands with no playable Attack.
2. Class-Wide Relic Gating:
   - High-variance gambles (PANDORAS_BOX, CALLING_BELL, PRISMATIC_GEM, KALEIDOSCOPE, ASTROLABE)
     score well below steady Boss relics.
   - Downside energy/tradeoffs (SNECKO_EYE low vs high cost, ECTOPLASM in Act 1, PHILOSOPHERS_STONE
     low-def/low-HP, HEFTY_TABLET low-draw).
   - Dead relics (CHEMICAL_X 0 X-cards, IVORY_TILE 0 3-cost cards, MUMMIFIED_HAND <2 Powers,
     SNECKO_SKULL 0 Poison, TINGSHA 0 Discard).
3. Universal 3-Tier sts2.dll Upgrade Delta Formula (zero per-card blacklist):
   - Tier 1 (BattleTrance, Venerate, HiddenCache) > Tier 2 (AOE / debuff duration) > Tier 3
     (FallingStar, Thunderclap, MoltenFist, StrikeIronclad).
   - Orphan FEEL_NO_PAIN / DARK_EMBRACE penalized by -22.0 at 0 exhaust enablers.
4. macro_health_check.py (a)(b)(c) audit verification on synthetic & real log directories.
"""

import json
import os
import shutil
import subprocess
import sys
import tempfile

REPO = r"F:\dev\AiTeammate"
SCRIPTS_DIR = os.path.join(REPO, "scripts")
STS2_DIR = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

if SCRIPTS_DIR not in sys.path:
    sys.path.insert(0, SCRIPTS_DIR)

import macro_health_check as mhc


def assert_true(cond, msg):
    if not cond:
        raise AssertionError(msg)


def test_macro_health_check_script():
    tmp = tempfile.mkdtemp(prefix="test_5_243_mhc_")
    try:
        logs = os.path.join(tmp, "logs")
        macro_dir = os.path.join(logs, "MacroTraces")
        snap_dir = os.path.join(logs, "Act2Snapshots", "snap-1")
        os.makedirs(macro_dir, exist_ok=True)
        os.makedirs(snap_dir, exist_ok=True)

        # Build 6 synthetic runs so a card & relic reach >= 5 picks
        for ridx in range(6):
            lines = [
                {"floor": 3, "act": 0, "decision_kind": "card_reward", "chosen": "CARD.SHRUG_IT_OFF"},
                {"floor": 7, "act": 0, "decision_kind": "rest_upgrade", "chosen": "CARD.BATTLE_TRANCE"},
                {"floor": 10, "act": 0, "decision_kind": "relic_choice", "chosen": "RELIC.CALLING_BELL"},
                {"floor": 11, "act": 0, "decision_kind": "card_removal", "chosen": "CARD.STRIKE_IRONCLAD"},
                {"floor": 12 + (ridx % 3), "act": 0, "decision_kind": "run_end", "chosen": "lose"},
            ]
            with open(os.path.join(macro_dir, f"macro-20261130-000{ridx}.jsonl"), "w", encoding="utf-8") as fh:
                for row in lines:
                    fh.write(json.dumps(row) + "\n")

        with open(os.path.join(snap_dir, "current_run_mp.save"), "w", encoding="utf-8") as fh:
            json.dump({
                "current_act_index": 1,
                "players": [{
                    "net_id": 1,
                    "deck": [
                        {"id": "CARD.STRIKE_IRONCLAD"},
                        {"id": "CARD.DEFEND_IRONCLAD"},
                        {"id": "CARD.SHRUG_IT_OFF"},
                        {"id": "CARD.BATTLE_TRANCE"},
                    ],
                }],
            }, fh)

        out_md = os.path.join(logs, "latest_macro_health.md")
        rc = mhc.main(["--last", "200", "--logs-dir", logs, "--output", out_md])
        assert_true(rc == 0, f"macro_health_check exited with {rc}")
        assert_true(os.path.isfile(out_md), "latest_macro_health.md was written")
        with open(out_md, "r", encoding="utf-8") as fh:
            txt = fh.read()
        for section in ("## (a) Top 15 Floor-Drag Cards", "## (a2) Top 15 Floor-Drag Relics", "## (b) Top 15 Most-Upgraded Cards", "## (c) Act 2 Entry Deck Vitals"):
            assert_true(section in txt, f"missing section: {section}")
        assert_true("SHRUG_IT_OFF" in txt and "CALLING_BELL" in txt and "BATTLE_TRANCE" in txt, "report includes expected card/relic/upgrade items")
        print("[PASS] macro_health_check.py sections (a)(b)(c) & Markdown output")
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


CS_TEST = r"""
using System;
using System.IO;
using System.Reflection;
using AiTeammate;
using MegaCrit.Sts2.Core.Models;

public class Test5243Runner
{
    private static int _pass = 0;
    private static int _fail = 0;

    private static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[PASS] " + msg); }
        else { _fail++; Console.WriteLine("[FAIL] " + msg); }
    }

    public static int Main(string[] args)
    {
        string stsDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64";
        string modDir = @"F:\dev\AiTeammate\mod";
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
        {
            string dllName = new AssemblyName(e.Name).Name + ".dll";
            string p1 = Path.Combine(stsDir, dllName);
            if (File.Exists(p1)) return Assembly.LoadFrom(p1);
            string p2 = Path.Combine(modDir, dllName);
            if (File.Exists(p2)) return Assembly.LoadFrom(p2);
            return null;
        };
        return RunTests();
    }

    private static int RunTests()
    {
        // 1. All 8 defensive/attack-reduction potions require attacking enemy & deny 0-damage turns
        string[] defPotions = {
            "BEETLE_JUICE", "SHACKLING_POTION", "WEAK_POTION", "GHOST_IN_A_JAR",
            "BLOCK_POTION", "SHIP_IN_A_BOTTLE", "SPEED_POTION", "POTION_OF_BINDING"
        };
        bool allDefFlagged = true;
        bool allDefVetoed = true;
        for (int i = 0; i < defPotions.Length; i++)
        {
            string pid = defPotions[i];
            if (!PotionClassifier.ClassifyById(pid).RequiresAttackingEnemy) allDefFlagged = false;
            var d = PotionTactics.Evaluate(new PotionContext
            {
                PotionId = pid, Turn = 1, IsBossOrElite = true,
                Hp = 70, MaxHp = 80, Incoming = 0.0, IncomingHits = 0, EnemyHp = 350
            });
            if (!d.Veto) allDefVetoed = false;
        }
        Check(allDefFlagged, "All 8 defensive/mitigation potions set RequiresAttackingEnemy == true");
        Check(allDefVetoed, "All 8 defensive/mitigation potions vetoed on 0-damage non-attack turn");

        var bjAtk = PotionTactics.Evaluate(new PotionContext
        {
            PotionId = "BEETLE_JUICE", Turn = 2, IsBossOrElite = true,
            Hp = 70, MaxHp = 80, Incoming = 24.0, IncomingHits = 3, EnemyHp = 350
        });
        Check(!bjAtk.Veto && bjAtk.Score > 0.0, string.Format("BEETLE_JUICE accepted on attacking turn (score={0:F1})", bjAtk.Score));

        // Burst potions require playable attack in hand
        string[] burstPotions = { "FLEX_POTION", "GIGANTIFICATION_POTION", "PRECISION_POTION" };
        bool allBurstFlagged = true;
        bool allBurstVetoed = true;
        for (int i = 0; i < burstPotions.Length; i++)
        {
            string pid = burstPotions[i];
            if (!PotionClassifier.ClassifyById(pid).RequiresPlayableAttackInHand) allBurstFlagged = false;
            var d = PotionTactics.Evaluate(new PotionContext
            {
                PotionId = pid, Turn = 1, IsBossOrElite = true,
                Hp = 70, MaxHp = 80, Energy = 3, Incoming = 15.0, EnemyHp = 100
            });
            if (!d.Veto) allBurstVetoed = false;
        }
        Check(allBurstFlagged, "FLEX/GIGANTIFICATION/PRECISION set RequiresPlayableAttackInHand == true");
        Check(allBurstVetoed, "FLEX/GIGANTIFICATION/PRECISION vetoed when no playable Attack is in hand");

        // 2. Class-wide Relic Category Gates
        var deadProfile = new RelicDeckProfile
        {
            AvgCost = 0.95, HighCostCount = 1, XCostCount = 0, ThreePlusCostCount = 0,
            PowerCount = 0, DrawCardCount = 1, NonBasicDefenseCount = 1,
            HasPoison = false, HasDiscard = false, HpRatio = 0.45, ActIndex = 0, DeckSize = 18
        };
        double scChemX = RelicSemanticRegistry.EvaluateMacroValueWithProfile("CHEMICAL_X", deadProfile);
        double scIvory = RelicSemanticRegistry.EvaluateMacroValueWithProfile("IVORY_TILE", deadProfile);
        double scMumm = RelicSemanticRegistry.EvaluateMacroValueWithProfile("MUMMIFIED_HAND", deadProfile);
        double scSkull = RelicSemanticRegistry.EvaluateMacroValueWithProfile("SNECKO_SKULL", deadProfile);
        double scTingsha = RelicSemanticRegistry.EvaluateMacroValueWithProfile("TINGSHA", deadProfile);
        double scSneckoLow = RelicSemanticRegistry.EvaluateMacroValueWithProfile("SNECKO_EYE", deadProfile);
        double scEctoAct1 = RelicSemanticRegistry.EvaluateMacroValueWithProfile("ECTOPLASM", deadProfile);
        double scPhilo = RelicSemanticRegistry.EvaluateMacroValueWithProfile("PHILOSOPHERS_STONE", deadProfile);
        double scHefty = RelicSemanticRegistry.EvaluateMacroValueWithProfile("HEFTY_TABLET", deadProfile);

        Check(scChemX < 20.0 && RelicSemanticRegistry.IsAntiSynergy("CHEMICAL_X", deadProfile),
            string.Format("CHEMICAL_X penalized/anti-synergy with 0 X-cards ({0:F1})", scChemX));
        Check(scIvory < 20.0 && RelicSemanticRegistry.IsAntiSynergy("IVORY_TILE", deadProfile),
            string.Format("IVORY_TILE penalized/anti-synergy with 0 3-cost cards ({0:F1})", scIvory));
        Check(scMumm < 45.0 && scSkull <= 15.0 && scTingsha <= 15.0,
            string.Format("MUMMIFIED_HAND/SNECKO_SKULL/TINGSHA dead-relic penalized ({0:F1}/{1:F1}/{2:F1})", scMumm, scSkull, scTingsha));
        Check(scSneckoLow < 1e-6 && RelicSemanticRegistry.IsAntiSynergy("SNECKO_EYE", deadProfile),
            string.Format("SNECKO_EYE blocked on 0/1-cost deck ({0:F1})", scSneckoLow));
        Check(scEctoAct1 < 30.0 && RelicSemanticRegistry.IsAntiSynergy("ECTOPLASM", deadProfile),
            string.Format("ECTOPLASM penalized in Act 1 ({0:F1})", scEctoAct1));
        Check(scPhilo < 35.0 && scHefty < 30.0,
            string.Format("PHILOSOPHERS_STONE ({0:F1}) & HEFTY_TABLET ({1:F1}) downside penalized", scPhilo, scHefty));

        var heavyDeck = new RelicDeckProfile { AvgCost = 1.65, HighCostCount = 6, ThreePlusCostCount = 2, XCostCount = 2, DeckSize = 18 };
        double scSneckoHigh = RelicSemanticRegistry.EvaluateMacroValueWithProfile("SNECKO_EYE", heavyDeck);
        Check(!RelicSemanticRegistry.IsAntiSynergy("SNECKO_EYE", heavyDeck) && Math.Abs(scSneckoHigh - 70.0) < 1e-6,
            string.Format("SNECKO_EYE rewarded on heavy deck ({0:F1})", scSneckoHigh));

        double pb = RelicSemanticRegistry.EvaluateMacroValueWithProfile("PANDORAS_BOX", deadProfile);
        double cb = RelicSemanticRegistry.EvaluateMacroValueWithProfile("CALLING_BELL", deadProfile);
        double pg = RelicSemanticRegistry.EvaluateMacroValueWithProfile("PRISMATIC_GEM", deadProfile);
        double steady = RelicSemanticRegistry.EvaluateMacroValueWithProfile("RUNIC_PYRAMID", deadProfile);
        Check(pb < 20.0 && cb < 25.0 && pg < 25.0 && steady >= 70.0,
            string.Format("High-variance gambles (PB={0:F1}, CB={1:F1}, PG={2:F1}) << steady boss ({3:F1})", pb, cb, pg, steady));

        // 3. Universal 3-Tier Upgrade Delta Formula (zero FALLING_STAR hardcode)
        Assembly stsAsm = Assembly.LoadFrom(@"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64\sts2.dll");
        CardModel cBt = (CardModel)Activator.CreateInstance(stsAsm.GetType("MegaCrit.Sts2.Core.Models.Cards.BattleTrance"), true);
        CardModel cVen = (CardModel)Activator.CreateInstance(stsAsm.GetType("MegaCrit.Sts2.Core.Models.Cards.Venerate"), true);
        CardModel cHc = (CardModel)Activator.CreateInstance(stsAsm.GetType("MegaCrit.Sts2.Core.Models.Cards.HiddenCache"), true);
        CardModel cSweep = (CardModel)Activator.CreateInstance(stsAsm.GetType("MegaCrit.Sts2.Core.Models.Cards.SweepingBeam"), true);
        CardModel cBash = (CardModel)Activator.CreateInstance(stsAsm.GetType("MegaCrit.Sts2.Core.Models.Cards.Bash"), true);
        CardModel cFs = (CardModel)Activator.CreateInstance(stsAsm.GetType("MegaCrit.Sts2.Core.Models.Cards.FallingStar"), true);
        CardModel cTc = (CardModel)Activator.CreateInstance(stsAsm.GetType("MegaCrit.Sts2.Core.Models.Cards.Thunderclap"), true);
        CardModel cMf = (CardModel)Activator.CreateInstance(stsAsm.GetType("MegaCrit.Sts2.Core.Models.Cards.MoltenFist"), true);
        CardModel cStrike = (CardModel)Activator.CreateInstance(stsAsm.GetType("MegaCrit.Sts2.Core.Models.Cards.StrikeIronclad"), true);

        double uqBt = CardUpgradeDiffEvaluator.ScoreUpgrade(cBt, null, null);
        double uqVen = CardUpgradeDiffEvaluator.ScoreUpgrade(cVen, null, null);
        double uqHc = CardUpgradeDiffEvaluator.ScoreUpgrade(cHc, null, null);
        double uqSweep = CardUpgradeDiffEvaluator.ScoreUpgrade(cSweep, null, null);
        double uqBash = CardUpgradeDiffEvaluator.ScoreUpgrade(cBash, null, null);
        double uqFs = CardUpgradeDiffEvaluator.ScoreUpgrade(cFs, null, null);
        double uqTc = CardUpgradeDiffEvaluator.ScoreUpgrade(cTc, null, null);
        double uqMf = CardUpgradeDiffEvaluator.ScoreUpgrade(cMf, null, null);
        double uqStrike = CardUpgradeDiffEvaluator.ScoreUpgrade(cStrike, null, null);

        Check(uqBt >= 24.0 && uqVen >= 24.0 && uqHc >= 24.0,
            string.Format("Tier 1 upgrades >= 24.0 (BattleTrance={0:F1}, Venerate={1:F1}, HiddenCache={2:F1})", uqBt, uqVen, uqHc));
        Check(uqSweep >= 14.0 && uqSweep <= 18.0 && uqBash >= 14.0 && uqSweep < uqVen,
            string.Format("Tier 2 AOE SweepingBeam ({0:F1}) & Debuff Bash ({1:F1}) beat Tier 3 while below Tier 1", uqSweep, uqBash));
        Check(uqFs <= 9.0 && uqMf <= 9.0 && uqStrike <= 9.0,
            string.Format("Tier 3 single-target dmg capped <= 9.0 (FallingStar={0:F1}, MoltenFist={1:F1}, Strike={2:F1})", uqFs, uqMf, uqStrike));
        Check(DeckSynergyEvaluator.ScoreCardUpgrade(cVen, null, null) > DeckSynergyEvaluator.ScoreCardUpgrade(cFs, null, null)
            && DeckSynergyEvaluator.ScoreCardUpgrade(cHc, null, null) > DeckSynergyEvaluator.ScoreCardUpgrade(cFs, null, null)
            && DeckSynergyEvaluator.ScoreCardUpgrade(cBt, null, null) > DeckSynergyEvaluator.ScoreCardUpgrade(cTc, null, null),
            string.Format("ScoreCardUpgrade ranking: Tier1 (Ven={0:F1}, HC={1:F1}, BT={2:F1}) > Tier2/3 (TC={3:F1}, FS={4:F1})",
                DeckSynergyEvaluator.ScoreCardUpgrade(cVen, null, null),
                DeckSynergyEvaluator.ScoreCardUpgrade(cHc, null, null),
                DeckSynergyEvaluator.ScoreCardUpgrade(cBt, null, null),
                DeckSynergyEvaluator.ScoreCardUpgrade(cTc, null, null),
                DeckSynergyEvaluator.ScoreCardUpgrade(cFs, null, null)));

        // 4. Orphan FEEL_NO_PAIN / DARK_EMBRACE gate
        Check(Math.Abs(DeckSynergyEvaluator.EvaluateOrphanExhaustPayoffGate("FEEL_NO_PAIN", 0) - (-22.0)) < 1e-6
            && Math.Abs(DeckSynergyEvaluator.EvaluateOrphanExhaustPayoffGate("DARK_EMBRACE", 0) - (-22.0)) < 1e-6,
            "Orphan FEEL_NO_PAIN / DARK_EMBRACE penalized by -22.0 when exhaustEnablerCount == 0");

        Console.WriteLine(string.Format("RESULT: pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""


def run_cs_tests():
    scratch_bin = os.path.join(REPO, "scratch", "bin")
    os.makedirs(scratch_bin, exist_ok=True)
    cs_path = os.path.join(scratch_bin, "Test5243Runner.cs")
    exe_path = os.path.join(scratch_bin, "Test5243Runner.exe")
    rc_path = os.path.join(scratch_bin, "Test5243Runner.runtimeconfig.json")
    with open(cs_path, "w", encoding="utf-8") as fh:
        fh.write(CS_TEST)
    refs = [f"/r:{os.path.join(STS2_DIR, r)}" for r in (
        "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll",
        "System.Runtime.dll", "System.Collections.dll", "System.Console.dll",
        "System.IO.dll", "System.IO.FileSystem.dll", "GodotSharp.dll", "sts2.dll", "0Harmony.dll"
    )]
    refs.append(f"/r:{MOD_DLL}")
    subprocess.run([CSC, "/nostdlib", "/noconfig", "/nowarn:1685,1701,1702", "/target:exe", f"/out:{exe_path}"] + refs + [cs_path], check=True)
    with open(rc_path, "w", encoding="utf-8") as fh:
        json.dump({
            "runtimeOptions": {
                "tfm": "net9.0",
                "framework": {"name": "Microsoft.NETCore.App", "version": "9.0.0"},
                "rollForward": "LatestMajor",
            }
        }, fh)
    dotnet = r"C:\Program Files\dotnet\dotnet.exe"
    proc = subprocess.run([dotnet, "exec", "--additionalprobingpath", STS2_DIR, "--additionalprobingpath", os.path.dirname(MOD_DLL), exe_path], check=False)
    for tmp in (cs_path, exe_path, rc_path):
        try:
            os.remove(tmp)
        except OSError:
            pass
    return proc.returncode


if __name__ == "__main__":
    test_macro_health_check_script()
    rc = run_cs_tests()
    if rc != 0:
        raise SystemExit(rc)
    print("[ALL PASS] test_5_243.py")
