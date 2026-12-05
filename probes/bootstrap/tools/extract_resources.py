import UnityPy, os, sys
from pathlib import Path
sys.path.insert(0, str(Path(__file__).resolve().parents[3] / 'tools'))
from rw_paths import GAME_APP, REPO, protect_source
D=str(GAME_APP / 'Contents/Resources/Data')
R=str(protect_source(REPO / 'probes/bootstrap/Assets/Resources')) + '/'
M={3782:"Text/Names/First_Female",3773:"Text/Names/First_Male",3772:"Text/Names/Last",3774:"Text/Names/Nick_Female",3781:"Text/Names/Nick_Male",3779:"Text/Names/Nick_Unisex",
3771:"Backstories/Solid/PlayerCreated/backstories",3780:"Backstories/Solid/PlayerCreated/names",3777:"Backstories/Solid/Rare",3784:"Backstories/Solid/Requested"}
env=UnityPy.load(D+"/resources.assets")
for o in env.objects:
    if o.type.name=="TextAsset" and o.path_id in M:
        d=o.read(); p=R+M[o.path_id]+".txt"
        os.makedirs(os.path.dirname(p),exist_ok=True)
        s=d.m_Script
        b=s.encode("utf-8","surrogateescape") if isinstance(s,str) else bytes(s)
        open(p,"wb").write(b); print(p,len(b))
    if o.type.name=="Font":
        d=o.read(); print("font",d.m_Name,len(d.m_FontData) if d.m_FontData else 0, o.path_id)
        if d.m_FontData and d.m_Name in("Calibri_tiny","Arial_tiny"):
            os.makedirs(R+"Fonts",exist_ok=True); open(R+"Fonts/"+d.m_Name+".ttf","wb").write(bytes(d.m_FontData))
