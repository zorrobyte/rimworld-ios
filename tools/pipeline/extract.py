#!/usr/bin/env python3
"""RimWorld iOS pipeline step 1: extract ALL Texture2D + AudioClip assets.

READ-ONLY wrt the game install. Everything written goes under --out (temp dir).

Layout under <out>/:
  core/textures/<relpath>.png        decoded lossless PNG intermediates
  core/audio/<relpath>.wav           decoded WAV (from FSB5/Vorbis)
  dlc/<DLC>/textures/<relpath>.png
  dlc/<DLC>/audio/<relpath>.wav
  meta/textures.json                 per-texture record (source format, dims, mips,
                                     sampler, readable, colorspace, container path)
  meta/audio.json                    per-clip record (freq/ch/len/loadtype, container path)
  meta/materials.json                93 core Material -> shader/property inventory
  meta/textassets/                   16 TextAsset payloads
  meta/fonts/                        embedded TTFs (Arial_tiny, LiberationSans, Calibri_tiny)
  meta/resourcemanager.json          6249-entry ResourceManager name container
  meta/dlc_containers.json           per-DLC AssetBundle m_Container listing
  meta/extract_log.json              counts, failures, timing
"""
import UnityPy
import argparse, collections, hashlib, io, json, os, sys, time, wave

from pathlib import Path
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from rw_paths import GAME_APP, WORK, PIPELINE, UNITY as UNITY_PATH, installed_dlcs, protect_source

APP = str(GAME_APP)
DATA = APP + "/Contents/Resources/Data/"
DLCS = installed_dlcs()

EXPECTED_TEX = 8795
EXPECTED_AUD = 6170


def sanitize(rel):
    # keep lowercase container path structure, strip characters unsafe on disk
    parts = []
    for p in rel.replace("\\", "/").split("/"):
        p = "".join(c if (c.isalnum() or c in "._- ") else "_" for c in p).strip()
        parts.append(p or "_")
    return "/".join(parts)


def load_env(path):
    return UnityPy.load(path)


def read_resourcemanager():
    """Return {path_id: name} for the globalgamemanagers ResourceManager container."""
    env = load_env(DATA + "globalgamemanagers")
    mapping = {}
    names = []
    for o in env.objects:
        if o.type.name != "ResourceManager":
            continue
        rm = o.read()
        cont = getattr(rm, "m_Container", None) or []
        for entry in cont:
            try:
                if isinstance(entry, (list, tuple)) and len(entry) == 2:
                    name, ptr = entry
                else:  # dict-like
                    name, ptr = entry.get("Key"), entry.get("Value")
                pid = getattr(ptr, "m_PathID", None)
                if pid is None and isinstance(ptr, dict):
                    pid = ptr.get("m_PathID")
                mapping[int(pid)] = str(name)
                names.append(str(name))
            except Exception as e:
                print(f"  [rm-entry-skip] {e}", flush=True)
    return mapping, names


def read_dlc_container(bundle_path):
    """Return list of container asset paths from the AssetBundle object."""
    env = load_env(bundle_path)
    paths = []
    for o in env.objects:
        if o.type.name != "AssetBundle":
            continue
        ab = o.read()
        cont = getattr(ab, "m_Container", None) or []
        for entry in cont:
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


