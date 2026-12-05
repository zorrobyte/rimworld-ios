#!/usr/bin/env python3
"""Rebuild local ShaderLab assets from MSL embedded in an owned Unity game.

Generated assets and extracted source stay local. Unsupported constructs are
reported as errors; this tool never substitutes a placeholder shader.
"""
from pathlib import Path
import argparse
import collections
import hashlib
import json
import re
import struct
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from rw_paths import GAME_APP, REPO, WORK, protect_source
import UnityPy
from UnityPy.helpers import CompressionHelper
from UnityPy.export.ShaderConverter import ConvertSerializedProperties

BLEND = {0: 'Zero', 1: 'One', 2: 'DstColor', 3: 'SrcColor', 4: 'OneMinusDstColor', 5: 'SrcAlpha', 6: 'OneMinusSrcColor', 7: 'DstAlpha', 8: 'OneMinusDstAlpha', 9: 'SrcAlphaSaturate', 10: 'OneMinusSrcAlpha'}
COMPARE = {0: 'Off', 1: 'Never', 2: 'Less', 3: 'Equal', 4: 'LEqual', 5: 'Greater', 6: 'NotEqual', 7: 'GEqual', 8: 'Always'}
STENCIL = {0: 'Keep', 1: 'Zero', 2: 'Replace', 3: 'IncrSat', 4: 'DecrSat', 5: 'Invert', 6: 'IncrWrap', 7: 'DecrWrap'}
BUILTINS = {'_Time', '_SinTime', '_CosTime', '_ProjectionParams', '_ScreenParams', '_ZBufferParams', '_WorldSpaceCameraPos', '_WorldSpaceLightPos0', '_LightColor0'}
MATRICES = {'unity_ObjectToWorld': 'unity_ObjectToWorld', 'unity_WorldToObject': 'unity_WorldToObject', 'unity_MatrixVP': 'UNITY_MATRIX_VP', 'unity_MatrixV': 'UNITY_MATRIX_V', 'unity_MatrixP': 'UNITY_MATRIX_P', 'glstate_matrix_projection': 'UNITY_MATRIX_P', 'unity_MatrixInvV': 'UNITY_MATRIX_I_V', 'unity_MatrixInvVP': 'UNITY_MATRIX_I_VP'}


def text_programs(shader):
    result = {}
    for platform, lengths in enumerate(shader.compressedLengths):
        size = lengths[0] if isinstance(lengths, list) else lengths
        raw_size = shader.decompressedLengths[platform]
        raw_size = raw_size[0] if isinstance(raw_size, list) else raw_size
        offset = shader.offsets[platform]
        offset = offset[0] if isinstance(offset, list) else offset
        data = bytes(shader.compressedBlob)[offset:offset + size]
        if size != raw_size:
            data = CompressionHelper.decompress_lz4(data, raw_size)
        count = struct.unpack_from('<I', data)[0]
        for index in range(count):
            start, length, segment = struct.unpack_from('<III', data, 4 + 12 * index)
            if segment:
                raise ValueError('Multi-segment shader requires explicit decoding')
            raw = data[start:start + length]
            marker = raw.find(b'#include <metal_stdlib>')
            if marker < 0:
                continue
            source = raw[marker:].split(b'\0', 1)[0].decode('utf-8')
            result.setdefault(index, source[:source.rfind('}') + 1])
    return result


def fields(source, name):
    match = re.search(r'\bstruct\s+' + re.escape(name) + r'\s*\{(.*?)\};', source, re.S)
    if not match:
        raise ValueError('Missing struct ' + name)
    return match.group(1)


def split_args(text):
    args, start, depth = [], 0, 0
    for i, ch in enumerate(text):
        if ch in '([':
            depth += 1
        elif ch in ')]':
            depth -= 1
        elif ch == ',' and depth == 0:
            args.append(text[start:i].strip())
            start = i + 1
    args.append(text[start:].strip())
    return args


def rewrite_calls(text, pattern, replace):
    regex = re.compile(pattern)
    # Right-to-left keeps the original start offsets valid, including nested
    # calls, and permits replacements which retain their function name.
    for match in reversed(list(regex.finditer(text))):
        opening, depth = match.end() - 1, 1
        end = opening + 1
        while end < len(text) and depth:
            if text[end] == '(':
                depth += 1
            elif text[end] == ')':
                depth -= 1
            end += 1
        if depth:
            raise ValueError('Unbalanced function call')
        args = split_args(text[opening + 1:end - 1])
        text = text[:match.start()] + replace(match, args) + text[end:]
    return text


