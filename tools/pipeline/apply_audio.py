#!/usr/bin/env python3
"""Install RimWorld audio (core + 5 DLC) into the iOS Unity project, true-cased.

Usage:
  apply_audio.py PROJECT            # dry run: prints the plan only
  apply_audio.py PROJECT --apply    # copy WAVs + write Editor scripts (idempotent)
  apply_audio.py PROJECT --apply --import   # then run Unity batchmode (iOS) to import

What it does (see reports/audio-import.md):
  * Layout: everything lands in PROJECT/Assets/Resources/Sounds/<dir>/<stem>.wav.
    The game asks Resources.Load<AudioClip>("Sounds/" + clipPath), and DLC clips
    are found by the same call (they are merged into the one tree, exactly like
    the DLC textures in Resources/Textures). Later DLC wins a name collision
    (Core < Royalty < Ideology < Biotech < Anomaly < Odyssey).
  * Case: iOS Resources lookups are case-sensitive. File stem = AudioClip m_Name
    from retail (audio.json), unless a Def clipPath spells the same file with
    different case (the request spelling wins). Directory case = clipPath /
    clipFolderPath strings in Data/*/Defs XML, then the generic path strings
    used by casefix_full.py. Case-only fixes of pre-existing files/dirs are
    done through a temp name (safe on case-insensitive APFS).
  * Import settings: no per-file .meta and no sidecars. Assets/Editor/
    AudioImportOverrides.cs (AssetPostprocessor) sets Vorbis q0.7 +
    load type / preload / background per clip, read from
    Assets/Editor/AudioImportSpec.tsv. Verify with
    Assets/Editor/AudioResourcesVerify.cs (-executeMethod AudioResourcesVerify.Run).
Never touches anything outside PROJECT/Assets/{Resources/Sounds,Editor}.
"""
import argparse, collections, filecmp, importlib.util, json, os, re, shutil, subprocess, sys

from pathlib import Path
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from rw_paths import GAME_APP, REPO, PIPELINE, UNITY as UNITY_PATH, installed_dlcs, protect_source
from stage_game_data import BOAR_DEFS, mobile_sound_defs

HERE = os.path.dirname(os.path.abspath(__file__))
PIPE = str(PIPELINE)
APP = str(GAME_APP)
UNITY = str(UNITY_PATH)
ORDER = ["core"] + installed_dlcs()
DLCS = ORDER[1:]
LOADNAME = {0: "DecompressOnLoad", 1: "CompressedInMemory", 2: "Streaming"}


def load_casefix():
    spec = importlib.util.spec_from_file_location("casefix_full", os.path.join(HERE, "casefix_full.py"))
    m = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(m)
    return m


def sanitize(rel):  # same rule as extract.py
    parts = []
    for p in rel.replace("\\", "/").split("/"):
        p = "".join(c if (c.isalnum() or c in "._- ") else "_" for c in p).strip()
        parts.append(p or "_")
    return "/".join(parts)


# ---------------------------------------------------------------- Defs requests
def collect_requests():
    """Exact-spelling clipPath/clipFolderPath strings from all Defs.
    Returns (files, folders): {lowercase path: Counter(spelling)}."""
    files, folders = collections.defaultdict(collections.Counter), collections.defaultdict(collections.Counter)
    tag = re.compile(r"<(clipPath|clipFolderPath)>\s*([^<]+?)\s*</\1>")
    for d in ["Core"] + DLCS:
        root = f"{APP}/Data/{d}/Defs"
        if not os.path.isdir(root):
            sys.exit("missing Defs dir: " + root)
        for dp, _, fs in os.walk(root):
            for f in fs:
                if f.endswith(".xml"):
                    source = Path(dp, f)
                    if source.relative_to(GAME_APP).as_posix() == BOAR_DEFS:
                        txt = mobile_sound_defs(source.read_bytes()).decode("utf-8")
                    else:
                        txt = source.read_text(encoding="utf-8", errors="replace")
                    for m in tag.finditer(txt):
                        s = m.group(2).strip().strip("/")
                        (files if m.group(1) == "clipPath" else folders)[s.lower()][s] += 1
    return files, folders


def best(counter):
    mixed = {v: n for v, n in counter.items() if v != v.lower()} or dict(counter)
    return sorted(mixed.items(), key=lambda kv: (-kv[1], kv[0]))[0][0]


