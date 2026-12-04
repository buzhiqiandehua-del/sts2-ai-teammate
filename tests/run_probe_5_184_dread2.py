import os
import shutil
import subprocess
import sys

CSC = r'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
STS2_ROOT = r'F:\SteamLibrary\steamapps\common\Slay the Spire 2'
STS2_DIR = os.path.join(STS2_ROOT, 'data_sts2_windows_x86_64')
REPO_ROOT = r'F:\dev\AiTeammate'
SCRATCH_DIR = os.path.join(REPO_ROOT, 'scratch', 'bin')
os.makedirs(SCRATCH_DIR, exist_ok=True)
SRC = os.path.join(REPO_ROOT, 'tests', 'probe_5_184_dread2.cs')
OUT_EXE = os.path.join(SCRATCH_DIR, 'probe_5_184_dread2.exe')
SRC_RC = os.path.join(SCRATCH_DIR, 'probe_5_138.runtimeconfig.json')
OUT_RC = os.path.join(SCRATCH_DIR, 'probe_5_184_dread2.runtimeconfig.json')

REFS = [
    os.path.join(STS2_DIR, 'mscorlib.dll'),
    os.path.join(STS2_DIR, 'netstandard.dll'),
    os.path.join(STS2_DIR, 'System.Private.CoreLib.dll'),
    os.path.join(STS2_DIR, 'System.Runtime.dll'),
    os.path.join(STS2_DIR, 'System.Collections.dll'),
    os.path.join(STS2_DIR, 'System.Console.dll'),
    os.path.join(STS2_DIR, 'System.Linq.dll'),
    os.path.join(STS2_DIR, 'System.Runtime.Serialization.Formatters.dll'),
    os.path.join(STS2_DIR, 'System.Runtime.CompilerServices.Unsafe.dll'),
    os.path.join(STS2_DIR, 'GodotSharp.dll'),
    os.path.join(STS2_DIR, 'sts2.dll'),
]

cmd = [CSC, '/nostdlib', '/noconfig', '/target:exe', '/nowarn:1685,1701,1702',
       '/utf8output', '/codepage:65001', '/out:' + OUT_EXE]
cmd += ['/r:' + r for r in REFS if os.path.exists(r)] + [SRC]
res = subprocess.run(cmd, capture_output=True, text=True, encoding='utf-8', errors='replace')
if res.returncode != 0:
    print(res.stdout)
    print(res.stderr)
    sys.exit(res.returncode)

shutil.copy2(SRC_RC, OUT_RC)
tmp_exe = os.path.join(STS2_DIR, '_tmp_probe_5_184_dread22.exe')
tmp_rc = os.path.join(STS2_DIR, '_tmp_probe_5_184_dread22.runtimeconfig.json')
try:
    shutil.copy2(OUT_EXE, tmp_exe)
    shutil.copy2(OUT_RC, tmp_rc)
    run = subprocess.run(['dotnet', tmp_exe], text=True, encoding='utf-8', errors='replace')
    sys.exit(run.returncode)
finally:
    for p in (tmp_exe, tmp_rc):
        if os.path.exists(p):
            try:
                os.remove(p)
            except Exception:
                pass
