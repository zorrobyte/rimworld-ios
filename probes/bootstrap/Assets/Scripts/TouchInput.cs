using UnityEngine;

#if UNITY_IOS && !UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using RimWorld;
using RimWorld.Planet;
using Verse;
#endif

namespace RWBootstrap
{
    [DefaultExecutionOrder(-100)] // Before the native game camera and selector consume input.
    public class TouchInput : MonoBehaviour
    {
#if UNITY_IOS && !UNITY_EDITOR
        enum Gesture { None, Tap, UI, Scroll, Dock, Pan, NativeDrag, Box, Hold, Order, Pair, Suppressed }

        [DllImport("__Internal")] static extern bool RWGestures_Install();
        [DllImport("__Internal")] static extern bool RWDevice_ThermalLimited();
        [DllImport("__Internal")] static extern float RWGestures_TakeScrollY();
        [DllImport("__Internal")] static extern float RWGestures_TakePinch();
        [DllImport("__Internal")] static extern int RWKeys_CameraMask();
        [DllImport("__Internal")] static extern int RWPad_Poll(out float x, out float y, out float l2, out float r2);

        const int DownSpeed = 1, UpSpeed = 2, Pause = 4, Context = 8, Cancel = 16;

        static readonly Vector2[] RingDirections = MakeRing();
        static readonly Color RingFill = new Color(1f, .93f, .75f, .90f);
        static readonly Color RingTrack = new Color(.15f, .17f, .18f, .64f);

        readonly MobileFrameRate frameRate = new MobileFrameRate();
        readonly MobileActionBar bar = new MobileActionBar();
        readonly List<Touch> directTouches = new List<Touch>(5);

        Gesture gesture;
        TwoFingerTap pair;
        int firstId, secondId;
        Vector2 start, fingerPosition, previousMid, panVelocity;
        Rect scrollViewport, scrollContent, scrollKey;
        Vector2 scrollDelta, scrollVelocity;
        float lastScrollAt;
        Window scrollWindow;
        bool hasScrollView;
        GUIStyle targetLabel;
        readonly GUIContent targetContent = new GUIContent();
        IntVec3 lastTarget;
        Vector2Int lastDragSize;
        bool lastTargetWasDrag;
        DoubleTap mapTap;
        bool pendingSelect;
        Vector2 selectionPointer;
        float beganAt, previousDistance, lastPanAt, holdProgress;
        bool pairCamera, orderEligible;
        int suppressThrough = -1;
        int boxThrough = -1;
        int screenWidth, screenHeight, layoutRevision;
        int lastKeyMask, queuedButtons;
        bool gesturesInstalled, loggedError, pendingOrder, pendingCancel;
        bool playing, mapCamera, worldCamera, blocked, designating, targeting, thermalLimited;
        float nextThermalPoll;
        Map previousMap;
        MainButtonDef previousTab;
        bool previousWorld;
        WindowStack windows;
        Map currentMap;
        Selector selector;
        DesignatorManager designators;
        CameraDriver mapDriver;
        WorldCameraDriver worldDriver;
        Camera camera;
        TickManager ticks;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Spawn()
        {
            var go = new GameObject("TouchInput");
            DontDestroyOnLoad(go);
            var input = go.AddComponent<TouchInput>();
            Verse.iOSPatch.MobileScrollBridge.Scroll = input.ScrollView;
        }

        void Update()
        {
            try { Tick(); }
            catch (Exception ex) { LogError(ex); }
        }

