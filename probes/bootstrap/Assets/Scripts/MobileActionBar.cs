#if UNITY_IOS && !UNITY_EDITOR
using System.Reflection;
using System.Runtime.InteropServices;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace RWBootstrap
{
    sealed class MobileActionBar
    {
        enum Button { None, Collapse, Expand, Pause, Play, Speed, Select, Rotate, Cancel, Draft, Undraft, Menu, Order }

        static readonly GUIContent[] Labels =
        {
            GUIContent.none, new GUIContent("‹"), new GUIContent("›"),
            new GUIContent("Pause"), new GUIContent("Play"), new GUIContent(""),
            new GUIContent("Select"), new GUIContent("↻"), new GUIContent("×"),
            new GUIContent("Draft"), new GUIContent("Undraft"), new GUIContent("Menu"), new GUIContent("Order")
        };
        static readonly GUIContent[] Speeds =
        {
            new GUIContent("1×"), new GUIContent("2×"), new GUIContent("3×"), new GUIContent("4×")
        };
        static readonly Color BarColor = new Color(.10f, .12f, .14f, .94f);
        static readonly Color ButtonColor = new Color(.20f, .23f, .26f, .95f);
        static readonly Color ActiveColor = new Color(.25f, .37f, .48f, 1f);
        static readonly Color PressedColor = new Color(.33f, .43f, .50f, 1f);
        static readonly FieldInfo PlacementRotation = typeof(Designator_Place).GetField(
            "placingRot", BindingFlags.Instance | BindingFlags.NonPublic);

        [DllImport("__Internal")] internal static extern void RWHaptics_Impact(int style);

        readonly Button[] buttons = new Button[7];
        ThumbBarLayout layout;
        GUIStyle labelStyle;
        int count;
        bool collapsed, ownsPointer;
        Button pressed;

        public bool BoxSelect { get; private set; }
        public bool OrderArmed { get; private set; }
        public void ResetOrder() => OrderArmed = false;
        public Rect Bounds => layout.Bounds;
        public void FinishBoxSelect() => BoxSelect = false;

        public void ClearPointer()
        {
            ownsPointer = false;
            pressed = Button.None;
        }

        public void Refresh(TickManager ticks, Selector selector, bool colonyMap, MainButtonDef tab,
            bool designating, bool canOrder, bool reserveGizmos)
        {
            if (!canOrder) ResetOrder();
            count = 0;
            layout = default;
            if (ticks == null || (tab != null && tab != MainButtonDefOf.Inspect && tab != MainButtonDefOf.Architect))
                return;

            buttons[count++] = collapsed ? Button.Expand : Button.Collapse;
            if (!collapsed)
            {
                buttons[count++] = ticks.Paused ? Button.Play : Button.Pause;
                buttons[count++] = Button.Speed;
                if (colonyMap && !designating) buttons[count++] = Button.Select;
                if (colonyMap && designating)
                {
                    if (CanRotate()) buttons[count++] = Button.Rotate;
                    buttons[count++] = Button.Cancel;
                }
                else if (colonyMap && DraftState(selector, out bool allDrafted))
                    buttons[count++] = allDrafted ? Button.Undraft : Button.Draft;
                if (canOrder) buttons[count++] = OrderArmed ? Button.Cancel : Button.Order;
                if (MobileLayout.Compact) buttons[count++] = Button.Menu;
            }
            layout = MobileLayout.ActionBar(count, tab?.TabWindow, reserveGizmos);
        }

        public void OnGUI(Event evt)
        {
            if (evt.type == EventType.Repaint && Bounds.width > 0)
            {
                Draw();
                return;
            }

            if (evt.button != 0 || (evt.type != EventType.MouseDown
                && evt.type != EventType.MouseDrag && evt.type != EventType.MouseUp)) return;
            if (!ownsPointer && (evt.type != EventType.MouseDown || !Bounds.Contains(evt.mousePosition))) return;

            Button hit = Button.None;
            if (Bounds.Contains(evt.mousePosition))
                for (int i = 0; i < count; i++)
                    if (layout.Button(i).Contains(evt.mousePosition)) { hit = buttons[i]; break; }

            if (evt.type == EventType.MouseDown)
            {
                ownsPointer = true;
                pressed = hit;
            }
            else if (evt.type == EventType.MouseDrag && hit != pressed)
                pressed = Button.None;
            else if (evt.type == EventType.MouseUp)
            {
                if (ownsPointer && hit == pressed) Activate(hit);
                ClearPointer();
            }
            evt.Use();
        }

        void Draw()
        {
            if (labelStyle == null)
                labelStyle = new GUIStyle(GUI.skin.label)
                {
                    alignment = TextAnchor.MiddleCenter,
                    normal = { textColor = Color.white },
                    fontStyle = FontStyle.Bold
                };

            float points = MobileLayout.PointsToPixels;
            DrawRounded(Bounds, BarColor, 24f * points);
            for (int i = 0; i < count; i++)
            {
                Button button = buttons[i];
                Rect rect = layout.Button(i);
                bool active = (button == Button.Select && BoxSelect)
                    || button == Button.Play || button == Button.Undraft;
                DrawRounded(rect, button == pressed ? PressedColor : active ? ActiveColor : ButtonColor, 20f * points);
                GUIContent label = button == Button.Speed
                    ? Speeds[Mathf.Clamp((int)Find.TickManager.CurTimeSpeed - 1, 0, Speeds.Length - 1)]
                    : Labels[(int)button];
                labelStyle.fontSize = Mathf.RoundToInt(
                    (button == Button.Rotate || button == Button.Cancel ? 22f : 12f) * points);
                GUI.Label(rect, label, labelStyle);
            }
        }

        internal static void DrawRounded(Rect rect, Color color, float radius)
        {
            GUI.DrawTexture(rect, Texture2D.whiteTexture, ScaleMode.StretchToFill,
                true, 0f, color, 0f, radius);
        }

        void Activate(Button button)
        {
            switch (button)
            {
                case Button.Collapse: collapsed = true; ResetOrder(); break;
                case Button.Expand: collapsed = false; break;
                case Button.Pause:
                case Button.Play: Find.TickManager.TogglePaused(); break;
                case Button.Speed: ChangeSpeed(1, true); break;
                case Button.Select: ResetOrder(); BoxSelect = !BoxSelect; RWHaptics_Impact(2); break;
                case Button.Order: BoxSelect = false; OrderArmed = true; RWHaptics_Impact(2); break;
                case Button.Rotate: Rotate(); break;
                case Button.Cancel: if (OrderArmed) ResetOrder(); else Cancel(); break;
                case Button.Draft:
                case Button.Undraft: ToggleDraft(); break;
                case Button.Menu: Find.MainTabsRoot.ToggleTab(MainButtonDefOf.Menu); break;
            }
        }

        public static void ChangeSpeed(int direction, bool wrap = false)
        {
            var ticks = Find.TickManager;
            if (ticks == null) return;
            TimeSpeed current = ticks.CurTimeSpeed;
            TimeSpeed speed = (TimeSpeed)MobileControls.NextSpeed((int)current, direction, wrap);
            if (speed != current) ticks.CurTimeSpeed = speed;
        }

        static bool CanRotate()
        {
            return PlacementRotation != null
                && Find.DesignatorManager?.SelectedDesignator is Designator_Place place
                && place.PlacingDef is ThingDef def && def.rotatable;
        }

        public static void RotateOrDraft()
        {
            if (Find.DesignatorManager?.SelectedDesignator != null) Rotate();
            else ToggleDraft();
        }

        static void Rotate()
        {
            if (!CanRotate()) return;
            var place = (Designator_Place)Find.DesignatorManager.SelectedDesignator;
            var rotation = (Rot4)PlacementRotation.GetValue(place);
            rotation.Rotate(RotationDirection.Clockwise);
            PlacementRotation.SetValue(place, rotation);
            SoundDefOf.DragSlider.PlayOneShotOnCamera();
            RWHaptics_Impact(0);
        }

        static bool Draftable(Pawn pawn)
        {
            return pawn != null && pawn.IsColonistPlayerControlled && pawn.Spawned
                && pawn.drafter != null && !pawn.Downed && !pawn.Deathresting;
        }

        static bool DraftState(Selector selector, out bool allDrafted)
        {
            allDrafted = true;
            bool any = false;
            var selected = selector.SelectedObjectsListForReading;
            for (int i = 0; i < selected.Count; i++)
            {
                if (!(selected[i] is Pawn pawn) || !Draftable(pawn)) continue;
                any = true;
                allDrafted &= pawn.Drafted;
            }
            return any;
        }

        static void ToggleDraft()
        {
            if (!DraftState(Find.Selector, out bool allDrafted)) return;
            var pawns = Find.Selector.SelectedPawns;
            for (int i = 0; i < pawns.Count; i++)
                if (Draftable(pawns[i])) pawns[i].drafter.Drafted = !allDrafted;
            (allDrafted ? SoundDefOf.DraftOff : SoundDefOf.DraftOn).PlayOneShotOnCamera();
            RWHaptics_Impact(1);
        }

        static Window TopDialog()
        {
            var windows = Find.WindowStack;
            for (int i = windows.Count - 1; i >= 0; i--)
            {
                var window = windows[i];
                if (window is FloatMenu || (window.layer == WindowLayer.Dialog && !(window is ImmediateWindow)))
                    return window;
            }
            return null;
        }

        static bool Closeable(Window window)
        {
            return window is FloatMenu || window.closeOnCancel || window.doCloseX || window.doCloseButton;
        }

        public static bool HasCancelWindow()
        {
            var window = TopDialog();
            if (window != null) return Closeable(window);
            var tab = Find.MainTabsRoot?.OpenTab;
            return tab != null && tab != MainButtonDefOf.Inspect;
        }

        public static void Cancel()
        {
            var designators = Find.DesignatorManager;
            var dialog = TopDialog();
            var tabs = Find.MainTabsRoot;
            if (designators?.SelectedDesignator != null)
                designators.Deselect();
            else if (dialog != null)
            {
                if (!Closeable(dialog)) return;
                dialog.Close();
            }
            else if (tabs?.OpenTab != null && tabs.OpenTab != MainButtonDefOf.Inspect)
                tabs.EscapeCurrentTab();
            else if (WorldRendererUtility.WorldSelected)
            {
                var selector = Find.WorldSelector;
                if (selector == null || selector.NumSelectedObjects == 0) return;
                selector.ClearSelection();
            }
            else
            {
                var selector = Find.Selector;
                if (selector == null || selector.NumSelected == 0) return;
                selector.ClearSelection();
            }
            RWHaptics_Impact(0);
        }
    }
}
#endif
