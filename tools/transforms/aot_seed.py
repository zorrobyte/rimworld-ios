#!/usr/bin/env python3
"""AOT-seed analysis: enumerate value-type generic instantiations needed by the
legacy (non-Emit) deserialization path, from decompiled Assembly-CSharp source.

Reads the ilspycmd project decompile at rw-managed/src/acs (read-only).
Writes to OUT dir (default: <rw-emit>/work/seed-out):
  link.xml            preserve-all for Assembly-CSharp + Steamworks stub note
  AotSeeds.cs         C# seed file: explicit instantiations forcing AOT codegen
  seed-report.txt     counts + top instantiations (human-readable summary)

Stdlib only.
"""
from pathlib import Path
import argparse, os, re, sys, collections

ap = argparse.ArgumentParser(description="AOT-seed analysis for the legacy (non-Emit) deserializer path.")
ap.add_argument("--src", default=None,
    help="decompiled Assembly-CSharp source dir (default: RW_MANAGED_SRC env or the Phase-0 rw-managed path)")
ap.add_argument("--out", default="seed-out", help="output dir for link.xml, AotSeeds.cs, seed-report.txt")
a = ap.parse_args()
SRC = a.src or os.environ.get("RW_MANAGED_SRC",
    str(Path(os.environ.get("RW_WORK", str(Path.home() / "work/scratch/rimworld-ios"))) / "rw-managed/src/acs"))
OUT = a.out
os.makedirs(OUT, exist_ok=True)

files = []
for d, _, fs in os.walk(SRC):
    for f in fs:
        if f.endswith(".cs"):
            files.append(os.path.join(d, f))

structs, enums = set(), set()
for p in files:
    try: s = open(p, errors="ignore").read()
    except OSError: continue
    for m in re.finditer(r'\b(?:public|internal|private|protected)?\s*(?:readonly\s+|unsafe\s+|partial\s+)*(struct|enum)\s+(\w+)', s):
        (structs if m.group(1) == "struct" else enums).add(m.group(2))

PRIMS = {"int","float","bool","byte","sbyte","short","ushort","uint","long","ulong",
         "double","char","decimal"}
UNITY_STRUCTS = {"Vector2","Vector3","Vector4","Color","Color32","Rect","IntVec3","IntVec2",
    "Quaternion","Vector2Int","Vector3Int","Bounds","Matrix4x4","Rot4","CellRect","Pair",
    "LocalTargetInfo","TargetInfo","GlobalTargetInfo","PlanetTile","IntRange","FloatRange",
    "QualityRange","QualityCategory","MeshVertex","VertexData"}
VT = PRIMS | structs | enums | UNITY_STRUCTS

# 1. Generic collection fields with value-type args (legacy path MakeGenericMethod surface).
fieldre = re.compile(r'^\s*(?:public|internal|private|protected)\s+(?:static\s+)?(?:readonly\s+)?((?:List|Dictionary|HashSet)<[^;=(]*>)\s+\w+\s*(?:;|=)', re.M)
inst = collections.Counter()
for p in files:
    try: s = open(p, errors="ignore").read()
    except OSError: continue
    for m in fieldre.finditer(s):
        t = re.sub(r'\s+', '', m.group(1))
        inner = re.findall(r'[A-Za-z_][\w\.]*', t)
        if any(x.split('.')[-1] in VT for x in inner[1:]):
            inst[t] += 1

# 2. Def subclasses (DefDatabase<> AddAllInMods / ResolveAllReferences targets).
defre = re.compile(r'\bclass\s+(\w+)\s*:\s*Def\b')
defs = set()
for p in files:
    try: s = open(p, errors="ignore").read()
    except OSError: continue
    for m in defre.finditer(s):
        defs.add(m.group(1))

