#!/usr/bin/env python3
"""Rebuild full/meta/*.json header-only (no pixel/audio decode) + import_manifest.json.

The full extract.py run wrote all PNG/WAV files but died before flushing the
meta JSONs (only resourcemanager.json survived). This script re-reads object
headers via UnityPy (o.read() parses typetree only; .image/.samples are never
touched so no decode cost), re-derives container->disk mapping with the same
sanitize()/stem logic as extract.py, joins against files on disk, and writes:
  full/meta/textures.json, audio.json, dlc_containers.json, readable_true.json
  full/import_manifest.json  (asset -> target Unity project path + settings)
"""
import UnityPy
import json, os, sys, time

from pathlib import Path
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from rw_paths import GAME_APP, WORK, PIPELINE, UNITY as UNITY_PATH, installed_dlcs, protect_source

P = str(PIPELINE / "full")
APP = str(GAME_APP)
DATA = APP + "/Contents/Resources/Data/"
DLCS = installed_dlcs()


def sanitize(rel):
    parts = []
    for p in rel.replace("\\", "/").split("/"):
        p = "".join(c if (c.isalnum() or c in "._- ") else "_" for c in p).strip()
        parts.append(p or "_")
    return "/".join(parts)


def load_env(path):
    return UnityPy.load(path)


def read_rm_map():
    env = load_env(DATA + "globalgamemanagers")
    mapping = {}
    for o in env.objects:
        if o.type.name != "ResourceManager":
            continue
        rm = o.read()
        for entry in (getattr(rm, "m_Container", None) or []):
            try:
                if isinstance(entry, (list, tuple)) and len(entry) == 2:
                    name, ptr = entry
                else:
                    name, ptr = entry.get("Key"), entry.get("Value")
                pid = getattr(ptr, "m_PathID", None)
                if pid is None and isinstance(ptr, dict):
                    pid = ptr.get("m_PathID")
                mapping[int(pid)] = str(name)
            except Exception as e:
                print(f"  [rm-entry-skip] {e}", flush=True)
    return mapping


def read_dlc_container(bundle_path):
    env = load_env(bundle_path)
    paths = []
    for o in env.objects:
        if o.type.name != "AssetBundle":
            continue
        ab = o.read()
        for entry in (getattr(ab, "m_Container", None) or []):
            try:
                if isinstance(entry, (list, tuple)) and len(entry) == 2:
                    paths.append(str(entry[0]))
                elif isinstance(entry, dict):
                    paths.append(str(entry.get("Key", next(iter(entry.values())))))
                else:
                    paths.append(str(getattr(entry, "m_Path", entry)))
            except Exception:
                pass
    return paths


def match_dlc(containers, name, src):
    for c in containers:
        if c.rsplit("/", 1)[-1].rsplit(".", 1)[0].lower() == name.lower():
            return c
    return f"assets/data/{src.lower()}/unmapped/{name}"


def fmt_name(t):
    f = getattr(t, "m_TextureFormat", None)
    return getattr(f, "name", str(f))


def block_for(w, h):
    m = max(w, h)
    if m <= 128:
        return ("4x4", "tiny")
    if m <= 512:
        return ("6x6", "mid")
    return ("8x8", "large")


