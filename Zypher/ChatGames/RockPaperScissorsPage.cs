using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using Color = Microsoft.Maui.Graphics.Color;
using Colors = Microsoft.Maui.Graphics.Colors;

namespace Zypher
{
    // Rock paper scissors: both choose, then both picks are shown at the same time. Plays on round after round.
    // Message:  PICK|round|0-2   (0 = rock, 1 = paper, 2 = scissors)
    public class RockPaperScissorsPage : GamePageBase
    {
        private static readonly string[] Names = { "Rock", "Paper", "Scissors" };

        private readonly Dictionary<int, int> _theirPicks = new Dictionary<int, int>();
        private readonly Button[] _buttons = new Button[3];
        private readonly Label _scoreLabel = new Label
        {
            TextColor = Colors.White,
            FontSize = 16,
            FontAttributes = FontAttributes.Bold,
            HorizontalOptions = LayoutOptions.Center
        };
        private readonly Label _resultLabel = new Label
        {
            TextColor = Colors.White,
            FontSize = 26,
            FontAttributes = FontAttributes.Bold,
            HorizontalOptions = LayoutOptions.Center,
            HorizontalTextAlignment = TextAlignment.Center
        };
        private readonly Label _infoLabel = new Label
        {
            TextColor = Color.FromArgb("#9AA8C7"),
            FontSize = 14,
            HorizontalOptions = LayoutOptions.Center,
            HorizontalTextAlignment = TextAlignment.Center
        };

        private int _round;
        private int _myPick = -1;
        private bool _busy;               // showing the result of a round
        private int _myWins, _theirWins, _ties;

        public RockPaperScissorsPage(int conversationId, string otherUser, string otherName, bool host, int seed)
            : base(conversationId, "rps", "Rock paper scissors", otherUser, otherName, host, seed)
        {
            var buttonRow = new Grid { ColumnSpacing = 10, Margin = new Thickness(16, 0) };
            for (int i = 0; i < 3; i++)
            {
                buttonRow.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
                int pick = i;
                var button = new Button
                {
                    Text = Names[i].ToUpperInvariant(),
                    FontSize = 14,
                    FontAttributes = FontAttributes.Bold,
                    TextColor = Accent,
                    BackgroundColor = Panel,
                    BorderColor = Edge,
                    BorderWidth = 1,
                    CornerRadius = 16,
                    HeightRequest = 90
                };
                button.Clicked += (s, e) => Choose(pick);
                _buttons[i] = button;
                buttonRow.Add(button, i, 0);
            }

            var body = new VerticalStackLayout { Spacing = 22, Padding = new Thickness(0, 30), VerticalOptions = LayoutOptions.Center };
            body.Children.Add(_scoreLabel);
            body.Children.Add(_resultLabel);
            body.Children.Add(_infoLabel);
            body.Children.Add(buttonRow);
            SetBody(body);

            SetButtons(false);
            UpdateTexts();
        }

        protected override void OnConnected()
        {
            SetButtons(true);
            _resultLabel.Text = "Choose!";
            UpdateTexts();
        }

        protected override void OnOpponentLeft()
        {
            SetButtons(false);
            _infoLabel.Text = OtherName + " left the game.";
        }

        private void SetButtons(bool enabled)
        {
            foreach (Button b in _buttons) b.IsEnabled = enabled;
        }

        private void UpdateTexts()
        {
            _scoreLabel.Text = "You " + _myWins + "   -   " + _theirWins + " " + OtherName + "      ties " + _ties;
        }

        private async void Choose(int pick)
        {
            if (!Connected || _busy || _myPick >= 0) return;

            _myPick = pick;
            SetButtons(false);
            _resultLabel.Text = "You chose " + Names[pick];
            _infoLabel.Text = _theirPicks.ContainsKey(_round) ? "" : "Waiting for " + OtherName + "...";

            await SendAsync("PICK|" + _round + "|" + pick);
            TryResolve();
        }

        protected override void OnMessage(string command, string args)
        {
            if (command != "PICK") return;

            string[] f = args.Split('|');
            if (f.Length != 2 || !int.TryParse(f[0], out int round) || !int.TryParse(f[1], out int pick)) return;
            if (pick < 0 || pick > 2) return;

            _theirPicks[round] = pick;
            if (round == _round && _myPick < 0)
                _infoLabel.Text = OtherName + " has chosen. Your turn!";
            TryResolve();
        }

        private void TryResolve()
        {
            if (_busy || _myPick < 0 || !_theirPicks.TryGetValue(_round, out int theirs)) return;

            _busy = true;
            int mine = _myPick;
            string outcome;
            if (mine == theirs)
            {
                _ties++;
                outcome = "It's a tie";
            }
            else if ((mine - theirs + 3) % 3 == 1)
            {
                _myWins++;
                outcome = "You win this round!";
            }
            else
            {
                _theirWins++;
                outcome = OtherName + " wins this round";
            }

            _resultLabel.Text = Names[mine] + "  vs  " + Names[theirs] + "\n" + outcome;
            _infoLabel.Text = "";
            UpdateTexts();
            _ = NextRoundAsync();
        }

        private async Task NextRoundAsync()
        {
            await Task.Delay(2200);
            if (IsClosed) return;

            _theirPicks.Remove(_round);
            _round++;
            _myPick = -1;
            _busy = false;
            _resultLabel.Text = "Choose!";
            _infoLabel.Text = _theirPicks.ContainsKey(_round) ? OtherName + " has chosen. Your turn!" : "";
            SetButtons(Connected);
        }
    }
}
