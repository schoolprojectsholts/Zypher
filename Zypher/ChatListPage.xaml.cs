using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Maui;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using Color = Microsoft.Maui.Graphics.Color;
using Colors = Microsoft.Maui.Graphics.Colors;

namespace Zypher
{
    // One row in the list of chats.
    // INotifyPropertyChanged = the row can tell the screen "my color changed, draw me again".
    public class ChatSummary : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        public int Id { get; set; }
        public string Type { get; set; }        // "dm" or "group"
        public string Title { get; set; }
        public string Preview { get; set; }     // the grey line under the name
        public string OtherUser { get; set; }   // the other person's username (direct chats only)

        private bool selected;
        public bool Selected
        {
            get { return selected; }
            set
            {
                if (selected == value)
                    return;
                selected = value;
                Changed("RowColor");
            }
        }

        // The open chat is highlighted in the list.
        public Color RowColor
        {
            get
            {
                if (selected)
                    return Theme.Field;
                return Colors.Transparent;
            }
        }

        public string Initial
        {
            get
            {
                if (string.IsNullOrEmpty(Title))
                    return "?";
                return Title.Substring(0, 1).ToUpperInvariant();
            }
        }

        // Each chat keeps its own soft color for its round picture.
        public Color AvatarColor
        {
            get { return Theme.AvatarTint(Id); }
        }

        public void RefreshColors()
        {
            Changed("RowColor");
            Changed("AvatarColor");
        }

