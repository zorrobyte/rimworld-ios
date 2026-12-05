using System;
using System.Reflection;
using UnityEngine;

#if UNITY_EDITOR || !RW_AUTOTEST
namespace RWBootstrap
{
    public class Bench : MonoBehaviour { }
}
#else
namespace RWBootstrap
{
    // Stress benchmark, runs only when Documents/bench.flag exists (content = colonists to spawn,
    // default 50). Phases (40 s each, first 5 s discarded as settle): baseline 1x, spawn crowd, 1x/2x/3x, 3x zoomed out.
    // Logs "[BENCH] phase fps tps worstFrameMs mem pawns" per phase, then "[BENCH] DONE".
    public class Bench : MonoBehaviour
    {
        const float PhaseSec = 40f, SettleSec = 5f;

        static void Log(string s)
        {
            try { BootLog.Write("[BENCH] " + s); } catch { }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Spawn()
        {
            if (!System.IO.File.Exists(System.IO.Path.Combine(Application.persistentDataPath, "bench.flag"))) return;
            var go = new GameObject("Bench");
            DontDestroyOnLoad(go);
            go.AddComponent<Bench>();
        }

        static readonly string[] Phases = { "baseline-1x", "crowd-1x", "crowd-2x", "crowd-3x", "crowd-3x-zoomout" };

        int phase = -1;
        float phaseStart, mapSeenAt = -1f;
        int frames, tickStart;
        float worst;
        bool measuring;

        int crowd = 50;

        void Awake()
        {
            // Flag file content = colonists to spawn (default 50).
            try
            {
                int n;
                if (int.TryParse(System.IO.File.ReadAllText(System.IO.Path.Combine(Application.persistentDataPath, "bench.flag")).Trim(), out n) && n > 1) crowd = n;
            }
            catch { }
            Log("armed (bench.flag present) crowd=" + crowd);
        }

        void Update()
        {
            try { Step(); } catch (Exception e) { Log("EXC " + e.GetType().Name + " " + e.Message + "\n" + e.StackTrace); enabled = false; }
        }

        void Step()
        {
            if (phase >= Phases.Length) return;
            if (Verse.Current.ProgramState != Verse.ProgramState.Playing || Verse.Find.CurrentMap == null) return;
            float now = Time.realtimeSinceStartup;
            if (mapSeenAt < 0) { mapSeenAt = now; return; }
            if (phase < 0)
            {
                if (now - mapSeenAt < 15f) return; // let the intro/unpause settle
                StartPhase(0, now);
                return;
            }
            if (!measuring)
            {
                if (now - phaseStart < SettleSec) return;
                measuring = true; frames = 0; worst = 0f;
                tickStart = Verse.Find.TickManager.TicksGame;
                phaseStart = now;
                return;
            }
            frames++;
            worst = Mathf.Max(worst, Time.unscaledDeltaTime);
            float dt = now - phaseStart;
            if (dt < PhaseSec - SettleSec) return;
            var map = Verse.Find.CurrentMap;
            Log(Phases[phase] + " fps=" + (frames / dt).ToString("F1")
                + " tps=" + ((Verse.Find.TickManager.TicksGame - tickStart) / dt).ToString("F0")
                + " worstFrameMs=" + (worst * 1000f).ToString("F0")
                + " speed=" + Verse.Find.TickManager.CurTimeSpeed
                + " pawns=" + map.mapPawns.AllPawnsSpawnedCount + " colonists=" + map.mapPawns.FreeColonistsSpawnedCount
                + " mem=" + (GC.GetTotalMemory(false) >> 20) + "MB");
            StartPhase(phase + 1, now);
        }

        void StartPhase(int p, float now)
        {
            phase = p; phaseStart = now; measuring = false;
            if (p >= Phases.Length)
            {
                // One-shot: remove the flag so the next launch plays normally.
                try { System.IO.File.Delete(System.IO.Path.Combine(Application.persistentDataPath, "bench.flag")); } catch { }
                Log("DONE (bench.flag removed)");
                return;
            }
            var tm = Verse.Find.TickManager;
            switch (Phases[p])
            {
                case "baseline-1x": tm.CurTimeSpeed = Verse.TimeSpeed.Normal; break;
                case "crowd-1x": SpawnColonists(crowd); tm.CurTimeSpeed = Verse.TimeSpeed.Normal; break;
                case "crowd-2x": tm.CurTimeSpeed = Verse.TimeSpeed.Fast; break;
                case "crowd-3x": tm.CurTimeSpeed = Verse.TimeSpeed.Superfast; break;
                case "crowd-3x-zoomout": ZoomOut(); tm.CurTimeSpeed = Verse.TimeSpeed.Superfast; break;
            }
            Log("phase " + Phases[p] + " start");
        }

        static void SpawnColonists(int n)
        {
            var map = Verse.Find.CurrentMap;
            var center = map.Center;
            var cols = map.mapPawns.FreeColonistsSpawned;
            if (cols.Count > 0) center = cols[0].Position;
            int ok = 0;
            float t = Time.realtimeSinceStartup;
            for (int i = 0; i < n; i++)
            {
                try
                {
                    var pawn = Verse.PawnGenerator.GeneratePawn(RimWorld.PawnKindDefOf.Colonist, RimWorld.Faction.OfPlayer);
                    var cell = Verse.CellFinder.RandomClosewalkCellNear(center, map, 12);
                    Verse.GenSpawn.Spawn(pawn, cell, map);
                    ok++;
                }
                catch (Exception e) { Log("spawn EXC " + e.GetType().Name + " " + e.Message); }
            }
            Log("spawned " + ok + "/" + n + " colonists in " + ((Time.realtimeSinceStartup - t) * 1000f).ToString("F0") + "ms");
        }

        static void ZoomOut()
        {
            var cam = Verse.Find.CameraDriver;
            var f = typeof(Verse.CameraDriver).GetField("desiredSize", BindingFlags.Instance | BindingFlags.NonPublic);
            if (f != null) f.SetValue(cam, cam.config.sizeRange.max);
            Log("zoom target=" + cam.config.sizeRange.max);
        }
    }
}
#endif
