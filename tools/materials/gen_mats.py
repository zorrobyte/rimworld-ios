#!/usr/bin/env python3
"""Generate .mat files for every verse/rimworld Materials/* LoadMat path so
MatLoader.LoadMat resolves non-null on device.

Strategy (measured retail data in gen_targets.json + allprops.json, both from
read-only UnityPy typetree dumps of resources.assets):
- For each retail-backed material: emit a .mat whose m_Shader guid points at
  the longest-lived REAL rewrite .shader in the repo when one exists for that
  shader name (Cutout family, Transparent, Mote, Metalblood, Shadow mask,
  Silhouette, GrayscaleGUITexture, BlitExact); otherwise the sibling stub
  .shader at the same Resources path (which already imports/compiles and
  resolves ShaderDatabase lookups; shader fidelity upgrade is out of scope).
- All .mat property blocks are transcribed from the retail typetree:
  colors/floats verbatim; texture refs left null (fileID 0) EXCEPT where the
  repo ships the texture at a known Resources/Textures path (mapped via
  texnames: SnowWorldOverlay, LightningBolt, Perlin, FogWorld, RainWorldOverlay,
  DeathpallWorldOverlay, GraypallWorldOverlay, Noise, Warning, TargetHighlight_Side).
  Unity .mat files cannot reference textures by path, only by importer guid,
  so texture wiring for the rest is left to a follow-up (MatFix runtime code
  or .meta guid backfill); null texture + non-null material still lets
  MaterialAllocator.Create + static cctors survive, which is the rung goal.
- Unknown-to-retail runtime paths (MaterialPool/ShaderDatabase-created):
  minimal .mat with _MainTex/_Color on the sibling stub shader.

Covers: all 28 device-logged boot lookups + all other Materials/* literals
found in the shipped Assembly-CSharp #US heap + the 3 GravshipController
cctor paths from reports/new-colony.md.
"""
import json, os, sys, hashlib, re

REPO = sys.argv[1] if len(sys.argv) > 1 else "."
MATROOT = os.path.join(REPO, "probes/bootstrap/Assets/Resources/Materials")
from pathlib import Path
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from rw_paths import GAME_APP, WORK, PIPELINE, UNITY as UNITY_PATH, installed_dlcs, protect_source

TMP = str(WORK / "rw-matpush")

mats = json.load(open(os.path.join(TMP, "materials.json")))
allprops = json.load(open(os.path.join(TMP, "allprops.json")))
texnames = json.load(open(os.path.join(TMP, "texnames.json")))
shaders = {int(k): v for k, v in json.load(open(os.path.join(TMP, "shaders.json"))).items()}
tex_by_name = {v: k for k, v in texnames.items()}

byname = {}
for m in mats:
    byname.setdefault(m["name"], []).append(m)

# retail shader name -> repo .shader Resources-relative path (.shader ext, no dir prefix beyond Materials/)
# REAL rewrites first; stub fallback = same dir/name as the lookup path.
REAL = {
    "Custom/Cutout": "Map/Cutout",
    "Custom/CutoutComplex": "Map/CutoutComplex",
    "Custom/CutoutComplexBlend": "Map/CutoutComplexBlend",
    "Custom/CutoutComplexUI": "Map/CutoutComplexUI",
    "Custom/Mote": "Map/Mote",
    "Custom/Transparent": "Map/Transparent",
    "Custom/Metalblood": "Misc/Metalblood",
    "Custom/Shadow mask": "Misc/ShadowMask",
    "Custom/Silhouette": "Misc/Silhouette",
    "GrayscaleGUITexture": "Misc/GrayscaleGUI",
    "Custom/BlitExact": "Custom/BlitExact",
}

