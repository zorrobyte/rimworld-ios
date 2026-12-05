#!/usr/bin/env python3
"""Stage texture resource paths by their real pointers, including bundle aliases.

Texture names are not unique: a mature plant and its leafless texture can
share a name while containing different pixels. Never infer paths by name.
"""
from pathlib import Path
import hashlib
import json
import shutil
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from rw_paths import GAME_APP, REPO, WORK, installed_dlcs, protect_source
import UnityPy


def main():
    target = protect_source(REPO / 'probes/bootstrap/Assets/Resources/Textures')
    cache = protect_source(WORK / 'texture-resource-objects')
    target.mkdir(parents=True, exist_ok=True)
    existing = {p.relative_to(target).as_posix().lower(): p.relative_to(target).as_posix()
                for p in target.rglob('*.png')}
    folders = {}
    for name in existing.values():
        for part in Path(name).parent.parts:
            folders.setdefault(part.lower(), part)
    phases = {'immature': 'Immature', 'leafless': 'Leafless', 'mature': 'Mature'}

    def spelling(relative, source_name):
        if relative.lower() in existing:
            return existing[relative.lower()]
        parts = list(Path(relative).parts)
        for i, part in enumerate(parts[:-1]):
            if '_' in part:
                base, suffix = part.rsplit('_', 1)
                parts[i] = folders.get(base.lower(), base) + '_' + phases.get(suffix.lower(), suffix)
            else:
                parts[i] = folders.get(part.lower(), part)
        if Path(parts[-1]).stem.lower() == source_name.lower():
            parts[-1] = source_name + '.png'
        return '/'.join(parts)

    records, written, new, decoded = {}, 0, 0, 0
    files = [('core', GAME_APP / 'Contents/Resources/Data/globalgamemanagers')]
    files += [(pack, GAME_APP / 'Data' / pack / 'AssetBundles' / ('resources_' + pack.lower()))
              for pack in installed_dlcs()]
    for pack, filename in files:
        env = UnityPy.load(str(filename))
        entries = []
        for obj in env.objects:
            if obj.type.name == 'ResourceManager':
                entries.extend((name[len('textures/'):] + '.png', pointer)
                               for name, pointer in obj.read().m_Container if name.lower().startswith('textures/'))
            elif obj.type.name == 'AssetBundle':
                for name, info in obj.read().m_Container:
                    if '/textures/' in name.lower():
                        relative = name[name.lower().index('/textures/') + len('/textures/'):]
                        entries.append((str(Path(relative).with_suffix('.png')), info.asset))
        images = {}
        for relative, pointer in entries:
            obj = pointer.deref()
            if obj.type.name != 'Texture2D':
                continue
            key = (obj.assets_file.name, obj.path_id)
            if key not in images:
                data = obj.read()
                output = cache / pack / (str(obj.path_id) + '.png')
                output.parent.mkdir(parents=True, exist_ok=True)
                data.image.save(output)
                tree = obj.read_typetree()
                sampling = tree['m_TextureSettings']
                images[key] = (output, {
                    'name': tree['m_Name'], 'source': pack, 'source_path_id': str(obj.path_id),
                    'sha256': hashlib.sha256(output.read_bytes()).hexdigest(),
                    'srgb': tree['m_ColorSpace'] == 1, 'filter': sampling['m_FilterMode'],
                    'wrapU': sampling['m_WrapU'], 'wrapV': sampling['m_WrapV'],
                    'aniso': sampling['m_Aniso'], 'mipmaps': tree['m_MipCount'] > 1,
                    'readable': tree['m_IsReadable'], 'width': tree['m_Width'], 'height': tree['m_Height'],
                })
                decoded += 1
            image, record = images[key]
            relative = spelling(relative, record['name'])
            destination = protect_source(target / relative)
            if not destination.exists() or hashlib.sha256(destination.read_bytes()).hexdigest() != record['sha256']:
                new += not destination.exists()
                destination.parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(image, destination)
                written += 1
            records[relative.lower()] = dict(record, path=relative)
        print(pack + ': ' + str(len(images)) + ' texture objects, ' + str(len(entries)) + ' resource entries', flush=True)
    report = {'textures': sorted(records.values(), key=lambda row: row['path'].lower()),
              'written': written, 'new': new, 'decoded': decoded}
    (WORK / 'texture-resources.json').write_text(json.dumps(report, indent=2))
    print('Texture resources:', len(records), 'paths;', new, 'new paths;', written, 'pixel updates')


if __name__ == '__main__':
    main()
