using System;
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
    //     |---------------------|        messages, photos, games, ink      |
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
            Content = _root;

            SizeChanged += (s, e) => ApplyLayout();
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
