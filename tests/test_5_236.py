#!/usr/bin/env python3
"""Directive #5.236 verification suite:
1. Multi-player full-save RNG perturbation (Python & C# across top-level + players[0..N].rng.rngs + valid JSON).
2. P2 EndTurn replan-save guard (EndTurnReplanGuard5_236 2-per-round anti-loop cap per (botNetId, round)).
3. Shop basic card removal urgency (>= 5 STRIKE_*/DEFEND_* beat ordinary cards & mid/low relics) + DynamicCardValue wiring.
4. DualCombatEnv lookahead for THE_INSATIABLE (Sandpit == 1 lethal deterrence -> plays FRANTIC_ESCAPE)
   and KNOWLEDGE_DEMON (R1-R3 boosts scaling Powers & team Vulnerable burst over passive small block).
"""

import json
import os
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

import headless_climb_runner as hcr


def assert_true(cond, msg):
    if not cond:
        raise AssertionError(msg)


def make_multi_rng_save():
    return {
        "schema_version": 12,
        "rng": {
            "rngs": {
                "rewards": {"counter": 10, "s0": 111111, "s1": 222222},
                "shops": {"counter": 4, "s0": 333333, "s1": 444444},
            }
        },
        "players": [
            {
                "net_id": 1,
                "rng": {
                    "rngs": {
                        "combat_card_shuffle": {"counter": 12, "s0": 555555, "s1": 666666},
                        "combat_misc": {"counter": 3, "s0": 777777, "s1": 888888},
                    }
                },
            },
            {
                "net_id": 2,
                "rng": {
                    "rngs": {
                        "combat_card_shuffle": {"counter": 15, "s0": 999999, "s1": 121212},
                        "combat_misc": {"counter": 7, "s0": 343434, "s1": 565656},
                    }
                },
            },
        ],
    }


def test_python_perturb_save_rng_all_blocks():
    sample = make_multi_rng_save()
    orig_top = (sample["rng"]["rngs"]["rewards"]["counter"], sample["rng"]["rngs"]["rewards"]["s0"])
    orig_p1 = (
        sample["players"][0]["rng"]["rngs"]["combat_card_shuffle"]["counter"],
        sample["players"][0]["rng"]["rngs"]["combat_card_shuffle"]["s0"],
    )
    orig_p2 = (
        sample["players"][1]["rng"]["rngs"]["combat_card_shuffle"]["counter"],
        sample["players"][1]["rng"]["rngs"]["combat_card_shuffle"]["s0"],
    )

    with tempfile.TemporaryDirectory() as tmp:
        path = os.path.join(tmp, "current_run_mp.save")
        with open(path, "w", encoding="utf-8") as fh:
            json.dump(sample, fh)
        ok = hcr.perturb_save_rng(path, salt=42)
        assert_true(ok is True, "perturb_save_rng returned False")
        with open(path, "r", encoding="utf-8") as fh:
            after = json.load(fh)

    after_top = (after["rng"]["rngs"]["rewards"]["counter"], after["rng"]["rngs"]["rewards"]["s0"])
    after_p1 = (
        after["players"][0]["rng"]["rngs"]["combat_card_shuffle"]["counter"],
        after["players"][0]["rng"]["rngs"]["combat_card_shuffle"]["s0"],
    )
    after_p2 = (
        after["players"][1]["rng"]["rngs"]["combat_card_shuffle"]["counter"],
        after["players"][1]["rng"]["rngs"]["combat_card_shuffle"]["s0"],
    )
    assert_true(after_top != orig_top, "top-level rng.rngs not perturbed")
    assert_true(after_p1 != orig_p1, "players[0].rng.rngs not perturbed")
    assert_true(after_p2 != orig_p2, "players[1].rng.rngs not perturbed")
    assert_true(after_p1 != after_p2, "players[0] and players[1] rngs collapsed to identical values")
    print("[PASS] Python perturb_save_rng perturbs top-level + all players[i].rng.rngs")


