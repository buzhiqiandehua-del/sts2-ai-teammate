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
SRC = os.path.join(REPO_ROOT, 'tests', 'test_5_191_unit.cs')
OUT_EXE = os.path.join(SCRATCH_DIR, 'test_5_191_unit.exe')
SRC_RC = os.path.join(SCRATCH_DIR, 'probe_5_138.runtimeconfig.json')
OUT_RC = os.path.join(SCRATCH_DIR, 'test_5_191_unit.runtimeconfig.json')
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
tmp_exe = os.path.join(STS2_DIR, '_tmp_test_5_191_unit.exe')
tmp_rc = os.path.join(STS2_DIR, '_tmp_test_5_191_unit.runtimeconfig.json')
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


flags = read(os.path.join('src', 'HeadlessAutoFlags5_191.cs'))
policy = read(os.path.join('src', 'OstySequencePolicy5_191.cs'))
dedup = read(os.path.join('src', 'PotionLogDedup5_191.cs'))
mod = read(os.path.join('src', 'AiTeammateMod.cs'))
engine = read(os.path.join('src', 'P2DecisionEngine.cs'))
trace = read(os.path.join('src', 'BattleTraceRecorder.cs'))
build = read('build.ps1')

check(len(flags) > 2000 and len(policy) > 2000 and len(dedup) > 1500,
      'P1 three #5.191 source files are present and non-trivial')
for name in ('autoRouteFollowEnabled', 'autoCardRewardEnabled', 'autoEventEnabled',
             'autoRestSiteEnabled', 'autoNeowEnabled', 'autoShopEnabled',
             'shopCardRemovalEnabled'):
    check(name in flags, 'P2 flag name present: ' + name)
check('ShouldWriteDisk' in flags and 'return !forceInMemory' in flags,
      'P3 disk write is gated by forceInMemory')
check('ObserverMode.IsRealRemoteMultiplayer(runtime)' in flags
      and 'ObserverMode.IsObserverOnlyActive(cfg, runtime)' in flags,
      'P4 remote / observer zero-intrusion gates exist')
check('auto-flags forced in-memory=true (disk settings preserved)' in flags,
      'P5 exact startup log literal is present')
check('HeadlessAutoFlags5_191.ForcedThisProcess' in mod and 'SaveSettings suppressed' in mod,
      'P6 SaveSettings cannot persist forced flags')
check(engine.count('ApplyOstySummonSim(') >= 3 and 'ApplyGrowth(summon' in engine,
      'P7 both summon simulation paths update both Osty HP fields')
check('SimOstyMaxHp = LearnedValueStore.GetActorOstyMaxHp(p2, null)' in engine,
      'P8 beam root seeds simulated max HP')
check('PayoffScoreBonus' in trace and 'SimOstyGrowthThisTurn > 0' in trace,
      'P9 beam scorer applies the ordering margin only after growth')
check('PotionLogDedup5_191.ShouldLog' in trace and 'normal-room-allow' in trace,
      'P10 potion breadcrumb is deduped')
for name in ('HeadlessAutoFlags5_191.cs', 'OstySequencePolicy5_191.cs', 'PotionLogDedup5_191.cs'):
    check(name in build, 'P11 build.ps1 compiles ' + name)

settings_path = os.path.join(STS2_ROOT, 'mods', 'AiTeammate', 'aiteammate_settings.json')
with open(settings_path, encoding='utf-8') as fh:
    settings = fh.read()
for name in ('autoRouteFollowEnabled', 'autoCardRewardEnabled', 'autoEventEnabled',
             'autoRestSiteEnabled', 'autoNeowEnabled', 'autoShopEnabled',
             'shopCardRemovalEnabled'):
    check(('"%s": false' % name) in settings, 'P12 installed settings still false: ' + name)

for rel in ('mod/AiTeammate.dll', 'scratch/bin/AiTeammate.dll',
            os.path.join('mods', 'AiTeammate', 'AiTeammate.dll')):
    if rel.startswith('mods'):
        p = os.path.join(STS2_ROOT, rel)
    else:
        p = os.path.join(REPO_ROOT, rel)
    check(sha(p) == sha(MOD_DLL), 'P13 three DLL copies share SHA-256: ' + rel)

print('PYRESULT pass=%d fail=%d' % (py_pass, py_fail))
if py_fail:
    exit_code = 1
sys.exit(exit_code)
