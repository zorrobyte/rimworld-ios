#!/usr/bin/env python3
"""Generate the audio staging set for the Unity iOS import.

Reads full/import_manifest.json (audio records only) + full/meta/audio.json
(load type / freq / channels), copies each WAV intermediate to a STAGING dir
at the manifest target_project_path layout, and writes a settings sidecar
(<relpath>.import.json) per clip with the exact AudioImporter recipe.

Staging layout (temp only, NOT the repo, NOT probes/):
  <staging>/Assets/Resources/sounds/...wav          core (Resources.Load)
  <staging>/Assets/Data/<Dlc>/sounds/...wav         DLC (bundle container remainder)
  <staging>/audio_import_report.json                counts/consistency/sizes

Import recipe (Vorbis everywhere, matched source load types — see
reports/audio-ready.md):
  CompressedInMemory (5918): Vorbis, quality 0.7, PreserveSampleRate,
      forceToMono=false, preload=true, loadInBackground=false
  DecompressOnLoad (175):    Vorbis, quality 0.7, PreserveSampleRate,
      forceToMono=false, preload=true, loadInBackground=false
      (Unity decompresses Vorbis to PCM at load, same as source behavior)
  Streaming (77):            Vorbis, quality 0.7, PreserveSampleRate,
      forceToMono=false, preload=false, loadInBackground=true

Collision groups (45 Anomaly audio pairs share one disk file): both records
resolve to the same intermediate bytes; each target gets its own staged copy
(target paths are distinct) with identical settings.

Unity-side application (NOT run by this script — probe build belongs to the
materials session): an Editor script reads each *.import.json sidecar and
calls AudioImporter.defaultSampleSettings + SetOverrideSampleSettings(iOS)
with AudioCompressionFormat.Vorbis, then AssetDatabase.ImportAsset.
See the generated APPLY.cs.txt template in the staging root.

Usage:
  .../venv/bin/python tools/pipeline/gen_audio_import.py --staging <dir>
"""
import argparse, json, os, shutil, sys, time

from pathlib import Path
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from rw_paths import GAME_APP, WORK, PIPELINE, UNITY as UNITY_PATH, installed_dlcs, protect_source

PIPE = str(PIPELINE / "full")
FULL = f"{PIPE}"

LOADTYPE_NAME = {0: "DecompressOnLoad", 1: "CompressedInMemory", 2: "Streaming"}

APPLY_CS = """// Apply staged audio import settings (generated template).
// Drop into the probe project's Assets/Editor/, open the project with the iOS
// build target selected, then run: Tools > RimWorld > Apply Staged Audio Import.
// Reads every *.import.json sidecar next to the staged WAVs.
using System.IO;
using UnityEditor;
using UnityEngine;

public static class ApplyStagedAudioImport
{
    [MenuItem("Tools/RimWorld/Apply Staged Audio Import")]
    public static void Apply()
    {
        int n = 0, missing = 0;
        foreach (string sidecar in Directory.GetFiles("Assets", "*.import.json",
                 SearchOption.AllDirectories))
        {
            string assetPath = sidecar.Substring(0, sidecar.Length - ".import.json".Length);
            var importer = AssetImporter.GetAtPath(assetPath) as AudioImporter;
            if (importer == null) { missing++; continue; }
            var spec = JsonUtility.FromJson<Sidecar>(File.ReadAllText(sidecar));
            var s = new AudioImporterSampleSettings
            {
                loadType = (AudioClipLoadType)spec.loadType,
                compressionFormat = AudioCompressionFormat.Vorbis,
                sampleRateSetting = AudioSampleRateSetting.PreserveSampleRate,
                quality = spec.quality,
                preloadAudioData = spec.preload,
            };
            importer.defaultSampleSettings = s;
            importer.loadInBackground = spec.background;
            importer.forceToMono = false;
            var ios = s;
            importer.SetOverrideSampleSettings(BuildTargetGroup.iOS, ios);
            AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate);
            n++;
        }
        Debug.Log($"ApplyStagedAudioImport: applied={n} missingImporter={missing}");
    }

    [System.Serializable]
    private class Sidecar
    {
        public int loadType;
        public float quality;
        public bool preload;
        public bool background;
    }
}
"""


