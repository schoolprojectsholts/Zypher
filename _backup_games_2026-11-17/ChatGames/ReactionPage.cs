using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using Color = Microsoft.Maui.Graphics.Color;
using Colors = Microsoft.Maui.Graphics.Colors;

namespace Zypher
{
    // Reaction duel: five rounds. The screen is red; when it turns green, tap as fast as you can.
    // Tapping while it is still red is a fault. The faster player wins the round; most rounds wins.
    // Messages:  READY (host: start)   TIME|round|milliseconds   AGAIN|seed
    public class ReactionPage : GamePageBase
    {
        private const int Rounds = 5;
        private const int TimeoutMs = 2500;      // no tap within this long = 2500 ms
        private const int FaultMs = 100000;      // tapped too early

        private enum Stage { Idle, Wait, Go, Done }

        private static readonly Color WaitColor = Color.FromArgb("#7A2330");
        private static readonly Color GoColor = Color.FromArgb("#1E8E5A");

        private readonly Grid _area = new Grid { BackgroundColor = PageBg };
        private readonly Label _big = new Label
        {
            TextColor = Theme.Text,
            FontSize = 40,
            FontAttributes = FontAttributes.Bold,
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
            HorizontalTextAlignment = TextAlignment.Center,
            InputTransparent = true
        };
        private readonly Label _small = new Label
        {
            TextColor = Theme.Muted,
            FontSize = 15,
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.End,
            HorizontalTextAlignment = TextAlignment.Center,
            Margin = new Thickness(16, 0, 16, 28),
            InputTransparent = true
        };
        private readonly Button _againButton;

        private readonly Dictionary<int, int> _theirTimes = new Dictionary<int, int>();
        private readonly Stopwatch _stopwatch = new Stopwatch();
        private Stage _stage = Stage.Idle;
        private TaskCompletionSource<bool> _tap = new TaskCompletionSource<bool>();
        private int _runId;
        private bool _running;
        private int _myWins, _theirWins;

        public ReactionPage(int conversationId, string otherUser, string otherName, bool host, int seed)
            : base(conversationId, "reaction", "Reaction duel", otherUser, otherName, host, seed)
        {
            _againButton = MakeButton("Play again", true, OnAgainClicked);
            _againButton.IsVisible = false;
            _againButton.VerticalOptions = LayoutOptions.End;
            _againButton.HorizontalOptions = LayoutOptions.Center;
            _againButton.Margin = new Thickness(0, 0, 0, 80);

            _area.Add(_big, 0, 0);
            _area.Add(_small, 0, 0);
            _area.Add(_againButton, 0, 0);
            _area.GestureRecognizers.Add(new TapGestureRecognizer { Command = new Command(OnTapped) });

            _big.Text = "Waiting for the game to start...";
            SetBody(_area);
        }

        // ---------- tapping ----------

        private void OnTapped()
        {
            if (_stage == Stage.Wait || _stage == Stage.Go)
            {
                if (_stage == Stage.Go) _stopwatch.Stop();
                _tap.TrySetResult(true);
            }
        }

        // ---------- the rounds ----------

        protected override void OnConnected()
        {
            if (IsHost)
            {
                _ = SendAsync("READY");
                _ = RunAsync(Seed);
            }
        }

        protected override void OnOpponentLeft()
        {
            _small.Text = OtherName + " left the game.";
        }

        protected override void OnClosing()
        {
            _runId++;
            _tap.TrySetResult(true);
        }

        protected override void OnMessage(string command, string args)
        {
            if (command == "READY")
            {
                if (!IsHost) _ = RunAsync(Seed);
            }
            else if (command == "TIME")
            {
                string[] f = args.Split('|');
                if (f.Length == 2 && int.TryParse(f[0], out int round) && int.TryParse(f[1], out int ms))
                    _theirTimes[round] = ms;
            }
            else if (command == "AGAIN")
            {
                if (!_running && int.TryParse(args, out int newSeed)) _ = RunAsync(newSeed);
            }
        }