        void Tick()
        {
            var playRoot = Find.UIRoot as UIRoot_Play;
            playing = Current.ProgramState == ProgramState.Playing && playRoot != null;
            int sleepTimeout = playing ? SleepTimeout.NeverSleep : SleepTimeout.SystemSetting;
            if (Screen.sleepTimeout != sleepTimeout) Screen.sleepTimeout = sleepTimeout;

            windows = Find.WindowStack;
            bool ready = windows != null && !LongEventHandler.ShouldWaitForEvent;
            bool worldSelected = ready && WorldRendererUtility.WorldSelected;
            var game = playing ? Current.Game : null;
            currentMap = ready ? game?.CurrentMap : null;
            var tab = ready && playing ? playRoot.mainButtonsRoot.tabs.OpenTab : null;
            selector = playRoot?.mapUI.selector;
            designators = playRoot?.mapUI.designatorManager;
            ticks = game?.tickManager;
            blocked = !ready || windows.WindowsPreventCameraMotion || windows.NonImmediateDialogWindowOpen;
            mapDriver = !blocked && !worldSelected && currentMap != null && game.PlayerHasControl
                ? Current.CameraDriver : null;
            worldDriver = !blocked && worldSelected ? Find.WorldCameraDriver : null;
            mapCamera = mapDriver != null && selector != null;
            worldCamera = worldDriver != null;
            camera = mapCamera ? Current.Camera : null;
            designating = mapCamera && designators?.SelectedDesignator != null;
            targeting = mapCamera && playRoot.mapUI.targeter.IsTargeting;
            bool canOrder = mapCamera && !designating && !targeting && HasOrderPawn();
            bool reserveGizmos = mapCamera && (tab == MainButtonDefOf.Architect || selector.NumSelected > 0);
            bar.Refresh(!blocked ? ticks : null, selector, mapCamera, tab, designating, canOrder, reserveGizmos);

            float now = Time.unscaledTime;
            float delta = Mathf.Min(Time.unscaledDeltaTime, .05f);
            int touches = Input.touchCount;
            bool input = touches > 0 || Input.GetMouseButtonDown(0) || Input.GetMouseButton(2) || Input.anyKeyDown;

            bool resized = screenWidth != Screen.width || screenHeight != Screen.height || layoutRevision != MobileLayout.Revision;
            if (resized)
            {
                if (screenWidth != 0 && (touches > 0 || gesture != Gesture.None)) Suppress();
                screenWidth = Screen.width;
                screenHeight = Screen.height;
                layoutRevision = MobileLayout.Revision;
                gesturesInstalled = false;
                panVelocity = Vector2.zero;
                pendingCancel = pendingOrder = pendingSelect = false;
                mapTap.Reset();
                StopScroll();
                bar.ClearPointer();
            }
            bool viewChanged = previousMap != currentMap || previousWorld != worldSelected;
            if (viewChanged || previousTab != tab || blocked || designating)
                panVelocity = Vector2.zero;
            if (viewChanged || (previousTab != tab && tab != MainButtonDefOf.Inspect))
            {
                mapTap.Reset();
                StopScroll();
            }
            if (blocked || designating || targeting) mapTap.Reset();
            if (viewChanged)
            {
                bar.ResetOrder();
                if (gesture != Gesture.None) Suppress();
            }
            previousMap = currentMap;
            previousTab = tab;
            previousWorld = worldSelected;

            if (!gesturesInstalled) gesturesInstalled = RWGestures_Install();
            input |= TrackpadZoom();
            input |= KeyboardDolly();
            input |= Gamepad(delta, touches == 0);
            input |= Touches(now, delta, touches);

            if (now >= nextThermalPoll)
            {
                nextThermalPoll = now + 1f;
                thermalLimited = RWDevice_ThermalLimited();
            }
            int rate = frameRate.Resolve(now, ticks?.Paused ?? false, input, thermalLimited);
            if (Application.targetFrameRate != rate) Application.targetFrameRate = rate;
        }

        bool Touches(float now, float seconds, int touchCount)
        {
            directTouches.Clear();
            scrollDelta = Vector2.zero;
            int active = 0;
            Touch first = default, second = default;
            for (int i = 0; i < touchCount; i++)
            {
                Touch touch = Input.GetTouch(i);
                if (touch.type != TouchType.Direct) continue;
                directTouches.Add(touch);
                if (!IsDown(touch)) continue;
                if (active == 0) first = touch;
                else if (active == 1) second = touch;
                active++;
            }

            if (gesture == Gesture.Suppressed)
            {
                ClaimGesture();
                if (active == 0) gesture = Gesture.None;
                return false;
            }
            if (gesture == Gesture.Pair)
            {
                UpdatePair(now, active);
                return false;
            }
            if (active == 0)
            {
                if (gesture == Gesture.None && panVelocity != Vector2.zero)
                {
                    Vector2 delta = MobileControls.Coast(ref panVelocity, seconds);
                    Pan(delta);
                    return delta != Vector2.zero;
                }
                if (gesture == Gesture.None)
                    return CoastScroll(seconds);
                EndSingle(now);
                return false;
            }

            if (gesture == Gesture.None) BeginSingle(first, now);
            if (active > 2)
            {
                Suppress();
                return false;
            }
            if (active == 2)
            {
                if (first.fingerId != firstId)
                {
                    Touch swap = first;
                    first = second;
                    second = swap;
                }
                if (first.fingerId != firstId || gesture == Gesture.Dock)
                {
                    Suppress();
                    return false;
                }
                BeginPair(first, second);
                return false;
            }
            if (first.fingerId != firstId)
            {
                Suppress();
                return false;
            }
            UpdateSingle(first, now, seconds);
            return false;
        }