def build_dir_map(files, folders, generic):
    """lowercase dir path (under Sounds) -> true-case path. Tier 1: Def clipPath
    (parents) and clipFolderPath (all prefixes); tier 2: generic casefix map."""
    c = collections.defaultdict(collections.Counter)
    for src, parents_only in ((files, True), (folders, False)):
        for low, cnt in src.items():
            for sp, n in cnt.items():
                parts = sp.split("/")
                top = len(parts) - 1 if parents_only else len(parts)
                for i in range(1, top + 1):
                    p = "/".join(parts[:i])
                    c[p.lower()][p] += n
    out = {k: best(v) for k, v in c.items()}
    conflicts = sum(1 for v in c.values() if len([x for x in v if x != x.lower()]) > 1)
    return out, generic, conflicts


# -------------------------------------------------------------------- fs helpers
def ci_child(parent, name):
    """existing child of parent equal to name ignoring case, else None"""
    try:
        for e in os.listdir(parent):
            if e.lower() == name.lower():
                return e
    except FileNotFoundError:
        pass
    return None


def case_rename(parent, old, new):
    tmp = os.path.join(parent, ".caserename_tmp")
    os.rename(os.path.join(parent, old), tmp)
    os.rename(tmp, os.path.join(parent, new))
    mo, mn = os.path.join(parent, old + ".meta"), os.path.join(parent, new + ".meta")
    if os.path.exists(mo):
        os.rename(mo, tmp)
        os.rename(tmp, mn)


def ensure_path(root, rel_dir, stats):
    """create/case-fix every dir in rel_dir under root (all inside root)"""
    cur = root
    for comp in rel_dir.split("/"):
        have = ci_child(cur, comp)
        if have is None:
            os.mkdir(os.path.join(cur, comp))
        elif have != comp:
            case_rename(cur, have, comp)
            stats["dir_case_fixed"] += 1
        cur = os.path.join(cur, comp)
    return cur


