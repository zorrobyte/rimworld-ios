"""Local paths shared by the owned-game import tools; no account data is read."""
from pathlib import Path
import os

REPO = Path(__file__).resolve().parents[1]
WORK = Path(os.path.expandvars(os.environ.get("RW_WORK", str(Path.home() / "work/scratch/rimworld-ios")))).expanduser().resolve()
GAME_APP = Path(os.path.expandvars(os.environ.get("GAME_APP", str(REPO / "RimWorldMac-nosteam.app")))).expanduser().resolve()
GAME_DATA = GAME_APP / "Contents/Resources/Data"
PIPELINE = WORK / "rw-pipeline"
UNITY = Path(os.environ.get("UNITY", "/Applications/Unity/Hub/Editor/2022.3.35f1/Unity.app/Contents/MacOS/Unity")).expanduser()
DLC_ORDER = ("Royalty", "Ideology", "Biotech", "Anomaly", "Odyssey")


def installed_dlcs(app=GAME_APP):
    """Import only expansion asset bundles present in this owned installation."""
    return [name for name in DLC_ORDER
            if (Path(app) / "Data" / name / "AssetBundles" / ("resources_" + name.lower())).is_file()]


def protect_source(output, app=GAME_APP):
    """Never let an import tool place generated content inside the original game."""
    target, source = Path(output).expanduser().resolve(), Path(app).resolve()
    if target == source or source in target.parents:
        raise ValueError("Generated output must be outside the original game: " + str(target))
    return target