        static bool IsDown(Touch touch) => touch.phase != TouchPhase.Ended && touch.phase != TouchPhase.Canceled;

        bool TryTouch(int id, out Touch touch)
        {
            for (int i = 0; i < directTouches.Count; i++)
            {
                touch = directTouches[i];
                if (touch.fingerId == id) return true;
            }
            touch = default;
            return false;
        }

        float Threshold => Mathf.Max(12f, 9f * MobileLayout.PointsToPixels);
        static Vector2 GuiPoint(Vector2 position) => new Vector2(position.x, Screen.height - position.y);
        bool OverWindow(Vector2 position)
        {
            Vector2 gui = GuiPoint(position);
            if (bar.Bounds.Contains(gui) || (playing && MobileLayout.IsFooterOrHomeGutter(gui)))
                return true;
            var logical = gui / Prefs.UIScale;
            if (windows?.GetWindowAt(logical) != null) return true;
            if (playing && windows?.WindowOfType<MainTabWindow_Inspect>() is MainTabWindow_Inspect inspector
                && inspector.AnythingSelected)
                return MobileViewport.InspectorTabs(inspector.windowRect, inspector.PaneTopY).Contains(logical);
            return false;
        }

        void BeginSingle(Touch touch, float now)
        {
            panVelocity = Vector2.zero;
            holdProgress = 0f;
            firstId = touch.fingerId;
            start = fingerPosition = touch.position;
            beganAt = now;
            orderEligible = false;
            StopScroll();
            if (bar.Bounds.Contains(GuiPoint(start))) gesture = Gesture.Dock;
            else if ((!mapCamera && !worldCamera) || OverWindow(start)) gesture = Gesture.UI;
            else if (designating) gesture = Gesture.NativeDrag;
            else if (mapCamera && bar.OrderArmed) gesture = Gesture.Order;
            else if (mapCamera && bar.BoxSelect) gesture = Gesture.Box;
            else
            {
                gesture = Gesture.Tap;
                orderEligible = mapCamera && !targeting && HasOrderPawn();
            }
            if (gesture != Gesture.Tap || !mapCamera) mapTap.Reset();
        }

        void UpdateSingle(Touch finger, float now, float seconds)
        {
            fingerPosition = finger.position;
            if (gesture == Gesture.UI || gesture == Gesture.Scroll)
            {
                UpdateScroll(finger, now, seconds);
                return;
            }
            if (gesture == Gesture.Order)
            {
                ClaimGesture();
                if (!mapCamera || !bar.OrderArmed) { Suppress(); return; }
                if ((finger.position - start).sqrMagnitude <= Threshold * Threshold) return;
                gesture = Gesture.Pan;
            }
            if (gesture == Gesture.Hold) { ClaimGesture(); return; }
            if (gesture != Gesture.Tap && gesture != Gesture.Pan) return;
            if (!mapCamera && !worldCamera)
            {
                Suppress();
                return;
            }
            if (gesture == Gesture.Tap && (finger.position - start).sqrMagnitude > Threshold * Threshold)
            {
                mapTap.Reset();
                gesture = Gesture.Pan;
            }

            if (gesture == Gesture.Pan)
            {
                ClaimGesture();
                Pan(finger.deltaPosition);
                if (seconds > 0f && !designating)
                {
                    Vector2 velocity = Vector2.ClampMagnitude(finger.deltaPosition / seconds, Screen.height * 3f);
                    panVelocity = Vector2.Lerp(panVelocity, velocity, 1f - Mathf.Exp(-24f * seconds));
                    if (finger.deltaPosition != Vector2.zero) lastPanAt = now;
                }
                return;
            }

            if (!orderEligible || !mapCamera || designating || targeting || !HasOrderPawn()) { holdProgress = 0f; return; }
            float held = now - beganAt;
            holdProgress = MobileControls.HoldProgress(held);
            if (held >= MobileControls.LongPressSeconds)
            {
                gesture = Gesture.Hold;
                mapTap.Reset();
                ClaimGesture();
                pendingOrder = true;
            }
        }

