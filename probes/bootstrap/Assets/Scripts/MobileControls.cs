using UnityEngine;

namespace RWBootstrap
{
    public static class MobileControls
    {
        public const float LongPressSeconds = 0.35f;
        public const float RingStartSeconds = 0.12f;
        const float PanDecay = 8f;
        const float StopSpeed = 20f;

        public static Vector2 AnchorPan(Vector2 previous, Vector2 current, Rect cameraPixels,
            float previousSize, float currentSize)
        {
            Vector2 center = cameraPixels.center;
            return ((previous - center) * previousSize - (current - center) * currentSize)
                * (2f / cameraPixels.height);
        }

        public static Vector2 Coast(ref Vector2 velocity, float seconds)
        {
            if (velocity.sqrMagnitude <= StopSpeed * StopSpeed)
            {
                velocity = Vector2.zero;
                return Vector2.zero;
            }
            float decay = Mathf.Exp(-PanDecay * seconds);
            Vector2 delta = velocity * ((1f - decay) / PanDecay);
            velocity *= decay;
            return delta;
        }

        public static Vector2 ScrollDelta(Vector2 fingerDelta, Rect viewport, Rect content)
        {
            return new Vector2(content.width > viewport.width ? -fingerDelta.x : 0f,
                content.height > viewport.height ? fingerDelta.y : 0f);
        }

        public static Vector2 ScrollPosition(Vector2 position, Vector2 delta, Rect viewport, Rect content)
        {
            return new Vector2(
                Mathf.Clamp(position.x + delta.x, 0f, Mathf.Max(0f, content.width - viewport.width)),
                Mathf.Clamp(position.y + delta.y, 0f, Mathf.Max(0f, content.height - viewport.height)));
        }

        public static void StopAtScrollEdge(ref Vector2 velocity, Vector2 position, Vector2 delta, Vector2 next)
        {
            if (Mathf.Abs(next.x - position.x - delta.x) > .001f) velocity.x = 0f;
            if (Mathf.Abs(next.y - position.y - delta.y) > .001f) velocity.y = 0f;
        }

        public static Rect BuildTargetLabel(Vector2 finger, Rect safe, float density)
        {
            float width = Mathf.Min(95f * density, safe.width);
            float height = Mathf.Min(32f * density, safe.height);
            float x = finger.x + 30f * density;
            if (x + width > safe.xMax) x = finger.x - 30f * density - width;
            return new Rect(Mathf.Clamp(x, safe.xMin, safe.xMax - width),
                Mathf.Clamp(finger.y - 38f * density, safe.yMin, safe.yMax - height), width, height);
        }

        public static float HoldProgress(float seconds)
        {
            return Mathf.InverseLerp(RingStartSeconds, LongPressSeconds, seconds);
        }

        public static Vector2 ControllerStick(Vector2 raw)
        {
            const float deadzone = 0.15f;
            float magnitude = raw.magnitude;
            if (magnitude <= deadzone) return Vector2.zero;
            return raw / magnitude * Mathf.InverseLerp(deadzone, 1f, magnitude);
        }

        public static int NextSpeed(int speed, int direction, bool wrap)
        {
            if (speed < 1) return direction < 0 ? 0 : 1;
            return wrap ? (speed >= 3 ? 1 : speed + 1) : Mathf.Clamp(speed + direction, 1, 3);
        }
    }

    public sealed class MobileFrameRate
    {
        float lastInput = float.NegativeInfinity;
        float pausedSince = float.PositiveInfinity;

        public int Resolve(float now, bool paused, bool input, bool thermalLimited = false)
        {
            if (input) lastInput = now;
            if (!paused) pausedSince = float.PositiveInfinity;
            else if (float.IsPositiveInfinity(pausedSince)) pausedSince = now;

            if (now - lastInput < 0.6f) return thermalLimited ? 60 : 120;
            return paused && now - Mathf.Max(pausedSince, lastInput) > 3f ? 30 : 60;
        }
    }

    public struct DoubleTap
    {
        const float Timeout = .28f;
        float firstAt;
        Vector2 firstPosition;
        bool armed;

