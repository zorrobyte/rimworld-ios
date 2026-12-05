#!/usr/bin/env python3
"""Restore the TRUE case of every staged texture file + directory.

Usage:
  casefix_full.py TEXTURES_ROOT            # dry-run plan (default)
  casefix_full.py TEXTURES_ROOT --apply    # perform renames

Sources of truth (all read-only):
  file stem : Texture2D m_Name from retail resources.assets + DLC AssetBundles,
              paired with each object's lowercase container path.
  directory : path strings in Data/*/Defs XML (and DLC folders) plus string
              literals in the decompiled source (ContentFinder paths etc.).
              Defs XML outranks source literals; all-lowercase variants lose
              to any mixed-case variant.

Only case-only renames are ever planned. Everything stays inside TEXTURES_ROOT.
Files first (PNG + its .meta), then directories deepest first (+ dir .meta).
Every rename goes through a temp name so it also works on case-insensitive APFS.
Idempotent: a second --apply plans nothing.
"""
import argparse, collections, json, os, re, sys

from pathlib import Path
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from rw_paths import GAME_APP, WORK, PIPELINE, UNITY as UNITY_PATH, installed_dlcs, protect_source

APP = str(GAME_APP)
DATA = APP + "/Contents/Resources/Data/"
DLCS = installed_dlcs()
SRC_DIR = str(WORK / "rw-managed/src")
DEFAULT_CACHE = str(WORK / "casefix_names_cache.json")

PATH_RE = re.compile(r'^[A-Za-z0-9_][A-Za-z0-9_ .\-]*(/[A-Za-z0-9_][A-Za-z0-9_ .\-]*)+/?$')


# ---------------------------------------------------------------- file names
def build_name_map():
    """{lowercase relpath under Textures (no ext): [true stem, ...]} from retail."""
    import UnityPy

    def tex_rel(container):
        c = container.replace("\\", "/")
        low = c.lower()
        if "/textures/" in low:                     # DLC: assets/data/<dlc>/textures/...
            c = c[low.index("/textures/") + len("/textures/"):]
        elif low.startswith("textures/"):
            c = c[len("textures/"):]
        else:
            return None
        head, _, leaf = c.rpartition("/")
        if "." in leaf:                              # .png/.psd/.tga/... container ext
            leaf = leaf.rsplit(".", 1)[0]
        c = (head + "/" if head else "") + leaf
        return c.lower()

    out = collections.defaultdict(set)
    skipped = 0

    def add(container, name):
        nonlocal skipped
        rel = tex_rel(container)
        if rel is None or not name or rel.rsplit("/", 1)[-1] != name.lower():
            skipped += 1
            return
        out[rel].add(name)

    # core: ResourceManager container {path_id: lowercase path}
    env = UnityPy.load(DATA + "globalgamemanagers")
    rm = {}
    for o in env.objects:
        if o.type.name == "ResourceManager":
            for k, ptr in o.read().m_Container:
                rm[int(ptr.m_PathID)] = str(k)
    env = UnityPy.load(DATA + "resources.assets")
    for o in env.objects:
        if o.type.name == "Texture2D" and o.path_id in rm:
            add(rm[o.path_id], o.read().m_Name)
    # DLC bundles: AssetBundle.m_Container {path: ptr}
    for d in DLCS:
        env = UnityPy.load(f"{APP}/Data/{d}/AssetBundles/resources_{d.lower()}")
        cont = {}
        for o in env.objects:
            if o.type.name == "AssetBundle":
                for k, info in o.read().m_Container:
                    cont[int(info.asset.m_PathID)] = str(k)
        for o in env.objects:
            if o.type.name == "Texture2D" and o.path_id in cont:
                add(cont[o.path_id], o.read().m_Name)
    return {k: sorted(v) for k, v in out.items()}, skipped


def load_name_map(cache, rebuild):
    if not rebuild and os.path.exists(cache):
        return json.load(open(cache))["map"]
    m, skipped = build_name_map()
    json.dump({"map": m, "skipped": skipped}, open(cache, "w"))
    return m


