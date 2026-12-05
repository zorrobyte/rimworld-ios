using System;
using RWBootstrap;
using UnityEngine;

public static class MobileControlsVerify
{
    static void Check(bool condition, string label)
    {
        if (!condition) throw new Exception(label);
    }

    static void Near(float expected, float actual, string label)
    {
        Check(Mathf.Abs(expected - actual) < .002f, $"{label}: expected {expected}, got {actual}");
    }

    public static void Run()
    {
        Anchor();
        Inertia();
        TouchTiming();
        DoubleTapTiming();
        DirectScroll();
        BuildTarget();
        HudLayout();
        FrameRate();
        Layout();
        Controller();
        Debug.Log("MOBILE CONTROLS PROBE PASSED: anchor, inertia, touch timing, frame rate, dock, controller, direct scroll, build target, safe HUD, double tap and scroll limits");
    }

    static void Anchor()
    {
        var view = new Rect(100, 40, 1600, 800);
        var midpoint = new Vector2(1175, 605);
        var moved = midpoint + new Vector2(75, -12);
        var delta = MobileControls.AnchorPan(midpoint, moved, view, 40, 22);
        var before = (midpoint - view.center) * (80f / view.height);
        var after = delta + (moved - view.center) * (44f / view.height);
        Near(before.x, after.x, "pinch and midpoint pan anchor x");
        Near(before.y, after.y, "pinch and midpoint pan anchor y");
        Check(MobileControls.AnchorPan(view.center, view.center, view, 30, 20) == Vector2.zero,
            "centered pinch does not pan");
        delta = MobileControls.AnchorPan(midpoint, moved, view, 12, 12);
        Near(-2.25f, delta.x, "midpoint pan while clamped");
        Near(.36f, delta.y, "midpoint pan y while clamped");
    }

    static void Inertia()
    {
        var initial = new Vector2(850, -450);
        var v60 = initial;
        var v120 = initial;
        Vector2 d60 = Vector2.zero, d120 = Vector2.zero;
        for (int i = 0; i < 18; i++) d60 += MobileControls.Coast(ref v60, 1f / 60);
        for (int i = 0; i < 36; i++) d120 += MobileControls.Coast(ref v120, 1f / 120);
        Near(d60.x, d120.x, "inertia distance independent of frame rate");
        Near(v60.y, v120.y, "inertia velocity independent of frame rate");
        Check(v60.sqrMagnitude < initial.sqrMagnitude && v60.y < 0 && d60.x > 0, "smooth decay preserves direction");
        var slow = new Vector2(5, 3);
        Check(MobileControls.Coast(ref slow, .02f) == Vector2.zero && slow == Vector2.zero, "coast stops cleanly");
        var still = initial;
        Check(MobileControls.Coast(ref still, 0) == Vector2.zero && still == initial, "zero delta does not advance inertia");
    }

    static void DirectScroll()
    {
        var viewport = new Rect(24f, 80f, 300f, 200f);
        var content = new Rect(0f, 0f, 280f, 560f);
        var position = new Vector2(0f, 80f);
        var delta = MobileControls.ScrollDelta(new Vector2(50f, 38f), viewport, content);
        Check(delta == new Vector2(0f, 38f), "upward swipe scrolls a vertical list without shifting it sideways");
        Check(MobileControls.ScrollPosition(position, delta, viewport, content) == new Vector2(0f, 118f),
            "list follows the finger by the same distance");
        Check(MobileControls.ScrollPosition(position, new Vector2(0f, 900f), viewport, content).y == 360f,
            "scroll stops at the bottom");
        Check(MobileControls.ScrollPosition(position, new Vector2(0f, -900f), viewport, content).y == 0f,
            "scroll stops at the top");

        var velocity = new Vector2(18f, 400f);
        MobileControls.StopAtScrollEdge(ref velocity, new Vector2(0f, 350f), new Vector2(2f, 20f),
            new Vector2(2f, 360f));
        Check(velocity == new Vector2(18f, 0f), "momentum stops only on the axis that reaches its limit");

        content = new Rect(0f, 0f, 800f, 180f);
        delta = MobileControls.ScrollDelta(new Vector2(-35f, -40f), viewport, content);
        Check(delta == new Vector2(35f, 0f), "left swipe scrolls horizontal contents only");
        Check(MobileControls.ScrollDelta(Vector2.one, viewport, viewport) == Vector2.zero,
            "a view without overflow does not intercept movement");
    }

    static void BuildTarget()
    {
        var inner = new Rect(0f, 102f, 2853f, 1905f);
        var outer = new Rect(100f, 0f, 1820f, 1300f);
        foreach (var screen in new[] { inner, outer })
        {
            var finger = new Vector2(screen.xMax - 12f, screen.yMin + 8f);
            var badge = MobileControls.BuildTargetLabel(finger, screen, 3f);
            Check(screen.Contains(badge.min) && badge.xMax <= screen.xMax && badge.yMax <= screen.yMax,
                "build target stays inside the safe area after a screen switch");
            Check(badge.xMax < finger.x, "build target moves to the other side near the right edge");
        }
    }

