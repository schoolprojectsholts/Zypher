using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using Color = Microsoft.Maui.Graphics.Color;
using Colors = Microsoft.Maui.Graphics.Colors;

namespace Zypher
{
    // One row in the list of chats.
    public class ChatSummary : global::System.ComponentModel.INotifyPropertyChanged
    {
        public event global::System.ComponentModel.PropertyChangedEventHandler PropertyChanged;

        public int Id { get; set; }
        public string Type { get; set; }     // "dm" or "group"
        public string Title { get; set; }
        public string Preview { get; set; }
        public string OtherUser { get; set; }   // the other person's username (direct chats only)

        private bool _selected;
        public bool Selected
        {
            get => _selected;
            set
            {
                if (_selected == value) return;
                _selected = value;
                PropertyChanged?.Invoke(this, new global::System.ComponentModel.PropertyChangedEventArgs(nameof(RowColor)));
            }
        }

        // The open chat is highlighted in the list.
        public Color RowColor => _selected ? Theme.Field : Colors.Transparent;

        public string Initial => string.IsNullOrEmpty(Title) ? "?" : Title.Substring(0, 1).ToUpperInvariant();
        public Color AvatarColor => Theme.AvatarTint(Id);   // each chat keeps its own soft tint

        public void RefreshColors()
        {
            PropertyChanged?.Invoke(this, new global::System.ComponentModel.PropertyChangedEventArgs(nameof(RowColor)));
            PropertyChanged?.Invoke(this, new global::System.ComponentModel.PropertyChangedEventArgs(nameof(AvatarColor)));
        }
    }

    public partial class ChatListPage : HostedView
    {
        private readonly ObservableCollection<ChatSummary> _chats = new();
        private readonly SemaphoreSlim _loadLock = new(1, 1);
        private bool _profileChecked;
        private bool _subscribed;
        private int _selectedId = -1;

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
            ChatsView.ItemsSource = _chats;

            Loaded += (s, e) => { Theme.Changed += OnThemeChanged; OnThemeChanged(); };
            Unloaded += (s, e) => Theme.Changed -= OnThemeChanged;
        }

        private void OnThemeChanged()
        {
            foreach (ChatSummary chat in _chats) chat.RefreshColors();
            PatternView?.Invalidate();
        }

        // Called by the HomePage every time it is shown (first login, and when pages close on top of it).
        public async Task OnShownAsync()
        {
            if (!_subscribed)
            {
                _subscribed = true;
                UserSession.Connection.Disconnected += OnConnectionLost;
            }
            await ShowMyAvatarAsync();
            await LoadChatsAsync();

            // First login with no profile yet: invite the user to create one (once per login).
            if (!_profileChecked)
            {
                _profileChecked = true;
                await CheckProfileAsync();
            }
        }

        public void Stop()
        {
            if (_subscribed)
            {
                _subscribed = false;
                UserSession.Connection.Disconnected -= OnConnectionLost;
            }
        }

        // Highlights the open chat in the list (-1 = none).
        public void SetSelected(int chatId)
        {
            _selectedId = chatId;
            foreach (ChatSummary chat in _chats) chat.Selected = chat.Id == chatId;
        }