CS_TEST = r"""
using System;
using System.IO;
using System.Web;
using AiTeammate;

public class Test5236Runner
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
        // 1. C# Act2Snapshot5_200.PerturbSaveRng: all 3 rngs blocks mutated & JSON stays valid
        string tmpDir = Path.Combine(Path.GetTempPath(), "test_5236_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string savePath = Path.Combine(tmpDir, "current_run_mp.save");
            string origJson = "{\"note\":\"ok{keep}\",\"rng\":{\"rngs\":{\"rewards\":{\"counter\":10,\"s0\":111111,\"s1\":222222}}},\"players\":[{\"net_id\":1,\"rng\":{\"rngs\":{\"combat_card_shuffle\":{\"counter\":12,\"s0\":555555,\"s1\":666666}}}},{\"net_id\":2,\"rng\":{\"rngs\":{\"combat_card_shuffle\":{\"counter\":15,\"s0\":999999,\"s1\":121212}}}}]}";
            File.WriteAllText(savePath, origJson);

            bool ok = Act2Snapshot5_200.PerturbSaveRng(savePath, 99);
            string after = File.ReadAllText(savePath);
            Check(ok && !string.Equals(after, origJson, StringComparison.Ordinal), "C# PerturbSaveRng returns true & modifies save");
            Check(!after.Contains("\"s0\":111111") && !after.Contains("\"s0\": 111111"), "Top-level rng.rngs perturbed");
            Check(!after.Contains("\"s0\":555555") && !after.Contains("\"s0\": 555555"), "players[0].rng.rngs perturbed");
            Check(!after.Contains("\"s0\":999999") && !after.Contains("\"s0\": 999999"), "players[1].rng.rngs perturbed");
            Check(after.Contains("\"note\":\"ok{keep}\""), "String brace literals outside rngs untouched");

            // Validate JSON parses cleanly using System.Text.Json (via reflection or balance check)
            int depth = 0;
            bool inStr = false, esc = false, balanced = true;
            for (int i = 0; i < after.Length; i++)
            {
                char c = after[i];
                if (esc) { esc = false; continue; }
                if (inStr) { if (c == '\\') esc = true; else if (c == '"') inStr = false; continue; }
                if (c == '"') { inStr = true; continue; }
                if (c == '{' || c == '[') depth++;
                else if (c == '}' || c == ']') { depth--; if (depth < 0) balanced = false; }
            }
            Check(balanced && depth == 0 && !inStr, "Perturbed multi-player JSON remains valid & structurally balanced");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        // 2. EndTurnReplanGuard5_236 anti-loop cap (max 2 per (botNetId, round))
        EndTurnReplanGuard5_236.Reset();
        bool r1 = EndTurnReplanGuard5_236.TryConsume(2UL, 1);
        bool r2 = EndTurnReplanGuard5_236.TryConsume(2UL, 1);
        bool r3 = EndTurnReplanGuard5_236.TryConsume(2UL, 1);
        bool otherRound = EndTurnReplanGuard5_236.TryConsume(2UL, 2);
        bool otherBot = EndTurnReplanGuard5_236.TryConsume(3UL, 1);
        Check(r1 && r2 && !r3, "EndTurnReplanGuard allows 2 replans per (bot, round) and blocks 3rd");
        Check(otherRound && otherBot, "EndTurnReplanGuard isolates caps by round and botNetId");

        // 3. Shop basic-card >= 5 removal urgency vs ordinary shop card / mid relic
        double urgAt5 = DeckDietPolicy5_192.RemovalUrgency(false, false, true, false, 3, 2, 5, 4, "IRONCLAD");
        double urgAt4 = DeckDietPolicy5_192.RemovalUrgency(false, false, true, false, 2, 2, 5, 4, "IRONCLAD");
        int counted = DeckDietPolicy5_192.CountBasicCardsFromIds(new string[] {
            "STRIKE_IRONCLAD", "STRIKE_IRONCLAD+", "DEFEND_IRONCLAD", "CARD.DEFEND_IRONCLAD", "STRIKE_IRONCLAD", "BASH", "INFLAME"
        });
        Check(counted == 5, "CountBasicCardsFromIds recognizes STRIKE_*/DEFEND_* with CARD. prefix and + suffix (got " + counted + ")");
        Check(urgAt5 >= 600.0 && urgAt4 == 0.0, "RemovalUrgency triggers strongly at 5 basics and stays 0 below 5");
        double nativeRemAt6 = DeckDietPolicy5_192.NativeRemovalScore(18, urgAt5, 6);
        double nativeRemLegacy = DeckDietPolicy5_192.NativeRemovalScore(18, urgAt5, 0);
        double planRemAt6 = DeckDietPolicy5_192.PlanRemovalBoost(18, urgAt5, 6);
        double planRemLegacy = DeckDietPolicy5_192.PlanRemovalBoost(18, urgAt5, 0);
        Check(nativeRemAt6 > nativeRemLegacy && nativeRemAt6 >= 90.0,
            "NativeRemovalScore with >=5 basics surges past ordinary cards/mid-relics (" + nativeRemAt6.ToString("F1") + ")");
        Check(planRemAt6 > planRemLegacy && planRemAt6 >= 70.0,
            "PlanRemovalBoost increases shop removal weight when basics >= 5 (" + planRemAt6.ToString("F1") + ")");

        // 4. DualCombatEnv THE_INSATIABLE & KNOWLEDGE_DEMON lookahead
        // THE_INSATIABLE: playing FRANTIC_ESCAPE lifts sandpitRemainingAfterSim 1 -> 2, beating ending turn at sandpit == 1 even with damage
        double insDieWithDmg = DualCombatEnv.EvaluateInsatiableLookaheadPure(1, false, 45.0);
        double insLiveWithEscape = DualCombatEnv.EvaluateInsatiableLookaheadPure(2, false, 0.0);
        double insBoardClear = DualCombatEnv.EvaluateInsatiableLookaheadPure(1, true, 45.0);
        Check(insLiveWithEscape > insDieWithDmg + 1000.0 && insDieWithDmg < -10000.0,
            "THE_INSATIABLE lookahead strongly rejects ending turn at sandpit==1 over playing FRANTIC_ESCAPE");
        Check(insBoardClear > insLiveWithEscape,
            "THE_INSATIABLE lethal clear overrides survival stall");

        // KNOWLEDGE_DEMON: R1-R3 boosts Power & Vulnerable burst over low-value pure block stall
        double kdEarlyPower = DualCombatEnv.EvaluateKnowledgeDemonLookaheadPure(1, false, 0.0, 90.0, false, 0, 0.0, false);
        double kdEarlyVuln = DualCombatEnv.EvaluateKnowledgeDemonLookaheadPure(2, false, 8.0, 0.0, true, 0, 0.0, false);
        double kdEarlyBlockStall = DualCombatEnv.EvaluateKnowledgeDemonLookaheadPure(1, false, 0.0, 0.0, false, 0, 5.0, false);
        double kdLatePower = DualCombatEnv.EvaluateKnowledgeDemonLookaheadPure(6, false, 0.0, 90.0, false, 0, 0.0, false);
        Check(kdEarlyPower > kdEarlyBlockStall && kdEarlyVuln > kdEarlyBlockStall && kdEarlyBlockStall < 0.0,
            "KNOWLEDGE_DEMON R1-R3 lookahead values scaling Power & team Vulnerable decisively above passive Defend");
        Check(kdEarlyPower > kdLatePower,
            "KNOWLEDGE_DEMON weights early R1-R3 scaling higher than late R6 scaling");

        Console.WriteLine(string.Format("RESULT: pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""


def run_cs_tests():
    scratch_bin = os.path.join(REPO, "scratch", "bin")
    os.makedirs(scratch_bin, exist_ok=True)
    cs_path = os.path.join(scratch_bin, "Test5236Runner.cs")
    exe_path = os.path.join(scratch_bin, "Test5236Runner.exe")
    rc_path = os.path.join(scratch_bin, "Test5236Runner.runtimeconfig.json")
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
    test_python_perturb_save_rng_all_blocks()
    rc = run_cs_tests()
    if rc != 0:
        raise SystemExit(rc)
    print("[ALL PASS] test_5_236.py")
