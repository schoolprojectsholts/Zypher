using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Dispatching;
using Microsoft.Maui.Graphics;
using Color = Microsoft.Maui.Graphics.Color;
using Colors = Microsoft.Maui.Graphics.Colors;

namespace Zypher
{
    // Base for timed games where both players play the SAME round on their own phone and the higher score wins
    // (Fruit slice, Tap race, Math duel, Whack-a-mole).
    //
    // It does the countdown, the timer, sending the score, the result card and "play again".
    // A game only has to build its round from the seed, draw itself (or show buttons) and call AddScore.
    //
    // Messages:  READY (host: start the countdown)   SCORE|points   AGAIN|newSeed
    public abstract class ScoreRaceBase : GamePageBase
    {
        protected enum Phase { Lobby, Countdown, Playing, Finished, Over }

        protected Phase State { get; private set; } = Phase.Lobby;
        protected int Score { get; private set; }
        protected int RoundSeed { get; private set; }

        protected readonly GraphicsView Canvas = new GraphicsView();

        private readonly Stopwatch _clock = new Stopwatch();
        private IDispatcherTimer _timer;
        private int? _theirScore;
        private bool _down;

        private readonly Label _timeLabel = new Label { TextColor = Colors.White, FontSize = 20, FontAttributes = FontAttributes.Bold };
        private readonly Label _scoreLabel = new Label { TextColor = Colors.White, FontSize = 20, FontAttributes = FontAttributes.Bold };
        private readonly Label _countLabel = new Label
        {
            TextColor = Colors.White,
            FontSize = 90,
            FontAttributes = FontAttributes.Bold,
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
            InputTransparent = true,
            IsVisible = false
        };
        private readonly Border _resultCard = new Border();
        private readonly Label _resultTitle = new Label
        {
            TextColor = Colors.White,
            FontSize = 26,
            FontAttributes = FontAttributes.Bold,
            HorizontalOptions = LayoutOptions.Center
        };
        private readonly Label _resultText = new Label
        {
            TextColor = Color.FromArgb("#9AA8C7"),
            FontSize = 15,
            HorizontalOptions = LayoutOptions.Center,
            HorizontalTextAlignment = TextAlignment.Center
        };
        private readonly Button _againButton;

        protected ScoreRaceBase(int conversationId, string kind, string title, string otherUser, string otherName, bool host, int seed)
            : base(conversationId, kind, title, otherUser, otherName, host, seed)
        {
            _againButton = MakeButton("PLAY AGAIN", true, OnAgainClicked);
            _againButton.HorizontalOptions = LayoutOptions.Center;
        }

        // ---------- what a game provides ----------

        protected abstract double Duration { get; }                    // seconds
        protected abstract void BuildRound(int seed);                  // prepare a fresh round from the seed
        protected virtual void DrawGame(ICanvas canvas, RectF rect, double now) { }
        protected virtual void OnPlayStarted() { }
        protected virtual void OnTick(double now) { }
        protected virtual void OnPlayEnded() { }
        protected virtual void OnPress(PointF point) { }
        protected virtual void OnDrag(PointF point) { }
        protected virtual void OnRelease() { }

        protected double Now => _clock.IsRunning ? _clock.Elapsed.TotalSeconds : 0;
        protected bool Playing => State == Phase.Playing;

        protected void AddScore(int delta)
        {
            Score = Math.Max(0, Score + delta);
            _scoreLabel.Text = "Score " + Score;
        }

        // A game calls this at the end of its constructor. playArea is what the player sees and touches
        // (null = just the Canvas that the game draws on).
        protected void InitRace(View playArea = null)
        {
            Canvas.Drawable = new RaceDrawer(this);
            Canvas.StartInteraction += (s, e) =>
            {
                if (!Playing || e.Touches.Length == 0) return;
                _down = true;
                OnPress(e.Touches[0]);
            };
            Canvas.DragInteraction += (s, e) =>
            {
                if (!_down || !Playing || e.Touches.Length == 0) return;
                OnDrag(e.Touches[0]);
            };
            Canvas.EndInteraction += (s, e) => { _down = false; OnRelease(); };
            Canvas.CancelInteraction += (s, e) => { _down = false; OnRelease(); };

            var cardContent = new VerticalStackLayout { Spacing = 10 };
            cardContent.Children.Add(_resultTitle);
            cardContent.Children.Add(_resultText);
            cardContent.Children.Add(_againButton);
            _resultCard.Content = cardContent;
            _resultCard.BackgroundColor = Color.FromArgb("#F0121B30");
            _resultCard.Stroke = Edge;
            _resultCard.StrokeThickness = 1;
            _resultCard.StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = new CornerRadius(18) };
            _resultCard.Padding = new Thickness(26, 20);
            _resultCard.HorizontalOptions = LayoutOptions.Center;
            _resultCard.VerticalOptions = LayoutOptions.Center;
            _resultCard.IsVisible = false;

            var scores = new Grid { Padding = new Thickness(18, 10) };
            scores.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            scores.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            _scoreLabel.HorizontalOptions = LayoutOptions.End;
            scores.Add(_timeLabel, 0, 0);
            scores.Add(_scoreLabel, 1, 0);

