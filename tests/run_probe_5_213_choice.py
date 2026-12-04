import os
import shutil
import subprocess
import sys

CSC = r'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
STS2_DIR = r'F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64'
REPO = r'F:\dev\AiTeammate'
SCRATCH = os.path.join(REPO, 'scratch', 'bin')
SRC = os.path.join(REPO, 'tests', 'probe_5_213_choice.cs')
OUT = os.path.join(SCRATCH, 'probe_5_213_choice.exe')
RC = os.path.join(SCRATCH, 'probe_5_213_choice.runtimeconfig.json')
BASE_RC = os.path.join(SCRATCH, 'probe_5_138.runtimeconfig.json')

refs = ['mscorlib.dll', 'netstandard.dll', 'System.Private.CoreLib.dll', 'System.Runtime.dll',
        'System.Collections.dll', 'System.Console.dll', 'System.Linq.dll',
        'System.Runtime.Serialization.Formatters.dll', 'GodotSharp.dll', 'sts2.dll']
cmd = [CSC, '/nostdlib', '/noconfig', '/target:exe', '/nowarn:1685,1701,1702',
       '/utf8output', '/codepage:65001', '/out:' + OUT]
cmd += ['/r:' + os.path.join(STS2_DIR, r) for r in refs if os.path.exists(os.path.join(STS2_DIR, r))]
cmd += [SRC]
res = subprocess.run(cmd, capture_output=True, text=True, encoding='utf-8', errors='replace')
if res.returncode != 0:
    print(res.stdout)
    print(res.stderr)
    sys.exit(res.returncode)
shutil.copy2(BASE_RC, RC)
tmp_exe = os.path.join(STS2_DIR, '_tmp_probe_5_213_choice.exe')
tmp_rc = os.path.join(STS2_DIR, '_tmp_probe_5_213_choice.runtimeconfig.json')
try:
    shutil.copy2(OUT, tmp_exe)
    shutil.copy2(RC, tmp_rc)
    run = subprocess.run(['dotnet', tmp_exe], text=True, encoding='utf-8', errors='replace')
    print(run.stdout)
    print(run.stderr)
finally:
    for p in (tmp_exe, tmp_rc):
        if os.path.exists(p):
            try:
                os.remove(p)
            except Exception:
                pass