def instanced_properties(source):
    """Read custom per-instance fields from the original Metal buffers."""
    properties = {}
    for typename, buffer in re.findall(r'(?:const\s+)?constant\s+(\w+)\s*\*\s*(UnityInstancing_\w+)\s*\[\[', source):
        if buffer.startswith('UnityInstancing_PerDraw'):
            continue  # matrices use Unity's built-in instance buffer
        for raw in fields(source, typename).split(';'):
            raw = raw.strip()
            if not raw:
                continue
            match = re.fullmatch(r'(float[1-4]?|half[1-4]?|int|uint)\s+(_\w+)', raw)
            if not match:
                raise ValueError('Unsupported instanced property: ' + raw)
            dtype, name = match.groups()
            if re.search(r'\b' + re.escape(buffer) + r'\[[^\]]+\]\.' + re.escape(name) + r'\b', source):
                properties[name] = (dtype, buffer.removeprefix('UnityInstancing_'))
    return properties


def instance_declarations(properties):
    if not properties:
        return ''
    lines = ['#if defined(UNITY_INSTANCING_ENABLED)']
    for buffer in sorted({value[1] for value in properties.values()}):
        lines.append('UNITY_INSTANCING_BUFFER_START(' + buffer + ')')
        for name, (dtype, owner) in sorted(properties.items()):
            if owner == buffer:
                lines.append('    UNITY_DEFINE_INSTANCED_PROP(' + dtype + ', ' + name + ')')
        lines.append('UNITY_INSTANCING_BUFFER_END(' + buffer + ')')
    for name, (dtype, buffer) in sorted(properties.items()):
        lines.append('#define RW_INST' + name + ' UNITY_ACCESS_INSTANCED_PROP(' + buffer + ', ' + name + ')')
    lines.append('#else')
    for name in sorted(properties):
        lines.append('#define RW_INST' + name + ' ' + name)
    lines.append('#endif')
    return '\n'.join(lines)