        void UpdateScroll(Touch finger, float now, float seconds)
        {
            if (!hasScrollView) return;
            if (scrollWindow != WindowAt(start))
            {
                if (gesture == Gesture.Scroll) Suppress();
                return;
            }
            Vector2 travel = MobileControls.ScrollDelta(finger.position - start, scrollViewport, scrollContent);
            if (gesture == Gesture.UI && travel.sqrMagnitude <= Threshold * Threshold) return;
            if (DragAndDropWidget.Dragging || Widgets.Painting || ReorderableWidget.Dragging)
            {
                StopScroll();
                return;
            }
            gesture = Gesture.Scroll;
            suppressThrough = Time.frameCount + 1;
            scrollDelta = MobileControls.ScrollDelta(finger.deltaPosition / Prefs.UIScale, scrollViewport, scrollContent);
            if (seconds <= 0f) return;
            Vector2 speed = Vector2.ClampMagnitude(scrollDelta / seconds, Screen.height * 3f / Prefs.UIScale);
            scrollVelocity = Vector2.Lerp(scrollVelocity, speed, 1f - Mathf.Exp(-24f * seconds));
            if (scrollDelta != Vector2.zero) lastScrollAt = now;
        }

        bool CoastScroll(float seconds)
        {
            if (scrollVelocity == Vector2.zero) return false;
            if (scrollWindow != WindowAt(start) || Input.GetMouseButtonDown(0))
            {
                StopScroll();
                return false;
            }
            scrollDelta = MobileControls.Coast(ref scrollVelocity, seconds);
            return scrollDelta != Vector2.zero;
        }

        void StopScroll()
        {
            hasScrollView = false;
            scrollWindow = null;
            scrollDelta = scrollVelocity = Vector2.zero;
        }

        Window WindowAt(Vector2 screenPoint) => windows?.GetWindowAt(GuiPoint(screenPoint) / Prefs.UIScale);

        Vector2 ScrollView(Rect viewport, Vector2 position, Rect content, bool showScrollbars)
        {
            var evt = Event.current;
            bool coasting = gesture == Gesture.None && scrollDelta != Vector2.zero && evt.type == EventType.Repaint;
            if (gesture != Gesture.UI && gesture != Gesture.Scroll && !coasting) return position;
            Vector2 corner = GUIUtility.GUIToScreenPoint(viewport.position);
            Rect key = new Rect(corner, viewport.size);
            if (gesture == Gesture.UI && evt.type == EventType.MouseDown)
            {
                bool vertical = content.height > viewport.height;
                bool horizontal = content.width > viewport.width;
                if (!vertical && !horizontal) return position;
                Rect hit = viewport;
                if (showScrollbars && vertical) hit.xMax -= 16f;
                if (showScrollbars && horizontal) hit.yMax -= 16f;
                if (hit.Contains(evt.mousePosition))
                {
                    hasScrollView = true;
                    scrollWindow = WindowAt(start);
                    scrollKey = key;
                    scrollViewport = viewport;
                    scrollContent = content;
                }
            }
            if ((!coasting && gesture != Gesture.Scroll) || key != scrollKey || scrollDelta == Vector2.zero)
                return position;
            var next = MobileControls.ScrollPosition(position, scrollDelta, viewport, content);
            MobileControls.StopAtScrollEdge(ref scrollVelocity, position, scrollDelta, next);
            scrollDelta = Vector2.zero;
            return next;
        }

