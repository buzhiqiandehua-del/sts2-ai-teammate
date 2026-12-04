import hashlib
import json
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

REAL_WEIGHTS = os.environ.get(
    'AITEAMMATE_NNUE_PATH',
    os.path.join(STS2_ROOT, 'mods', 'AiTeammate', 'nnue_value_weights.json'))
SRC = os.path.join(REPO_ROOT, 'tests', 'test_5_193_unit.cs')
GOLDEN_SRC = os.path.join(REPO_ROOT, 'tests', 'generated_5_193_golden.cs')
OUT_EXE = os.path.join(SCRATCH_DIR, 'test_5_193_unit.exe')
SRC_RC = os.path.join(SCRATCH_DIR, 'probe_5_138.runtimeconfig.json')
OUT_RC = os.path.join(SCRATCH_DIR, 'test_5_193_unit.runtimeconfig.json')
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


# ------------------------------------------------------------------ source audit
weights_path = REAL_WEIGHTS
if not os.path.exists(weights_path):
    print('[FAIL] real weight file missing: ' + weights_path)
    sys.exit(1)
with open(weights_path, encoding='utf-8') as fh:
    payload = json.load(fh)

nnue_src = read(os.path.join('src', 'CombatNnueEvaluator5_193.cs'))
p2_src = read(os.path.join('src', 'P2DecisionEngine.cs'))
mod_src = read(os.path.join('src', 'AiTeammateMod.cs'))
build = read('build.ps1')
trainer_src = read(os.path.join('scripts', 'rl_worker', 'train_nnue_value.py'))
chain_src = read(os.path.join('scripts', 'rl_worker', 'train_from_traces.py'))
diet = read(os.path.join('src', 'DeckDietPolicy5_192.cs'))

check(len(nnue_src) > 15000 and len(trainer_src) > 20000,
      'P1 NNUE C# evaluator and Python trainer sources are present and non-trivial')
check('CombatNnueEvaluator5_193.cs' in build and '$ArgsList += $SrcNnue' in build,
      'P2 build.ps1 compiles CombatNnueEvaluator5_193.cs')
check('finalScore5193' in p2_src and 'CombatNnueEvaluator5_193.TerminalResidual' in p2_src,
      'P3 Beam terminal score adds bounded NNUE residual after handcrafted terms')
check('CombatNnueEvaluator5_193.Reload()' in mod_src,
      'P4 startup performs one-time safe NNUE weight load')
check('train_nnue_value.py' in chain_src and 'auto-train' in chain_src,
      'P5 train_from_traces.py auto-calls NNUE trainer with fail-open')
check('38.0 + (deckSize - 14) * 4.0' in diet and '66.0 + (deckSize - 19) * 4.0' in diet
      and 'else t = 78.0' in diet,
      'P6 Task0 middle-range skip thresholds are in source')
check('if (t > 88.0) t = 88.0' in diet, 'P6b Task0 strict cap is removed')

check(payload.get('nnue_version') == 1, 'P7 weight file nnue_version is 1')
check('version' not in payload,
      'P7 no numeric "version" key (mod loader skips this JSON cleanly)')
check(len(payload.get('feature_names', [])) == 48, 'P7 weight file declares 48 feature names')
check(len(payload.get('golden_samples', [])) == 5, 'P7 weight file carries 5 golden samples')
check(all(len(g.get('input', [])) == 48 for g in payload.get('golden_samples', [])),
      'P7 golden samples are 48-dim')
params = sum(len(payload.get(k, [])) for k in ('w1', 'b1', 'w2', 'b2', 'w3', 'b3'))
check(params == 5249, 'P7 exported parameter count is 5249')
metrics = payload.get('metrics', {})
check(metrics.get('val_mse', 1.0) < metrics.get('constant_mean_baseline', 0.0),
      'P8 val MSE beats constant-mean baseline')
check(metrics.get('pearson_r', 0.0) > 0.0, 'P8 Pearson r is positive')
check(metrics.get('separation', 0.0) > 0.0, 'P8 human wins separate from losses')
check(metrics.get('dead_feature_count', 48) < 48, 'P8 at least one feature is alive')
check(os.path.getsize(weights_path) < 80000,
      'P8 compact weight JSON is ~50 KB (got %d bytes)' % os.path.getsize(weights_path))

# Pure-Python forward must agree with the exported golden outputs before C# is compiled.
sys.path.insert(0, os.path.join(REPO_ROOT, 'scripts', 'rl_worker'))
import train_nnue_value as nnue  # noqa: E402
flat = {k: payload[k] for k in ('w1', 'b1', 'w2', 'b2', 'w3', 'b3')}
py_net = nnue.net_from_flat(flat)
py_err = 0.0
for g in payload['golden_samples']:
    out, _, _, _, _ = nnue.forward(py_net, g['input'])
    py_err = max(py_err, abs(out - g['output']))
check(py_err < 1e-6, 'P9 Python re-forward matches golden outputs (<1e-6 after 6-decimal export)')

settings_path = os.path.join(STS2_ROOT, 'mods', 'AiTeammate', 'aiteammate_settings.json')
with open(settings_path, encoding='utf-8') as fh:
    settings = json.load(fh)
for name in ('autoRouteFollowEnabled', 'autoCardRewardEnabled', 'autoEventEnabled',
             'autoRestSiteEnabled', 'autoNeowEnabled', 'autoShopEnabled',
             'shopCardRemovalEnabled'):
    check(settings.get(name) is False, 'P10 installed settings remain false: ' + name)