def convert_stage(source, stage, instance_properties=None):
    signature = re.search(r'\b(vertex|fragment)\s+(\w+)\s+xlatMtlMain\s*\((.*?)\)\s*\{', source, re.S)
    if not signature:
        raise ValueError('MSL entry point missing')
    returns, parameters = signature.group(2), signature.group(3)
    input_match = re.search(r'(\w+)\s+input\s*\[\[\s*stage_in\s*\]\]', parameters)
    if not input_match and stage == 'vertex':
        raise ValueError('MSL stage input missing')
    input_type = input_match.group(1) if input_match else None
    body = source[signature.end():source.rfind('}')]
    if re.search(r'\b(?:atomic_|threadgroup|device\s+)', body):
        raise ValueError('Unsupported MSL memory operation')
    declarations, replacements = {}, {}
    instance_properties = instance_properties or {}
    for typename, instance in re.findall(r'constant\s+(\w+)\s*&\s*(\w+)\s*\[\[\s*buffer\(', parameters):
        body = re.sub(r'\b' + re.escape(instance) + r'\.', '', body)
        for raw in fields(source, typename).split(';'):
            raw = raw.strip()
            if not raw:
                continue
            field = re.fullmatch(r'(\w+)\s+(\w+)(\s*\[[^\]]+\])?', raw)
            if not field:
                raise ValueError('Unsupported uniform: ' + raw)
            dtype, name, array = field.groups()
            array = array or ''
            if name.startswith('hlslcc_mtx'):
                matrix = re.fullmatch(r'hlslcc_mtx(\d)x(\d)(.+)', name)
                if not matrix:
                    raise ValueError('Unknown matrix ' + name)
                rows, cols, actual = matrix.groups()
                replacements[name] = 'transpose(' + MATRICES.get(actual, actual) + ')'
                if actual not in MATRICES and (not actual.startswith('unity_') or actual == 'unity_GUIClipTextureMatrix'):
                    declarations[actual] = f'float{rows}x{cols} {actual};'
            elif name not in BUILTINS and not name.startswith('unity_'):
                declarations[name] = f'{dtype} {name}{array};'
    for name, value in replacements.items():
        body = re.sub(r'\b' + re.escape(name) + r'\b', value, body)
    for kind, precision, name in re.findall(r'(texture\w*|depth\w*)\s*<\s*(\w+)(?:\s*,[^>]+)?>\s*(\w+)\s*\[\[\s*texture', parameters):
        types = {'texture2d': 'Texture2D', 'texture3d': 'Texture3D', 'texturecube': 'TextureCube', 'texture2d_array': 'Texture2DArray', 'texturecube_array': 'TextureCubeArray', 'depth2d': 'Texture2D', 'depthcube': 'TextureCube', 'depth2d_array': 'Texture2DArray'}
        if kind not in types:
            raise ValueError('Unsupported texture ' + kind)
        value_type = precision if kind.startswith('depth') else precision + '4'
        declarations[name] = f'{types[kind]}<{value_type}> {name};'
    comparison = set(re.findall(r'\w+\.sample_compare\(\s*(\w+)', body))
    for name in re.findall(r'\bsampler\s+(\w+)\s*\[\[', parameters):
        declarations[name] = ('SamplerComparisonState' if name in comparison else 'SamplerState') + ' ' + name + ';'
    for declaration in re.findall(r'\bconstant\s+(?:float|half|int|uint)\w*\s+\w+\s*\[[^]]+\]\s*=\s*\{.*?\};', source[:signature.start()], re.S):
        key = re.search(r'\s(\w+)\s*\[', declaration).group(1)
        declarations[key] = re.sub(r'^constant\b', 'static const', declaration)

    def sample(match, args):
        texture, method = match.group(1), match.group(2)
        if method == 'sample_compare':
            return texture + '.SampleCmpLevelZero(' + ', '.join(args) + ')'
        if len(args) == 2:
            return texture + '.Sample(' + ', '.join(args) + ')'
        if len(args) == 3:
            modifier = re.fullmatch(r'(level|bias)\((.*)\)', args[2], re.S)
            if modifier:
                method = '.SampleLevel(' if modifier.group(1) == 'level' else '.SampleBias('
                return texture + method + ', '.join(args[:2] + [modifier.group(2)]) + ')'
        raise ValueError('Unsupported sample arguments: ' + str(args))

    body = rewrite_calls(body, r'\b(\w+)\.(sample_compare|sample)\s*\(', sample)
    body = rewrite_calls(body, r'\bselect\s*\(', lambda m, a: '((' + a[2] + ') ? (' + a[1] + ') : (' + a[0] + '))')
    body = rewrite_calls(body, r'\b((?:float|half|uint|int|bool)[234])\s*\(',
                         lambda m, a: '((' + m.group(1) + ')(' + a[0] + '))' if len(a) == 1
                         else m.group(1) + '(' + ', '.join(a) + ')')
    body = re.sub(r'\bas_type<(float\w*|uint\w*|int\w*)>\s*\(', lambda m: ('asfloat' if m.group(1).startswith('float') else 'asuint' if m.group(1).startswith('uint') else 'asint') + '(', body)
    for old, new in [('fma', 'mad'), ('fract', 'frac'), ('rint', 'round'), ('dfdx', 'ddx'), ('dfdy', 'ddy')]:
        body = re.sub(r'\b' + old + r'\s*\(', new + '(', body)
    body = body.replace('discard_fragment();', 'discard;').replace('metal::', '').replace('fast::', '')
    structs = []
    for typename in [name for name in [input_type, returns] if name]:
        raw = fields(source, typename)

        def semantic(match):
            tag = match.group(1).strip()
            if tag.startswith('user('):
                return ': ' + tag[5:].split(')')[0].strip()
            if tag.startswith('position'):
                return ': SV_POSITION'
            if tag.startswith('color('):
                return ': SV_Target' + ('0' if 'rp_output_remap_0' in tag else re.search(r'\d+', tag).group(0))
            if tag == 'depth(any)':
                return ': SV_Depth'
            raise ValueError('Unsupported stage semantic ' + tag)

        lines = []
        for line in raw.splitlines():
            attribute = re.search(r'\b(\w+)\s*\[\[\s*attribute\(', line)
            if attribute:
                line = re.sub(r'\[\[.*?\]\]', ': ' + attribute.group(1), line)
            else:
                line = re.sub(r'\[\[(.*?)\]\]', semantic, line)
            if line.strip():
                lines.append(line)
        if (stage == 'vertex' and typename == input_type) or (instance_properties and
                ((stage == 'vertex' and typename == returns) or (stage == 'fragment' and typename == input_type))):
            lines.append('    UNITY_VERTEX_INPUT_INSTANCE_ID')
        structs.append('struct ' + typename + '\n{\n' + '\n'.join(lines) + '\n};')
    if stage == 'vertex' or instance_properties:
        if not input_type:
            raise ValueError('Instanced property access requires stage input')
        body = '\n    UNITY_SETUP_INSTANCE_ID(input);\n' + body
    if instance_properties and stage == 'vertex':
        if body.count('return output;') != 1:
            raise ValueError('Instance transfer requires one vertex return')
        body = body.replace('return output;', 'UNITY_TRANSFER_INSTANCE_ID(input, output);\n    return output;')
    for name in instance_properties:
        body = re.sub(r'\b' + re.escape(name) + r'\b', 'RW_INST' + name, body)
    arguments = [input_type + ' input'] if input_type else []
    system_semantics = {'position': 'SV_POSITION', 'front_facing': 'SV_IsFrontFace',
                        'vertex_id': 'SV_VertexID', 'instance_id': 'SV_InstanceID'}
    for dtype, name, semantic in re.findall(r'\b(float\d?|uint|int|bool)\s+(\w+)\s*\[\[\s*(position|front_facing|vertex_id|instance_id)\s*\]\]', parameters):
        arguments.append(dtype + ' ' + name + ' : ' + system_semantics[semantic])
    argument = ', '.join(arguments)
    code = '\n'.join(structs) + '\n' + returns + ' ' + ('vert' if stage == 'vertex' else 'frag') + '(' + argument + ')\n{' + body + '\n}\n'
    return declarations, code