# ------------------------------------------------------------- directory case
def pick(variants):
    """variants: Counter of spellings -> best spelling, or None if ambiguous."""
    mixed = {v: n for v, n in variants.items() if v != v.lower()}
    pool = mixed or dict(variants)
    best = sorted(pool.items(), key=lambda kv: (-kv[1], kv[0]))
    return best[0][0]


def collect_dir_case():
    """{lowercase dir path: true-case dir path} from Defs XML then source literals."""
    xml_c = collections.defaultdict(collections.Counter)
    src_c = collections.defaultdict(collections.Counter)

    def feed(target, s):
        s = s.strip().strip("/")
        if not PATH_RE.match(s + "/") and not PATH_RE.match(s):
            return
        parts = s.split("/")
        for i in range(1, len(parts) + 1):
            p = "/".join(parts[:i])
            target[p.lower()][p] += 1

    tag_re = re.compile(r">([^<>]+)<")
    roots = [f"{APP}/Data/{d}/Defs" for d in ["Core"] + DLCS]
    for r in roots:
        if not os.path.isdir(r):
            sys.exit("missing Defs dir: " + r)
        for dp, _, fs in os.walk(r):
            for f in fs:
                if f.endswith(".xml"):
                    txt = open(os.path.join(dp, f), encoding="utf-8", errors="replace").read()
                    for m in tag_re.finditer(txt):
                        feed(xml_c, m.group(1))
    lit_re = re.compile(r'"([^"\\\n]{3,200})"')
    if not os.path.isdir(SRC_DIR):
        sys.exit("missing decompiled source dir: " + SRC_DIR)
    for dp, _, fs in os.walk(SRC_DIR):
        for f in fs:
            if f.endswith(".cs"):
                txt = open(os.path.join(dp, f), encoding="utf-8", errors="replace").read()
                for m in lit_re.finditer(txt):
                    feed(src_c, m.group(1))
    out, stats = {}, {"xml": 0, "src": 0, "ambiguous": 0}
    for low in set(xml_c) | set(src_c):
        for tag, c in (("xml", xml_c), ("src", src_c)):
            if low in c:
                v = c[low]
                if len([x for x in v if x != x.lower()]) > 1:
                    stats["ambiguous"] += 1
                out[low] = pick(v)
                stats[tag] += 1
                break
    return out, stats


# ----------------------------------------------------------------------- plan
SUFFIXES = ["_northm", "_eastm", "_southm", "_westm", "_north", "_east", "_south", "_west"]

def scan(root):
    files, dirs = [], []
    for dp, dn, fn in os.walk(root):
        rel = os.path.relpath(dp, root)
        rel = "" if rel == "." else rel
        for d in dn:
            dirs.append((rel + "/" + d).lstrip("/"))
        for f in fn:
            files.append((rel + "/" + f).lstrip("/"))
    return files, dirs


def make_plan(root, nmap, dmap):
    files, dirs = scan(root)
    fren, dren, unres_f, unres_d, notes = [], [], [], [], collections.Counter()
    present = set(files)
    dirset = set(dirs)
    for rel in sorted(files):
        base = rel[:-5] if rel.endswith(".meta") else rel
        if rel.endswith(".meta") and base in present:
            continue                                  # follows its asset
        if not rel.endswith(".png"):
            if rel.endswith(".meta") and base in dirset:
                continue                              # dir meta, handled with dir
            notes["non-png-skipped"] += 1
            continue
        d, name = rel.rsplit("/", 1) if "/" in rel else ("", rel)
        stem = name[:-4]
        key = (d + "/" + stem).lstrip("/").lower()
        cands = nmap.get(key)
        if not cands:
            unres_f.append((rel, "no retail Texture2D at this path"))
            continue
        if len(cands) > 1 and stem not in cands:
            unres_f.append((rel, "ambiguous true case: " + "|".join(cands)))
            continue
        want = stem if stem in cands else cands[0]
        # Resources.Load(requested path) is case-insensitive on retail, so a Def may
        # spell the path differently from m_Name. Exact-path requests (path or
        # path+_north/_east/.. +optional m) must win, or the earlier fix regresses.
        low = want.lower()
        for suf in SUFFIXES + [""]:
            if suf and not low.endswith(suf):
                continue
            base = (d + "/" if d else "").lower() + low[:len(low) - len(suf)]
            req = dmap.get(base)
            if req is not None:
                head = req.rsplit("/", 1)[-1]
                cand = head + want[len(head):]
                if cand.lower() == low and cand != want:
                    notes["request-spelling-over-m_Name"] += 1
                    want = cand
                break
        if want == stem:
            continue
        fren.append((rel, (d + "/" if d else "") + want + ".png", True))
    seen_unres = set()
    for rel in sorted(dirs, key=lambda p: (-p.count("/"), p)):
        low = rel.lower()
        true = dmap.get(low)
        if true is None:
            unres_d.append(rel)
            continue
        leaf = rel.rsplit("/", 1)[-1]
        want = true.rsplit("/", 1)[-1]
        if leaf != want:
            dren.append((rel, (rel.rsplit("/", 1)[0] + "/" if "/" in rel else "") + want))
    return fren, dren, unres_f, unres_d, notes