        void EndSingle(float now)
        {
            bool ended = TryTouch(firstId, out Touch touch) && touch.phase == TouchPhase.Ended;
            if (gesture == Gesture.Box || gesture == Gesture.NativeDrag)
            {
                if (ended && mapCamera)
                {
                    boxThrough = Time.frameCount;
                    if (gesture == Gesture.Box)
                    {
                        Vector3 worldStart = UI.UIToMapPosition(start / Prefs.UIScale);
                        Vector3 worldEnd = UI.UIToMapPosition(touch.position / Prefs.UIScale);
                        if (selector.dragBox.active && (worldEnd - worldStart).sqrMagnitude > .25f)
                            bar.FinishBoxSelect();
                    }
                }
                else ClaimGesture();
            }
            if (gesture == Gesture.Scroll)
            {
                suppressThrough = Time.frameCount + 1;
                if (!ended || now - lastScrollAt > .09f) scrollVelocity = Vector2.zero;
            }
            if (gesture == Gesture.Tap && mapCamera && !targeting)
            {
                if (ended && now - beganAt < MobileControls.LongPressSeconds
                    && (touch.position - start).sqrMagnitude <= Threshold * Threshold
                    && !OverWindow(touch.position))
                {
                    if (mapTap.Release(now, touch.position, Threshold)
                        && ((Vector2)Input.mousePosition - touch.position).sqrMagnitude <= Threshold * Threshold)
                    {
                        selectionPointer = touch.position;
                        pendingSelect = true;
                        ClaimGesture();
                    }
                }
                else mapTap.Reset();
            }
            if (gesture == Gesture.Order)
            {
                ClaimGesture();
                if (ended && mapCamera && bar.OrderArmed && !OverWindow(touch.position)
                    && (touch.position - start).sqrMagnitude <= Threshold * Threshold)
                {
                    fingerPosition = touch.position;
                    pendingOrder = true;
                    bar.ResetOrder();
                }
            }
            if (gesture == Gesture.Pan || gesture == Gesture.Hold) ClaimGesture();
            if (gesture != Gesture.Pan || !ended || now - lastPanAt > .09f || designating)
                panVelocity = Vector2.zero;
            holdProgress = 0f;
            gesture = Gesture.None;
        }

        void BeginPair(Touch first, Touch second)
        {
            pairCamera = (mapCamera || worldCamera) && gesture != Gesture.UI && gesture != Gesture.Scroll && gesture != Gesture.Hold
                && !OverWindow(first.position) && !OverWindow(second.position);
            bool canCancelFromUI = playing && windows != null && MobileActionBar.HasCancelWindow();
            pair.Begin(beganAt, start, first.position, second.position, Threshold,
                playing && (pairCamera || canCancelFromUI));
            secondId = second.fingerId;
            previousDistance = Vector2.Distance(first.position, second.position);
            previousMid = (first.position + second.position) * .5f;
            panVelocity = Vector2.zero;
            holdProgress = 0f;
            pendingOrder = false;
            gesture = Gesture.Pair;
            mapTap.Reset();
            StopScroll();
            ClaimGesture();
        }

        void UpdatePair(float now, int active)
        {
            ClaimGesture();
            bool hasFirst = TryTouch(firstId, out Touch first);
            bool hasSecond = TryTouch(secondId, out Touch second);
            bool firstDown = hasFirst && IsDown(first);
            bool secondDown = hasSecond && IsDown(second);
            if (active > (firstDown ? 1 : 0) + (secondDown ? 1 : 0))
            {
                Suppress();
                return;
            }
            if (first.phase == TouchPhase.Canceled || second.phase == TouchPhase.Canceled
                || (!hasFirst && !pair.FirstEnded) || (!hasSecond && !pair.SecondEnded))
                pair.Invalidate();

            pair.Sample(now, first.position, second.position, !firstDown, !secondDown);
            if (active == 0)
            {
                pendingCancel = pair.CanTap && pair.BothEnded;
                gesture = Gesture.None;
                return;
            }
            if (!firstDown || !secondDown)
            {
                pairCamera = false; // Stay claimed until the last finger lifts.
                return;
            }
            if (!pairCamera || pair.CanTap || (!mapCamera && !worldCamera)) return;

            Vector2 mid = (first.position + second.position) * .5f;
            float distance = Vector2.Distance(first.position, second.position);
            float zoom = previousDistance > 1f && distance > 1f ? previousDistance / distance : 1f;
            if (mapCamera && (zoom != 1f || mid != previousMid) && camera != null)
                AnchorZoom(zoom, previousMid, mid);
            else
            {
                Zoom(zoom);
                Pan(mid - previousMid);
            }
            previousDistance = distance;
            previousMid = mid;
        }

        void ClaimGesture()
        {
            suppressThrough = Time.frameCount + 1;
            if (selector == null) return;
            selector.dragBox.active = false;
            var worldSelector = Current.Game?.World?.UI?.selector;
            if (worldSelector != null) worldSelector.dragBox.active = false;
            var dragger = designators?.Dragger;
            if (dragger != null && dragger.Dragging) dragger.EndDrag();
        }

