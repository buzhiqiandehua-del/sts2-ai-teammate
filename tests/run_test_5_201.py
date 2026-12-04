import os
import shutil
import subprocess
import sys
import tempfile

REPO = r"F:\dev\AiTeammate"
STS2_DIR = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
SRC_RC = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\scratch\test_battle_trace_unit.runtimeconfig.json"

with tempfile.TemporaryDirectory() as tmp:
    cs_src = os.path.join(tmp, "Test5201.cs")
    cs_exe = os.path.join(tmp, "Test5201.exe")
    with open(cs_src, "w", encoding="utf-8") as fh:
        fh.write(r'''using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Monsters;

class Test5201
{
    static int Passed = 0, Failed = 0;

    static int Main()
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object s, ResolveEventArgs e) {
            if (e.Name.StartsWith("AiTeammate")) return Assembly.LoadFrom(@"''' + MOD_DLL.replace("\\", "\\\\") + r'''");
            return null;
        };
        return RunTests();
    }

    static void Assert(bool cond, string name)
    {
        if (cond) { Passed++; Console.WriteLine("[PASS] " + name); }
        else { Failed++; Console.WriteLine("[FAIL] " + name); }
    }

    static int RunTests()
    {
        // 1. KnowledgeDemon 3-round curse choice
        // R1: Disintegration vs MindRot
        double r1DisDefOk = Act2BossTactics5_200.ScoreKnowledgeDemonCurseOption("DISINTEGRATION", true, 0.75, false);
        double r1MrDefOk = Act2BossTactics5_200.ScoreKnowledgeDemonCurseOption("MIND_ROT", true, 0.75, false);
        Assert(r1DisDefOk > r1MrDefOk, "KD R1: defense sufficient -> prefers DISINTEGRATION over MIND_ROT");

        double r1DisDefLow = Act2BossTactics5_200.ScoreKnowledgeDemonCurseOption("DISINTEGRATION", false, 0.40, false);
        double r1MrDefLow = Act2BossTactics5_200.ScoreKnowledgeDemonCurseOption("MIND_ROT", false, 0.40, false);
        Assert(r1MrDefLow > r1DisDefLow, "KD R1: defense insufficient & low HP -> prefers MIND_ROT over DISINTEGRATION");

        // R2: Disintegration vs Sloth
        double r2DisDef = Act2BossTactics5_200.ScoreKnowledgeDemonCurseOption("DISINTEGRATION", true, 0.70, false);
        double r2SlothDef = Act2BossTactics5_200.ScoreKnowledgeDemonCurseOption("SLOTH", true, 0.70, false);
        Assert(r2DisDef > r2SlothDef, "KD R2: normal deck -> prefers DISINTEGRATION over SLOTH");

        double r2DisCrit = Act2BossTactics5_200.ScoreKnowledgeDemonCurseOption("DISINTEGRATION", false, 0.28, false);
        double r2SlothCrit = Act2BossTactics5_200.ScoreKnowledgeDemonCurseOption("SLOTH", false, 0.28, false);
        double r2SlothHeavy = Act2BossTactics5_200.ScoreKnowledgeDemonCurseOption("SLOTH", true, 0.70, true);
        Assert(r2SlothCrit > r2DisCrit && r2SlothHeavy > r2DisDef,
            "KD R2: critical HP or high-cost deck -> prefers SLOTH over DISINTEGRATION");

        // R3: Disintegration vs WasteAway (-1 energy)
        double r3DisNorm = Act2BossTactics5_200.ScoreKnowledgeDemonCurseOption("DISINTEGRATION", true, 0.55, false);
        double r3WaNorm = Act2BossTactics5_200.ScoreKnowledgeDemonCurseOption("WASTE_AWAY", true, 0.55, false);
        Assert(r3DisNorm > r3WaNorm, "KD R3: normal HP -> prefers DISINTEGRATION to preserve max energy");

        double r3DisCrit = Act2BossTactics5_200.ScoreKnowledgeDemonCurseOption("DISINTEGRATION", true, 0.20, false);
        double r3WaCrit = Act2BossTactics5_200.ScoreKnowledgeDemonCurseOption("WASTE_AWAY", true, 0.20, false);
        Assert(r3WaCrit > r3DisCrit, "KD R3: critical HP -> prefers WASTE_AWAY over fatal turn-end damage");

        // 2. THE_INSATIABLE FranticEscape cost control
        double feSafe0 = Act2BossTactics5_200.ScoreFranticEscape(3, 0);
        double feSafe1 = Act2BossTactics5_200.ScoreFranticEscape(3, 1);
        double feSafe2 = Act2BossTactics5_200.ScoreFranticEscape(3, 2);
        Assert(feSafe0 > feSafe1 && feSafe1 > 0.0 && feSafe2 < 0.0 && feSafe0 < 10.0,
            "Sandpit>=2: no +28 unconditional rush; prefers 0-cost over 1-cost and penalizes 2+ cost");

        double feUrg0 = Act2BossTactics5_200.ScoreFranticEscape(1, 0);
        double feUrg2 = Act2BossTactics5_200.ScoreFranticEscape(1, 2);
        Assert(feUrg0 > feUrg2 && feUrg2 >= 50.0,
            "Sandpit<=1: emergency survival forces lowest-cost FRANTIC_ESCAPE (+65 - 6*cost)");

        // 3. DECIMILLIPEDE: balanced HP trimming vs emergency survival vs Strength reset
        double decHighHp = Act2BossTactics5_200.EvaluateDecimillipedeTargetPure(80, 80, 0, false, false, false);
        double decLowEarlyKill = Act2BossTactics5_200.EvaluateDecimillipedeTargetPure(12, 80, 0, false, true, false);
        Assert(decHighHp > 0.0 && decLowEarlyKill < 0.0,
            "Decimillipede normal: prefers trimming highest-HP segment (+14) and avoids premature single kill (-22)");

        double decEmergencyKill = Act2BossTactics5_200.EvaluateDecimillipedeTargetPure(12, 80, 0, true, true, false);
        Assert(decEmergencyKill >= 50.0,
            "Decimillipede emergency survival: prioritizes killing attacking segment (+55)");

        double decStrResetKill = Act2BossTactics5_200.EvaluateDecimillipedeTargetPure(18, 80, 4, false, true, false);
        Assert(decStrResetKill >= 55.0,
            "Decimillipede Strength>=3: prioritizes killing high-Strength segment to reset Strength on revive");

        Console.WriteLine(string.Format("Summary: {0} passed, {1} failed", Passed, Failed));
        return Failed == 0 ? 0 : 1;
    }
}
''')
    refs = [
        os.path.join(STS2_DIR, "netstandard.dll"),
        os.path.join(STS2_DIR, "System.Private.CoreLib.dll"),
        os.path.join(STS2_DIR, "System.Runtime.dll"),
        os.path.join(STS2_DIR, "System.Collections.dll"),
        os.path.join(STS2_DIR, "System.Console.dll"),
        os.path.join(STS2_DIR, "System.Runtime.Serialization.Formatters.dll"),
        os.path.join(STS2_DIR, "sts2.dll"),
        MOD_DLL,
    ]
    cmd = [
        CSC, "/nostdlib", "/noconfig", "/target:exe", "/nowarn:1685,1701,1702",
        "/utf8output", "/codepage:65001", "/out:" + cs_exe,
    ] + ["/r:" + r for r in refs if os.path.exists(r)] + [cs_src]
    res = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if res.returncode != 0:
        print(res.stdout)
        print(res.stderr)
        sys.exit(res.returncode)

    tmp_exe = os.path.join(STS2_DIR, "_tmp_test_5_201.exe")
    tmp_rc = os.path.join(STS2_DIR, "_tmp_test_5_201.runtimeconfig.json")
    try:
        shutil.copy2(cs_exe, tmp_exe)
        shutil.copy2(SRC_RC, tmp_rc)
        run = subprocess.run(["dotnet", tmp_exe], text=True, encoding="utf-8", errors="replace")
        sys.exit(run.returncode)
    finally:
        for p in (tmp_exe, tmp_rc):
            if os.path.exists(p):
                try:
                    os.remove(p)
                except Exception:
                    pass