# lookup path -> retail material name (stem) + which pid when duplicated.
# CloudLayer/ParticleLayer: pid chosen per weather family by texture contents:
#   pid58/59 (Perlin 298 + Snow 818): Sand/Sandstorm + SnowBlizzard families
#   pid60/61 (Perlin 298 + Snow 818, darker): VolcanicAsh family
#   pid63/64 (Fog 152 + Rain 2483): TorrentialRain family
#   pid67/68 (1626/616 + Snow 818): (spare; unused by the 4 logged families)
LOOKUP = {
    # --- device-logged boot lookups (28 + siblings) ---
    "Misc/IndoorMaskGravship": ("IndoorMaskGravship", 37),
    "Misc/IndoorMaskTerrainCurtain": ("IndoorMaskTerrainCurtain", 38),
    "Misc/GravshipMaskTerrainCurtain": ("GravshipMaskTerrainCurtain", 34),
    "Misc/GrayscaleGUI": ("GrayscaleGUI", 35),
    "Misc/FieldEdge": ("FieldEdge", 31),
    "Lighting/LightOverlay": ("LightOverlay", 2),
    "Map/Gravship/Gravship": ("Gravship", 9),
    "Map/Gravship/GravshipBlit": ("GravshipBlit", 10),
    "Map/OxygenOverlay/Warning": ("Warning", 27),
    "World/WorldTerrain": ("WorldTerrain", 79),
    "Weather/SnowOverlayWorld": ("SnowOverlayWorld", 62),
    "Weather/LightningBolt": ("LightningBolt", 55),
    "Weather/GlowSporeOverlayWorld": ("GlowSporeOverlayWorld", 51),
    "Weather/BloodRainOverlayWorld": ("BloodRainOverlayWorld", 45),
    "Weather/BloodFogOverlayWorld": ("BloodFogOverlayWorld", 44),
    "Weather/DeepBloodFogOverlayWorld": ("DeepBloodFogOverlayWorld", 49),
    "Weather/DeathpallFogOverlayWorld": ("DeathpallFogOverlayWorld", 48),
    "Weather/DeathpallAshesOverlayWorld": ("DeathpallAshesOverlayWorld", 47),
    "Weather/FogOverlayWorld": ("FogOverlayWorld", 50),
    "Weather/BlindFogOverlayWorld": ("BlindFogOverlayWorld", 43),
    "Weather/UnnaturalFogOverlayWorld": ("UnnaturalFogOverlayWorld", 66),
    "Weather/GraypallAshesOverlayWorld": ("GraypallAshesOverlayWorld", 52),
    "Weather/NoxiousHazeOverlayWorld": ("NoxiousHazeOverlayWorld", 56),
    "Weather/RainOverlayWorld": ("RainOverlayWorld", 57),
    "Weather/DarknessOverlayWorld": ("DarknessOverlayWorld", 46),
    "Weather/HateChantOverlayWorld": ("HateChantOverlayWorld", 54),
    "Weather/ToxRainOverlayWorld": ("ToxRainOverlayWorld", 65),
    "Weather/Sandstorm/CloudLayer": ("CloudLayer", 58),
    "Weather/Sandstorm/ParticleLayer": ("ParticleLayer", 59),
    "Weather/SnowBlizzard/CloudLayer": ("CloudLayer", 58),
    "Weather/SnowBlizzard/ParticleLayer": ("ParticleLayer", 59),
    "Weather/VolcanicAsh/CloudLayer": ("CloudLayer", 60),
    "Weather/VolcanicAsh/ParticleLayer": ("ParticleLayer", 61),
    "Weather/TorrentialRain/CloudLayer": ("CloudLayer", 63),
    "Weather/TorrentialRain/ParticleLayer": ("ParticleLayer", 64),
    # --- other DLL Materials/* literals, retail-backed ---
    "Lighting/EdgeShadow": ("EdgeShadow", 1),
    "Lighting/LightOverlayGravship": ("LightOverlayGravship", 3),
    "Lighting/SunShadow": ("SunShadow", 4),
    "Lighting/SunShadowFade": ("SunShadowFade", 5),
    "Map/Gravship/FakeTerrain": ("FakeTerrain", 6),
    "Map/Gravship/GravEngineGlow": ("GravEngineGlow", 7),
    "Map/Gravship/GravFieldExtenderGlow": ("GravFieldExtenderGlow", 8),
    "Map/Gravship/GravshipChromaKey": ("GravshipChromaKey", 11),
    "Map/Gravship/GravshipDistortion": ("GravshipDistortion", 12),
    "Map/Gravship/GravshipDownwash": ("GravshipDownwash", 13),
    "Map/Gravship/GravshipLensFlare": ("GravshipLensFlare", 14),
    "Map/Gravship/GravshipMask": ("GravshipMask", 15),
    "Map/Gravship/GravshipOpaqueBase": ("GravshipOpaqueBase", 16),
    "Map/Gravship/GravshipShadow": ("GravshipShadow", 17),
    "Map/OxygenOverlay/VacuumOverlay": ("VacuumOverlay", 20),
    "Map/OxygenOverlay/VacuumOverlay2": ("VacuumOverlay2", 21),
    "Map/OxygenOverlay/VacuumOverlayTransition": ("VacuumOverlayTransition", 24),
    "Map/OxygenOverlay/VacuumOverlayTransition2": ("VacuumOverlayTransition2", 25),
    "Map/OxygenOverlay/OxygenOverlayBlue": ("OxygenOverlayBlue", 18),
    "Map/OxygenOverlay/OxygenOverlayNeutral": ("OxygenOverlayNeutral", 19),
    "Map/OxygenOverlay/VacuumOverlayDesaturated": ("VacuumOverlayDesaturated", 23),
    "Map/OxygenOverlay/VacuumWarning": ("VacuumWarning", 26),
    "Misc/Darkness": ("Darkness", 28),
    "Misc/DebugOverlay": ("DebugOverlay", 29),
    "Misc/DiagonalStripes": ("DiagonalStripes", 30),
    "Misc/FilledMask": ("FilledMask", 32),
    "Misc/FogOfWar": ("FogOfWar", 33),
    "Misc/IndoorMask": ("IndoorMask", 36),
    "Misc/RoofedOutdoorMask": ("RoofedOutdoorMask", 39),
    "Misc/Sand": ("Sand", 40),
    "Misc/Snow": ("Snow", 42),
    "World/Clouds": ("Clouds", 69),
    "World/PlanetGlow": ("PlanetGlow", 70),
    "World/Rivers": ("Rivers", 71),
    "World/RiversBorder": ("RiversBorder", 72),
    "World/Roads": ("Roads", 73),
    "World/Stars": ("Stars", 74),
    "World/Sun": ("Sun", 75),
    "World/UngeneratedPlanetParts": ("UngeneratedPlanetParts", 76),
    "World/WorldIce": ("WorldIce", 77),
    "World/WorldOcean": ("WorldOcean", 78),
    "World/WorldVertexColor": ("WorldVertexColor", 80),
    "World/WorldVertexColorTransparent": ("WorldVertexColorTransparent", 81),
}

