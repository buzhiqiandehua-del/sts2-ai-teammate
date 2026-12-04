import json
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


# Python-side: list_act2_snapshots prefers current_act_index >= 1 over act_index == 0 fallback
with tempfile.TemporaryDirectory() as td:
    snaps = os.path.join(td, "snaps")
    s0 = os.path.join(snaps, "snap-20261123-000001-FOOL_REGENT")
    s1 = os.path.join(snaps, "snap-20261123-000002-SILENT_IRONCLAD")
    os.makedirs(s0)
    os.makedirs(s1)
    with open(os.path.join(s0, "current_run_mp.save"), "w", encoding="utf-8") as f:
        json.dump({"current_act_index": 0, "floor_reached": 16}, f)
    with open(os.path.join(s1, "current_run_mp.save"), "w", encoding="utf-8") as f:
        json.dump({"current_act_index": 1, "floor_reached": 18}, f)

    chosen = hcr.list_act2_snapshots(snaps)
    py_check(len(chosen) == 1 and chosen[0] == s1,
             "Python list_act2_snapshots prefers true current_act_index>=1 over act=0 fallback")

with tempfile.TemporaryDirectory() as tmp:
    cs_src = os.path.join(tmp, "Test5203.cs")
    cs_exe = os.path.join(tmp, "Test5203.exe")
    with open(cs_src, "w", encoding="utf-8") as fh:
        fh.write(r'''using System;
using System.IO;
using System.Reflection;
using AiTeammate;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;

class Test5203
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

    static int RunTests()
    {
        // 1. Verify NMultiplayerLoadGameScreen has _runLobby & OnEmbarkPressed(NButton)
        var loadType = typeof(NMultiplayerLoadGameScreen);
        var fLobby = loadType.GetField("_runLobby", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        var mEmbark = loadType.GetMethod("OnEmbarkPressed", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert(fLobby != null && mEmbark != null,
            "sts2.dll NMultiplayerLoadGameScreen._runLobby and OnEmbarkPressed exist");

        // 2. Verify TryCaptureAct2Snapshot rejects current_act_index: 0 and captures once flushed to 1
        string root = Path.Combine(Path.GetTempPath(), "test_5203_" + Guid.NewGuid().ToString("N"));
        try
        {
            string savesDir = Path.Combine(root, "saves");
            string snapRoot = Path.Combine(root, "snaps");
            Directory.CreateDirectory(savesDir);
            string mpSave = Path.Combine(savesDir, "current_run_mp.save");

            Act2Snapshot5_200.ResetForNewRun();
            File.WriteAllText(mpSave, "{\"current_act_index\": 0, \"floor_reached\": 16}");
            string savedDir;
            bool capEarly = Act2Snapshot5_200.TryCaptureAct2Snapshot(1, 17, "FOOL", "REGENT", savesDir, snapRoot, out savedDir);
            Assert(!capEarly, "TryCaptureAct2Snapshot rejects stale disk save with current_act_index=0");

            File.WriteAllText(mpSave, "{\"current_act_index\": 1, \"floor_reached\": 18}");
            bool capFlushed = Act2Snapshot5_200.TryCaptureAct2Snapshot(1, 18, "FOOL", "REGENT", savesDir, snapRoot, out savedDir);
            Assert(capFlushed && !string.IsNullOrEmpty(savedDir),
                "TryCaptureAct2Snapshot captures once disk save flushes current_act_index=1");

            // 3. Multi-run rotation re-injection
            string snap2 = Path.Combine(snapRoot, "snap-20261123-999999-SILENT_DEFECT");
            Directory.CreateDirectory(snap2);
            File.WriteAllText(Path.Combine(snap2, "current_run_mp.save"), "{\"current_act_index\": 1, \"tag\": \"SNAP2\"}");

            File.Delete(mpSave);
            string inj1, inj2;
            bool ok1 = Act2Snapshot5_200.InjectNextCurriculumSnapshot(snapRoot, savesDir, out inj1);
            bool ok2 = Act2Snapshot5_200.InjectNextCurriculumSnapshot(snapRoot, savesDir, out inj2);
            Assert(ok1 && ok2 && inj1 != inj2 && File.Exists(mpSave),
                "InjectNextCurriculumSnapshot rotates across true Act 2 snapshots for run 1..N");
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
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
        os.path.join(STS2_DIR, "sts2.dll"),
        os.path.join(STS2_DIR, "GodotSharp.dll"),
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

    tmp_exe = os.path.join(STS2_DIR, "_tmp_test_5_203.exe")
    tmp_rc = os.path.join(STS2_DIR, "_tmp_test_5_203.runtimeconfig.json")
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