            var play = new Grid();
            play.Add(playArea ?? Canvas, 0, 0);
            play.Add(_countLabel, 0, 0);
            play.Add(_resultCard, 0, 0);

            var body = new Grid();
            body.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            body.RowDefinitions.Add(new RowDefinition(GridLength.Star));
            body.Add(scores, 0, 0);
            body.Add(play, 0, 1);
            SetBody(body);

            RoundSeed = Seed;
            BuildRound(RoundSeed);
            AddScore(0);
            _timeLabel.Text = ((int)Duration) + "s";
        }

        // ---------- the round ----------

        protected override void OnConnected()
        {
            if (IsHost)
            {
                _ = SendAsync("READY");
                _ = StartCountdownAsync();
            }
            else
            {
                StatusLabel.Text = "Playing with " + OtherName + ". Get ready...";
            }
        }

        protected override void OnOpponentLeft()
        {
            if (State == Phase.Finished || State == Phase.Over)
            {
                _resultText.Text = OtherName + " left the game.";
                _againButton.IsVisible = false;
            }
        }

        protected override void OnClosing()
        {
            _timer?.Stop();
            State = Phase.Over;
        }

        private async Task StartCountdownAsync()
        {
            if (State == Phase.Countdown || State == Phase.Playing) return;

            State = Phase.Countdown;
            _resultCard.IsVisible = false;
            Score = 0;
            AddScore(0);
            _theirScore = null;
            _timeLabel.Text = ((int)Duration) + "s";
            _clock.Reset();
            Canvas.Invalidate();

            _countLabel.IsVisible = true;
            for (int i = 3; i >= 1; i--)
            {
                _countLabel.Text = i.ToString();
                await Task.Delay(800);
                if (IsClosed) return;
            }
            _countLabel.Text = "GO!";
            await Task.Delay(400);
            if (IsClosed) return;
            _countLabel.IsVisible = false;

            State = Phase.Playing;
            _clock.Restart();
            OnPlayStarted();

            if (_timer == null)
            {
                _timer = Dispatcher.CreateTimer();
                _timer.Interval = TimeSpan.FromMilliseconds(16);
                _timer.Tick += (s, e) => Tick();
            }
            _timer.Start();
        }

        private void Tick()
        {
            if (State != Phase.Playing) return;
            double now = Now;

            if (now >= Duration)
            {
                _ = FinishAsync();
                return;
            }

            _timeLabel.Text = Math.Max(0, (int)Math.Ceiling(Duration - now)) + "s";
            OnTick(now);
            Canvas.Invalidate();
        }

        private async Task FinishAsync()
        {
            _timer?.Stop();
            State = Phase.Finished;
            _timeLabel.Text = "0s";
            OnPlayEnded();
            Canvas.Invalidate();

            await SendAsync("SCORE|" + Score);
            if (_theirScore.HasValue)
            {
                ShowResult();
            }
            else
            {
                _resultTitle.Text = "Time!";
                _resultText.Text = "You scored " + Score + ".\nWaiting for " + OtherName + " to finish...";
                _againButton.IsVisible = false;
                _resultCard.IsVisible = true;
            }
        }

        private void ShowResult()
        {
            State = Phase.Over;
            int theirs = _theirScore ?? 0;
            _resultTitle.Text = Score > theirs ? "You win!" : (Score < theirs ? OtherName + " wins" : "It's a tie");
            _resultText.Text = "You  " + Score + "   -   " + theirs + "  " + OtherName;
            _againButton.IsVisible = Connected;
            _resultCard.IsVisible = true;
        }

        private async void OnAgainClicked(object sender, EventArgs e)
        {
            if (State != Phase.Over || !Connected) return;
            int newSeed = Random.Shared.Next(1, int.MaxValue);
            await SendAsync("AGAIN|" + newSeed);
            NewRound(newSeed);
        }

        private void NewRound(int seed)
        {
            RoundSeed = seed;
            BuildRound(seed);
            _ = StartCountdownAsync();
        }

        protected override void OnMessage(string command, string args)
        {
            if (command == "READY")
            {
                if (!IsHost) _ = StartCountdownAsync();
            }
            else if (command == "SCORE")
            {
                if (int.TryParse(args, out int s))
                {
                    _theirScore = s;
                    if (State == Phase.Finished) ShowResult();
                }
            }
            else if (command == "AGAIN")
            {
                if (State == Phase.Over && int.TryParse(args, out int newSeed))
                    NewRound(newSeed);
            }
        }

        // ---------- drawing ----------

        private class RaceDrawer : IDrawable
        {
            private readonly ScoreRaceBase _game;
            public RaceDrawer(ScoreRaceBase game) { _game = game; }

            public void Draw(ICanvas canvas, RectF rect)
            {
                canvas.FillColor = BoardBg;
                canvas.FillRectangle(rect);
                canvas.StrokeLineCap = LineCap.Round;
                canvas.StrokeLineJoin = LineJoin.Round;
                _game.DrawGame(canvas, rect, _game.Now);
            }
        }
    }
}
