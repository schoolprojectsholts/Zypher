using System;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using Color = Microsoft.Maui.Graphics.Color;
using Colors = Microsoft.Maui.Graphics.Colors;

namespace Zypher
{
    // Base for two-player games where the players take turns on a board (Tic-tac-toe, Connect 4, Reversi, Memory).
    //
    // Player 0 is the host, player 1 is the guest. The player who starts changes every round.
    // A game only has to say: what a legal move is, what a move does, which move a touch means, and how to draw.
    //
    // Messages:  MOVE|number   and   AGAIN (next round)
    public abstract class TurnGameBase : GamePageBase
    {
        protected const int Continue = -2;     // result of Apply: the game goes on
        protected const int DrawResult = -1;   // result of Apply: nobody wins
                                               // any other result is the number of the winning player (0 or 1)

        protected int Turn;                    // whose turn: 0 or 1
        protected bool Over;
        protected int Winner = -1;             // 0, 1 or -1 (draw / not finished)
        protected int Round { get; private set; }

        protected readonly GraphicsView BoardView = new GraphicsView();

        private readonly int[] _wins = new int[2];
        private int _draws;
        private bool _everConnected;
        private readonly Label _scoreLabel = new Label
        {
            TextColor = Colors.White,
            FontSize = 16,
            FontAttributes = FontAttributes.Bold,
            HorizontalOptions = LayoutOptions.Center,
            Margin = new Thickness(0, 16, 0, 0)
        };
        private readonly Button _againButton;

        protected int Me => IsHost ? 0 : 1;
        protected int Them => 1 - Me;
        protected bool MyTurn => Connected && !Over && Turn == Me;

        protected TurnGameBase(int conversationId, string kind, string title, string otherUser, string otherName, bool host, int seed)
            : base(conversationId, kind, title, otherUser, otherName, host, seed)
        {
            BoardView.Drawable = new BoardDrawer(this);
            BoardView.Margin = new Thickness(16);
            BoardView.StartInteraction += OnTouched;

            _againButton = MakeButton("PLAY AGAIN", true, OnAgainClicked);
            _againButton.IsVisible = false;
            _againButton.HorizontalOptions = LayoutOptions.Center;
            _againButton.Margin = new Thickness(0, 0, 0, 16);

            var body = new Grid();
            body.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            body.RowDefinitions.Add(new RowDefinition(GridLength.Star));
            body.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            body.Add(_scoreLabel, 0, 0);
            body.Add(BoardView, 0, 1);
            body.Add(_againButton, 0, 2);
            SetBody(body);
        }

        // ---------- what a game provides ----------

        protected abstract void ResetBoard();
        protected abstract bool IsLegal(int move, int player);
        protected abstract int Apply(int move, int player);      // does the move; returns Continue, DrawResult or the winner
        protected abstract int MoveAt(PointF point, float width, float height);   // which move a touch means (-1 = none)
        protected abstract void DrawBoard(ICanvas canvas, RectF rect);

        protected virtual int NextTurn(int justPlayed) => 1 - justPlayed;
        protected virtual void BeforeMove() { }                  // called before any move is checked (me or them)
        protected virtual string Hint(int player) => "";         // e.g. "(you are X)"
        protected virtual Color PlayerColor(int player) => player == 0 ? Accent : Danger;

        // A game calls this at the end of its own constructor.
        protected void InitGame()
        {
            ResetBoard();
            Turn = 0;
            UpdateTexts();
        }

        protected void Redraw() => BoardView.Invalidate();

        // ---------- playing ----------

        private void Play(int move, int player)
        {
            int result = Apply(move, player);
            if (result == Continue)
            {
                Turn = NextTurn(player);
            }
            else
            {
                Over = true;
                Winner = result;
                if (result == DrawResult) _draws++; else _wins[result]++;
            }
            UpdateTexts();
            Redraw();
        }

        private async void OnTouched(object sender, TouchEventArgs e)
        {
            if (!MyTurn || e.Touches.Length == 0) return;

            BeforeMove();
            int move = MoveAt(e.Touches[0], (float)BoardView.Width, (float)BoardView.Height);
            if (move < 0 || !IsLegal(move, Me)) return;

            Play(move, Me);
            await SendAsync("MOVE|" + move);
        }

        private async void OnAgainClicked(object sender, EventArgs e)
        {
            if (!Over) return;
            NewRound();
            await SendAsync("AGAIN");
        }

        private void NewRound()
        {
            Round++;
            ResetBoard();
            Over = false;
            Winner = -1;
            Turn = Round % 2 == 0 ? 0 : 1;      // the starting player alternates
            UpdateTexts();
            Redraw();
        }

        protected override void OnMessage(string command, string args)
        {
            if (command == "MOVE")
            {
                if (!Connected || Over) return;
                BeforeMove();
                if (Turn != Them) return;                         // not their turn: ignore
                if (!int.TryParse(args, out int move) || !IsLegal(move, Them)) return;
                Play(move, Them);
            }
            else if (command == "AGAIN")
            {
                if (Over) NewRound();                              // if I already started the next round, ignore
            }
        }

        protected override void OnConnected()
        {
            _everConnected = true;
            UpdateTexts();
        }

        protected override void OnOpponentLeft()
        {
            UpdateTexts();
        }

        // ---------- texts ----------

        protected void UpdateTexts()
        {
            _scoreLabel.Text = "You " + _wins[Me] + "   -   " + _wins[Them] + " " + OtherName + "      draws " + _draws;
            _againButton.IsVisible = Over && Connected;

            if (!Connected)
            {
                if (_everConnected) StatusLabel.Text = OtherName + " left";
                return;
            }

            if (Over)
                StatusLabel.Text = Winner < 0 ? "It's a draw" : (Winner == Me ? "You won!" : OtherName + " won");
            else if (Turn == Me)
                StatusLabel.Text = "Your turn  " + Hint(Me);
            else
                StatusLabel.Text = OtherName + "'s turn  " + Hint(Me);
        }

        // ---------- drawing ----------

        private class BoardDrawer : IDrawable
        {
            private readonly TurnGameBase _game;
            public BoardDrawer(TurnGameBase game) { _game = game; }

            public void Draw(ICanvas canvas, RectF rect)
            {
                canvas.StrokeLineCap = LineCap.Round;
                canvas.StrokeLineJoin = LineJoin.Round;
                _game.DrawBoard(canvas, rect);
            }
        }

        // The biggest area with the given width:height ratio that fits in the board view, centred.
        protected static RectF Fit(float width, float height, float ratio)
        {
            float w = width, h = width / ratio;
            if (h > height)
            {
                h = height;
                w = height * ratio;
            }
            return new RectF((width - w) / 2f, (height - h) / 2f, w, h);
        }
    }
}
