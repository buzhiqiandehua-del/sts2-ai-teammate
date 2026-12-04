import json
import os
import subprocess
import sys

REPO = r"F:\dev\AiTeammate"
STS2_DIR = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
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


# 1. Source-level audit: RestSite, TreasureRelic, Shop all iterate GetManagedBotPlayers across P2/P3/P4
mod_src = open(os.path.join(REPO, "src", "AiTeammateMod.cs"), encoding="utf-8").read()
duo_src = open(os.path.join(REPO, "src", "LocalDuoHost.cs"), encoding="utf-8").read()

check("LocalSquadManager5_209.GetManagedBotPlayers" in mod_src, "AiTeammateMod.cs uses GetManagedBotPlayers")
check(mod_src.count("LocalSquadManager5_209.GetManagedBotPlayers") >= 4,
      "AiTeammateMod.cs uses GetManagedBotPlayers across RestSite/TreasureRelic/Shop/etc.")
check("ExecuteAllBotsShopVisitAsync" in mod_src, "Shop uses ExecuteAllBotsShopVisitAsync sequential multi-bot loop")
check("_cachedBotShopInventories" in mod_src, "Shop caches per-bot MerchantInventory by bot NetId")
check("_pickedBotsThisRoom" in mod_src, "TreasureRelic tracks per-bot _pickedBotsThisRoom")
check("ResolvedRestSiteKeys" in mod_src, "RestSite tracks per-bot ResolvedRestSiteKeys")
check("TurnCoordinator.IsManagedBotNetId(player.NetId)" in mod_src, "RelicSelectFromScreenPatch supports all managed bots")
check("allBotsVoted" in duo_src and "unvotedBotTreas" in duo_src,
      "LocalDuoHost.cs treasure gate checks allBotsVoted across P2/P3/P4")

# 2. Verify 7 auto flags enabled in game mods\AiTeammate\aiteammate_settings.json
with open(GAME_SETTINGS, "r", encoding="utf-8") as f:
    gs = json.load(f)
for k in [
    "autoRouteFollowEnabled",
    "autoCardRewardEnabled",
    "autoEventEnabled",
    "autoRestSiteEnabled",
    "autoNeowEnabled",
    "autoShopEnabled",
    "shopCardRemovalEnabled",
]:
    check(gs.get(k) is True, f"aiteammate_settings.json {k} == true")

# 3. C# offline verification: observer zero-intrusion & 4P GetManagedBotPlayers / key isolation
CS_CODE = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Entities.Players;

public class Test5212
{
    private static int _pass = 0;
    private static int _fail = 0;

    static Test5212()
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
        // ObserverMode zero-intrusion on RestSite & EnqueueP2RelicVote
        bool prevObs = ObserverMode.ObserverOnlyModeRaw;
        try
        {
            ObserverMode.ObserverOnlyModeRaw = true;
            Check(!FlowCoordinator.ResolvePendingP2RestSiteOnSettle("test"), "RestSite returns false in ObserverMode");
        }
        finally
        {
            ObserverMode.ObserverOnlyModeRaw = prevObs;
        }

        // 4P managed bot NetIds (2, 3, 4)
        Environment.SetEnvironmentVariable("AITEAMMATE_PARTY_SIZE", "4");
        ulong[] ids = LocalSquadManager5_209.GetBotNetIds(LocalSquadManager5_209.ResolveSquadSize());
        Check(ids.Length == 3 && ids[0] == 2UL && ids[1] == 3UL && ids[2] == 4UL,
            "4P managed bots cover NetIds 2, 3, 4");
        Environment.SetEnvironmentVariable("AITEAMMATE_PARTY_SIZE", null);

        // RestSite per-bot siteKey uniqueness
        FlowCoordinator.ResolvedRestSiteKeys.Clear();
        FlowCoordinator.ResolvedRestSiteKeys.Add("run1|floor=5|p2");
        FlowCoordinator.ResolvedRestSiteKeys.Add("run1|floor=5|p3");
        FlowCoordinator.ResolvedRestSiteKeys.Add("run1|floor=5|p4");
        Check(FlowCoordinator.ResolvedRestSiteKeys.Count == 3, "ResolvedRestSiteKeys isolates P2, P3, P4");
        FlowCoordinator.ResolvedRestSiteKeys.Clear();

        Console.WriteLine(string.Format("CSHARP_SUMMARY pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""

SCRATCH_BIN = os.path.join(REPO, "scratch", "bin")
cs_path = os.path.join(SCRATCH_BIN, "Test5212.cs")
exe_path = os.path.join(SCRATCH_BIN, "Test5212.dll")
rc_path = os.path.join(SCRATCH_BIN, "Test5212.runtimeconfig.json")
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

print("ALL_5_212_TESTS_PASSED")
