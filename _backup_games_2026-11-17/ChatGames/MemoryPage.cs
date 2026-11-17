using System;
using System.Threading.Tasks;
using Microsoft.Maui.Graphics;
using Color = Microsoft.Maui.Graphics.Color;
using Colors = Microsoft.Maui.Graphics.Colors;

namespace Zypher
{
    // Memory: 16 face-down cards, 8 pairs. Flip two; a matching pair is yours and you go again, otherwise the turn passes.
    // Both phones get the same card order (made from the shared seed). The most pairs wins.
    public class MemoryPage : TurnGameBase
    {
        private const int Cards = 16;

        private static readonly string[] SymbolColors =
        {
            "#6C9BFF", "#FF8A8A", "#F7D44C", "#5BD38A", "#FF9F1C", "#C792EA", "#4DD0E1", "#F48FB1"
        };

        private readonly int[] _symbol = new int[Cards];
        private readonly bool[] _matched = new bool[Cards];
        private readonly int[] _owner = new int[Cards];
        private int _first = -1;
        private int _second = -1;          // set while two different cards are showing
        private bool _keepTurn;
        private int _hideVersion;

        public MemoryPage(int conversationId, string otherUser, string otherName, bool host, int seed)
            : base(conversationId, "memory", "Memory", otherUser, otherName, host, seed)
        {
            InitGame();
        }

        protected override string Hint(int player) => "(pairs: you " + Pairs(Me) + " - " + Pairs(Them) + ")";

        private int Pairs(int player)
        {
            int n = 0;
            for (int i = 0; i < Cards; i++)
                if (_matched[i] && _owner[i] == player) n++;
            return n / 2;
        }

        protected override void ResetBoard()
        {
            // Same shuffle on both phones: the random numbers come from the shared seed.
            var random = new Random(Seed + Round * 977);
            for (int i = 0; i < Cards; i++) _symbol[i] = i / 2;
            for (int i = Cards - 1; i > 0; i--)
            {
                int j = random.Next(i + 1);
                (_symbol[i], _symbol[j]) = (_symbol[j], _symbol[i]);
            }
            for (int i = 0; i < Cards; i++)
            {
                _matched[i] = false;
                _owner[i] = -1;
            }
            _first = -1;
            _second = -1;
            _keepTurn = false;
            _hideVersion++;
        }

        // Two wrong cards are still showing: turn them back before the next flip.
        protected override void BeforeMove()
        {
            if (_second < 0) return;
            _first = -1;
            _second = -1;
            _hideVersion++;
            Redraw();
        }

        protected override bool IsLegal(int move, int player) =>
            move >= 0 && move < Cards && !_matched[move] && move != _first;

        protected override int Apply(int move, int player)
        {
            if (_first < 0)
            {
                _first = move;
                _keepTurn = true;
                _hideVersion++;
                return Continue;
            }

            if (_symbol[_first] == _symbol[move])
            {
                _matched[_first] = true;
                _matched[move] = true;
                _owner[_first] = player;
                _owner[move] = player;
                _first = -1;
                _keepTurn = true;

                for (int i = 0; i < Cards; i++)
                    if (!_matched[i]) return Continue;

                int mine = Pairs(player), theirs = Pairs(1 - player);
                if (mine == theirs) return DrawResult;
                return mine > theirs ? player : 1 - player;
            }

            _second = move;
            _keepTurn = false;
            _ = HideLaterAsync(++_hideVersion);
            return Continue;
        }

        private async Task HideLaterAsync(int version)
        {
            await Task.Delay(1300);
            if (version != _hideVersion || _second < 0) return;
            _first = -1;
            _second = -1;
            Redraw();
        }

        protected override int NextTurn(int justPlayed) => _keepTurn ? justPlayed : 1 - justPlayed;

        protected override int MoveAt(PointF point, float width, float height)
        {
            RectF r = Fit(width, height, 1f);
            float cell = r.Width / 4f;
            if (cell <= 0) return -1;
            int col = (int)Math.Floor((point.X - r.X) / cell);
            int row = (int)Math.Floor((point.Y - r.Y) / cell);
            if (col < 0 || col > 3 || row < 0 || row > 3) return -1;
            return row * 4 + col;
        }

