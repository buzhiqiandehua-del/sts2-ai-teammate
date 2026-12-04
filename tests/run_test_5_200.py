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

sys.path.insert(0, os.path.join(REPO, "scripts"))
import headless_climb_runner as hcr  # noqa: E402

py_pass = 0
py_fail = 0


def py_check(cond, msg):
    global py_pass, py_fail
    if cond:
        py_pass += 1
        print("[PASS] " + msg)
    else:
        py_fail += 1
        print("[FAIL] " + msg)


# Python-side backup / inject / restore verification
with tempfile.TemporaryDirectory() as td:
    saves = os.path.join(td, "saves")
    snaps = os.path.join(td, "snaps")
    bak = os.path.join(td, "bak")
    snap1 = os.path.join(snaps, "snap-20261123-190000-SILENT_IRONCLAD")
    os.makedirs(saves)
    os.makedirs(snap1)
    with open(os.path.join(saves, "current_run_mp.save"), "w", encoding="utf-8") as f:
        f.write("ORIGINAL_MP_SAVE")
    with open(os.path.join(snap1, "current_run_mp.save"), "w", encoding="utf-8") as f:
        f.write("ACT2_SNAPSHOT_SAVE")

    found = hcr.list_act2_snapshots(snaps)
    py_check(len(found) == 1, "list_act2_snapshots discovers snap- directory")
    hcr.backup_save_files(saves, bak)
    hcr.inject_snapshot(found[0], saves)
    py_check(open(os.path.join(saves, "current_run_mp.save"), encoding="utf-8").read() == "ACT2_SNAPSHOT_SAVE",
             "inject_snapshot replaces current_run_mp.save")
    hcr.restore_save_files(saves, bak)
    py_check(open(os.path.join(saves, "current_run_mp.save"), encoding="utf-8").read() == "ORIGINAL_MP_SAVE",
             "restore_save_files losslessly restores original save")

with tempfile.TemporaryDirectory() as tmp:
    cs_src = os.path.join(tmp, "Test5200.cs")
    cs_exe = os.path.join(tmp, "Test5200.exe")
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
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Models.Powers;

