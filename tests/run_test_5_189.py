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
SRC = os.path.join(REPO_ROOT, 'tests', 'test_5_189_unit.cs')
OUT_EXE = os.path.join(SCRATCH_DIR, 'test_5_189_unit.exe')
SRC_RC = os.path.join(SCRATCH_DIR, 'probe_5_138.runtimeconfig.json')
OUT_RC = os.path.join(SCRATCH_DIR, 'test_5_189_unit.runtimeconfig.json')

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
tmp_exe = os.path.join(STS2_DIR, '_tmp_test_5_189_unit.exe')
tmp_rc = os.path.join(STS2_DIR, '_tmp_test_5_189_unit.runtimeconfig.json')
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


act1 = read(os.path.join('src', 'Act1Semantics.cs'))
strategy = read(os.path.join('src', 'Act1Strategy5_189.cs'))
trace = read(os.path.join('src', 'BattleTraceRecorder.cs'))
ev = read(os.path.join('src', 'EventSemanticsEvaluator.cs'))
duo = read(os.path.join('src', 'LocalDuoHost.cs'))
extractor = read(os.path.join('src', 'EventRuntimeExtractor.cs'))
build = read('build.ps1')

check(len(strategy) > 5000, 'T13.20 Act1Strategy5_189.cs is present and non-trivial')
check('ASLEEP_POWER' in strategy and 'SLIPPERY_POWER' in strategy and 'PLOW_POWER' in strategy
      and 'SHRIEK_POWER' in strategy and 'SKITTISH_POWER' in strategy and 'SLOW_POWER' in strategy
      and 'ARTIFACT_POWER' in strategy, 'T13.21 every power name is the verified *_POWER entry id')
check('"SLIPPERY", "SlipperyPower"' not in act1, 'T13.22 the guessed "SLIPPERY" entry id is gone')
check('_cards.Count + alternatives.Count' in strategy, 'T13.23 card-reward bound is documented from IL')
check('ResolvePickIndex' in duo and 'ClampCardPick' in strategy, 'T13.24 live submit path clamps card picks')
check('TryReadLiveCardRewardOptions' in duo and 'ReadLiveCardRewardCards' in duo,
      'T13.25 live screen options are read instead of trusting the queue')
check('p2-card-index-guard' in duo, 'T13.26 index guard failures are logged, never swallowed silently')
check('TeamAoeCount' in extractor and 'TeamAoeCount' in ev, 'T13.27 team AoE census feeds DenseVegetation')
check('IsAoeRunViable' in ev, 'T13.28 the event evaluator uses the shared AoE gate')
check('necSummon <= 0' in trace and 'IsOstyAttack' in trace, 'T13.30 Necrobinder Osty gate is wired')
check('Act1Strategy5_189.cs' in build, 'T13.31 build.ps1 includes the new source file')
check('MapBias(mapKind189' in trace and 'BossPreviewBias' in trace, 'T13.32 drafting applies both new biases')

# Regression: the Act-1 encounter registry must keep its authoritative counts.
check('OvergrowthEncounterCount = 22' in act1 and 'UnderdocksEncounterCount = 20' in act1
      and 'EventEncounterCount = 9' in act1, 'T13.33 the 22/20/9 encounter registry is unchanged')
check('public static double KinFocusBonus(string target, int followersAlive' in act1,
      'T13.34 Kin focus ladder now takes the follower count (followers first)')

print('')
print('PYRESULT pass=%d fail=%d' % (py_pass, py_fail))
if py_fail:
    exit_code = 1

sys.exit(exit_code)
