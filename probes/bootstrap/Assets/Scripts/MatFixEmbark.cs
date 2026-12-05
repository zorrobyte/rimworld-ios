using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

#if UNITY_EDITOR || !RW_AUTOTEST
namespace RWBootstrap
{
    public class MatFixEmbark : MonoBehaviour { }
}
#else
namespace RWBootstrap
{
    // Embark closer (materials-push). TapDriver drives menu -> world-gen -> starting site, but
    // DiagMenu's F2 poll auto-dismisses the "near polluted tiles" confirm box and nothing drives
    // the ideo-preset / pawns pages when that path is taken. This component:
    //  - accepts non-Steam Dialog_MessageBox confirms the frame they appear (runs before DiagMenu's poll),
    //  - drives Page_ChooseIdeoPreset / Page_ConfigureStartingPawns once they have been open >= 6 s
    //    (TapDriver gets first shot at 2 s ticks),
    //  - once a home map exists, logs map/colonist state and attempts a save.
    [DefaultExecutionOrder(-1000)]
    public class MatFixEmbark : MonoBehaviour
    {
        static void Log(string s)
        {
            try { BootLog.Write("[EMBARK] " + s); } catch { }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Spawn()
        {
            var go = new GameObject("MatFixEmbark");
            DontDestroyOnLoad(go);
            go.AddComponent<MatFixEmbark>();
        }

        float nextTick;
        float t0;
        readonly Dictionary<int, float> firstSeen = new Dictionary<int, float>();
        readonly Dictionary<int, float> lastAct = new Dictionary<int, float>();
        bool mapLogged;
        float mapSeenAt = -1f;
        int mapReports;
        bool saved;

        void Awake()
        {
            t0 = Time.realtimeSinceStartup;
            saveName = "rw-qa-" + Application.buildGUID;
            markerPath = System.IO.Path.Combine(Application.persistentDataPath, "rw-qa-roundtrip.ok");
            // An existing save is not proof that loading it succeeded. Retest each build.
            gateDoneBefore = System.IO.File.Exists(markerPath) && System.IO.File.ReadAllText(markerPath) == Application.buildGUID;
            Log("MatFixEmbark.Awake gateDoneBefore=" + gateDoneBefore);
        }

        bool gateDoneBefore;

        static bool Invoke(object o, string method, out object result)
        {
            result = null;
            try
            {
                var m = o.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (m == null) { Log(o.GetType().Name + "." + method + " not found"); return false; }
                result = m.Invoke(o, null);
                return true;
            }
            catch (TargetInvocationException tie)
            {
                var e = tie.InnerException ?? tie;
                Log(o.GetType().Name + "." + method + " THREW " + e.GetType().Name + " " + e.Message + "\n" + e.StackTrace);
                return false;
            }
            catch (Exception e) { Log(o.GetType().Name + "." + method + " EXC " + e.GetType().Name + " " + e.Message); return false; }
        }

        static Verse.Window FindByTypeName(string name)
        {
            var ws = Verse.Find.WindowStack;
            if (ws == null) return null;
            for (int i = 0; i < ws.Count; i++)
            {
                var w = ws[i];
                if (w != null && w.GetType().Name == name) return w;
            }
            return null;
        }

        static string MsgText(Verse.Window box)
        {
            try
            {
                var f = box.GetType().GetField("text", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                object v = f == null ? null : f.GetValue(box);
                return v == null ? "" : v.ToString();
            }
            catch { return ""; }
        }

        void Update()
        {
            try { PerFrame(); } catch (Exception e) { Log("EXC PerFrame " + e.GetType().Name + " " + e.Message); }
            if (Time.realtimeSinceStartup < nextTick) return;
            nextTick = Time.realtimeSinceStartup + 2f;
            try { Tick(); } catch (Exception e) { Log("EXC Tick " + e.GetType().Name + " " + e.Message + "\n" + e.StackTrace); }
        }

        void PerFrame()
        {
            if (!Verse.PlayDataLoader.Loaded) return;
            var ws = Verse.Find.WindowStack;
            if (ws == null || !ws.IsOpen(typeof(Verse.Dialog_MessageBox))) return;
            for (int i = 0; i < ws.Count; i++)
            {
                var w = ws[i];
                if (w == null || w.GetType() != typeof(Verse.Dialog_MessageBox)) continue;
                string txt = MsgText(w);
                if (txt.IndexOf("Steam", StringComparison.OrdinalIgnoreCase) >= 0) return;
                Log("accepting Dialog_MessageBox text='" + (txt.Length > 160 ? txt.Substring(0, 160) : txt) + "'");
                object r;
                Invoke(w, "OnAcceptKeyPressed", out r);
                return;
            }
        }

        void Drive(Verse.Window pg, string label)
        {
            int id = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(pg);
            float now = Time.realtimeSinceStartup;
            if (!firstSeen.ContainsKey(id)) { firstSeen[id] = now; Log(label + " page seen"); return; }
            if (now - firstSeen[id] < 6f) return;
            if (lastAct.ContainsKey(id) && now - lastAct[id] < 12f) return;
            if (Verse.LongEventHandler.AnyEventNowOrWaiting) return;
            lastAct[id] = now;
            object r;
            if (!Invoke(pg, "CanDoNext", out r)) return;
            Log(label + " CanDoNext=" + r);
            if (r is bool && !(bool)r) return;
            Invoke(pg, "DoNext", out r);
            Log(label + " DoNext invoked");
        }

        void Tick()
        {
            if (!Verse.PlayDataLoader.Loaded) return;
            var ideo = FindByTypeName("Page_ChooseIdeoPreset");
            if (ideo != null) Drive(ideo, "ideo");
            var pawns = FindByTypeName("Page_ConfigureStartingPawns");
            if (pawns != null) Drive(pawns, "pawns");

            Heartbeat();
            SampleAudio();

            Verse.Map map = null;
            try { map = Verse.Find.AnyPlayerHomeMap; } catch { }
            if (map == null) return;
            if (Verse.LongEventHandler.AnyEventNowOrWaiting || Verse.Current.ProgramState != Verse.ProgramState.Playing) return;
            float now = Time.realtimeSinceStartup;
            if (mapSeenAt < 0) { mapSeenAt = now; Log("HOME MAP EXISTS at +" + (now - t0).ToString("F1") + "s"); }
            PerfReport(now);
            if (mapReports < 12)
            {
                mapReports++;
                ReportMap(map);
            }
            // Boot gate: dismiss intro letter + unpause, save, load it back, confirm the colony returns.
            if (!unpaused && now - mapSeenAt > 3f)
            {
                unpaused = true;
                try
                {
                    var ws = Verse.Find.WindowStack;
                    for (int i = ws.Count - 1; i >= 0; i--)
                        if (ws[i] is Verse.Dialog_NodeTree) { Log("closing " + ws[i].GetType().Name); ws[i].Close(false); }
                    Verse.Find.TickManager.CurTimeSpeed = Verse.TimeSpeed.Normal;
                    Log("UNPAUSED speed=" + Verse.Find.TickManager.CurTimeSpeed);
                }
                catch (Exception e) { Log("UNPAUSE EXC " + e.GetType().Name + " " + e.Message + "\n" + e.StackTrace); }
            }
            if (!gateDoneBefore && !saved && now - mapSeenAt > 25f
                && map.mapPawns.FreeColonistsSpawnedCount > 0 && !Verse.Find.TickManager.Paused)
            {
                saved = true;
                try
                {
                    savedTick = Verse.Find.TickManager.TicksGame;
                    savedMap = map;
                    savedIdentity = MapIdentity(map);
                    Verse.GameDataSaveLoader.SaveGame(saveName);
                    var fi = new System.IO.FileInfo(Verse.GenFilePaths.FilePathForSavedGame(saveName));
                    Log("SAVE returned tick=" + savedTick + " path=" + fi.FullName + " exists=" + fi.Exists + " bytes=" + (fi.Exists ? fi.Length : 0));
                }
                catch (Exception e) { Log("SAVE EXC " + e.GetType().Name + " " + e.Message + "\n" + e.StackTrace); }
            }
            if (saved && !loadQueued && now - mapSeenAt > 35f)
            {
                loadQueued = true;
                loadAt = now;
                try
                {
                    Log("LOAD queued: GameDataSaveLoader.LoadGame(" + saveName + ")");
                    Verse.GameDataSaveLoader.LoadGame(saveName);
                }
                catch (Exception e) { Log("LOAD EXC " + e.GetType().Name + " " + e.Message + "\n" + e.StackTrace); }
            }
            // After the reload the Play scene is rebuilt and a new Map object exists.
            if (loadQueued && !roundTrip && now - loadAt > 5f && Verse.Current.ProgramState == Verse.ProgramState.Playing
                && !Verse.LongEventHandler.AnyEventNowOrWaiting && !ReferenceEquals(map, savedMap))
            {
                int t = Verse.Find.TickManager.TicksGame;
                int cols = map.mapPawns.FreeColonistsSpawnedCount;
                Log("LOADED map tick=" + t + " savedTick=" + savedTick + " spawnedColonists=" + cols);
                if (t >= savedTick && cols > 0 && MapIdentity(map) == savedIdentity)
                {
                    roundTrip = true;
                    System.IO.File.WriteAllText(markerPath, Application.buildGUID);
                    Log("BOOT GATE: SAVE/LOAD ROUND TRIP OK (new Map instance; world, map and colonist identities preserved)");
                    ReportMap(map);
                }
            }
        }

        bool unpaused, loadQueued, roundTrip;
        int savedTick = -1;
        float loadAt;
        Verse.Map savedMap;
        string savedIdentity, saveName, markerPath;

        static string MapIdentity(Verse.Map map)
        {
            return Verse.Find.World.info.seedString + ":" + map.uniqueID + ":"
                + string.Join(",", map.mapPawns.FreeColonistsSpawned.Select(pawn => pawn.GetUniqueLoadID()).OrderBy(id => id));
        }

        float perfAt = -1f;
        int perfFrame, perfTick;

        // Every 10 s on the map: real fps, target, sim ticks/s, memory.
        void PerfReport(float now)
        {
            int frame = Time.frameCount, tick = Verse.Find.TickManager.TicksGame;
            if (perfAt < 0) { perfAt = now; perfFrame = frame; perfTick = tick; return; }
            float dt = now - perfAt;
            if (dt < 10f) return;
            Log("PERF fps=" + ((frame - perfFrame) / dt).ToString("F1") + " target=" + Application.targetFrameRate
                + " refresh=" + Screen.currentResolution.refreshRateRatio.value.ToString("F0")
                + " tps=" + ((tick - perfTick) / dt).ToString("F0") + " speed=" + Verse.Find.TickManager.CurTimeSpeed
                + " mem=" + (GC.GetTotalMemory(false) >> 20) + "MB");
            perfAt = now; perfFrame = frame; perfTick = tick;
        }

        readonly float[] audioSamples = new float[1024];
        float nextAudio;
        bool audioDetected;

        // QA only: inspect the listener mix, without recording a microphone.
        void SampleAudio()
        {
            float now = Time.realtimeSinceStartup;
            if (audioDetected || now < nextAudio) return;
            nextAudio = now + 1f;
            AudioListener.GetOutputData(audioSamples, 0);
            float peak = 0f;
            double squares = 0;
            foreach (float sample in audioSamples)
            {
                peak = Mathf.Max(peak, Mathf.Abs(sample));
                squares += sample * sample;
            }
            if (peak <= 0.0001f) return;
            audioDetected = true;
            Log("AUDIO MIX NONZERO peak=" + peak.ToString("F5")
                + " rms=" + Math.Sqrt(squares / audioSamples.Length).ToString("F5")
                + " sampleRate=" + AudioSettings.outputSampleRate);
        }

        float nextBeat;

        // Every 10 s while a long event runs: event key, map-being-generated progress.
        void Heartbeat()
        {
            float now = Time.realtimeSinceStartup;
            if (now < nextBeat || !Verse.LongEventHandler.AnyEventNowOrWaiting) return;
            nextBeat = now + 10f;
            var sb = new System.Text.StringBuilder("BEAT +" + (now - t0).ToString("F0") + "s");
            try
            {
                var f = typeof(Verse.LongEventHandler).GetField("currentEvent", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                object ev = f == null ? null : f.GetValue(null);
                if (ev != null)
                    foreach (var n in new[] { "eventTextKey", "eventText", "doAsynchronously", "eventThread" })
                    {
                        var ff = ev.GetType().GetField(n, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                        object v = ff == null ? null : ff.GetValue(ev);
                        var th = v as System.Threading.Thread;
                        sb.Append(" " + n + "=" + (th != null ? ("alive=" + th.IsAlive + " state=" + th.ThreadState) : (v == null ? "null" : v.ToString())));
                    }
                var mf = typeof(Verse.MapGenerator).GetField("mapBeingGenerated", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                var m = mf == null ? null : mf.GetValue(null) as Verse.Map;
                sb.Append(" mapBeingGenerated=" + (m == null ? "null" : ("things=" + m.listerThings.AllThings.Count)));
                sb.Append(" mem=" + (GC.GetTotalMemory(false) >> 20) + "MB");
            }
            catch (Exception e) { sb.Append(" EXC " + e.GetType().Name + " " + e.Message); }
            Log(sb.ToString());
        }

        void ReportMap(Verse.Map map)
        {
            try
            {
                string root = Verse.Current.Root == null ? "null" : Verse.Current.Root.GetType().Name;
                string ps = Verse.Current.ProgramState.ToString();
                var sb = new System.Text.StringBuilder();
                sb.Append("MAP root=" + root + " state=" + ps + " cells=" + map.cellIndices.NumGridCells + " size=" + map.Size);
                sb.Append(" tick=" + Verse.Find.TickManager.TicksGame + " paused=" + Verse.Find.TickManager.Paused + " speed=" + Verse.Find.TickManager.CurTimeSpeed);
                var cols = map.mapPawns.FreeColonists;
                sb.Append(" colonists=" + cols.Count + " [");
                for (int i = 0; i < cols.Count; i++)
                {
                    var p = cols[i];
                    sb.Append(p.LabelShort + "@" + p.Position + (p.Spawned ? "" : "(unspawned)") + (i + 1 < cols.Count ? ", " : ""));
                }
                sb.Append("] things=" + map.listerThings.AllThings.Count);
                sb.Append(" camera=" + Verse.Find.CameraDriver.MapPosition + " world=" + Verse.Find.World.info.name);
                Log(sb.ToString());
            }
            catch (Exception e) { Log("ReportMap EXC " + e.GetType().Name + " " + e.Message + "\n" + e.StackTrace); }
        }
    }
}
#endif
