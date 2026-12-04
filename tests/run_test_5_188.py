import os
import shutil
import subprocess
import sys

CSC = r'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
STS2_ROOT = r'F:\SteamLibrary\steamapps\common\Slay the Spire 2'
STS2_DIR = os.path.join(STS2_ROOT, 'data_sts2_windows_x86_64')
REPO_ROOT = r'F:\dev\AiTeammate'
MOD_DLL = os.path.join(REPO_ROOT, 'mod', 'AiTeammate.dll')

SCRATCH_DIR = os.path.join(REPO_ROOT, 'scratch', 'bin')
os.makedirs(SCRATCH_DIR, exist_ok=True)
SRC = os.path.join(REPO_ROOT, 'tests', 'test_5_188_unit.cs')
OUT_EXE = os.path.join(SCRATCH_DIR, 'test_5_188_unit.exe')
SRC_RC = os.path.join(SCRATCH_DIR, 'probe_5_138.runtimeconfig.json')
OUT_RC = os.path.join(SCRATCH_DIR, 'test_5_188_unit.runtimeconfig.json')

REFS = [
    os.path.join(STS2_DIR, 'mscorlib.dll'),
    os.path.join(STS2_DIR, 'netstandard.dll'),
    os.path.join(STS2_DIR, 'System.Private.CoreLib.dll'),
    os.path.join(STS2_DIR, 'System.Runtime.dll'),
    os.path.join(STS2_DIR, 'System.Collections.dll'),
    os.path.join(STS2_DIR, 'System.Console.dll'),
    os.path.join(STS2_DIR, 'System.Linq.dll'),
    os.path.join(STS2_DIR, 'System.Threading.Tasks.dll'),
    os.path.join(STS2_DIR, 'System.Threading.dll'),
    os.path.join(STS2_DIR, 'System.Reflection.Primitives.dll'),
    os.path.join(STS2_DIR, 'System.Reflection.Emit.ILGeneration.dll'),
    os.path.join(STS2_DIR, 'System.Runtime.Serialization.Formatters.dll'),
    os.path.join(STS2_DIR, 'GodotSharp.dll'),
    os.path.join(STS2_DIR, 'sts2.dll'),
    os.path.join(STS2_DIR, '0Harmony.dll'),
    os.path.join(STS2_DIR, 'System.Text.Json.dll'),
    os.path.join(STS2_DIR, 'System.Text.Encodings.Web.dll'),
    os.path.join(STS2_DIR, 'System.Memory.dll'),
    os.path.join(STS2_DIR, 'System.Buffers.dll'),
    os.path.join(STS2_DIR, 'System.Numerics.Vectors.dll'),
    os.path.join(STS2_DIR, 'System.Runtime.CompilerServices.Unsafe.dll'),
    MOD_DLL,
]

cmd = [
    CSC,
    '/nostdlib',
    '/noconfig',
    '/target:exe',
    '/nowarn:1685,1701,1702',
    '/utf8output',
    '/codepage:65001',
    '/out:' + OUT_EXE,
] + ['/r:' + r for r in REFS if os.path.exists(r)] + [SRC]

res = subprocess.run(cmd, capture_output=True, text=True, encoding='utf-8', errors='replace')
if res.returncode != 0:
    print(res.stdout)
    print(res.stderr)
    sys.exit(res.returncode)

shutil.copy2(SRC_RC, OUT_RC)
tmp_exe = os.path.join(STS2_DIR, '_tmp_test_5_188_unit.exe')
tmp_rc = os.path.join(STS2_DIR, '_tmp_test_5_188_unit.runtimeconfig.json')
tmp_mod = os.path.join(STS2_DIR, 'AiTeammate.dll')
exit_code = 0
try:
    shutil.copy2(OUT_EXE, tmp_exe)
    shutil.copy2(OUT_RC, tmp_rc)
    shutil.copy2(MOD_DLL, tmp_mod)
    run = subprocess.run(['dotnet', tmp_exe], text=True, encoding='utf-8', errors='replace')
    exit_code = run.returncode
finally:
    for p in (tmp_exe, tmp_rc, tmp_mod):
        if os.path.exists(p):
            try:
                os.remove(p)
            except Exception:
                pass

# --------------------------------------------------------------------------- python part
# #5.188 Task 1: the launcher's per-run wall clock must never fire on a healthy multi-run
# batch. These tests drive the real RunClock class from scripts/headless_climb_runner.py.

sys.path.insert(0, os.path.join(REPO_ROOT, 'scripts'))
import headless_climb_runner as runner  # noqa: E402

py_pass = 0
py_fail = 0


def check(cond, name):
    global py_pass, py_fail
    if cond:
        py_pass += 1
        print('[PASS] ' + name)
    else:
        py_fail += 1
        print('[FAIL] ' + name)


def simulate(run_durations, max_wall, gap=20.0, start=1000.0):
    """Replays the launcher loop: run_start -> (ticks) -> record, and reports wall kills."""
    clock = runner.RunClock(max_wall, startup_patience=120.0)
    clock.arm_idle(start)
    t = start
    kills = []
    for i, dur in enumerate(run_durations):
        t += gap                      # inter-run menu time
        if clock.idle_exceeded(t):
            kills.append((i + 1, 'idle'))
        clock.on_run_start(t)
        t += dur
        # the loop polls every 0.25s; a kill can only happen during the run
        if clock.wall_exceeded(t):
            kills.append((i + 1, 'wall'))
            clock.on_run_record(t)
            continue
        clock.on_run_record(t)
    return clock, kills