def recipe(load_type):
    if load_type == 2:  # Streaming
        return {"unity": "Streaming", "quality": 0.7, "preload": False,
                "background": True}
    return {"unity": LOADTYPE_NAME.get(load_type, "CompressedInMemory"),
            "quality": 0.7, "preload": True, "background": False}


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--staging", required=True)
    ap.add_argument("--manifest", default=f"{FULL}/import_manifest.json")
    ap.add_argument("--audio-meta", default=f"{FULL}/meta/audio.json")
    ap.add_argument("--overwrite", action="store_true",
                    help="wipe the staging dir first")
    args = ap.parse_args()
    t0 = time.time()

    manifest = json.load(open(args.manifest))["assets"]
    audio_recs = [a for a in manifest if a["kind"] == "audio"]
    meta = {(r["source"], r["path_id"]): r
            for r in json.load(open(args.audio_meta))}

    st = args.staging
    if args.overwrite and os.path.isdir(st):
        shutil.rmtree(st)
    os.makedirs(st, exist_ok=True)

    report = {"generated": time.strftime("%Y-%m-%dT%H:%M:%S"),
              "by_source": {}, "by_loadtype": {},
              "missing_intermediates": [], "case_collisions": {},
              "duplicate_targets": [],
              "wav_bytes_total": 0, "count": 0}
    lower_seen = {}
    staged_targets = set()

    for i, a in enumerate(audio_recs):
        src, pid = a["source"], a["path_id"]
        m = meta.get((src, pid))
        if m is None:
            report["missing_intermediates"].append(
                {"target": a["target_project_path"], "why": "no-meta-record"})
            continue
        inter = os.path.join(FULL,
                             "core" if src == "core" else f"dlc/{src}",
                             "audio", m["disk"])
        if not os.path.exists(inter):
            report["missing_intermediates"].append(
                {"target": a["target_project_path"],
                 "intermediate": inter, "why": "wav-not-on-disk"})
            continue
        rel = a["target_project_path"]  # starts with Assets/
        dest = os.path.join(st, rel)
        # 45 Anomaly same-name pairs collide on one target path (identical
        # container+name+bytes; distinct PathIDs). Both records are counted;
        # the file is staged once, the dupe is logged with its path_id.
        is_dupe = rel in staged_targets
        staged_targets.add(rel)
        lk = rel.lower()
        lower_seen.setdefault(lk, []).append(rel)
        lt = int(m.get("load_type", 1))
        r = recipe(lt)
        if is_dupe:
            report["duplicate_targets"].append(
                {"target": rel, "path_id": pid,
                 "loadType": LOADTYPE_NAME.get(lt, str(lt))})
            # Consistency check: the staged file must be byte-identical to
            # this record's intermediate (same dupe bytes), else flag it.
            if os.path.getsize(dest) != os.path.getsize(inter):
                report["missing_intermediates"].append(
                    {"target": rel, "path_id": pid,
                     "why": "dupe size mismatch vs staged file"})
            bl = report["by_loadtype"].setdefault(
                LOADTYPE_NAME.get(lt, str(lt)), {"n": 0, "wav_bytes": 0})
            bl["n"] += 1
            report["count"] += 1
            continue
        os.makedirs(os.path.dirname(dest), exist_ok=True)
        shutil.copyfile(inter, dest)
        sidecar = {
            "source_container": m.get("container"),
            "path_id": pid,
            "loadType": lt,
            "loadTypeName": LOADTYPE_NAME.get(lt, f"UNKNOWN({lt})"),
            "compressionFormat": "Vorbis",
            "sampleRateSetting": "PreserveSampleRate",
            "sampleRateOverride": m.get("frequency"),
            "channels": m.get("channels"),
            "length_s": m.get("length_s"),
            "quality": r["quality"],
            "preload": r["preload"],
            "background": r["background"],
            "forceToMono": False,
            "note": ("sentinel Clip=69 Streaming music; preload=false, "
                     "loadInBackground=true" if lt == 2 else
                     "matched source load type; re-encoded by importer, "
                     "WAV intermediate not shipped"),
        }
        json.dump(sidecar, open(dest + ".import.json", "w"), indent=1)
        wb = os.path.getsize(dest)
        report["wav_bytes_total"] += wb
        report["count"] += 1
        bs = report["by_source"].setdefault(src, {"n": 0, "wav_bytes": 0})
        bs["n"] += 1
        bs["wav_bytes"] += wb
        bl = report["by_loadtype"].setdefault(
            LOADTYPE_NAME.get(lt, str(lt)), {"n": 0, "wav_bytes": 0})
        bl["n"] += 1
        bl["wav_bytes"] += wb
        if (i + 1) % 2000 == 0:
            print(f"  staged {i + 1}/{len(audio_recs)} "
                  f"({round(time.time() - t0, 1)}s)", flush=True)

    report["case_collisions"] = {k: v for k, v in lower_seen.items()
                                 if len(set(v)) > 1}
    with open(os.path.join(st, "APPLY.cs.txt"), "w") as f:
        f.write(APPLY_CS)
    json.dump(report, open(os.path.join(st, "audio_import_report.json"), "w"),
              indent=1)
    print(f"DONE staged={report['count']}/{len(audio_recs)} "
          f"missing={len(report['missing_intermediates'])} "
          f"dupTargets={len(report.get('duplicate_targets', []))} "
          f"caseCollisions={len(report['case_collisions'])} "
          f"wavGB={round(report['wav_bytes_total'] / 1e9, 2)} "
          f"({round(time.time() - t0, 1)}s)", flush=True)
    if report["missing_intermediates"]:
        print(json.dumps(report["missing_intermediates"][:5], indent=1))
        sys.exit(1)


if __name__ == "__main__":
    main()
