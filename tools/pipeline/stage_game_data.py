#!/usr/bin/env python3
"""Bundle the owned game's XML data for offline first launch on iOS."""
from pathlib import Path
import hashlib
import json
import shutil
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from rw_paths import GAME_APP, REPO, installed_dlcs, protect_source


BOAR_DEFS = 'Data/Core/Defs/SoundDefs/Pawn_Animal_Misc_Vox.xml'
BOAR_FOLDERS = ('Wildboar_Angry', 'Wildboar_Death')


def mobile_sound_defs(data):
    for folder in BOAR_FOLDERS:
        old = f'<clipFolderPath>Pawn/Animal/Wild_boar/{folder}</clipFolderPath>'.encode()
        new = old.replace(b'Wild_boar', b'Wild_Boar')
        counts = data.count(old), data.count(new)
        if counts not in ((1, 0), (0, 1)):
            raise ValueError(f'Unexpected sound folder entries for {folder}: {counts}')
        data = data.replace(old, new)
    return data


def main():
    target = protect_source(REPO / 'probes/bootstrap/Assets/StreamingAssets/RimWorldData')
    files = []
    for pack in ['Core'] + installed_dlcs():
        for section in ['About', 'Defs', 'Languages', 'Patches']:
            root = GAME_APP / 'Data' / pack / section
            if not root.is_dir():
                continue
            for source in sorted(root.rglob('*')):
                if not source.is_file():
                    continue
                relative = 'Data/' + source.relative_to(GAME_APP / 'Data').as_posix()
                output = target / relative
                output.parent.mkdir(parents=True, exist_ok=True)
                if relative == BOAR_DEFS:
                    output.write_bytes(mobile_sound_defs(source.read_bytes()))
                else:
                    shutil.copy2(source, output)
                files.append({'path': relative, 'sha256': hashlib.sha256(output.read_bytes()).hexdigest()})
    if not files:
        raise ValueError('No owned game data found')
    identity = hashlib.sha256(json.dumps(files, sort_keys=True).encode()).hexdigest()
    (target / 'manifest.json').write_text(json.dumps({'identity': identity, 'files': files}))
    print('Bundled game data:', len(files), 'files; identity', identity)


if __name__ == '__main__':
    main()
