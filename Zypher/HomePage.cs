using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;

namespace Zypher
{
    // The main screen after logging in, in two panels:
    //
    //     +---------------------+------------------------------------------+
    //     |  your profile       |                                          |
    //     |  new chat / group   |        the open chat (right side):       |
    //     |---------------------|        messages, photos, polls           |
    //     |  your chats         |                                          |
    //     +---------------------+------------------------------------------+
    //
    // The left panel is the ChatListPage, the right panel is a ChatPage (a new one for each chat you open).
    // In a narrow window (a phone) only one panel is shown at a time: the list, or the open chat with a back arrow.
    //
    // This page is also the ONLY one that listens to the lines the server sends by itself,
    // and it hands each line to both panels.
    public class HomePage : ContentPage
    {
        private const double WideAt = 760;          // the window width from which both panels are shown
        private const double SidebarWidth = 340;

        private Grid root = new Grid();
        private ChatListPage list;
        private Grid right = new Grid();
        private View empty;
        private ChatPage chat;                      // the chat that is open on the right (null = none)
        private int chatId = -1;

        // A thin bar at the top that appears while the server is offline (local network mode).
        private Border banner = new Border();
        private Label bannerText = new Label();
        private int bannerVersion;   // goes up every time the bar shows something new (so an old timer won't hide a new text)

        public HomePage()
        {
            // SetDynamicResource: these follow the theme by themselves when it changes.
            this.SetDynamicResource(BackgroundColorProperty, "Bg");
            right.SetDynamicResource(BackgroundColorProperty, "Bg");
            NavigationPage.SetHasNavigationBar(this, false);
            NavigationPage.SetHasBackButton(this, false);
            AppNav.Page = this;

            root.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(SidebarWidth)));
            root.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

            list = new ChatListPage();
            list.ChatChosen += OnChatChosen;
            list.LogoutRequested += OnLogout;
            list.ChatDeleted += OnChatDeleted;

            empty = BuildEmptyState();

            // A thin line between the two panels.
            BoxView divider = new BoxView();
            divider.WidthRequest = 1;
            divider.HorizontalOptions = LayoutOptions.Start;
            divider.SetDynamicResource(BoxView.ColorProperty, "Line");
            right.Children.Add(divider);
            right.Children.Add(empty);

            root.Add(list, 0, 0);
            root.Add(right, 1, 0);

            // The offline bar.
            banner.IsVisible = false;
            banner.StrokeThickness = 0;
            banner.Padding = new Thickness(14, 8);
            banner.SetDynamicResource(VisualElement.BackgroundColorProperty, "Accent");
            bannerText.FontSize = 13;
            bannerText.HorizontalTextAlignment = TextAlignment.Center;
            bannerText.SetDynamicResource(Label.TextColorProperty, "OnAccent");
            banner.Content = bannerText;
            TapGestureRecognizer bannerTap = new TapGestureRecognizer();
            bannerTap.Tapped += OnBannerTapped;
            banner.GestureRecognizers.Add(bannerTap);

            Grid page = new Grid();
            page.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            page.RowDefinitions.Add(new RowDefinition(GridLength.Star));
            page.Add(banner, 0, 0);
            page.Add(root, 0, 1);
            Content = page;

            SizeChanged += OnSizeChanged;

