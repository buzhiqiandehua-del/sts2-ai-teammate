import os
import shutil
import subprocess
import sys
import tempfile

REPO = r"F:\dev\AiTeammate"
DATA_DIR = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

CS_HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

public sealed class FakePlayerVote
{
    public int? index;
    public bool voteReceived;
}

public sealed class FakeTreasureSync
{
    public int _currentRound = 0;
    public IReadOnlyList<RelicModel> CurrentRelics { get; set; }
    public bool PickRelicLocallyCalled = false;
    public int PickRelicLocallyCalls = 0;
    public int OnPickedCalls = 0;
    public Dictionary<ulong, FakePlayerVote> Votes = new Dictionary<ulong, FakePlayerVote>();
    public List<string> CallLog = new List<string>();

    public FakeTreasureSync(IReadOnlyList<RelicModel> relics)
    {
        CurrentRelics = relics;
    }

    public void PickRelicLocally(int? index)
    {
        PickRelicLocallyCalled = true;
        PickRelicLocallyCalls++;
        CallLog.Add("PickRelicLocally:" + (index.HasValue ? index.Value.ToString() : "null"));
    }

    public void OnPicked(Player player, int? index, int roundIndex)
    {
        OnPickedCalls++;
        CallLog.Add("OnPicked:P" + player.NetId + ":idx=" + (index.HasValue ? index.Value.ToString() : "null") + ":rd=" + roundIndex);
        if (roundIndex != _currentRound) return;
        Votes[player.NetId] = new FakePlayerVote { index = index, voteReceived = true };
    }

    public FakePlayerVote GetPlayerVote(Player player)
    {
        FakePlayerVote v;
        if (player != null && Votes.TryGetValue(player.NetId, out v)) return v;
        return new FakePlayerVote { index = null, voteReceived = false };
    }
}

public static class TestTreasureRescue5_270
{
    private static int _passed = 0;
    private static int _failed = 0;

    private static void Assert(bool cond, string label)
    {
        if (cond) { _passed++; Console.WriteLine("[PASS] " + label); }
        else { _failed++; Console.WriteLine("[FAIL] " + label); }
    }

