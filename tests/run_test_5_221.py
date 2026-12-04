import json
import os
import subprocess
import sys

REPO = r"F:\dev\AiTeammate"
STS2_DIR = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
MOD_CS = os.path.join(REPO, "src", "AiTeammateMod.cs")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

# Static check: 0 occurrences of strategist-eval-error across split source files
for fname in ("AiTeammateMod.cs", "TurnCoordinator.cs", "FlowAndRoomPatches.cs", "AiTeammateUiOverlays.cs"):
    with open(os.path.join(REPO, "src", fname), "r", encoding="utf-8", errors="replace") as f:
        src_text = f.read()
    assert src_text.count("strategist-eval-error") == 0, f"strategist-eval-error still present in {fname}"

CS_CODE = r"""
using System;
using System.IO;
using System.Reflection;
using AiTeammate;

public class Test5221
{
    private static int _pass = 0;
    private static int _fail = 0;

    static Test5221()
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
        // 1. TryEvaluateEventViaStrategist short-circuits to false cleanly
        int idx;
        string pickId, src, reason;
        bool evRes = FlowCoordinator.TryEvaluateEventViaStrategist(null, null, null, false, out idx, out pickId, out src, out reason);
        Check(!evRes && idx == -1, "TryEvaluateEventViaStrategist returns false cleanly");

        // 2. ApplyCombatSolverUiVisibility & ApplyLocalMultiControlUiVisibility are safe no-ops
        bool uiThrew = false;
        try
        {
            FlowCoordinator.ApplyCombatSolverUiVisibility("unit-test-5-221");
            FlowCoordinator.ApplyLocalMultiControlUiVisibility("unit-test-5-221");
        }
        catch (Exception ex)
        {
            uiThrew = true;
            Console.WriteLine("[ERR] UI visibility stub threw: " + ex);
        }
        Check(!uiThrew, "ApplyCombatSolverUiVisibility & ApplyLocalMultiControlUiVisibility are safe no-ops");

        // 3. Native EventDecisionEvaluator & DeepSets/CrossAttn remain intact
        Check(typeof(EventDecisionEvaluator) != null, "EventDecisionEvaluator type present");
        Check(typeof(DeckDeepSetsEvaluator5_195) != null, "DeckDeepSetsEvaluator5_195 type present");
        Check(typeof(CrossAttnDraftEvaluator5_208) != null, "CrossAttnDraftEvaluator5_208 type present");
        Check(typeof(LearnedValueStore) != null, "LearnedValueStore type present");

        // 4. #5.220 invariants still hold
        Check(AiTeammateUiToggleOverlay.DefaultCollapsed, "AiTeammateUiToggleOverlay.DefaultCollapsed is true");
        Check(FlowCoordinator.FindLiveSpireStrategistAssembly() == null, "FindLiveSpireStrategistAssembly() returns null");

        Console.WriteLine(string.Format("CSHARP_SUMMARY pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""

SCRATCH_BIN = os.path.join(REPO, "scratch", "bin")
os.makedirs(SCRATCH_BIN, exist_ok=True)
cs_path = os.path.join(SCRATCH_BIN, "Test5221.cs")
exe_path = os.path.join(SCRATCH_BIN, "Test5221.dll")
rc_path = os.path.join(SCRATCH_BIN, "Test5221.runtimeconfig.json")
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
    CSC, "/nologo", "/noconfig", "/nostdlib+", "/target:exe", "/out:" + exe_path,
    "/r:" + os.path.join(STS2_DIR, "mscorlib.dll"),
    "/r:" + os.path.join(STS2_DIR, "netstandard.dll"),
    "/r:" + os.path.join(STS2_DIR, "System.Private.CoreLib.dll"),
    "/r:" + os.path.join(STS2_DIR, "System.Runtime.dll"),
    "/r:" + os.path.join(STS2_DIR, "System.Collections.dll"),
    "/r:" + os.path.join(STS2_DIR, "System.Console.dll"),
    "/r:" + os.path.join(STS2_DIR, "GodotSharp.dll"),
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
sys.exit(r_res.returncode)
