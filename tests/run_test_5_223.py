import json
import os
import subprocess
import sys

REPO = r"F:\dev\AiTeammate"
STS2_DIR = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
MOD_CS = os.path.join(REPO, "src", "AiTeammateMod.cs")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

for fname in ("AiTeammateMod.cs", "TurnCoordinator.cs", "FlowAndRoomPatches.cs", "AiTeammateUiOverlays.cs"):
    with open(os.path.join(REPO, "src", fname), "r", encoding="utf-8", errors="replace") as f:
        src_text = f.read()
    for forbidden in (
        "DualRoleAdventure",
        "IndependentLifelinePlayer",
        "DraReevaluate",
        "beforeDRA",
        "solver-active-without-harmony-entry",
    ):
        assert forbidden not in src_text, f"Forbidden legacy token '{forbidden}' found in {fname}"

CS_CODE = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using AiTeammate;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

public class Test5223
{
    private static int _pass = 0;
    private static int _fail = 0;

    static Test5223()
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

    private static Player MakeBotWithEmptyHand(ulong netId)
    {
        Player p = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        FieldInfo fId = typeof(Player).GetField("<NetId>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? typeof(Player).GetField("_netId", BindingFlags.Instance | BindingFlags.NonPublic);
        if (fId != null) fId.SetValue(p, netId);

        PlayerCombatState pcs = (PlayerCombatState)FormatterServices.GetUninitializedObject(typeof(PlayerCombatState));
        CardPile hand = new CardPile(PileType.Hand);
        FieldInfo fHand = typeof(PlayerCombatState).GetField("_hand", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? typeof(PlayerCombatState).GetField("<Hand>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
        if (fHand != null) fHand.SetValue(pcs, hand);

        FieldInfo fPcs = typeof(Player).GetField("<PlayerCombatState>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? typeof(Player).GetField("_playerCombatState", BindingFlags.Instance | BindingFlags.NonPublic);
        if (fPcs != null) fPcs.SetValue(p, pcs);
        return p;
    }

    public static int Main(string[] args)
    {
        return RunTests();
    }

    private static int RunTests()
    {
        // 1. Activate loopback host state so P2 (NetId=2) is recognized as a managed bot,
        // and test CardSelectFromHandBotPatch with empty hand (SURVIVOR after Bullet Time)
        Player bot = MakeBotWithEmptyHand(2UL);
        TurnCoordinator.ResetState("test-5-223");
        LocalLoopbackTestNetHost host = (LocalLoopbackTestNetHost)FormatterServices.GetUninitializedObject(typeof(LocalLoopbackTestNetHost));
        FieldInfo fConn = typeof(LocalLoopbackTestNetHost).GetField("_isConnected", BindingFlags.Instance | BindingFlags.NonPublic);
        if (fConn != null) fConn.SetValue(host, true);
        FieldInfo fHost = typeof(LocalDuoHost).GetField("_activeHost", BindingFlags.Static | BindingFlags.NonPublic);
        if (fHost != null) fHost.SetValue(null, host);
        Check(TurnCoordinator.IsManagedBotNetId(2UL), "Player 2 recognized as managed bot");

        Task<IEnumerable<CardModel>> resultTask = null;
        MethodBase orig = typeof(Test5223).GetMethod("RunTests", BindingFlags.Static | BindingFlags.NonPublic);
        bool cont = FlowPatches.CardSelectFromHandBotPatch.Prefix(orig, new object[] { bot }, ref resultTask);
        Check(!cont, "CardSelectFromHandBotPatch.Prefix returns false when candidates.Count == 0");
        Check(resultTask != null && resultTask.IsCompleted, "CardSelectFromHandBotPatch.Prefix sets completed Task");
        var resList = resultTask != null ? resultTask.Result.ToList() : null;
        Check(resList != null && resList.Count == 0, "CardSelectFromHandBotPatch.Prefix returns empty IEnumerable<CardModel>");

        // 2. FixedP1CombatControl & RestorePlayer1ControlIfActive pure native path without DRA
        TurnCoordinator.FixedP1CombatControl = true;
        bool restoreThrew = false;
        try
        {
            TurnFlowPatches.RestorePlayer1ControlIfActive("unit-test-5-223", true);
        }
        catch (Exception ex)
        {
            restoreThrew = true;
            Console.WriteLine("[ERR] RestorePlayer1ControlIfActive threw: " + ex);
        }
        Check(!restoreThrew, "RestorePlayer1ControlIfActive runs cleanly without DRA");

        Console.WriteLine(string.Format("CSHARP_SUMMARY pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""

SCRATCH_BIN = os.path.join(REPO, "scratch", "bin")
os.makedirs(SCRATCH_BIN, exist_ok=True)
cs_path = os.path.join(SCRATCH_BIN, "Test5223.cs")
exe_path = os.path.join(SCRATCH_BIN, "Test5223.dll")
rc_path = os.path.join(SCRATCH_BIN, "Test5223.runtimeconfig.json")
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
    "/r:" + os.path.join(STS2_DIR, "System.Linq.dll"),
    "/r:" + os.path.join(STS2_DIR, "System.Console.dll"),
    "/r:" + os.path.join(STS2_DIR, "System.Threading.Tasks.dll"),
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
