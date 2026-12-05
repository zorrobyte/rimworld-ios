using System;
using System.IO;
using UnityEngine;

#if RW_AUTOTEST
namespace RWBootstrap
{
    // Probe-side diagnostics for the materials gap. Self-attaching (no launcher edit):
    // - SubsystemRegistration: keeps bootstrap.log pullable (devicectl copy dies past ~30 MB)
    //   by deleting it when it is already large at process start.
    // - BeforeSceneLoad: spawns the probe, which loads every Resources/Materials/*.mat and
    //   logs shader name + isSupported so unresolved/unsupported shaders show up in the log.
    public class MatFixProbe : MonoBehaviour
    {
        static void Log(string s)
        {
            try { BootLog.Write("[MATFIX] " + s); } catch { }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void TrimLog()
        {
            try
            {
                var p = Path.Combine(Application.persistentDataPath, "bootstrap.log");
                if (File.Exists(p) && new FileInfo(p).Length > 4 * 1024 * 1024) File.Delete(p);
            }
            catch { }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Spawn()
        {
            var go = new GameObject("MatFixProbe");
            DontDestroyOnLoad(go);
            go.AddComponent<MatFixProbe>();
        }

        static string[] probePaths = new string[]
        {
            "Materials/Misc/IndoorMaskGravship",
            "Materials/Misc/IndoorMaskTerrainCurtain",
            "Materials/Misc/GravshipMaskTerrainCurtain",
            "Materials/Misc/ShadowMask",
            "Materials/Lighting/LightOverlay",
            "Materials/World/WorldTerrain",
        };

        void Awake()
        {
            int ok = 0, nul = 0;
            foreach (var p in probePaths)
            {
                try
                {
                    var mat = Resources.Load(p, typeof(Material)) as Material;
                    if (mat == null) { nul++; Log("probe: Load(" + p + ") = NULL"); }
                    else { ok++; Log("probe: Load(" + p + ") = OK shader=" + (mat.shader == null ? "null-shader" : mat.shader.name)); }
                }
                catch (Exception e) { nul++; Log("probe Load EXC " + p + ": " + e.GetType().Name); }
            }
            Log("probe: key materials OK=" + ok + " NULL=" + nul);
            try
            {
                var all = Resources.LoadAll<Material>("Materials");
                int unsupported = 0;
                foreach (var m in all)
                {
                    var sh = m.shader;
                    bool sup = sh != null && sh.isSupported;
                    if (!sup) unsupported++;
                    Log("mat " + m.name + " shader=" + (sh == null ? "NULL" : sh.name) + " supported=" + sup);
                }
                Log("probe: LoadAll<Material> = " + all.Length + " unsupported=" + unsupported);
                var shs = Resources.LoadAll<Shader>("Materials");
                Log("probe: LoadAll<Shader> = " + shs.Length);
            }
            catch (Exception e) { Log("probe LoadAll EXC " + e); }
        }
    }
}
#endif
