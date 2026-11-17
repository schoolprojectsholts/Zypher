using System;
using System.Threading.Tasks;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using Color = Microsoft.Maui.Graphics.Color;
using Colors = Microsoft.Maui.Graphics.Colors;

namespace Zypher
{
    // The list of all games: what the menu shows and how to open each one.
    public static class GameCatalog
    {
        public static readonly (string Kind, string Title)[] All =
        {
            ("ttt", "Tic-tac-toe"),
            ("c4", "Connect 4"),
            ("reversi", "Reversi"),
            ("memory", "Memory"),
            ("rps", "Rock paper scissors"),
            ("reaction", "Reaction duel"),
            ("fruit", "Fruit slice"),
            ("tap", "Tap race"),
            ("math", "Math duel"),
            ("mole", "Whack-a-mole")
        };

        public static string TitleOf(string kind)
        {
            foreach (var game in All)
                if (game.Kind == kind) return game.Title;
            return null;
        }

        public static string KindOf(string title)
        {
            foreach (var game in All)
                if (game.Title == title) return game.Kind;
            return null;
        }

        public static GamePageBase Create(string kind, int conversationId, string otherUser, string otherName, bool host, int seed)
        {
            switch (kind)
            {
                case "ttt": return new TicTacToePage(conversationId, otherUser, otherName, host, seed);
                case "c4": return new ConnectFourPage(conversationId, otherUser, otherName, host, seed);
                case "reversi": return new ReversiPage(conversationId, otherUser, otherName, host, seed);
                case "memory": return new MemoryPage(conversationId, otherUser, otherName, host, seed);
                case "rps": return new RockPaperScissorsPage(conversationId, otherUser, otherName, host, seed);
                case "reaction": return new ReactionPage(conversationId, otherUser, otherName, host, seed);
                case "fruit": return new FruitSlicePage(conversationId, otherUser, otherName, host, seed);
                case "tap": return new TapRacePage(conversationId, otherUser, otherName, host, seed);
                case "math": return new MathDuelPage(conversationId, otherUser, otherName, host, seed);
                case "mole": return new WhackAMolePage(conversationId, otherUser, otherName, host, seed);
                default: return null;
            }
        }
    }

    // A page that takes part in a game with the other person in a direct chat.
    public interface IGamePage
    {
        // Called (on the main thread) for every game message the other person sends.
        void OnGameMessage(string payload);
    }

    // Sends game messages. They travel as   GAME|chat|ENC1:...   - encrypted with the chat key like every
    // other message, so the server only relays scrambled text. Nothing is stored.
    public static class GameChannel
    {
        public static async Task<bool> SendAsync(int conversationId, string payload)
        {
            try
            {
                string secret = ChatCrypto.EncryptTextCached(conversationId, payload)
                                ?? await ChatCrypto.EncryptTextAsync(conversationId, payload);
                if (secret == null) return false;
                await UserSession.Connection.SendLineAsync("GAME|" + conversationId + "|" + secret);
                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                return false;
            }
        }
    }

    // Shared look and behaviour of all game pages: header with a back button, invitation handshake,
    // "the other person left" handling. A game only has to build its play area and react to its messages.
    //
    // Handshake:  host page opens -> sends INVITE|kind|seed|time
    //             guest accepts in the chat -> guest page opens and sends ACCEPT -> both pages are "Connected".
    public abstract class GamePageBase : ContentPage, IGamePage
    {
        // The games use the current theme's colors (read every time, so they follow a theme change).
        protected static Color PageBg => Theme.Bg;
        protected static Color Panel => Theme.Surface;
        protected static Color Edge => Theme.Line;
        protected static Color Accent => Theme.Accent;
        protected static Color Accent2 => Theme.Accent2;
        protected static Color Ink => Theme.Text;
        protected static Color Muted => Theme.Muted;
        protected static Color Danger => Theme.Danger;
        protected static Color BoardBg => Theme.Field;

        protected readonly int Conv;
        protected readonly string Kind;
        protected readonly string OtherUser;
        protected readonly string OtherName;
        protected readonly bool IsHost;
        protected readonly int Seed;

        protected readonly Label TitleLabel = new Label
        {
            TextColor = Theme.Text,
            FontSize = 17,
            FontAttributes = FontAttributes.Bold
        };

        protected readonly Label StatusLabel = new Label
        {
            TextColor = Theme.Muted,
            FontSize = 12
        };

        // True once the other person has accepted (host) / once I accepted (guest).
        protected bool Connected { get; private set; }
        protected bool IsClosed => _left;

        private bool _started;
        private bool _left;