        void Suppress()
        {
            gesture = Gesture.Suppressed;
            panVelocity = Vector2.zero;
            holdProgress = 0f;
            pendingOrder = pendingSelect = false;
            mapTap.Reset();
            StopScroll();
            bar.ClearPointer();
            bar.ResetOrder();
            ClaimGesture();
        }

        bool TrackpadZoom()
        {
            float scroll = RWGestures_TakeScrollY();
            float pinch = RWGestures_TakePinch();
            if ((scroll == 0f && pinch == 1f) || (!mapCamera && !worldCamera) || OverWindow(Input.mousePosition))
                return false;
            Zoom(Mathf.Exp(scroll * .004f) / (pinch > .01f ? pinch : 1f));
            return true;
        }

        bool KeyboardDolly()
        {
            int mask = RWKeys_CameraMask();
            if (mask < 0 || !mapCamera || GUIUtility.keyboardControl != 0) return false;
            if (mask != 0 || lastKeyMask != 0 || (Input.anyKey && UnityCameraKeyHeld()))
            {
                float rate = mapDriver.config.dollyRateKeys;
                Vector2 dolly = Vector2.zero;
                if ((mask & (2 | 32)) != 0) dolly.x = -rate;
                if ((mask & (8 | 128)) != 0) dolly.x = rate;
                if ((mask & (1 | 16)) != 0) dolly.y = rate;
                if ((mask & (4 | 64)) != 0) dolly.y = -rate;
                mapDriver.RWDesiredDolly = dolly;
                if (mask == 0 && lastKeyMask != 0) mapDriver.RWVelocity = Vector3.zero;
            }
            lastKeyMask = mask;
            return mask != 0;
        }

        static bool UnityCameraKeyHeld()
        {
            return Input.GetKey(KeyCode.W) || Input.GetKey(KeyCode.A) || Input.GetKey(KeyCode.S)
                || Input.GetKey(KeyCode.D) || Input.GetKey(KeyCode.UpArrow) || Input.GetKey(KeyCode.LeftArrow)
                || Input.GetKey(KeyCode.DownArrow) || Input.GetKey(KeyCode.RightArrow);
        }

        bool Gamepad(float seconds, bool cameraAllowed)
        {
            int buttons = RWPad_Poll(out float x, out float y, out float l2, out float r2);
            if (buttons < 0) return false;
            if (playing && windows != null) queuedButtons |= buttons;
            if (!cameraAllowed || (!mapCamera && !worldCamera)) return buttons != 0;

            Vector2 stick = MobileControls.ControllerStick(new Vector2(x, y));
            float trigger = r2 - l2;
            if (stick != Vector2.zero || Mathf.Abs(trigger) > .02f)
            {
                panVelocity = Vector2.zero;
                Pan(-stick * (Screen.height * .85f * seconds));
                if (Mathf.Abs(trigger) > .02f) Zoom(Mathf.Exp(-trigger * 1.8f * seconds));
                return true;
            }
            return buttons != 0;
        }

        void AnchorZoom(float factor, Vector2 oldMid, Vector2 mid)
        {
            float oldSize = mapDriver.RootSize;
            float size = Mathf.Clamp(oldSize * factor, mapDriver.config.sizeRange.min, mapDriver.config.sizeRange.max);
            Vector2 pan = MobileControls.AnchorPan(oldMid, mid, camera.pixelRect, oldSize, size);
            if (size == oldSize)
            {
                mapDriver.RWDesiredDollyRaw += pan;
                return;
            }

            // Drive the actual orthographic size so the view stays under the pinch midpoint.
            Vector3 root = mapDriver.RWRootPos;
            root.x += pan.x;
            root.z += pan.y;
            mapDriver.SetRootPosAndSize(root, size);
        }

        void Zoom(float factor)
        {
            if (factor == 1f) return;
            if (mapCamera)
                mapDriver.RWDesiredSize = Mathf.Clamp(mapDriver.RWDesiredSize * factor,
                    mapDriver.config.sizeRange.min, mapDriver.config.sizeRange.max);
            else if (worldCamera)
                worldDriver.RWDesiredAltitude = Mathf.Clamp(worldDriver.RWDesiredAltitude * factor,
                    WorldCameraDriver.MinAltitude, 1100f);
        }

