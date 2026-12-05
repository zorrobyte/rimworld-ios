#!/usr/bin/env python3
"""Carry the original texture sampling/color settings through PNG reimport."""
from pathlib import Path
import json
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(Path(__file__).resolve().parent))
from rw_paths import REPO, PIPELINE, WORK
from copy_textures import plan
from PIL import Image


def main():
    resource_report = WORK / 'texture-resources.json'
    if resource_report.exists():
        records = json.loads(resource_report.read_text())['textures']
        rows = ['\t'.join(map(str, [item['path'], int(item['srgb']), item['filter'], item['wrapU'], item['wrapV'],
                                  item['aniso'], int(item['mipmaps']), int(item['readable']), item['width'], item['height']]))
                for item in records]
        output = REPO / 'probes/bootstrap/Assets/Editor/TextureImportSpec.tsv'
        output.write_text('\n'.join(rows) + '\n')
        print('Texture sampling records from resource pointers:', len(rows))
        return
    full = PIPELINE / 'full'
    manifest = json.loads((full / 'import_manifest.json').read_text())
    metadata = {str((full / item['intermediate']).resolve()): item
                for item in manifest['assets'] if item['kind'] == 'texture'}
    rows = []
    for relative, source in sorted(plan(str(full)).items()):
        entry = metadata.get(str(Path(source).resolve()))
        spec = entry['import'] if entry else {}
        with Image.open(source) as image:
            width, height = image.size
        rows.append('\t'.join(map(str, [relative[len('textures/'):],
            int(spec.get('sRGB', True)), spec.get('filterMode', 0),
            spec.get('wrapU', 1), spec.get('wrapV', 1), spec.get('aniso', 1),
            int(spec.get('mipmaps', False)), int(spec.get('isReadable', False)), width, height])))
    output = REPO / 'probes/bootstrap/Assets/Editor/TextureImportSpec.tsv'
    output.write_text('\n'.join(rows) + '\n')
    print('Texture sampling records:', len(rows))


if __name__ == '__main__':
    main()
