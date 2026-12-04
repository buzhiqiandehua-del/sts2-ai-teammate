import json
import os
import random
import shutil
import subprocess
import sys
import tempfile

REPO = r"F:\dev\AiTeammate"
STS2_DIR = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
WEIGHTS_MOD = os.path.join(REPO, "mod", "deepsets_draft_weights.json")
WEIGHTS_GAME = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate\deepsets_draft_weights.json"
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
SRC_RC = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\scratch\test_battle_trace_unit.runtimeconfig.json"

sys.path.insert(0, os.path.join(REPO, "scripts", "rl_worker"))
import train_deepsets_draft as ds  # noqa: E402

passed = 0
failed = 0


def check(cond, name):
    global passed, failed
    if cond:
        passed += 1
        print("[PASS] " + name)
    else:
        failed += 1
        print("[FAIL] " + name)


check(os.path.exists(WEIGHTS_MOD) and os.path.exists(WEIGHTS_GAME), "Exported deepsets_draft_weights.json to mod/ and mods/AiTeammate/")
with open(WEIGHTS_MOD, "r", encoding="utf-8") as fh:
    payload = json.load(fh)
check(payload.get("deepsets_version") == 1 and payload.get("alpha") == 25.0, "Payload has deepsets_version=1 and alpha=25.0")
check(len(payload.get("golden_samples", [])) == 5, "Payload contains 5 golden_samples")
metrics = payload.get("metrics", {})
check(metrics.get("val_mse", 999.0) < metrics.get("baseline_mse", 0.0) and metrics.get("pearson_r", 0.0) > 0.0,
      f"Quality gate passed (val_mse={metrics.get('val_mse')} < baseline={metrics.get('baseline_mse')}, r={metrics.get('pearson_r')})")

# Test Python permutation invariance
g0 = payload["golden_samples"][0]
net_dim = len(payload["w_rho3"])
def rebuild_net(p):
    def unflat(arr, r, c):
        return [arr[i * c:(i + 1) * c] for i in range(r)]
    return {
        "w_card": unflat(p["w_card"], ds.CARD_HIDDEN, ds.CARD_DIM),
        "b_card": p["b_card"],
        "w_relic": unflat(p["w_relic"], ds.RELIC_HIDDEN, ds.RELIC_DIM),
        "b_relic": p["b_relic"],
        "w_rho1": unflat(p["w_rho1"], ds.RHO_H1, ds.RHO_IN),
        "b_rho1": p["b_rho1"],
        "w_rho2": unflat(p["w_rho2"], ds.RHO_H2, ds.RHO_H1),
        "b_rho2": p["b_rho2"],
        "w_rho3": p["w_rho3"],
        "b_rho3": p["b_rho3"],
    }

net = rebuild_net(payload)
s_orig = {"self": g0["self"][:], "ally": g0["ally"][:], "relics": g0["relics"][:], "ctx": g0["ctx"][:]}
v_orig, _ = ds.forward_sample(net, s_orig)
rng = random.Random(123)
s_perm = {"self": g0["self"][:], "ally": g0["ally"][:], "relics": g0["relics"][:], "ctx": g0["ctx"][:]}
rng.shuffle(s_perm["self"])
rng.shuffle(s_perm["ally"])
rng.shuffle(s_perm["relics"])
v_perm, _ = ds.forward_sample(net, s_perm)
check(abs(v_orig - v_perm) < 1e-6, f"Python DeepSets permutation invariance (diff={abs(v_orig - v_perm):.2e})")

