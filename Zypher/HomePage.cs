using System;
using System.Threading.Tasks;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using Color = Microsoft.Maui.Graphics.Color;

namespace Zypher
{
    // The main screen after logging in, in two panels:
    //
    //     +---------------------+------------------------------------------+
    //     |  your profile       |                                          |
    //     |  new chat / group   |        the open chat (right side):       |
    //     |---------------------|        messages, photos, polls, ink      |
    //     |  your chats         |                                          |
    //     +---------------------+------------------------------------------+
    //
    // The left panel is the ChatListPage, the right panel is a ChatPage (one is made for each chat you open).
    // In a narrow window (a phone) only one panel is shown at a time: the list, or the open chat with a back arrow.
    //
    // This page is also the ONLY one that listens to the server's pushed lines, and hands each line to both panels.
    public class HomePage : ContentPage
    {
        private const double WideAt = 760;          // window width from which both panels are shown
        private const double SidebarWidth = 340;

        private readonly Grid _root = new Grid();
        private readonly ChatListPage _list;
        private readonly Grid _right = new Grid();
        private readonly View _empty;
        private ChatPage _chat;                      // the chat that is open on the right (null = none)
        private int _chatId = -1;

        // A thin bar at the top that appears while the server is offline (local network mode).
        private readonly Border _banner = new Border { IsVisible = false, StrokeThickness = 0, Padding = new Thickness(14, 8) };
        private readonly Label _bannerText = new Label { FontSize = 13, HorizontalTextAlignment = TextAlignment.Center };
        private int _bannerVersion;

        public HomePage()
        {
            // DynamicResource: these follow the theme by themselves when it changes.
            this.SetDynamicResource(BackgroundColorProperty, "Bg");
            _right.SetDynamicResource(BackgroundColorProperty, "Bg");
            NavigationPage.SetHasNavigationBar(this, false);
            NavigationPage.SetHasBackButton(this, false);
            AppNav.Page = this;

            _root.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(SidebarWidth)));
            _root.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

            _list = new ChatListPage();
            _list.ChatChosen += OnChatChosen;
            _list.LogoutRequested += OnLogout;
            _list.ChatDeleted += id => { if (_chatId == id) CloseChat(clearSelection: true); };

            _empty = BuildEmptyState();

            // A thin line between the two panels.
            var divider = new BoxView { WidthRequest = 1, HorizontalOptions = LayoutOptions.Start };
            divider.SetDynamicResource(BoxView.ColorProperty, "Line");
            _right.Children.Add(divider);
            _right.Children.Add(_empty);

            _root.Add(_list, 0, 0);
            _root.Add(_right, 1, 0);

            _banner.SetDynamicResource(VisualElement.BackgroundColorProperty, "Accent");
            _bannerText.SetDynamicResource(Label.TextColorProperty, "OnAccent");
            _banner.Content = _bannerText;

            var page = new Grid();
            page.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            page.RowDefinitions.Add(new RowDefinition(GridLength.Star));
            page.Add(_banner, 0, 0);
            page.Add(_root, 0, 1);
            Content = page;

            SizeChanged += (s, e) => ApplyLayout();