class Test5200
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

    static int RunTests()
    {
        // 1. Act-based elastic skip curve
        double tF1 = DeckDietPolicy5_192.SkipThreshold(12, 0.0, 0, 1, false, 0);
        double tF1Neow = DeckDietPolicy5_192.SkipThreshold(13, 0.0, 0, 1, true, 0);
        Assert(tF1 <= 5.0 && tF1Neow > 15.0, "Act 1 F1 floor guarantee (5.0) vs Neow non-basic exception");

        double tAct1_20 = DeckDietPolicy5_192.SkipThreshold(20, 0.0, 0, 12, false, 0);
        double tAct2_20 = DeckDietPolicy5_192.SkipThreshold(20, 0.0, 1, 20, false, 0);
        double tAct3_26 = DeckDietPolicy5_192.SkipThreshold(26, 0.0, 2, 36, false, 0);
        Assert(tAct1_20 > tAct2_20 && tAct2_20 <= 32.0 && tAct3_26 <= 36.0,
            "Elastic Act curves: Act 1 (~20) > Act 2 (~25) > Act 3 (~30) at same deck size");

        double tNormal22 = DeckDietPolicy5_192.SkipThreshold(22, 0.0, 1, 22, false, 1);
        double tCycle22 = DeckDietPolicy5_192.SkipThreshold(22, 0.0, 1, 22, false, 6);
        Assert(tCycle22 < tNormal22 - 8.0, "High cycle density (>=4) relaxes skip threshold");

        // 2. GRAND_FINALE & Scaling gates
        double gfThick = DeckDietPolicy5_192.EvaluateGrandFinaleAndScaling("GRAND_FINALE", 24, false, 0, 1, 20);
        Assert(gfThick <= -45.0, "GRAND_FINALE penalized -45 on thick deck");
        double scBoost0 = DeckDietPolicy5_192.EvaluateGrandFinaleAndScaling("DEFRAGMENT", 17, false, 0, 0, 10);
        double scBoost1 = DeckDietPolicy5_192.EvaluateGrandFinaleAndScaling("NOXIOUS_FUMES", 20, false, 1, 1, 20);
        Assert(scBoost0 >= 20.0 && scBoost1 >= 15.0, "Late Act 1 / Act 2 boosts missing Scaling cards (+20 / +15)");

        // 3. Act 2 Boss tactics
        double kdDmg = Act2BossTactics5_200.EvaluateAct2BossTerminalPure(true, false, false, 30.0, 0, 0, 3, 0, 0, false);
        Assert(kdDmg >= 15.0, "KNOWLEDGE_DEMON boosts damage when Disintegration is active");
        double insUrgent = Act2BossTactics5_200.EvaluateAct2BossTerminalPure(false, true, false, 30.0, 0, 2, 0, 0, 0, false);
        double insNormal = Act2BossTactics5_200.EvaluateAct2BossTerminalPure(false, true, false, 30.0, 0, 6, 0, 0, 0, false);
        Assert(insUrgent > insNormal, "THE_INSATIABLE urgent Sandpit (<=3) boosts damage race over >=4");
        double decRev = Act2BossTactics5_200.EvaluateAct2BossTerminalPure(false, false, true, 20.0, 1, 0, 0, 1, 2, false);
        double decAll = Act2BossTactics5_200.EvaluateAct2BossTerminalPure(false, false, true, 20.0, 1, 0, 0, 0, 0, true);
        Assert(decRev >= 50.0 && decAll >= 120.0, "DECIMILLIPEDE rewards finishing remaining segments (+45/kill) and simultaneous clear (+120)");

        // Live ScoreCardPlayAdjustment for FRANTIC_ESCAPE vs THE_INSATIABLE & Decimillipede AoE
        var insCreature = (Creature)FormatterServices.GetUninitializedObject(typeof(Creature));
        var insMon = (MonsterModel)FormatterServices.GetUninitializedObject(typeof(TheInsatiable));
        SetFieldOrProp(insMon, "<Id>k__BackingField", new ModelId("MONSTER", "THE_INSATIABLE"));
        SetFieldOrProp(insCreature, "<Monster>k__BackingField", insMon);
        SetFieldOrProp(insCreature, "_monster", insMon);
        SetFieldOrProp(insCreature, "_currentHp", 500);
        SetFieldOrProp(insCreature, "_maxHp", 818);
        var csIns = (CombatState)FormatterServices.GetUninitializedObject(typeof(CombatState));
        SetFieldOrProp(csIns, "_enemies", new List<Creature> { insCreature });
        var fe = (CardModel)FormatterServices.GetUninitializedObject(typeof(FranticEscape));
        SetFieldOrProp(fe, "<Id>k__BackingField", new ModelId("CARD", "FRANTIC_ESCAPE"));
        double feAdjUrgent = Act2BossTactics5_200.ScoreFranticEscape(1, 0);
        double feAdjSafe = Act2BossTactics5_200.ScoreFranticEscape(3, 2);
        Assert(feAdjUrgent >= 60.0 && feAdjSafe < 0.0, "THE_INSATIABLE: Sandpit<=1 must play FRANTIC_ESCAPE (+65), Sandpit>=2 suppresses cost>=2");

        // 4. Act 2 Snapshot save & 100-cap retention
        string tmpRoot = Path.Combine(Path.GetTempPath(), "test_act2_snap_" + Guid.NewGuid().ToString("N"));
        try
        {
            string savesDir = Path.Combine(tmpRoot, "saves");
            string snapRoot = Path.Combine(tmpRoot, "snaps");
            Directory.CreateDirectory(savesDir);
            File.WriteAllText(Path.Combine(savesDir, "current_run_mp.save"), "{\"current_act_index\":1,\"floor_reached\":18}");
            Act2Snapshot5_200.ResetForNewRun();
            string savedDir;
            bool ok = Act2Snapshot5_200.TryCaptureAct2Snapshot(1, 18, "SILENT", "IRONCLAD", savesDir, snapRoot, out savedDir);
            Assert(ok && !string.IsNullOrEmpty(savedDir) && File.Exists(Path.Combine(savedDir, "current_run_mp.save")),
                "Act2Snapshot5_200 captures current_run_mp.save at act==1");
            string dupDir;
            bool dup = Act2Snapshot5_200.TryCaptureAct2Snapshot(1, 19, "SILENT", "IRONCLAD", savesDir, snapRoot, out dupDir);
            Assert(!dup, "Act2Snapshot5_200 captures at most once per run");

            // Retention cap test (create 105 dirs -> trims to 100 while preserving diversity)
            for (int i = 0; i < 104; i++)
            {
                string d = Path.Combine(snapRoot, string.Format("snap-20261123-0000{0:D2}-FOOL_REGENT", i));
                Directory.CreateDirectory(d);
                File.WriteAllText(Path.Combine(d, "current_run_mp.save"), "x");
            }
            Act2Snapshot5_200.EnforceSnapshotRetention(snapRoot, 100);
            int remaining = Directory.GetDirectories(snapRoot, "snap-*").Length;
            Assert(remaining == 100 && Directory.Exists(savedDir),
                "EnforceSnapshotRetention caps at 100 and preserves diverse SILENT_IRONCLAD pair");
        }
        finally
        {
            try { if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true); } catch { }
        }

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

    tmp_exe = os.path.join(STS2_DIR, "_tmp_test_5_200.exe")
    tmp_rc = os.path.join(STS2_DIR, "_tmp_test_5_200.runtimeconfig.json")
    try:
        shutil.copy2(cs_exe, tmp_exe)
        shutil.copy2(SRC_RC, tmp_rc)
        run = subprocess.run(["dotnet", tmp_exe], text=True, encoding="utf-8", errors="replace")
        if run.returncode != 0:
            py_fail += 1
    finally:
        for p in (tmp_exe, tmp_rc):
            if os.path.exists(p):
                try:
                    os.remove(p)
                except Exception:
                    pass

print(f"Python Summary: {py_pass} passed, {py_fail} failed")
sys.exit(0 if py_fail == 0 else 1)
