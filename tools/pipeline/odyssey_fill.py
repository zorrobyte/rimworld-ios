#!/usr/bin/env python3
"""Fill ONLY missing Odyssey intermediates into rw-pipeline/full/.

Same layout/naming as extract.py (sanitize(), stem-match, dlc/Odyssey/...).
Skip-if-present: safe to re-run. Read-only wrt the game bundle.

Usage (venv with UnityPy):
  .../rw-assets/venv/bin/python tools/pipeline/odyssey_fill.py [--out P]
Exits nonzero if any failures.
"""
import UnityPy
import argparse, json, os, sys, time

from pathlib import Path
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from rw_paths import GAME_APP, WORK, PIPELINE, UNITY as UNITY_PATH, installed_dlcs, protect_source

APP = str(GAME_APP)
SRC = "Odyssey"
BUNDLE = f"{APP}/Data/{SRC}/AssetBundles/resources_{SRC.lower()}"
DEFAULT_OUT = str(PIPELINE / "full")


def sanitize(rel):
    parts = []
    for p in rel.replace("\\", "/").split("/"):
        p = "".join(c if (c.isalnum() or c in "._- ") else "_" for c in p).strip()
        parts.append(p or "_")
    return "/".join(parts)


def read_dlc_container(bundle_path):
    env = UnityPy.load(bundle_path)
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


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", default=DEFAULT_OUT)
    ap.add_argument("--skip-textures", action="store_true")
    ap.add_argument("--skip-audio", action="store_true")
    args = ap.parse_args()
    P = str(protect_source(args.out))

    containers = sorted(read_dlc_container(BUNDLE))
    print(f"container entries: {len(containers)}", flush=True)

    def match(name):
        for c in containers:
            if c.rsplit("/", 1)[-1].rsplit(".", 1)[0].lower() == name.lower():
                return c
        return f"assets/data/{SRC.lower()}/unmapped/{name}"

    t0 = time.time()
    fails = []

    if not args.skip_textures:
        tenv = UnityPy.load(BUNDLE)
        tok = tskip = tfail = 0
        for o in tenv.objects:
            if o.type.name != "Texture2D":
                continue
            try:
                t = o.read()
                name = t.m_Name or f"unnamed_{o.path_id}"
                rel = match(name)
                stem = rel.rsplit(".", 1)[0] if "." in rel.rsplit("/", 1)[-1] else rel
                dest = f"{P}/dlc/{SRC}/textures/{sanitize(stem)}.png"
                if os.path.exists(dest):
                    tskip += 1
                    continue
                try:
                    img = t.image
                except Exception:
                    if "Font Texture" in name or t.m_Width == 0:
                        tskip += 1
                        continue
                    raise
                if img is None:
                    tskip += 1
                    continue
                os.makedirs(os.path.dirname(dest), exist_ok=True)
                img.save(dest)
                tok += 1
            except Exception as e:
                tfail += 1
                fails.append({"class": "Texture2D", "path_id": o.path_id,
                              "error": repr(e)[:200]})
        del tenv
        print(f"TEX done new={tok} skipped={tskip} fail={tfail} "
              f"({round(time.time() - t0, 1)}s)", flush=True)
    else:
        tok = tskip = tfail = 0

    if not args.skip_audio:
        aenv = UnityPy.load(BUNDLE)
        aok = askip = afail = 0
        n = 0
        for o in aenv.objects:
            if o.type.name != "AudioClip":
                continue
            n += 1
            try:
                a = o.read()
                name = a.m_Name or f"unnamed_{o.path_id}"
                rel = match(name)
                stem = rel.rsplit(".", 1)[0] if "." in rel.rsplit("/", 1)[-1] else rel
                dest = f"{P}/dlc/{SRC}/audio/{sanitize(stem)}.wav"
                if os.path.exists(dest):
                    askip += 1
                    continue
                samples = a.samples
                if not samples:
                    askip += 1
                    continue
                wav_raw = bytes(next(iter(samples.values())))
                assert wav_raw[:4] == b"RIFF" and wav_raw[8:12] == b"WAVE", \
                    f"bad container {wav_raw[:16]!r}"
                os.makedirs(os.path.dirname(dest), exist_ok=True)
                with open(dest, "wb") as w:
                    w.write(wav_raw)
                aok += 1
            except Exception as e:
                afail += 1
                fails.append({"class": "AudioClip", "path_id": o.path_id,
                              "error": repr(e)[:200]})
            if n % 200 == 0:
                print(f"  aud {n}/885 new={aok} skipped={askip} fail={afail} "
                      f"({round(time.time() - t0, 1)}s)", flush=True)
        del aenv
        print(f"AUD done new={aok} skipped={askip} fail={afail} "
              f"({round(time.time() - t0, 1)}s)", flush=True)
    else:
        aok = askip = afail = 0

    json.dump(fails, open(f"{P}/meta/odyssey_fill_failures.json", "w"), indent=1)
    print("ALL DONE", flush=True)
    if tfail + afail:
        sys.exit(1)


if __name__ == "__main__":
    main()
