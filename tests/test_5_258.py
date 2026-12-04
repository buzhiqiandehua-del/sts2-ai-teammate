#!/usr/bin/env python3
"""Directive #5.258 verification suite:
1. C# in-process curriculum snapshot loaders (Act3Snapshot5_233, Act2BossSnapshot5_233,
   Act2Snapshot5_200, Act1BossSnapshot5_228) filter by AITEAMMATE_PARTY_SIZE, skip empty/0B dirs,
   and keep fallback dirs without player count.
2. boss_w returns 1.0 for Act 2/3 Boss losses and 2.0 / 3.0 for Act 2/3 Boss wins.
"""

from __future__ import annotations

import json
import subprocess
import sys
import tempfile
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64")
MOD_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
DOTNET = r"C:\Program Files\dotnet\dotnet.exe"

sys.path.insert(0, str(REPO / "scripts" / "rl_worker"))
import train_nnue_value as tnv  # noqa: E402

_pass = 0
_fail = 0


def check(cond: bool, msg: str) -> None:
    global _pass, _fail
    if cond:
        _pass += 1
        print(f"[PASS] {msg}")
    else:
        _fail += 1
        print(f"[FAIL] {msg}")


CS_HARNESS = r"""
using System;
using System.Collections.Generic;
using System.IO;
using AiTeammate;

public static class Test5258Runner
{
    static int _pass = 0;
    static int _fail = 0;

    static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[C# PASS] " + msg); }
        else { _fail++; Console.WriteLine("[C# FAIL] " + msg); }
    }

    static void WriteSnap(string root, string name, int actIdx, int playersCount, bool zeroByte)
    {
        string d = Path.Combine(root, name);
        Directory.CreateDirectory(d);
        string mp = Path.Combine(d, "current_run_mp.save");
        if (zeroByte)
        {
            File.WriteAllBytes(mp, new byte[0]);
            return;
        }
        string playersJson = "";
        if (playersCount > 0)
        {
            var items = new List<string>();
            for (int i = 0; i < playersCount; i++)
            {
                items.Add("{\"net_id\":" + (i + 1) + ",\"deck\":[{\"id\":\"STRIKE\"}],\"relics\":[{\"id\":\"BURNING_BLOOD\"}]}");
            }
            playersJson = ",\"players\":[" + string.Join(",", items.ToArray()) + "]";
        }
        File.WriteAllText(mp, "{\"current_act_index\":" + actIdx + playersJson + "}");
    }

    public static int Main(string[] args)
    {
        string stsDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64";
        string modDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate";
        string scratchBin = @"F:\dev\AiTeammate\scratch\bin";
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, System.ResolveEventArgs e)
        {
            string dllName = new System.Reflection.AssemblyName(e.Name).Name + ".dll";
            string[] searchDirs = new string[] { scratchBin, modDir, stsDir };
            for (int i = 0; i < searchDirs.Length; i++)
            {
                string p = Path.Combine(searchDirs[i], dllName);
                if (File.Exists(p)) return System.Reflection.Assembly.LoadFrom(p);
            }
            return null;
        };
        return RunAll(args[0]);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static int RunAll(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "snap-empty"));
        WriteSnap(root, "snap-zerobyte", 2, 2, true);
        WriteSnap(root, "snap-a1-2p", 0, 2, false);
        WriteSnap(root, "snap-a1-4p", 0, 4, false);
        WriteSnap(root, "snap-a2-2p", 1, 2, false);
        WriteSnap(root, "snap-a2-4p", 1, 4, false);
        WriteSnap(root, "snap-a3-2p", 2, 2, false);
        WriteSnap(root, "snap-a3-4p", 2, 4, false);
        WriteSnap(root, "snap-a3-unk", 2, 0, false);

        Environment.SetEnvironmentVariable("AITEAMMATE_PARTY_SIZE", "2");
        var a3_2p = Act3Snapshot5_233.ListCurriculumSnapshots(root);
        Check(a3_2p.Count == 2 && a3_2p[0].EndsWith("snap-a3-2p") && a3_2p[1].EndsWith("snap-a3-unk"),
            "Act3Snapshot5_233 filters AITEAMMATE_PARTY_SIZE=2 + fallback, skips 4P/empty/0B (count=" + a3_2p.Count + ")");

        var a2b_2p = Act2BossSnapshot5_233.ListCurriculumSnapshots(root);
        Check(a2b_2p.Count == 1 && a2b_2p[0].EndsWith("snap-a2-2p"),
            "Act2BossSnapshot5_233 filters AITEAMMATE_PARTY_SIZE=2 (count=" + a2b_2p.Count + ")");

        var a2_2p = Act2Snapshot5_200.ListCurriculumSnapshots(root);
        Check(a2_2p.Count == 3,
            "Act2Snapshot5_200 filters AITEAMMATE_PARTY_SIZE=2 (count=" + a2_2p.Count + ")");

        var a1b_2p = Act1BossSnapshot5_228.ListCurriculumSnapshots(root);
        Check(a1b_2p.Count == 1 && a1b_2p[0].EndsWith("snap-a1-2p"),
            "Act1BossSnapshot5_228 filters AITEAMMATE_PARTY_SIZE=2 (count=" + a1b_2p.Count + ")");

        Environment.SetEnvironmentVariable("AITEAMMATE_PARTY_SIZE", "4");
        var a3_4p = Act3Snapshot5_233.ListCurriculumSnapshots(root);
        Check(a3_4p.Count == 2 && a3_4p[0].EndsWith("snap-a3-4p") && a3_4p[1].EndsWith("snap-a3-unk"),
            "Act3Snapshot5_233 filters AITEAMMATE_PARTY_SIZE=4 + fallback (count=" + a3_4p.Count + ")");

        Environment.SetEnvironmentVariable("AITEAMMATE_PARTY_SIZE", null);
        var a3_all = Act3Snapshot5_233.ListCurriculumSnapshots(root);
        Check(a3_all.Count == 3,
            "Act3Snapshot5_233 includes all non-empty Act 3 snaps when AITEAMMATE_PARTY_SIZE unset (count=" + a3_all.Count + ")");

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    # 1. Verify boss_w loss=1.0x and win=2.0x/3.0x
    w2w, _ = tnv.compute_boss_sample_weight(["MONSTER.THE_INSATIABLE"], "win", is_boss=True)
    w2l, _ = tnv.compute_boss_sample_weight(["MONSTER.THE_INSATIABLE"], "lose", is_boss=True)
    w3w, _ = tnv.compute_boss_sample_weight(["MONSTER.AEONGLASS"], "win", is_boss=True)
    w3l, _ = tnv.compute_boss_sample_weight(["MONSTER.TEST_SUBJECT"], "lose", is_boss=True)
    check(w2w == 2.0 and w2l == 1.0, f"Act 2 Boss win=2.0x ({w2w}), loss=1.0x ({w2l})")
    check(w3w == 3.0 and w3l == 1.0, f"Act 3 Boss win=3.0x ({w3w}), loss=1.0x ({w3l})")

    # 2. Verify C# in-process snapshot loaders
    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    cs_path = scratch_bin / "Test5258Runner.cs"
    exe_path = scratch_bin / "Test5258Runner.exe"
    rc_path = scratch_bin / "Test5258Runner.runtimeconfig.json"
    cs_path.write_text(CS_HARNESS, encoding="utf-8")

    refs = [
        f"/r:{STS2_DIR / r}"
        for r in (
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Collections.dll", "System.ComponentModel.Primitives.dll", "System.Console.dll",
            "System.Diagnostics.Process.dll", "System.IO.dll", "System.IO.FileSystem.dll",
            "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
        )
    ]
    refs.append(f"/r:{MOD_DIR / 'AiTeammate.dll'}")
    subprocess.run(
        [CSC, "/nostdlib", "/noconfig", "/nowarn:1685,1701,1702", "/target:exe", f"/out:{exe_path}"] + refs + [str(cs_path)],
        check=True,
    )
    rc_path.write_text(
        json.dumps({"runtimeOptions": {"tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}),
        encoding="utf-8",
    )
    with tempfile.TemporaryDirectory() as td:
        proc = subprocess.run([DOTNET, "exec", str(exe_path), td], check=False)
    for tmp in (cs_path, exe_path, rc_path):
        try:
            tmp.unlink()
        except OSError:
            pass
    check(proc.returncode == 0, f"C# Test5258Runner exited rc={proc.returncode}")

    print(f"\n[test_5_258] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