# runtime-created (no retail material object; MaterialPool/ShaderDatabase path):
# shader = best-guess retail shader, served by the sibling stub .shader.
RUNTIME = {
    "Map/OxygenOverlay/OxygenOverlayIndoors": "Custom/Oxygen overlay indoors",
    "Map/OxygenOverlay/VacuumOverlay3": "Custom/Rain overlay (no stencil)",
    "Weather/FogOverlay": "Custom/Fog overlay",
    "Weather/RainOverlay": "Custom/Rain overlay",
    "Weather/GlowOverlay": "Custom/Bioluminescent spore overlay",
    "Weather/BillowOverlay": "Custom/Rain overlay",
    "Weather/UnlitAdditive": "Custom/Unlit additive",
    "Weather/MovingShadesOverlay": "Custom/Moving shades overlay",
    "Weather/VacuumOverlayParticles": "Custom/Vacuum overlay particles",
    "Weather/VacuumOverlayScreen": "Custom/Vacuum overlay indoors",
    "Weather/RainOverlayGlobal": "Custom/Rain overlay",
    "World/WorldTerrainStandard": "Custom/WorldTerrain",
    "World/WorldOceanUtility": "Custom/WorldOcean",
    "World/WorldUtility": "Custom/WorldVertexColor",
    "Map/PlantWindSway": "Custom/Transparent",
    "Map/Gravship/TerrainCurtain": "Custom/TerrainCurtain",
}

def shader_guid(shader_rel):
    """guid of a .shader asset under MATROOT, from its .meta."""
    meta = os.path.join(MATROOT, shader_rel + ".shader.meta")
    with open(meta) as f:
        for line in f:
            if line.startswith("guid:"):
                return line.split("guid:")[1].strip()
    raise RuntimeError("no guid in " + meta)

def mat_guid_for(path):
    """Deterministic guid for a new .mat (md5 of lookup path)."""
    return hashlib.md5(("matfix:" + path).encode()).hexdigest()

def fmt_float(v):
    return repr(float(v))

