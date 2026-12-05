using System;
using UnityEngine;
using RWBootstrap;

// Exercises the same stateful layout policy used by the iOS runtime. This is a
// geometry/transition check, not a replacement for running the Duo's game build.
public static class MobileViewportVerify
{
    static void Equal(float actual, float expected, string label)
    {
        if (!Mathf.Approximately(actual, expected))
            throw new Exception(label + ": expected " + expected + ", got " + actual);
    }

    public static void Run()
    {
        Rect inner = new Rect(0, 0, 2670, 1878);
        Rect outer = new Rect(0, 0, 2034, 1398);
        Rect phone = new Rect(0, 0, 2622, 1206);
        var fold = new MobileViewport();
        float scale = fold.Resolve(2, false, inner);
        Equal(scale, 2, "Duo inner default");
        Equal(fold.Resolve(scale, true, inner), 2, "stable Duo layout");
        var narrowSafeArea = new Rect(390f, 0f, 1890f, 1878f);
        scale = fold.Resolve(scale, true, narrowSafeArea);
        Equal(scale, 1.75f, "safe-area change with the same backing pixels reduces scale");
        scale = fold.Resolve(scale, true, inner);
        Equal(scale, 2, "restored insets restore the requested scale");
        scale = fold.Resolve(scale, true, outer);
        Equal(scale, 1.75f, "Duo closed");
        scale = fold.Resolve(scale, true, inner);
        Equal(scale, 2, "Duo reopened restores requested scale");
        scale = fold.Resolve(scale, true, new Rect(0, 0, 1878, 2670));
        Equal(scale, 1.75f, "Duo inner rotated");
        scale = fold.Resolve(scale, true, inner);
        Equal(scale, 2, "Duo inner landscape restored");
        scale = fold.Resolve(1.25f, true, inner);
        scale = fold.Resolve(scale, true, outer);
        scale = fold.Resolve(scale, true, inner);
        Equal(scale, 1.25f, "manual scale survives display switches");

        var normal = new MobileViewport();
        scale = normal.Resolve(2, true, phone);
        Equal(scale, 1.5f, "normal phone corrects unsafe old setting");
        scale = normal.Resolve(scale, true, phone);
        Equal(scale, 1.5f, "stable phone scale");
        var shorterPhone = new Rect(0, 0, 2532, 1170);
        scale = normal.Resolve(scale, true, shorterPhone, 2f);
        Equal(scale, 1.5f, "shorter phone with 2x density");
        scale = normal.Resolve(scale, true, shorterPhone, 3f);
        Equal(scale, 1.25f, "room for Log and Social at 3x density");
        scale = normal.Resolve(scale, true, phone, 3f);
        Equal(scale, 1.5f, "normal phone restores the requested scale");

        // Insets can move without the backing pixel dimensions changing.
        Rect usable = new Rect(174, 63, 2274, 1143);
        Rect bounds = MobileViewport.DialogBounds(usable, 1206, 1.5f);
        Equal(bounds.x, 116, "left inset conversion");
        Equal(bounds.y, 0, "bottom-up to top-down conversion");
        var dialog = MobileViewport.FitDialog(new Rect(-500, -100, 1600, 900), bounds);
        if (dialog.xMin < bounds.xMin || dialog.yMin < bounds.yMin
            || dialog.xMax > bounds.xMax + .01f || dialog.yMax > bounds.yMax + .01f)
            throw new Exception("Dialog extends outside safe bounds");
        Rect mirrored = MobileViewport.DialogBounds(new Rect(0, 63, 2274, 1143), 1206, 1.5f);
        Equal(mirrored.x, 0, "opposite landscape inset");
        Rect expanded = MobileViewport.FitDialog(new Rect(1100, 650, 1100, 800),
            MobileViewport.DialogBounds(inner, inner.height, 2));
        Equal(expanded.width, 1100, "restored dialog width on open display");
        Equal(expanded.height, 800, "restored dialog height on open display");
        Debug.Log("MOBILE VIEWPORT PROBE PASSED: Duo open/closed/open, manual setting, normal phones, safe-area dialogs");
    }
}
