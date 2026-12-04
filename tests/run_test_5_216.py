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
pde_src = open(os.path.join(REPO, "src", "P2DecisionEngine.cs"), encoding="utf-8").read()
mod_src = open(os.path.join(REPO, "src", "AiTeammateMod.cs"), encoding="utf-8").read()
duo_src = open(os.path.join(REPO, "src", "LocalDuoHost.cs"), encoding="utf-8").read()

check("ScoreWeakTarget" in pde_src and "debuffTerm += 30.0;" not in pde_src,
      "P2DecisionEngine.cs replaces flat +30.0 Weak bonus with intent-aware ScoreWeakTarget")
check("TurnCoordinator.HoldKillEnabled" in pde_src and "50000.0 * killCount" in pde_src,
      "P2DecisionEngine.cs heavily penalizes kills when HoldKillEnabled == true")
check("_btnHoldKill" in mod_src and "HotkeyHoldKillAction" in mod_src and "Key.F9" in mod_src,
      "AiTeammateMod.cs binds F9 and adds HoldKill button to AiTeammateUiToggleOverlay")
check("ResetHoldKillForCombatEnd" in mod_src and "ResetHoldKillForCombatEnd" in duo_src,
      "HoldKillEnabled auto-resets on combat end")
check("IsKillRewardCard" in duo_src and "HasPlayableKillRewardCard" in duo_src and "WouldStepKillEnemy" in duo_src,
      "LocalDuoHost.cs implements HoldKill gate and P1 kill-reward auto-yield")

CS_CODE = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;

public class Test5216
{
    private static int _pass = 0;
    private static int _fail = 0;

    static Test5216()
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
        // 1. Weak target intent scoring:
        // Left monster 63/96 (Buff, atk=0) vs Right monster 105/105 (Attack 8, atk=8), team block >= 8
        double left1TurnWeak = NativeTacticalRlEngine.ScoreWeakTarget(0.0, 1, false);
        double left2TurnWeak = NativeTacticalRlEngine.ScoreWeakTarget(0.0, 2, false);
        double rightAttack8Weak = NativeTacticalRlEngine.ScoreWeakTarget(8.0, 1, false);
        double alreadyWeakScore = NativeTacticalRlEngine.ScoreWeakTarget(8.0, 1, true);

        Check(left1TurnWeak == 0.0, "Non-attacking enemy gets 0.0 for 1-turn Weak");
        Check(left2TurnWeak == 4.0, "Non-attacking enemy gets +4.0 for >=2-turn Weak");
        Check(rightAttack8Weak >= 34.0, "Attacking(8) enemy gets >= 34.0 Weak bonus (22 + 12 = 34)");
        Check(rightAttack8Weak > left1TurnWeak + 3.0 * 3.5,
            "Weak on attacking enemy (34.0) beats non-attacking + 3 chip damage (10.5)");
        Check(alreadyWeakScore == 0.0, "Already-weak enemy gets 0.0 Weak bonus");

        // 2. HoldKillEnabled toggle + auto-reset on combat end + ObserverMode zero-intrusion
        TurnCoordinator.HoldKillEnabled = false;
        Check(!TurnCoordinator.HoldKillEnabled, "HoldKillEnabled starts false");
        TurnCoordinator.HoldKillEnabled = true;
        Check(TurnCoordinator.HoldKillEnabled, "HoldKillEnabled toggles to true");
        bool prevObs = ObserverMode.ObserverOnlyModeRaw;
        ObserverMode.ObserverOnlyModeRaw = true;
        Check(!TurnCoordinator.HoldKillEnabled, "ObserverMode forces HoldKillEnabled == false");
        ObserverMode.ObserverOnlyModeRaw = prevObs;
        TurnCoordinator.ResetHoldKillForCombatEnd("test-combat-end");
        Check(!TurnCoordinator.HoldKillEnabled, "HoldKillEnabled auto-resets to false on combat end");

        // 3. Kill-reward card recognition (Feed, HandOfGreed, LessonLearned, RitualDagger)
        CardModel feed = MakeDummyCard(typeof(Feed), "FEED");
        CardModel strike = MakeDummyCard(typeof(StrikeIronclad), "STRIKE_IRONCLAD");
        Check(LocalDuoHost.IsKillRewardCard(feed), "Feed recognized as kill-reward card");
        Check(!LocalDuoHost.IsKillRewardCard(strike), "Strike is NOT a kill-reward card");

        Console.WriteLine(string.Format("CSHARP_SUMMARY pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""

SCRATCH_BIN = os.path.join(REPO, "scratch", "bin")
cs_path = os.path.join(SCRATCH_BIN, "Test5216.cs")
exe_path = os.path.join(SCRATCH_BIN, "Test5216.dll")
rc_path = os.path.join(SCRATCH_BIN, "Test5216.runtimeconfig.json")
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

print("ALL_5_216_TESTS_PASSED")
