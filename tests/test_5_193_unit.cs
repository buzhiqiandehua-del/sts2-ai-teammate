using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using AiTeammate;

// ============================================================================
// Directive #5.193 acceptance suite - C# half (NNUE inference, fail-open,
// golden alignment, performance, Task 0 deck-diet anchors).
// ============================================================================
public static class Test5193Unit
{
    static int Passed = 0;
    static int Failed = 0;

    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object s, ResolveEventArgs a)
        {
            string shortName = new AssemblyName(a.Name).Name + ".dll";
            string[] dirs = new string[]
            {
                @"F:\dev\AiTeammate\mod",
                @"F:\dev\AiTeammate\scratch\bin",
                @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate",
                @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
            };
            foreach (string d in dirs)
            {
                string candidate = Path.Combine(d, shortName);
                if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
            }
            return null;
        };

        string real = Environment.GetEnvironmentVariable("AITEAMMATE_NNUE_PATH");
        Assert(!string.IsNullOrEmpty(real) && File.Exists(real), "T0 real weight file path is supplied");
        if (string.IsNullOrEmpty(real) || !File.Exists(real))
        {
            Console.WriteLine("RESULT pass=" + Passed + " fail=" + Failed);
            return 1;
        }

        TestFeatureContract();
        Assert(CombatNnueEvaluator5_193.LoadFromPath(real, true), "T1 real weights load successfully");
        Assert(CombatNnueEvaluator5_193.IsLoaded, "T1 evaluator is enabled after valid load");
        Assert(CombatNnueEvaluator5_193.LoadedPath == real, "T1 loaded path recorded");

        TestGolden(real);
        TestPerformance();
        TestFailOpen(real);
        Assert(CombatNnueEvaluator5_193.LoadFromPath(real, true), "T4 real weights restored after fail-open battery");
        TestHardGuard();
        TestTask0();

        Console.WriteLine(string.Format("RESULT pass={0} fail={1}", Passed, Failed));
        return Failed == 0 ? 0 : 1;
    }

    static void Assert(bool cond, string name)
    {
        if (cond) { Passed++; Console.WriteLine("[PASS] " + name); }
        else { Failed++; Console.WriteLine("[FAIL] " + name); }
    }

    static void Near(double expect, double actual, double eps, string name)
    {
        Assert(Math.Abs(expect - actual) < eps,
            name + " (expect " + expect.ToString("R", CultureInfo.InvariantCulture)
            + ", got " + actual.ToString("R", CultureInfo.InvariantCulture) + ")");
    }

    static void TestFeatureContract()
    {
        Assert(CombatNnueEvaluator5_193.FeatureNames.Length == 48, "T0.1 FeatureNames has 48 dimensions");
        Assert(CombatNnueEvaluator5_193.FeatureNames[0] == "self_hp_ratio"
            && CombatNnueEvaluator5_193.FeatureNames[15] == "self_deck_size_norm"
            && CombatNnueEvaluator5_193.FeatureNames[28] == "is_lethal_available"
            && CombatNnueEvaluator5_193.FeatureNames[47] == "sim_cards_played_norm",
            "T0.2 48-dim contract anchors match the Python trainer");
        Assert(CombatNnueEvaluator5_193.InputDim == 48 && CombatNnueEvaluator5_193.Hidden1 == 64
            && CombatNnueEvaluator5_193.Hidden2 == 32 && CombatNnueEvaluator5_193.WeightCount == 5249,
            "T0.3 fixed 48->64->32->1 topology (5249 params)");
    }

    static void TestGolden(string real)
    {
        Assert(Golden5193.Inputs.Length == 5 && Golden5193.Outputs.Length == 5,
            "T2.1 five golden samples exported from real weights");
        double maxErr = 0.0;
        for (int i = 0; i < Golden5193.Inputs.Length; i++)
        {
            float[] input = new float[48];
            for (int j = 0; j < 48; j++) input[j] = (float)Golden5193.Inputs[i][j];
            double value = 0.0;
            bool ok = CombatNnueEvaluator5_193.ForwardNormalized(input, out value);
            Assert(ok, "T2.2." + i + " forward succeeded");
            maxErr = Math.Max(maxErr, Math.Abs(value - Golden5193.Outputs[i]));
        }
        Assert(maxErr < 1e-5, "T2.3 Python <-> C# golden max abs error < 1e-5 (got "
            + maxErr.ToString("E3", CultureInfo.InvariantCulture) + ")");
    }

    static void TestPerformance()
    {
        float[] input = new float[48];
        for (int i = 0; i < 48; i++) input[i] = (float)Golden5193.Inputs[0][i];
        double sink = 0.0;
        for (int i = 0; i < 500; i++) CombatNnueEvaluator5_193.ForwardNormalized(input, out sink);
        Stopwatch sw = Stopwatch.StartNew();
        for (int i = 0; i < 10000; i++) CombatNnueEvaluator5_193.ForwardNormalized(input, out sink);
        sw.Stop();
        double avg = sw.Elapsed.TotalMilliseconds / 10000.0;
        Assert(avg < 0.05, "T3 10,000 forward passes average < 0.05ms (got "
            + avg.ToString("F6", CultureInfo.InvariantCulture) + "ms)");
    }

    static void TestFailOpen(string real)
    {
        string dir = Path.GetDirectoryName(real);
        string missing = Environment.GetEnvironmentVariable("AITEAMMATE_NNUE_MISSING_PATH");
        string bad = Environment.GetEnvironmentVariable("AITEAMMATE_NNUE_BAD_PATH");
        string nan = Environment.GetEnvironmentVariable("AITEAMMATE_NNUE_NAN_PATH");
        string dim = Environment.GetEnvironmentVariable("AITEAMMATE_NNUE_DIM_PATH");
        if (string.IsNullOrEmpty(missing)) missing = Path.Combine(dir, "nnue_value_weights_missing_5_193.json");
        if (string.IsNullOrEmpty(bad)) bad = Path.Combine(dir, "nnue_value_weights_bad_5_193.json");
        if (string.IsNullOrEmpty(nan)) nan = Path.Combine(dir, "nnue_value_weights_nan_5_193.json");
        if (string.IsNullOrEmpty(dim)) dim = Path.Combine(dir, "nnue_value_weights_dim_5_193.json");
        if (File.Exists(missing)) File.Delete(missing);

        Assert(!CombatNnueEvaluator5_193.LoadFromPath(missing, true), "T4.1 missing file rejected");
        Assert(!CombatNnueEvaluator5_193.IsLoaded, "T4.1 missing file disables residual");
        Assert(!CombatNnueEvaluator5_193.LoadFromPath(bad, true), "T4.2 corrupt JSON rejected");
        Assert(!CombatNnueEvaluator5_193.IsLoaded, "T4.2 corrupt JSON disables residual");
        Assert(!CombatNnueEvaluator5_193.LoadFromPath(nan, true), "T4.3 NaN weight rejected");
        Assert(!CombatNnueEvaluator5_193.IsLoaded, "T4.3 NaN weight disables residual");
        Assert(!CombatNnueEvaluator5_193.LoadFromPath(dim, true), "T4.4 wrong dimension rejected");
        Assert(!CombatNnueEvaluator5_193.IsLoaded, "T4.4 wrong dimension disables residual");

        Assert(CombatNnueEvaluator5_193.LoadFromPath(real, true), "T4.5 valid weights reload after failures");
        float[] nanInput = new float[48];
        for (int i = 0; i < 48; i++) nanInput[i] = (float)Golden5193.Inputs[0][i];
        nanInput[0] = float.NaN;
        double value = -123.0;
        Assert(!CombatNnueEvaluator5_193.ForwardRaw(nanInput, out value), "T4.6 NaN feature returns false");
        Assert(value == 0.0, "T4.6 NaN feature yields zero residual");
    }

    static void TestHardGuard()
    {
        double r = CombatNnueEvaluator5_193.TerminalResidual(
            null, null, null, 0, 200.0, 200.0, false, false, -1000.0);
        Assert(r == 0.0, "T5.1 hard-veto score is never rescued by NNUE residual");
        Assert(CombatNnueEvaluator5_193.MaxResidual == 15.0,
            "T5.2 bounded residual amplitude is +/-15");
    }

    static void TestTask0()
    {
        Near(20.0, DeckDietPolicy5_192.SkipThreshold(12, 0.0), 0.001, "T6.1 Task0 <=13 skip stays 20");
        Near(46.0, DeckDietPolicy5_192.SkipThreshold(16, 0.0), 0.001, "T6.2 Task0 16-card anchor is 46.0");
        Near(78.0, DeckDietPolicy5_192.SkipThreshold(25, 0.0), 0.001, "T6.3 Task0 >=22 anchor is 78");
        Assert(DeckDietPolicy5_192.SkipThreshold(14, 0.0) < DeckDietPolicy5_192.SkipThreshold(16, 0.0)
            && DeckDietPolicy5_192.SkipThreshold(16, 0.0) < DeckDietPolicy5_192.SkipThreshold(19, 0.0)
            && DeckDietPolicy5_192.SkipThreshold(19, 0.0) < DeckDietPolicy5_192.SkipThreshold(22, 0.0),
            "T6.4 Task0 skip threshold remains monotonic");
    }
}