def state_text(state):
    def val(value):
        if isinstance(value, dict):
            if value.get('name') not in (None, '', '<noninit>'):
                return '[' + value['name'] + ']'
            return value.get('val', 0)
        return value

    def enum(value, table):
        value = val(value)
        return value if isinstance(value, str) else table[int(value)]

    def number(value):
        value = val(value)
        return value if isinstance(value, str) else format(value, '.9g')

    lines = []
    if state.get('m_Name'):
        lines.append('Name ' + json.dumps(state['m_Name']))
    tags = state.get('m_Tags', {}).get('tags', [])
    if tags:
        lines.append('Tags { ' + ' '.join(json.dumps(k) + '=' + json.dumps(v) for k, v in tags) + ' }')
    blend = state['rtBlend0']
    lines.append('Blend ' + enum(blend['srcBlend'], BLEND) + ' ' + enum(blend['destBlend'], BLEND) + ', ' + enum(blend['srcBlendAlpha'], BLEND) + ' ' + enum(blend['destBlendAlpha'], BLEND))
    op = {0: 'Add', 1: 'Sub', 2: 'RevSub', 3: 'Min', 4: 'Max'}
    lines.append('BlendOp ' + enum(blend['blendOp'], op) + ', ' + enum(blend['blendOpAlpha'], op))
    mask = val(blend['colMask'])
    mask = mask if isinstance(mask, str) else ''.join(c for bit, c in [(8, 'R'), (4, 'G'), (2, 'B'), (1, 'A')] if int(mask) & bit) or '0'
    lines.append('ColorMask ' + mask)
    lines.append('ZTest ' + enum(state['zTest'], COMPARE))
    lines.append('ZWrite ' + enum(state['zWrite'], {0: 'Off', 1: 'On'}))
    lines.append('Cull ' + enum(state['culling'], {0: 'Off', 1: 'Front', 2: 'Back'}))
    if state.get('zClip'):
        lines.append('ZClip ' + enum(state['zClip'], {0: 'Off', 1: 'On'}))
    lines.append('Offset ' + number(state['offsetFactor']) + ', ' + number(state['offsetUnits']))
    if val(state.get('alphaToMask', 0)):
        lines.append('AlphaToMask On')
    stencil = state.get('stencilOp')
    if stencil:
        entries = ['Ref ' + number(state.get('stencilRef', 0)), 'ReadMask ' + number(state.get('stencilReadMask', 255)), 'WriteMask ' + number(state.get('stencilWriteMask', 255))]
        for key, label, table in [('comp', 'Comp', COMPARE), ('pass', 'Pass', STENCIL), ('fail', 'Fail', STENCIL), ('zFail', 'ZFail', STENCIL)]:
            if key in stencil:
                entries.append(label + ' ' + enum(stencil[key], table))
        lines.append('Stencil { ' + ' '.join(entries) + ' }')
    return '\n'.join(lines)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--app', type=Path, default=GAME_APP)
    parser.add_argument('--project', type=Path, default=REPO / 'probes/bootstrap')
    parser.add_argument('--report', type=Path, default=WORK / 'shader-rebuild.json')
    args = parser.parse_args()
    target = protect_source(args.project / 'Assets/Resources/Materials', args.app)
    env = UnityPy.load(str(args.app / 'Contents/Resources/Data/resources.assets'))
    resources = UnityPy.load(str(args.app / 'Contents/Resources/Data/globalgamemanagers'))
    mapping = collections.defaultdict(list)
    for obj in resources.objects:
        if obj.type.name == 'ResourceManager':
            for name, pointer in obj.read().m_Container:
                if name.lower().startswith('materials/') and pointer.m_PathID:
                    source = pointer.deref()
                    mapping[(source.assets_file.name, source.path_id)].append(name[len('materials/'):])
    # WorldText depends on shaders referenced through TMP materials rather
    # than directly registered under Resources/Materials.
    for obj in env.objects:
        if obj.type.name == 'Shader':
            name = obj.read().m_ParsedForm.m_Name
            if name in {'TextMeshPro/Mobile/Distance Field', 'TextMeshPro/Sprite'}:
                mapping[(obj.assets_file.name, obj.path_id)].append('OwnedWorldText/' + name)
    casing = {}
    for path in (REPO / 'probes/bootstrap/tools/shaderpaths.txt').read_text().split():
        casing[path.lower()] = path
    for path in (WORK / 'rw-managed/src/acs').rglob('*.cs'):
        for value in re.findall(r'"([^"\r\n]+)"', path.read_text(errors='replace')):
            key = value.removeprefix('Materials/').lower()
            if '/' in key and len(value) < 200:
                casing.setdefault(key, value.removeprefix('Materials/'))
    # Retail's Play camera references three effects outside Resources.
    # Include their embedded programs and keep source-file identity separate.
    effects = UnityPy.load(str(args.app / 'Contents/Resources/Data/sharedassets1.assets'))
    source_objects = list(env.objects)
    for obj in effects.objects:
        if obj.type.name == 'Shader' and obj.read().m_ParsedForm.m_Name.startswith('Hidden/ColorCorrection'):
            mapping[(obj.assets_file.name, obj.path_id)].append('CameraEffects/' + obj.read().m_ParsedForm.m_Name)
            source_objects.append(obj)
    report = {'generated': [], 'errors': [], 'source': str(args.app)}
    for obj in source_objects:
        source_key = (obj.assets_file.name, obj.path_id)
        if obj.type.name != 'Shader' or source_key not in mapping:
            continue
        shader = obj.read()
        name = shader.m_ParsedForm.m_Name
        try:
            if not shader.compressedBlob:
                raise ValueError('Shader has no embedded program source')
            programs = text_programs(shader)
            tree = obj.read_typetree()['m_ParsedForm']
            parts = ['// Generated locally from owned game data. Do not distribute.', 'Shader ' + json.dumps(name), '{', ConvertSerializedProperties(shader.m_ParsedForm.m_PropInfo)]
            for sub in tree['m_SubShaders']:
                parts += ['SubShader {', 'LOD ' + str(sub.get('m_LOD', 0))]
                tags = sub.get('m_Tags', {}).get('tags', [])
                if tags:
                    parts.append('Tags { ' + ' '.join(json.dumps(k) + '=' + json.dumps(v) for k, v in tags) + ' }')
                for shader_pass in sub['m_Passes']:
                    if shader_pass['m_Type'] == 1:
                        parts.append('UsePass ' + json.dumps(shader_pass['m_UseName']))
                        continue
                    if shader_pass['m_Type'] == 2:
                        texture = shader_pass.get('m_TextureName')
                        parts.append('GrabPass { ' + (json.dumps(texture) if texture else '') + ' }')
                        continue
                    if shader_pass['m_Type'] != 0:
                        raise ValueError('Unknown pass type ' + str(shader_pass['m_Type']))
                    stage_data, declarations = [], {}
                    keyword_names = tree.get('m_KeywordNames', [])
                    pass_keywords = set()
                    properties = {}
                    for stage_key in ('progVertex', 'progFragment'):
                        for tier in shader_pass[stage_key]['m_PlayerSubPrograms']:
                            for variant in tier:
                                if [keyword_names[i] for i in variant['m_KeywordIndices']] == ['INSTANCING_ON']:
                                    for prop, spec in instanced_properties(programs[variant['m_BlobIndex']]).items():
                                        if prop in properties and properties[prop] != spec:
                                            raise ValueError('Instancing layout conflict: ' + prop)
                                        properties[prop] = spec
                    for key, stage in [('progVertex', 'vertex'), ('progFragment', 'fragment')]:
                        variants = [v for tier in shader_pass[key]['m_PlayerSubPrograms'] for v in tier]
                        if name.startswith('TextMeshPro/'):
                            variants = [v for v in variants if all(not keyword_names[i].startswith('STEREO_') for i in v['m_KeywordIndices'])]
                        else:
                            variants = [v for v in variants if not v['m_KeywordIndices']]
                        if not variants:
                            raise ValueError('No uninstanced ' + stage + ' program')
                        programs_by_keywords = {}
                        for variant in variants:
                            keywords = tuple(keyword_names[i] for i in variant['m_KeywordIndices'])
                            programs_by_keywords.setdefault(keywords, variant['m_BlobIndex'])
                        blocks = []
                        for keywords, index in sorted(programs_by_keywords.items(), key=lambda item: (-len(item[0]), item[0])):
                            if index not in programs:
                                raise ValueError('Missing MSL blob ' + str(index))
                            uniform, code = convert_stage(programs[index], stage, properties)
                            for uniform_name, value in uniform.items():
                                if uniform_name in declarations and declarations[uniform_name] != value:
                                    raise ValueError('Uniform conflict ' + uniform_name)
                                declarations[uniform_name] = value
                            pass_keywords.update(keywords)
                            if len(programs_by_keywords) > 1:
                                blocks.append(('#if ' if not blocks else '#elif ') + ' && '.join('defined(' + keyword + ')' for keyword in keywords) if keywords else '#else')
                            blocks.append(code)
                        if len(programs_by_keywords) > 1:
                            blocks.append('#endif')
                        stage_data.append('\n'.join(blocks))
                    pragmas = ['#pragma multi_compile __ ' + keyword for keyword in sorted(pass_keywords)]
                    parts += ['Pass {', state_text(shader_pass['m_State']), 'HLSLPROGRAM', '#pragma target 3.5', '#pragma vertex vert', '#pragma fragment frag', '#pragma multi_compile_instancing'] + pragmas + ['#include "UnityCG.cginc"', '#include "UnityLightingCommon.cginc"', '\n'.join(declarations.values()), instance_declarations(properties), '\n'.join(stage_data), 'ENDHLSL', '}']
                parts += ['}']
            parts += ['Fallback Off', '}']
            for path in mapping[source_key]:
                path = casing.get(path.lower(), path)
                output = target / (path + '.shader')
                output.parent.mkdir(parents=True, exist_ok=True)
                output.write_text('\n'.join(parts) + '\n')
                guid = hashlib.md5(('rimworld-mobile-shader/' + path.lower()).encode()).hexdigest()
                Path(str(output) + '.meta').write_text('fileFormatVersion: 2\nguid: ' + guid + '\nShaderImporter:\n  externalObjects: {}\n  defaultTextures: []\n  nonModifiableTextures: []\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n')
                report['generated'].append({'path': path, 'name': name, 'guid': guid, 'source_path_id': obj.path_id, 'source_file': obj.assets_file.name})
        except Exception as exc:
            report['errors'].append({'name': name, 'path_id': obj.path_id, 'error': str(exc)})
    args.report.parent.mkdir(parents=True, exist_ok=True)
    args.report.write_text(json.dumps(report, indent=2))
    print('Generated', len(report['generated']), 'shader assets; errors', len(report['errors']))
    for error in report['errors'][:12]:
        print(error)
    return 1 if report['errors'] else 0


if __name__ == '__main__':
    raise SystemExit(main())
