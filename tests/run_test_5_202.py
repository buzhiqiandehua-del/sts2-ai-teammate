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
    cs_src = os.path.join(tmp, "Test5202.cs")
    cs_exe = os.path.join(tmp, "Test5202.exe")
    with open(cs_src, "w", encoding="utf-8") as fh:
        fh.write(r'''using System;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using AiTeammate;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;

class Test5202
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
        // 1. Verify IL-verified skip methods exist on NCardRewardSelectionScreen & NCardRewardAlternativeButton
        var scrType = typeof(NCardRewardSelectionScreen);
        var btnType = typeof(NCardRewardAlternativeButton);
        var mForceClick = btnType.GetMethod("ForceClick", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        var mAlt = scrType.GetMethod("OnAlternateRewardSelected", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new Type[] { typeof(int) }, null);
        var fComp = scrType.GetField("_completionSource", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        Assert(mForceClick != null && mAlt != null && fComp != null,
            "sts2.dll NCardRewardAlternativeButton.ForceClick, OnAlternateRewardSelected(int), and _completionSource exist");

        // 2. Verify OnAlternateRewardSelected(0) sets _completionSource result cleanly on uninitialized screen
        var scr = (NCardRewardSelectionScreen)FormatterServices.GetUninitializedObject(scrType);
        var fOpts = scrType.GetField("_options", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        var tcs = new TaskCompletionSource<int?>();
        fOpts.SetValue(scr, new MegaCrit.Sts2.Core.Entities.Cards.CardCreationResult[3]);
        fComp.SetValue(scr, tcs);
        mAlt.Invoke(scr, new object[] { 0 });
        Assert(tcs.Task.IsCompleted && tcs.Task.Result.HasValue && tcs.Task.Result.Value == 3,
            "OnAlternateRewardSelected(0) resolves _completionSource to _options.Count + 0 (Skip)");

        // 3. Verify 3-stage anti-stall state machine
        P1CardRewardSkipGuard5_202.Reset();
        int h1 = 12345;
        int h2 = 67890;
        Assert(P1CardRewardSkipGuard5_202.NextStage(h1) == 1, "Same screen attempt 1 -> Stage 1 (ForceClick / OnAlternate)");
        Assert(P1CardRewardSkipGuard5_202.NextStage(h1) == 2, "Same screen attempt 2 -> Stage 2 (TrySetResult + Remove)");
        Assert(P1CardRewardSkipGuard5_202.NextStage(h1) == 3, "Same screen attempt 3 -> Stage 3 (SelectCard fallback)");
        Assert(P1CardRewardSkipGuard5_202.NextStage(h1) == 3, "Same screen attempt 4 stays at Stage 3");
        Assert(P1CardRewardSkipGuard5_202.NextStage(h2) == 1, "New screen instance resets cleanly to Stage 1");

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
        os.path.join(STS2_DIR, "GodotSharp.dll"),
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

    tmp_exe = os.path.join(STS2_DIR, "_tmp_test_5_202.exe")
    tmp_rc = os.path.join(STS2_DIR, "_tmp_test_5_202.runtimeconfig.json")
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