        private async void OnAgainClicked(object sender, EventArgs e)
        {
            if (_running || !Connected) return;
            int newSeed = Random.Shared.Next(1, int.MaxValue);
            await SendAsync("AGAIN|" + newSeed);
            _ = RunAsync(newSeed);
        }

        private static string TimeText(int ms) => ms >= FaultMs ? "too early" : ms + " ms";

        // Red/green screens get white text; the normal screen uses the theme's text colors.
        private void SetArea(Color color, bool vivid)
        {
            _area.BackgroundColor = color;
            _big.TextColor = vivid ? Colors.White : Theme.Text;
            _small.TextColor = vivid ? Color.FromArgb("#F2F2F2") : Theme.Muted;
        }

        private async Task RunAsync(int seed)
        {
            if (_running) return;
            _running = true;
            int run = ++_runId;
            _againButton.IsVisible = false;
            _theirTimes.Clear();
            _myWins = 0;
            _theirWins = 0;

            // The same waiting times on both phones: they come from the shared seed.
            var random = new Random(seed);
            int[] delays = new int[Rounds];
            for (int i = 0; i < Rounds; i++) delays[i] = 1500 + random.Next(3000);

            SetArea(PageBg, false);
            _big.Text = "Get ready...";
            _small.Text = "";
            await Task.Delay(1500);

            for (int round = 0; round < Rounds; round++)
            {
                if (IsClosed || run != _runId) return;

                // 1. Red screen: wait. Tapping now is a fault.
                SetArea(WaitColor, true);
                _big.Text = "Wait for green...";
                _small.Text = "Round " + (round + 1) + " of " + Rounds + "     You " + _myWins + " - " + _theirWins + " " + OtherName;
                _tap = new TaskCompletionSource<bool>();
                _stage = Stage.Wait;

                int mine;
                Task delay = Task.Delay(delays[round]);
                Task first = await Task.WhenAny(delay, _tap.Task);
                if (first == _tap.Task)
                {
                    mine = FaultMs;
                    _stage = Stage.Done;
                    _big.Text = "Too early!";
                }
                else
                {
                    // 2. Green: tap!
                    _tap = new TaskCompletionSource<bool>();
                    SetArea(GoColor, true);
                    _big.Text = "TAP!";
                    _stage = Stage.Go;
                    _stopwatch.Restart();

                    Task result = await Task.WhenAny(_tap.Task, Task.Delay(TimeoutMs));
                    _stage = Stage.Done;
                    mine = result == _tap.Task ? (int)_stopwatch.ElapsedMilliseconds : TimeoutMs;
                    _stopwatch.Stop();
                }

                if (IsClosed || run != _runId) return;
                await SendAsync("TIME|" + round + "|" + mine);
                SetArea(PageBg, false);
                _big.Text = mine >= FaultMs ? "Too early!" : mine + " ms";
                _small.Text = "Waiting for " + OtherName + "...";

                // 3. Wait for the other player's time, then show who won the round.
                while (!_theirTimes.ContainsKey(round))
                {
                    if (IsClosed || run != _runId || !Connected)
                    {
                        _running = false;
                        _small.Text = OtherName + " left the game.";
                        return;
                    }
                    await Task.Delay(50);
                }

                int theirs = _theirTimes[round];
                string outcome;
                if (mine == theirs) outcome = "Tie";
                else if (mine < theirs) { _myWins++; outcome = "You win the round!"; }
                else { _theirWins++; outcome = OtherName + " wins the round"; }

                _big.Text = outcome;
                _small.Text = "You: " + TimeText(mine) + "     " + OtherName + ": " + TimeText(theirs);
                await Task.Delay(2300);
            }

            _running = false;
            _stage = Stage.Idle;
            SetArea(PageBg, false);
            _big.Text = _myWins > _theirWins ? "You win!" : (_myWins < _theirWins ? OtherName + " wins" : "It's a tie");
            _small.Text = "Final score:  You " + _myWins + " - " + _theirWins + " " + OtherName;
            _againButton.IsVisible = Connected;
        }
    }
}
