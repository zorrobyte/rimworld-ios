using UnityEngine;

namespace RWBootstrap
{
    // Keep the requested scale while a smaller display temporarily needs less.
    // Folding back open can then restore it without changing the user's choice.
    public sealed class MobileViewport
    {
        static readonly float[] Scales = { 1f, 1.25f, 1.5f, 1.75f, 2f, 2.5f, 3f, 3.5f, 4f };
        const float HomeClearancePoints = 24f;
        // The tall Inspector tabs need 510 + 30 + 165 + 35 logical pixels.
        const float InspectorHeight = 741f;
        bool initialized;
        float requested, applied, lastDensity;
        Rect lastUsable;

        public float Resolve(float current, bool hasPreferences, Rect usablePixels, float density = 1f)
        {
            if (initialized && lastUsable == usablePixels && Mathf.Approximately(lastDensity, density)
                && Mathf.Approximately(current, applied))
                return applied;
            lastUsable = usablePixels;
            lastDensity = density;
            if (!initialized)
            {
                requested = hasPreferences ? current : 2f;
                initialized = true;
            }
            else if (!Mathf.Approximately(current, applied))
                requested = current; // the user changed the game's UI setting

            requested = Mathf.Clamp(requested, 1f, 4f);
            float inspectorPixels = usablePixels.height - Mathf.Max(0f, HomeClearancePoints * density - usablePixels.yMin);
            applied = requested;
            if (!Fits(applied, usablePixels, inspectorPixels))
            {
                applied = 1f;
                foreach (float candidate in Scales)
                    if (candidate <= requested && Fits(candidate, usablePixels, inspectorPixels)) applied = candidate;
            }
            return applied;
        }

        static bool Fits(float scale, Rect area, float inspectorPixels)
        {
            return area.width / scale >= 1024f && area.height / scale >= 768f
                && inspectorPixels / scale >= InspectorHeight;
        }

        public static Rect DialogBounds(Rect usablePixels, float screenHeight, float scale)
        {
            return new Rect(usablePixels.x / scale, (screenHeight - usablePixels.yMax) / scale,
                usablePixels.width / scale, usablePixels.height / scale);
        }

        public static Vector3Int HudInsets(Rect safeGui, Vector2 screen, float pointsToPixels, float uiScale)
        {
            float sideMargin = 12f * pointsToPixels;
            float homeMargin = HomeClearancePoints * pointsToPixels;
            return new Vector3Int(
                Mathf.CeilToInt(Mathf.Max(sideMargin, safeGui.xMin) / uiScale),
                Mathf.CeilToInt(Mathf.Max(sideMargin, screen.x - safeGui.xMax) / uiScale),
                Mathf.CeilToInt(Mathf.Max(homeMargin, screen.y - safeGui.yMax) / uiScale));
        }

        public static Rect InspectorTabs(Rect pane, float paneTop)
        {
            const float tabHeight = 30f;
            return new Rect(pane.xMin, paneTop - tabHeight, pane.width, tabHeight);
        }

        public static float ActionBarBottom(float hudBottom, float gizmoHeight, bool reserveGizmos,
            float uiScale, float pointsToPixels)
        {
            const float firstGizmoTop = 35f + 14f + 75f;
            float nativeHeight = reserveGizmos ? Mathf.Max(firstGizmoTop, gizmoHeight) : 35f;
            return hudBottom - nativeHeight * uiScale - 8f * pointsToPixels;
        }

        public static Rect FitDialog(Rect rect, Rect bounds)
        {
            rect.width = Mathf.Min(rect.width, bounds.width);
            rect.height = Mathf.Min(rect.height, bounds.height);
            rect.x = Mathf.Clamp(rect.x, bounds.xMin, bounds.xMax - rect.width);
            rect.y = Mathf.Clamp(rect.y, bounds.yMin, bounds.yMax - rect.height);
            return rect;
        }
    }
}
