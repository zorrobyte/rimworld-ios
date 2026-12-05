#!/usr/bin/env python3
"""Copy the owned game's managed libraries into the iOS-only plugin directory."""
from pathlib import Path
import hashlib
import json
import os
import shutil
import subprocess
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from rw_paths import GAME_APP, REPO, WORK, protect_source

NAMES = ('Assembly-CSharp', 'Assembly-CSharp-firstpass', 'com.rlabrecque.steamworks.net',
         'ISharpZipLib', 'Unity.AI.Navigation', 'Unity.Burst', 'Unity.Burst.Unsafe',
         'Unity.Collections', 'Unity.Collections.LowLevel.ILSupport', 'Unity.Mathematics',
         'Unity.MemoryProfiler', 'Unity.Profiling.Core', 'Unity.TextMeshPro', 'UnityEngine.UI')


def main():
    source = GAME_APP / 'Contents/Resources/Data/Managed'
    target = protect_source(REPO / 'probes/bootstrap/Assets/Plugins/Game')
    patched = WORK / 'rw-bootstrap/Assembly-CSharp.T1-T10.dll'
    if hashlib.sha256(patched.read_bytes()).hexdigest() != '30835dad92c8914f4a0c08bc0c0034e5995ad4cab906f9fb507da02bb0b784b4':
        raise ValueError('Expected the exact T1-T10 patch result for RimWorld 1.6.4871')
    mobile = patched.with_name('Assembly-CSharp.T1-T13.dll')
    subprocess.run([
        'dotnet', 'run', '--project', str(REPO / 'tools/transforms/patchtool.csproj'),
        '--artifacts-path', str(WORK / 'rw-bootstrap/patchtool-build'),
        '-p:NuGetAudit=false', '--', str(patched), str(mobile), '--only=T11,T12,T13',
    ], env={**os.environ, 'RW_GAME_MANAGED': str(source)}, check=True)
    sources = {name: mobile if name == 'Assembly-CSharp' else source / (name + '.dll') for name in NAMES}
    missing = [str(path) for path in sources.values() if not path.is_file()]
    if missing:
        raise FileNotFoundError('Missing managed libraries: ' + ', '.join(missing))
    target.mkdir(parents=True, exist_ok=True)
    hashes = {}
    for name, path in sources.items():
        output = target / (name + '.dll')
        shutil.copy2(path, output)
        hashes[name] = hashlib.sha256(output.read_bytes()).hexdigest()
        guid = hashlib.md5(('rimworld-mobile-plugin/' + name).encode()).hexdigest()
        Path(str(output) + '.meta').write_text('''fileFormatVersion: 2
guid: ''' + guid + '''
PluginImporter:
  externalObjects: {}
  serializedVersion: 2
  iconMap: {}
  executionOrder: {}
  defineConstraints: []
  isPreloaded: 0
  isOverridable: 0
  isExplicitlyReferenced: 0
  validateReferences: 1
  platformData:
  - first:
      Any:
    second:
      enabled: 0
      settings: {}
  - first:
      Editor: Editor
    second:
      enabled: ''' + ('1' if name in ('Unity.TextMeshPro', 'UnityEngine.UI') else '0') + '''
      settings:
        CPU: AnyCPU
        DefaultValueInitialized: true
        OS: AnyOS
  - first:
      iPhone: iOS
    second:
      enabled: 1
      settings: {}
  userData:
  assetBundleName:
  assetBundleVariant:
''')
    (WORK / 'staged-plugin-hashes.json').write_text(json.dumps(hashes, indent=2))
    print('Staged', len(hashes), 'managed libraries for iOS only')


if __name__ == '__main__':
    main()