            LocalNet.StateChanged += OnNetworkStateChanged;
            LocalNet.BackOnline += OnBackOnline;
            LocalNet.MustLogInAgain += OnMustLogInAgain;
        }

        // ---------- server offline / back online ----------

        private void OnNetworkStateChanged()
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                if (!LocalNet.Offline) return;   // "back online" is shown by OnBackOnline
                int n = LocalNet.NearbyCount;
                _bannerVersion++;
                _bannerText.Text = "Server offline  ·  chatting over this Wi-Fi  ·  " +
                                   (n == 0 ? "looking for people nearby..." : n == 1 ? "1 person nearby" : n + " people nearby");
                _banner.IsVisible = true;
            });
        }

        private void OnBackOnline()
        {
            MainThread.BeginInvokeOnMainThread(async () =>
            {
                int version = ++_bannerVersion;
                _bannerText.Text = "Back online  ·  messages sent while offline were saved on the server";
                _banner.IsVisible = true;

                await _list.RefreshAsync();
                if (_chat != null) await _chat.ReloadAsync();

                await Task.Delay(4000);
                if (version == _bannerVersion) _banner.IsVisible = false;
            });
        }

        private void OnMustLogInAgain()
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                _bannerVersion++;
                _bannerText.Text = "The server is back, but it needs you to log in again (log out, then log in).";
                _banner.IsVisible = true;
            });
        }

        // ---------- reminders ----------

        // RMD|chat|id|createdBy|ENC1:...   A reminder is due: unlock its text with the chat key and show it.
        private async Task ShowReminderAsync(string line)
        {
            string[] f = line.Split('|', 5);
            if (f.Length < 5 || !int.TryParse(f[1], out int conv)) return;

            string text = null;
            try
            {
                await ChatCrypto.GetChatKeyAsync(conv, create: false);   // the chat may not have been opened yet
                text = ChatCrypto.DecryptText(conv, f[4]);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }

            ChatSummary chat = _list.Find(conv);
            string body = text ?? "(open the chat to read it)";
            if (chat == null)
            {
                await DisplayAlert("\u23F0 Reminder", body, "OK");
                return;
            }
            bool open = await DisplayAlert("\u23F0 Reminder", "From \"" + chat.Title + "\":\n\n" + body, "Open chat", "Later");
            if (open)
            {
                _list.SetSelected(chat.Id);
                OnChatChosen(chat);
            }
        }

        // What the right panel shows while no chat is open.
        private static View BuildEmptyState()
        {
            var stack = new VerticalStackLayout
            {
                Spacing = 8,
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center
            };
            var name = new Label
            {
                Text = "zypher",
                FontSize = 34,
                FontAttributes = FontAttributes.Bold,
                HorizontalOptions = LayoutOptions.Center
            };
            name.SetDynamicResource(Label.TextColorProperty, "Text");
            var hint = new Label
            {
                Text = "Pick a chat on the left, or start a new one.",
                FontSize = 14,
                HorizontalOptions = LayoutOptions.Center,
                HorizontalTextAlignment = TextAlignment.Center
            };
            hint.SetDynamicResource(Label.TextColorProperty, "Faint");
            stack.Children.Add(name);
            stack.Children.Add(hint);
            return stack;
        }

        // ---------- showing the page ----------

        protected override async void OnAppearing()
        {
            base.OnAppearing();
            AppNav.Page = this;
            UserSession.Connection.AttachChatHandler(OnLine);   // stays attached while pages open on top of this one
            ApplyLayout();

            await _list.OnShownAsync();
            if (_chat != null) await _chat.OnReturnedAsync();
        }

        // Stops the Android back button from going back to the login screen while logged in.
        // In a narrow window it closes the open chat instead.
        protected override bool OnBackButtonPressed()
        {
            if (_chat != null && Width < WideAt) CloseChat(clearSelection: true);
            return true;
        }

        // ---------- lines coming from the server ----------

        private void OnLine(string line)
        {
            Microsoft.Maui.ApplicationModel.MainThread.BeginInvokeOnMainThread(() =>
            {
                if (line.StartsWith("RMD|"))
                {
                    _ = ShowReminderAsync(line);
                    return;
                }
                _list.HandleLine(line);
                _chat?.HandleLine(line);
            });
        }

        // ---------- opening and closing chats ----------

        private void OnChatChosen(ChatSummary chat)
        {
            if (_chat != null && _chatId == chat.Id)
            {
                ApplyLayout();                       // already open (in a narrow window: bring it to the front)
                return;
            }

            CloseChat(clearSelection: false);

            _chatId = chat.Id;
            _chat = new ChatPage(chat.Id, chat.Title, chat.Type == "group", chat.OtherUser);
            _chat.Closed += OnChatClosed;
            _empty.IsVisible = false;
            _right.Children.Add(_chat);
            ApplyLayout();

            _ = _chat.StartAsync();
        }

        private void OnChatClosed()
        {
            CloseChat(clearSelection: true);
        }

        private void CloseChat(bool clearSelection)
        {
            if (_chat == null) return;

            ChatPage old = _chat;
            _chat = null;
            _chatId = -1;
            old.Closed -= OnChatClosed;
            old.Stop();
            _right.Children.Remove(old);
            _empty.IsVisible = true;

            if (clearSelection) _list.SetSelected(-1);
            ApplyLayout();
        }

        // ---------- log out ----------

        private async void OnLogout()
        {
            CloseChat(clearSelection: true);
            _list.Stop();
            LocalNet.StateChanged -= OnNetworkStateChanged;
            LocalNet.BackOnline -= OnBackOnline;
            LocalNet.MustLogInAgain -= OnMustLogInAgain;
            UserSession.Connection.DetachChatHandler();
            UserSession.Clear();                  // clears the session and closes the connection
            await Navigation.PopToRootAsync();    // back to the login page
        }

        // ---------- one panel or two ----------

        private void ApplyLayout()
        {
            if (Width <= 0) return;

            bool wide = Width >= WideAt;
            if (wide)
            {
                _root.ColumnDefinitions[0].Width = new GridLength(SidebarWidth);
                _root.ColumnDefinitions[1].Width = GridLength.Star;
                _list.IsVisible = true;
                _right.IsVisible = true;
                _chat?.SetShowBack(false);
            }
            else if (_chat == null)
            {
                // Narrow window, no chat open: only the list.
                _root.ColumnDefinitions[0].Width = GridLength.Star;
                _root.ColumnDefinitions[1].Width = new GridLength(0);
                _list.IsVisible = true;
                _right.IsVisible = false;
            }
            else
            {
                // Narrow window, chat open: only the chat, with a back arrow.
                _root.ColumnDefinitions[0].Width = new GridLength(0);
                _root.ColumnDefinitions[1].Width = GridLength.Star;
                _list.IsVisible = false;
                _right.IsVisible = true;
                _chat.SetShowBack(true);
            }
        }
    }
}
