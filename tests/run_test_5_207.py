import json
import os
import subprocess
import sys
import tempfile

REPO = r"F:\dev\AiTeammate"
STS2_DIR = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

sys.path.insert(0, os.path.join(REPO, "scripts", "rl_worker"))
import train_from_traces as tft  # noqa: E402
import train_deepsets_draft as tdd  # noqa: E402

py_pass = 0
py_fail = 0


def check(cond, msg):
    global py_pass, py_fail
    if cond:
        py_pass += 1
        print("[PASS] " + msg)
    else:
        py_fail += 1
        print("[FAIL] " + msg)


# 1. Zero-intrusion source audit of ObserverMacroRecorder5_207.cs
obs_src = open(os.path.join(REPO, "src", "ObserverMacroRecorder5_207.cs"), encoding="utf-8").read()
check("HarmonyPrefix" not in obs_src, "ObserverMacroRecorder5_207.cs has zero HarmonyPrefix")
check("LocalContext." not in obs_src, "ObserverMacroRecorder5_207.cs never touches LocalContext")
check("ref __result" not in obs_src and "__result =" not in obs_src, "ObserverMacroRecorder5_207.cs never mutates __result")
check("harmony.Patch(m, null, new HarmonyMethod(post))" in obs_src, "ObserverMacroRecorder5_207.cs registers Postfix-only patches")
check("EngineLive" not in obs_src, "ObserverMacroRecorder5_207.cs never uses EngineLive")
btr_src = open(os.path.join(REPO, "src", "BattleTraceRecorder.cs"), encoding="utf-8").read()
check("&& !HeadlessClimbRuntime.EngineLive" not in btr_src, "BattleTraceRecorder.cs HumanMacroArchive mirror never uses !EngineLive")
check("&& !HeadlessClimbRuntime.IsHeadlessActive" in btr_src, "BattleTraceRecorder.cs HumanMacroArchive mirror uses !IsHeadlessActive")

# 2. Trainer HumanMacroArchive dedup + 2.5x human_observer weight + fail-open empty check
with tempfile.TemporaryDirectory() as td:
    macro_dir = os.path.join(td, "MacroTraces")
    arch_dir = os.path.join(macro_dir, "HumanMacroArchive")
    os.makedirs(arch_dir)

    # Empty HumanMacroArchive -> fail-open []
    check(tdd.load_human_macro_samples(macro_dir, {}) == [], "train_deepsets_draft fail-open on empty HumanMacroArchive")

    fname = "macro-20261124-180000.jsonl"
    sample_records = [
        {
            "ts": "2026-11-24T10:00:00Z", "floor": 5, "act": 0, "player": "P1",
            "decision_kind": "card_reward", "p1_char": "SILENT", "p2_char": "IRONCLAD",
            "p1_hp": 62, "p1_max_hp": 70, "p2_hp": 72, "p2_max_hp": 80, "gold": 99,
            "candidates": ["NOXIOUS_FUMES+0", "BACKFLIP+0", "DEFLECT+0"],
            "chosen": "NOXIOUS_FUMES+0", "source": "human_observer",
            "self_deck": ["STRIKE_SILENT+0", "DEFEND_SILENT+0", "SURVIVOR+0"],
            "ally_deck": ["STRIKE_IRONCLAD+0", "BASH+0"],
            "self_relics": ["RING_OF_THE_SNAKE"], "ally_relics": ["BURNING_BLOOD"],
        },
        {
            "ts": "2026-11-24T10:05:00Z", "floor": 10, "act": 0, "player": "P1",
            "decision_kind": "rest_site", "p1_char": "SILENT", "p2_char": "IRONCLAD",
            "p1_hp": 58, "p1_max_hp": 70, "p2_hp": 70, "p2_max_hp": 80, "gold": 120,
            "candidates": ["REST", "SMITH"], "chosen": "SMITH", "source": "human_observer",
        },
        {
            "ts": "2026-11-24T10:08:00Z", "floor": 12, "act": 0, "player": "P1",
            "decision_kind": "card_removal", "p1_char": "SILENT", "p2_char": "IRONCLAD",
            "p1_hp": 58, "p1_max_hp": 70, "p2_hp": 70, "p2_max_hp": 80, "gold": 45,
            "candidates": ["card_removal"], "chosen": "card_removal", "source": "human_observer",
        },
        {
            "ts": "2026-11-24T10:12:00Z", "floor": 16, "act": 0, "player": "P1",
            "decision_kind": "relic_choice", "p1_char": "SILENT", "p2_char": "IRONCLAD",
            "p1_hp": 50, "p1_max_hp": 70, "p2_hp": 65, "p2_max_hp": 80, "gold": 150,
            "candidates": ["SOZU", "BLACK_STAR"], "chosen": "relic:BLACK_STAR", "source": "human_observer",
        },
        {
            "ts": "2026-11-24T10:40:00Z", "floor": 50, "act": 2, "player": "P1",
            "decision_kind": "run_end", "p1_char": "SILENT", "p2_char": "IRONCLAD",
            "p1_hp": 50, "p1_max_hp": 70, "p2_hp": 65, "p2_max_hp": 80, "gold": 200,
            "candidates": ["win"], "chosen": "win", "source": "human_observer",
            "max_act": 2, "max_floor": 50,
        },
    ]

    arch_path = os.path.join(arch_dir, fname)
    top_path = os.path.join(macro_dir, fname)
    with open(arch_path, "w", encoding="utf-8") as fh:
        for rec in sample_records:
            fh.write(json.dumps(rec) + "\n")
    with open(top_path, "w", encoding="utf-8") as fh:
        fh.write(json.dumps(sample_records[0]) + "\n")

    deduped = tft.collect_dedup_macro_files(macro_dir)
    check(len(deduped) == 1 and os.path.normpath(deduped[0]) == os.path.normpath(arch_path),
          "train_from_traces deduplicates MacroTraces preferring HumanMacroArchive")
    check(abs(tft.human_demo_weight(sample_records[0], True) - 2.5) < 1e-6,
          "train_from_traces assigns 2.5x weight to human_observer records")

    ds_samples = tdd.load_human_macro_samples(macro_dir, {})
    check(len(ds_samples) == 1 and abs(ds_samples[0]["w"] - 2.5) < 1e-6 and ds_samples[0]["human"] is True,
          "train_deepsets_draft loads HumanMacroArchive card_reward with 2.5x weight")