            LocalNet.StateChanged += OnNetworkStateChanged;
            LocalNet.BackOnline += OnBackOnline;
            LocalNet.MustLogInAgain += OnMustLogInAgain;
            UserSession.Connection.Kicked += OnKicked;
        }

        private void OnSizeChanged(object sender, EventArgs e)
        {
            ApplyLayout();
        }

        private void OnChatDeleted(int id)
        {
            if (chatId == id)
                CloseChat(true);
        }

        // =================== SERVER OFFLINE / BACK ONLINE ===================
        // LocalNet raises these events on a background thread. Screens may only be changed on the
        // "main thread", so each event asks MainThread to run the real work there.

        private void OnNetworkStateChanged()
        {
            MainThread.BeginInvokeOnMainThread(ShowOfflineBanner);
        }

        private void ShowOfflineBanner()
        {
            if (!LocalNet.Offline)
                return;   // "back online" is shown by OnBackOnline

            int n = LocalNet.NearbyCount;
            string people;
            if (n == 0)
                people = "looking for people nearby...";
            else if (n == 1)
                people = "1 person nearby";
            else
                people = n + " people nearby";

            bannerVersion++;
            bannerText.Text = "Server offline  ·  chatting over this Wi-Fi  ·  " + people + "  ·  tap here to connect by IP";
            banner.IsVisible = true;
        }

        private async void OnBannerTapped(object sender, TappedEventArgs e)
        {
            await OnBannerTappedAsync();
        }

        // Tapping the offline bar: this computer's address, who is connected, and "Connect by IP".
        private async Task OnBannerTappedAsync()
        {
            if (!LocalNet.Offline)
                return;

            List<SheetItem> items = new List<SheetItem>();
            items.Add(new SheetItem("Connect by IP...", SheetIcon.Wifi, false, "This computer: " + LocalNet.MyAddressText));
            foreach (string name in LocalNet.NearbyNames())
                items.Add(new SheetItem(name, SheetIcon.Person, false, "Connected"));

            int pick = await Sheet.ShowAsync("Local network mode", items);
            if (pick != 0)
                return;

            string typed = await Sheet.AskAsync("Connect by IP",
                "Type the address shown on the other computer (tap the bar at the top there to see it).",
                "Connect", "192.168.1.23", 30);
            if (string.IsNullOrWhiteSpace(typed))
                return;

            bannerVersion++;
            int version = bannerVersion;
            bannerText.Text = "Connecting to " + typed.Trim() + "...";
            string result = await LocalNet.ConnectByIpAsync(typed);

            if (version != bannerVersion)
                return;   // something newer is on the bar already
            bannerText.Text = result;
            await Task.Delay(5000);
            if (version == bannerVersion)
                ShowOfflineBanner();
        }

        private void OnBackOnline()
        {
            MainThread.BeginInvokeOnMainThread(ShowBackOnline);
        }

        private async void ShowBackOnline()
        {
            bannerVersion++;
            int version = bannerVersion;
            bannerText.Text = "Back online  ·  messages sent while offline were saved on the server";
            banner.IsVisible = true;

            await list.RefreshAsync();
            if (chat != null)
                await chat.ReloadAsync();

            await Task.Delay(4000);
            if (version == bannerVersion)
                banner.IsVisible = false;
        }

        private void OnMustLogInAgain()
        {
            MainThread.BeginInvokeOnMainThread(ShowLogInAgain);
        }

        private void ShowLogInAgain()
        {
            bannerVersion++;
            bannerText.Text = "The server is back, but it needs you to log in again (log out, then log in).";
            banner.IsVisible = true;
        }

        // The same user logged in on another device, so the server closed this connection.
        private void OnKicked()
        {
            MainThread.BeginInvokeOnMainThread(ShowKicked);
        }

        private async void ShowKicked()
        {
            await DisplayAlert("Logged out", "You logged in on another device, so you were logged out here.", "OK");
            OnLogout();
        }

        // =================== REMINDERS ===================

        // RMD|chat|id|createdBy|ENC2:...   A reminder is due: unlock its text with the chat key and show it.
        private async Task ShowReminderAsync(string line)
        {
            string[] f = line.Split('|', 5);
            int conv;
            if (f.Length < 5 || !int.TryParse(f[1], out conv))
                return;

            string text = null;
            try
            {
                await ChatCrypto.GetChatKeyAsync(conv, false);   // the chat may not have been opened yet
                text = ChatCrypto.DecryptText(conv, f[3], f[4]);   // f[3] = who wrote the reminder
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
            if (text == null)
                text = "(open the chat to read it)";

            ChatSummary found = list.Find(conv);
            if (found == null)
            {
                await DisplayAlert("⏰ Reminder", text, "OK");
                return;
            }

            bool open = await DisplayAlert("⏰ Reminder", "From \"" + found.Title + "\":\n\n" + text, "Open chat", "Later");
            if (open)
            {
                list.SetSelected(found.Id);
                OnChatChosen(found);
            }
        }

        // What the right panel shows while no chat is open.
        private static View BuildEmptyState()
        {
            Label name = new Label();
            name.Text = "zypher";
            name.FontSize = 34;
            name.FontAttributes = FontAttributes.Bold;
            name.HorizontalOptions = LayoutOptions.Center;
            name.SetDynamicResource(Label.TextColorProperty, "Text");

            Label hint = new Label();
            hint.Text = "Pick a chat on the left, or start a new one.";
            hint.FontSize = 14;
            hint.HorizontalOptions = LayoutOptions.Center;
            hint.HorizontalTextAlignment = TextAlignment.Center;
            hint.SetDynamicResource(Label.TextColorProperty, "Faint");

            VerticalStackLayout stack = new VerticalStackLayout();
            stack.Spacing = 8;
            stack.HorizontalOptions = LayoutOptions.Center;
            stack.VerticalOptions = LayoutOptions.Center;
            stack.Children.Add(name);
            stack.Children.Add(hint);
            return stack;
        }

        // =================== SHOWING THE PAGE ===================

        protected override async void OnAppearing()
        {
            base.OnAppearing();
            AppNav.Page = this;
            UserSession.Connection.AttachChatHandler(OnLine);   // stays attached while pages open on top of this one
            ApplyLayout();

            await list.OnShownAsync();
            if (chat != null)
                await chat.OnReturnedAsync();
        }

        // Stops the Android back button from going back to the login screen while logged in.
        // In a narrow window it closes the open chat instead.
        protected override bool OnBackButtonPressed()
        {
            if (chat != null && Width < WideAt)
                CloseChat(true);
            return true;
        }

        // =================== LINES FROM THE SERVER ===================

        // Called (on a background thread) for every chat line. The work is done on the main thread.
        private void OnLine(string line)
        {
            MainThread.BeginInvokeOnMainThread(() => HandleLine(line));
        }

        private void HandleLine(string line)
        {
            if (line.StartsWith("RMD|"))
            {
                Task reminder = ShowReminderAsync(line);
                return;
            }
            list.HandleLine(line);
            if (chat != null)
                chat.HandleLine(line);
        }

        // =================== OPENING AND CLOSING CHATS ===================

        private void OnChatChosen(ChatSummary chosen)
        {
            if (chat != null && chatId == chosen.Id)
            {
                ApplyLayout();   // already open (in a narrow window: bring it to the front)
                return;
            }

            CloseChat(false);

            chatId = chosen.Id;
            chat = new ChatPage(chosen.Id, chosen.Title, chosen.Type == "group", chosen.OtherUser);
            chat.Closed += OnChatClosed;
            empty.IsVisible = false;
            right.Children.Add(chat);
            ApplyLayout();

            Task start = chat.StartAsync();
        }

        private void OnChatClosed()
        {
            CloseChat(true);
        }

        private void CloseChat(bool clearSelection)
        {
            if (chat == null)
                return;

            ChatPage old = chat;
            chat = null;
            chatId = -1;
            old.Closed -= OnChatClosed;
            old.Stop();
            right.Children.Remove(old);
            empty.IsVisible = true;

            if (clearSelection)
                list.SetSelected(-1);
            ApplyLayout();
        }

        // =================== LOG OUT ===================

        private async void OnLogout()
        {
            CloseChat(true);
            list.Stop();
            LocalNet.StateChanged -= OnNetworkStateChanged;
            LocalNet.BackOnline -= OnBackOnline;
            LocalNet.MustLogInAgain -= OnMustLogInAgain;
            UserSession.Connection.Kicked -= OnKicked;
            UserSession.Connection.DetachChatHandler();
            await UserSession.LogoutAsync();      // deletes the token on the server, forgets the user, closes the connection
            await Navigation.PopToRootAsync();    // back to the login page
        }

        // =================== ONE PANEL OR TWO ===================

        private void ApplyLayout()
        {
            if (Width <= 0)
                return;

            bool wide = Width >= WideAt;
            if (wide)
            {
                // Wide window: both panels.
                root.ColumnDefinitions[0].Width = new GridLength(SidebarWidth);
                root.ColumnDefinitions[1].Width = GridLength.Star;
                list.IsVisible = true;
                right.IsVisible = true;
                if (chat != null)
                    chat.SetShowBack(false);
            }
            else if (chat == null)
            {
                // Narrow window, no chat open: only the list.
                root.ColumnDefinitions[0].Width = GridLength.Star;
                root.ColumnDefinitions[1].Width = new GridLength(0);
                list.IsVisible = true;
                right.IsVisible = false;
            }
            else
            {
                // Narrow window, a chat is open: only the chat, with a back arrow.
                root.ColumnDefinitions[0].Width = new GridLength(0);
                root.ColumnDefinitions[1].Width = GridLength.Star;
                list.IsVisible = false;
                right.IsVisible = true;
                chat.SetShowBack(true);
            }
        }
    }
}
