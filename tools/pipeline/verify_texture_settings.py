#!/usr/bin/env python3
"""Compare saved Unity importer settings with the owned texture inventory."""
from pathlib import Path
import re
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from rw_paths import REPO


def scalar(text, name):
    match = re.search(r'^\s*' + re.escape(name) + r':\s*(-?\d+)\s*$', text, re.M)
    return int(match.group(1)) if match else None


def main():
    project = REPO / 'probes/bootstrap'
    root = project / 'Assets/Resources/Textures'
    actual = {p.relative_to(root).as_posix().removesuffix('.meta').lower(): p for p in root.rglob('*.png.meta')}
    errors = []
    count = 0
    names = ('sRGBTexture', 'filterMode', 'wrapU', 'wrapV', 'aniso', 'enableMipMap')
    for line in (project / 'Assets/Editor/TextureImportSpec.tsv').read_text().splitlines():
        fields = line.split('\t')
        path = actual.get(fields[0].lower())
        if path is None:
            errors.append(fields[0] + ': missing importer metadata')
            continue
        text = path.read_text()
        for index, name in enumerate(names, 1):
            expected = int(fields[index])
            value = scalar(text, name)
            if value != expected:
                errors.append(f'{fields[0]}: {name} expected {expected}, got {value}')
        if int(fields[7]) and scalar(text, 'isReadable') != 1:
            errors.append(fields[0] + ': required CPU readability is missing')
        platform = re.search(r'buildTarget: iPhone\n(.*?)(?=\n  - |\n  [a-zA-Z]|\Z)', text, re.S)
        if platform is None or scalar(platform.group(1), 'overridden') != 1:
            errors.append(fields[0] + ': missing iOS format override')
        count += 1
    print('Checked', count, 'texture importers;', len(errors), 'mismatches')
    for error in errors[:20]:
        print(error)
    return 1 if errors else 0


if __name__ == '__main__':
    raise SystemExit(main())
