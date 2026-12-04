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
SRC = os.path.join(REPO_ROOT, 'tests', 'probe_5_191_osty_il.cs')
OUT_EXE = os.path.join(SCRATCH_DIR, 'probe_5_191_osty_il.exe')
SRC_RC = os.path.join(SCRATCH_DIR, 'probe_5_138.runtimeconfig.json')
OUT_RC = os.path.join(SCRATCH_DIR, 'probe_5_191_osty_il.runtimeconfig.json')
REFS = [os.path.join(STS2_DIR, n) for n in [
    'mscorlib.dll', 'netstandard.dll', 'System.Private.CoreLib.dll', 'System.Runtime.dll',
    'System.Collections.dll', 'System.Console.dll', 'System.Linq.dll',
    'System.Threading.Tasks.dll', 'System.Threading.dll', 'System.Reflection.Primitives.dll',
    'System.Reflection.Emit.ILGeneration.dll', 'System.Runtime.Serialization.Formatters.dll',
    'GodotSharp.dll', 'sts2.dll', '0Harmony.dll']]
cmd = [CSC, '/nostdlib', '/noconfig', '/target:exe', '/nowarn:1685,1701,1702',
       '/utf8output', '/codepage:65001', '/out:' + OUT_EXE]
cmd += ['/r:' + r for r in REFS if os.path.exists(r)] + [SRC]
res = subprocess.run(cmd, capture_output=True, text=True, encoding='utf-8', errors='replace')
if res.returncode != 0:
    print(res.stdout)
    print(res.stderr)
    sys.exit(res.returncode)
shutil.copy2(SRC_RC, OUT_RC)
tmp_exe = os.path.join(STS2_DIR, '_tmp_probe_5_191_osty_il.exe')
tmp_rc = os.path.join(STS2_DIR, '_tmp_probe_5_191_osty_il.runtimeconfig.json')
tmp_mod = os.path.join(STS2_DIR, 'AiTeammate.dll')
try:
    shutil.copy2(OUT_EXE, tmp_exe)
    shutil.copy2(OUT_RC, tmp_rc)
    shutil.copy2(MOD_DLL, tmp_mod)
    run = subprocess.run(['dotnet', tmp_exe], text=True, encoding='utf-8', errors='replace')
    print(run.stdout)
    sys.stdout.flush()
    sys.exit(run.returncode)
finally:
    for p in (tmp_exe, tmp_rc, tmp_mod):
        if os.path.exists(p):
            try:
                os.remove(p)
            except Exception:
                pass