    private static void SetFieldOrBacking(object obj, string name, object val)
    {
        Type t = obj.GetType();
        while (t != null)
        {
            FieldInfo f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (f != null) { f.SetValue(obj, val); return; }
            f = t.GetField("<" + name + ">k__BackingField", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (f != null) { f.SetValue(obj, val); return; }
            t = t.BaseType;
        }
    }

    private static object MakeModelId(string cat, string entry)
    {
        Type t = typeof(RelicModel).Assembly.GetType("MegaCrit.Sts2.Core.Models.ModelId");
        return t.GetConstructor(new[] { typeof(string), typeof(string) }).Invoke(new object[] { cat, entry });
    }

    private static RelicModel MakeFakeRelic(string entry)
    {
        Type sub = null;
        foreach (Type t in typeof(RelicModel).Assembly.GetTypes())
            if (!t.IsAbstract && typeof(RelicModel).IsAssignableFrom(t)) { sub = t; break; }
        RelicModel r = (RelicModel)RuntimeHelpers.GetUninitializedObject(sub);
        SetFieldOrBacking(r, "Id", MakeModelId("RELIC", entry));
        return r;
    }

    private static Player MakeFakePlayer(ulong netId, string charEntry)
    {
        Player p = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
        SetFieldOrBacking(p, "NetId", netId);
        Type charSub = null;
        foreach (Type t in typeof(CharacterModel).Assembly.GetTypes())
            if (!t.IsAbstract && typeof(CharacterModel).IsAssignableFrom(t)) { charSub = t; break; }
        object ch = RuntimeHelpers.GetUninitializedObject(charSub);
        SetFieldOrBacking(ch, "Id", MakeModelId("CHARACTER", charEntry));
        SetFieldOrBacking(p, "Character", ch);
        return p;
    }

    public static int Main(string[] args)
    {
        string dataDir = args[0];
        string modDll = args[1];
        string emptyModelDir = args[2];
        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        {
            string p = System.IO.Path.Combine(dataDir, name.Name + ".dll");
            return System.IO.File.Exists(p) ? ctx.LoadFromAssemblyPath(p) : null;
        };
        return Run(modDll, emptyModelDir);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(string modDll, string emptyModelDir)
    {
        Environment.SetEnvironmentVariable("AITEAMMATE_ALPHADEFECT_MODEL_DIR", emptyModelDir);
        AssemblyLoadContext alc = new AssemblyLoadContext("TestTreasureAlc", false);
        Assembly modAsm = alc.LoadFromAssemblyPath(modDll);

        Type ldh = modAsm.GetType("AiTeammate.LocalDuoHost");
        Type retryPolicy = modAsm.GetType("AiTeammate.FlowPatches+TreasureVoteRetryPolicy5_237");
        Type fc = modAsm.GetType("AiTeammate.FlowCoordinator");

        MethodInfo mEnqueue4 = ldh.GetMethod("EnqueueP2RelicVote", new[] { typeof(Player), typeof(int), typeof(object), typeof(int) });
        MethodInfo mReset = retryPolicy.GetMethod("Reset", Type.EmptyTypes);
        MethodInfo mShouldAttempt6 = retryPolicy.GetMethod("ShouldAttemptVote", new[] { typeof(ulong), typeof(int), typeof(int), typeof(bool), typeof(double), typeof(int).MakeByRefType() });
        MethodInfo mEvalRelic = null;
        foreach (var m in fc.GetMethods(BindingFlags.Public | BindingFlags.Static))
            if (m.Name == "EvaluateRelicSelection" && m.GetParameters().Length == 8) { mEvalRelic = m; break; }

        var relics = new List<RelicModel> {
            MakeFakeRelic("AKABEKO"),
            MakeFakeRelic("BAG_OF_PREPARATION"),
            MakeFakeRelic("LANTERN"),
            MakeFakeRelic("VAJRA")
        };
        Player p1 = MakeFakePlayer(1UL, "IRONCLAD");
        Player p2 = MakeFakePlayer(2UL, "SILENT");
        Player p3 = MakeFakePlayer(3UL, "DEFECT");
        Player p4 = MakeFakePlayer(4UL, "REGENT");

        // --- TEST 1: Escalation at attempt >= 3 NEVER calls PickRelicLocally (preserves P1 vote) and delivers via OnPicked ---
        FakeTreasureSync sync1 = new FakeTreasureSync(relics);
        sync1.Votes[1UL] = new FakePlayerVote { index = 0, voteReceived = true }; // P1 already voted 0
        sync1._currentRound = 0;

        string mode3 = (string)mEnqueue4.Invoke(null, new object[] { p2, 1, sync1, 3 });
        Assert(mode3 == "on_picked_escalated", "T1.1 attempt=3 escalates directly to on_picked_escalated (got " + mode3 + ")");
        Assert(!sync1.PickRelicLocallyCalled, "T1.2 PickRelicLocally is NEVER invoked (P1 vote protected)");
        Assert(sync1.OnPickedCalls == 1, "T1.3 OnPicked invoked exactly once");
        Assert(sync1.GetPlayerVote(p2).voteReceived && sync1.GetPlayerVote(p2).index == 1, "T1.4 P2 voteReceived=true idx=1");
        Assert(sync1.GetPlayerVote(p1).voteReceived && sync1.GetPlayerVote(p1).index == 0, "T1.5 P1 vote untouched (idx=0)");

        // --- TEST 2: Tie-break Round 0 -> Round 1 resets retry attempt counter & cooldown immediately ---
        mReset.Invoke(null, null);
        object[] a1 = new object[] { 2UL, 9, 0, false, 10.0, 0 };
        bool ok1 = (bool)mShouldAttempt6.Invoke(null, a1);
        Assert(ok1 && (int)a1[5] == 1, "T2.1 floor=9 round=0 t=10.0 -> attempt=1");

        object[] a2 = new object[] { 2UL, 9, 0, false, 11.6, 0 };
        bool ok2 = (bool)mShouldAttempt6.Invoke(null, a2);
        Assert(ok2 && (int)a2[5] == 2, "T2.2 floor=9 round=0 t=11.6 -> attempt=2");

        // Tie happens 0.2s later -> round advances to 1; must reset immediately to attempt=1 (not blocked by 1.5s cooldown!)
        object[] a3 = new object[] { 2UL, 9, 1, false, 11.8, 0 };
        bool ok3 = (bool)mShouldAttempt6.Invoke(null, a3);
        Assert(ok3 && (int)a3[5] == 1, "T2.3 floor=9 round=1 t=11.8 -> immediate reset attempt=1 (got ok=" + ok3 + " att=" + a3[5] + ")");

        // Deliver Round 1 vote via OnPicked with _currentRound=1
        FakeTreasureSync syncR1 = new FakeTreasureSync(relics);
        syncR1._currentRound = 1;
        string modeR1 = (string)mEnqueue4.Invoke(null, new object[] { p2, 2, syncR1, 3 });
        Assert(modeR1 == "on_picked_escalated" && syncR1.GetPlayerVote(p2).voteReceived && syncR1.GetPlayerVote(p2).index == 2,
            "T2.4 Round 1 OnPicked delivers with roundIndex=1");

        // --- TEST 3: 4P multi-bot non-conflicting selection + pure core.zip (no ONNX) fallback ---
        FakeTreasureSync sync4p = new FakeTreasureSync(relics);
        sync4p.Votes[1UL] = new FakePlayerVote { index = 0, voteReceived = true };
        HashSet<int> taken = new HashSet<int> { 0 };
        Player[] bots = new[] { p2, p3, p4 };
        HashSet<int> botPicks = new HashSet<int>();
        for (int bi = 0; bi < bots.Length; bi++)
        {
            object[] eArgs = new object[] { bots[bi], relics, taken, null, null, 0, null, null };
            object chosenRelic = mEvalRelic.Invoke(null, eArgs);
            int idx = (int)eArgs[5];
            Assert(chosenRelic != null && !taken.Contains(idx), "T3." + (bi + 1) + " P" + bots[bi].NetId + " picks unclaimed relic idx=" + idx + " src=" + eArgs[4]);
            taken.Add(idx);
            botPicks.Add(idx);
            string bm = (string)mEnqueue4.Invoke(null, new object[] { bots[bi], idx, sync4p, 3 });
            Assert(bm == "on_picked_escalated" && sync4p.GetPlayerVote(bots[bi]).voteReceived, "T3." + (bi + 4) + " P" + bots[bi].NetId + " escalated vote recorded");
        }
        Assert(botPicks.Count == 3 && !botPicks.Contains(0), "T3.7 all 3 bots picked distinct non-P1 indices: [" + string.Join(",", botPicks) + "]");
        Assert(!sync4p.PickRelicLocallyCalled, "T3.8 4P escalation never called PickRelicLocally");

        Console.WriteLine(string.Format("SUMMARY: passed={0} failed={1}", _passed, _failed));
        return _failed == 0 ? 0 : 1;
    }
}
'''

def main():
    tmp = tempfile.mkdtemp(prefix="test_5_270_")
    try:
        empty_model_dir = os.path.join(tmp, "empty_models")
        os.makedirs(empty_model_dir, exist_ok=True)
        src_path = os.path.join(tmp, "TestTreasureRescue5_270.cs")
        out_dll = os.path.join(tmp, "TestTreasureRescue5_270.dll")
        rcfg = os.path.join(tmp, "TestTreasureRescue5_270.runtimeconfig.json")
        with open(src_path, "w", encoding="utf-8") as f:
            f.write(CS_HARNESS)
        with open(rcfg, "w", encoding="utf-8") as f:
            f.write('{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.15"}}}')
        refs = [
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll",
            "System.Runtime.dll", "System.Runtime.Loader.dll", "System.Collections.dll",
            "System.Console.dll", "GodotSharp.dll", "sts2.dll", "0Harmony.dll"
        ]
        cmd = [CSC, "/nostdlib", "/noconfig", "/target:exe", "/nowarn:1685,1701,1702", "/utf8output", f"/out:{out_dll}"]
        for r in refs:
            cmd.append(f"/r:{os.path.join(DATA_DIR, r)}")
        cmd.append(src_path)
        res_c = subprocess.run(cmd, capture_output=True, text=True)
        if res_c.returncode != 0:
            print("COMPILE FAILED:\n", res_c.stdout, res_c.stderr)
            return 1
        res_r = subprocess.run(["dotnet", "exec", "--runtimeconfig", rcfg, out_dll, DATA_DIR, MOD_DLL, empty_model_dir], capture_output=True, text=True)
        print(res_r.stdout)
        if res_r.stderr:
            print("STDERR:\n", res_r.stderr)
        return res_r.returncode
    finally:
        shutil.rmtree(tmp, ignore_errors=True)

if __name__ == "__main__":
    sys.exit(main())