        // Shows my own profile picture (or my first letter) in the top-left circle.
        private async Task ShowMyAvatarAsync()
        {
            try
            {
                ProfileInfo me = await ProfileCache.GetAsync(UserSession.Username);
                MyNameLabel.Text = string.IsNullOrEmpty(me.Display) ? UserSession.Username : me.Display;
                if (me.Avatar != null)
                {
                    byte[] bytes = me.Avatar;
                    MyPhoto.Source = ImageSource.FromStream(() => new System.IO.MemoryStream(bytes));
                    MyPhoto.IsVisible = true;
                    MyInitialLabel.IsVisible = false;
                }
                else
                {
                    MyPhoto.IsVisible = false;
                    MyInitialLabel.IsVisible = true;
                    string name = string.IsNullOrEmpty(me.Display) ? UserSession.Username : me.Display;
                    MyInitialLabel.Text = string.IsNullOrEmpty(name) ? "?" : name.Substring(0, 1).ToUpperInvariant();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        private async Task CheckProfileAsync()
        {
            try
            {
                string reply = await UserSession.Connection.RequestAsync("PROFILE|");
                if (reply == null || !reply.StartsWith("PROFILE|")) return;

                string[] f = reply.Substring(8).Split((char)9);
                bool hasName = f.Length > 1 && f[1].Length > 0;
                if (!hasName)
                    await Navigation.PushAsync(new ProfilePage(null, firstTime: true));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        private async void OnProfileClicked(object sender, EventArgs e)
        {
            await Navigation.PushAsync(new ProfilePage());
        }

        // A new message or a new chat arrived: refresh the list (last message, order).
        // (The HomePage passes every line from the server here, on the main thread.)
        public void HandleLine(string line)
        {
            if (LocalNet.Offline) return;   // the list comes from the server; it is refreshed when the server is back
            if (line.StartsWith("MSG|") || line.StartsWith("IMG|") || line.StartsWith("GIF|") || line.StartsWith("NEW|") ||
                line.StartsWith("DEL|") || line.StartsWith("GONE|") || line.StartsWith("KEYS|") ||
                line.StartsWith("ONCE|") || line.StartsWith("POLL|"))
                _ = LoadChatsAsync();
        }

        // Called by the HomePage when the server is back after being offline.
        public Task RefreshAsync() => LoadChatsAsync();

        // The chat with this id from the list (null if it isn't there).
        public ChatSummary Find(int chatId) => _chats.FirstOrDefault(c => c.Id == chatId);

        private void OnConnectionLost()
        {
            // The HomePage shows a bar at the top while the server is offline (local network mode).
            if (UserSession.SessionToken != null) return;
            MainThread.BeginInvokeOnMainThread(() =>
            {
                EmptyLabel.Text = "Connection to the server was lost. Log out and log in again.";
                EmptyLabel.IsVisible = true;
            });
        }

        private async Task LoadChatsAsync()
        {
            await _loadLock.WaitAsync();
            try
            {
                string reply = await UserSession.Connection.RequestAsync("CHATS");
                if (reply == null || !reply.StartsWith("CHATS|")) return;

                string body = reply.Substring(6);
                _chats.Clear();
                if (body.Length > 0)
                {
                    foreach (string row in body.Split((char)10))
                    {
                        string[] f = row.Split((char)9);
                        if (f.Length < 4 || !int.TryParse(f[0], out int id)) continue;
                        // The server can't read messages, so the preview is unlocked here on the device.
                        string preview = f[3];
                        if (f.Length > 7 && f[6].Length > 0)
                            preview = await BuildPreviewAsync(id, f[1], f[5], f[6], f[7]);

                        _chats.Add(new ChatSummary
                        {
                            Id = id,
                            Type = f[1],
                            Title = f[2],
                            Preview = preview,
                            Selected = id == _selectedId,
                            OtherUser = f.Length > 4 && f[4].Length > 0 ? f[4] : null
                        });
                    }
                }

                EmptyLabel.Text = "No chats yet. Press NEW CHAT to message someone by username, or NEW GROUP to start a group.";
                EmptyLabel.IsVisible = _chats.Count == 0;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
            finally
            {
                _loadLock.Release();
            }
        }

        // Builds the grey line under a chat's name: "You: hello", "Photo", "GIF", ...
        private async Task<string> BuildPreviewAsync(int chatId, string type, string sender, string kind, string content)
        {
            string what;
            if (kind == "image") what = "Photo";
            else if (kind == "gif") what = "GIF";
            else if (kind == "once") what = "View-once photo";
            else if (kind == "poll") what = "Poll";
            else if (content.Length == 0) what = "Message";
            else if (ChatCrypto.IsEncrypted(content))
            {
                await ChatCrypto.GetChatKeyAsync(chatId, create: false);
                string plain = ChatCrypto.DecryptText(chatId, content);
                what = plain == null ? "🔒 Encrypted message" : OneLine(plain, 60);
            }
            else what = content;     // an old message from before encryption

            if (string.Equals(sender, UserSession.Username, StringComparison.OrdinalIgnoreCase)) return "You: " + what;
            return type == "group" ? sender + ": " + what : what;
        }

        private static string OneLine(string s, int max)
        {
            s = s.Replace((char)13, ' ').Replace((char)10, ' ').Replace((char)9, ' ');
            return s.Length > max ? s.Substring(0, max) + "..." : s;
        }

        // ---------- open a chat ----------

        private void OnRowTapped(object sender, EventArgs e)
        {
            if ((sender as BindableObject)?.BindingContext is not ChatSummary chat) return;
            SetSelected(chat.Id);
            ChatChosen?.Invoke(chat);
        }

        // Each row gets a right-click menu.
        private void OnRowContextChanged(object sender, EventArgs e)
        {
            if (sender is not Grid row) return;

            if (row.BindingContext is ChatSummary chat)
            {
                var menu = new MenuFlyout();
                var delete = new MenuFlyoutItem
                {
                    Text = chat.Type == "group" ? "Delete group (leave it)" : "Delete chat (for everyone)"
                };
                delete.Clicked += async (s, ev) => await DeleteChatAsync(chat);
                menu.Add(delete);
                FlyoutBase.SetContextFlyout(row, menu);
            }
            else
            {
                FlyoutBase.SetContextFlyout(row, null);
            }
        }

        private async Task DeleteChatAsync(ChatSummary chat)
        {
            bool isGroup = chat.Type == "group";
            if (isGroup)
            {
                bool sure = await DisplayAlert("Delete group",
                    "If you delete this group you will be removed from it. It is only deleted for you; the other members keep the group.",
                    "Delete", "Cancel");
                if (!sure) return;
            }

            try
            {
                string reply = await UserSession.Connection.RequestAsync(
                    isGroup ? $"LEAVEGROUP|{chat.Id}" : $"DELCHAT|{chat.Id}");
                if (reply == "OK")
                {
                    ChatDeleted?.Invoke(chat.Id);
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

        // ---------- new chat / new group panel ----------

        private void OnNewChatClicked(object sender, EventArgs e) => TogglePanel(group: false);
        private void OnNewGroupClicked(object sender, EventArgs e) => TogglePanel(group: true);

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
            if (group) GroupNameEntry.Focus(); else DmEntry.Focus();
        }

        private void ShowPanelError(string message)
        {
            PanelErrorLabel.Text = message;
            PanelErrorLabel.IsVisible = true;
        }

        private async void OnStartDmClicked(object sender, EventArgs e)
        {
            PanelErrorLabel.IsVisible = false;
            string username = DmEntry.Text?.Trim() ?? "";
            if (username.Length == 0)
            {
                ShowPanelError("Enter the username of the person you want to message.");
                return;
            }

            StartDmButton.IsEnabled = false;
            try
            {
                string reply = await UserSession.Connection.RequestAsync($"DM|{username}");
                if (reply != null && reply.StartsWith("OK|") && int.TryParse(reply.Substring(3), out int id))
                {
                    DmEntry.Text = string.Empty;
                    NewPanel.IsVisible = false;
                    await OpenCreatedChatAsync(id, username, isGroup: false);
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
            string name = GroupNameEntry.Text?.Trim() ?? "";
            string members = GroupMembersEntry.Text?.Trim() ?? "";

            if (name.Length == 0 || name.Contains('|'))
            {
                ShowPanelError("Enter a group name (up to 30 characters, no | symbol).");
                return;
            }
            if (members.Length == 0)
            {
                ShowPanelError("Add at least one member (usernames separated by commas).");
                return;
            }

            CreateGroupButton.IsEnabled = false;
            try
            {
                string reply = await UserSession.Connection.RequestAsync($"GROUP|{name}|{members}");
                if (reply != null && reply.StartsWith("OK|") && int.TryParse(reply.Substring(3), out int id))
                {
                    GroupNameEntry.Text = string.Empty;
                    GroupMembersEntry.Text = string.Empty;
                    NewPanel.IsVisible = false;
                    await OpenCreatedChatAsync(id, name, isGroup: true);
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

        // Refreshes the list, then opens the chat that was just created (or reopened).
        private async Task OpenCreatedChatAsync(int id, string fallbackTitle, bool isGroup)
        {
            await LoadChatsAsync();
            ChatSummary created = _chats.FirstOrDefault(c => c.Id == id) ?? new ChatSummary
            {
                Id = id,
                Type = isGroup ? "group" : "dm",
                Title = fallbackTitle,
                OtherUser = isGroup ? null : fallbackTitle
            };
            SetSelected(id);
            ChatChosen?.Invoke(created);
        }

        private void OnLogoutClicked(object sender, EventArgs e)
        {
            LogoutRequested?.Invoke();
        }
    }
}
