import os
import json
import shutil
import subprocess
import sys

CSC = r'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
STS2_ROOT = r'F:\SteamLibrary\steamapps\common\Slay the Spire 2'
STS2_DIR = os.path.join(STS2_ROOT, 'data_sts2_windows_x86_64')
MOD_DLL = os.path.join(r'F:\dev\AiTeammate', 'mod', 'AiTeammate.dll')

BIN_DIR = os.path.join(r'F:\dev\AiTeammate', 'tests')
SRC = os.path.join(BIN_DIR, 'probe_enchantments.cs')
OUT_EXE = os.path.join(STS2_DIR, '_tmp_probe_enchantments.exe')
OUT_RC = os.path.join(STS2_DIR, '_tmp_probe_enchantments.runtimeconfig.json')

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

runtime_config = {
    "runtimeOptions": {
        "tfm": "net9.0",
        "framework": {"name": "Microsoft.NETCore.App", "version": "9.0.0"},
        "rollForward": "LatestMajor"
    }
}
with open(OUT_RC, 'w', encoding='utf-8') as f:
    json.dump(runtime_config, f, indent=2)

try:
    run = subprocess.run(['dotnet', OUT_EXE], text=True, encoding='utf-8', errors='replace')
    sys.exit(run.returncode)
finally:
    for p in (OUT_EXE, OUT_RC):
        if os.path.exists(p):
            try:
                os.remove(p)
            except Exception:
                pass
