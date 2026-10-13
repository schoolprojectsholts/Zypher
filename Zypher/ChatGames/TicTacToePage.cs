using System;
using Microsoft.Maui.Graphics;
using Color = Microsoft.Maui.Graphics.Color;
using Colors = Microsoft.Maui.Graphics.Colors;

namespace Zypher
{
    // Tic-tac-toe. The host plays X (blue), the guest plays O (red).
    public class TicTacToePage : TurnGameBase
    {
        private static readonly int[][] Lines =
        {
            new[] { 0, 1, 2 }, new[] { 3, 4, 5 }, new[] { 6, 7, 8 },
            new[] { 0, 3, 6 }, new[] { 1, 4, 7 }, new[] { 2, 5, 8 },
            new[] { 0, 4, 8 }, new[] { 2, 4, 6 }
        };

        private readonly int[] _board = new int[9];     // -1 empty, otherwise the player (0 = X, 1 = O)
        private int[] _winLine;

        public TicTacToePage(int conversationId, string otherUser, string otherName, bool host, int seed)
            : base(conversationId, "ttt", "Tic-tac-toe", otherUser, otherName, host, seed)
        {
            InitGame();
        }

        protected override string Hint(int player) => "(you are " + (player == 0 ? "X" : "O") + ")";

        protected override void ResetBoard()
        {
            for (int i = 0; i < 9; i++) _board[i] = -1;
            _winLine = null;
        }

        protected override bool IsLegal(int move, int player) => move >= 0 && move < 9 && _board[move] < 0;

        protected override int Apply(int move, int player)
        {
            _board[move] = player;

            foreach (int[] line in Lines)
            {
                if (_board[line[0]] == player && _board[line[1]] == player && _board[line[2]] == player)
                {
                    _winLine = line;
                    return player;
                }
            }
            foreach (int cell in _board)
                if (cell < 0) return Continue;
            return DrawResult;
        }

        protected override int MoveAt(PointF point, float width, float height)
        {
            RectF r = Fit(width, height, 1f);
            float cell = r.Width / 3f;
            if (cell <= 0) return -1;
            int col = (int)Math.Floor((point.X - r.X) / cell);
            int row = (int)Math.Floor((point.Y - r.Y) / cell);
            if (col < 0 || col > 2 || row < 0 || row > 2) return -1;
            return row * 3 + col;
        }

        protected override void DrawBoard(ICanvas canvas, RectF rect)
        {
            RectF r = Fit(rect.Width, rect.Height, 1f);
            float cell = r.Width / 3f;
            if (cell <= 0) return;

            canvas.StrokeColor = Edge;
            canvas.StrokeSize = 4;
            for (int i = 1; i < 3; i++)
            {
                canvas.DrawLine(r.X + i * cell, r.Y + 10, r.X + i * cell, r.Y + 3 * cell - 10);
                canvas.DrawLine(r.X + 10, r.Y + i * cell, r.X + 3 * cell - 10, r.Y + i * cell);
            }

            float radius = cell * 0.26f;
            canvas.StrokeSize = Math.Max(5f, cell * 0.07f);
            for (int i = 0; i < 9; i++)
            {
                if (_board[i] < 0) continue;
                float cx = r.X + (i % 3) * cell + cell / 2f;
                float cy = r.Y + (i / 3) * cell + cell / 2f;
                canvas.StrokeColor = PlayerColor(_board[i]);

                if (_board[i] == 0)
                {
                    canvas.DrawLine(cx - radius, cy - radius, cx + radius, cy + radius);
                    canvas.DrawLine(cx - radius, cy + radius, cx + radius, cy - radius);
                }
                else
                {
                    canvas.DrawCircle(cx, cy, radius);
                }
            }

            if (_winLine != null)
            {
                int a = _winLine[0], b = _winLine[2];
                canvas.StrokeColor = Colors.White;
                canvas.StrokeSize = Math.Max(4f, cell * 0.05f);
                canvas.DrawLine(r.X + (a % 3) * cell + cell / 2f, r.Y + (a / 3) * cell + cell / 2f,
                                r.X + (b % 3) * cell + cell / 2f, r.Y + (b / 3) * cell + cell / 2f);
            }
        }
    }
}