        public bool Release(float now, Vector2 position, float radius)
        {
            if (armed && now - firstAt <= Timeout && (position - firstPosition).sqrMagnitude <= radius * radius)
            {
                Reset();
                return true;
            }
            armed = true;
            firstAt = now;
            firstPosition = position;
            return false;
        }

        public void Reset() => armed = false;
    }

    public struct TwoFingerTap
    {
        const float Timeout = 0.25f;
        const float ScaleTolerance = 0.12f;
        float beganAt, maxTravelSquared, startDistance;
        Vector2 firstStart, secondStart, first, second;
        bool firstEnded, secondEnded, valid;

        public bool CanTap => valid;
        public bool FirstEnded => firstEnded;
        public bool SecondEnded => secondEnded;
        public bool BothEnded => firstEnded && secondEnded;

        public void Begin(float time, Vector2 firstOrigin, Vector2 firstPosition,
            Vector2 secondPosition, float maxTravel, bool eligible)
        {
            beganAt = time;
            maxTravelSquared = maxTravel * maxTravel;
            firstStart = firstOrigin;
            first = firstPosition;
            secondStart = second = secondPosition;
            startDistance = Vector2.Distance(first, second);
            firstEnded = secondEnded = false;
            valid = eligible && startDistance > 1f
                && (first - firstStart).sqrMagnitude < maxTravelSquared;
        }

        public void Invalidate() => valid = false;

        public void Sample(float now, Vector2 firstPosition, Vector2 secondPosition,
            bool firstReleased, bool secondReleased)
        {
            if (!firstEnded) first = firstPosition;
            if (!secondEnded) second = secondPosition;
            firstEnded |= firstReleased;
            secondEnded |= secondReleased;
            if (!valid) return;
            valid = now - beganAt < Timeout
                && (first - firstStart).sqrMagnitude < maxTravelSquared
                && (second - secondStart).sqrMagnitude < maxTravelSquared
                && Mathf.Abs(Vector2.Distance(first, second) / startDistance - 1f) < ScaleTolerance;
        }
    }

    public readonly struct ThumbBarLayout
    {
        const float ButtonWidth = 58f;
        const float ButtonHeight = 44f;
        const float Padding = 4f;
        const float Gap = 3f;
        public readonly Rect Bounds;
        readonly int columns, count;
        readonly float pixelsPerPoint;

        ThumbBarLayout(Rect bounds, int columns, int count, float pixelsPerPoint)
        {
            Bounds = bounds;
            this.columns = columns;
            this.count = count;
            this.pixelsPerPoint = pixelsPerPoint;
        }

        public static ThumbBarLayout Fit(Rect safe, float bottom, float left, float right,
            float pixelsPerPoint, int count)
        {
            float spacing = ButtonWidth + Gap;
            float available = (right - left) / pixelsPerPoint;
            int columns = Mathf.Min(count, Mathf.FloorToInt((available - 2f * Padding + Gap) / spacing));
            if (columns < 1) return default;
            int rows = (count + columns - 1) / columns;
            float width = (2f * Padding + columns * spacing - Gap) * pixelsPerPoint;
            float height = (2f * Padding + rows * (ButtonHeight + Gap) - Gap) * pixelsPerPoint;
            if (bottom - height < safe.yMin) return default;
            float x = Mathf.Clamp(safe.center.x - width / 2f, left, right - width);
            return new ThumbBarLayout(new Rect(x, bottom - height, width, height), columns, count, pixelsPerPoint);
        }

        public Rect Button(int index)
        {
            int row = index / columns;
            int rowCount = Mathf.Min(columns, count - row * columns);
            float x = Padding + (columns - rowCount) * (ButtonWidth + Gap) / 2f;
            return new Rect(Bounds.x + (x + index % columns * (ButtonWidth + Gap)) * pixelsPerPoint,
                Bounds.y + (Padding + row * (ButtonHeight + Gap)) * pixelsPerPoint,
                ButtonWidth * pixelsPerPoint, ButtonHeight * pixelsPerPoint);
        }
    }
}
