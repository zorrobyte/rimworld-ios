#!/usr/bin/env python3
"""Check exact-case resource paths against staged mobile Defs."""
from pathlib import Path
import xml.etree.ElementTree as ET
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from rw_paths import REPO
from stage_game_data import BOAR_DEFS, BOAR_FOLDERS

COLLECTIONS = {"Graphic_Random", "Graphic_Cluster", "Graphic_Indexed", "Graphic_Flicker"}
EFFECT_TEXTURES = (
    "Things/Mote/AirPuff", "Things/Gas/GasCloudThickA", "Things/Gas/DeadlifeDust",
    "Other/Ripples", "Other/FogOfWar", "Other/FogOfWarDetail",
)


def verify(project):
    assets = project / "Assets"
    bundled = assets / "StreamingAssets/RimWorldData"
    textures = assets / "Resources/Textures"
    images = {p.relative_to(textures).with_suffix("").as_posix() for p in textures.rglob("*.png")}
    folders = {p.rsplit("/", 1)[0] for p in images if "/" in p and not p.endswith("_m")}
    missing = (set(EFFECT_TEXTURES) | {"UI/Memes/TreeConnection"}) - images
    requests = set()
    for doc in (bundled / "Data").glob("*/Defs/**/Plants*.xml"):
        for definition in ET.parse(doc).getroot().findall("ThingDef"):
            kind = definition.findtext("graphicData/graphicClass")
            base = definition.findtext("graphicData/texPath")
            if base:
                requests.add((kind, base))
            for phase in definition.findall("plant/*"):
                if phase.tag.endswith("GraphicPath") and phase.text:
                    requests.add((kind, phase.text))
    if not requests:
        raise ValueError("No staged plant definitions found")
    for kind, name in requests:
        if name not in folders and (kind in COLLECTIONS or name not in images):
            missing.add(name)

    sound_root = assets / "Resources/Sounds"
    sound_dirs = {p.parent.relative_to(sound_root).as_posix() for p in sound_root.rglob("*.wav")}
    boar_requests = {n.text for n in ET.parse(bundled / BOAR_DEFS).iter("clipFolderPath")}
    for folder in BOAR_FOLDERS:
        path = f"Pawn/Animal/Wild_Boar/{folder}"
        if path not in boar_requests or path not in sound_dirs or path.replace("Wild_Boar", "Wild_boar") in boar_requests:
            missing.add(path)

    if missing:
        raise ValueError("Missing or incorrectly cased resources:\n" + "\n".join(sorted(missing)))
    print(f"MOBILE RESOURCES: {len(requests)} explicit plant graphics, TreeConnection, "
          f"{len(EFFECT_TEXTURES)} effect textures and {len(BOAR_FOLDERS)} boar sound folders pass")


if __name__ == "__main__":
    verify(REPO / "probes/bootstrap")