        private void Changed(string property)
        {
            if (PropertyChanged != null)
                PropertyChanged(this, new PropertyChangedEventArgs(property));
        }
    }

    // The left panel of the HomePage: my profile, "new chat / new group", and the list of chats.
    public partial class ChatListPage : HostedView
    {
        private ObservableCollection<ChatSummary> chats = new ObservableCollection<ChatSummary>();

        // Only one "load the list" at a time (lock can't be used around await, a SemaphoreSlim can).
        private SemaphoreSlim loadLock = new SemaphoreSlim(1, 1);

        private bool profileChecked;
        private bool subscribed;
        private int selectedId = -1;

        // The user tapped a chat in the list (the HomePage opens it on the right).
        public event Action<ChatSummary> ChatChosen;
        // The user pressed "Log out".
        public event Action LogoutRequested;
        // A chat was deleted from the list (the HomePage closes it if it is open).
        public event Action<int> ChatDeleted;

        public ChatListPage()
        {
            InitializeComponent();
            PatternDrawable.AddBehind(ChatsView);
            UserLabel.Text = "@" + UserSession.Username;
            MyNameLabel.Text = UserSession.Username;
            ChatsView.ItemsSource = chats;   // the list on screen shows whatever is in 'chats'

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private void OnLoaded(object sender, EventArgs e)
        {
            Theme.Changed += OnThemeChanged;
            OnThemeChanged();
        }

        private void OnUnloaded(object sender, EventArgs e)
        {
            Theme.Changed -= OnThemeChanged;
        }

        private void OnThemeChanged()
        {
            foreach (ChatSummary chat in chats)
                chat.RefreshColors();
            if (PatternView != null)
                PatternView.Invalidate();
        }

        // Called by the HomePage every time it is shown (first login, and when pages close on top of it).
        public async Task OnShownAsync()
        {
            if (!subscribed)
            {
                subscribed = true;
                UserSession.Connection.Disconnected += OnConnectionLost;
            }
            await ShowMyAvatarAsync();
            await LoadChatsAsync();

            // The first login with no profile yet: invite the user to make one (once per login).
            if (!profileChecked)
            {
                profileChecked = true;
                await CheckProfileAsync();
            }
        }

        public void Stop()
        {
            if (subscribed)
            {
                subscribed = false;
                UserSession.Connection.Disconnected -= OnConnectionLost;
            }
        }

        // Highlights the open chat in the list (-1 = none).
        public void SetSelected(int chatId)
        {
            selectedId = chatId;
            foreach (ChatSummary chat in chats)
                chat.Selected = chat.Id == chatId;
        }

        // Shows my own profile picture (or my first letter) in the circle at the top.
        private async Task ShowMyAvatarAsync()
        {
            try
            {
                ProfileInfo me = await ProfileCache.GetAsync(UserSession.Username);
                string name = me.Display;
                if (string.IsNullOrEmpty(name))
                    name = UserSession.Username;
                MyNameLabel.Text = name;

                if (me.Avatar != null)
                {
                    MyPhoto.Source = ChatItem.PictureFromBytes(me.Avatar);
                    MyPhoto.IsVisible = true;
                    MyInitialLabel.IsVisible = false;
                }
                else
                {
                    MyPhoto.IsVisible = false;
                    MyInitialLabel.IsVisible = true;
                    if (string.IsNullOrEmpty(name))
                        MyInitialLabel.Text = "?";
                    else
                        MyInitialLabel.Text = name.Substring(0, 1).ToUpperInvariant();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // If I have no display name yet, open the profile page.
        private async Task CheckProfileAsync()
        {
            try
            {
                string reply = await UserSession.Connection.RequestAsync("PROFILE|");
                if (reply == null || !reply.StartsWith("PROFILE|"))
                    return;

                string[] f = reply.Substring(8).Split('\t');
                bool hasName = f.Length > 1 && f[1].Length > 0;
                if (!hasName)
                    await Navigation.PushAsync(new ProfilePage(null, true));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        private async void OnProfileClicked(object sender, EventArgs e)
        {
            await Navigation.PushAsync(new ProfilePage(null, false));
        }

        // The lines after which the list must be loaded again (new message, new chat, deleted...).
        private static string[] RefreshLines = { "MSG|", "IMG|", "GIF|", "NEW|", "DEL|", "GONE|", "KEYS|", "ONCE|", "POLL|" };

        // The HomePage passes every line from the server here (on the main thread).
        public void HandleLine(string line)
        {
            if (LocalNet.Offline)
                return;   // the list comes from the server; it is loaded again when the server is back

            foreach (string start in RefreshLines)
            {
                if (line.StartsWith(start))
                {
                    Task load = LoadChatsAsync();
                    return;
                }
            }
        }

        // Called by the HomePage when the server is back after being offline.
        public Task RefreshAsync()
        {
            return LoadChatsAsync();
        }

        // The chat with this id from the list (null if it isn't there).
        public ChatSummary Find(int chatId)
        {
            foreach (ChatSummary chat in chats)
            {
                if (chat.Id == chatId)
                    return chat;
            }
            return null;
        }

        private void OnConnectionLost()
        {
            // With a session token the app reconnects by itself (the HomePage shows a bar meanwhile).
            if (UserSession.SessionToken != null)
                return;
            MainThread.BeginInvokeOnMainThread(ShowConnectionLost);
        }

        private void ShowConnectionLost()
        {
            EmptyLabel.Text = "Connection to the server was lost. Log out and log in again.";
            EmptyLabel.IsVisible = true;
        }

        // CHATS -> one line per chat:  id, type, title, preview, other person, last sender, last kind, last text
        private async Task LoadChatsAsync()
        {
            await loadLock.WaitAsync();
            try
            {
                string reply = await UserSession.Connection.RequestAsync("CHATS");
                if (reply == null || !reply.StartsWith("CHATS|"))
                    return;

                string body = reply.Substring(6);
                chats.Clear();
                if (body.Length > 0)
                {
                    string[] rows = body.Split('\n');
                    foreach (string row in rows)
                    {
                        string[] f = row.Split('\t');
                        int id;
                        if (f.Length < 4 || !int.TryParse(f[0], out id))
                            continue;

                        // The server can't read the messages, so the preview is unlocked here on the device.
                        string preview = f[3];
                        if (f.Length > 7 && f[6].Length > 0)
                            preview = await BuildPreviewAsync(id, f[1], f[5], f[6], f[7]);

                        ChatSummary chat = new ChatSummary();
                        chat.Id = id;
                        chat.Type = f[1];
                        chat.Title = f[2];
                        chat.Preview = preview;
                        chat.Selected = id == selectedId;
                        if (f.Length > 4 && f[4].Length > 0)
                            chat.OtherUser = f[4];
                        chats.Add(chat);
                    }
                }

                EmptyLabel.Text = "No chats yet. Press NEW CHAT to message someone by username, or NEW GROUP to start a group.";
                EmptyLabel.IsVisible = chats.Count == 0;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
            finally
            {
                loadLock.Release();
            }
        }

        // Builds the grey line under a chat's name: "You: hello", "Photo", "GIF", ...
        private async Task<string> BuildPreviewAsync(int chatId, string type, string sender, string kind, string content)
        {
            string what;
            if (kind == "image")
                what = "Photo";
            else if (kind == "gif")
                what = "GIF";
            else if (kind == "once")
                what = "View-once photo";
            else if (kind == "poll")
                what = "Poll";
            else if (content.Length == 0)
                what = "Message";
            else if (ChatCrypto.IsEncrypted(content))
            {
                await ChatCrypto.GetChatKeyAsync(chatId, false);
                string plain = ChatCrypto.DecryptText(chatId, sender, content);
                if (plain == null)
                    what = "🔒 Encrypted message";
                else
                    what = OneLine(plain, 60);
            }
            else
                what = "⚠ Unverified message";   // not ENC2: never shown as real text

            if (string.Equals(sender, UserSession.Username, StringComparison.OrdinalIgnoreCase))
                return "You: " + what;
            if (type == "group")
                return sender + ": " + what;
            return what;
        }

        private static string OneLine(string s, int max)
        {
            s = s.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
            if (s.Length > max)
                return s.Substring(0, max) + "...";
            return s;
        }

        // =================== OPEN OR DELETE A CHAT ===================

        private void OnRowTapped(object sender, EventArgs e)
        {
            BindableObject row = (BindableObject)sender;
            ChatSummary chat = row.BindingContext as ChatSummary;
            if (chat == null)
                return;

            SetSelected(chat.Id);
            if (ChatChosen != null)
                ChatChosen(chat);
        }

        // Each row gets a right-click menu with "Delete".
        private void OnRowContextChanged(object sender, EventArgs e)
        {
            Grid row = sender as Grid;
            if (row == null)
                return;

            ChatSummary chat = row.BindingContext as ChatSummary;
            if (chat == null)
            {
                FlyoutBase.SetContextFlyout(row, null);
                return;
            }

            MenuFlyoutItem delete = new MenuFlyoutItem();
            if (chat.Type == "group")
                delete.Text = "Delete group (leave it)";
            else
                delete.Text = "Delete chat (for everyone)";
            delete.BindingContext = chat;   // so the click knows which chat
            delete.Clicked += OnDeleteMenuClicked;

            MenuFlyout menu = new MenuFlyout();
            menu.Add(delete);
            FlyoutBase.SetContextFlyout(row, menu);
        }

        private async void OnDeleteMenuClicked(object sender, EventArgs e)
        {
            MenuFlyoutItem item = (MenuFlyoutItem)sender;
            ChatSummary chat = item.BindingContext as ChatSummary;
            if (chat != null)
                await DeleteChatAsync(chat);
        }

        private async Task DeleteChatAsync(ChatSummary chat)
        {
            bool isGroup = chat.Type == "group";
            if (isGroup)
            {
                bool sure = await DisplayAlert("Delete group",
                    "If you delete this group you will be removed from it. It is only deleted for you; the other members keep the group.",
                    "Delete", "Cancel");
                if (!sure)
                    return;
            }

            try
            {
                string command;
                if (isGroup)
                    command = "LEAVEGROUP|" + chat.Id;
                else
                    command = "DELCHAT|" + chat.Id;

                string reply = await UserSession.Connection.RequestAsync(command);
                if (reply == "OK")
                {
                    if (ChatDeleted != null)
                        ChatDeleted(chat.Id);
                    await LoadChatsAsync();
                }
                else
                {
                    await DisplayAlert("Could not delete", ChatClient.ErrorText(reply), "OK");
                }
            }
            catch (Exception ex)
            {
                await DisplayAlert("Could not delete", "Could not reach the server.", "OK");
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // =================== NEW CHAT / NEW GROUP ===================

        private void OnNewChatClicked(object sender, EventArgs e)
        {
            TogglePanel(false);
        }

        private void OnNewGroupClicked(object sender, EventArgs e)
        {
            TogglePanel(true);
        }

        // Opens the "new chat" or "new group" panel (pressing the same button again closes it).
        private void TogglePanel(bool group)
        {
            bool sameModeOpen = NewPanel.IsVisible && GroupPanel.IsVisible == group;
            PanelErrorLabel.IsVisible = false;
            if (sameModeOpen)
            {
                NewPanel.IsVisible = false;
                return;
            }

            DmPanel.IsVisible = !group;
            GroupPanel.IsVisible = group;
            NewPanel.IsVisible = true;
            if (group)
                GroupNameEntry.Focus();
            else
                DmEntry.Focus();
        }

        private void ShowPanelError(string message)
        {
            PanelErrorLabel.Text = message;
            PanelErrorLabel.IsVisible = true;
        }

        // The number after "OK|" in an answer like "OK|12", or -1.
        private static int IdFromReply(string reply)
        {
            int id;
            if (reply != null && reply.StartsWith("OK|") && int.TryParse(reply.Substring(3), out id))
                return id;
            return -1;
        }

        private async void OnStartDmClicked(object sender, EventArgs e)
        {
            PanelErrorLabel.IsVisible = false;
            string username = Input.TextOf(DmEntry);
            if (username.Length == 0)
            {
                ShowPanelError("Enter the username of the person you want to message.");
                return;
            }
            // The same rule as on the server: 3-20 letters, digits or _. So no '|' can get into the command.
            if (!Input.IsValidUsername(username))
            {
                ShowPanelError("A username has 3-20 English letters, digits or _.");
                return;
            }

            StartDmButton.IsEnabled = false;
            try
            {
                string reply = await UserSession.Connection.RequestAsync("DM|" + username);
                int id = IdFromReply(reply);
                if (id != -1)
                {
                    DmEntry.Text = "";
                    NewPanel.IsVisible = false;
                    await OpenCreatedChatAsync(id, username, false);
                }
                else
                {
                    ShowPanelError(ChatClient.ErrorText(reply));
                }
            }
            catch (Exception ex)
            {
                ShowPanelError("Could not reach the server.");
                System.Diagnostics.Debug.WriteLine(ex);
            }
            finally
            {
                StartDmButton.IsEnabled = true;
            }
        }

        private async void OnCreateGroupClicked(object sender, EventArgs e)
        {
            PanelErrorLabel.IsVisible = false;
            string name = Input.TextOf(GroupNameEntry);
            string members = Input.TextOf(GroupMembersEntry);

            if (name.Length == 0 || name.Contains("|"))
            {
                ShowPanelError("Enter a group name (up to 30 characters, no | symbol).");
                return;
            }
            if (members.Length == 0)
            {
                ShowPanelError("Add at least one member (usernames separated by commas).");
                return;
            }
            // Every name must be a real username format. A '|' would break the GROUP|name|members command.
            foreach (string member in members.Split(new char[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!Input.IsValidUsername(member))
                {
                    ShowPanelError("\"" + member + "\" is not a valid username (3-20 letters, digits or _).");
                    return;
                }
            }

            CreateGroupButton.IsEnabled = false;
            try
            {
                string reply = await UserSession.Connection.RequestAsync("GROUP|" + name + "|" + members);
                int id = IdFromReply(reply);
                if (id != -1)
                {
                    GroupNameEntry.Text = "";
                    GroupMembersEntry.Text = "";
                    NewPanel.IsVisible = false;
                    await OpenCreatedChatAsync(id, name, true);
                }
                else
                {
                    ShowPanelError(ChatClient.ErrorText(reply));
                }
            }
            catch (Exception ex)
            {
                ShowPanelError("Could not reach the server.");
                System.Diagnostics.Debug.WriteLine(ex);
            }
            finally
            {
                CreateGroupButton.IsEnabled = true;
            }
        }

        // Loads the list again, then opens the chat that was just created (or reopened).
        private async Task OpenCreatedChatAsync(int id, string fallbackTitle, bool isGroup)
        {
            await LoadChatsAsync();

            ChatSummary created = Find(id);
            if (created == null)
            {
                created = new ChatSummary();
                created.Id = id;
                created.Title = fallbackTitle;
                if (isGroup)
                {
                    created.Type = "group";
                }
                else
                {
                    created.Type = "dm";
                    created.OtherUser = fallbackTitle;
                }
            }

            SetSelected(id);
            if (ChatChosen != null)
                ChatChosen(created);
        }

        private void OnLogoutClicked(object sender, EventArgs e)
        {
            if (LogoutRequested != null)
                LogoutRequested();
        }
    }
}
