#!/usr/bin/env python3
"""Describe owned-game materials for the Unity-side asset importer."""
from pathlib import Path
import collections
import json
import re
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from rw_paths import GAME_APP, REPO, WORK
import UnityPy


def main():
    project = REPO / 'probes/bootstrap'
    shader_report = json.loads((WORK / 'shader-rebuild.json').read_text())
    shaders = {record['source_path_id']: record['path'] for record in shader_report['generated']}
    mapping = collections.defaultdict(list)
    resource_env = UnityPy.load(str(GAME_APP / 'Contents/Resources/Data/globalgamemanagers'))
    for obj in resource_env.objects:
        if obj.type.name == 'ResourceManager':
            for name, pointer in obj.read().m_Container:
                mapping[pointer.m_PathID].append(name)
    env = UnityPy.load(str(GAME_APP / 'Contents/Resources/Data/resources.assets'))
    objects = {obj.path_id: obj for obj in env.objects}
    textures = {}
    stems = collections.defaultdict(list)
    for path in (project / 'Assets/Resources/Textures').rglob('*.png'):
        relative = path.relative_to(project).as_posix()
        textures[path.relative_to(project / 'Assets/Resources').with_suffix('').as_posix().lower()] = relative
        stems[path.stem.lower()].append(relative)
    casing = {}
    for path in (WORK / 'rw-managed/src/acs').rglob('*.cs'):
        for value in re.findall(r'"([^"\r\n]+)"', path.read_text(errors='replace')):
            if '/' in value and len(value) < 200:
                casing.setdefault(value.removeprefix('Materials/').lower(), value.removeprefix('Materials/'))
    materials, errors = [], []
    for obj in env.objects:
        if obj.type.name != 'Material':
            continue
        tree = obj.read_typetree()
        paths = [p for p in mapping[obj.path_id] if p.lower().startswith('materials/')]
        if not paths:
            continue
        shader = shaders.get(tree['m_Shader']['m_PathID'])
        if shader is None:
            original = objects.get(tree['m_Shader']['m_PathID'])
            if tree['m_Shader']['m_PathID'] == 0:
                # Preserve the original unassigned debug material as Unity's error material.
                shader = 'builtin:Hidden/InternalErrorShader'
            elif original is not None and original.type.name == 'Shader' and not original.read().m_ParsedForm.m_Name.startswith('Custom/'):
                shader = 'builtin:' + original.read().m_ParsedForm.m_Name
            else:
                errors.append({'material': tree['m_Name'], 'error': 'Missing reconstructed shader'})
                continue
        props = tree['m_SavedProperties']
        record = {
            'name': tree['m_Name'], 'shader': shader if shader.startswith('builtin:') else 'Assets/Resources/Materials/' + shader + '.shader',
            'queue': tree['m_CustomRenderQueue'], 'instancing': tree['m_EnableInstancingVariants'],
            'keywords': tree.get('m_ValidKeywords', []),
            'floats': [{'name': k, 'value': v} for k, v in props['m_Floats']],
            'colors': [{'name': k, 'value': [v['r'], v['g'], v['b'], v['a']]} for k, v in props['m_Colors']],
            'textures': [],
        }
        for name, value in props['m_TexEnvs']:
            pointer = value['m_Texture']['m_PathID']
            asset = ''
            if pointer:
                for candidate in mapping[pointer]:
                    if candidate.lower() in textures:
                        asset = textures[candidate.lower()]
                        break
                if not asset and pointer in objects and objects[pointer].type.name == 'Texture2D':
                    texture_name = objects[pointer].read().m_Name
                    candidates = stems[texture_name.lower()]
                    if len(candidates) == 1:
                        asset = candidates[0]
                    else:
                        errors.append({'material': tree['m_Name'], 'property': name, 'texture': texture_name, 'candidates': candidates})
            record['textures'].append({'name': name, 'asset': asset, 'scale': [value['m_Scale']['x'], value['m_Scale']['y']], 'offset': [value['m_Offset']['x'], value['m_Offset']['y']]})
        for path in paths:
            suffix = path[len('materials/'):]
            path = casing.get(suffix.lower(), suffix)
            materials.append(dict(record, path='Assets/Resources/Materials/' + path + '.mat'))
    target = WORK / 'material-import.json'
    target.write_text(json.dumps({'materials': materials}, indent=2))
    (WORK / 'material-import-errors.json').write_text(json.dumps(errors, indent=2))
    print('Material records:', len(materials), 'unresolved references:', len(errors), 'manifest:', target)
    for error in errors[:8]:
        print(error)
    return 1 if errors else 0


if __name__ == '__main__':
    raise SystemExit(main())
