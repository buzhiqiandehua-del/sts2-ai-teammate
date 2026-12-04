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
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;

public class Test5210
{
    private static int _pass = 0;
    private static int _fail = 0;

    static Test5210()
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

    private static Player MakeDummyPlayer(ulong netId)
    {
        Player p = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        PropertyInfo prop = typeof(Player).GetProperty("NetId", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (prop != null && prop.CanWrite)
        {
            prop.SetValue(p, netId, null);
        }
        else
        {
            FieldInfo fld = typeof(Player).GetField("<NetId>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
            if (fld != null) fld.SetValue(p, netId);
        }
        return p;
    }

    private static CharacterModel MakeDummyChar(Type charType, string entry)
    {
        CharacterModel ch = (CharacterModel)FormatterServices.GetUninitializedObject(charType);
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

    private static int RunTests()
    {
        // 1. 2P / 3P / 4P UI bot button count via ResolveActiveBotNetIdsForUi
        Environment.SetEnvironmentVariable("AITEAMMATE_PARTY_SIZE", "2");
        IList<ulong> ids2 = LocalDuoHost.ResolveActiveBotNetIdsForUi();
        Check(ids2.Count == 1 && ids2[0] == 2UL, "2P UI shows 1 bot button (P2)");

        Environment.SetEnvironmentVariable("AITEAMMATE_PARTY_SIZE", "3");
        IList<ulong> ids3 = LocalDuoHost.ResolveActiveBotNetIdsForUi();
        Check(ids3.Count == 2 && ids3[0] == 2UL && ids3[1] == 3UL, "3P UI shows 2 bot buttons (P2, P3)");

        Environment.SetEnvironmentVariable("AITEAMMATE_PARTY_SIZE", "4");
        IList<ulong> ids4 = LocalDuoHost.ResolveActiveBotNetIdsForUi();
        Check(ids4.Count == 3 && ids4[0] == 2UL && ids4[1] == 3UL && ids4[2] == 4UL, "4P UI shows 3 bot buttons (P2, P3, P4)");
        Environment.SetEnvironmentVariable("AITEAMMATE_PARTY_SIZE", null);

        // 2. Independent per-bot character selection & cycling
        CharacterModel ironclad = MakeDummyChar(typeof(Ironclad), "IRONCLAD");
        CharacterModel silent = MakeDummyChar(typeof(Silent), "SILENT");
        CharacterModel regent = MakeDummyChar(typeof(Regent), "REGENT");
        CharacterModel necro = MakeDummyChar(typeof(Necrobinder), "NECROBINDER");
        var allChars = new List<CharacterModel> { ironclad, silent, regent, necro };

        LocalDuoHost.SetSelectedBotCharacter(2UL, silent);
        LocalDuoHost.SetSelectedBotCharacter(3UL, regent);
        LocalDuoHost.SetSelectedBotCharacter(4UL, necro);

        Check(LocalDuoHost.GetSelectedBotCharacter(2UL).Id == silent.Id, "P2 selected char == SILENT");
        Check(LocalDuoHost.GetSelectedBotCharacter(3UL).Id == regent.Id, "P3 selected char == REGENT");
        Check(LocalDuoHost.GetSelectedBotCharacter(4UL).Id == necro.Id, "P4 selected char == NECROBINDER");

        int nextForP3 = LocalDuoHost.ComputeNextCycledCharacterIndex(allChars, LocalDuoHost.GetSelectedBotCharacter(3UL));
        LocalDuoHost.SetSelectedBotCharacter(3UL, allChars[nextForP3]);
        int nextForP4 = LocalDuoHost.ComputeNextCycledCharacterIndex(allChars, LocalDuoHost.GetSelectedBotCharacter(4UL));
        LocalDuoHost.SetSelectedBotCharacter(4UL, allChars[nextForP4]);

        Check(LocalDuoHost.GetSelectedBotCharacter(2UL).Id == silent.Id, "Cycling P3/P4 does not mutate P2");
        Check(LocalDuoHost.GetSelectedBotCharacter(3UL).Id == necro.Id, "P3 cycled REGENT -> NECROBINDER");
        Check(LocalDuoHost.GetSelectedBotCharacter(4UL).Id == ironclad.Id, "P4 cycled NECROBINDER -> IRONCLAD (wrap)");

        // 3. Button label formatting for P2 / P3 / P4
        string lbl2 = LocalDuoHost.GetBotCharacterButtonLabel(2UL, silent);
        string lbl3 = LocalDuoHost.GetBotCharacterButtonLabel(3UL, necro);
        string lbl4 = LocalDuoHost.GetBotCharacterButtonLabel(4UL, ironclad);
        Check(lbl2.StartsWith("AI P2: ") && lbl2.Contains("SILENT"), "P2 button label formatted correctly: " + lbl2);
        Check(lbl3.StartsWith("AI P3: ") && lbl3.Contains("NECROBINDER"), "P3 button label formatted correctly: " + lbl3);
        Check(lbl4.StartsWith("AI P4: ") && lbl4.Contains("IRONCLAD"), "P4 button label formatted correctly: " + lbl4);

        // 4. BattleTraceRecorder 4P slot labels (P1, P2, P3, P4)
        var players4p = new List<Player>
        {
            MakeDummyPlayer(1UL),
            MakeDummyPlayer(2UL),
            MakeDummyPlayer(3UL),
            MakeDummyPlayer(4UL),
        };
        var labels = new List<string>();
        for (int i = 0; i < players4p.Count; i++)
        {
            labels.Add(BattleTraceRecorder.GetPlayerSlotLabel(players4p[i], null));
        }
        Check(labels[0] == "P1" && labels[1] == "P2" && labels[2] == "P3" && labels[3] == "P4",
            "4P GetPlayerSlotLabel outputs P1, P2, P3, P4 (got " + string.Join(",", labels.ToArray()) + ")");

        Console.WriteLine(string.Format("CSHARP_SUMMARY pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""

# Source-level check: BattleTraceRecorder.cs must not have the old IsPlayer2(p) ? "P2" hardcode
btr_path = os.path.join(REPO, "src", "BattleTraceRecorder.cs")
with open(btr_path, "r", encoding="utf-8") as f:
    btr_src = f.read()
assert 'TurnCoordinator.IsPlayer2(p) ? "P2"' not in btr_src, "Found legacy IsPlayer2 ? P2 hardcode in BattleTraceRecorder.cs"
print("[PASS] Source check: BattleTraceRecorder.cs has zero IsPlayer2(p) ? \"P2\" hardcodes")

SCRATCH_BIN = os.path.join(REPO, "scratch", "bin")
cs_path = os.path.join(SCRATCH_BIN, "Test5210.cs")
exe_path = os.path.join(SCRATCH_BIN, "Test5210.dll")
rc_path = os.path.join(SCRATCH_BIN, "Test5210.runtimeconfig.json")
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
if r_res.returncode != 0:
    sys.exit(1)

print("ALL_5_210_TESTS_PASSED")