    static void HudLayout()
    {
        var screen = new Vector2(2853f, 2007f);
        var safe = new Rect(0f, 0f, 2853f, 1905f);
        var inner = MobileViewport.HudInsets(safe, screen, 3f, 2f);
        Check(inner == new Vector3Int(18, 18, 51),
            "inner display leaves space at Architect, Menu and the home indicator");
        var outer = MobileViewport.HudInsets(new Rect(102f, 0f, 1872f, 1398f),
            new Vector2(2034f, 1398f), 3f, 1.5f);
        Check(outer == new Vector3Int(68, 40, 48),
            "outer screen side insets and minimum home clearance survive a display switch");

        float nativeBottom = screen.y - inner.z * 2f;
        float gizmoHeight = 124f;
        float barBottom = MobileViewport.ActionBarBottom(nativeBottom, gizmoHeight, true, 2f, 3f);
        Check(barBottom < nativeBottom - gizmoHeight * 2f, "action bar clears the Draft row");
        Near(barBottom, MobileViewport.ActionBarBottom(nativeBottom, 0f, true, 2f, 3f),
            "reserve the first command row on the same frame a pawn is selected");
        float twoRows = MobileViewport.ActionBarBottom(nativeBottom, 215f, true, 2f, 3f);
        Check(twoRows < nativeBottom - 215f * 2f, "action bar clears wrapped native commands");

        var inspect = new Rect(18f, 760f, 432f, 165f);
        Rect tabs = MobileViewport.InspectorTabs(inspect, inspect.yMin);
        Check(tabs.Contains(new Vector2(19f, 740f)) && tabs.Contains(new Vector2(449f, 759f)),
            "map gestures leave both ends of the inspector tabs available for touch");
        Check(!tabs.Contains(new Vector2(19f, 725f)), "map above the inspector remains available for panning");
    }

    static TwoFingerTap Tap(Vector2 first, Vector2 second, bool eligible = true)
    {
        var detector = new TwoFingerTap();
        detector.Begin(0, first, first, second, 16, eligible);
        return detector;
    }

    static void TouchTiming()
    {
        var first = new Vector2(200, 200);
        var second = new Vector2(300, 200);
        var tap = Tap(first, second);
        tap.Sample(.1f, first, second, true, false);
        Check(tap.CanTap && tap.FirstEnded && !tap.BothEnded, "first release cannot cancel yet");
        tap.Sample(.19f, Vector2.zero, second + Vector2.up, true, true);
        Check(tap.CanTap && tap.BothEnded, "staggered quick release cancels once");
        tap = Tap(first, second);
        tap.Sample(.249f, first, second, true, true);
        Check(tap.CanTap && tap.BothEnded, "quick simultaneous release");
        tap = Tap(first, second);
        tap.Sample(.25f, first, second, true, true);
        Check(!tap.CanTap, "quarter-second hold is not a two-finger tap");
        tap = Tap(first, second);
        tap.Sample(.07f, first + Vector2.up * 17, second + Vector2.up * 17, false, false);
        tap.Sample(.14f, first, second, true, true);
        Check(!tap.CanTap, "returning from a pan cannot count as a tap");
        tap = Tap(first, second);
        tap.Sample(.09f, first - 7 * Vector2.right, second + 7 * Vector2.right, false, false);
        Check(!tap.CanTap, "scale change rejects pinch with small individual travel");
        tap = Tap(first, second, false);
        Check(!tap.CanTap, "UI outside cancel context cannot trigger a cancel");
        tap.Begin(0, first - Vector2.right * 20, first, second, 16, true);
        Check(!tap.CanTap, "first finger already panned before the second arrived");
        tap = Tap(first, first);
        Check(!tap.CanTap, "coincident touches cannot divide by zero");
        tap = Tap(first, second);
        tap.Invalidate();
        tap.Sample(.13f, first, second, true, true);
        Check(!tap.CanTap, "cancelled touch cannot become a tap");
        Near(0, MobileControls.HoldProgress(.12f), "ring delay");
        Near(.5f, MobileControls.HoldProgress(.235f), "ring half full");
        Near(1, MobileControls.HoldProgress(.35f), "long press completion");
    }

    static void DoubleTapTiming()
    {
        var tap = new DoubleTap();
        var point = new Vector2(200f, 400f);
        Check(!tap.Release(0f, point, 18f), "first release stays a single tap");
        Check(tap.Release(.22f, point + Vector2.right * 8f, 18f), "nearby second release");
        Check(!tap.Release(.25f, point, 18f), "third release starts a new pair");
        Check(!tap.Release(.60f, point, 18f), "late release starts a new pair");
        Check(!tap.Release(.70f, point + 20f * Vector2.right, 18f), "distant release starts a new pair");
        tap.Reset();
        Check(!tap.Release(.72f, point + 20f * Vector2.right, 18f), "intervening gesture invalidates a pair");
    }