def clone(src, dst):
    if subprocess.call(["cp", "-c", src, dst], stderr=subprocess.DEVNULL) != 0:
        shutil.copyfile(src, dst)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("project")
    ap.add_argument("--apply", action="store_true")
    ap.add_argument("--import", dest="do_import", action="store_true", help="run Unity batchmode import (iOS) after copying")
    ap.add_argument("--staging", default=PIPE + "/stage-audio")
    ap.add_argument("--audio-json", default=PIPE + "/full/meta/audio.json")
    ap.add_argument("--unity", default=UNITY)
    a = ap.parse_args()
    proj = str(protect_source(a.project))
    if not os.path.isdir(proj + "/Assets") or not os.path.isdir(proj + "/ProjectSettings"):
        sys.exit("not a Unity project: " + proj)
    cf = load_casefix()

    recs = json.load(open(a.audio_json))
    files_req, folders_req = collect_requests()
    dir_t1, (generic, gstats), conflicts = None, cf.collect_dir_case(), 0
    dir_t1, _, conflicts = build_dir_map(files_req, folders_req, generic)

    # ---- plan: target rel path (true case, no ext) -> chosen record
    chosen, collisions, missing, stats = {}, [], [], collections.Counter()
    for src in ORDER:
        for r in recs:
            if r["source"] != src or r["status"] != "ok":
                continue
            cont = r["container"].replace("\\", "/")
            for ext in (".wav", ".mp3", ".ogg"):
                if cont.lower().endswith(ext):
                    cont = cont[: -len(ext)]
                    break
            low = cont.lower()
            k = low.index("sounds/") if "sounds/" in low else -1
            if k < 0 or (src == "core" and k != 0):
                stats["skip_not_sounds"] += 1
                continue
            rel = cont[k + 7:]
            relow = rel.lower()
            head, _, leaf = relow.rpartition("/")
            stem = r["name"] if r["name"].lower() == leaf else leaf
            # request spelling wins for the file stem
            req = files_req.get(relow)
            if req:
                rs = best(req).rsplit("/", 1)[-1]
                if rs.lower() == stem.lower():
                    if rs != stem:
                        stats["stem_request_over_m_Name"] += 1
                    stem = rs
            # true dir case, component by component
            parts = head.split("/") if head else []
            tdirs = []
            for i in range(len(parts)):
                key = "/".join(parts[: i + 1])
                t = dir_t1.get(key) or generic.get(key)
                if t:
                    tdirs.append(t.rsplit("/", 1)[-1])
                    stats["dir_resolved"] += 1
                else:
                    tdirs.append(parts[i])
                    stats["dir_unresolved_kept_lower"] += 1
                    missing.append(key)
            target = "/".join(tdirs + [stem])
            wav = None
            for sc in (r["disk"], cont + ".wav"):
                if src != "core" and sc.startswith("assets/"):
                    sc = sc[7:]
                cand = a.staging + "/Assets/" + ("Resources/" if src == "core" else "") + sc
                if os.path.exists(cand):
                    wav = cand
                    break
            if wav is None:
                stats["staged_wav_missing"] += 1
                continue
            r2 = dict(r, wav=wav, target=target)
            if relow in chosen and chosen[relow]["target"] != target:
                stats["target_spelling_changed_by_later_pack"] += 1
            if relow in chosen:
                collisions.append((relow, chosen[relow]["source"], src))
            chosen[relow] = r2
    plan = list(chosen.values())
    # dir spelling must be consistent per lowercase dir across files
    spell = collections.defaultdict(set)
    for r in plan:
        t = r["target"].split("/")[:-1]
        for i in range(len(t)):
            spell["/".join(t[: i + 1]).lower()].add("/".join(t[: i + 1]))
    split_dirs = {k: sorted(v) for k, v in spell.items() if len(v) > 1}
    print(f"project: {proj}\nclips planned: {len(plan)}  cross-pack collisions (later wins): {len(collisions)}")
    print("stats:", dict(stats), " def-dir spelling conflicts:", conflicts)
    print("unresolved dir keys (kept lowercase):", len(set(missing)), sorted(set(missing))[:10])
    print("dirs with >1 spelling in plan:", len(split_dirs), list(split_dirs.items())[:5])
    if not a.apply:
        print("dry run (use --apply)")
        return

    out = proj + "/Assets/Resources/Sounds"
    ed = proj + "/Assets/Editor"
    os.makedirs(proj + "/Assets/Resources", exist_ok=True)
    os.makedirs(ed, exist_ok=True)
    cs = collections.Counter()
    sounds_dir = ensure_path(proj + "/Assets/Resources", "Sounds", cs)
    for r in sorted(plan, key=lambda r: r["target"]):
        t = r["target"]
        d, _, stem = t.rpartition("/")
        dd = ensure_path(sounds_dir, d, cs) if d else sounds_dir
        have = ci_child(dd, stem + ".wav")
        if have and have != stem + ".wav":
            case_rename(dd, have, stem + ".wav")
            cs["file_case_fixed"] += 1
        dst = os.path.join(dd, stem + ".wav")
        if os.path.exists(dst) and os.path.getsize(dst) == os.path.getsize(r["wav"]):
            cs["unchanged"] += 1
            continue
        clone(r["wav"], dst)
        cs["copied"] += 1
    # stale clips from earlier runs (only *.wav + .meta strictly inside Resources/Sounds)
    keep = {os.path.join(sounds_dir, r["target"] + ".wav") for r in plan}
    for dp, _, fs in os.walk(sounds_dir):
        for f in fs:
            fp = os.path.join(dp, f)
            if f.endswith(".wav") and fp not in keep:
                os.remove(fp)
                if os.path.exists(fp + ".meta"):
                    os.remove(fp + ".meta")
                cs["stale_removed"] += 1
    # Editor scripts + spec + verify list (rewritten each run; content is deterministic)
    def w(path, text):
        if not os.path.exists(path) or open(path).read() != text:
            open(path, "w").write(text)
    for name in ("AudioImportOverrides.cs", "AudioResourcesVerify.cs"):
        w(ed + "/" + name, (REPO / "probes/bootstrap/Assets/Editor" / name).read_text())
    w(ed + "/AudioImportSpec.tsv", "".join(
        f"{r['target']}\t{r['load_type']}\t{0 if r['load_type'] == 2 else 1}\t{1 if r['load_type'] == 2 else 0}\n"
        for r in sorted(plan, key=lambda r: r["target"])))
    have_files = {r["target"].lower(): r["target"] for r in plan}
    vl = []
    for low, cnt in sorted(files_req.items()):
        sp = best(cnt)
        if low in have_files:
            vl.append(f"file\t{have_files[low]}\n")
    for low, cnt in sorted(folders_req.items()):
        vl.append(f"folder\t{best(cnt)}\n")
    w(ed + "/AudioVerifyPaths.tsv", "".join(vl))
    print("APPLIED:", dict(cs))
    if a.do_import:
        cmd = [a.unity, "-batchmode", "-nographics", "-quit", "-projectPath", proj, "-buildTarget", "iOS",
               "-logFile", proj + "/../audio-import.log"]
        print("running:", " ".join(cmd))
        sys.exit(subprocess.call(cmd))
    print("next: open the project (iOS target) or rerun with --import; then -executeMethod AudioResourcesVerify.Run")


if __name__ == "__main__":
    main()