        protected GamePageBase(int conversationId, string kind, string title, string otherUser, string otherName, bool host, int seed)
        {
            Conv = conversationId;
            Kind = kind;
            OtherUser = otherUser;
            OtherName = string.IsNullOrEmpty(otherName) ? otherUser : otherName;
            IsHost = host;
            Seed = seed;

            BackgroundColor = PageBg;
            NavigationPage.SetHasNavigationBar(this, false);
            TitleLabel.Text = title;
        }

        // The game page calls this once (at the end of its constructor) with its play area.
        protected void SetBody(View body)
        {
            var back = new Button
            {
                Text = ((char)0x2190).ToString(),
                FontSize = 20,
                TextColor = Accent,
                BackgroundColor = Colors.Transparent,
                BorderColor = Edge,
                BorderWidth = 1,
                CornerRadius = 12,
                WidthRequest = 44,
                HeightRequest = 44,
                Padding = new Thickness(0)
            };
            back.Clicked += async (s, e) => await CloseAsync();

            var titles = new VerticalStackLayout { Spacing = 2, VerticalOptions = LayoutOptions.Center };
            titles.Children.Add(TitleLabel);
            titles.Children.Add(StatusLabel);

            var header = new Grid
            {
                BackgroundColor = Panel,
                Padding = new Thickness(14, 12),
                ColumnSpacing = 12
            };
            header.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            header.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            header.Add(back, 0, 0);
            header.Add(titles, 1, 0);

            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            root.RowDefinitions.Add(new RowDefinition(GridLength.Star));
            root.Add(header, 0, 0);
            root.Add(body, 0, 1);

            Content = root;
        }

        protected Task<bool> SendAsync(string payload) => GameChannel.SendAsync(Conv, payload);

        protected static Button MakeButton(string text, bool filled, EventHandler onClick)
        {
            var button = new Button
            {
                Text = text,
                FontAttributes = FontAttributes.Bold,
                FontSize = 13,
                TextColor = filled ? Theme.OnAccent : Accent,
                BackgroundColor = filled ? Accent : Colors.Transparent,
                BorderColor = Edge,
                BorderWidth = filled ? 0 : 1,
                CornerRadius = 20,
                HeightRequest = 40,
                Padding = new Thickness(16, 0)
            };
            button.Clicked += onClick;
            return button;
        }

        // ---------- hooks for the games ----------

        protected virtual void OnConnected() { }
        protected virtual void OnOpponentLeft() { }
        protected virtual void OnClosing() { }
        protected abstract void OnMessage(string command, string args);

        // ---------- starting and leaving ----------

        protected override async void OnAppearing()
        {
            base.OnAppearing();
            if (_started) return;
            _started = true;

            if (IsHost)
            {
                StatusLabel.Text = "Waiting for " + OtherName + " to accept...";
                string invite = "INVITE|" + Kind + "|" + Seed + "|" + DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (!await SendAsync(invite))
                {
                    await DisplayAlert("Could not start", "The invitation could not be sent. Check your connection.", "OK");
                    await CloseAsync();
                }
            }
            else
            {
                Connected = true;
                StatusLabel.Text = "Playing with " + OtherName;
                await SendAsync("ACCEPT");
                OnConnected();
            }
        }

        public void OnGameMessage(string payload)
        {
            if (_left || string.IsNullOrEmpty(payload)) return;

            string command = payload;
            string args = "";
            int bar = payload.IndexOf('|');
            if (bar >= 0)
            {
                command = payload.Substring(0, bar);
                args = payload.Substring(bar + 1);
            }

            switch (command)
            {
                case "ACCEPT":
                    if (IsHost && !Connected)
                    {
                        Connected = true;
                        StatusLabel.Text = "Playing with " + OtherName;
                        OnConnected();
                    }
                    break;

                case "DECLINE":
                    _ = DeclinedAsync();
                    break;

                case "LEAVE":
                    Connected = false;
                    StatusLabel.Text = OtherName + " left";
                    OnOpponentLeft();
                    break;

                default:
                    OnMessage(command, args);
                    break;
            }
        }

        private async Task DeclinedAsync()
        {
            await DisplayAlert("No game", OtherName + " can't play right now.", "OK");
            await CloseAsync();
        }

        protected async Task CloseAsync()
        {
            if (_left) return;
            _left = true;
            OnClosing();
            try
            {
                await GameChannel.SendAsync(Conv, "LEAVE");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
            try
            {
                await Navigation.PopAsync();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // The phone's own back button.
        protected override bool OnBackButtonPressed()
        {
            _ = CloseAsync();
            return true;
        }
    }
}