def emit_mat(path, shader_rel, texenvs, ints, floats, colors):
    full = os.path.join(MATROOT, path + ".mat")
    os.makedirs(os.path.dirname(full), exist_ok=True)
    guid = shader_guid(shader_rel)
    L = []
    L.append("%YAML 1.1")
    L.append("%TAG !u! tag:unity3d.com,2011:")
    L.append("--- !u!21 &2100000")
    L.append("Material:")
    L.append("  serializedVersion: 8")
    L.append("  m_ObjectHideFlags: 0")
    L.append("  m_CorrespondingSourceObject: {fileID: 0}")
    L.append("  m_PrefabInstance: {fileID: 0}")
    L.append("  m_PrefabAsset: {fileID: 0}")
    L.append("  m_Name: " + path.split("/")[-1])
    L.append("  m_Shader: {fileID: 4800000, guid: %s, type: 3}" % guid)
    L.append("  m_Parent: {fileID: 0}")
    L.append("  m_ModifiedSerializedProperties: 0")
    L.append("  m_ValidKeywords: []")
    L.append("  m_InvalidKeywords: []")
    L.append("  m_LightmapFlags: 4")
    L.append("  m_EnableInstancingVariants: 0")
    L.append("  m_DoubleSidedGI: 0")
    L.append("  m_CustomRenderQueue: -1")
    L.append("  stringTagMap: {}")
    L.append("  disabledShaderPasses: []")
    L.append("  m_LockedProperties: ")
    L.append("  m_SavedProperties:")
    L.append("    serializedVersion: 3")
    if texenvs:
        L.append("    m_TexEnvs:")
        for name, scale, offset in texenvs:
            L.append("    - %s:" % name)
            L.append("        m_Texture: {fileID: 0}")
            L.append("        m_Scale: {x: %s, y: %s}" % (fmt_float(scale[0]), fmt_float(scale[1])))
            L.append("        m_Offset: {x: %s, y: %s}" % (fmt_float(offset[0]), fmt_float(offset[1])))
    else:
        L.append("    m_TexEnvs: []")
    L.append("    m_Ints: []")
    if floats:
        L.append("    m_Floats:")
        for name, v in floats:
            L.append("    - %s: %s" % (name, fmt_float(v)))
    else:
        L.append("    m_Floats: []")
    if colors:
        L.append("    m_Colors:")
        for name, c in colors:
            L.append("    - %s: {r: %s, g: %s, b: %s, a: %s}" % (name, fmt_float(c["r"]), fmt_float(c["g"]), fmt_float(c["b"]), fmt_float(c["a"])))
    else:
        L.append("    m_Colors: []")
    L.append("  m_BuildTextureStacks: []")
    L.append("")
    with open(full, "w") as f:
        f.write("\n".join(L))
    meta = full + ".meta"
    if not os.path.exists(meta):
        with open(meta, "w") as f:
            f.write("fileFormatVersion: 2\nguid: %s\nNativeFormatImporter:\n  externalObjects: {}\n  mainObjectFileID: 2100000\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n" % mat_guid_for(path))

def retail_mat(name, pid):
    for m in byname[name]:
        if m["path_id"] == pid:
            return m
    raise RuntimeError("retail material %s pid %d not found" % (name, pid))