    static void FrameRate()
    {
        var policy = new MobileFrameRate();
        Check(policy.Resolve(0f, false, false) == 60, "standing camera in live game");
        Check(policy.Resolve(1f, false, true) == 120, "camera input");
        Check(policy.Resolve(1.59f, false, false) == 120, "motion settling");
        Check(policy.Resolve(1.61f, false, false) == 60, "settling expires");
        Check(policy.Resolve(10f, true, false) == 60, "pause starts idle timer");
        Check(policy.Resolve(13f, true, false) == 60, "three-second pause boundary");
        Check(policy.Resolve(13.01f, true, false) == 30, "paused and idle");
        Check(policy.Resolve(14f, true, true) == 120, "first touch wakes");
        Check(policy.Resolve(14.7f, true, false) == 60, "settled after touch");
        Check(policy.Resolve(17.01f, true, false) == 30, "idle timer resets after input");
        Check(policy.Resolve(17.02f, false, false) == 60, "unpausing returns to 60");
        Check(policy.Resolve(17.03f, true, false) == 60, "second pause restarts countdown");
        Check(policy.Resolve(18f, false, true, thermalLimited: true) == 60, "thermal pressure caps input burst");
        Check(policy.Resolve(18.1f, false, false) == 120, "input burst recovers after cooling");
        Check(policy.Resolve(22f, true, false, thermalLimited: true) == 60, "warm pause starts idle timer");
        Check(policy.Resolve(25.1f, true, false, thermalLimited: true) == 30, "warm idle pause still reduces frame rate");
    }

    static void Layout()
    {
        var phone = new Rect(174, 0, 2274, 1143);
        var closedDuo = new Rect(125, 20, 1810, 1320);
        var openDuo = new Rect(60, 30, 2560, 1790);
        var portraitDuo = new Rect(50, 75, 1778, 2520);
        var pad = new Rect(0, 35, 2752, 2010);
        VerifyBar(phone, 1.5f, 3, 7);
        VerifyBar(closedDuo, 1.75f, 3, 7);
        VerifyBar(openDuo, 2, 3, 6);
        VerifyBar(portraitDuo, 1.75f, 3, 7);
        VerifyBar(pad, 2, 2, 6);
        VerifyBar(phone, 1.5f, 3, 1);
        var narrow = ThumbBarLayout.Fit(new Rect(0, 0, 150, 490), 475, 5, 125, 2, 5);
        Check(narrow.Bounds.width == 0, "returns empty when a touch target cannot fit");
    }

    static void VerifyBar(Rect safe, float uiScale, float points, int count)
    {
        float bottom = safe.yMax - (35f * uiScale + 8f * points);
        float left = Mathf.Max(safe.xMin + 8f * points, 420f * uiScale);
        float right = safe.xMax - 170f * uiScale;
        ThumbBarLayout bar = ThumbBarLayout.Fit(safe, bottom, left, right, points, count);
        Check(bar.Bounds.xMin >= left && bar.Bounds.xMax <= right, "dock clears the inspect pane and right HUD");
        Check(bar.Bounds.yMin >= safe.yMin && bar.Bounds.yMax <= bottom, "dock clears the safe area and bottom tabs");
        for (int i = 0; i < count; i++)
        {
            Rect button = bar.Button(i);
            Check(button.height >= 44f * points && button.width >= 44f * points, "44 pt touch target");
            Check(bar.Bounds.Contains(button.min) && bar.Bounds.Contains(button.max), "button stays inside dock hit area");
            for (int j = 0; j < i; j++) Check(!button.Overlaps(bar.Button(j)), "buttons cannot overlap");
        }
    }

    static void Controller()
    {
        Check(MobileControls.ControllerStick(new Vector2(.09f, .09f)) == Vector2.zero, "radial stick deadzone");
        Near(1, MobileControls.ControllerStick(Vector2.one).magnitude, "diagonal controller magnitude is capped");
        Near(.5f, MobileControls.ControllerStick(Vector2.right * .575f).x, "analog response from edge of deadzone");
        Check(MobileControls.NextSpeed(0, -1, false) == 0, "speed down when paused stays paused");
        Check(MobileControls.NextSpeed(0, 1, false) == 1, "speed up from pause starts at 1×");
        Check(MobileControls.NextSpeed(3, 1, false) == 3, "shoulder speed clamps");
        Check(MobileControls.NextSpeed(3, -1, false) == 2, "speed down steps by one");
        Check(MobileControls.NextSpeed(3, 1, true) == 1, "dock speed wraps");
    }
}
