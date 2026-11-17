using System;
using Microsoft.Maui.Graphics;
using Color = Microsoft.Maui.Graphics.Color;
using Colors = Microsoft.Maui.Graphics.Colors;

namespace Zypher
{
    // Connect 4: drop discs into 7 columns, get four in a row. Touch a column to drop. The host plays yellow.
    public class ConnectFourPage : TurnGameBase
    {
        private const int Cols = 7;
        private const int Rows = 6;

        private readonly int[,] _grid = new int[Rows, Cols];      // -1 empty, otherwise the player; row 0 is the top
        private readonly bool[,] _win = new bool[Rows, Cols];

        public ConnectFourPage(int conversationId, string otherUser, string otherName, bool host, int seed)
            : base(conversationId, "c4", "Connect 4", otherUser, otherName, host, seed)
        {
            InitGame();
        }

        protected override string Hint(int player) => "(you are " + (player == 0 ? "yellow" : "red") + ")";

        protected override Color PlayerColor(int player) =>
            player == 0 ? Color.FromArgb("#F7D44C") : Color.FromArgb("#FF6B6B");

        protected override void ResetBoard()
        {
            for (int r = 0; r < Rows; r++)
                for (int c = 0; c < Cols; c++)
                {
                    _grid[r, c] = -1;
                    _win[r, c] = false;
                }
        }

        protected override bool IsLegal(int move, int player) => move >= 0 && move < Cols && _grid[0, move] < 0;

        protected override int Apply(int move, int player)
        {
            int row = Rows - 1;
            while (_grid[row, move] >= 0) row--;
            _grid[row, move] = player;

            // Look for four in a row through the new disc, in four directions.
            int[,] dirs = { { 0, 1 }, { 1, 0 }, { 1, 1 }, { 1, -1 } };
            for (int d = 0; d < 4; d++)
            {
                int dr = dirs[d, 0], dc = dirs[d, 1];
                int count = 1;
                for (int k = 1; Inside(row + dr * k, move + dc * k) && _grid[row + dr * k, move + dc * k] == player; k++) count++;
                for (int k = 1; Inside(row - dr * k, move - dc * k) && _grid[row - dr * k, move - dc * k] == player; k++) count++;

                if (count >= 4)
                {
                    _win[row, move] = true;
                    for (int k = 1; Inside(row + dr * k, move + dc * k) && _grid[row + dr * k, move + dc * k] == player; k++) _win[row + dr * k, move + dc * k] = true;
                    for (int k = 1; Inside(row - dr * k, move - dc * k) && _grid[row - dr * k, move - dc * k] == player; k++) _win[row - dr * k, move - dc * k] = true;
                    return player;
                }
            }

            for (int c = 0; c < Cols; c++)
                if (_grid[0, c] < 0) return Continue;
            return DrawResult;
        }

        private static bool Inside(int row, int col) => row >= 0 && row < Rows && col >= 0 && col < Cols;

        protected override int MoveAt(PointF point, float width, float height)
        {
            RectF r = Fit(width, height, Cols / (float)Rows);
            float cell = r.Width / Cols;
            if (cell <= 0) return -1;
            int col = (int)Math.Floor((point.X - r.X) / cell);
            return col < 0 || col >= Cols ? -1 : col;
        }

        protected override void DrawBoard(ICanvas canvas, RectF rect)
        {
            RectF r = Fit(rect.Width, rect.Height, Cols / (float)Rows);
            float cell = r.Width / Cols;
            if (cell <= 0) return;

            canvas.FillColor = Color.FromArgb("#1B2F6B");
            canvas.FillRoundedRectangle(r.X, r.Y, r.Width, r.Height, cell * 0.25f);

            for (int row = 0; row < Rows; row++)
            {
                for (int col = 0; col < Cols; col++)
                {
                    float cx = r.X + col * cell + cell / 2f;
                    float cy = r.Y + row * cell + cell / 2f;
                    float radius = cell * 0.38f;
                    int owner = _grid[row, col];

                    canvas.FillColor = owner < 0 ? BoardBg : PlayerColor(owner);
                    canvas.FillCircle(cx, cy, radius);

                    if (_win[row, col])
                    {
                        canvas.StrokeColor = Colors.White;   // on the blue board, white shows in every theme
                        canvas.StrokeSize = Math.Max(3f, cell * 0.07f);
                        canvas.DrawCircle(cx, cy, radius);
                    }
                }
            }
        }
    }
}
