using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

#if UNITY_EDITOR || !RW_AUTOTEST
namespace RWBootstrap
{
    public class TapDriver : UnityEngine.MonoBehaviour
    {
        void Awake() { }
        void Update() { }
    }
}
#else
namespace RWBootstrap
{
    // Probe-side tap synthesis: there is NO external touch path (agent-device
    // unsigned, devicectl screenshot-only), so taps come from INSIDE the app.
    // RimWorld's UI is all OnGUI; Unity has no Input simulation on device.
    // Strategy (approach (a): call the button ACTION methods directly):
    //   TapDriver invokes the exact methods the MainMenuDrawer button actions
    //   call (verified by IL dump of Assembly-CSharp 1.6.4871, see report):
    //   New Colony -> `new Page_SelectScenario()` + WindowStack.Add
    //     (MainMenuDrawer/<>c.<DoMainMenuControls>b__24_8).
    //   Then drives the page flow programmatically, equivalent to the user
    //   pressing Next on each page:
    //   scenario select -> Page.CanDoNext() (= BeginScenarioConfiguration,
    //     wires Game + stitched Page chain, verified IL)
    //   storyteller    -> defaults filled probe-side (Cassandra/Classic,
    //     Rough default, permadeath chosen), then CanDoNext()
    //   world params   -> PreOpen() already Reset() defaults; CanDoNext()
    //     queues the "GeneratingWorld" long event (verified IL) which calls
    //     WorldGenerator.GenerateWorld, then ExecuteWhenFinished opens the
    //     next page (starting-site). Returns FALSE, so we poll for completion.
    // Approach (b) (Verse-level mouse/Event injection) is NOT possible
    // headless: Event.current only exists inside OnGUI dispatch; there is no
    // device API to synthesize touches. Approach (c) (rect-based synthetic
    // OnGUI clicks) would need the same page-flow calls anyway, with fragility
    // around layout. So (a) is both the fallback AND the primary.
    // Progress is logged to Documents/tapdriver.log (separate file so the
    // >300MB bootstrap.log socket-60 flake doesn't eat it).
    public class TapDriver : MonoBehaviour
    {
        enum Phase
        {
            Idle,            // waiting for menu to be interactive
            OpenScenario,    // push Page_SelectScenario
            WaitScenario,    // wait for it to open, ensure selection
            NextScenario,    // CanDoNext -> storyteller page opens
            WaitStoryteller,
            FillStoryteller, // set defaults, CanDoNext -> world-params page
            WaitWorldParams,
            NextWorldParams, // CanDoNext -> queues GeneratingWorld long event
            WaitWorldGen,    // poll LongEventHandler + Find.World
            SelectSite,      // pick RandomStartingTile + WorldInterface.SelectedTile
            WaitSiteSelect,  // confirm selection stuck
            NextSite,        // CanDoNext + DoNext -> ideo preset (Ideology chain)
            IdeoSite,        // confirm CheckConfirmSettle box, ideo preset DoNext
            PawnConfig,      // pawns Start -> embark/map-gen
            WaitMapGen,      // poll for Root_Play / Map
            Done,
            Blocked
        }

        Phase phase = Phase.Idle;
        float nextTick;
        float t0;
        int ticks;
        string scenarioName = "?";
        string worldSeed = "?";
        int worldGenPolls;
        bool worldEventSeen;
        // Rung markers for the report.
        bool rungScenario, rungStoryteller, rungWorldStart, rungWorldDone, rungEmbark;

        static System.IO.StreamWriter logW;

        public static void Log(string s)
        {
            string stamp = DateTime.UtcNow.ToString("HH:mm:ss.fff") + " ";
            try
            {
                if (logW == null)
                {
                    string p = System.IO.Path.Combine(Application.persistentDataPath, "tapdriver.log");
                    logW = new System.IO.StreamWriter(p, true) { AutoFlush = true };
                    logW.WriteLine("\n===== TAPDRIVER RUN " + DateTime.UtcNow.ToString("o") + " =====");
                }
                logW.WriteLine(stamp + s);
            }
            catch { }
            try { BootLog.Write("[TAP] " + s); } catch { }
        }

