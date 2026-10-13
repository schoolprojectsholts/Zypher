using System;
using System.Collections.Generic;
using Microsoft.Maui.Graphics;
using Color = Microsoft.Maui.Graphics.Color;
using Colors = Microsoft.Maui.Graphics.Colors;

namespace Zypher
{
    // Fruit slice: swipe through the fruit for 30 seconds. Both players get exactly the same fruit
    // (made from the same seed). Cutting a bomb costs 5 points. The higher score wins.
    public class FruitSlicePage : ScoreRaceBase
    {
        private const float Gravity = 2.2f;       // in "screen heights" per second squared

        private class Fruit
        {
            public double Spawn;                  // seconds after the start
            public float X0, Vx, Vy;              // start x (0-1), sideways speed, upward speed (negative = up)
            public int Type;                      // 0-4: which fruit
            public bool Bomb;
            public bool Sliced;
            public double SlicedAt;
            public float SlicedX, SlicedY;        // where it was cut (0-1)
        }

        private struct TrailPoint
        {
            public PointF Point;
            public double Time;
        }

        private static readonly string[] Rind = { "#3FA34D", "#FF9F1C", "#F7D44C", "#E5484D", "#9BD84B" };
        private static readonly string[] Flesh = { "#E5484D", "#FFC46B", "#FFF3A6", "#FFE3D6", "#E4F7B5" };

        private List<Fruit> _fruits = new List<Fruit>();
        private readonly List<TrailPoint> _trail = new List<TrailPoint>();
        private PointF _last;
        private double _flashUntil;

        public FruitSlicePage(int conversationId, string otherUser, string otherName, bool host, int seed)
            : base(conversationId, "fruit", "Fruit slice", otherUser, otherName, host, seed)
        {
            InitRace();
        }

        protected override double Duration => 30.0;

        protected override void BuildRound(int seed)
        {
            _fruits = new List<Fruit>();
            _trail.Clear();
            _flashUntil = 0;

            var random = new Random(seed);
            double t = 1.0;
            while (t < Duration - 1.2)
            {
                int count = random.NextDouble() < 0.25 ? 2 : 1;
                for (int k = 0; k < count; k++)
                {
                    float x0 = 0.12f + (float)random.NextDouble() * 0.76f;
                    _fruits.Add(new Fruit
                    {
                        Spawn = t + k * 0.12,
                        X0 = x0,
                        Vx = (0.5f - x0) * (0.15f + (float)random.NextDouble() * 0.35f),
                        Vy = -(1.55f + (float)random.NextDouble() * 0.4f),
                        Type = random.Next(5),
                        Bomb = random.NextDouble() < 0.14
                    });
                }
                t += 0.45 + random.NextDouble() * 0.5;
            }
        }

        // Where a fruit is (0-1 on both axes) and whether it is on screen right now.
        private static bool Position(Fruit f, double now, out float x, out float y)
        {
            double dt = now - f.Spawn;
            x = 0; y = 0;
            if (dt < 0) return false;

            x = f.X0 + f.Vx * (float)dt;
            y = 1.08f + f.Vy * (float)dt + 0.5f * Gravity * (float)(dt * dt);
            double apex = -f.Vy / Gravity;
            return y <= 1.12f || dt < apex;
        }

        private static float Radius(float width, float height) => Math.Max(18f, Math.Min(width, height) * 0.085f);

        // ---------- slicing ----------

        protected override void OnPress(PointF point)
        {
            _last = point;
            _trail.Add(new TrailPoint { Point = point, Time = Now });
            Slice(point, point);
        }

        protected override void OnDrag(PointF point)
        {
            _trail.Add(new TrailPoint { Point = point, Time = Now });
            Slice(_last, point);
            _last = point;
        }

        protected override void OnTick(double now)
        {
            _trail.RemoveAll(p => now - p.Time > 0.25);
        }

        protected override void OnPlayEnded()
        {
            _trail.Clear();
        }

        // Cuts every fruit that the swipe from a to b crosses.
        private void Slice(PointF a, PointF b)
        {
            float width = (float)Canvas.Width, height = (float)Canvas.Height;
            if (width <= 0 || height <= 0) return;

            double now = Now;
            float r = Radius(width, height);

            foreach (Fruit f in _fruits)
            {
                if (f.Sliced || !Position(f, now, out float x, out float y)) continue;
                if (!SegmentTouchesCircle(a, b, x * width, y * height, r)) continue;

                f.Sliced = true;
                f.SlicedAt = now;
                f.SlicedX = x;
                f.SlicedY = y;

                if (f.Bomb)
                {
                    AddScore(-5);
                    _flashUntil = now + 0.3;
                }
                else
                {
                    AddScore(1);
                }
            }
        }

