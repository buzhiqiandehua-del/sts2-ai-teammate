import json
import os
import re
import subprocess
import sys

REPO = r"F:\dev\AiTeammate"
STS2_DIR = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
MOD_CS = os.path.join(REPO, "src", "TurnCoordinator.cs")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

# Static check: CheckP2EndTurnGate no longer contains legacy solver/cards-affordable blocks
with open(MOD_CS, "r", encoding="utf-8", errors="replace") as f:
    src_text = f.read()

m = re.search(r"public static bool CheckP2EndTurnGate\([\s\S]*?\n[ \t]+\}", src_text)
assert m, "CheckP2EndTurnGate not found"
gate_body = m.group(0)
for forbidden in ("cards-affordable", "solver-active", "plan-remaining-cards", "ExecutePlanEmptyRecovery", "TryFallbackGreedy"):
    assert forbidden not in gate_body, f"Forbidden legacy token '{forbidden}' found in CheckP2EndTurnGate"

CS_CODE = r"""
using System;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Entities.Players;

public class Test5222
{
    private static int _pass = 0;
    private static int _fail = 0;

    static Test5222()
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

    private static Player MakePlayer(ulong netId)
    {
        Player p = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        PropertyInfo pId = typeof(Player).GetProperty("NetId", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (pId != null && pId.CanWrite) pId.SetValue(p, netId, null);
        else
        {
            FieldInfo fId = typeof(Player).GetField("<NetId>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? typeof(Player).GetField("_netId", BindingFlags.Instance | BindingFlags.NonPublic);
            if (fId != null) fId.SetValue(p, netId);
        }
        return p;
    }

    public static int Main(string[] args)
    {
        return RunTests();
    }

    private static int RunTests()
    {
        // 1. CheckP2EndTurnGate allows P2/P3/P4 cleanly when queue is empty (no cards-affordable / solver-active block)
        Player p2 = MakePlayer(2UL);
        Player p3 = MakePlayer(3UL);
        Player p4 = MakePlayer(4UL);
        Check(TurnCoordinator.CheckP2EndTurnGate(p2, "NativeTacticalRlEngine"), "CheckP2EndTurnGate allows P2 when queue empty");
        Check(TurnCoordinator.CheckP2EndTurnGate(p3, "NativeTacticalRlEngine"), "CheckP2EndTurnGate allows P3 when queue empty");
        Check(TurnCoordinator.CheckP2EndTurnGate(p4, "NativeTacticalRlEngine"), "CheckP2EndTurnGate allows P4 when queue empty");

        // 2. Legacy solver getters & fallbacks are safe no-ops
        Check(!TurnCoordinator.IsDeploying, "TurnCoordinator.IsDeploying is false");
        Check(!TurnCoordinator.IsSolverDeploying(), "IsSolverDeploying() is false");
        Check(!TurnCoordinator.IsSolverSearching(), "IsSolverSearching() is false");
        string staleReason;
        Check(!TurnCoordinator.IsSolverGenuinelyActive(p2, 0, false, out staleReason) && staleReason == null,
            "IsSolverGenuinelyActive() returns false");
        Check(!TurnCoordinator.TryFallbackGreedy(p2), "TryFallbackGreedy() returns false");
        Check(!TurnCoordinator.TriggerP2Fallback(p2, null, "test"), "TriggerP2Fallback() returns false");

        // 3. P1 protection guardrails compile & work
        TurnCoordinator.FixedP1CombatControl = true;
        Check(!TurnCoordinator.IsFixedP1CombatControlActive(), "IsFixedP1CombatControlActive() returns false outside combat without throwing");
        Check(!ObserverMode.IsObserverOnlyActive(), "ObserverMode.IsObserverOnlyActive() callable");

        Console.WriteLine(string.Format("CSHARP_SUMMARY pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""

SCRATCH_BIN = os.path.join(REPO, "scratch", "bin")
os.makedirs(SCRATCH_BIN, exist_ok=True)
cs_path = os.path.join(SCRATCH_BIN, "Test5222.cs")
exe_path = os.path.join(SCRATCH_BIN, "Test5222.dll")
rc_path = os.path.join(SCRATCH_BIN, "Test5222.runtimeconfig.json")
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
    "/r:" + os.path.join(STS2_DIR, "System.Runtime.Serialization.Formatters.dll"),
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
