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
SRC = os.path.join(REPO_ROOT, 'tests', 'test_5_185_unit.cs')
OUT_EXE = os.path.join(SCRATCH_DIR, 'test_5_185_unit.exe')
SRC_RC = os.path.join(SCRATCH_DIR, 'probe_5_138.runtimeconfig.json')
OUT_RC = os.path.join(SCRATCH_DIR, 'test_5_185_unit.runtimeconfig.json')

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
tmp_exe = os.path.join(STS2_DIR, '_tmp_test_5_185_unit.exe')
tmp_rc = os.path.join(STS2_DIR, '_tmp_test_5_185_unit.runtimeconfig.json')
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

py_tests = os.path.join(REPO_ROOT, 'tests', 'test_5_185_train_unit.py')
if os.path.exists(py_tests):
    py_run = subprocess.run([sys.executable, py_tests], text=True,
                            encoding='utf-8', errors='replace')
    if py_run.returncode != 0:
        exit_code = py_run.returncode

sys.exit(exit_code)
