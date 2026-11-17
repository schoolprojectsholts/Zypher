using System;
using Microsoft.Maui.Graphics;
using Color = Microsoft.Maui.Graphics.Color;
using Colors = Microsoft.Maui.Graphics.Colors;

namespace Zypher
{
    // Reversi (Othello): place a disc so that it traps a line of the other colour between two of yours; trapped discs flip.
    // The one with more discs at the end wins. If you have no legal move you are skipped. The host plays white.
    public class ReversiPage : TurnGameBase
    {
        private const int N = 8;
        private readonly int[,] _board = new int[N, N];     // -1 empty, otherwise the player

        public ReversiPage(int conversationId, string otherUser, string otherName, bool host, int seed)
            : base(conversationId, "reversi", "Reversi", otherUser, otherName, host, seed)
        {
            InitGame();
        }

        protected override Color PlayerColor(int player) =>
            player == 0 ? Color.FromArgb("#F2F5FF") : Color.FromArgb("#1B1F2E");

        protected override string Hint(int player) => "(white " + Count(0) + " - " + Count(1) + " black)";

        protected override void ResetBoard()
        {
            for (int r = 0; r < N; r++)
                for (int c = 0; c < N; c++)
                    _board[r, c] = -1;
            _board[3, 3] = 0; _board[4, 4] = 0;
            _board[3, 4] = 1; _board[4, 3] = 1;
        }

        private int Count(int player)
        {
            int n = 0;
            for (int r = 0; r < N; r++)
                for (int c = 0; c < N; c++)
                    if (_board[r, c] == player) n++;
            return n;
        }

        // How many discs a disc placed at (row, col) would flip. With apply = true they really flip.
        private int Flips(int row, int col, int player, bool apply)
        {
            if (_board[row, col] >= 0) return 0;
            int opponent = 1 - player;
            int total = 0;

            for (int dr = -1; dr <= 1; dr++)
            {
                for (int dc = -1; dc <= 1; dc++)
                {
                    if (dr == 0 && dc == 0) continue;

                    int r = row + dr, c = col + dc, run = 0;
                    while (r >= 0 && r < N && c >= 0 && c < N && _board[r, c] == opponent)
                    {
                        run++;
                        r += dr;
                        c += dc;
                    }
                    if (run == 0 || r < 0 || r >= N || c < 0 || c >= N || _board[r, c] != player) continue;

                    total += run;
                    if (apply)
                    {
                        for (int k = 1; k <= run; k++)
                            _board[row + dr * k, col + dc * k] = player;
                    }
                }
            }
            return total;
        }

        private bool HasMove(int player)
        {
            for (int r = 0; r < N; r++)
                for (int c = 0; c < N; c++)
                    if (Flips(r, c, player, false) > 0) return true;
            return false;
        }

        protected override bool IsLegal(int move, int player) =>
            move >= 0 && move < N * N && Flips(move / N, move % N, player, false) > 0;

        protected override int Apply(int move, int player)
        {
            int row = move / N, col = move % N;
            Flips(row, col, player, true);
            _board[row, col] = player;

            if (HasMove(1 - player) || HasMove(player)) return Continue;

            int mine = Count(player), theirs = Count(1 - player);
            if (mine == theirs) return DrawResult;
            return mine > theirs ? player : 1 - player;
        }

        // If the other player has to pass, it stays my turn.
        protected override int NextTurn(int justPlayed) => HasMove(1 - justPlayed) ? 1 - justPlayed : justPlayed;

        protected override int MoveAt(PointF point, float width, float height)
        {
            RectF r = Fit(width, height, 1f);
            float cell = r.Width / N;
            if (cell <= 0) return -1;
            int col = (int)Math.Floor((point.X - r.X) / cell);
            int row = (int)Math.Floor((point.Y - r.Y) / cell);
            if (col < 0 || col >= N || row < 0 || row >= N) return -1;
            return row * N + col;
        }

        protected override void DrawBoard(ICanvas canvas, RectF rect)
        {
            RectF r = Fit(rect.Width, rect.Height, 1f);
            float cell = r.Width / N;
            if (cell <= 0) return;

            canvas.FillColor = Color.FromArgb("#1D5A46");
            canvas.FillRoundedRectangle(r.X, r.Y, r.Width, r.Height, 10);

            canvas.StrokeColor = Color.FromArgb("#2E8062");
            canvas.StrokeSize = 2;
            for (int i = 1; i < N; i++)
            {
                canvas.DrawLine(r.X + i * cell, r.Y, r.X + i * cell, r.Y + r.Height);
                canvas.DrawLine(r.X, r.Y + i * cell, r.X + r.Width, r.Y + i * cell);
            }

            bool showHelp = MyTurn;
            for (int row = 0; row < N; row++)
            {
                for (int col = 0; col < N; col++)
                {
                    float cx = r.X + col * cell + cell / 2f;
                    float cy = r.Y + row * cell + cell / 2f;
                    int owner = _board[row, col];

                    if (owner >= 0)
                    {
                        canvas.FillColor = PlayerColor(owner);
                        canvas.FillCircle(cx, cy, cell * 0.4f);
                        canvas.StrokeColor = owner == 0 ? Color.FromArgb("#9AA8C7") : Color.FromArgb("#4A5878");
                        canvas.StrokeSize = 1.5f;
                        canvas.DrawCircle(cx, cy, cell * 0.4f);
                    }
                    else if (showHelp && Flips(row, col, Me, false) > 0)
                    {
                        canvas.FillColor = Colors.White.WithAlpha(0.35f);
                        canvas.FillCircle(cx, cy, cell * 0.1f);
                    }
                }
            }
        }
    }
}