        void Pan(Vector2 delta)
        {
            if (delta == Vector2.zero) return;
            if (mapCamera)
                mapDriver.RWDesiredDollyRaw += -delta / Prefs.UIScale / UI.CurUICellSize() * Prefs.MapDragSensitivity;
            else if (worldCamera)
                worldDriver.RWDesiredRotationRaw += -delta / Prefs.UIScale / GenWorldUI.CurUITileSize()
                    * (.273f * Prefs.MapDragSensitivity);
        }

        void OnGUI()
        {
            var evt = Event.current;
            if (gesture == Gesture.Tap && mapCamera && !targeting && evt.type == EventType.MouseDown && evt.button == 0)
                evt.clickCount = 1; // Direct touch qualifies the second tap on release.
            bool suppress = Time.frameCount <= suppressThrough && evt.button == 0
                && (evt.type == EventType.MouseDown || evt.type == EventType.MouseDrag || evt.type == EventType.MouseUp);
            if (suppress)
            {
                if (gesture == Gesture.Scroll || (gesture == Gesture.None && hasScrollView))
                    GUIUtility.hotControl = 0;
                evt.Use();
            }

            Matrix4x4 matrix = GUI.matrix;
            GUI.matrix = Matrix4x4.identity;
            try
            {
                bool nativeDrag = gesture == Gesture.Box || gesture == Gesture.NativeDrag || Time.frameCount <= boxThrough;
                if (!nativeDrag || evt.type == EventType.Repaint) bar.OnGUI(evt);
                if (evt.type == EventType.Repaint && holdProgress > 0f) DrawHoldRing();
                if (evt.type == EventType.Repaint && gesture == Gesture.NativeDrag && designating
                    && !OverWindow(fingerPosition))
                    DrawBuildTarget();
                RunPendingActions();
            }
            catch (Exception ex) { LogError(ex); }
            finally { GUI.matrix = matrix; }
        }

        void RunPendingActions()
        {
            int buttons = queuedButtons;
            queuedButtons = 0;
            bool cancel = pendingCancel || (buttons & Cancel) != 0;
            bool order = pendingOrder;
            bool select = pendingSelect;
            pendingCancel = pendingOrder = pendingSelect = false;
            if (!playing || windows == null || LongEventHandler.ShouldWaitForEvent) return;
            if (cancel)
            {
                if (bar.OrderArmed) bar.ResetOrder();
                else MobileActionBar.Cancel();
                return;
            }
            if (blocked) return;
            if (select && mapCamera && !designating && !targeting
                && ((Vector2)Input.mousePosition - selectionPointer).sqrMagnitude <= Threshold * Threshold)
                selector.RWSelectMatchingUnderPointer();
            if ((buttons & Pause) != 0) ticks?.TogglePaused();
            if ((buttons & DownSpeed) != 0) MobileActionBar.ChangeSpeed(-1);
            if ((buttons & UpSpeed) != 0) MobileActionBar.ChangeSpeed(1);
            if ((buttons & Context) != 0 && mapCamera) MobileActionBar.RotateOrDraft();
            if (order && mapCamera && !designating && !targeting && OpenOrderMenu())
                MobileActionBar.RWHaptics_Impact(0);
        }

        void DrawHoldRing()
        {
            float scale = MobileLayout.PointsToPixels;
            float dot = 3.5f * scale;
            Vector2 center = GuiPoint(fingerPosition) - Vector2.one * (dot * .5f);
            int filled = Mathf.CeilToInt(holdProgress * RingDirections.Length);
            for (int i = 0; i < RingDirections.Length; i++)
            {
                Vector2 at = center + RingDirections[i] * (24f * scale);
                MobileActionBar.DrawRounded(new Rect(at.x, at.y, dot, dot), i < filled ? RingFill : RingTrack, dot * .5f);
            }
        }

