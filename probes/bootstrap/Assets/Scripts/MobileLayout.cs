using System;
using System.IO;
using System.Runtime.InteropServices;
using UnityEngine;

namespace RWBootstrap
{
    // The retail recommendation uses Screen.currentResolution, which remains
    // portrait on iOS. Choose a landscape default and fit dialogs to the view.
    [DefaultExecutionOrder(-110)]
    public class MobileLayout : MonoBehaviour
    {
#if UNITY_IOS && !UNITY_EDITOR
        public static int Revision { get; private set; }
        public static bool Compact { get; private set; }
        public static Rect SafeGuiArea { get; private set; }
        const float MainTabsHeight = 35f;
        static Vector3Int hudInsets;
        static float HudBottomPixels => (Verse.UI.screenHeight - hudInsets.z) * Verse.Prefs.UIScale;
        public static bool IsFooterOrHomeGutter(Vector2 point) =>
            SafeGuiArea.height > 0f && point.y >= HudBottomPixels - MainTabsHeight * Verse.Prefs.UIScale;
        public static float PointsToPixels { get; private set; } = 1f;
        bool initialized;
        int width, height;
        Rect lastArea, dialogBounds;
        float lastScale;
        readonly MobileViewport viewport = new MobileViewport();
        [DllImport("__Internal")] static extern bool RWViewport_GetSafeArea(
            out float x, out float y, out float width, out float height, out float density);

        static Rect UsableArea(int width, int height, out float density)
        {
            // UIKit's current Unity view follows the active scene/display on Duo.
            // Older Unity screen metadata may still describe the previous display.
            float x, y, w, h;
            if (RWViewport_GetSafeArea(out x, out y, out w, out h, out density))
                return new Rect(x * width, y * height, w * width, h * height);
            Rect area = Screen.safeArea;
            return area.width > 0 && area.height > 0 ? area : new Rect(0, 0, width, height);
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Spawn()
        {
            var go = new GameObject("MobileLayout");
            DontDestroyOnLoad(go);
            go.AddComponent<MobileLayout>();
        }

        public static ThumbBarLayout ActionBar(int buttons, Verse.Window leftPanel, bool reserveGizmos)
        {
            float scale = Verse.Prefs.UIScale;
            float gap = 8f * PointsToPixels;
            float bottom = MobileViewport.ActionBarBottom(HudBottomPixels,
                reserveGizmos ? Verse.GizmoGridDrawer.HeightDrawnRecently : 0f,
                reserveGizmos, scale, PointsToPixels);
            float left = hudInsets.x * scale + gap;
            if (leftPanel != null)
                left = Mathf.Max(left, leftPanel.windowRect.xMax * scale + gap);
            float right = Screen.width - (hudInsets.y + 170f) * scale - gap;
            return ThumbBarLayout.Fit(SafeGuiArea, bottom, left, right, PointsToPixels, buttons);
        }

        void Update()
        {
            if (!GameDataInstaller.IsReady || !Verse.PlayDataLoader.Loaded) return;
            var windows = Verse.Find.WindowStack;
            if (windows == null || Verse.LongEventHandler.AnyEventNowOrWaiting) return;
            int screenWidth = Screen.width, screenHeight = Screen.height;
            Rect area = UsableArea(screenWidth, screenHeight, out float pixelsPerPoint);
            pixelsPerPoint = Mathf.Max(1f, pixelsPerPoint);
            bool first = !initialized;
            float previous = Verse.Prefs.UIScale;
            float scale = viewport.Resolve(previous, !first || File.Exists(Verse.GenFilePaths.PrefsFilePath),
                area, pixelsPerPoint);
            if (!Mathf.Approximately(previous, scale))
            {
                Verse.Prefs.UIScale = scale;
                Verse.GenUI.ClearLabelWidthCache();
                // Display switches are temporary. Retain the requested saved scale.
                if (first) Verse.Prefs.Save();
            }
            initialized = true;
            if (first || width != screenWidth || height != screenHeight || lastArea != area
                || !Mathf.Approximately(lastScale, scale) || !Mathf.Approximately(PointsToPixels, pixelsPerPoint))
            {
                width = screenWidth; height = screenHeight;
                PointsToPixels = pixelsPerPoint;
                SafeGuiArea = MobileViewport.DialogBounds(area, height, 1f);
                dialogBounds = MobileViewport.DialogBounds(area, height, scale);
                Compact = height / scale < 900f;
                lastArea = area; lastScale = scale;
                Revision++;
                // ResolutionChanged reads these fields before the next OnGUI pass.
                Verse.UI.screenWidth = Mathf.RoundToInt(width / scale);
                Verse.UI.screenHeight = Mathf.RoundToInt(height / scale);
                hudInsets = MobileViewport.HudInsets(SafeGuiArea, new Vector2(width, height), pixelsPerPoint, scale);
                Verse.iOSPatch.MobileHudBridge.Left = hudInsets.x;
                Verse.iOSPatch.MobileHudBridge.Right = hudInsets.y;
                Verse.iOSPatch.MobileHudBridge.Bottom = hudInsets.z;
                for (int i = 0; i < windows.Count; i++) windows[i]?.Notify_ResolutionChanged();
                BootLog.Write("[LAYOUT] " + width + "x" + height + " safe=" + area
                    + " UI scale=" + scale + " HUD insets=" + hudInsets + " model=" + SystemInfo.deviceModel);
            }
            for (int i = 0; i < windows.Count; i++)
            {
                var window = windows[i];
                if (window == null) continue;
                if (window.layer != Verse.WindowLayer.Dialog) continue;
                Rect rect = window.windowRect;
                if (rect.width <= 0 || rect.height <= 0) continue;
                window.windowRect = MobileViewport.FitDialog(rect, dialogBounds);
            }
        }
#endif
    }
}