# C# cross-language golden, permutation, benchmark (<0.10ms), and fail-open checks
with tempfile.TemporaryDirectory() as tmp:
    cs_src = os.path.join(tmp, "Test5195.cs")
    cs_exe = os.path.join(tmp, "Test5195.exe")
    with open(cs_src, "w", encoding="utf-8") as fh:
        fh.write(r'''using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using AiTeammate;

public static class Test5195
{
    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object s, ResolveEventArgs a)
        {
            string shortName = new AssemblyName(a.Name).Name + ".dll";
            string[] dirs = new string[]
            {
                @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64",
                @"F:\dev\AiTeammate\mod"
            };
            foreach (string d in dirs)
            {
                string candidate = Path.Combine(d, shortName);
                if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
            }
            return null;
        };
        return Run(args[0], args[1]);
    }

    static float[][] ParseMat(string s, int cols)
    {
        if (string.IsNullOrEmpty(s)) return new float[0][];
        string[] rows = s.Split('|');
        float[][] res = new float[rows.Length][];
        for (int i = 0; i < rows.Length; i++)
        {
            string[] ps = rows[i].Split(',');
            res[i] = new float[cols];
            for (int j = 0; j < cols && j < ps.Length; j++)
                res[i][j] = float.Parse(ps[j], CultureInfo.InvariantCulture);
        }
        return res;
    }

    static float[] ParseVec(string s, int cols)
    {
        float[] res = new float[cols];
        if (string.IsNullOrEmpty(s)) return res;
        string[] ps = s.Split(',');
        for (int j = 0; j < cols && j < ps.Length; j++)
            res[j] = float.Parse(ps[j], CultureInfo.InvariantCulture);
        return res;
    }

    static int Run(string weightsPath, string goldenTsv)
    {
        int fail = 0;
        Action<bool, string> chk = delegate(bool cond, string msg)
        {
            Console.WriteLine((cond ? "[PASS] " : "[FAIL] ") + msg);
            if (!cond) fail++;
        };

        // 1. Fail-open on nonexistent weights
        chk(!DeckDeepSetsEvaluator5_195.LoadFromPath(@"Z:\nonexistent_5195.json", true), "Fail-open returns false on missing weights");
        chk(Math.Abs(DeckDeepSetsEvaluator5_195.ScoreMarginalResidual(null, null, null)) < 1e-9, "ScoreMarginalResidual returns 0.0 when null/unloaded");

        // 2. Load real trained weights
        bool loaded = DeckDeepSetsEvaluator5_195.LoadFromPath(weightsPath, true);
        chk(loaded && Math.Abs(DeckDeepSetsEvaluator5_195.Alpha - 25.0) < 1e-6, "Loaded real DeepSets weights with alpha=25.0");

        // 3. Cross-language golden samples (5 samples: V_base + Marginal dV)
        string[] lines = File.ReadAllLines(goldenTsv);
        double maxErr = 0.0;
        float[][] benchSelf = null;
        float[][] benchAlly = null;
        float[][] benchRelics = null;
        float[] benchCtx = null;
        float[] benchCand = null;

        for (int i = 0; i < lines.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i])) continue;
            string[] cols = lines[i].Split('\t');
            float[][] self = ParseMat(cols[0], 18);
            float[][] ally = ParseMat(cols[1], 18);
            float[][] rel = ParseMat(cols[2], 12);
            float[] ctx = ParseVec(cols[3], 10);
            float[] cand = ParseVec(cols[4], 18);
            double pyBase = double.Parse(cols[5], CultureInfo.InvariantCulture);
            double pyDelta = double.Parse(cols[6], CultureInfo.InvariantCulture);

            double csBase = 0.0, csDelta = 0.0;
            bool ok1 = DeckDeepSetsEvaluator5_195.ForwardDeckRaw(self, self.Length, ally, ally.Length, rel, rel.Length, ctx, out csBase);
            bool ok2 = DeckDeepSetsEvaluator5_195.MarginalSynergyFromRaw(self, self.Length, ally, ally.Length, rel, rel.Length, ctx, cand, out csDelta);
            if (!ok1 || !ok2) fail++;
            double err1 = Math.Abs(csBase - pyBase);
            double err2 = Math.Abs(csDelta - pyDelta);
            if (err1 > maxErr) maxErr = err1;
            if (err2 > maxErr) maxErr = err2;

            if (i == 0)
            {
                benchSelf = self; benchAlly = ally; benchRelics = rel; benchCtx = ctx; benchCand = cand;
                // 4. C# permutation invariance
                float[][] revSelf = new float[self.Length][];
                for (int r = 0; r < self.Length; r++) revSelf[r] = self[self.Length - 1 - r];
                double csPerm = 0.0;
                DeckDeepSetsEvaluator5_195.ForwardDeckRaw(revSelf, revSelf.Length, ally, ally.Length, rel, rel.Length, ctx, out csPerm);
                chk(Math.Abs(csPerm - csBase) < 1e-6, "C# DeepSets permutation invariance (diff=" + Math.Abs(csPerm - csBase).ToString("E2") + ")");
            }
        }
        chk(maxErr < 1e-5, "Python <-> C# DeepSets golden error < 1e-5 (maxErr=" + maxErr.ToString("E2") + ")");

        // 5. Latency benchmark (< 0.10 ms per MarginalSynergyFromRaw call)
        double dummy = 0.0;
        for (int w = 0; w < 20; w++)
            DeckDeepSetsEvaluator5_195.MarginalSynergyFromRaw(benchSelf, benchSelf.Length, benchAlly, benchAlly.Length, benchRelics, benchRelics.Length, benchCtx, benchCand, out dummy);
        var sw = Stopwatch.StartNew();
        for (int k = 0; k < 1000; k++)
            DeckDeepSetsEvaluator5_195.MarginalSynergyFromRaw(benchSelf, benchSelf.Length, benchAlly, benchAlly.Length, benchRelics, benchRelics.Length, benchCtx, benchCand, out dummy);
        sw.Stop();
        double avgMs = sw.Elapsed.TotalMilliseconds / 1000.0;
        chk(avgMs < 0.10, "MarginalSynergyFromRaw latency < 0.10ms (avg=" + avgMs.ToString("F4", CultureInfo.InvariantCulture) + "ms)");

        return fail > 0 ? 1 : 0;
    }
}
''')

    golden_tsv = os.path.join(tmp, "golden.tsv")
    with open(golden_tsv, "w", encoding="utf-8") as fh:
        for g in payload["golden_samples"]:
            def fmt_mat(m):
                return "|".join(",".join(str(x) for x in r) for r in m)
            def fmt_vec(v):
                return ",".join(str(x) for x in v)
            fh.write("\t".join([
                fmt_mat(g["self"]), fmt_mat(g["ally"]), fmt_mat(g["relics"]),
                fmt_vec(g["ctx"]), fmt_vec(g["cand"]), str(g["v_base"]), str(g["delta_v"])
            ]) + "\n")

    refs = [
        os.path.join(STS2_DIR, "mscorlib.dll"),
        os.path.join(STS2_DIR, "netstandard.dll"),
        os.path.join(STS2_DIR, "System.Private.CoreLib.dll"),
        os.path.join(STS2_DIR, "System.Runtime.dll"),
        os.path.join(STS2_DIR, "System.Collections.dll"),
        os.path.join(STS2_DIR, "System.Console.dll"),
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

    tmp_exe = os.path.join(STS2_DIR, "_tmp_test_5_195.exe")
    tmp_rc = os.path.join(STS2_DIR, "_tmp_test_5_195.runtimeconfig.json")
    try:
        shutil.copy2(cs_exe, tmp_exe)
        shutil.copy2(SRC_RC, tmp_rc)
        run = subprocess.run(["dotnet", tmp_exe, WEIGHTS_MOD, golden_tsv],
                             capture_output=True, text=True, encoding="utf-8", errors="replace")
        print(run.stdout.strip())
        if run.returncode != 0:
            failed += 1
        else:
            passed += 6
    finally:
        for p in (tmp_exe, tmp_rc):
            if os.path.exists(p):
                try:
                    os.remove(p)
                except Exception:
                    pass

print(f"Summary: {passed} passed, {failed} failed")
sys.exit(1 if failed > 0 else 0)
