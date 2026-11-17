using System;
using System.Collections.Generic;
using Microsoft.Maui.Graphics;
using Color = Microsoft.Maui.Graphics.Color;
using Colors = Microsoft.Maui.Graphics.Colors;

namespace Zypher
{
    // Whack-a-mole: moles pop out of nine holes for a moment. Tap them before they hide: +1.
    // A golden mole is worth +3 and is quicker. Both players get the same moles (same seed).
    public class WhackAMolePage : ScoreRaceBase
    {
        private class Mole
        {
            public double Spawn;
            public double Life;        // seconds it stays up
            public int Hole;           // 0-8
            public bool Golden;
            public bool Hit;
            public double HitAt;
        }

        private List<Mole> _moles = new List<Mole>();

        public WhackAMolePage(int conversationId, string otherUser, string otherName, bool host, int seed)
            : base(conversationId, "mole", "Whack-a-mole", otherUser, otherName, host, seed)
        {
            InitRace();
        }

        protected override double Duration => 30.0;

        protected override void BuildRound(int seed)
        {
            _moles = new List<Mole>();
            var random = new Random(seed);
            double t = 0.8;
            while (t < Duration - 1.0)
            {
                // Later in the round the moles are quicker.
                double progress = t / Duration;
                bool golden = random.NextDouble() < 0.12;
                _moles.Add(new Mole
                {
                    Spawn = t,
                    Hole = random.Next(9),
                    Golden = golden,
                    Life = (golden ? 0.55 : 1.0) - 0.35 * progress
                });
                t += 0.38 + random.NextDouble() * 0.35 - 0.12 * progress;
            }
        }

        private static void MoleLayout(float width, float height, out float left, out float top, out float cell)
        {
            float size = Math.Min(width, height);
            left = (width - size) / 2f;
            top = (height - size) / 2f;
            cell = size / 3f;
        }

        // How far a mole is out of its hole: 0 = hidden, 1 = fully up.
        private static float Rise(Mole m, double now)
        {
            double age = now - m.Spawn;
            if (age < 0 || age > m.Life) return 0f;
            double fade = Math.Min(0.12, m.Life / 3);
            if (age < fade) return (float)(age / fade);
            if (age > m.Life - fade) return (float)((m.Life - age) / fade);
            return 1f;
        }

        protected override void OnPress(PointF point)
        {
            float width = (float)Canvas.Width, height = (float)Canvas.Height;
            if (width <= 0 || height <= 0) return;

            MoleLayout(width, height, out float left, out float top, out float cell);
            double now = Now;

            // Hit the topmost mole whose hole was touched.
            foreach (Mole m in _moles)
            {
                if (m.Hit || Rise(m, now) < 0.4f) continue;

                float cx = left + (m.Hole % 3) * cell + cell / 2f;
                float cy = top + (m.Hole / 3) * cell + cell / 2f;
                float dx = point.X - cx, dy = point.Y - cy;
                if (dx * dx + dy * dy > cell * cell * 0.2f) continue;

                m.Hit = true;
                m.HitAt = now;
                AddScore(m.Golden ? 3 : 1);
                break;
            }
        }

        protected override void DrawGame(ICanvas canvas, RectF rect, double now)
        {
            MoleLayout(rect.Width, rect.Height, out float left, out float top, out float cell);
            if (cell <= 0) return;

            // The holes.
            for (int h = 0; h < 9; h++)
            {
                float cx = left + (h % 3) * cell + cell / 2f;
                float cy = top + (h / 3) * cell + cell / 2f;
                canvas.FillColor = Color.FromArgb("#070B16");
                canvas.FillEllipse(cx - cell * 0.36f, cy + cell * 0.02f, cell * 0.72f, cell * 0.3f);
            }

            if (!Playing) return;

            // The moles rise out of the holes.
            foreach (Mole m in _moles)
            {
                float rise = Rise(m, now);
                if (m.Hit)
                {
                    double since = now - m.HitAt;
                    if (since > 0.25) continue;
                    rise = Math.Max(rise, 1f - (float)(since / 0.25));
                }
                if (rise <= 0.01f) continue;

                float cx = left + (m.Hole % 3) * cell + cell / 2f;
                float baseY = top + (m.Hole / 3) * cell + cell / 2f + cell * 0.14f;
                float r = cell * 0.27f;
                float cy = baseY - r * rise;

                // Only the part above the hole is drawn.
                canvas.SaveState();
                canvas.ClipRectangle(cx - r - 4, baseY - 2 * r - 8, 2 * r + 8, 2 * r + 8 + 2);
                canvas.FillColor = m.Golden ? Color.FromArgb("#F7D44C") : Color.FromArgb("#B07A4F");
                canvas.FillCircle(cx, cy, r);
                canvas.FillColor = Color.FromArgb("#1B1F2E");
                canvas.FillCircle(cx - r * 0.35f, cy - r * 0.15f, r * 0.12f);
                canvas.FillCircle(cx + r * 0.35f, cy - r * 0.15f, r * 0.12f);
                canvas.FillColor = Color.FromArgb("#F48FB1");
                canvas.FillCircle(cx, cy + r * 0.15f, r * 0.14f);
                canvas.RestoreState();
            }
        }
    }
}
