import json
import os
import subprocess
import sys

REPO = r"F:\dev\AiTeammate"
STS2_DIR = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

CS_CODE = r"""
using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using AiTeammate;

public class Test5220
{
    private static int _pass = 0;
    private static int _fail = 0;

    static Test5220()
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunTests()
    {
        Check(AiTeammateUiToggleOverlay.DefaultCollapsed, "AiTeammateUiToggleOverlay.DefaultCollapsed is true");
        Check(AiTeammateUiToggleOverlay.IsCollapsedForTesting, "AiTeammateUiToggleOverlay.IsCollapsedForTesting is true before init");
        Check(AiTeammateUiToggleOverlay.SupportedToggleButtons != null && AiTeammateUiToggleOverlay.SupportedToggleButtons.Length == 4,
            "AiTeammateUiToggleOverlay exposes 4 toggle buttons (#5.226 includes perf mode)");

        Type overlayType = typeof(AiTeammateUiToggleOverlay);
        Check(overlayType.GetField("_btnSolver", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public) == null,
            "_btnSolver field removed from AiTeammateUiToggleOverlay");
        Check(overlayType.GetField("_btnLmc", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public) == null,
            "_btnLmc field removed from AiTeammateUiToggleOverlay");
        Check(overlayType.GetMethod("ToggleSolverUi", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) == null,
            "ToggleSolverUi method removed");
        Check(overlayType.GetMethod("ToggleLmcUi", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) == null,
            "ToggleLmcUi method removed");

        // 2. FindLiveSpireStrategistAssembly() always returns null, zero disk/AppDomain probe, zero log
        int beforeProbes = FlowCoordinator.SpireStrategistProbeCount;
        for (int i = 0; i < 100; i++)
        {
            Assembly asm = FlowCoordinator.FindLiveSpireStrategistAssembly();
            if (asm != null)
            {
                Check(false, "FindLiveSpireStrategistAssembly returned non-null on iteration " + i);
                break;
            }
        }
        Check(FlowCoordinator.FindLiveSpireStrategistAssembly() == null, "FindLiveSpireStrategistAssembly() returns null");
        Check(!FlowCoordinator.SpireStrategistAvailable, "SpireStrategistAvailable remains false");
        Check(FlowCoordinator.SpireStrategistProbeCount == beforeProbes,
            "FindLiveSpireStrategistAssembly() performs zero probes (delta=0)");

        // 3. KickSolverRecalculation is a safe no-op
        bool kickThrew = false;
        try
        {
            TurnCoordinator.KickSolverRecalculation(null, "unit-test-5-220");
            TurnCoordinator.KickSolverRecalculation(null, "solver-search-aborted");
        }
        catch (Exception ex)
        {
            kickThrew = true;
            Console.WriteLine("[ERR] KickSolverRecalculation threw: " + ex);
        }
        Check(!kickThrew, "KickSolverRecalculation(null, ...) is a safe no-op without throwing");

        // 4. CheckSolverStallWatchdog is a safe no-op when uninitialized/native
        bool wdThrew = false;
        try
        {
            TurnCoordinator.CheckSolverStallWatchdog(DateTime.UtcNow);
        }
        catch (Exception ex)
        {
            wdThrew = true;
            Console.WriteLine("[ERR] CheckSolverStallWatchdog threw: " + ex);
        }
        Check(!wdThrew, "CheckSolverStallWatchdog is a safe no-op without throwing");

        Console.WriteLine(string.Format("CSHARP_SUMMARY pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""

SCRATCH_BIN = os.path.join(REPO, "scratch", "bin")
os.makedirs(SCRATCH_BIN, exist_ok=True)
cs_path = os.path.join(SCRATCH_BIN, "Test5220.cs")
exe_path = os.path.join(SCRATCH_BIN, "Test5220.dll")
rc_path = os.path.join(SCRATCH_BIN, "Test5220.runtimeconfig.json")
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