def main():
    t0 = time.time()
    rm_map = read_rm_map()
    print(f"rm entries: {len(rm_map)}", flush=True)
    sources = [("core", DATA + "resources.assets")]
    for d in DLCS:
        sources.append((d, f"{APP}/Data/{d}/AssetBundles/resources_{d.lower()}"))

    tex_records, aud_records, readable_true, dlc_containers = [], [], [], {}
    failures = []
    for src, path in sources:
        is_core = (src == "core")
        if not is_core:
            dlc_containers[src] = sorted(read_dlc_container(path))
        env = load_env(path)
        n_tex = n_aud = 0
        for o in env.objects:
            tn = o.type.name
            if tn not in ("Texture2D", "AudioClip"):
                continue
            try:
                if tn == "Texture2D":
                    n_tex += 1
                    t = o.read()
                    name = t.m_Name or f"unnamed_{o.path_id}"
                    rel = rm_map.get(o.path_id, f"textures/unmapped/{name}") if is_core \
                        else match_dlc(dlc_containers[src], name, src)
                    stem = rel.rsplit(".", 1)[0] if "." in rel.rsplit("/", 1)[-1] else rel
                    disk = sanitize(stem) + ".png"
                    dest = f"{P}/{'core' if is_core else 'dlc/' + src}/textures/{disk}"
                    ts = getattr(t, "m_TextureSettings", None)
                    on_disk = os.path.exists(dest)
                    rec = {
                        "source": src, "path_id": o.path_id, "name": name,
                        "container": rel, "disk": disk,
                        "format": fmt_name(t), "width": t.m_Width, "height": t.m_Height,
                        "mips": getattr(t, "m_MipCount", 1),
                        "readable": bool(getattr(t, "m_IsReadable", False)),
                        "colorspace": str(getattr(t, "m_ColorSpace", None)),
                        "complete_bytes": getattr(t, "m_CompleteImageSize", 0),
                        "filter": str(getattr(ts, "m_FilterMode", None)) if ts else None,
                        "wrapU": str(getattr(ts, "m_WrapU", None)) if ts else None,
                        "wrapV": str(getattr(ts, "m_WrapV", None)) if ts else None,
                        "wrapW": str(getattr(ts, "m_WrapW", None)) if ts else None,
                        "aniso": getattr(ts, "m_Aniso", None) if ts else None,
                        "status": "ok" if on_disk else "MISSING-from-disk",
                    }
                    if on_disk:
                        rec["png_bytes"] = os.path.getsize(dest)
                    elif t.m_Width == 0 or "Font Texture" in name:
                        rec["status"] = "empty-dynamic-font-atlas (no pixel data, expected)"
                    if rec["readable"]:
                        readable_true.append((src, name, o.path_id))
                    tex_records.append(rec)
                else:
                    n_aud += 1
                    a = o.read()
                    name = a.m_Name or f"unnamed_{o.path_id}"
                    rel = rm_map.get(o.path_id, f"sounds/unmapped/{name}") if is_core \
                        else match_dlc(dlc_containers[src], name, src)
                    stem = rel.rsplit(".", 1)[0] if "." in rel.rsplit("/", 1)[-1] else rel
                    disk = sanitize(stem) + ".wav"
                    dest = f"{P}/{'core' if is_core else 'dlc/' + src}/audio/{disk}"
                    res = a.m_Resource if getattr(a, "m_Resource", None) else None
                    size = (res.m_Size if res and getattr(res, "m_Size", 0)
                            else len(getattr(a, "m_AudioData", None) or b""))
                    on_disk = os.path.exists(dest)
                    rec = {
                        "source": src, "path_id": o.path_id, "name": name,
                        "container": rel, "disk": disk,
                        "compression": int(getattr(a, "m_CompressionFormat", -1)),
                        "load_type": int(getattr(a, "m_LoadType", -1)),
                        "frequency": getattr(a, "m_Frequency", None),
                        "channels": getattr(a, "m_Channels", None),
                        "bits": getattr(a, "m_BitsPerSample", None),
                        "length_s": getattr(a, "m_Length", None),
                        "src_bytes": size,
                        "status": "ok" if on_disk else "MISSING-from-disk",
                    }
                    if on_disk:
                        rec["wav_bytes"] = os.path.getsize(dest)
                    aud_records.append(rec)
            except Exception as e:
                failures.append({"class": tn, "source": src, "path_id": o.path_id,
                                 "error": repr(e)[:200]})
        print(f"[{src}] tex={n_tex} aud={n_aud} ({round(time.time()-t0,1)}s)", flush=True)
        del env

    os.makedirs(f"{P}/meta", exist_ok=True)
    json.dump(tex_records, open(f"{P}/meta/textures.json", "w"))
    json.dump(aud_records, open(f"{P}/meta/audio.json", "w"))
    json.dump(dlc_containers, open(f"{P}/meta/dlc_containers.json", "w"), indent=1)
    json.dump(readable_true, open(f"{P}/meta/readable_true.json", "w"), indent=1)

    # ---- import_manifest.json ----
    manifest = []
    for r in tex_records:
        block, cls = block_for(r["width"], r["height"]) if r["width"] else ("4x4", "tiny")
        if r["source"] == "core":
            target = "Assets/Resources/" + r["container"].rsplit(".", 1)[0] + ".png"
        else:
            c = r["container"]
            target = "Assets/" + c[len("assets/"):] if c.startswith("assets/") else "Assets/Data/" + c
            if "." in target.rsplit("/", 1)[-1]:
                target = target.rsplit(".", 1)[0] + ".png"
            else:
                target += ".png"
        manifest.append({
            "kind": "texture", "source": r["source"], "path_id": r["path_id"],
            "name": r["name"], "container": r["container"],
            "intermediate": f"{'core' if r['source']=='core' else 'dlc/'+r['source']}/textures/{r['disk']}",
            "target_project_path": target,
            "import": {
                "textureType": "Default", "sRGB": str(r.get("colorspace")) == "1",
                "filterMode": r.get("filter"), "wrapU": r.get("wrapU"),
                "wrapV": r.get("wrapV"), "aniso": r.get("aniso"),
                "isReadable": r.get("readable"), "mipmaps": (r.get("mips") or 1) > 1,
                "iOS": {"format": "ASTC", "block": block, "class": cls,
                        "quality": "Normal (Unity default = ASTC 6x6)"},
            },
            "status": r["status"],
        })
    for r in aud_records:
        if r["source"] == "core":
            target = "Assets/Resources/" + r["container"].rsplit(".", 1)[0] + ".wav"
        else:
            c = r["container"]
            target = "Assets/" + c[len("assets/"):] if c.startswith("assets/") else "Assets/Data/" + c
            if "." in target.rsplit("/", 1)[-1]:
                target = target.rsplit(".", 1)[0] + ".wav"
            else:
                target += ".wav"
        manifest.append({
            "kind": "audio", "source": r["source"], "path_id": r["path_id"],
            "name": r["name"], "container": r["container"],
            "intermediate": f"{'core' if r['source']=='core' else 'dlc/'+r['source']}/audio/{r['disk']}",
            "target_project_path": target,
            "import": {
                "loadType": r.get("load_type"), "frequency": r.get("frequency"),
                "channels": r.get("channels"),
                "iOS": {"compression": "Vorbis (verify) or MP3 fallback; re-encode from WAV intermediate"},
            },
            "status": r["status"],
        })
    json.dump({"generated": time.strftime("%Y-%m-%dT%H:%M:%S"), "count": len(manifest),
               "assets": manifest}, open(f"{P}/import_manifest.json", "w"))
    # ---- collision annotation: records sharing one disk target (last-writer-wins) ----
    import collections as _c
    seen = _c.defaultdict(list)
    for idx, a in enumerate(manifest):
        seen[(a["kind"], a["source"], a["intermediate"])].append(idx)
    groups = {k: v for k, v in seen.items() if len(v) > 1}
    for (kind, src, inter), idxs in groups.items():
        for i in idxs:
            manifest[i]["collision_group"] = {
                "shared_intermediate": inter,
                "path_ids": sorted(manifest[j]["path_id"] for j in idxs),
            }
    json.dump({"generated": time.strftime("%Y-%m-%dT%H:%M:%S"), "count": len(manifest),
               "colliding_targets": len(groups),
               "colliding_records": sum(len(v) for v in groups.values()),
               "assets": manifest}, open(f"{P}/import_manifest.json", "w"))
    ok_t = sum(1 for r in tex_records if r["status"] == "ok")
    ok_a = sum(1 for r in aud_records if r["status"] == "ok")
    print(f"DONE tex_recs={len(tex_records)} ok={ok_t} | aud_recs={len(aud_records)} ok={ok_a} | "
          f"readable={len(readable_true)} | failures={len(failures)} | manifest={len(manifest)} | "
          f"{round(time.time()-t0,1)}s", flush=True)
    json.dump(failures, open(f"{P}/meta/manifest_failures.json", "w"), indent=1)


if __name__ == "__main__":
    main()
