import json
import os
import subprocess
import sys

REPO = r"F:\dev\AiTeammate"
STS2_DIR = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
MOD_SETTINGS = os.path.join(REPO, "mod", "aiteammate_settings.json")
GAME_SETTINGS = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate\aiteammate_settings.json"
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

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


# 1. Settings check: useNativeCombatEngine == true in both mod\ and mods\AiTeammate\
with open(MOD_SETTINGS, "r", encoding="utf-8") as f:
    ms = json.load(f)
with open(GAME_SETTINGS, "r", encoding="utf-8") as f:
    gs = json.load(f)
check(ms.get("useNativeCombatEngine") is True, "mod/aiteammate_settings.json useNativeCombatEngine == true")
check(gs.get("useNativeCombatEngine") is True, "mods/AiTeammate/aiteammate_settings.json useNativeCombatEngine == true")

# 2. Source-level audit: Tick() drives TickP2NativeCombat when !IsAutoClimbP1Active & ShouldUseMultiBotSerialEngine
duo_src = open(os.path.join(REPO, "src", "LocalDuoHost.cs"), encoding="utf-8").read()
mod_src = open(os.path.join(REPO, "src", "AiTeammateMod.cs"), encoding="utf-8").read()
check("if (!IsAutoClimbP1Active && TurnCoordinator.ShouldUseMultiBotSerialEngine())" in duo_src,
      "LocalDuoHost.Tick() routes normal rendered LocalDuoHost play to TickP2NativeCombat")
check("if (ShouldUseMultiBotSerialEngine()) return false;" in mod_src,
      "TryFallbackGreedy disabled when ShouldUseMultiBotSerialEngine() is true")
check("if (ShouldUseMultiBotSerialEngine()) return;" in mod_src,
      "ForceEndTurnForPlayer2 disabled when ShouldUseMultiBotSerialEngine() is true")

# 3. C# offline verification
CS_CODE = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using AiTeammate;

public class Test5214
{
    private static int _pass = 0;
    private static int _fail = 0;

    static Test5214()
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
        // 1. Even with UseNativeCombatEngine=false, LocalDuoHost active + !ObserverMode => ShouldUseMultiBotSerialEngine == true
        bool prevNative = TurnCoordinator.UseNativeCombatEngine;
        TurnCoordinator.UseNativeCombatEngine = false;
        Check(TurnCoordinator.ShouldUseMultiBotSerialEngine(true, false),
            "LocalDuoHost active forces multi-bot serial engine even when useNativeCombatEngine=false");
        Check(!TurnCoordinator.ShouldUseMultiBotSerialEngine(true, true),
            "ObserverMode blocks multi-bot serial engine (zero intrusion)");
        Check(!TurnCoordinator.ShouldUseMultiBotSerialEngine(false, false),
            "Non-LocalDuoHost does not force multi-bot serial engine");
        TurnCoordinator.UseNativeCombatEngine = prevNative;

        // 2. Serial pipeline order Bot 2 -> Bot 3 -> Bot 4 (and never skips unacted Bot 2)
        var snaps = new List<LocalSquadManager5_209.BotTurnSnapshot>
        {
            new LocalSquadManager5_209.BotTurnSnapshot { NetId = 2UL, IsAlive = true, IsReadyToEndTurn = false },
            new LocalSquadManager5_209.BotTurnSnapshot { NetId = 3UL, IsAlive = true, IsReadyToEndTurn = false },
            new LocalSquadManager5_209.BotTurnSnapshot { NetId = 4UL, IsAlive = true, IsReadyToEndTurn = false },
        };
        Check(LocalSquadManager5_209.PickNextActiveBot(snaps, 0UL) == 2UL, "4P serial turn starts at Bot 2");
        Check(LocalSquadManager5_209.PickNextActiveBot(snaps, 2UL) == 2UL, "Bot 2 keeps turn until it ends turn");
        snaps[0] = new LocalSquadManager5_209.BotTurnSnapshot { NetId = 2UL, IsAlive = true, IsReadyToEndTurn = true };
        Check(LocalSquadManager5_209.PickNextActiveBot(snaps, 2UL) == 3UL, "Advances from Bot 2 to Bot 3");
        snaps[1] = new LocalSquadManager5_209.BotTurnSnapshot { NetId = 3UL, IsAlive = true, IsReadyToEndTurn = true };
        Check(LocalSquadManager5_209.PickNextActiveBot(snaps, 3UL) == 4UL, "Advances from Bot 3 to Bot 4");
        snaps[2] = new LocalSquadManager5_209.BotTurnSnapshot { NetId = 4UL, IsAlive = true, IsReadyToEndTurn = true };
        Check(LocalSquadManager5_209.PickNextActiveBot(snaps, 4UL) == 0UL, "All bots done -> 0");

        // 3. TryFallbackGreedy is blocked when ShouldUseMultiBotSerialEngine() is active (even if UseNativeCombatEngine=false)
        // Verify via TryFallbackGreedy(null) returning false cleanly without throwing
        Check(!TurnCoordinator.TryFallbackGreedy(null), "TryFallbackGreedy(null) returns false cleanly");

        Console.WriteLine(string.Format("CSHARP_SUMMARY pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""

SCRATCH_BIN = os.path.join(REPO, "scratch", "bin")
cs_path = os.path.join(SCRATCH_BIN, "Test5214.cs")
exe_path = os.path.join(SCRATCH_BIN, "Test5214.dll")
rc_path = os.path.join(SCRATCH_BIN, "Test5214.runtimeconfig.json")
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
if r_res.returncode != 0 or py_fail > 0:
    sys.exit(1)

print("ALL_5_214_TESTS_PASSED")
