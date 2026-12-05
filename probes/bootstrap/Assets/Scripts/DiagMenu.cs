using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

#if UNITY_EDITOR
public class DiagMenu : UnityEngine.MonoBehaviour
{
    void Awake() { }
    void Update() { }
}
#else
namespace RWBootstrap
{
    // Probe-side diagnostics for the MainMenuDrawer.Init stall.
    // Polls once per second AFTER PlayDataLoader.Loaded==true and records:
    //   LongEventHandler queue/currentEvent state, UIRoot_Entry state,
    //   MainMenuDrawer static-init state (via reflection), WindowStack contents,
    //   StaticConstructorOnStartupUtility.coreStaticAssetsLoaded,
    //   KeyBindingDefOf.Cancel null check, EntrySong state, EditWindow_Log state.
    // Fixes (probe-side, minimal):
    //   F1: suppress EditWindow_Log auto-open (canAutoOpen=false via reflection).
    //   F2: no audio-grain spam source change possible probe-side (game code);
    //       only log-window suppression keeps the screen usable.
    public class DiagMenu : MonoBehaviour
    {
        float nextPoll;
        bool fixesApplied;
        bool diagStarted;
        int polls;
        float t0;
        static bool mmInitLogged;

        void Awake()
        {
            t0 = Time.realtimeSinceStartup;
#if UNITY_IOS && !UNITY_EDITOR
            BootLog.Write("[DIAG] DiagMenu.Awake (game refs resolve on device)");
#endif
        }

#if UNITY_IOS && !UNITY_EDITOR

        static object GetS(Type t, string field)
        {
            try
            {
                var f = t.GetField(field, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                return f == null ? "<nofield " + field + ">" : f.GetValue(null);
            }
            catch (Exception e) { return "<exc " + e.GetType().Name + ">"; }
        }

        static object GetI(object o, string field)
        {
            try
            {
                if (o == null) return "<nullobj>";
                var f = o.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                return f == null ? "<nofield " + field + ">" : f.GetValue(o);
            }
            catch (Exception e) { return "<exc " + e.GetType().Name + ">"; }
        }

        static string TypeOf(object o)
        {
            try { return o == null ? "null" : o.GetType().FullName; }
            catch { return "<exc>"; }
        }