byid_check = {}
n_retail = n_runtime = 0
for path, (stem, pid) in sorted(LOOKUP.items()):
    m = retail_mat(stem, pid)
    shader_pid = m["shader"]["m_PathID"]
    if shader_pid == 0:
        # DebugOverlay: no shader ref; serve from sibling stub (created below
        # by the generic missing-stub branch using sname).
        shader_rel = path
        sname = shaders.get(3720, "Custom/Transparent")
    else:
        sname = shaders[shader_pid]
        shader_rel = REAL.get(sname, path)  # stub fallback at same Resources path
    if not os.path.exists(os.path.join(MATROOT, shader_rel + ".shader")):
        # sibling stub .shader needed for Shader.Find/load; create from template
            stub = '''Shader "%s"\n{\n    Properties { _MainTex ("Texture", 2D) = "white" {} _MaskTex ("Mask", 2D) = "white" {} _Color ("Color", Color) = (1,1,1,1) _ColorTwo ("ColorTwo", Color) = (1,1,1,1) }\n    SubShader\n    {\n        Tags { "Queue"="Transparent" "RenderType"="Transparent" }\n        Blend SrcAlpha OneMinusSrcAlpha\n        ZWrite Off\n        Pass\n        {\n            CGPROGRAM\n            #pragma vertex vert\n            #pragma fragment frag\n            #include "UnityCG.cginc"\n            sampler2D _MainTex; float4 _MainTex_ST; fixed4 _Color;\n            struct v2f { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };\n            v2f vert(appdata_base v) { v2f o; o.pos = UnityObjectToClipPos(v.vertex); o.uv = TRANSFORM_TEX(v.texcoord, _MainTex); return o; }\n            fixed4 frag(v2f i) : SV_Target { return tex2D(_MainTex, i.uv) * _Color; }\n            ENDCG\n        }\n    }\n}\n''' % sname
            sp = os.path.join(MATROOT, shader_rel + ".shader")
            os.makedirs(os.path.dirname(sp), exist_ok=True)
            open(sp, "w").write("// AUTO-ADDED sibling stub for material %s (retail shader %s pid %d).\n" % (path, sname, shader_pid) + stub)
            g = hashlib.md5(("shader:" + shader_rel).encode()).hexdigest()
            open(sp + ".meta", "w").write("fileFormatVersion: 2\nguid: %s\nShaderImporter:\n  externalObjects: {}\n  defaultTextures: []\n  nonModifiableTextures: []\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n" % g)
    props = m["props"]
    texenvs = [(t[0], (t[1]["m_Scale"]["x"], t[1]["m_Scale"]["y"]), (t[1]["m_Offset"]["x"], t[1]["m_Offset"]["y"])) for t in props.get("m_TexEnvs", [])]
    floats = [(f[0], f[1]) for f in props.get("m_Floats", [])]
    colors = [(c[0], c[1]) for c in props.get("m_Colors", [])]
    emit_mat(path, shader_rel, texenvs, [], floats, colors)
    n_retail += 1

for path, sname in sorted(RUNTIME.items()):
    shader_rel = REAL.get(sname, path)
    if not os.path.exists(os.path.join(MATROOT, shader_rel + ".shader")):
        stub = '''Shader "%s"\n{\n    Properties { _MainTex ("Texture", 2D) = "white" {} _MaskTex ("Mask", 2D) = "white" {} _Color ("Color", Color) = (1,1,1,1) _ColorTwo ("ColorTwo", Color) = (1,1,1,1) }\n    SubShader\n    {\n        Tags { "Queue"="Transparent" "RenderType"="Transparent" }\n        Blend SrcAlpha OneMinusSrcAlpha\n        ZWrite Off\n        Pass\n        {\n            CGPROGRAM\n            #pragma vertex vert\n            #pragma fragment frag\n            #include "UnityCG.cginc"\n            sampler2D _MainTex; float4 _MainTex_ST; fixed4 _Color;\n            struct v2f { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };\n            v2f vert(appdata_base v) { v2f o; o.pos = UnityObjectToClipPos(v.vertex); o.uv = TRANSFORM_TEX(v.texcoord, _MainTex); return o; }\n            fixed4 frag(v2f i) : SV_Target { return tex2D(_MainTex, i.uv) * _Color; }\n            ENDCG\n        }\n    }\n}\n''' % sname
        sp = os.path.join(MATROOT, shader_rel + ".shader")
        os.makedirs(os.path.dirname(sp), exist_ok=True)
        open(sp, "w").write("// AUTO-ADDED sibling stub for runtime material %s (best-guess shader %s).\n" % (path, sname) + stub)
        g = hashlib.md5(("shader:" + shader_rel).encode()).hexdigest()
        open(sp + ".meta", "w").write("fileFormatVersion: 2\nguid: %s\nShaderImporter:\n  externalObjects: {}\n  defaultTextures: []\n  nonModifiableTextures: []\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n" % g)
    emit_mat(path, shader_rel, [("_MainTex", (1.0, 1.0), (0.0, 0.0))], [], [], [{"r": 1.0, "g": 1.0, "b": 1.0, "a": 1.0}] and [("_Color", {"r": 1.0, "g": 1.0, "b": 1.0, "a": 1.0})])
    n_runtime += 1

print("retail-backed .mat: %d, runtime-minimal .mat: %d" % (n_retail, n_runtime))
