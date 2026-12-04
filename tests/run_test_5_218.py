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


# Source-level audits
duo_src = open(os.path.join(REPO, "src", "LocalDuoHost.cs"), encoding="utf-8").read()
mod_src = open(os.path.join(REPO, "src", "AiTeammateMod.cs"), encoding="utf-8").read()

check("_activeHost.EnqueueBotMessage(bot.NetId, new VotedForSharedEventOptionMessage" in duo_src,
      "SharedEventVotedPostfix enqueues VotedForSharedEventOptionMessage per bot.NetId")
check("PickDistinctCharacters(allChars, p1Char, botCount, p2Char)" in duo_src,
      "RandomizeDuoCharacters passes randomized p2Char into PickDistinctCharacters")
check('if (caller == "NativeTacticalRlEngine" && queueCount == 0 && !inflight)' in mod_src,
      "CheckP2EndTurnGate allows explicit NativeTacticalRlEngine EndTurn when queue empty")
check("LocalSquadManager5_209.IsAiBotNetId(__instance.OwnerId)" in mod_src,
      "EndPlayerTurnAction.ExecuteAction checks IsAiBotNetId across P2/P3/P4")

CS_CODE = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;

public class Test5218
{
    private static int _pass = 0;
    private static int _fail = 0;

    static Test5218()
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

    private static CharacterModel MakeChar(Type t, string entry)
    {
        CharacterModel ch = (CharacterModel)FormatterServices.GetUninitializedObject(t);
        ModelId mid = new ModelId("CHARACTER", entry);
        FieldInfo fId = typeof(AbstractModel).GetField("_id", BindingFlags.Instance | BindingFlags.NonPublic);
        if (fId != null) fId.SetValue(ch, mid);
        else
        {
            FieldInfo autoId = typeof(AbstractModel).GetField("<Id>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
            if (autoId != null) autoId.SetValue(ch, mid);
        }
        return ch;
    }

    public static int Main(string[] args)
    {
        return RunTests();
    }

    private static int RunTests()
    {
        // 1. PickDistinctCharacters randomizes remaining bots instead of always starting at index 0 (IRONCLAD)
        var allChars = new List<CharacterModel>
        {
            MakeChar(typeof(Ironclad), "IRONCLAD"),
            MakeChar(typeof(Silent), "SILENT"),
            MakeChar(typeof(Regent), "REGENT"),
            MakeChar(typeof(Necrobinder), "NECROBINDER"),
            MakeChar(typeof(Defect), "DEFECT"),
        };
        CharacterModel p1 = allChars[1]; // SILENT
        var firstBotSeen = new HashSet<string>();
        bool allDistinct = true;
        for (int trial = 0; trial < 30; trial++)
        {
            var bots = LocalSquadManager5_209.PickDistinctCharacters(allChars, p1, 3, null);
            if (bots.Count != 3) { allDistinct = false; break; }
            var set = new HashSet<string> { p1.Id.Entry, bots[0].Id.Entry, bots[1].Id.Entry, bots[2].Id.Entry };
            if (set.Count != 4) allDistinct = false;
            firstBotSeen.Add(bots[0].Id.Entry);
        }
        Check(allDistinct, "PickDistinctCharacters returns 3 distinct bots != P1 across 30 trials");
        Check(firstBotSeen.Count >= 3, "PickDistinctCharacters randomizes first bot uniformly (distinct=" + firstBotSeen.Count + ")");

        // 2. HeadlessClimbRuntime.BuildRunRecordJson includes party_size, p3_char, p4_char
        string json = HeadlessClimbRuntime.BuildRunRecordJson(
            "2026-11-25T00:00:00Z", 1, "IRONCLAD", "SILENT", "floorcap", 0, 5, 3, 10.0, 60.0, "max_floors_cap",
            4, "REGENT", "NECROBINDER");
        Check(json.Contains("\"party_size\":4") && json.Contains("\"p3_char\":\"REGENT\"") && json.Contains("\"p4_char\":\"NECROBINDER\""),
            "BuildRunRecordJson includes party_size=4, p3_char, p4_char");

        // 3. SharedEvent option clamp + multi-bot NetIds
        ulong[] bots4 = LocalSquadManager5_209.GetBotNetIds(4);
        Check(bots4.Length == 3 && bots4[0] == 2UL && bots4[1] == 3UL && bots4[2] == 4UL,
            "4P shared event loop covers NetIds 2, 3, 4");
        Check(LocalDuoHost.ClampSharedEventOptionIndex(2, 2) == 1, "SharedEvent option index clamps safely");

        Console.WriteLine(string.Format("CSHARP_SUMMARY pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""

SCRATCH_BIN = os.path.join(REPO, "scratch", "bin")
cs_path = os.path.join(SCRATCH_BIN, "Test5218.cs")
exe_path = os.path.join(SCRATCH_BIN, "Test5218.dll")
rc_path = os.path.join(SCRATCH_BIN, "Test5218.runtimeconfig.json")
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

print("ALL_5_218_TESTS_PASSED")