# ---------------------------------------------------------------------- apply
def safe_rename(root, old, new, tag):
    """Case-only rename of root/old -> root/new via temp name. old/new are relpaths
    whose parent dir part is identical (only the leaf differs)."""
    a, b = os.path.join(root, old), os.path.join(root, new)
    assert os.path.dirname(a) == os.path.dirname(b)
    assert old.lower() == new.lower() and old != new
    assert os.path.realpath(a).startswith(os.path.realpath(root) + os.sep)
    parent = os.path.dirname(a)
    leaf_new = os.path.basename(b)
    if leaf_new in os.listdir(parent):
        return "collision"                             # exact target already there
    tmp = os.path.join(parent, f".casefix_tmp_{tag}")
    os.rename(a, tmp)
    os.rename(tmp, b)
    return "ok"


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("root")
    ap.add_argument("--apply", action="store_true")
    ap.add_argument("--cache", default=DEFAULT_CACHE, help="retail name-map cache json")
    ap.add_argument("--rebuild-map", action="store_true")
    ap.add_argument("--list", type=int, default=15, help="sample rows to print per section")
    ap.add_argument("--dump", help="write full plan/unresolved json here")
    a = ap.parse_args()
    root = os.path.realpath(a.root)
    if not os.path.isdir(root):
        sys.exit("root not a directory: " + root)

    nmap = load_name_map(a.cache, a.rebuild_map)
    dmap, dstats = collect_dir_case()
    fren, dren, unf, und, notes = make_plan(root, nmap, dmap)

    print(f"root: {root}")
    print(f"name map: {len(nmap)} lowercase texture paths; dir map: {len(dmap)} dirs {dstats}")
    print(f"PLAN files to rename: {len(fren)}  dirs to rename: {len(dren)}")
    print(f"unresolved files: {len(unf)}  unresolved dirs: {len(und)}  notes: {dict(notes)}")
    for r in fren[:a.list]:
        print("  F", r[0], "->", r[1])
    for r in dren[:a.list]:
        print("  D", r[0], "->", r[1])
    if a.dump:
        json.dump({"files": fren, "dirs": dren, "unresolved_files": unf,
                   "unresolved_dirs": und}, open(a.dump, "w"), indent=1)

    if not a.apply:
        print("dry run (use --apply)")
        return
    nf = nd = coll = 0
    for i, (old, new, _) in enumerate(fren):
        r = safe_rename(root, old, new, f"f{i}")
        if r == "ok":
            nf += 1
            m_old, m_new = old + ".meta", new + ".meta"
            if os.path.exists(os.path.join(root, m_old)):
                if safe_rename(root, m_old, m_new, f"fm{i}") != "ok":
                    coll += 1
        else:
            coll += 1
    for i, (old, new) in enumerate(dren):                # deepest first already
        r = safe_rename(root, old, new, f"d{i}")
        if r == "ok":
            nd += 1
            if os.path.exists(os.path.join(root, old + ".meta")):
                if safe_rename(root, old + ".meta", new + ".meta", f"dm{i}") != "ok":
                    coll += 1
        else:
            coll += 1
    print(f"APPLIED files renamed: {nf}  dirs renamed: {nd}  collisions/skipped: {coll}")


if __name__ == "__main__":
    main()