        void Awake()
        {
            t0 = Time.realtimeSinceStartup;
            nextTick = 0;
            Log("TapDriver.Awake scene=" + gameObject.scene.name);
        }

        static object GetS(Type t, string field)
        {
            try
            {
                var f = t.GetField(field, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                return f == null ? null : f.GetValue(null);
            }
            catch { return null; }
        }

        static bool InvokeCanDoNext(Verse.Window pg, string label)
        {
            return (bool)InvokePageBool(pg, "CanDoNext", label);
        }

        static void InvokeDoNext(Verse.Window pg, string label)
        {
            // Base RimWorld.Page.DoNext (Family/protected, verified IL):
            // pushes .next onto WindowStack, invokes nextAct, closes self.
            // The Next-button path is `if (CanDoNext()) DoNext()` — calling
            // CanDoNext alone (as the first driver version did) only LINKS
            // pages via BeginScenarioConfiguration without opening anything.
            try
            {
                var m = pg.GetType().GetMethod("DoNext", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (m == null) { Log(label + ": DoNext method not found"); return; }
                m.Invoke(pg, null);
                Log(label + ": DoNext invoked ok; wins=" + WinList());
            }
            catch (TargetInvocationException tie)
            {
                var e = tie.InnerException ?? (Exception)tie;
                Log(label + ": DoNext THREW " + e.GetType().Name + " " + e.Message + "\n" + e.StackTrace);
                throw new Exception(label + " DoNext inner: " + e.GetType().Name + " " + e.Message, e);
            }
        }

        static bool InvokePageBool(Verse.Window pg, string method, string label)
        {
            // CanDoNext/DoNext are Family (protected) on RimWorld.Page; invoke
            // via reflection (public surface can't reach them, IL2CPP keeps).
            try
            {
                var m = pg.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (m == null) { Log(label + ": " + method + " method not found"); return false; }
                object r = m.Invoke(pg, null);
                return method == "DoNext" ? true : (bool)r;
            }
            catch (TargetInvocationException tie)
            {
                var e = tie.InnerException ?? (Exception)tie;
                Log(label + ": " + method + " THREW " + e.GetType().Name + " " + e.Message + "\n" + e.StackTrace);
                throw new Exception(label + " " + method + " inner: " + e.GetType().Name + " " + e.Message, e);
            }
        }

        static Verse.Window FindIdeoPresetPage()
        {
            try
            {
                var ws = Verse.Find.WindowStack;
                if (ws == null) return null;
                for (int i = 0; i < ws.Count; i++)
                {
                    var w = ws[i];
                    if (w != null && w.GetType().FullName == "RimWorld.Page_ChooseIdeoPreset") return w;
                }
            }
            catch { }
            return null;
        }

        static T FindPage<T>() where T : Verse.Window
        {
            try
            {
                var ws = Verse.Find.WindowStack;
                if (ws == null) return null;
                for (int i = 0; i < ws.Count; i++)
                {
                    var w = ws[i] as T;
                    if (w != null) return w;
                }
            }
            catch { }
            return null;
        }

        static string WinList()
        {
            try
            {
                var ws = Verse.Find.WindowStack;
                if (ws == null) return "null";
                var parts = new List<string>();
                for (int i = 0; i < Math.Min(ws.Count, 8); i++)
                {
                    var w = ws[i];
                    parts.Add(w == null ? "null" : w.GetType().Name);
                }
                return "count=" + ws.Count + " [" + string.Join(",", parts.ToArray()) + "]";
            }
            catch (Exception e) { return "<exc " + e.GetType().Name + ">"; }
        }

        static bool MenuInteractive()
        {
            // Menu is interactive when: PlayDataLoader loaded, no long event
            // running, UIRoot_Entry present, no Dialog_MessageBox blocking.
            try
            {
                if (!Verse.PlayDataLoader.Loaded) return false;
                if (Verse.LongEventHandler.AnyEventNowOrWaiting) return false;
                var ws = Verse.Find.WindowStack;
                if (ws != null && ws.IsOpen(typeof(Verse.Dialog_MessageBox))) return false;
                return true;
            }
            catch { return false; }
        }

        void Update()
        {
            if (Time.realtimeSinceStartup < nextTick) return;
            nextTick = Time.realtimeSinceStartup + 2f;
            ticks++;
            try { Tick(); }
            catch (Exception e) { Log("EXC Tick phase=" + phase + ": " + e.GetType().Name + " " + e.Message + "\n" + e.StackTrace); }
        }

        void Tick()
        {
            switch (phase)
            {
                case Phase.Idle:
                    if (!MenuInteractive())
                    {
                        if (ticks % 15 == 1) Log("Idle: waiting for menu (loaded=" + SafeLoaded() + " wins=" + WinList() + ")");
                        return;
                    }
                    // Skip if user-relevant pages already open (relaunch mid-flow).
                    if (FindPage<RimWorld.Page_SelectScenario>() != null) { phase = Phase.WaitScenario; Log("Idle: scenario page already open"); return; }
                    if (FindPage<RimWorld.Page_SelectStoryteller>() != null) { phase = Phase.WaitStoryteller; Log("Idle: storyteller page already open"); return; }
                    if (FindPage<RimWorld.Page_CreateWorldParams>() != null) { phase = Phase.WaitWorldParams; Log("Idle: worldparams page already open"); return; }
                    Log("RUNG-ATTEMPT(a): pushing Page_SelectScenario (= New Colony button action b__24_8)");
                    try
                    {
                        var ws = Verse.Find.WindowStack;
                        ws.Add(new RimWorld.Page_SelectScenario());
                        Log("Page_SelectScenario.Add ok; wins=" + WinList());
                        phase = Phase.WaitScenario;
                    }
                    catch (Exception e) { Block("OpenScenario Add: " + e.GetType().Name + " " + e.Message + "\n" + e.StackTrace); }
                    return;

                case Phase.OpenScenario:
                    phase = Phase.WaitScenario;
                    return;

                case Phase.WaitScenario:
                    {
                        var pg = FindPage<RimWorld.Page_SelectScenario>();
                        if (pg == null)
                        {
                            if (ticks % 10 == 1) Log("WaitScenario: page not yet open wins=" + WinList());
                            return;
                        }
                        if (!rungScenario)
                        {
                            rungScenario = true;
                            Log("RUNG(a) REACHED: New Colony page open (Page_SelectScenario on stack). wins=" + WinList());
                        }
                        // Read current selection (private field curScen).
                        try
                        {
                            var f = typeof(RimWorld.Page_SelectScenario).GetField("curScen", BindingFlags.Instance | BindingFlags.NonPublic);
                            var scen = f == null ? null : f.GetValue(pg) as RimWorld.Scenario;
                            scenarioName = scen == null ? "<null>" : scen.name;
                            Log("WaitScenario: curScen='" + scenarioName + "'");
                            if (scen == null)
                            {
                                // Approach 2/3: pick first listed FromDef scenario.
                                var first = RimWorld.ScenarioLister.ScenariosInCategory(RimWorld.ScenarioCategory.FromDef).FirstOrDefault();
                                if (first == null) { Block("no FromDef scenarios listed"); return; }
                                f.SetValue(pg, first);
                                scenarioName = first.name;
                                Log("WaitScenario: curScen was null, set to first FromDef='" + scenarioName + "'");
                            }
                        }
                        catch (Exception e) { Block("reading/setting curScen: " + e.GetType().Name + " " + e.Message); return; }
                        phase = Phase.NextScenario;
                        return;
                    }

                case Phase.NextScenario:
                    {
                        var pg = FindPage<RimWorld.Page_SelectScenario>();
                        if (pg == null) { Block("scenario page vanished before Next"); return; }
                        Log("RUNG-ATTEMPT(b): scenario CanDoNext (BeginScenarioConfiguration) scen='" + scenarioName + "'");
                        try
                        {
                            bool ok = InvokeCanDoNext(pg, "scenario");
                            Log("scenario CanDoNext returned " + ok + "; wins=" + WinList());
                            if (!ok) { Block("scenario CanDoNext returned false (curScen null or base gate)"); return; }
                            InvokeDoNext(pg, "scenario");
                            phase = Phase.WaitStoryteller;
                        }
                        catch (Exception e) { Block("scenario CanDoNext: " + e.GetType().Name + " " + e.Message + "\n" + e.StackTrace); }
                        return;
                    }

                case Phase.WaitStoryteller:
                    {
                        var pg = FindPage<RimWorld.Page_SelectStoryteller>();
                        if (pg == null)
                        {
                            if (ticks % 10 == 1) Log("WaitStoryteller: waiting wins=" + WinList());
                            return;
                        }
                        if (!rungStoryteller)
                        {
                            rungStoryteller = true;
                            Log("RUNG(b-partial) REACHED: storyteller page open (Page_SelectStoryteller on stack). wins=" + WinList());
                        }
                        phase = Phase.FillStoryteller;
                        return;
                    }

                case Phase.FillStoryteller:
                    {
                        var pg = FindPage<RimWorld.Page_SelectStoryteller>();
                        if (pg == null) { Block("storyteller page vanished before fill"); return; }
                        try
                        {
                            var t = typeof(RimWorld.Page_SelectStoryteller);
                            var fSt = t.GetField("storyteller", BindingFlags.Instance | BindingFlags.NonPublic);
                            var fDi = t.GetField("difficulty", BindingFlags.Instance | BindingFlags.NonPublic);
                            var fDv = t.GetField("difficultyValues", BindingFlags.Instance | BindingFlags.NonPublic);
                            var st = fSt.GetValue(pg) as RimWorld.StorytellerDef; // PreOpen default
                            var di = fDi.GetValue(pg) as RimWorld.DifficultyDef;
                            Log("FillStoryteller: pre storyteller=" + (st == null ? "<null>" : st.defName) + " difficulty=" + (di == null ? "<null>" : di.defName));
                            if (st == null)
                            {
                                var cass = RimWorld.StorytellerDefOf.Cassandra;
                                fSt.SetValue(pg, cass);
                                Log("FillStoryteller: storyteller was null -> Cassandra");
                            }
                            if (di == null)
                            {
                                // Approach 1: default Rough (matches dev-mode auto-select).
                                var rough = RimWorld.DifficultyDefOf.Rough;
                                fDi.SetValue(pg, rough);
                                fDv.SetValue(pg, new RimWorld.Difficulty(rough));
                                Log("FillStoryteller: difficulty was null -> Rough + new Difficulty(Rough)");
                            }
                            var gid = Verse.Find.GameInitData;
                            if (gid != null && !gid.permadeathChosen)
                            {
                                gid.permadeathChosen = true;
                                gid.permadeath = false; // reload-anytime default
                                Log("FillStoryteller: permadeathChosen=true permadeath=false");
                            }
                            Log("RUNG-ATTEMPT(b-full): storyteller CanDoNext (commits Game.storyteller)");
                            bool ok = InvokeCanDoNext(pg, "storyteller");
                            Log("storyteller CanDoNext returned " + ok + "; wins=" + WinList()
                                + " Game.storyteller=" + SafeStoryteller());
                            if (!ok) { Block("storyteller CanDoNext returned false"); return; }
                            InvokeDoNext(pg, "storyteller");
                            rungStoryteller = true;
                            phase = Phase.WaitWorldParams;
                        }
                        catch (Exception e) { Block("FillStoryteller: " + e.GetType().Name + " " + e.Message + "\n" + e.StackTrace); }
                        return;
                    }

                case Phase.WaitWorldParams:
                    {
                        var pg = FindPage<RimWorld.Page_CreateWorldParams>();
                        if (pg == null)
                        {
                            if (ticks % 10 == 1) Log("WaitWorldParams: waiting wins=" + WinList());
                            return;
                        }
                        Log("RUNG(b) REACHED: storyteller committed, world-params page open. wins=" + WinList());
                        try
                        {
                            var t = typeof(RimWorld.Page_CreateWorldParams);
                            var fSeed = t.GetField("seedString", BindingFlags.Instance | BindingFlags.NonPublic);
                            worldSeed = (fSeed == null ? null : fSeed.GetValue(pg) as string) ?? "?";
                            Log("WaitWorldParams: seedString='" + worldSeed + "' (Reset() defaults from PreOpen)");
                        }
                        catch (Exception e) { Log("WaitWorldParams read seed EXC: " + e.GetType().Name); }
                        phase = Phase.NextWorldParams;
                        return;
                    }

                case Phase.NextWorldParams:
                    {
                        var pg = FindPage<RimWorld.Page_CreateWorldParams>();
                        if (pg == null) { Block("worldparams page vanished before Next"); return; }
                        Log("RUNG-ATTEMPT(c): worldparams DoBottomButtons-Next path: CanDoNext + DoNext seed='" + worldSeed + "'");
                        try
                        {
                            bool can = InvokeCanDoNext(pg, "worldparams");
                            Log("worldparams CanDoNext returned " + can + " anyWait="
                                + Verse.LongEventHandler.AnyEventNowOrWaiting + " wins=" + WinList());
                            // NOTE: CWP.CanDoNext queues GeneratingWorld then returns
                            // FALSE (verified IL). The Next button therefore does
                            // NOTHING on first press (CanDoNext false -> no DoNext);
                            // the queued event's ExecuteWhenFinished opens the next
                            // page itself. So we do NOT call DoNext here: just wait.
                            rungWorldStart = true;
                            Log("RUNG(c) REACHED: world generation started (GeneratingWorld event queued)");
                            phase = Phase.WaitWorldGen;
                            worldGenPolls = 0;
                        }
                        catch (Exception e) { Block("worldparams CanDoNext: " + e.GetType().Name + " " + e.Message + "\n" + e.StackTrace); }
                        return;
                    }

                case Phase.WaitWorldGen:
                    {
                        worldGenPolls++;
                        bool anyWait = false;
                        string curEv = "n/a";
                        try
                        {
                            anyWait = Verse.LongEventHandler.AnyEventNowOrWaiting;
                            var cur = GetS(typeof(Verse.LongEventHandler), "currentEvent");
                            if (cur != null) curEv = cur.ToString();
                            else curEv = "null";
                        }
                        catch { }
                        object world = null;
                        try { world = Verse.Find.World; } catch { }
                        if (worldGenPolls % 5 == 1 || !anyWait)
                            Log("WaitWorldGen poll#" + worldGenPolls + " anyWait=" + anyWait + " curEv=" + curEv + " world=" + (world == null ? "null" : world.GetType().Name) + " wins=" + WinList());
                        if (anyWait) return;
                        // Event drained. Did the world get created?
                        if (world != null)
                        {
                            rungWorldDone = true;
                            Log("RUNG(d) REACHED: world-gen completed (Find.World=" + world.GetType().FullName + "). wins=" + WinList());
                            // Next page should be starting-site (or ideo preset if Ideology).
                            Log("WaitWorldGen: post-gen wins=" + WinList() + " Game.World=" + SafeWorldInfo());
                            phase = Phase.SelectSite;
                            Log("RUNG-ATTEMPT(e1): drive Page_SelectStartingSite tile selection");
                        }
                        else if (worldGenPolls > 150)
                        {
                            Block("world-gen event drained but Find.World==null after 300s");
                        }
                        return;
                    }

                case Phase.SelectSite:
                    {
                        var pg = FindPage<RimWorld.Page_SelectStartingSite>();
                        if (pg == null)
                        {
                            if (ticks % 10 == 1) Log("SelectSite: starting-site page not open wins=" + WinList());
                            return;
                        }
                        try
                        {
                            var tile = RimWorld.Planet.TileFinder.RandomStartingTile();
                            Log("SelectSite: RandomStartingTile=" + tile.ToString());
                            Verse.Find.WorldInterface.SelectedTile = tile;
                            Log("SelectSite: SelectedTile set; readback=" + Verse.Find.WorldInterface.SelectedTile.ToString());
                            phase = Phase.WaitSiteSelect;
                        }
                        catch (Exception e) { Block("SelectSite: " + e.GetType().Name + " " + e.Message + "\n" + e.StackTrace); }
                        return;
                    }

                case Phase.WaitSiteSelect:
                    {
                        var pg = FindPage<RimWorld.Page_SelectStartingSite>();
                        if (pg == null) { Block("starting-site page vanished before Next"); return; }
                        try
                        {
                            var sel = Verse.Find.WorldInterface.SelectedTile;
                            Log("WaitSiteSelect: SelectedTile=" + sel.ToString() + " valid=" + sel.Valid.ToString());
                            if (!sel.Valid) { Block("SelectedTile invalid after set"); return; }
                            phase = Phase.NextSite;
                        }
                        catch (Exception e) { Block("WaitSiteSelect: " + e.GetType().Name + " " + e.Message); }
                        return;
                    }

                case Phase.NextSite:
                    {
                        var pg = FindPage<RimWorld.Page_SelectStartingSite>();
                        if (pg == null)
                        {
                            var ipx = FindPage<RimWorld.Page_ChooseIdeoPreset>();
                            if (ipx != null) { Log("NextSite: found Page_ChooseIdeoPreset, switching to IdeoSite"); phase = Phase.IdeoSite; return; }
                            Block("starting-site page vanished at Next");
                            return;
                        }
                        Log("RUNG-ATTEMPT(e2): starting-site CanDoNext + DoNext");
                        try
                        {
                            bool ok = InvokeCanDoNext(pg, "startingsite");
                            Log("startingsite CanDoNext returned " + ok + "; wins=" + WinList());
                            if (!ok) { Block("starting-site CanDoNext returned false"); return; }
                            InvokeDoNext(pg, "startingsite");
                            Log("startingsite DoNext ok; wins=" + WinList() + " -> IdeoSite (Ideology chain)");
                            phase = Phase.IdeoSite;
                        }
                        catch (Exception e) { Block("startingsite Next: " + e.GetType().Name + " " + e.Message + "\n" + e.StackTrace); }
                        return;
                    }

                case Phase.IdeoSite:
                    {
                        // starting-site DoNext EITHER invokes the embark
                        // continuation directly (no nearby settlements ->
                        // CheckConfirmSettle brfalse path) OR queues a
                        // CheckConfirmSettle Dialog_MessageBox whose
                        // buttonAAction runs it. Confirm the box only when
                        // one is actually open (verified IL).
                        try
                        {
                            var box = FindPage<Verse.Dialog_MessageBox>();
                            if (box != null)
                            {
                                Log("IdeoSite: confirming Dialog_MessageBox (CheckConfirmSettle), wins=" + WinList());
                                try
                                {
                                    var m = box.GetType().GetMethod("OnAcceptKeyPressed", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                                    if (m == null) { Block("Dialog_MessageBox.OnAcceptKeyPressed missing"); return; }
                                    m.Invoke(box, null);
                                    Log("IdeoSite: OnAcceptKeyPressed ok; wins=" + WinList());
                                }
                                catch (TargetInvocationException tie)
                                {
                                    var e = tie.InnerException ?? (Exception)tie;
                                    Block("IdeoSite dialog confirm THREW " + e.GetType().Name + " " + e.Message + "\n" + e.StackTrace);
                                }
                                return;
                            }
                        }
                        catch (Exception e) { Block("IdeoSite dialog find: " + e.GetType().Name + " " + e.Message); return; }
                        // The starting-site page stays open UNDER the ideo
                        // page (stitched chain); FindPage returns the first
                        // match so an explicit type-name scan is needed.
                        var ip = FindIdeoPresetPage();
                        if (ip == null)
                        {
                            Log("IdeoSite: preset page gone, wins=" + WinList() + " -> WaitMapGen");
                            rungEmbark = true;
                            phase = Phase.WaitMapGen;
                            worldGenPolls = 0;
                            return;
                        }
                        Log("RUNG-ATTEMPT(e3): ideo preset DoNext (classic default) page=" + ip.GetType().FullName);
                        try
                        {
                            InvokeDoNext(ip, "ideopreset");
                            rungEmbark = true;
                            Log("RUNG(e) REACHED: ideo preset accepted (DoNext ok)");
                            phase = Phase.PawnConfig;
                        }
                        catch (Exception e) { Block("ideopreset DoNext: " + e.GetType().Name + " " + e.Message + "\n" + e.StackTrace); }
                        return;
                    }

                case Phase.PawnConfig:
                    {
                        // Page_ConfigureStartingPawns: pawns are pre-generated
                        // (screenshot shows 3 colonists). Start button =
                        // DoNext -> CheckWarnRequiredWorkTypesDisabled... ->
                        // embark continuation. Same CanDoNext+DoNext pattern.
                        var pp = FindPage<RimWorld.Page_ConfigureStartingPawns>();
                        if (pp == null)
                        {
                            Log("PawnConfig: pawns page gone, wins=" + WinList() + " -> WaitMapGen");
                            phase = Phase.WaitMapGen;
                            worldGenPolls = 0;
                            return;
                        }
                        try
                        {
                            var box = FindPage<Verse.Dialog_MessageBox>();
                            if (box != null)
                            {
                                Log("PawnConfig: confirming Dialog_MessageBox, wins=" + WinList());
                                var m = box.GetType().GetMethod("OnAcceptKeyPressed", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                                if (m == null) { Block("PawnConfig: OnAcceptKeyPressed missing"); return; }
                                try { m.Invoke(box, null); Log("PawnConfig: OnAcceptKeyPressed ok; wins=" + WinList()); }
                                catch (TargetInvocationException tie)
                                {
                                    var e = tie.InnerException ?? (Exception)tie;
                                    Block("PawnConfig dialog confirm THREW " + e.GetType().Name + " " + e.Message);
                                }
                                return;
                            }
                        }
                        catch (Exception e) { Block("PawnConfig dialog find: " + e.GetType().Name + " " + e.Message); return; }
                        Log("RUNG-ATTEMPT(f): pawns Start (CanDoNext + DoNext)");
                        try
                        {
                            bool ok = InvokeCanDoNext(pp, "pawnconfig");
                            Log("pawnconfig CanDoNext returned " + ok + "; wins=" + WinList());
                            if (!ok) { Block("pawnconfig CanDoNext returned false"); return; }
                            InvokeDoNext(pp, "pawnconfig");
                            Log("RUNG(f) REACHED: pawns accepted (DoNext ok) -> WaitMapGen");
                            phase = Phase.WaitMapGen;
                            worldGenPolls = 0;
                        }
                        catch (Exception e) { Block("pawnconfig DoNext: " + e.GetType().Name + " " + e.Message + "\n" + e.StackTrace); }
                        return;
                    }

                case Phase.WaitMapGen:
                    {
                        worldGenPolls++;
                        bool anyWait = false;
                        try { anyWait = Verse.LongEventHandler.AnyEventNowOrWaiting; } catch { }
                        string rootKind = "?";
                        try
                        {
                            var cur = Verse.Current.Root;
                            rootKind = cur == null ? "null" : cur.GetType().FullName;
                        }
                        catch { }
                        string mapInfo = "?";
                        try
                        {
                            var m = Verse.Find.AnyPlayerHomeMap;
                            mapInfo = m == null ? "no-home-map" : ("home-map cells=" + m.cellIndices.NumGridCells);
                        }
                        catch (Exception e) { mapInfo = "exc " + e.GetType().Name; }
                        if (worldGenPolls % 5 == 1 || !anyWait)
                            Log("WaitMapGen poll#" + worldGenPolls + " anyWait=" + anyWait + " root=" + rootKind + " " + mapInfo + " wins=" + WinList());
                        if (anyWait || worldGenPolls < 3) return;
                        Log("TAPDRIVER DONE farthest=rung(e)+ root=" + rootKind + " " + mapInfo);
                        phase = Phase.Done;
                        return;
                    }

                case Phase.Done:
                    return;

                case Phase.Blocked:
                    return;
            }
        }

        void Block(string reason)
        {
            phase = Phase.Blocked;
            Log("BLOCKED at phase=" + phase + ": " + reason);
        }

        static string SafeLoaded()
        {
            try { return Verse.PlayDataLoader.Loaded.ToString(); } catch { return "?"; }
        }

        static string SafeStoryteller()
        {
            try
            {
                var g = Verse.Current.Game;
                if (g == null) return "nogame";
                return g.storyteller == null ? "null" : g.storyteller.def.defName;
            }
            catch (Exception e) { return "<exc " + e.GetType().Name + ">"; }
        }

        static string SafeWorldInfo()
        {
            try
            {
                var w = Verse.Find.World;
                if (w == null) return "null";
                return "tiles=" + (w.grid == null ? "nogrid" : w.grid.TilesCount.ToString());
            }
            catch (Exception e) { return "<exc " + e.GetType().Name + ">"; }
        }
    }
}
#endif
