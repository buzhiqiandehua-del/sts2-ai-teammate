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
SRC = os.path.join(REPO_ROOT, 'tests', 'test_5_190_unit.cs')
OUT_EXE = os.path.join(SCRATCH_DIR, 'test_5_190_unit.exe')
SRC_RC = os.path.join(SCRATCH_DIR, 'probe_5_138.runtimeconfig.json')
OUT_RC = os.path.join(SCRATCH_DIR, 'test_5_190_unit.runtimeconfig.json')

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
tmp_exe = os.path.join(STS2_DIR, '_tmp_test_5_190_unit.exe')
tmp_rc = os.path.join(STS2_DIR, '_tmp_test_5_190_unit.runtimeconfig.json')
tmp_mod = os.path.join(STS2_DIR, 'AiTeammate.dll')
exit_code = 0
try:
    shutil.copy2(OUT_EXE, tmp_exe)
    shutil.copy2(OUT_RC, tmp_rc)
    shutil.copy2(MOD_DLL, tmp_mod)
    run = subprocess.run(['dotnet', tmp_exe], text=True, encoding='utf-8', errors='replace')
    print(run.stdout)
    exit_code = run.returncode
finally:
    for p in (tmp_exe, tmp_rc, tmp_mod):
        if os.path.exists(p):
            try:
                os.remove(p)
            except Exception:
                pass

# --------------------------------------------------------------------------- python part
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


def read(rel):
    try:
        with open(os.path.join(REPO_ROOT, rel), encoding='utf-8') as fh:
            return fh.read()
    except Exception:
        return ''


potion = read(os.path.join('src', 'PotionRoomPolicy5_190.cs'))
necro = read(os.path.join('src', 'NecrobinderSemantics5_190.cs'))
stall = read(os.path.join('src', 'PostCombatStallPolicy5_190.cs'))
trace = read(os.path.join('src', 'BattleTraceRecorder.cs'))
engine = read(os.path.join('src', 'P2DecisionEngine.cs'))
mod = read(os.path.join('src', 'AiTeammateMod.cs'))
registry = read(os.path.join('src', 'PotionFullRegistry.cs'))
build = read('build.ps1')

check(len(potion) > 3000, 'T1.10 PotionRoomPolicy5_190.cs is present and non-trivial')
check('2.60' in potion and '0.60' in potion and 'Boss) return 0.0' in potion,
      'T1.11 the three tier multipliers are exact (2.60 / 0.60 / 0.0)')
check('MassiveHpSwingThreshold = 20' in potion, 'T1.12 the normal-room HP threshold is 20')
check('LethalPrevention' in potion and 'MassiveHpSwing' in potion and 'BeltFullValue' in potion,
      'T1.13 all three directive windows exist')

check('if (isBossFight) cost *= 0.22;' not in trace, 'T4.9 the old boss discount is deleted')
check('PotionRoomPolicy5_190.Resolve(isBossRoom, isEliteRoom)' in trace,
      'T4.10 the score path resolves the tier from the live room')
check('normal-room-allow' in trace, 'T4.11 allowed normal-room drinks are logged for the batch analysis')

check(len(necro) > 4000, 'T5.20 NecrobinderSemantics5_190.cs is present and non-trivial')
check('Osty.CurrentHp' in necro or 'Osty CURRENT HP' in necro, 'T5.21 UNLEASH cites the current-HP multiplier')
check('MaxHp' in necro, 'T5.22 PROTECTOR cites the max-HP multiplier')
check('SOUL' in necro and 'ExhaustPile' in trace, 'T5.23 the Soul loop is wired to the exhaust pile')
check('CountSoulsInExhaust' in trace, 'T5.24 the live exhaust pile is counted')
check('SimSoulsExhausted' in trace and 'SimSoulsExhausted' in engine, 'T5.25 the simulated soul counter round-trips')

check('DoomLethal5_190.IsLethal' in registry, 'T7.14 PotionTactics uses the shared Doom predicate')
check('(target.CurrentHp + Math.Max(0, target.Block)) <= (GetCreatureTotalDoom' not in trace,
      'T7.15 the combat Doom check no longer adds Block')

check(len(stall) > 1200, 'T9.18 PostCombatStallPolicy5_190.cs is present')
check('RecoveryThresholdSeconds = 8.0' in stall, 'T9.19 the recovery threshold is 8s')
check('if (!autoPilotActive) return false;' in stall, 'T9.20 the policy refuses non-autopilot sessions')

check('IsCombatActuallyLive' in mod, 'T10.16 the liveness probe is wired into the coordinator')
check('combat-not-live' in mod, 'T10.17 both EndTurn paths log the suppression')
check('CheckPostCombatStallRecovery' in mod, 'T10.18 the post-combat watchdog is called')
check('ObserverMode.IsObserverOnlyActive()' in stall or 'ObserverMode.IsObserverOnlyActive()' in mod,
      'T10.19 observer mode stays untouched (zero intrusion)')

check('PotionRoomPolicy5_190.cs' in build and 'NecrobinderSemantics5_190.cs' in build
      and 'PostCombatStallPolicy5_190.cs' in build, 'T10.20 build.ps1 compiles all three new files')

print('PYRESULT pass=%d fail=%d' % (py_pass, py_fail))
if py_fail:
    exit_code = 1
sys.exit(exit_code)