        void ApplyFixes()
        {
            fixesApplied = true;
            // F1: stop the debug-log window from auto-opening (probe-side only).
            try
            {
                var logWinT = typeof(LudeonTK.EditWindow_Log);
                var f = logWinT.GetField("canAutoOpen", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (f != null) { f.SetValue(null, false); BootLog.Write("[DIAG] F1 EditWindow_Log.canAutoOpen=false applied"); }
                else BootLog.Write("[DIAG] F1 canAutoOpen field not found");
                var f2 = logWinT.GetField("wantsToOpen", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (f2 != null) { f2.SetValue(null, false); BootLog.Write("[DIAG] F1 EditWindow_Log.wantsToOpen=false applied"); }
                // Close any already-open log window(s).
                try
                {
                    var ws = Verse.Find.WindowStack;
                    if (ws != null && ws.IsOpen(typeof(LudeonTK.EditWindow_Log)))
                    {
                        ws.TryRemove(typeof(LudeonTK.EditWindow_Log));
                        BootLog.Write("[DIAG] F1 removed open EditWindow_Log from WindowStack");
                    }
                }
                catch (Exception e) { BootLog.Write("[DIAG][EXC] F1 close log window: " + e.GetType().Name + " " + e.Message); }
                // F2 moved to per-poll path below (dialog opens after ApplyFixes).
            }
            catch (Exception e) { BootLog.Write("[DIAG][EXC] F1: " + e.GetType().Name + " " + e.Message); }
        }

        void Update()
        {
            bool loaded = false;
            try { loaded = Verse.PlayDataLoader.Loaded; } catch { return; }
            if (!loaded) return;
            if (!fixesApplied) ApplyFixes();
            if (Time.realtimeSinceStartup < nextPoll) return;
            nextPoll = Time.realtimeSinceStartup + 1f;
            polls++;
            try
            {
                if (!diagStarted)
                {
                    diagStarted = true;
                    BootLog.Write("[DIAG] diag started at +" + (Time.realtimeSinceStartup - t0).ToString("F1") + "s (after Loaded==true)");
                }
                // Record dialogs without dismissing them. T10 handles the
                // unavailable desktop Steam integration at its source.
                try
                {
                    var __ws = Verse.Find.WindowStack;
                    if (__ws != null && __ws.IsOpen(typeof(Verse.Dialog_MessageBox)))
                    {
                        string __txt = "?";
                        try
                        {
                            for (int __j = 0; __j < __ws.Count; __j++)
                            {
                                var __w = __ws[__j];
                                if (__w != null && __w.GetType() == typeof(Verse.Dialog_MessageBox))
                                {
                                    var __mf = __w.GetType().GetField("text", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                                    object __mv = __mf == null ? null : __mf.GetValue(__w);
                                    __txt = __mv == null ? "<nullmsg>" : __mv.ToString();
                                    if (__txt.Length > 300) __txt = __txt.Substring(0, 300);
                                    break;
                                }
                            }
                        }
                        catch { }
                        BootLog.Write("[DIAG] Dialog_MessageBox text='" + __txt + "'");
                    }
                }
                catch (Exception __e) { BootLog.Write("[DIAG][EXC] F2 poll: " + __e.GetType().Name); }
                var lehT = typeof(Verse.LongEventHandler);
                object cur = GetS(lehT, "currentEvent");
                object queue = GetS(lehT, "eventQueue");
                int qcount = -1;
                try
                {
                    var q = queue as System.Collections.ICollection;
                    if (q != null) qcount = q.Count;
                    else
                    {
                        var cp = queue == null ? null : queue.GetType().GetProperty("Count");
                        if (cp != null) qcount = (int)cp.GetValue(queue, null);
                    }
                }
                catch { }
                string curDesc = "null";
                if (cur != null && !(cur is string))
                {
                    curDesc = "type=" + TypeOf(cur)
                        + " text='" + GetI(cur, "eventText") + "' key='" + GetI(cur, "eventTextKey") + "'"
                        + " async=" + GetI(cur, "doAsynchronously")
                        + " displayed=" + GetI(cur, "alreadyDisplayed")
                        + " hasAction=" + (GetI(cur, "eventAction") != null)
                        + " hasEnum=" + (GetI(cur, "eventActionEnumerator") != null)
                        + " level='" + GetI(cur, "levelToLoad") + "'";
                }
                object ethread = GetS(lehT, "eventThread");
                string threadDesc = "null";
                try
                {
                    var th = ethread as System.Threading.Thread;
                    if (th != null) threadDesc = "IsAlive=" + th.IsAlive + " state=" + th.ThreadState;
                    else if (ethread != null) threadDesc = TypeOf(ethread);
                }
                catch (Exception e) { threadDesc = "<exc " + e.GetType().Name + ">"; }
                object execList = GetS(lehT, "toExecuteWhenFinished");
                int execCount = -1;
                try
                {
                    var c = execList as System.Collections.ICollection;
                    if (c != null) execCount = c.Count;
                }
                catch { }
                object execFlag = GetS(lehT, "executingToExecuteWhenFinished");

                bool anyWait = false, shouldWait = false;
                try { anyWait = Verse.LongEventHandler.AnyEventNowOrWaiting; } catch { }
                try { shouldWait = Verse.LongEventHandler.ShouldWaitForEvent; } catch { }

                var root = GetComponent<Verse.Root_Entry>();
                string uiDesc = "noroot";
                string winDesc = "nowindows";
                if (root != null)
                {
                    object uir = null;
                    try { uir = root.uiRoot; } catch (Exception e) { uiDesc = "<exc " + e.GetType().Name + ">"; }
                    if (uir != null)
                    {
                        uiDesc = "type=" + TypeOf(uir);
                        try
                        {
                            var ws = Verse.Find.WindowStack;
                            if (ws == null) winDesc = "WindowStack=null";
                            else
                            {
                                var parts = new List<string>();
                                int n = 0;
                                try { n = ws.Count; } catch { }
                                for (int i = 0; i < Math.Min(n, 12); i++)
                                {
                                    try
                                    {
                                        var w = ws[i];
                                        parts.Add(w == null ? "null" : w.GetType().Name + "/" + GetI(w, "layer"));
                                    }
                                    catch { parts.Add("?"); }
                                }
                                winDesc = "count=" + n + " [" + string.Join(",", parts.ToArray()) + "]";
                            }
                        }
                        catch (Exception e) { winDesc = "<exc " + e.GetType().Name + ">"; }
                    }
                    else uiDesc = "uiRoot=null";
                }

                object callAllDone = GetS(typeof(Verse.StaticConstructorOnStartupUtility), "coreStaticAssetsLoaded");

                // MainMenuDrawer static-init probe: read a private static field; if the
                // type initializer never ran, even the field read throws TypeInitializationException.
                string mmDesc;
                try
                {
                    var mmT = typeof(RimWorld.MainMenuDrawer);
                    var f = mmT.GetField("anyMapFiles", BindingFlags.Static | BindingFlags.NonPublic);
                    object v = f == null ? "<nofield>" : f.GetValue(null);
                    mmDesc = "cctor-ok anyMapFiles=" + v;
                    if (!mmInitLogged) { mmInitLogged = true; BootLog.Write("[DIAG] MainMenuDrawer static field readable (cctor ran): anyMapFiles=" + v); }
                }
                catch (Exception e)
                {
                    mmDesc = "cctor-NOT-run(" + e.GetType().Name + ")";
                    if (!mmInitLogged) { mmInitLogged = true; BootLog.Write("[DIAG] MainMenuDrawer cctor never ran: " + e.GetType().Name + " " + e.Message.Split('\n')[0]); }
                }

                string kbDesc;
                try { kbDesc = "Cancel=" + TypeOf(RimWorld.KeyBindingDefOf.Cancel); }
                catch (Exception e) { kbDesc = "<exc " + e.GetType().Name + ">"; }

                string songDesc;
                try
                {
                    var es = RimWorld.SongDefOf.EntrySong;
                    songDesc = es == null ? "EntrySong=null" : "clip=" + (es.clip == null ? "null" : es.clip.name);
                }
                catch (Exception e) { songDesc = "<exc " + e.GetType().Name + ">"; }

                string bgDesc;
                try
                {
                    var bg = Verse.UIMenuBackgroundManager.background;
                    bgDesc = bg == null ? "null" : TypeOf(bg);
                }
                catch (Exception e) { bgDesc = "<exc " + e.GetType().Name + ">"; }

                BootLog.Write("[DIAG#" + polls + "] leh: cur=[" + curDesc + "] queue=" + qcount
                    + " thread=" + threadDesc + " execLeft=" + execCount + " execFlag=" + execFlag
                    + " anyWait=" + anyWait + " shouldWait=" + shouldWait
                    + " | ui=" + uiDesc + " | wins=" + winDesc
                    + " | callAllDone=" + callAllDone + " | mm=" + mmDesc
                    + " | kb=" + kbDesc + " | song=" + songDesc + " | bg=" + bgDesc);
            }
            catch (Exception e) { BootLog.Write("[DIAG][EXC] poll: " + e.GetType().Name + " " + e.Message.Split('\n')[0]); }
        }
    }
}
#endif
#endif
