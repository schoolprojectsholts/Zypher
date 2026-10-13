using System;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using Color = Microsoft.Maui.Graphics.Color;
using Colors = Microsoft.Maui.Graphics.Colors;

namespace Zypher
{
    // Tap race: tap the big circle as many times as you can in 10 seconds. The most taps wins.
    public class TapRacePage : ScoreRaceBase
    {
        private double _lastTap = -10;

        public TapRacePage(int conversationId, string otherUser, string otherName, bool host, int seed)
            : base(conversationId, "tap", "Tap race", otherUser, otherName, host, seed)
        {
            var hint = new Label
            {
                Text = "TAP!",
                TextColor = Color.FromArgb("#0A1020"),
                FontSize = 34,
                FontAttributes = FontAttributes.Bold,
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center,
                InputTransparent = true
            };
            var play = new Grid();
            play.Add(Canvas, 0, 0);
            play.Add(hint, 0, 0);
            InitRace(play);
        }

        protected override double Duration => 10.0;

        protected override void BuildRound(int seed)
        {
            _lastTap = -10;
        }

        protected override void OnPress(PointF point)
        {
            AddScore(1);
            _lastTap = Now;
        }

        protected override void DrawGame(ICanvas canvas, RectF rect, double now)
        {
            float cx = rect.Width / 2f, cy = rect.Height / 2f;
            float baseRadius = Math.Min(rect.Width, rect.Height) * 0.32f;

            // The circle pops a little every time you tap it.
            float pop = (float)Math.Max(0, 1 - (now - _lastTap) / 0.12);
            float radius = baseRadius * (1f + 0.08f * pop);

            canvas.FillColor = Accent.WithAlpha(0.18f);
            canvas.FillCircle(cx, cy, radius * 1.18f);
            canvas.FillColor = Playing ? Accent : Edge;
            canvas.FillCircle(cx, cy, radius);
        }
    }
}