for label, path in (
        ('mod/AiTeammate.dll', MOD_DLL),
        ('scratch/bin/AiTeammate.dll', os.path.join(SCRATCH_DIR, 'AiTeammate.dll')),
        ('mods/AiTeammate/AiTeammate.dll', os.path.join(STS2_ROOT, 'mods', 'AiTeammate', 'AiTeammate.dll'))):
    check(sha(path) == sha(MOD_DLL), 'P11 three DLL copies share SHA-256: ' + label)

# ------------------------------------------------------------------ generated golden C#
def cnum(x):
    return repr(float(x))


golden_inputs = [g['input'] for g in payload['golden_samples']]
golden_outputs = [g['output'] for g in payload['golden_samples']]
with open(GOLDEN_SRC, 'w', encoding='utf-8') as fh:
    fh.write('// generated by tests/run_test_5_193.py from real nnue_value_weights.json\n')
    fh.write('public static class Golden5193\n{\n')
    fh.write('    public static readonly double[][] Inputs = new double[][]\n    {\n')
    for vec in golden_inputs:
        fh.write('        new double[] { ' + ', '.join(cnum(v) for v in vec) + ' },\n')
    fh.write('    };\n')
    fh.write('    public static readonly double[] Outputs = new double[]\n    {\n        ')
    fh.write(', '.join(cnum(v) for v in golden_outputs))
    fh.write('\n    };\n}\n')

# Failure fixtures live in scratch, never in the installed mod folder: the game's
# mod loader scans every top-level *.json there and would log manifest errors.
bad_path = os.path.join(SCRATCH_DIR, 'nnue_value_weights_bad_5_193.json')
nan_path = os.path.join(SCRATCH_DIR, 'nnue_value_weights_nan_5_193.json')
dim_path = os.path.join(SCRATCH_DIR, 'nnue_value_weights_dim_5_193.json')
missing_path = os.path.join(SCRATCH_DIR, 'nnue_value_weights_missing_5_193.json')
for stale in (bad_path, nan_path, dim_path, missing_path):
    if os.path.exists(stale):
        os.remove(stale)
with open(bad_path, 'w', encoding='utf-8') as fh:
    fh.write('{"nnue_version":1, broken')
nan_payload = json.loads(json.dumps(payload))
nan_payload['w1'][0] = 'NaN'
with open(nan_path, 'w', encoding='utf-8') as fh:
    json.dump(nan_payload, fh)
dim_payload = json.loads(json.dumps(payload))
dim_payload['b2'] = dim_payload['b2'][:-1]
with open(dim_path, 'w', encoding='utf-8') as fh:
    json.dump(dim_payload, fh)
# Remove fixtures left by earlier runs from the installed mod folder.
for fname in ('nnue_value_weights_bad_5_193.json', 'nnue_value_weights_nan_5_193.json',
              'nnue_value_weights_dim_5_193.json', 'nnue_value_weights_missing_5_193.json'):
    stale = os.path.join(os.path.dirname(weights_path), fname)
    if os.path.exists(stale):
        os.remove(stale)

# ------------------------------------------------------------------ C# compile + run
cmd = [CSC, '/nostdlib', '/noconfig', '/target:exe', '/nowarn:1685,1701,1702',
       '/utf8output', '/codepage:65001', '/out:' + OUT_EXE]
cmd += ['/r:' + r for r in REFS if os.path.exists(r)] + [SRC, GOLDEN_SRC]
res = subprocess.run(cmd, capture_output=True, text=True, encoding='utf-8', errors='replace')
if res.returncode != 0:
    print(res.stdout)
    print(res.stderr)
    sys.exit(res.returncode)
shutil.copy2(SRC_RC, OUT_RC)
tmp_exe = os.path.join(STS2_DIR, '_tmp_test_5_193_unit.exe')
tmp_rc = os.path.join(STS2_DIR, '_tmp_test_5_193_unit.runtimeconfig.json')
tmp_mod = os.path.join(STS2_DIR, 'AiTeammate.dll')
exit_code = 0
try:
    shutil.copy2(OUT_EXE, tmp_exe)
    shutil.copy2(OUT_RC, tmp_rc)
    shutil.copy2(MOD_DLL, tmp_mod)
    env = os.environ.copy()
    env['AITEAMMATE_NNUE_PATH'] = weights_path
    env['AITEAMMATE_NNUE_MISSING_PATH'] = missing_path
    env['AITEAMMATE_NNUE_BAD_PATH'] = bad_path
    env['AITEAMMATE_NNUE_NAN_PATH'] = nan_path
    env['AITEAMMATE_NNUE_DIM_PATH'] = dim_path
    run = subprocess.run(['dotnet', tmp_exe], text=True, encoding='utf-8',
                         errors='replace', env=env)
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

# ------------------------------------------------------------------ regressions
if os.environ.get('AITEAMMATE_SKIP_REGRESS', '') != '1':
    for tag in ('5_189', '5_190', '5_191', '5_192'):
        runner = os.path.join(REPO_ROOT, 'tests', 'run_test_' + tag + '.py')
        reg = subprocess.run([sys.executable, runner], capture_output=True,
                             text=True, encoding='utf-8', errors='replace')
        lines = (reg.stdout or '').splitlines()
        tail = '\n'.join(lines[-12:])
        print('----- regression ' + tag + ' -----')
        print(tail)
        if reg.returncode != 0:
            print(reg.stderr[-800:])
            exit_code = 1

print('PYRESULT pass=%d fail=%d' % (py_pass, py_fail))
if py_fail:
    exit_code = 1
sys.exit(exit_code)