        void DrawBuildTarget()
        {
            var cell = UI.UIToMapPosition(fingerPosition / Prefs.UIScale).ToIntVec3();
            if (camera == null || !cell.InBounds(currentMap)) return;
            var a = GuiPoint(camera.WorldToScreenPoint(new Vector3(cell.x, 0f, cell.z)));
            var b = GuiPoint(camera.WorldToScreenPoint(new Vector3(cell.x + 1, 0f, cell.z + 1)));
            var rect = Rect.MinMaxRect(Mathf.Min(a.x, b.x), Mathf.Min(a.y, b.y),
                Mathf.Max(a.x, b.x), Mathf.Max(a.y, b.y));
            float density = MobileLayout.PointsToPixels;
            float line = Mathf.Min(1.5f * density, rect.width * .5f, rect.height * .5f);
            MobileActionBar.DrawRounded(new Rect(rect.x, rect.y, rect.width, line), RingFill, 0f);
            MobileActionBar.DrawRounded(new Rect(rect.x, rect.yMax - line, rect.width, line), RingFill, 0f);
            MobileActionBar.DrawRounded(new Rect(rect.x, rect.y, line, rect.height), RingFill, 0f);
            MobileActionBar.DrawRounded(new Rect(rect.xMax - line, rect.y, line, rect.height), RingFill, 0f);

            Rect badge = MobileControls.BuildTargetLabel(GuiPoint(fingerPosition), MobileLayout.SafeGuiArea, density);
            if (badge.width <= 0 || badge.height <= 0) return;
            if (targetLabel == null)
                targetLabel = new GUIStyle(GUI.skin.label)
                {
                    alignment = TextAnchor.MiddleCenter,
                    normal = { textColor = Color.white }
                };
            targetLabel.fontSize = Mathf.RoundToInt(12f * density);
            MobileActionBar.DrawRounded(badge, new Color(.10f, .12f, .14f, .94f), 8f * density);
            var dragger = designators.Dragger;
            bool dragging = dragger.Dragging;
            var dragSize = default(Vector2Int);
            if (dragging)
            {
                var cells = dragger.DragCells;
                int minX = cell.x, maxX = cell.x, minZ = cell.z, maxZ = cell.z;
                for (int i = 0; i < cells.Count; i++)
                {
                    minX = Mathf.Min(minX, cells[i].x);
                    maxX = Mathf.Max(maxX, cells[i].x);
                    minZ = Mathf.Min(minZ, cells[i].z);
                    maxZ = Mathf.Max(maxZ, cells[i].z);
                }
                dragSize = new Vector2Int(maxX - minX + 1, maxZ - minZ + 1);
            }
            if (string.IsNullOrEmpty(targetContent.text) || lastTargetWasDrag != dragging
                || (dragging ? lastDragSize != dragSize : lastTarget != cell))
            {
                targetContent.text = dragging ? $"{dragSize.x} × {dragSize.y}" : $"{cell.x}, {cell.z}";
                lastTarget = cell;
                lastDragSize = dragSize;
                lastTargetWasDrag = dragging;
            }
            GUI.Label(badge, targetContent, targetLabel);
        }

        static Vector2[] MakeRing()
        {
            var ring = new Vector2[24];
            for (int i = 0; i < ring.Length; i++)
            {
                float angle = (i / (float)ring.Length * 2f - .5f) * Mathf.PI;
                ring[i] = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
            }
            return ring;
        }

        bool HasOrderPawn()
        {
            var selected = selector.SelectedObjectsListForReading;
            for (int i = 0; i < selected.Count; i++)
                if (selected[i] is Pawn pawn && pawn.IsColonistPlayerControlled) return true;
            return false;
        }

        bool OpenOrderMenu()
        {
            if (!HasOrderPawn()) return false;
            Vector3 at = UI.UIToMapPosition(fingerPosition / Prefs.UIScale);
            var options = FloatMenuMakerMap.GetOptions(selector.SelectedPawns, at, out var context);
            if (options == null || options.Count == 0) return false;
            var auto = FloatMenuMakerMap.GetAutoTakeOption(options);
            if (auto != null) auto.Chosen(true, null);
            else
            {
                string title = context != null && !context.IsMultiselect ? context.FirstSelectedPawn.LabelCap.ToString() : null;
                float minimum = 44f * MobileLayout.PointsToPixels / Prefs.UIScale;
                foreach (var option in options) option.RWMinimumHeight = minimum;
                windows.Add(new FloatMenuMap(options, title, at)
                    { givesColonistOrders = true, vanishIfMouseDistant = false });
            }
            return true;
        }

        void OnApplicationPause(bool paused)
        {
            if (!paused) return;
            Suppress();
            pendingCancel = false;
            queuedButtons = 0;
        }

        void LogError(Exception ex)
        {
            if (loggedError) return;
            loggedError = true;
            BootLog.Write("[TOUCH] " + ex);
        }
#endif
    }
}
