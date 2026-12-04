import json
import os
import subprocess
import sys

REPO = r"F:\dev\AiTeammate"
STS2_DIR = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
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


# Source-level checks
mod_src = open(os.path.join(REPO, "src", "AiTeammateMod.cs"), encoding="utf-8").read()
duo_src = open(os.path.join(REPO, "src", "LocalDuoHost.cs"), encoding="utf-8").read()
sq_src = open(os.path.join(REPO, "src", "LocalSquadManager5_209.cs"), encoding="utf-8").read()

check("if (!LocalSquadManager5_209.IsAiBot(player)) return true;" in mod_src,
      "CardSelectFromChooseABundleScreenPatch uses IsAiBot(player)")
check("if (card.Owner == null) card.Owner = player;" in mod_src,
      "CardSelectFromChooseABundleScreenPatch assigns card.Owner = player")
check("if (LocalSquadManager5_209.IsAiBotNetId(endedOwner))" in mod_src,
      "OnEndedTurnLocallyPostfix uses IsAiBotNetId")
check("RefreshP1EndTurnButtonState" in mod_src and "RefreshP1EndTurnButtonState" in duo_src,
      "NEndTurnButton state refresh wired in AiTeammateMod and LocalDuoHost")
check("if (ShouldUseMultiBotSerialEngine() || IsPureNativeMode() || LocalSquadManager5_209.IsMultiAiSquad()) return;" in mod_src,
      "Legacy CombatSolver recalc/stall monitor short-circuited in native/multi-bot mode")
check("_cachedBotCombatPlans" in duo_src,
      "TickP2NativeCombat caches per-bot combat plans")
check("12000L" in duo_src and "HasPlayableVulnerableCard" in duo_src,
      "TickP2NativeCombat waits up to 12000ms for human P1 Vulnerable card")
check("PickNextActiveBotRoundRobin" in sq_src,
      "LocalSquadManager5_209 implements Round-Robin combat bot selection")

CS_CODE = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;

public class Test5215
{
    private static int _pass = 0;
    private static int _fail = 0;

    static Test5215()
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

    private static CardModel MakeDummyCard(Type cardType, string entry)
    {
        CardModel c = (CardModel)FormatterServices.GetUninitializedObject(cardType);
        ModelId mid = new ModelId("CARD", entry);
        FieldInfo fId = typeof(AbstractModel).GetField("_id", BindingFlags.Instance | BindingFlags.NonPublic);
        if (fId != null) fId.SetValue(c, mid);
        else
        {
            FieldInfo autoId = typeof(AbstractModel).GetField("<Id>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
            if (autoId != null) autoId.SetValue(c, mid);
        }
        return c;
    }

    public static int Main(string[] args)
    {
        return RunTests();
    }

    private static int RunTests()
    {
        // 1. ClampScrollboxBundleIndex: valid range [0, bundleCount-1]
        Check(LocalDuoHost.ClampScrollboxBundleIndex(0, 3) == 0, "Bundle clamp 0/3 -> 0");
        Check(LocalDuoHost.ClampScrollboxBundleIndex(2, 3) == 2, "Bundle clamp 2/3 -> 2");
        Check(LocalDuoHost.ClampScrollboxBundleIndex(7, 3) == 2, "Bundle clamp 7/3 -> 2 (flattened card index clamped)");
        Check(LocalDuoHost.ClampScrollboxBundleIndex(-1, 3) == 0, "Bundle clamp -1/3 -> 0");
        Check(LocalDuoHost.ClampScrollboxBundleIndex(5, 0) == 0, "Bundle clamp 5/0 -> 0");

        // 2. IsManagedBotNetId / IsAiBotNetId coverage for P2, P3, P4 and ObserverMode guard
        Check(!LocalSquadManager5_209.IsManagedBotNetId(1UL, 4, true, false), "P1 is never AI bot");
        Check(LocalSquadManager5_209.IsManagedBotNetId(2UL, 4, true, false), "P2 is AI bot in 4P");
        Check(LocalSquadManager5_209.IsManagedBotNetId(3UL, 4, true, false), "P3 is AI bot in 4P");
        Check(LocalSquadManager5_209.IsManagedBotNetId(4UL, 4, true, false), "P4 is AI bot in 4P");
        Check(!LocalSquadManager5_209.IsManagedBotNetId(3UL, 4, true, true), "ObserverMode blocks P3 AI control");

        // 3. Round-Robin order: P2 -> P3 -> P4 -> P2, skipping dead/ready
        var snaps = new List<LocalSquadManager5_209.BotTurnSnapshot>
        {
            new LocalSquadManager5_209.BotTurnSnapshot { NetId = 2UL, IsAlive = true, IsReadyToEndTurn = false },
            new LocalSquadManager5_209.BotTurnSnapshot { NetId = 3UL, IsAlive = true, IsReadyToEndTurn = false },
            new LocalSquadManager5_209.BotTurnSnapshot { NetId = 4UL, IsAlive = true, IsReadyToEndTurn = false },
        };
        ulong r1 = LocalSquadManager5_209.PickNextActiveBotRoundRobin(snaps, 0UL);
        ulong r2 = LocalSquadManager5_209.PickNextActiveBotRoundRobin(snaps, r1);
        ulong r3 = LocalSquadManager5_209.PickNextActiveBotRoundRobin(snaps, r2);
        ulong r4 = LocalSquadManager5_209.PickNextActiveBotRoundRobin(snaps, r3);
        Check(r1 == 2UL && r2 == 3UL && r3 == 4UL && r4 == 2UL,
            "Round-Robin cycles P2 -> P3 -> P4 -> P2");

        snaps[1] = new LocalSquadManager5_209.BotTurnSnapshot { NetId = 3UL, IsAlive = true, IsReadyToEndTurn = true };
        Check(LocalSquadManager5_209.PickNextActiveBotRoundRobin(snaps, 2UL) == 4UL,
            "Round-Robin skips ready P3 and picks P4");

        // 4. Vulnerable card detection across classes
        CardModel bash = MakeDummyCard(typeof(Bash), "BASH");
        CardModel uppercut = MakeDummyCard(typeof(Uppercut), "UPPERCUT");
        CardModel crush = MakeDummyCard(typeof(CrushUnder), "CRUSH_UNDER");
        CardModel strike = MakeDummyCard(typeof(StrikeIronclad), "STRIKE_IRONCLAD");
        Check(LocalDuoHost.IsCardApplyingVulnerable(bash), "Bash detected as Vulnerable card");
        Check(LocalDuoHost.IsCardApplyingVulnerable(uppercut), "Uppercut detected as Vulnerable card");
        Check(LocalDuoHost.IsCardApplyingVulnerable(crush), "CrushUnder detected as Vulnerable card");
        Check(!LocalDuoHost.IsCardApplyingVulnerable(strike), "Strike is NOT a Vulnerable card");

        Console.WriteLine(string.Format("CSHARP_SUMMARY pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""

SCRATCH_BIN = os.path.join(REPO, "scratch", "bin")
cs_path = os.path.join(SCRATCH_BIN, "Test5215.cs")
exe_path = os.path.join(SCRATCH_BIN, "Test5215.dll")
rc_path = os.path.join(SCRATCH_BIN, "Test5215.runtimeconfig.json")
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
if r_res.returncode != 0 or py_fail > 0:
    sys.exit(1)

print("ALL_5_215_TESTS_PASSED")
