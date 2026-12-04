import json
import os
import random
import subprocess
import sys

REPO = r"F:\dev\AiTeammate"
STS2_DIR = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
WEIGHTS_MOD = os.path.join(REPO, "mod", "cross_attn_draft_weights.json")
WEIGHTS_GAME = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate\cross_attn_draft_weights.json"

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


check(os.path.isfile(WEIGHTS_MOD), "mod/cross_attn_draft_weights.json exists")
check(os.path.isfile(WEIGHTS_GAME), "mods/AiTeammate/cross_attn_draft_weights.json exists")
w_data = json.load(open(WEIGHTS_GAME, encoding="utf-8"))
metrics = w_data.get("metrics", {})
check(w_data.get("cross_attn_version") == 1, "cross_attn_version == 1")
check(metrics.get("val_mse", 99.0) < metrics.get("baseline_mse", 0.0), "val_mse < baseline_mse")
check(metrics.get("pearson_r", 0.0) > 0.0, "pearson_r > 0")
check(metrics.get("battles_with_relics", 0) > 0, "battles_with_relics > 0")

golden = w_data.get("golden_samples", [])
check(len(golden) == 5, "5 golden_samples exported")

# Generate C# unit test source with embedded golden samples
golden_cs_lines = []
for idx, g in enumerate(golden):
    q_arr = ", ".join(f"{x}f" for x in g["query"])
    ctx_arr = ", ".join(f"{x}f" for x in g["ctx"])
    ents_flat = []
    for ent in g["entities"]:
        ents_flat.extend(ent)
    e_arr = ", ".join(f"{x}f" for x in ents_flat)
    golden_cs_lines.append(
        f"RunGolden({idx}, new float[]{{{q_arr}}}, new float[]{{{e_arr}}}, {len(g['entities'])}, new float[]{{{ctx_arr}}}, {g['expected']});"
    )
GOLDEN_CALLS = "\n            ".join(golden_cs_lines)

CS_CODE = r"""
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using AiTeammate;

public class Test5208
{
    private static int _pass = 0;
    private static int _fail = 0;

    static Test5208()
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

    private static void RunGolden(int idx, float[] q, float[] ents, int count, float[] ctx, double expected)
    {
        double got;
        bool ok = CrossAttnDraftEvaluator5_208.ForwardRaw(q, ents, count, ctx, out got);
        double err = Math.Abs(got - expected);
        Check(ok && err < 1e-5, string.Format("Golden sample {0} Python<->C# err={1:E2} < 1e-5", idx, err));
    }

    public static int Main(string[] args)
    {
        return RunTests();
    }

    private static int RunTests()
    {
        // 1. Fail-open when weights missing
        bool badLoad = CrossAttnDraftEvaluator5_208.Reload(@"C:\nonexistent_5_208_missing.json");
        Check(!badLoad && !CrossAttnDraftEvaluator5_208.IsLoaded, "Fail-open on missing cross_attn_draft_weights.json");
        double fallbackVal = CrossAttnDraftEvaluator5_208.ScoreCardMarginalResidual(null, null, null);
        Check(Math.Abs(fallbackVal) < 1e-9, "ScoreCardMarginalResidual returns 0.0 when unloaded");

        // 2. Load real weights
        bool loaded = CrossAttnDraftEvaluator5_208.Reload(@"__WEIGHTS_GAME__");
        Check(loaded && CrossAttnDraftEvaluator5_208.IsLoaded, "Loaded real cross_attn_draft_weights.json");

        // 3. Golden alignment (5 samples)
        __GOLDEN_CALLS__

        // 4. Permutation invariance (48 entities shuffled)
        var rng = new Random(5208);
        int nEnt = 48;
        float[] q22 = new float[22];
        for (int i = 0; i < 22; i++) q22[i] = (float)rng.NextDouble();
        float[] ctx10 = new float[10];
        for (int i = 0; i < 10; i++) ctx10[i] = (float)rng.NextDouble();
        float[] entsA = new float[nEnt * 22];
        for (int i = 0; i < entsA.Length; i++) entsA[i] = (float)rng.NextDouble();
        float[] entsB = new float[nEnt * 22];
        int[] perm = new int[nEnt];
        for (int i = 0; i < nEnt; i++) perm[i] = i;
        for (int i = nEnt - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            int tmp = perm[i]; perm[i] = perm[j]; perm[j] = tmp;
        }
        for (int i = 0; i < nEnt; i++)
        {
            Array.Copy(entsA, perm[i] * 22, entsB, i * 22, 22);
        }
        double vA, vB;
        bool okA = CrossAttnDraftEvaluator5_208.ForwardRaw(q22, entsA, nEnt, ctx10, out vA);
        bool okB = CrossAttnDraftEvaluator5_208.ForwardRaw(q22, entsB, nEnt, ctx10, out vB);
        double permErr = Math.Abs(vA - vB);
        Check(okA && okB && permErr < 1e-6, string.Format("Entity permutation invariance err={0:E2} < 1e-6", permErr));

        // 5. Latency benchmark (48 entities, 2000 iterations < 0.20ms avg)
        double dummy;
        CrossAttnDraftEvaluator5_208.ForwardRaw(q22, entsA, nEnt, ctx10, out dummy);
        var sw = Stopwatch.StartNew();
        int iters = 2000;
        for (int i = 0; i < iters; i++)
        {
            CrossAttnDraftEvaluator5_208.ForwardRaw(q22, entsA, nEnt, ctx10, out dummy);
        }
        sw.Stop();
        double avgMs = sw.Elapsed.TotalMilliseconds / iters;
        Check(avgMs < 0.20, string.Format("48-entity inference avg={0:F4}ms < 0.20ms", avgMs));

        Console.WriteLine(string.Format("CSHARP_SUMMARY pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
""".replace("__WEIGHTS_GAME__", WEIGHTS_GAME).replace("__GOLDEN_CALLS__", GOLDEN_CALLS)

SCRATCH_BIN = os.path.join(REPO, "scratch", "bin")
cs_path = os.path.join(SCRATCH_BIN, "Test5208.cs")
exe_path = os.path.join(SCRATCH_BIN, "Test5208.dll")
rc_path = os.path.join(SCRATCH_BIN, "Test5208.runtimeconfig.json")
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
    "/r:" + os.path.join(STS2_DIR, "System.Console.dll"),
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

print("ALL_5_208_TESTS_PASSED")