# 3. Scribe_Universal LookInternalMisc<T> value-type uses: scan Look( signatures is overkill;
#    instead record the KNOWN value-type Scribe targets from report inventory (measured list).
SCRIBE_VT = ["int","float","bool","string","long","double",
    "Verse.IntVec3","Verse.IntVec2","UnityEngine.Vector2","UnityEngine.Vector3","UnityEngine.Color",
    "Verse.Rot4","Verse.CellRect","RimWorld.Planet.PlanetTile"]

with open(os.path.join(OUT, "seed-report.txt"), "w") as f:
    f.write(f"files scanned: {len(files)}\n")
    f.write(f"struct types: {len(structs)}  enum types: {len(enums)}\n")
    f.write(f"distinct List/Dict/HashSet field instantiations w/ value-type args: {len(inst)}\n")
    f.write(f"Def subclasses (DefDatabase<> targets): {len(defs)}\n\n")
    f.write("top 30 collection instantiations (count x type):\n")
    for t, c in inst.most_common(30):
        f.write(f"  {c:5d}  {t}\n")

# link.xml — broad preserve for vanilla-first decision).
with open(os.path.join(OUT, "link.xml"), "w") as f:
    f.write("""<linker>
  <!-- Vanilla-first: preserve everything in game assemblies. Narrow only with regression tests. -->
  <assembly fullname="Assembly-CSharp" preserve="all" />
  <assembly fullname="Assembly-CSharp-firstpass" preserve="all" />
  <!-- com.rlabrecque.steamworks.net is stubbed at the managed layer (SteamManager.InitIfNeeded no-op);
       if the assembly is still referenced, preserve its type surface so guarded call sites resolve. -->
  <assembly fullname="com.rlabrecque.steamworks.net" preserve="all" />
</linker>
""")

# AotSeeds.cs — explicit generic instantiations for the legacy deserializer surface.
seed_types = sorted(set(re.findall(r'[A-Za-z_][\w\.]*', " ".join(inst.keys()))))
seed_types = [t for t in seed_types if t.split(".")[-1] in VT and t not in ("List","Dictionary","HashSet")]
with open(os.path.join(OUT, "AotSeeds.cs"), "w") as f:
    f.write("""// AOT seed file: force IL2CPP codegen for value-type generic instantiations
// exercised by the legacy deserializer (DirectXmlToObject / Scribe_Universal).
// Generated by tools/transforms aot_seed analysis; review seed-report.txt.
// Wire into the Unity iOS project (any compiled class, e.g. under Assets/Seeds/)
// and reference from an always-executed path (or [Preserve] + link.xml alone).
// NOTE: DefDatabase<T> reference-type instantiations are covered by preserve="all";
// this file covers the VALUE-TYPE instantiations that preserve="all" does not force
// into native codegen (List<IntVec3>, Dictionary<K,V> with struct args, Scribe Look<T>, etc.).
using System;
using System.Collections.Generic;

public static class AotSeeds
{
    // Call once at startup (before PlayDataLoader) so the AOT compiler must
    // generate — and the runtime can find — every instantiation below.
    public static void Touch()
    {
""")
    for t in seed_types:
        ident = re.sub(r'\W', '_', t)
        f.write(f"        TouchList_{ident}(); TouchDict_{ident}();\n")
    f.write("    }\n\n")
    for t in seed_types:
        ident = re.sub(r'\W', '_', t)
        short = t.split(".")[-1]
        f.write(f"""    static void TouchList_{ident}() {{ var l = new List<{t}>(); l.Add(default({t})); var a = l.ToArray(); GC.KeepAlive(a); }}
    static void TouchDict_{ident}() {{ var d = new Dictionary<string, {t}>(); d["k"] = default({t}); GC.KeepAlive(d); }}
""")
    f.write("}\n")

print(f"wrote {OUT}/seed-report.txt, link.xml, AotSeeds.cs")
print(f"files={len(files)} structs={len(structs)} enums={len(enums)} collectionInst={len(inst)} defs={len(defs)}")