def fmt_name(t):
    f = getattr(t, "m_TextureFormat", None)
    return getattr(f, "name", str(f))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", required=True)
    ap.add_argument("--skip-audio", action="store_true")
    ap.add_argument("--skip-textures", action="store_true")
    ap.add_argument("--limit", type=int, default=0, help="debug: max assets per class per file (0=all)")
    args = ap.parse_args()
    out = str(protect_source(args.out))
    os.makedirs(out, exist_ok=True)
    t0 = time.time()
    log = {"failures": [], "files": {}, "started": time.strftime("%Y-%m-%dT%H:%M:%S")}

    sources = [("core", DATA + "resources.assets")]
    for d in DLCS:
        sources.append((d, f"{APP}/Data/{d}/AssetBundles/resources_{d.lower()}"))

    print("== reading ResourceManager container ==", flush=True)
    rm_map, rm_names = read_resourcemanager()
    os.makedirs(f"{out}/meta", exist_ok=True)
    json.dump({"count": len(rm_names), "names": sorted(rm_names)},
              open(f"{out}/meta/resourcemanager.json", "w"), indent=1)
    print(f"ResourceManager entries: {len(rm_names)}", flush=True)

    tex_records, aud_records = [], []
    tex_ok = tex_fail = aud_ok = aud_fail = 0
    readable_true = []
    dlc_containers = {}

    for src, path in sources:
        is_core = (src == "core")
        f0 = time.time()
        # NOTE: decoding Texture2D.image mutates shared stream state in the
        # UnityPy env and breaks subsequent AudioClip.samples with
        # FmodError('FORMAT') (reproduced). So: collect path_ids in a scan
        # pass, then process textures and audio in separate fresh env loads.
        scan = load_env(path)
        tex_ids = [o.path_id for o in scan.objects if o.type.name == "Texture2D"]
        aud_ids = [o.path_id for o in scan.objects if o.type.name == "AudioClip"]
        n_tex, n_aud = len(tex_ids), len(aud_ids)
        del scan
        env = load_env(path)
        by_id = {o.path_id: o for o in env.objects}
        if not is_core:
            dlc_containers[src] = sorted(read_dlc_container(path))
            print(f"[{src}] container entries: {len(dlc_containers[src])}", flush=True)

        # ---- textures (own env load: .image decode mutates shared stream state) ----
        if not args.skip_textures:
            tenv = load_env(path)
            ti = 0
            for o in tenv.objects:
                if o.type.name != "Texture2D":
                    continue
                ti += 1
                if args.limit and ti > args.limit:
                    continue
                try:
                    t = o.read()
                    name = t.m_Name or f"unnamed_{o.path_id}"
                    if is_core:
                        rel = rm_map.get(o.path_id, f"textures/unmapped/{name}")
                    else:
                        rel = None
                        # find matching container path by asset name stem
                        for c in dlc_containers[src]:
                            if c.rsplit("/", 1)[-1].rsplit(".", 1)[0].lower() == name.lower():
                                rel = c
                                break
                        if rel is None:
                            rel = f"assets/data/{src.lower()}/unmapped/{name}"
                    # strip source extension for container-style rel
                    stem = rel.rsplit(".", 1)[0] if "." in rel.rsplit("/", 1)[-1] else rel
                    disk = sanitize(stem) + ".png"
                    dest = f"{out}/{'core' if is_core else 'dlc/' + src}/textures/{disk}"
                    ts = getattr(t, "m_TextureSettings", None)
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
                    }
                    if rec["readable"]:
                        readable_true.append((src, name, o.path_id))
                    try:
                        img = t.image  # decode via texture2ddecoder
                    except Exception as e:
                        if "Font Texture" in name or t.m_Width == 0:
                            rec["status"] = f"empty-dynamic-font-atlas skipped: {e!r}"[:160]
                            tex_records.append(rec)
                            tex_ok += 1
                            continue
                        raise
                    if img is None:
                        rec["status"] = "image-None (no pixel data)"
                        tex_records.append(rec)
                        tex_ok += 1
                        continue
                    os.makedirs(os.path.dirname(dest), exist_ok=True)
                    img.save(dest)
                    rec["status"] = "ok"
                    rec["png_bytes"] = os.path.getsize(dest)
                    tex_records.append(rec)
                    tex_ok += 1
                except Exception as e:
                    tex_fail += 1
                    log["failures"].append({"class": "Texture2D", "source": src,
                                            "path_id": o.path_id, "error": repr(e)[:300]})
            del tenv

        # ---- audio (own env load: fresh external resource readers) ----
        if not args.skip_audio:
            aenv = load_env(path)
            ai = 0
            for o in aenv.objects:
                if o.type.name != "AudioClip":
                    continue
                ai += 1
                if args.limit and ai > args.limit:
                    continue
                try:
                    a = o.read()
                    name = a.m_Name or f"unnamed_{o.path_id}"
                    if is_core:
                        rel = rm_map.get(o.path_id, f"sounds/unmapped/{name}")
                    else:
                        rel = None
                        for c in dlc_containers[src]:
                            if c.rsplit("/", 1)[-1].rsplit(".", 1)[0].lower() == name.lower():
                                rel = c
                                break
                        if rel is None:
                            rel = f"assets/data/{src.lower()}/unmapped/{name}"
                    stem = rel.rsplit(".", 1)[0] if "." in rel.rsplit("/", 1)[-1] else rel
                    disk = sanitize(stem) + ".wav"
                    dest = f"{out}/{'core' if is_core else 'dlc/' + src}/audio/{disk}"
                    res = a.m_Resource if getattr(a, "m_Resource", None) else None
                    size = (res.m_Size if res and getattr(res, "m_Size", 0)
                            else len(getattr(a, "m_AudioData", None) or b""))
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
                    }
                    samples = a.samples  # dict name -> WAV bytes (RIFF container)
                    if not samples:
                        rec["status"] = "no-samples"
                        aud_records.append(rec)
                        aud_ok += 1
                        continue
                    wav_raw = next(iter(samples.values()))
                    wav_raw = bytes(wav_raw)
                    # validate RIFF header then pass through as-is (already PCM WAV)
                    assert wav_raw[:4] == b"RIFF" and wav_raw[8:12] == b"WAVE", \
                        f"unexpected sample container: {wav_raw[:16]!r}"
                    os.makedirs(os.path.dirname(dest), exist_ok=True)
                    with open(dest, "wb") as w:
                        w.write(wav_raw)
                    rec["status"] = "ok"
                    rec["wav_bytes"] = os.path.getsize(dest)
                    aud_records.append(rec)
                    aud_ok += 1
                except Exception as e:
                    aud_fail += 1
                    log["failures"].append({"class": "AudioClip", "source": src,
                                            "path_id": o.path_id, "error": repr(e)[:300]})
            del aenv
        log["files"][src] = {"textures_seen": n_tex, "audio_seen": n_aud,
                             "secs": round(time.time() - f0, 1)}
        print(f"[{src}] tex seen={n_tex} aud seen={n_aud} "
              f"({round(time.time() - f0, 1)}s)", flush=True)

    # ---- auxiliary: materials / textassets / fonts from resources.assets ----
    print("== auxiliary records ==", flush=True)
    env = load_env(DATA + "resources.assets")
    mats = []
    for o in env.objects:
        if o.type.name != "Material":
            continue
        try:
            m = o.read()
            sh = getattr(m, "m_Shader", None)
            mats.append({"path_id": o.path_id, "name": getattr(m, "m_Name", ""),
                         "shader_path_id": getattr(sh, "m_PathID", None) if sh else None,
                         "shader_file": getattr(sh, "m_FileID", None) if sh else None})
        except Exception as e:
            log["failures"].append({"class": "Material", "path_id": o.path_id,
                                    "error": repr(e)[:200]})
    json.dump(mats, open(f"{out}/meta/materials.json", "w"), indent=1)
    print(f"materials: {len(mats)}", flush=True)

    os.makedirs(f"{out}/meta/textassets", exist_ok=True)
    n_ta = 0
    for o in env.objects:
        if o.type.name != "TextAsset":
            continue
        try:
            t = o.read()
            blob = getattr(t, "m_Script", b"") or b""
            if isinstance(blob, str):
                blob = blob.encode()
            fn = sanitize(t.m_Name or f"textasset_{o.path_id}") + ".bytes"
            open(f"{out}/meta/textassets/{fn}", "wb").write(bytes(blob))
            n_ta += 1
        except Exception as e:
            log["failures"].append({"class": "TextAsset", "path_id": o.path_id,
                                    "error": repr(e)[:200]})
    print(f"textassets: {n_ta}", flush=True)

    os.makedirs(f"{out}/meta/fonts", exist_ok=True)
    n_f = 0
    for o in env.objects:
        if o.type.name != "Font":
            continue
        try:
            f = o.read()
            fd = getattr(f, "m_FontData", None)
            if fd:
                fn = sanitize(f.m_Name or f"font_{o.path_id}") + ".ttf"
                open(f"{out}/meta/fonts/{fn}", "wb").write(bytes(fd))
                n_f += 1
        except Exception as e:
            log["failures"].append({"class": "Font", "path_id": o.path_id,
                                    "error": repr(e)[:200]})
    print(f"fonts with embedded TTF: {n_f}", flush=True)

    json.dump(tex_records, open(f"{out}/meta/textures.json", "w"))
    json.dump(aud_records, open(f"{out}/meta/audio.json", "w"))
    json.dump(dlc_containers, open(f"{out}/meta/dlc_containers.json", "w"), indent=1)
    json.dump(readable_true, open(f"{out}/meta/readable_true.json", "w"), indent=1)
    log.update({
        "textures_ok": tex_ok, "textures_fail": tex_fail,
        "audio_ok": aud_ok, "audio_fail": aud_fail,
        "expected": {"textures": EXPECTED_TEX, "audio": EXPECTED_AUD},
        "match": (tex_ok + tex_fail) == EXPECTED_TEX and (aud_ok + aud_fail) == EXPECTED_AUD,
        "materials": len(mats), "textassets": n_ta, "fonts_embedded": n_f,
        "readable_true_count": len(readable_true),
        "total_secs": round(time.time() - t0, 1),
    })
    json.dump(log, open(f"{out}/meta/extract_log.json", "w"), indent=1)
    print(f"DONE tex ok={tex_ok} fail={tex_fail} | aud ok={aud_ok} fail={aud_fail} | "
          f"counts_match_expected={log['match']} | {log['total_secs']}s", flush=True)


if __name__ == "__main__":
    main()
