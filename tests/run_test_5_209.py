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
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using AiTeammate;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

public class Test5209
{
    private static int _pass = 0;
    private static int _fail = 0;

    static Test5209()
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
        // 1. 2P / 3P / 4P BotNetIds generation
        ulong[] b2 = LocalSquadManager5_209.GetBotNetIds(2);
        ulong[] b3 = LocalSquadManager5_209.GetBotNetIds(3);
        ulong[] b4 = LocalSquadManager5_209.GetBotNetIds(4);
        Check(b2.Length == 1 && b2[0] == 2UL, "2P BotNetIds == {2}");
        Check(b3.Length == 2 && b3[0] == 2UL && b3[1] == 3UL, "3P BotNetIds == {2, 3}");
        Check(b4.Length == 3 && b4[0] == 2UL && b4[1] == 3UL && b4[2] == 4UL, "4P BotNetIds == {2, 3, 4}");

        // 2. AITEAMMATE_PARTY_SIZE env override
        Environment.SetEnvironmentVariable("AITEAMMATE_PARTY_SIZE", "4");
        Check(LocalSquadManager5_209.ResolveSquadSize() == 4, "AITEAMMATE_PARTY_SIZE=4 resolves to 4");
        Environment.SetEnvironmentVariable("AITEAMMATE_PARTY_SIZE", null);

        // 3. ObserverMode zero-intrusion guard on IsManagedBotNetId
        Check(!LocalSquadManager5_209.IsManagedBotNetId(2UL, 4, true, true), "ObserverMode blocks Bot 2 control");
        Check(!LocalSquadManager5_209.IsManagedBotNetId(3UL, 4, true, true), "ObserverMode blocks Bot 3 control");
        Check(!LocalSquadManager5_209.IsManagedBotNetId(4UL, 4, false, false), "Non-LocalDuoHost blocks Bot 4 control");
        Check(LocalSquadManager5_209.IsManagedBotNetId(3UL, 4, true, false) && !LocalSquadManager5_209.IsManagedBotNetId(1UL, 4, true, false),
            "LocalSquad 4P manages NetIds 2..4 and never NetId 1");

        // 4. Serialized Bot Turn Pipeline (2 -> 3 -> 4, skipping dead & ready)
        var snaps = new List<LocalSquadManager5_209.BotTurnSnapshot>
        {
            new LocalSquadManager5_209.BotTurnSnapshot { NetId = 2UL, IsAlive = true, IsReadyToEndTurn = false },
            new LocalSquadManager5_209.BotTurnSnapshot { NetId = 3UL, IsAlive = false, IsReadyToEndTurn = false },
            new LocalSquadManager5_209.BotTurnSnapshot { NetId = 4UL, IsAlive = true, IsReadyToEndTurn = false },
        };
        ulong t1 = LocalSquadManager5_209.PickNextActiveBot(snaps, 0UL);
        Check(t1 == 2UL, "Pipeline starts with Bot 2");
        ulong t1Hold = LocalSquadManager5_209.PickNextActiveBot(snaps, 2UL);
        Check(t1Hold == 2UL, "Pipeline holds Bot 2 until it ends turn");

        snaps[0] = new LocalSquadManager5_209.BotTurnSnapshot { NetId = 2UL, IsAlive = true, IsReadyToEndTurn = true };
        ulong t2 = LocalSquadManager5_209.PickNextActiveBot(snaps, 2UL);
        Check(t2 == 4UL, "Pipeline skips dead Bot 3 and advances to Bot 4");

        snaps[2] = new LocalSquadManager5_209.BotTurnSnapshot { NetId = 4UL, IsAlive = true, IsReadyToEndTurn = true };
        ulong tDone = LocalSquadManager5_209.PickNextActiveBot(snaps, 4UL);
        Check(tDone == 0UL, "Pipeline returns 0 when all living bots have ended turn");

        // 5. IsLocalDuoSave accepts 2P / 3P / 4P saves
        var save3p = new SerializableRun();
        save3p.Players = new List<SerializablePlayer>();
        save3p.Players.Add(new SerializablePlayer { NetId = 1UL });
        save3p.Players.Add(new SerializablePlayer { NetId = 2UL });
        save3p.Players.Add(new SerializablePlayer { NetId = 3UL });
        Check(LocalDuoHost.IsLocalDuoSave(save3p), "IsLocalDuoSave accepts 3P local save (NetIds 1,2,3)");

        Console.WriteLine(string.Format("CSHARP_SUMMARY pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""

SCRATCH_BIN = os.path.join(REPO, "scratch", "bin")
cs_path = os.path.join(SCRATCH_BIN, "Test5209.cs")
exe_path = os.path.join(SCRATCH_BIN, "Test5209.dll")
rc_path = os.path.join(SCRATCH_BIN, "Test5209.runtimeconfig.json")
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
if r_res.returncode != 0:
    sys.exit(1)

print("ALL_5_209_TESTS_PASSED")
