#!/usr/bin/env python3
"""Reconstruct WorldText and its TMP dependencies from the owned game's data."""
from pathlib import Path
from collections import deque
import json
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from rw_paths import GAME_APP, REPO, WORK, protect_source
import UnityPy
from UnityPy.classes.PPtr import PPtr
from UnityPy.helpers.TypeTreeGenerator import TypeTreeGenerator

SKIP = {'m_Script', 'm_GameObject', 'm_Father', 'm_Children'}
ALLOWED = {'TMPro.TextMeshPro', 'TMPro.TMP_FontAsset', 'TMPro.TMP_Settings',
           'TMPro.TMP_SpriteAsset', 'TMPro.TMP_StyleSheet'}


def references(value):
    if isinstance(value, dict):
        if set(value) == {'m_FileID', 'm_PathID'}:
            if value['m_PathID']:
                if value['m_FileID'] != 0:
                    raise ValueError('Unexpected external resource pointer: ' + str(value))
                yield value['m_PathID']
        else:
            for key, child in value.items():
                if key not in SKIP:
                    yield from references(child)
    elif isinstance(value, (list, tuple)):
        for child in value:
            yield from references(child)


def reference_tokens(value):
    if isinstance(value, dict):
        if set(value) == {'m_FileID', 'm_PathID'}:
            return '__RW_OBJECT_' + str(value['m_PathID']) + '__'
        return {key: reference_tokens(child) for key, child in value.items() if key not in SKIP}
    if isinstance(value, (list, tuple)):
        return [reference_tokens(child) for child in value]
    if isinstance(value, str) and '__RW_OBJECT_' in value:
        raise ValueError('Reserved object marker in source data')
    return value


def bindings(value, path=''):
    if isinstance(value, dict):
        if set(value) == {'m_FileID', 'm_PathID'}:
            if value['m_PathID']:
                yield {'path': path, 'id': value['m_PathID']}
        else:
            for key, child in value.items():
                if key not in SKIP:
                    yield from bindings(child, path + '.' + key if path else key)
    elif isinstance(value, (list, tuple)):
        for index, child in enumerate(value):
            yield from bindings(child, path + '.Array.data[' + str(index) + ']')


def main():
    project = REPO / 'probes/bootstrap'
    output = protect_source(project / 'Assets/Resources/OwnedWorldText')
    output.mkdir(parents=True, exist_ok=True)
    source = GAME_APP / 'Contents/Resources/Data'
    generator = TypeTreeGenerator('2022.3.35f1')
    generator.load_local_dll_folder(str(source / 'Managed'))
    env = UnityPy.load(str(source / 'resources.assets'))
    env.typetree_generator = generator
    objects = {obj.path_id: obj for obj in env.objects}
    resources = UnityPy.load(str(source / 'globalgamemanagers'))
    paths = {}
    for obj in resources.objects:
        if obj.type.name == 'ResourceManager':
            for name, pointer in obj.read().m_Container:
                paths.setdefault(name, []).append(pointer.m_PathID)
    prefab = next(pid for pid in paths['prefabs/worldtext'] if objects[pid].type.name == 'GameObject')
    settings = next(pid for pid in paths['tmp settings'] if objects[pid].type.name == 'MonoBehaviour')
    shaders = {row['source_path_id']: row['path'] for row in json.loads((WORK / 'shader-rebuild.json').read_text())['generated']}
    queue = deque([prefab, settings])
    seen, records = set(), []
    while queue:
        pid = queue.popleft()
        if pid in seen:
            continue
        seen.add(pid)
        obj = objects[pid]
        tree = obj.read_typetree()
        kind = obj.type.name
        record = {'id': pid, 'kind': kind, 'name': tree.get('m_Name', ''), 'refs': []}
        stem = 'object-' + str(pid)
        asset = output / stem
        if kind == 'GameObject':
            record['path'] = 'Assets/Resources/Prefabs/WorldText.prefab'
            record['layer'] = tree['m_Layer']
            record['active'] = tree['m_IsActive']
            record['components'] = [item['component']['m_PathID'] for item in tree['m_Component']]
        elif kind == 'Shader':
            record['path'] = 'Assets/Resources/Materials/' + shaders[pid] + '.shader'
        elif kind == 'Texture2D':
            if tree['m_Width'] <= 0 or tree['m_Height'] <= 0:
                raise ValueError('WorldText has an empty source atlas: ' + str(pid))
            asset = asset.with_suffix('.png')
            obj.read().image.save(asset)
            record.update(srgb=tree['m_ColorSpace'] == 1, readable=tree['m_IsReadable'],
                          filter=tree['m_TextureSettings']['m_FilterMode'],
                          wrapU=tree['m_TextureSettings']['m_WrapU'],
                          wrapV=tree['m_TextureSettings']['m_WrapV'])
        elif kind == 'TextAsset':
            asset = asset.with_suffix('.bytes')
            content = obj.read().m_Script
            asset.write_bytes(content if isinstance(content, bytes) else content.encode('utf-8', errors='surrogateescape'))
        elif kind == 'Material':
            asset = asset.with_suffix('.mat')
            record['shader'] = tree['m_Shader']['m_PathID']
            record['keywords'] = tree.get('m_ValidKeywords', [])
            record['queue'] = tree['m_CustomRenderQueue']
            properties = tree['m_SavedProperties']
            record['floats'] = [{'name': k, 'value': v} for k, v in properties['m_Floats']]
            record['colors'] = [{'name': k, 'value': [v[c] for c in 'rgba']} for k, v in properties['m_Colors']]
            record['textures'] = [{'name': k, 'id': v['m_Texture']['m_PathID'],
                                   'scale': [v['m_Scale'][c] for c in 'xy'],
                                   'offset': [v['m_Offset'][c] for c in 'xy']}
                                  for k, v in properties['m_TexEnvs']]
        elif kind == 'MonoBehaviour':
            script_ref = obj.assets_file.script_types[obj.serialized_type.script_type_index]
            script = PPtr(m_FileID=script_ref.local_serialized_file_index,
                          m_PathID=script_ref.local_identifier_in_file, assetsfile=obj.assets_file).read()
            record['className'] = script.m_Namespace + '.' + script.m_ClassName
            if record['className'] not in ALLOWED:
                raise ValueError('Unexpected WorldText script: ' + record['className'])
            if record['className'] != 'TMPro.TextMeshPro':
                asset = project / ('Assets/Resources/TMP Settings.asset' if pid == settings
                                   else 'Assets/Resources/OwnedWorldText/' + stem + '.asset')
        elif kind not in {'RectTransform', 'MeshRenderer'}:
            raise ValueError('Unexpected WorldText dependency: ' + kind)
        if kind not in {'Shader', 'Texture2D', 'TextAsset'}:
            record['refs'] = sorted(set(references(tree)))
            queue.extend(record['refs'])
        if kind in {'MonoBehaviour', 'RectTransform', 'MeshRenderer'}:
            record['json'] = json.dumps(reference_tokens(tree), ensure_ascii=False, allow_nan=False)
            record['bindings'] = list(bindings(tree))
        if 'path' not in record and kind not in {'RectTransform', 'MeshRenderer'} and record.get('className') != 'TMPro.TextMeshPro':
            record['path'] = asset.relative_to(project).as_posix()
        records.append(record)
    manifest = {'prefab': prefab, 'records': records}
    (WORK / 'world-text-import.json').write_text(json.dumps(manifest, ensure_ascii=False, indent=2))
    print('WorldText:', len(records), 'dependencies; TMP glyph metrics and source atlases preserved')


if __name__ == '__main__':
    main()