print('')
print('=== Task 1: launcher --max-wall-sec is per run, not per process ===')

# The regression from the 10-run shakedown: 10 runs of 240s each (2400s total) with a 600s
# limit used to be killed at the 600s mark on run #3.
clock, kills = simulate([240.0] * 10, max_wall=600.0)
check(kills == [], 'T1.1 ten 240s runs under a 600s limit are never killed (batch total 2400s)')
check(clock.runs_started == 10, 'T1.2 every simulated run armed the clock (got %d)' % clock.runs_started)

# A single over-long run must still be killed exactly once, on that run.
clock, kills = simulate([120.0, 700.0, 120.0], max_wall=600.0)
check(kills == [(2, 'wall')], 'T1.3 only the 700s run trips the 600s wall clock (got %r)' % (kills,))

# Re-arming: run #1 alone exceeds the limit but is never a whole-batch measure.
clock, kills = simulate([500.0, 500.0, 500.0], max_wall=600.0)
check(kills == [], 'T1.4 three 500s runs (1500s total) survive a 600s limit')

# Every new run_start line re-arms unconditionally (T1.1 of the directive).
c = runner.RunClock(600.0, 120.0)
c.arm_idle(0.0)
c.on_run_start(10.0)
c.on_run_start(20.0)
check(c.run_started_at == 20.0 and c.runs_started == 2,
      'T1.5 every run_start re-arms the clock unconditionally')

# A landed record ends the run; the inter-run menu phase must not inherit its runtime.
c = runner.RunClock(600.0, 120.0)
c.arm_idle(0.0)
c.on_run_start(10.0)
check(c.run_elapsed(400.0) == 390.0, 'T1.6 running clock measures from run start')
c.on_run_record(400.0)
check(c.run_started_at is None and not c.wall_exceeded(900.0),
      'T1.7 a completed record clears the run clock (menu time never counts)')
check(c.idle_elapsed(500.0) == 100.0 and not c.idle_exceeded(500.0),
      'T1.8 inter-run patience counts from the record')

# Idle patience: a process that never starts another run is still reaped.
c = runner.RunClock(600.0, 120.0)
c.arm_idle(0.0)
c.on_run_start(1.0)
c.on_run_record(200.0)
check(not c.idle_exceeded(300.0), 'T1.9 patience holds while the next run is starting')
check(c.idle_exceeded(330.0), 'T1.10 patience fires after the idle window closes')
c.on_run_start(340.0)
check(not c.idle_exceeded(340.0) and c.run_elapsed(345.0) == 5.0,
      'T1.11 a late run start clears the patience timer')

# The kill reason string the batch writes must stay the one the report greps for.
with open(os.path.join(REPO_ROOT, 'scripts', 'headless_climb_runner.py'), encoding='utf-8') as fh:
    src = fh.read()
check('"reason": "launcher_wall_clock"' in src, 'T1.12 launcher_wall_clock record reason preserved')
check('if "run_start idx=" in line:' in src and 'and run_started_at is None' not in src,
      'T1.13 run_start detection no longer gated on the first run')
check('clock.on_run_record(' in src and 'clock.wall_exceeded(now)' in src,
      'T1.14 batch loop drives the per-run clock')

# --------------------------------------------------------------------------- T4.5 source checks
# #5.188 T4.5: EndPlayerTurnAction/UndoEndPlayerTurnAction validate their turn number against
# Player.PlayerCombatState.TurnNumber (see EndPlayerTurnAction.ExecuteAction IL), NOT against
# CombatState.RoundNumber. Live run 3 drifted (RoundNumber=4 / PCS.TurnNumber=5) and produced 157
# rejected "Ignoring end turn action" actions before the watchdog fired.
with open(os.path.join(REPO_ROOT, 'src', 'LocalDuoHost.cs'), encoding='utf-8') as fh:
    duo = fh.read()

check('new MegaCrit.Sts2.Core.GameActions.EndPlayerTurnAction(p2, endTurnNumber)' in duo,
      'T9.20 P2 end turn is built from the authoritative player turn number')
check('new MegaCrit.Sts2.Core.GameActions.EndPlayerTurnAction(p2, cs.RoundNumber)' not in duo,
      'T9.21 no P2 end turn is built from the drifting RoundNumber')
check('UndoEndPlayerTurnAction(p1, ResolvePlayerTurnNumber(p1, cs))' in duo,
      'T9.22 P1 undo end turn uses the same authoritative turn number')
check('if (pcs != null) return pcs.TurnNumber;' in duo,
      'T9.23 ResolvePlayerTurnNumber reads PlayerCombatState.TurnNumber')
check('_p2EndTurnGuard.ShouldBackOff(endTurnNumber)' in duo,
      'T9.24 P2 driver backs off when the native keeps rejecting the same turn number')
check('ResetP2EndTurnBackoff();' in duo and '_p2EndTurnGuard.Reset();' in duo,
      'T9.25 leaving combat resets the repeat streak')

print('')
print('PYRESULT pass=%d fail=%d' % (py_pass, py_fail))
if py_fail:
    exit_code = 1

sys.exit(exit_code)
