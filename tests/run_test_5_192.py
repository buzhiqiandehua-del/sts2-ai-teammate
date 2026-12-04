import hashlib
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
SRC = os.path.join(REPO_ROOT, 'tests', 'test_5_192_unit.cs')
OUT_EXE = os.path.join(SCRATCH_DIR, 'test_5_192_unit.exe')
SRC_RC = os.path.join(SCRATCH_DIR, 'probe_5_138.runtimeconfig.json')
OUT_RC = os.path.join(SCRATCH_DIR, 'test_5_192_unit.runtimeconfig.json')
REFS = [os.path.join(STS2_DIR, n) for n in [
    'mscorlib.dll', 'netstandard.dll', 'System.Private.CoreLib.dll', 'System.Runtime.dll',
    'System.Collections.dll', 'System.Console.dll', 'System.Linq.dll',
    'System.Threading.Tasks.dll', 'System.Threading.dll', 'System.Reflection.Primitives.dll',
    'System.Reflection.Emit.ILGeneration.dll', 'System.Runtime.Serialization.Formatters.dll',
    'GodotSharp.dll', 'sts2.dll', '0Harmony.dll',
    'System.Text.Json.dll', 'System.Text.Encodings.Web.dll', 'System.Memory.dll',
    'System.Buffers.dll', 'System.Numerics.Vectors.dll',
    'System.Runtime.CompilerServices.Unsafe.dll']]
REFS.append(MOD_DLL)
cmd = [CSC, '/nostdlib', '/noconfig', '/target:exe', '/nowarn:1685,1701,1702',
       '/utf8output', '/codepage:65001', '/out:' + OUT_EXE]
cmd += ['/r:' + r for r in REFS if os.path.exists(r)] + [SRC]
res = subprocess.run(cmd, capture_output=True, text=True, encoding='utf-8', errors='replace')
if res.returncode != 0:
    print(res.stdout)
    print(res.stderr)
    sys.exit(res.returncode)
shutil.copy2(SRC_RC, OUT_RC)
tmp_exe = os.path.join(STS2_DIR, '_tmp_test_5_192_unit.exe')
tmp_rc = os.path.join(STS2_DIR, '_tmp_test_5_192_unit.runtimeconfig.json')
tmp_mod = os.path.join(STS2_DIR, 'AiTeammate.dll')
exit_code = 0
try:
    shutil.copy2(OUT_EXE, tmp_exe)
    shutil.copy2(OUT_RC, tmp_rc)
    shutil.copy2(MOD_DLL, tmp_mod)
    run = subprocess.run(['dotnet', tmp_exe], text=True, encoding='utf-8', errors='replace')
    print(run.stdout)
    if run.returncode != 0:
        exit_code = run.returncode
finally:
    for p in (tmp_exe, tmp_rc, tmp_mod):
        if os.path.exists(p):
            try:
                os.remove(p)
            except Exception:
                pass

# ---------------------------------------------------------------- python-side audit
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


def sha(path):
    h = hashlib.sha256()
    with open(path, 'rb') as fh:
        for chunk in iter(lambda: fh.read(65536), b''):
            h.update(chunk)
    return h.hexdigest()


tactics = read(os.path.join('src', 'Act2Tactics5_192.cs'))
diet = read(os.path.join('src', 'DeckDietPolicy5_192.cs'))
trace = read(os.path.join('src', 'BattleTraceRecorder.cs'))
mod = read(os.path.join('src', 'AiTeammateMod.cs'))
build = read('build.ps1')

check(len(tactics) > 9000 and len(diet) > 5000,
      'P1 two #5.192 source files are present and non-trivial')
for ident in ('MONSTER.ENTOMANCER', 'POWER.PERSONAL_HIVE_POWER', 'MONSTER.THE_OBSCURA',
              'MONSTER.PARAFRIGHT', 'POWER.ILLUSION_POWER', 'MONSTER.EXOSKELETON',
              'POWER.HARD_TO_KILL_POWER', 'MONSTER.TUNNELER', 'POWER.BURROWED_POWER',
              'MONSTER.CHOMPER', 'ENCOUNTER.CHOMPERS_NORMAL', 'MONSTER.HUNTER_KILLER'):
    check(ident in tactics, 'P2 exact sts2.dll id documented: ' + ident)
probe_out = os.path.join(SCRATCH_DIR, 'probe5192ids.out')
if os.path.exists(probe_out):
    with open(probe_out, encoding='utf-8', errors='replace') as fh:
        pout = fh.read()
    check('ID.ToString=MONSTER.ENTOMANCER' in pout and 'ID.Entry=PERSONAL_HIVE_POWER' in pout
          and 'ID.ToString=ENCOUNTER.CHOMPERS_NORMAL' in pout and 'ID.Entry=HUNTER_KILLER' in pout,
          'P3 read-only reflection probe confirms monster/power IDs')
else:
    check(False, 'P3 read-only reflection probe output is missing')
check('Act2Tactics5_192.ScoreAdjustment' in trace
      and 'HardToKillBias' in tactics and 'HivePollutionPenalty' in tactics
      and 'IllusionKillBonus' in tactics and 'TunnelerBias' in tactics
      and 'ChomperFocusBias' in tactics and 'HunterKillerDefenseBias' in tactics,
      'P4 six monster tactics are wired into the Beam scorer')
check('CappedPerHit' in tactics and 'GetPowerAmountExact(target, ID_HARD_TO_KILL' in tactics,
      'P5 simulated damage uses the live HARD_TO_KILL_POWER amount cap')
check('DeckDietPolicy5_192.MediocrityPenalty' in trace
      and 'DeckDietPolicy5_192.ShouldSkip' in trace
      and 'skip-threshold=' in trace and 'deck-size=' in trace,
      'P6 card-reward chain applies dynamic gate + breadcrumb')
check('DeckDietPolicy5_192.RemovalUrgency' in mod
      and 'PlanRemovalBoost' in mod and 'NativeRemovalScore' in mod,
      'P7 both shop planners apply basic/curse removal priority')
for name in ('Act2Tactics5_192.cs', 'DeckDietPolicy5_192.cs'):
    check(name in build, 'P8 build.ps1 compiles ' + name)

settings_path = os.path.join(STS2_ROOT, 'mods', 'AiTeammate', 'aiteammate_settings.json')
with open(settings_path, encoding='utf-8') as fh:
    settings = fh.read()
for name in ('autoRouteFollowEnabled', 'autoCardRewardEnabled', 'autoEventEnabled',
             'autoRestSiteEnabled', 'autoNeowEnabled', 'autoShopEnabled',
             'shopCardRemovalEnabled'):
    check(('"%s": false' % name) in settings, 'P9 installed settings still false: ' + name)

for rel in ('mod/AiTeammate.dll', 'scratch/bin/AiTeammate.dll',
            os.path.join('mods', 'AiTeammate', 'AiTeammate.dll')):
    if rel.startswith('mods'):
        p = os.path.join(STS2_ROOT, rel)
    else:
        p = os.path.join(REPO_ROOT, rel)
    check(sha(p) == sha(MOD_DLL), 'P10 three DLL copies share SHA-256: ' + rel)

print('PYRESULT pass=%d fail=%d' % (py_pass, py_fail))
if py_fail:
    exit_code = 1
sys.exit(exit_code)
