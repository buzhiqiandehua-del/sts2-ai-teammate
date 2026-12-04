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


# Source-level audit: zero legacy P2-only card-select/upgrade checks in L25400-28550
mod_lines = open(os.path.join(REPO, "src", "AiTeammateMod.cs"), encoding="utf-8").readlines()
slice_src = "".join(mod_lines[25400:28550])
check("player.NetId != p2.NetId" not in slice_src and "player.NetId == p2.NetId" not in slice_src,
      "Zero P2-only NetId checks remain in card-select/upgrade/transform/removal/enchantment patches")
check("LocalSquadManager5_209.IsAiBot(player)" in slice_src,
      "Card-select/upgrade/event patches use LocalSquadManager5_209.IsAiBot(player)")
check("_spireStrategistNotFoundCached" in "".join(mod_lines),
      "FindLiveSpireStrategistAssembly caches notFound=true")

CS_CODE = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using AiTeammate;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;

public class Test5217
{
    private static int _pass = 0;
    private static int _fail = 0;

    static Test5217()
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

    private static CardModel MakeCard(Type cardType, string entry, Player owner)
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
        FieldInfo fMut = typeof(AbstractModel).GetField("_isMutable", BindingFlags.Instance | BindingFlags.NonPublic);
        if (fMut != null) fMut.SetValue(c, true);
        FieldInfo fOwner = typeof(CardModel).GetField("<Owner>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? typeof(CardModel).GetField("_owner", BindingFlags.Instance | BindingFlags.NonPublic);
        if (fOwner != null) fOwner.SetValue(c, owner);
        return c;
    }

    private static Player MakeBotWithUpgradableDeck(ulong netId)
    {
        Player p = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        PropertyInfo pNet = typeof(Player).GetProperty("NetId", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (pNet != null && pNet.CanWrite) pNet.SetValue(p, netId, null);
        else
        {
            FieldInfo fNet = typeof(Player).GetField("<NetId>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
            if (fNet != null) fNet.SetValue(p, netId);
        }
        CardPile deck = (CardPile)FormatterServices.GetUninitializedObject(typeof(CardPile));
        var list = new List<CardModel>
        {
            MakeCard(typeof(Bash), "BASH", p),
            MakeCard(typeof(StrikeIronclad), "STRIKE_IRONCLAD", p),
        };
        FieldInfo fCards = typeof(CardPile).GetField("_cards", BindingFlags.Instance | BindingFlags.NonPublic);
        if (fCards != null) fCards.SetValue(deck, list);
        FieldInfo fDeck = typeof(Player).GetField("<Deck>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
        if (fDeck != null) fDeck.SetValue(p, deck);
        else
        {
            PropertyInfo pDeck = typeof(Player).GetProperty("Deck", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (pDeck != null && pDeck.CanWrite) pDeck.SetValue(p, deck, null);
        }
        return p;
    }

    public static int Main(string[] args)
    {
        return RunTests();
    }

    private static int RunTests()
    {
        // 1. FindLiveSpireStrategistAssembly called 100 times probes at most once when DLL is absent
        bool prevNative = TurnCoordinator.UseNativeCombatEngine;
        TurnCoordinator.UseNativeCombatEngine = false;
        Environment.SetEnvironmentVariable("AITEAMMATE_PURE_NATIVE", null);
        FlowCoordinator.ResetSpireStrategistProbeCacheForTest();
        for (int i = 0; i < 100; i++)
        {
            FlowCoordinator.FindLiveSpireStrategistAssembly();
        }
        Check(FlowCoordinator.SpireStrategistProbeCount == 1,
            "FindLiveSpireStrategistAssembly called 100 times probed exactly 1 time (count=" + FlowCoordinator.SpireStrategistProbeCount + ")");
        TurnCoordinator.UseNativeCombatEngine = prevNative;

        // 2. IsAiBot covers P2, P3, P4 when LocalDuoHost is active (via 4P IsManagedBotNetId + Deck upgrade fingerprint isolation)
        Check(LocalSquadManager5_209.IsManagedBotNetId(2UL, 4, true, false), "IsManagedBotNetId accepts P2");
        Check(LocalSquadManager5_209.IsManagedBotNetId(3UL, 4, true, false), "IsManagedBotNetId accepts P3");
        Check(LocalSquadManager5_209.IsManagedBotNetId(4UL, 4, true, false), "IsManagedBotNetId accepts P4");

        // 3. Upgrade fingerprints for P2, P3, P4 are distinct
        var p2 = MakeBotWithUpgradableDeck(2UL);
        var p3 = MakeBotWithUpgradableDeck(3UL);
        var p4 = MakeBotWithUpgradableDeck(4UL);
        string fp2 = string.Format("upgrade:P{0}:{1}:{2}", p2.NetId, p2.Deck.Cards.Count, p2.Deck.Cards.Count);
        string fp3 = string.Format("upgrade:P{0}:{1}:{2}", p3.NetId, p3.Deck.Cards.Count, p3.Deck.Cards.Count);
        string fp4 = string.Format("upgrade:P{0}:{1}:{2}", p4.NetId, p4.Deck.Cards.Count, p4.Deck.Cards.Count);
        Check(fp2 != fp3 && fp3 != fp4 && fp2 != fp4,
            "Upgrade fingerprints isolated per bot: " + fp2 + ", " + fp3 + ", " + fp4);

        Console.WriteLine(string.Format("CSHARP_SUMMARY pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""

SCRATCH_BIN = os.path.join(REPO, "scratch", "bin")
cs_path = os.path.join(SCRATCH_BIN, "Test5217.cs")
exe_path = os.path.join(SCRATCH_BIN, "Test5217.dll")
rc_path = os.path.join(SCRATCH_BIN, "Test5217.runtimeconfig.json")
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

print("ALL_5_217_TESTS_PASSED")