# 3. C#-side archive mirror + UTF-8 no-BOM verification
CS_CODE = r"""
using System;
using System.IO;
using System.Reflection;
using AiTeammate;

public class Test5207
{
    private static int _pass = 0;
    private static int _fail = 0;

    static Test5207()
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs args)
        {
            string name = new AssemblyName(args.Name).Name + ".dll";
            string p = Path.Combine(@"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64", name);
            if (File.Exists(p)) return Assembly.LoadFrom(p);
            return null;
        };
    }

    private static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[PASS] " + msg); }
        else { _fail++; Console.WriteLine("[FAIL] " + msg); }
    }

    public static int Main(string[] args)
    {
        return RunTests();
    }

    private static int RunTests()
    {
        string tmp = Path.Combine(Path.GetTempPath(), "test_5_207_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            string line = MacroTraceRecorder.FormatMacroRecordJson(
                "2026-11-24T10:00:00Z", 5, 0, "P1", "card_reward",
                "SILENT", "IRONCLAD", 60, 70, 72, 80, 99,
                new string[] { "BACKFLIP+0", "DEFLECT+0" }, "BACKFLIP+0", "human_observer");
            bool ok = ObserverMacroRecorder5_207.MirrorHumanMacroLineToArchive("macro-test.jsonl", line, tmp);
            string dst = Path.Combine(tmp, "macro-test.jsonl");
            byte[] raw = File.ReadAllBytes(dst);
            bool noBom = raw.Length >= 3 && !(raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF);
            Check(ok && File.Exists(dst) && noBom, "MirrorHumanMacroLineToArchive writes UTF-8 without BOM");
            Check(line.Contains("\"source\":\"human_observer\""), "FormatMacroRecordJson preserves source=human_observer");

            // #5.211: EngineLive=true in real rendered game with IsHeadlessActive==false must allow observer recording
            bool prevObsRaw = ObserverMode.ObserverOnlyModeRaw;
            bool prevEngineLive = HeadlessClimbRuntime.EngineLive;
            try
            {
                ObserverMode.ObserverOnlyModeRaw = true;
                HeadlessClimbRuntime.EngineLive = true;
                Check(!HeadlessClimbRuntime.IsHeadlessActive, "IsHeadlessActive is false when only EngineLive=true");
                Check(ObserverMacroRecorder5_207.IsObserverRecordingActive(),
                    "IsObserverRecordingActive() is true when ObserverMode active + EngineLive=true + IsHeadlessActive=false");
                ObserverMode.ObserverOnlyModeRaw = false;
                Check(!ObserverMacroRecorder5_207.IsObserverRecordingActive(),
                    "IsObserverRecordingActive() is false when ObserverMode inactive");
            }
            finally
            {
                ObserverMode.ObserverOnlyModeRaw = prevObsRaw;
                HeadlessClimbRuntime.EngineLive = prevEngineLive;
            }
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
        Console.WriteLine(string.Format("CSHARP_SUMMARY pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""

SCRATCH_BIN = os.path.join(REPO, "scratch", "bin")
cs_path = os.path.join(SCRATCH_BIN, "Test5207.cs")
exe_path = os.path.join(SCRATCH_BIN, "Test5207.dll")
rc_path = os.path.join(SCRATCH_BIN, "Test5207.runtimeconfig.json")
with open(cs_path, "w", encoding="utf-8") as f:
    f.write(CS_CODE)
with open(rc_path, "w", encoding="utf-8") as f:
    json.dump({
        "runtimeOptions": {
            "tfm": "net10.0",
            "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
            "additionalProbingPaths": [STS2_DIR, SCRATCH_BIN],
        }
    }, f)

cmd = [
    CSC, "/nologo", "/nostdlib+", "/target:exe", "/out:" + exe_path,
    "/r:" + os.path.join(STS2_DIR, "mscorlib.dll"),
    "/r:" + os.path.join(STS2_DIR, "netstandard.dll"),
    "/r:" + os.path.join(STS2_DIR, "System.Private.CoreLib.dll"),
    "/r:" + os.path.join(STS2_DIR, "System.Runtime.dll"),
    "/r:" + os.path.join(STS2_DIR, "System.Console.dll"),
    "/r:" + MOD_DLL,
    "/r:" + os.path.join(STS2_DIR, "sts2.dll"),
    cs_path,
]
c_res = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
if c_res.returncode != 0:
    print(c_res.stdout)
    print(c_res.stderr)
    sys.exit(1)

r_res = subprocess.run(["dotnet", exe_path], capture_output=True, text=True, encoding="utf-8", errors="replace")
print(r_res.stdout)
if r_res.stderr:
    print(r_res.stderr)
if r_res.returncode != 0 or py_fail > 0:
    sys.exit(1)

print("ALL_5_207_TESTS_PASSED")
