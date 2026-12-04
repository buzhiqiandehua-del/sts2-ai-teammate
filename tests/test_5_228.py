#!/usr/bin/env python3
"""Directive #5.228 unit tests: Act 1 Boss Segment Curriculum (--act1-boss-curriculum)."""

import os
import py_compile
import sys
import tempfile

REPO_ROOT = r"F:\dev\AiTeammate"
SCRIPTS_DIR = os.path.join(REPO_ROOT, "scripts")
if SCRIPTS_DIR not in sys.path:
    sys.path.insert(0, SCRIPTS_DIR)

import headless_climb_runner as hcr


def assert_true(cond, msg):
    if not cond:
        raise AssertionError(msg)


def test_runner_cli_and_mutual_exclusion():
    py_compile.compile(os.path.join(SCRIPTS_DIR, "headless_climb_runner.py"), doraise=True)

    args = hcr.parse_args(["--runs", "5", "--act1-boss-curriculum", "--act1-boss-snapshot-dir", r"C:\tmp\a1boss"])
    assert_true(args.act1_boss_curriculum is True, "act1_boss_curriculum flag not parsed")
    assert_true(args.act1_boss_snapshot_dir == r"C:\tmp\a1boss", "act1_boss_snapshot_dir not parsed")

    env = hcr.build_env(args, 5, r"C:\tmp\summary.jsonl")
    assert_true(env.get("AITEAMMATE_ACT1_BOSS_CURRICULUM") == "1", "missing AITEAMMATE_ACT1_BOSS_CURRICULUM=1")
    assert_true(env.get("AITEAMMATE_ACT1_BOSS_SNAPSHOT_DIR") == r"C:\tmp\a1boss", "missing AITEAMMATE_ACT1_BOSS_SNAPSHOT_DIR")
    assert_true("AITEAMMATE_ACT2_CURRICULUM" not in env, "unexpected AITEAMMATE_ACT2_CURRICULUM")

    # Mutual exclusion with --act2-curriculum
    rc_mutex = hcr.main(["--runs", "1", "--act1-boss-curriculum", "--act2-curriculum"])
    assert_true(rc_mutex == 2, f"expected exit code 2 for mutually exclusive flags, got {rc_mutex}")

    # Empty snapshot dir fails clearly (exit code 2) without launching game
    with tempfile.TemporaryDirectory() as empty_dir:
        rc_empty = hcr.main(["--runs", "1", "--act1-boss-curriculum", "--act1-boss-snapshot-dir", empty_dir])
        assert_true(rc_empty == 2, f"expected exit code 2 on empty snapshot dir, got {rc_empty}")
    print("[PASS] headless_climb_runner.py CLI, mutual exclusion & empty snapshot check")


def test_csharp_source_wiring():
    snap_cs = open(os.path.join(REPO_ROOT, "src", "Act1BossSnapshot5_228.cs"), "r", encoding="utf-8").read()
    assert_true("public const int MaxSnapshots = 100;" in snap_cs, "MaxSnapshots != 100")
    assert_true("floor < 14 || floor > 16" in snap_cs, "missing floor [14, 16] capture gate")
    assert_true("SaveFileHasExactAct(mpSave, 0)" in snap_cs, "missing current_act_index == 0 check")
    assert_true("AITEAMMATE_ACT1_BOSS_CURRICULUM" in snap_cs, "missing curriculum guard")
    assert_true("AITEAMMATE_ACT2_CURRICULUM" in snap_cs, "missing act2 curriculum guard")

    hc_cs = open(os.path.join(REPO_ROOT, "src", "HeadlessClimbRuntime.cs"), "r", encoding="utf-8").read()
    assert_true("Act1BossSnapshot5_228.ResetForNewRun();" in hc_cs, "missing ResetForNewRun")
    assert_true("Act1BossSnapshot5_228.TryCaptureAct1BossSnapshot" in hc_cs, "missing TryCaptureAct1BossSnapshot")
    assert_true('OnRunFinished(ResultWin, "act1_boss_cleared", act, floor);' in hc_cs, "missing act1_boss_cleared early-stop")

    ld_cs = open(os.path.join(REPO_ROOT, "src", "LocalDuoHost.cs"), "r", encoding="utf-8").read()
    assert_true("Act1BossSnapshot5_228.InjectNextCurriculumSnapshot" in ld_cs, "missing InjectNextCurriculumSnapshot in LocalDuoHost")
    print("[PASS] C# Act1BossSnapshot5_228 / HeadlessClimbRuntime / LocalDuoHost wiring")


if __name__ == "__main__":
    test_runner_cli_and_mutual_exclusion()
    test_csharp_source_wiring()
    print("[ALL PASS] test_5_228.py")
