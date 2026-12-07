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
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

public static class TestBlackscreenFixes5_271
{
    static int _passed = 0, _failed = 0;
    static void Assert(bool cond, string msg)
    {
        if (cond) { _passed++; Console.WriteLine("[PASS] " + msg); }
        else { _failed++; Console.WriteLine("[FAIL] " + msg); }
    }

    public static int Main(string[] args)
    {
        string dataDir = args[0];
        string modDll = args[1];
        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        {
            string p = System.IO.Path.Combine(dataDir, name.Name + ".dll");
            return System.IO.File.Exists(p) ? ctx.LoadFromAssemblyPath(p) : null;
        };
        return Run(modDll);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(string modDll)
    {
        AssemblyLoadContext alc = new AssemblyLoadContext("Test5271Alc", false);
        Assembly modAsm = alc.LoadFromAssemblyPath(modDll);

        // 1. ReloadGenerationWatchdog5_262.IsRunGenCurrent survives RoomGen bump, blocks RunGen bump
        Type wd = modAsm.GetType("AiTeammate.ReloadGenerationWatchdog5_262");
        PropertyInfo pRunGen = wd.GetProperty("RunGen");
        PropertyInfo pRoomGen = wd.GetProperty("RoomGen");
        MethodInfo mIsRunCurrent = wd.GetMethod("IsRunGenCurrent", new[] { typeof(int) });
        MethodInfo mIsRoomCurrent = wd.GetMethod("IsRoomGenCurrent", new[] { typeof(int) });
        MethodInfo mReset = wd.GetMethod("ResetForTests");
        MethodInfo mObs = wd.GetMethod("ObserveState");

        Assert(mIsRunCurrent != null, "T1.1 IsRunGenCurrent exists on ReloadGenerationWatchdog5_262");
        mReset.Invoke(null, null);
        int r0 = (int)pRunGen.GetValue(null);
        Assert((bool)mIsRunCurrent.Invoke(null, new object[] { r0 }), "T1.2 IsRunGenCurrent(r0) == true initially");

        // Simulate LoadRun -> EnterRoom transition: same run object, different room object
        object fakeRun = new object();
        object roomA = new object();
        object roomB = new object();
        mObs.Invoke(null, new object[] { fakeRun, roomA, null, 0, false, false, false, false });
        int rLoad = (int)pRunGen.GetValue(null);
        int rmLoad = (int)pRoomGen.GetValue(null);
        mObs.Invoke(null, new object[] { fakeRun, roomB, null, 0, false, false, false, false });
        Assert(!(bool)mIsRoomCurrent.Invoke(null, new object[] { rmLoad }), "T1.3 RoomGen advanced on room transition");
        Assert((bool)mIsRunCurrent.Invoke(null, new object[] { rLoad }), "T1.4 RunGen stays current across LoadRun->EnterRoom (no false Hextech drop)");

        // Simulate actual SL reload (new RunState instance)
        object fakeRun2 = new object();
        mObs.Invoke(null, new object[] { fakeRun2, roomA, null, 0, false, false, false, false });
        Assert(!(bool)mIsRunCurrent.Invoke(null, new object[] { rLoad }), "T1.5 RunGen invalidates after real SL reload");

        // 2. HextechCompatBridge startup hook & remote multiplayer gate
        Type hx = modAsm.GetType("AiTeammate.HextechCompatBridge");
        MethodInfo mReg = hx.GetMethod("RegisterAssemblyLoadHook", Type.EmptyTypes);
        MethodInfo mGate = hx.GetMethod("CanAutoRespondByState");
        Assert(mReg != null, "T2.1 HextechCompatBridge.RegisterAssemblyLoadHook exists");
        mReg.Invoke(null, null); // safe no-op when HextechRunes not loaded
        Assert((bool)mGate.Invoke(null, new object[] { true, false, false, false, 2UL }), "T2.2 LocalDuo bot allowed");
        Assert(!(bool)mGate.Invoke(null, new object[] { false, true, false, false, 2UL }), "T2.3 Real remote multiplayer strictly blocked");
        Assert(!(bool)mGate.Invoke(null, new object[] { false, false, true, false, 2UL }), "T2.4 Vanilla 1P strictly blocked");
        Assert(!(bool)mGate.Invoke(null, new object[] { true, false, false, false, 1UL }), "T2.5 Human P1 strictly blocked");

        // 3. FlowCoordinator.CurrentAutoRemovalPlayer exists for 3P/4P shop removal
        Type fc = modAsm.GetType("AiTeammate.FlowCoordinator");
        FieldInfo fRemPlayer = fc.GetField("CurrentAutoRemovalPlayer", BindingFlags.Public | BindingFlags.Static);
        Assert(fRemPlayer != null, "T3.1 FlowCoordinator.CurrentAutoRemovalPlayer field exists");

        Console.WriteLine(string.Format("SUMMARY: passed={0} failed={1}", _passed, _failed));
        return _failed == 0 ? 0 : 1;
    }
}
'''

def static_checks():
    passed = 0
    failed = 0
    def chk(cond, label):
        nonlocal passed, failed
        if cond:
            passed += 1
            print(f"[PASS] {label}")
        else:
            failed += 1
            print(f"[FAIL] {label}")

    with open(os.path.join(REPO, "src", "AiTeammateMod.cs"), encoding="utf-8") as f:
        mod_src = f.read()
    chk("HextechCompatBridge.RegisterAssemblyLoadHook();" in mod_src, "S1 AiTeammateMod registers Hextech AssemblyLoad hook at startup")

    with open(os.path.join(REPO, "src", "FlowAndRoomPatches.cs"), encoding="utf-8") as f:
        flow_src = f.read()
    chk("RunManagerEnterRoomPrefix exception:" in flow_src
        and "RunManagerEnterRoomPostfix exception:" in flow_src
        and "AbstractRoomEnterPrefix exception:" in flow_src
        and "AbstractRoomEnterPostfix exception:" in flow_src,
        "S2 All 4 RoomEnterLifecyclePatches have outer try-catch protection")
    chk("ExecuteAllBotsShopVisitAsync exception:" in flow_src
        and "await Task.Delay(150);" in flow_src,
        "S3 ExecuteAllBotsShopVisitAsync has outer try-catch and defers off EnterRoom transition stack")
    chk("FlowCoordinator.CurrentAutoRemovalPlayer ?? FlowCoordinator.GetPlayer2()" in flow_src,
        "S4 DoLocalMerchantCardRemovalPrefix uses CurrentAutoRemovalPlayer for 3P/4P bots")
    return passed, failed

def main():
    sp, sf = static_checks()
    tmp = tempfile.mkdtemp(prefix="test_5_271_")
    try:
        src_path = os.path.join(tmp, "Test5271.cs")
        out_dll = os.path.join(tmp, "Test5271.dll")
        rcfg = os.path.join(tmp, "Test5271.runtimeconfig.json")
        with open(src_path, "w", encoding="utf-8") as f:
            f.write(CS_HARNESS)
        with open(rcfg, "w", encoding="utf-8") as f:
            f.write('{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.15"}}}')
        refs = ["mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll", "System.Runtime.Loader.dll", "System.Console.dll", "GodotSharp.dll", "sts2.dll", "0Harmony.dll"]
        cmd = [CSC, "/nostdlib", "/noconfig", "/target:exe", "/nowarn:1685,1701,1702", "/utf8output", f"/out:{out_dll}"] + [f"/r:{os.path.join(DATA_DIR, r)}" for r in refs] + [src_path]
        rc = subprocess.run(cmd, capture_output=True, text=True)
        if rc.returncode != 0:
            print("COMPILE FAILED:\n", rc.stdout, rc.stderr)
            return 1
        rr = subprocess.run(["dotnet", "exec", "--runtimeconfig", rcfg, out_dll, DATA_DIR, MOD_DLL], capture_output=True, text=True)
        print(rr.stdout)
        if rr.stderr:
            print("STDERR:\n", rr.stderr)
        return 0 if (sf == 0 and rr.returncode == 0) else 1
    finally:
        shutil.rmtree(tmp, ignore_errors=True)

if __name__ == "__main__":
    sys.exit(main())