        protected override void DrawBoard(ICanvas canvas, RectF rect)
        {
            RectF r = Fit(rect.Width, rect.Height, 1f);
            float cell = r.Width / 4f;
            if (cell <= 0) return;

            for (int i = 0; i < Cards; i++)
            {
                float x = r.X + (i % 4) * cell + 5;
                float y = r.Y + (i / 4) * cell + 5;
                float size = cell - 10;
                float cx = x + size / 2f, cy = y + size / 2f;

                bool faceUp = _matched[i] || i == _first || i == _second;
                canvas.FillColor = faceUp ? Color.FromArgb("#2B2724") : Color.FromArgb("#211E1B");   // dark cards so the bright symbols show in every theme
                canvas.FillRoundedRectangle(x, y, size, size, 14);

                canvas.StrokeSize = _matched[i] ? 3f : 1.5f;
                canvas.StrokeColor = _matched[i] ? PlayerColor(_owner[i]) : Edge;
                canvas.DrawRoundedRectangle(x, y, size, size, 14);

                if (faceUp)
                {
                    Color symbolColor = Color.FromArgb(SymbolColors[_symbol[i]]);
                    canvas.FillColor = symbolColor;
                    canvas.StrokeColor = symbolColor;
                    DrawSymbol(canvas, _symbol[i], cx, cy, size * 0.28f);
                }
                else
                {
                    // The back of the card: a small diamond.
                    canvas.StrokeColor = Edge;
                    canvas.StrokeSize = 2;
                    float s = size * 0.12f;
                    canvas.DrawLine(cx, cy - s, cx + s, cy);
                    canvas.DrawLine(cx + s, cy, cx, cy + s);
                    canvas.DrawLine(cx, cy + s, cx - s, cy);
                    canvas.DrawLine(cx - s, cy, cx, cy - s);
                }
            }
        }

        private static void DrawSymbol(ICanvas canvas, int id, float cx, float cy, float s)
        {
            switch (id)
            {
                case 0:     // circle
                    canvas.FillCircle(cx, cy, s);
                    break;
                case 1:     // square
                    canvas.FillRoundedRectangle(cx - s, cy - s, 2 * s, 2 * s, 6);
                    break;
                case 2:     // triangle
                    canvas.FillPath(Polygon(cx, cy, s, 3, -90f, 1f));
                    break;
                case 3:     // diamond
                    canvas.FillPath(Polygon(cx, cy, s * 1.2f, 4, -90f, 1f));
                    break;
                case 4:     // star
                    canvas.FillPath(Star(cx, cy, s * 1.15f));
                    break;
                case 5:     // plus
                    canvas.FillRectangle(cx - s, cy - s * 0.3f, 2 * s, s * 0.6f);
                    canvas.FillRectangle(cx - s * 0.3f, cy - s, s * 0.6f, 2 * s);
                    break;
                case 6:     // ring
                    canvas.StrokeSize = s * 0.4f;
                    canvas.DrawCircle(cx, cy, s * 0.8f);
                    break;
                default:    // hexagon
                    canvas.FillPath(Polygon(cx, cy, s * 1.05f, 6, 0f, 1f));
                    break;
            }
        }

        private static PathF Polygon(float cx, float cy, float radius, int sides, float startDegrees, float scale)
        {
            var path = new PathF();
            for (int i = 0; i < sides; i++)
            {
                double angle = (startDegrees + 360.0 * i / sides) * Math.PI / 180.0;
                float x = cx + (float)Math.Cos(angle) * radius * scale;
                float y = cy + (float)Math.Sin(angle) * radius * scale;
                if (i == 0) path.MoveTo(x, y); else path.LineTo(x, y);
            }
            path.Close();
            return path;
        }

        private static PathF Star(float cx, float cy, float radius)
        {
            var path = new PathF();
            for (int i = 0; i < 10; i++)
            {
                double angle = (-90.0 + 36.0 * i) * Math.PI / 180.0;
                float rr = i % 2 == 0 ? radius : radius * 0.45f;
                float x = cx + (float)Math.Cos(angle) * rr;
                float y = cy + (float)Math.Sin(angle) * rr;
                if (i == 0) path.MoveTo(x, y); else path.LineTo(x, y);
            }
            path.Close();
            return path;
        }
    }
}