        private static bool SegmentTouchesCircle(PointF a, PointF b, float cx, float cy, float r)
        {
            float dx = b.X - a.X, dy = b.Y - a.Y;
            float len2 = dx * dx + dy * dy;
            float t = len2 < 0.0001f ? 0f : ((cx - a.X) * dx + (cy - a.Y) * dy) / len2;
            t = Math.Clamp(t, 0f, 1f);
            float px = a.X + t * dx - cx, py = a.Y + t * dy - cy;
            return px * px + py * py <= r * r;
        }

        // ---------- drawing ----------

        protected override void DrawGame(ICanvas canvas, RectF rect, double now)
        {
            float width = rect.Width, height = rect.Height;
            float r = Radius(width, height);

            if (Playing)
            {
                foreach (Fruit f in _fruits)
                {
                    if (f.Sliced)
                    {
                        double age = now - f.SlicedAt;
                        if (age < 0.7) DrawSliced(canvas, f, f.SlicedX * width, f.SlicedY * height, r, (float)(age / 0.7));
                    }
                    else if (Position(f, now, out float x, out float y))
                    {
                        DrawWhole(canvas, f, x * width, y * height, r);
                    }
                }
            }

            // The swipe trail.
            for (int i = 1; i < _trail.Count; i++)
            {
                TrailPoint a = _trail[i - 1], b = _trail[i];
                float alpha = (float)Math.Max(0, 1 - (now - b.Time) / 0.25);
                canvas.StrokeColor = Colors.White.WithAlpha(alpha);
                canvas.StrokeSize = 2 + 6 * alpha;
                canvas.DrawLine(a.Point.X, a.Point.Y, b.Point.X, b.Point.Y);
            }

            // Red flash after cutting a bomb.
            if (now < _flashUntil)
            {
                float alpha = (float)((_flashUntil - now) / 0.3) * 0.45f;
                canvas.FillColor = Color.FromRgba(1f, 0.2f, 0.2f, alpha);
                canvas.FillRectangle(rect);
            }
        }

        private static void DrawWhole(ICanvas canvas, Fruit f, float cx, float cy, float r)
        {
            if (f.Bomb)
            {
                canvas.FillColor = Color.FromArgb("#1B1F2E");
                canvas.FillCircle(cx, cy, r);
                canvas.StrokeColor = Danger;
                canvas.StrokeSize = 3;
                canvas.DrawCircle(cx, cy, r);
                canvas.StrokeColor = Color.FromArgb("#9AA8C7");
                canvas.DrawLine(cx + r * 0.3f, cy - r * 0.9f, cx + r * 0.7f, cy - r * 1.3f);
                canvas.FillColor = Color.FromArgb("#FFB020");
                canvas.FillCircle(cx + r * 0.75f, cy - r * 1.35f, r * 0.14f);
                return;
            }

            canvas.FillColor = Color.FromArgb(Rind[f.Type]);
            canvas.FillCircle(cx, cy, r);
            canvas.FillColor = Colors.White.WithAlpha(0.28f);
            canvas.FillCircle(cx - r * 0.32f, cy - r * 0.32f, r * 0.26f);
            canvas.StrokeColor = Color.FromArgb("#6B4A2B");
            canvas.StrokeSize = 3;
            canvas.DrawLine(cx, cy - r, cx + r * 0.12f, cy - r * 1.28f);
        }

        // Two halves flying apart and falling, fading out.
        private static void DrawSliced(ICanvas canvas, Fruit f, float cx, float cy, float r, float progress)
        {
            if (f.Bomb)
            {
                canvas.StrokeColor = Color.FromArgb("#FFB020").WithAlpha(1f - progress);
                canvas.StrokeSize = 6;
                canvas.DrawCircle(cx, cy, r * (1f + 1.6f * progress));
                return;
            }

            float off = r * 0.8f * progress;
            float fall = r * 1.6f * progress * progress;
            canvas.Alpha = 1f - 0.7f * progress;

            for (int side = -1; side <= 1; side += 2)
            {
                float hx = cx + side * off;
                float hy = cy + fall;

                canvas.SaveState();
                if (side < 0)
                    canvas.ClipRectangle(hx - r - 2, hy - r - 2, r + 2, 2 * r + 4);
                else
                    canvas.ClipRectangle(hx, hy - r - 2, r + 2, 2 * r + 4);

                canvas.FillColor = Color.FromArgb(Rind[f.Type]);
                canvas.FillCircle(hx, hy, r);
                canvas.FillColor = Color.FromArgb(Flesh[f.Type]);
                canvas.FillCircle(hx, hy, r * 0.82f);
                canvas.RestoreState();
            }

            canvas.Alpha = 1f;
        }
    }
}
