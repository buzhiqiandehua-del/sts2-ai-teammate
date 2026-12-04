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
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;

public class Test5219
{
    private static int _pass = 0;
    private static int _fail = 0;

    static Test5219()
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

    private static Player MakePlayerWithGold(int gold)
    {
        Player p = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        PropertyInfo pGold = typeof(Player).GetProperty("Gold", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (pGold != null && pGold.CanWrite) pGold.SetValue(p, gold, null);
        else
        {
            FieldInfo fGold = typeof(Player).GetField("<Gold>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? typeof(Player).GetField("_gold", BindingFlags.Instance | BindingFlags.NonPublic);
            if (fGold != null) fGold.SetValue(p, gold);
        }
        return p;
    }

    public static int Main(string[] args)
    {
        return RunTests();
    }

    private static int RunTests()
    {
        // 1. Optimism (new Fool card) & Growth (reworked)
        Check(FoolDraftPolicy5_199.IsSadnessConverter("OPTIMISM"), "OPTIMISM is a Sadness converter");
        Check(FoolSemantics5_196.IsFoolCardToken("OPTIMISM"), "OPTIMISM is a Fool card token");
        Check(FoolSemantics5_196.IsFoolCardToken("GROWTH"), "GROWTH is a Fool card token");

        // 2. Oblivion no longer destroys arrows; Recall requires Impaled and loosens arrow
        var obTags = FoolCardClassifier.Classify((CardModel)Activator.CreateInstance(typeof(Oblivion)));
        Check(!obTags.DestroysArrow, "OBLIVION DestroysArrow == false in v0.113.2");

        var recTags = FoolCardClassifier.Classify((CardModel)Activator.CreateInstance(typeof(Recall)));
        Check(recTags.RequiresImpaled && recTags.IsLoosenArrow, "RECALL RequiresImpaled && IsLoosenArrow");

        // 3. TwinShot (Double Shot) live sts2.dll instantiation -> IsArcheryShot + HitCount == 2
        CardModel twin = (CardModel)Activator.CreateInstance(typeof(TwinShot));
        var twinTags = FoolCardClassifier.Classify(twin);
        Check(twinTags.IsArcheryShot, "TwinShot classified as IsArcheryShot");
        Check(LearnedValueStore.GetCardHitCount(twin, null, null, 1) == 2, "TwinShot HitCount == 2");

        // 4. HarmonicShield block scales 4 + 4 * noteTypes
        CardModel hs = (CardModel)Activator.CreateInstance(typeof(HarmonicShield));
        Check(FoolSemantics5_196.EstimateHarmonicShieldBlock(hs, 0, 0, 0) == 4, "HarmonicShield 0 notes == 4 block");
        Check(FoolSemantics5_196.EstimateHarmonicShieldBlock(hs, 1, 1, 1) == 16, "HarmonicShield 3 notes == 16 block");

        // 5. MyShinies (我的小钱钱) v0.113.2: 1 + gold / 25 hits
        CardModel shinies = (CardModel)Activator.CreateInstance(typeof(MyShinies));
        Player rich = MakePlayerWithGold(125);
        int shHits = LearnedValueStore.GetCardHitCount(shinies, rich, null, 1);
        Check(shHits == 6, "MyShinies with 125 gold == 6 hits (1 + 125/25), got " + shHits);

        // 6. Tarot v0.113.2: Hierophant (draw, not cost-reduction), Temperance (20 block), Tower (1/floor)
        var ctxFullHand = new SpecialCardPlayContext { HandCount = 9, IncomingDamage = 50, Floor = 10 };
        var ctxEmptyHand = new SpecialCardPlayContext { HandCount = 2, IncomingDamage = 50, Floor = 10 };
        double hFull = SpecialCardSemanticRegistry.ScorePlay(SpecialCardSemanticRegistry.GetById("THE_HIEROPHANT"), null, ctxFullHand);
        double hEmpty = SpecialCardSemanticRegistry.ScorePlay(SpecialCardSemanticRegistry.GetById("THE_HIEROPHANT"), null, ctxEmptyHand);
        Check(hEmpty > hFull + 15.0, "THE_HIEROPHANT scores higher with empty hand (" + hEmpty + ") than nearly-full hand (" + hFull + ")");

        double tempScore = SpecialCardSemanticRegistry.ScorePlay(SpecialCardSemanticRegistry.GetById("TEMPERANCE"), null, ctxEmptyHand);
        Check(Math.Abs(tempScore - 29.0) < 0.1, "TEMPERANCE caps at 20 * 1.45 == 29.0 (got " + tempScore + ")");

        double towerScore = SpecialCardSemanticRegistry.ScorePlay(SpecialCardSemanticRegistry.GetById("THE_TOWER"), null, ctxEmptyHand);
        Check(Math.Abs(towerScore - 16.5) < 0.1, "THE_TOWER floor 10 == 1 * 10 * 1.65 == 16.5 (got " + towerScore + ")");

        Console.WriteLine(string.Format("CSHARP_SUMMARY pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""

SCRATCH_BIN = os.path.join(REPO, "scratch", "bin")
cs_path = os.path.join(SCRATCH_BIN, "Test5219.cs")
exe_path = os.path.join(SCRATCH_BIN, "Test5219.dll")
rc_path = os.path.join(SCRATCH_BIN, "Test5219.runtimeconfig.json")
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

print("ALL_5_219_TESTS_PASSED")
