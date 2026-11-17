using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using Color = Microsoft.Maui.Graphics.Color;
using Colors = Microsoft.Maui.Graphics.Colors;
using Microsoft.Maui.Storage;
using SkiaSharp;

namespace Zypher
{
    // A tiny profile picture shown under a message: "this person has read it".
    public class SeenAvatar
    {
        public string Initial { get; set; }
        public ImageSource Picture { get; set; }
        public bool HasPicture => Picture != null;
        public bool NoPicture => Picture == null;
    }

    // One row in the message list.
    public class ChatItem : global::System.ComponentModel.INotifyPropertyChanged
    {
        public event global::System.ComponentModel.PropertyChangedEventHandler PropertyChanged;
        private void Changed(params string[] names)
        {
            foreach (string n in names)
                PropertyChanged?.Invoke(this, new global::System.ComponentModel.PropertyChangedEventArgs(n));
        }

        public long Id { get; private set; }             // the message's number on the server (0 for system lines)
        public string Username { get; private set; }     // who wrote it (null for system lines)
        public bool IsMine { get; private set; }
        public bool IsSystem { get; private set; }

        private string _displayName = "";
        public string DisplayName { get => _displayName; private set { _displayName = value; Changed(nameof(DisplayName), nameof(Initial)); } }
        public string Initial => string.IsNullOrEmpty(_displayName) ? "?" : _displayName.Substring(0, 1).ToUpperInvariant();

        private ImageSource _avatar;
        public ImageSource AvatarSource { get => _avatar; private set { _avatar = value; Changed(nameof(AvatarSource), nameof(HasAvatar), nameof(NoAvatar)); } }
        public bool HasAvatar => _avatar != null;
        public bool NoAvatar => _avatar == null;

        // Names are shown above messages only in groups with 3 or more people.
        private bool _namesOn;
        public bool ShowName => _namesOn && !IsSystem;
        public void SetNamesOn(bool on) { _namesOn = on; Changed(nameof(ShowName)); }

        // Only the last message of a run from the same person shows the picture
        // (the other messages keep an invisible gap so the bubbles stay lined up).
        private bool _lastInRun = true;
        public bool IsLastInRun { get => _lastInRun; set { _lastInRun = value; Changed(nameof(AvatarOpacity)); } }
        public double AvatarOpacity => _lastInRun ? 1.0 : 0.0;

        // The people who have read this message (shown as tiny pictures under it).
        private List<SeenAvatar> _seenBy = new();
        public List<SeenAvatar> SeenBy => _seenBy;
        public bool HasSeen => _seenBy.Count > 0;
        public void SetSeenBy(List<SeenAvatar> list)
        {
            _seenBy = list;
            Changed(nameof(SeenBy), nameof(HasSeen));
        }

        public bool ShowLeftAvatar => !IsMine && !IsSystem;
        public bool ShowRightAvatar => IsMine && !IsSystem;

        // Colors come from the current theme every time they are read,
        // so RefreshColors() is enough to recolor a message after the theme changes.
        private bool Plain => IsSystem || Picture != null;   // no bubble around system lines, photos and GIFs
        public Color BubbleColor => Plain ? Colors.Transparent : (IsMine ? Theme.Mine : Theme.Theirs);
        public Brush BubbleStroke => new SolidColorBrush(Plain ? Colors.Transparent
                                       : IsMine ? (Theme.IsNeon ? Theme.Accent : Theme.Mine) : Theme.Line);
        public Color TextColor => IsSystem ? Theme.Muted : (IsMine ? Theme.MineText : Theme.Text);
        public Brush TextBrush => new SolidColorBrush(TextColor);
        public Color NameColor => IsMine ? Theme.MineText : Theme.Accent;

        public void RefreshColors() =>
            Changed(nameof(BubbleColor), nameof(BubbleStroke), nameof(TextColor), nameof(TextBrush), nameof(NameColor));
        public LayoutOptions Alignment { get; set; }
        public double FontSize { get; set; } = 15;
        private string _text;
        public string Text { get => _text; set { _text = value; Changed(nameof(Text)); } }

        // Photos and GIFs are shown on their own, without a coloured bubble around them.
        public Thickness BubblePadding { get; set; } = new Thickness(14, 10);
        public Thickness NameMargin { get; set; } = new Thickness(0);

        // A view-once photo is shown as a note until it is opened (and as a note afterwards, too).
        public bool IsOnce { get; private set; }
        public string OnceState { get; private set; } = "";     // "pending" or "opened"
        public void SetOnce(string state)
        {
            IsOnce = true;
            OnceState = state == "opened" ? "opened" : "pending";
            if (OnceState == "opened")
                Text = IsMine ? "View-once photo · opened" : "Photo · opened";
            else
                Text = IsMine ? "View-once photo · not opened yet" : "Tap to view photo (once)";
        }

        // For photo messages: the picture to show instead of text.
        public ImageSource Picture { get; set; }
        public bool IsImage => Picture != null;
        public bool IsText => Picture == null;

        // Looks up this person's display name and picture (cached) and fills them in.
        public async void LoadProfile()
        {
            if (Username == null) return;
            try
            {
                ProfileInfo info = await ProfileCache.GetAsync(Username);
                DisplayName = info.Display;
                if (info.Avatar != null)
                {
                    byte[] bytes = info.Avatar;
                    AvatarSource = ImageSource.FromStream(() => new MemoryStream(bytes));
                }
            }
            catch (Exception ex)
            {
                global::System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // Builds a row for a message. Mine goes on the right, everybody else's on the left.
        public static ChatItem Create(string sender, long id, string text, ImageSource picture)
        {
            bool mine = string.Equals(sender, UserSession.Username, StringComparison.OrdinalIgnoreCase);
            return new ChatItem
            {
                Id = id,
                Username = mine ? UserSession.Username : sender,
                _displayName = mine ? UserSession.Username : sender,
                IsMine = mine,
                Text = text,
                Picture = picture,
                BubblePadding = picture != null ? new Thickness(0) : new Thickness(14, 10),
                NameMargin = picture != null ? new Thickness(4, 0, 0, 2) : new Thickness(0),
                Alignment = mine ? LayoutOptions.End : LayoutOptions.Start
            };
        }

        public static ImageSource PictureFromBytes(byte[] bytes) => ImageSource.FromStream(() => new MemoryStream(bytes));

        public static ChatItem System(string text) => new ChatItem
        {
            IsSystem = true,
            Text = text,
            Alignment = LayoutOptions.Center,
            FontSize = 12
        };
    }

    public partial class ChatPage : HostedView
    {
        private readonly ObservableCollection<ChatItem> _items = new();
        private readonly int _conversationId;
        private readonly bool _isGroup;
        private readonly string _otherUser;   // direct chats: the other person's username
        private bool _opened;
        private bool _namesOn;                // true in groups with 3 or more members

        private string _baseSubtitle;
        private string _plainSubtitle;
        private int _timer;                   // disappearing-messages timer in seconds (0 = off)
        private int _typingVersion;
        private DateTime _lastTypingSent = DateTime.MinValue;

        private readonly Dictionary<string, long> _lastRead =
            new(StringComparer.OrdinalIgnoreCase);
        private int _seenVersion;

        public ChatPage(int conversationId, string title, bool isGroup, string otherUser = null)
        {
            InitializeComponent();
            _conversationId = conversationId;
            _isGroup = isGroup;
            _otherUser = otherUser;

            _plainSubtitle = isGroup ? "Group chat  ·  tap for info" : "Direct message  ·  tap for profile";
            _baseSubtitle = _plainSubtitle;
            TitleLabel.Text = title;
            SubtitleLabel.Text = _baseSubtitle;
            AvatarLabel.Text = string.IsNullOrEmpty(title) ? "?" : title.Substring(0, 1).ToUpperInvariant();
            MessagesView.ItemsSource = _items;
            PatternDrawable.AddBehind(MessagesView);
            BuildEmojiPicker();
            BuildInk();

            // Recolor when the theme changes (and when coming back, in case it changed while we were hidden).
            Loaded += (s, e) => { Theme.Changed += OnThemeChanged; OnThemeChanged(); };
            Unloaded += (s, e) => Theme.Changed -= OnThemeChanged;
        }

        private void OnThemeChanged()
        {
            foreach (ChatItem item in _items) item.RefreshColors();
            PatternView?.Invalidate();
            _ink?.RefreshColors();
        }

        // ---------- emoji ----------

        private static readonly int[] ExtraEmoji =
        {
            0x1F44D, 0x1F44E, 0x1F44B, 0x1F44F, 0x1F64F, 0x1F4AA, 0x1F44C, 0x270C,
            0x2764, 0x1F494, 0x1F499, 0x1F525, 0x2728, 0x1F389, 0x1F4AF, 0x1F680,
            0x1F31F, 0x1F308, 0x1F355, 0x1F354, 0x2615, 0x1F382, 0x26BD, 0x1F3AE,
            0x1F3B5, 0x1F4F7, 0x1F4BB, 0x1F4A1, 0x1F512, 0x2705, 0x274C, 0x26A1
        };

        // Fills the picker with the standard smiley range plus a few popular symbols.
        private void BuildEmojiPicker()
        {
            var codes = new List<int>();
            for (int c = 0x1F600; c <= 0x1F64F; c++) codes.Add(c);
            codes.AddRange(ExtraEmoji);

            foreach (int code in codes)
            {
                string emoji = char.ConvertFromUtf32(code);
                var button = new Button
                {
                    Text = emoji,
                    FontSize = 24,
                    BackgroundColor = Colors.Transparent,
                    Padding = 0,
                    WidthRequest = 48,
                    HeightRequest = 48
                };
                button.Clicked += (s, e) => InsertEmoji(emoji);
                EmojiGrid.Children.Add(button);
            }
        }

        private void OnEmojiButtonClicked(object sender, EventArgs e)
        {
            GifPanel.IsVisible = false;
            EmojiPanel.IsVisible = !EmojiPanel.IsVisible;
        }

        // ---------- GIFs ----------

        private async void OnGifButtonClicked(object sender, EventArgs e)
        {
            EmojiPanel.IsVisible = false;
            GifPanel.IsVisible = !GifPanel.IsVisible;
            if (GifPanel.IsVisible && GifGrid.Children.Count == 0)
                await LoadGifsAsync("");   // empty search = trending GIFs
        }

        private async void OnGifSearchClicked(object sender, EventArgs e)
        {
            await LoadGifsAsync(GifSearchEntry.Text?.Trim() ?? "");
        }

        private async Task LoadGifsAsync(string query)
        {
            GifStatusLabel.Text = "Loading...";
            GifGrid.Children.Clear();
            try
            {
                string reply = await UserSession.Connection.RequestAsync($"GIFS|{query.Replace('|', ' ')}");
                if (reply == null || !reply.StartsWith("GIFS|"))
                {
                    GifStatusLabel.Text = ChatClient.ErrorText(reply);
                    return;
                }

                int count = 0;
                foreach (string row in reply.Substring(5).Split((char)10, StringSplitOptions.RemoveEmptyEntries))
                {
                    string[] f = row.Split((char)9);
                    if (f.Length < 2) continue;

                    string fullUrl = f[1];
                    var picture = new Image
                    {
                        Source = ImageSource.FromUri(new Uri(f[0])),
                        IsAnimationPlaying = true,
                        Aspect = Aspect.AspectFill,
                        WidthRequest = 110,
                        HeightRequest = 90,
                        Margin = new Thickness(3)
                    };
                    var tap = new TapGestureRecognizer();
                    tap.Tapped += async (s, e) => await SendGifAsync(fullUrl);
                    picture.GestureRecognizers.Add(tap);
                    GifGrid.Children.Add(picture);
                    count++;
                }
                GifStatusLabel.Text = count == 0 ? "No GIFs found." : "";
            }
            catch (Exception ex)
            {
                GifStatusLabel.Text = "Could not load GIFs.";
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // The message appears when the server sends it back (so it already has its number).
        private async Task SendGifAsync(string url)
        {
            GifPanel.IsVisible = false;
            try
            {
                string secret = await ChatCrypto.EncryptTextAsync(_conversationId, url);
                if (secret == null)
                {
                    AddItem(ChatItem.System("Can't send yet: this chat has no encryption key on your device."));
                    return;
                }
                await UserSession.Connection.SendLineAsync("GIF|" + _conversationId + "|" + secret);
            }
            catch (Exception ex)
            {
                AddItem(ChatItem.System("Could not send the GIF."));
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // Puts the emoji into the message box where the cursor is.
        private void InsertEmoji(string emoji)
        {
            string text = MessageEntry.Text ?? "";
            int pos = Math.Clamp(MessageEntry.CursorPosition, 0, text.Length);
            MessageEntry.Text = text.Insert(pos, emoji);
            MessageEntry.CursorPosition = pos + emoji.Length;
        }

        // ---------- opening the chat ----------

        // The chat has been opened in the right-hand panel (called once by the HomePage).
        public async Task StartAsync()
        {
            UserSession.Connection.Disconnected -= OnConnectionLost;
            UserSession.Connection.Disconnected += OnConnectionLost;

            await LoadHeaderAsync();

            // Ask the server for this chat's recent messages. They arrive as HIST| lines.
            _opened = true;
            await LoadHistoryAsync();
        }

        // Back on the home screen after a profile, a game or the photo preview was open on top of it.
        public async Task OnReturnedAsync()
        {
            _gamePage = null;
            await LoadHeaderAsync();
            await MarkReadAsync();
        }

        // The chat is being closed (another chat was chosen, or the user logged out).
        public void Stop()
        {
            UserSession.Connection.Disconnected -= OnConnectionLost;
            _ink?.SetDrawing(false);
        }

        // Raised when this chat should disappear from the right-hand panel (back button, chat deleted, ...).
        public event Action Closed;

        // The back arrow is only needed when the window is too narrow for two panels.
        public void SetShowBack(bool show)
        {
            BackButton.IsVisible = show;
        }

        // Gets the chat key (making it if this is a new chat), then asks the server for the recent messages.
        // They arrive as HIST| lines and are unlocked one by one in HandleLine.
        private async Task LoadHistoryAsync()
        {
            try
            {
                byte[] key = await ChatCrypto.GetChatKeyAsync(_conversationId, create: true);
                if (key == null)
                    AddItem(ChatItem.System("Waiting for the encryption key. It arrives as soon as another member opens this chat."));

                string reply = await UserSession.Connection.RequestAsync($"OPEN|{_conversationId}");
                if (reply == null || !reply.StartsWith("OK"))
                {
                    AddItem(ChatItem.System(ChatClient.ErrorText(reply)));
                }
                else
                {
                    // "OK|3" = this chat has 3 members. Names are shown only for groups of 3+.
                    int members = 0;
                    string[] parts = reply.Split('|');
                    if (parts.Length > 1) int.TryParse(parts[1], out members);
                    _namesOn = _isGroup && members >= 3;
                    if (parts.Length > 2 && int.TryParse(parts[2], out int ttl)) ApplyTimer(ttl, announce: false);
                    foreach (ChatItem item in _items) item.SetNamesOn(_namesOn);
                }
                await MarkReadAsync();
            }
            catch (Exception ex)
            {
                AddItem(ChatItem.System("Could not load this chat."));
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // Shows the right name and picture at the top (the other person's, or the group's).
        private async Task LoadHeaderAsync()
        {
            try
            {
                string name = null;
                byte[] picture = null;

                if (!_isGroup)
                {
                    if (string.IsNullOrEmpty(_otherUser)) return;
                    ProfileInfo info = await ProfileCache.GetAsync(_otherUser);
                    name = info.Display;
                    picture = info.Avatar;
                }
                else
                {
                    string reply = await UserSession.Connection.RequestAsync("GINFO|" + _conversationId);
                    if (reply == null || !reply.StartsWith("GINFO|")) return;
                    string[] f = reply.Substring(6).Split((char)9);
                    if (f.Length > 0) name = f[0];
                    if (f.Length > 2 && f[2].Length > 0) picture = Convert.FromBase64String(f[2]);
                }

                if (!string.IsNullOrEmpty(name))
                {
                    TitleLabel.Text = name;
                    AvatarLabel.Text = name.Substring(0, 1).ToUpperInvariant();
                }
                if (picture != null)
                {
                    HeaderPhoto.Source = ImageSource.FromStream(() => new MemoryStream(picture));
                    HeaderPhoto.IsVisible = true;
                    AvatarLabel.IsVisible = false;
                }
                else
                {
                    HeaderPhoto.IsVisible = false;
                    AvatarLabel.IsVisible = true;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // Tells the server (and so the others) that I have seen everything in this chat.
        private async Task MarkReadAsync()
        {
            try
            {
                await UserSession.Connection.SendLineAsync("READ|" + _conversationId);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // ---------- lines coming from the server ----------

        // Every line from the server arrives here (the HomePage passes it on, on the main thread).
        public void HandleLine(string line)
        {
            if (line.StartsWith("SYS|"))
            {
                AddItem(ChatItem.System(line.Substring(4)));
            }
            else if (line.StartsWith("TYP|"))
            {
                // TYP|chat|user
                string[] parts = line.Split('|', 3);
                if (parts.Length == 3 && parts[1] == _conversationId.ToString())
                    ShowTyping(parts[2]);
            }
            else if (line.StartsWith("SEEN|"))
            {
                // SEEN|chat|user|lastMessageId
                string[] parts = line.Split('|', 4);
                if (parts.Length == 4 && parts[1] == _conversationId.ToString() && long.TryParse(parts[3], out long last))
                {
                    if (!_lastRead.TryGetValue(parts[2], out long old) || last > old)
                        _lastRead[parts[2]] = last;
                    RefreshSeen();
                }
            }
            else if (line.StartsWith("DEL|"))
            {
                // DEL|chat|messageId
                string[] parts = line.Split('|', 3);
                if (parts.Length == 3 && parts[1] == _conversationId.ToString() && long.TryParse(parts[2], out long id))
                {
                    ChatItem gone = _items.FirstOrDefault(i => i.Id == id);
                    if (gone != null)
                    {
                        _items.Remove(gone);
                        RecomputeRuns();
                        RefreshSeen();
                    }
                }
            }
            else if (line.StartsWith("GONE|"))
            {
                string[] parts = line.Split('|', 2);
                if (parts.Length == 2 && parts[1] == _conversationId.ToString())
                    _ = ChatWasDeletedAsync();
            }
            else if (line.StartsWith("TTL|"))
            {
                // TTL|chat|seconds : somebody changed the disappearing-messages timer
                string[] parts = line.Split('|', 3);
                if (parts.Length == 3 && parts[1] == _conversationId.ToString() && int.TryParse(parts[2], out int secs))
                    ApplyTimer(secs, announce: true);
            }
            else if (line.StartsWith("ONCE|") || line.StartsWith("HISTONCE|"))
            {
                // ONCE|chat|id|sender|pending  : a view-once photo (the photo itself is only sent when it is opened)
                string[] parts = line.Split('|', 5);
                if (parts.Length != 5 || parts[1] != _conversationId.ToString()) return;
                if (!long.TryParse(parts[2], out long id)) return;

                ChatItem once = ChatItem.Create(parts[3], id, "", null);
                once.SetOnce(parts[4]);
                AddItem(once);

                if (line.StartsWith("ONCE|") && !once.IsMine)
                {
                    _typingVersion++;
                    SubtitleLabel.Text = _baseSubtitle;
                    _ = MarkReadAsync();
                }
            }
            else if (line.StartsWith("VIEWED|"))
            {
                // VIEWED|chat|id|user : somebody opened a view-once photo
                string[] parts = line.Split('|', 4);
                if (parts.Length == 4 && parts[1] == _conversationId.ToString() && long.TryParse(parts[2], out long id))
                {
                    ChatItem target = _items.FirstOrDefault(i => i.Id == id);
                    bool me = string.Equals(parts[3], UserSession.Username, StringComparison.OrdinalIgnoreCase);
                    if (target != null && target.IsOnce && (target.IsMine || me))
                        target.SetOnce("opened");
                }
            }
            else if (line.StartsWith("KEYS|"))
            {
                // Somebody locked a copy of this chat's key for me: forget the old state and load the chat again.
                string[] parts = line.Split('|', 2);
                if (parts.Length == 2 && parts[1] == _conversationId.ToString() && !ChatCrypto.HasCachedKey(_conversationId))
                    _ = ReloadChatAsync();
            }
            else if (line.StartsWith("GAME|"))
            {
                // Format: GAME|chat|sender|ENC1:...   (a game move, a drawing stroke or an invitation)
                string[] parts = line.Split('|', 4);
                if (parts.Length != 4 || parts[1] != _conversationId.ToString()) return;
                string payload = ChatCrypto.DecryptText(_conversationId, parts[3]);
                if (string.IsNullOrEmpty(payload)) return;

                if (payload.StartsWith("INK|") || payload == "INKCLEAR")
                    _ink.OnRemote(parts[2], payload);            // somebody draws on the chat
                else if (payload.StartsWith("INVITE|"))
                    _ = HandleInviteAsync(payload);
                else
                    _gamePage?.OnGameMessage(payload);
            }
            else if (line.StartsWith("GUPD|"))
            {
                string[] parts = line.Split('|', 2);
                if (parts.Length == 2 && parts[1] == _conversationId.ToString())
                    _ = LoadHeaderAsync();
            }
            else if (line.StartsWith("GIF|") || line.StartsWith("HISTGIF|") ||
                     line.StartsWith("IMG|") || line.StartsWith("HISTIMG|") ||
                     line.StartsWith("MSG|") || line.StartsWith("HIST|"))
            {
                // Format: TYPE|chat|id|sender|content
                string[] parts = line.Split('|', 5);
                if (parts.Length != 5 || parts[1] != _conversationId.ToString()) return;   // other chat
                if (!long.TryParse(parts[2], out long id)) return;
                string sender = parts[3], content = parts[4];

                ChatItem item;
                if (line.StartsWith("GIF|") || line.StartsWith("HISTGIF|"))
                {
                    string url = ChatCrypto.DecryptText(_conversationId, content);
                    if (url == null)
                    {
                        item = ChatItem.Create(sender, id, ChatCrypto.IsTampered(_conversationId, content) ? TamperedText : LockedText, null);
                    }
                    else
                    {
                        if (!IsGiphyLink(url)) return;
                        item = ChatItem.Create(sender, id, "", ImageSource.FromUri(new Uri(url)));
                    }
                }
                else if (line.StartsWith("IMG|") || line.StartsWith("HISTIMG|"))
                {
                    byte[] bytes = null;
                    if (ChatCrypto.IsEncrypted(content))
                    {
                        bytes = ChatCrypto.DecryptBytes(_conversationId, content);
                    }
                    else
                    {
                        try { bytes = Convert.FromBase64String(content); }   // old photo, never encrypted
                        catch { return; }
                    }
                    item = bytes == null
                        ? ChatItem.Create(sender, id, ChatCrypto.IsTampered(_conversationId, content) ? TamperedText : LockedText, null)
                        : ChatItem.Create(sender, id, "", ChatItem.PictureFromBytes(bytes));
                }
                else
                {
                    string plain = ChatCrypto.DecryptText(_conversationId, content);
                    string shown = plain ?? (ChatCrypto.IsTampered(_conversationId, content) ? TamperedText : LockedText);
                    item = ChatItem.Create(sender, id, shown, null);
                }

                AddItem(item);

                // A live message from somebody else while this chat is open: they have just been read.
                bool live = line.StartsWith("MSG|") || line.StartsWith("IMG|") || line.StartsWith("GIF|");
                if (live && !item.IsMine)
                {
                    _typingVersion++;
                    SubtitleLabel.Text = _baseSubtitle;
                    _ = MarkReadAsync();
                }
            }
        }

        // ---------- disappearing messages ----------

        private static string TimerName(int seconds) =>
            seconds == 10 ? "10 seconds" : seconds == 60 ? "1 minute" : seconds == 3600 ? "1 hour" : seconds == 86400 ? "1 day" : seconds + " seconds";

        // Remembers the timer, shows it under the chat name, and (when it was just changed) tells everybody in the chat.
        private void ApplyTimer(int seconds, bool announce)
        {
            _timer = seconds;
            _baseSubtitle = seconds > 0 ? _plainSubtitle + "  ·  ⏱ " + TimerName(seconds) : _plainSubtitle;
            SubtitleLabel.Text = _baseSubtitle;
            if (announce)
                AddItem(ChatItem.System(seconds > 0
                    ? "Disappearing messages are on: new messages vanish after " + TimerName(seconds) + "."
                    : "Disappearing messages are off."));
        }

        private async Task ChooseTimerAsync()
        {
            string pick = await DisplayActionSheet("Disappearing messages", "Cancel", null,
                "Off", "10 seconds", "1 minute", "1 hour", "1 day");
            int seconds = pick == "Off" ? 0 : pick == "10 seconds" ? 10 : pick == "1 minute" ? 60 :
                          pick == "1 hour" ? 3600 : pick == "1 day" ? 86400 : -1;
            if (seconds < 0) return;

            try
            {
                string reply = await UserSession.Connection.RequestAsync($"SETTTL|{_conversationId}|{seconds}");
                if (reply != "OK") AddItem(ChatItem.System(ChatClient.ErrorText(reply)));
                // On success the server sends TTL| to everybody, including me.
            }
            catch (Exception ex)
            {
                AddItem(ChatItem.System("Could not change the timer."));
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // ---------- view-once photos ----------

        // The photo is asked for only now, shown on its own, and thrown away when the viewer is closed.
        private async Task OpenOncePhotoAsync(ChatItem item)
        {
            try
            {
                string reply = await UserSession.Connection.RequestAsync($"VIEWONCE|{_conversationId}|{item.Id}");
                if (reply == null || !reply.StartsWith("ONCEDATA|"))
                {
                    AddItem(ChatItem.System(ChatClient.ErrorText(reply)));
                    return;
                }

                byte[] bytes = ChatCrypto.DecryptBytes(_conversationId, reply.Substring(9));
                if (bytes == null)
                {
                    AddItem(ChatItem.System("This photo can't be unlocked on this device."));
                    return;
                }

                item.SetOnce("opened");
                OnceImage.Source = ImageSource.FromStream(() => new MemoryStream(bytes));
                OnceOverlay.IsVisible = true;
            }
            catch (Exception ex)
            {
                AddItem(ChatItem.System("Could not open the photo."));
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // ---------- big photo viewer (tap a photo or GIF in the chat) ----------

        private Grid _photoViewer;
        private Image _photoViewerImage;

        private void ShowPhotoViewer(ImageSource picture)
        {
            if (picture == null) return;

            if (_photoViewer == null)
            {
                _photoViewerImage = new Image { Aspect = Aspect.AspectFit, IsAnimationPlaying = true, Margin = new Thickness(0, 12) };

                var close = new Button
                {
                    Text = "Close",
                    FontAttributes = FontAttributes.Bold,
                    TextColor = Theme.OnAccent,
                    BackgroundColor = Theme.Accent,
                    CornerRadius = 22,
                    HeightRequest = 44,
                    WidthRequest = 160,
                    HorizontalOptions = LayoutOptions.Center
                };
                close.Clicked += (s, e) => HidePhotoViewer();

                _photoViewer = new Grid
                {
                    BackgroundColor = Color.FromArgb("#F2121110"),   // dark backdrop in every theme
                    Padding = new Thickness(16),
                    IsVisible = false
                };
                _photoViewer.RowDefinitions.Add(new RowDefinition(GridLength.Star));
                _photoViewer.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                Grid.SetRowSpan(_photoViewer, 4);
                _photoViewer.Add(_photoViewerImage, 0, 0);
                _photoViewer.Add(close, 0, 1);

                // Tapping the picture also closes it.
                var tap = new TapGestureRecognizer();
                tap.Tapped += (s, e) => HidePhotoViewer();
                _photoViewerImage.GestureRecognizers.Add(tap);

                ((Grid)Content).Children.Add(_photoViewer);
            }

            _photoViewerImage.Source = picture;
            _photoViewer.IsVisible = true;
        }

        private void HidePhotoViewer()
        {
            if (_photoViewer == null) return;
            _photoViewer.IsVisible = false;
            _photoViewerImage.Source = null;
        }

        private void OnOnceCloseClicked(object sender, EventArgs e)
        {
            OnceOverlay.IsVisible = false;
            OnceImage.Source = null;      // the photo is gone from memory
        }

        private const string LockedText = "🔒 This message can't be unlocked on this device.";
        private const string TamperedText = "⚠ This message was changed and can't be trusted.";


        // GIF links must come from GIPHY (the link is checked after decrypting, because the server can't read it).
        private static bool IsGiphyLink(string url) =>
            url.Length <= 500 &&
            Uri.TryCreate(url, UriKind.Absolute, out Uri u) &&
            u.Scheme == Uri.UriSchemeHttps &&
            (u.Host == "giphy.com" || u.Host.EndsWith(".giphy.com"));

        private async Task ReloadChatAsync()
        {
            _items.Clear();
            await LoadHistoryAsync();
        }

        private void OnConnectionLost()
        {
            MainThread.BeginInvokeOnMainThread(() =>
                AddItem(ChatItem.System("Connection to the server was lost. Log out and log in again.")));
        }

        private async Task ChatWasDeletedAsync()
        {
            await DisplayAlert("Chat deleted", "This chat was deleted.", "OK");
            Closed?.Invoke();
        }

        // ---------- typing ----------

        private async void ShowTyping(string user)
        {
            try
            {
                ProfileInfo info = await ProfileCache.GetAsync(user);
                SubtitleLabel.Text = _isGroup ? info.Display + " is typing..." : "typing...";
                int version = ++_typingVersion;
                await Task.Delay(3500);
                if (version == _typingVersion) SubtitleLabel.Text = _baseSubtitle;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // While I type, tell the others (at most once every 2 seconds).
        private async void OnEntryTextChanged(object sender, TextChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.NewTextValue)) return;
            if ((DateTime.UtcNow - _lastTypingSent).TotalSeconds < 2) return;
            _lastTypingSent = DateTime.UtcNow;
            try
            {
                await UserSession.Connection.SendLineAsync("TYPING|" + _conversationId);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // ---------- sending ----------

        // The message appears when the server sends it back (so it already has its number).
        private async void OnSendClicked(object sender, EventArgs e)
        {
            string text = MessageEntry.Text?.Trim();
            if (string.IsNullOrEmpty(text)) return;

            MessageEntry.Text = string.Empty;
            MessageEntry.Focus();

            try
            {
                if (Encoding.UTF8.GetByteCount(text) > 15000)
                {
                    AddItem(ChatItem.System("That message is too long."));
                    return;
                }
                string secret = await ChatCrypto.EncryptTextAsync(_conversationId, text);
                if (secret == null)
                {
                    AddItem(ChatItem.System("Can't send yet: this chat has no encryption key on your device."));
                    return;
                }
                await UserSession.Connection.SendChatAsync(_conversationId, secret);
            }
            catch (Exception ex)
            {
                AddItem(ChatItem.System("Message not sent. Check your connection."));
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        private async void OnPhotoClicked(object sender, EventArgs e)
        {
            PhotoButton.IsEnabled = false;
            try
            {
                FileResult file = await FilePicker.Default.PickAsync(new PickOptions
                {
                    PickerTitle = "Choose a photo",
                    FileTypes = FilePickerFileType.Images
                });
                if (file == null) return;

                byte[] jpeg;
                await using (Stream stream = await file.OpenReadAsync())
                    jpeg = await Task.Run(() => ImageHelper.ShrinkToJpeg(stream));

                // Look at it (and edit it) first; nothing is sent until the user presses Send.
                PhotoChoice choice = await PhotoPreviewPage.ShowAsync(Navigation, jpeg);
                if (choice == null) return;

                string secret = await ChatCrypto.EncryptBytesAsync(_conversationId, choice.Jpeg);
                if (secret == null)
                {
                    AddItem(ChatItem.System("Can't send yet: this chat has no encryption key on your device."));
                    return;
                }
                string command = choice.ViewOnce ? "IMGONCE|" : "IMG|";
                await UserSession.Connection.SendLineAsync(command + _conversationId + "|" + secret);
            }
            catch (Exception ex)
            {
                AddItem(ChatItem.System("Could not send the photo."));
                System.Diagnostics.Debug.WriteLine(ex);
            }
            finally
            {
                PhotoButton.IsEnabled = true;
            }
        }

        // ---------- games ----------

        private IGamePage _gamePage;          // the game that is open on top of this chat (null if none)
        private bool _inviteOpen;             // an invitation question is on screen

        // The game controller button at the top.
        private async void OnGamesClicked(object sender, EventArgs e)
        {
            if (_isGroup || string.IsNullOrEmpty(_otherUser))
            {
                await DisplayAlert("Games", "Games are for chats with one friend.", "OK");
                return;
            }
            if (_gamePage != null) return;
            if (!ChatCrypto.HasCachedKey(_conversationId))
            {
                await DisplayAlert("Games", "This chat is still locked on your device. Try again in a moment.", "OK");
                return;
            }

            var titles = new string[GameCatalog.All.Length];
            for (int i = 0; i < titles.Length; i++) titles[i] = GameCatalog.All[i].Title;

            string choice = await DisplayActionSheet("Play with " + TitleLabel.Text, "Cancel", null, titles);
            string kind = choice == null ? null : GameCatalog.KindOf(choice);
            if (kind == null) return;

            await OpenGameAsync(kind, host: true, Random.Shared.Next(1, int.MaxValue));
        }

        private async Task OpenGameAsync(string kind, bool host, int seed)
        {
            GamePageBase page = GameCatalog.Create(kind, _conversationId, _otherUser, TitleLabel.Text, host, seed);
            if (page == null) return;

            _gamePage = page;
            await Navigation.PushAsync(page);
        }

        // The other person invited me. Ask, then open the game (or say no).
        private async Task HandleInviteAsync(string payload)
        {
            // INVITE|kind|seed|time
            string[] f = payload.Split('|');
            if (f.Length < 4 || !int.TryParse(f[2], out int seed) || !long.TryParse(f[3], out long sent)) return;
            if (Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - sent) > 60) return;      // an old invitation

            string title = GameCatalog.TitleOf(f[1]);
            if (title == null) return;

            if (_gamePage != null || _inviteOpen)
            {
                await GameChannel.SendAsync(_conversationId, "DECLINE");
                return;
            }

            _inviteOpen = true;
            bool yes;
            try
            {
                yes = await DisplayAlert("Game invitation", TitleLabel.Text + " wants to play " + title + ".", "Play", "Not now");
            }
            finally
            {
                _inviteOpen = false;
            }

            if (!yes)
            {
                await GameChannel.SendAsync(_conversationId, "DECLINE");
                return;
            }
            await OpenGameAsync(f[1], host: false, seed);
        }

        // ---------- draw on the chat ----------

        private InkLayer _ink;

        private void BuildInk()
        {
            _ink = new InkLayer(InkView, payload => GameChannel.SendAsync(_conversationId, payload));
            InkBar.Content = _ink.BuildToolbar(StopInk);
        }

        // The pen button: start drawing on top of the messages.
        private void OnPenClicked(object sender, EventArgs e)
        {
            if (!ChatCrypto.HasCachedKey(_conversationId))
            {
                _ = DisplayAlert("Draw on the chat", "This chat is still locked on your device. Try again in a moment.", "OK");
                return;
            }
            _ink.SetDrawing(true);
            PenButton.IsVisible = false;
            InkBar.IsVisible = true;
        }

        private void StopInk()
        {
            _ink.SetDrawing(false);
            InkBar.IsVisible = false;
            PenButton.IsVisible = true;
        }

        // ---------- read receipts ----------

        // Puts each person's tiny picture under the last of MY messages that they have read.
        private async void RefreshSeen()
        {
            int version = ++_seenVersion;
            try
            {
                var perItem = new Dictionary<ChatItem, List<SeenAvatar>>();

                foreach (var pair in _lastRead.ToList())
                {
                    if (string.Equals(pair.Key, UserSession.Username, StringComparison.OrdinalIgnoreCase)) continue;

                    long lastRead = pair.Value;
                    ChatItem target = _items.LastOrDefault(i => i.IsMine && i.Id > 0 && i.Id <= lastRead);
                    if (target == null) continue;

                    ProfileInfo info = await ProfileCache.GetAsync(pair.Key);
                    var avatar = new SeenAvatar
                    {
                        Initial = string.IsNullOrEmpty(info.Display) ? "?" : info.Display.Substring(0, 1).ToUpperInvariant(),
                        Picture = info.Avatar == null ? null : ChatItem.PictureFromBytes(info.Avatar)
                    };

                    if (!perItem.TryGetValue(target, out var list))
                    {
                        list = new List<SeenAvatar>();
                        perItem[target] = list;
                    }
                    list.Add(avatar);
                }

                if (version != _seenVersion) return;   // a newer refresh is already running

                foreach (ChatItem item in _items)
                {
                    if (!item.IsMine) continue;
                    if (perItem.TryGetValue(item, out var list)) item.SetSeenBy(list);
                    else if (item.HasSeen) item.SetSeenBy(new List<SeenAvatar>());
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // ---------- delete a message / delete the chat ----------

        // Tap one of MY messages to delete it (for everybody, for good).
        // Left click on a message: a photo or GIF opens big at once; somebody's view-once photo opens (once).
        private async void OnBubbleTapped(object sender, EventArgs e)
        {
            if ((sender as BindableObject)?.BindingContext is not ChatItem item) return;

            if (item.IsOnce)
            {
                if (!item.IsMine && item.OnceState != "opened" && item.Id > 0)
                    await OpenOncePhotoAsync(item);
                return;
            }

            if (item.IsImage) ShowPhotoViewer(item.Picture);
        }

        // Each message bubble gets a right-click menu (only my own messages can be deleted).
        private void OnBubbleContextChanged(object sender, EventArgs e)
        {
            if (sender is not Border border) return;

            if (border.BindingContext is ChatItem item && item.IsMine && !item.IsSystem)
            {
                var menu = new MenuFlyout();
                var delete = new MenuFlyoutItem { Text = "Delete message" };
                delete.Clicked += async (s, ev) => await DeleteMessageAsync(item);
                menu.Add(delete);
                FlyoutBase.SetContextFlyout(border, menu);
            }
            else
            {
                FlyoutBase.SetContextFlyout(border, null);
            }
        }

        private async Task DeleteMessageAsync(ChatItem item)
        {
            if (item.Id <= 0) return;
            try
            {
                string reply = await UserSession.Connection.RequestAsync($"DELMSG|{_conversationId}|{item.Id}");
                if (reply != "OK")
                    AddItem(ChatItem.System(ChatClient.ErrorText(reply)));
                // On success the server sends DEL| and the message disappears.
            }
            catch (Exception ex)
            {
                AddItem(ChatItem.System("Could not delete the message."));
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // Tap somebody's picture or name next to a message: opens their profile (mine opens my own).
        private async void OnPersonTapped(object sender, EventArgs e)
        {
            if ((sender as BindableObject)?.BindingContext is not ChatItem item) return;
            if (item.IsSystem || string.IsNullOrEmpty(item.Username)) return;

            if (item.IsMine)
                await Navigation.PushAsync(new ProfilePage());
            else
                await Navigation.PushAsync(new ProfilePage(item.Username));
        }

        // The three-dots button at the top right.
        private async void OnMenuClicked(object sender, EventArgs e)
        {
            string first = _isGroup ? "Group info" : "View profile";
            string timerItem = "Disappearing messages" + (_timer > 0 ? " (" + TimerName(_timer) + ")" : "");
            string deleteItem = _isGroup ? "Delete group" : "Delete chat";
            string choice = await DisplayActionSheet(TitleLabel.Text, "Cancel", null, first, timerItem, deleteItem);

            if (choice == first)
            {
                await OpenInfoAsync();
            }
            else if (choice == timerItem)
            {
                await ChooseTimerAsync();
            }
            else if (choice == deleteItem)
            {
                bool sure = _isGroup
                    ? await DisplayAlert("Delete group",
                        "If you delete this group you will be removed from it. It is only deleted for you; the other members keep the group.",
                        "Delete", "Cancel")
                    : await DisplayAlert("Delete chat",
                        "This permanently deletes the chat and all of its messages for everyone. It can't be undone.",
                        "Delete", "Cancel");
                if (!sure) return;

                try
                {
                    string reply = await UserSession.Connection.RequestAsync(
                        _isGroup ? $"LEAVEGROUP|{_conversationId}" : $"DELCHAT|{_conversationId}");
                    if (reply == "OK")
                        Closed?.Invoke();
                    else
                        await DisplayAlert("Could not delete", ChatClient.ErrorText(reply), "OK");
                }
                catch (Exception ex)
                {
                    await DisplayAlert("Could not delete", "Could not reach the server.", "OK");
                    System.Diagnostics.Debug.WriteLine(ex);
                }
            }
        }

        // Tap the name or picture at the top: profile (direct chat) or group info (group).
        private async void OnHeaderTapped(object sender, EventArgs e)
        {
            await OpenInfoAsync();
        }

        private async Task OpenInfoAsync()
        {
            if (_isGroup)
                await Navigation.PushAsync(new GroupPage(_conversationId));
            else if (!string.IsNullOrEmpty(_otherUser))
                await Navigation.PushAsync(new ProfilePage(_otherUser));
        }

        private void OnBackClicked(object sender, EventArgs e)
        {
            Closed?.Invoke();
        }

        // ---------- the list ----------

        private void AddItem(ChatItem item)
        {
            item.SetNamesOn(_namesOn);
            item.LoadProfile();
            _items.Add(item);
            RecomputeRuns();
            MessagesView.ScrollTo(_items.Count - 1, position: ScrollToPosition.End, animate: false);
            if (item.IsMine) RefreshSeen();
        }

        // In a run of messages from one person, only the last one shows the picture.
        private void RecomputeRuns()
        {
            for (int i = 0; i < _items.Count; i++)
            {
                ChatItem item = _items[i];
                bool last = true;
                if (i + 1 < _items.Count)
                {
                    ChatItem next = _items[i + 1];
                    if (!item.IsSystem && !next.IsSystem &&
                        string.Equals(item.Username, next.Username, StringComparison.OrdinalIgnoreCase))
                        last = false;
                }
                item.IsLastInRun = last;
            }
        }
    }
}

namespace Zypher
{
    // Shrinks a picture so it is small enough to send: at most 1024 pixels on the long side, saved as JPEG.
    internal static class ImageHelper
    {
        public static byte[] ShrinkToJpeg(Stream input, int maxSide = 1024, int quality = 75)
        {
            byte[] raw;
            using (var copy = new MemoryStream())
            {
                input.CopyTo(copy);
                raw = copy.ToArray();
            }

            using SKData data = SKData.CreateCopy(raw);
            using SKCodec codec = SKCodec.Create(data) ?? throw new InvalidDataException("Not a picture.");
            SKEncodedOrigin origin = codec.EncodedOrigin;
            using SKBitmap decoded = SKBitmap.Decode(codec) ?? throw new InvalidDataException("Not a picture.");

            // Phones store the "up" direction in the file; turn the picture the right way round.
            using SKBitmap upright = Orient(decoded, origin);

            float scale = Math.Min(1f, maxSide / (float)Math.Max(upright.Width, upright.Height));
            int w = Math.Max(1, (int)(upright.Width * scale));
            int h = Math.Max(1, (int)(upright.Height * scale));

            // Shrink with a smooth filter (SkiaSharp 3 style), then paint onto white (JPEG has no transparency).
            using SKBitmap resized = upright.Resize(new SKImageInfo(w, h),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)) ?? upright.Copy();

            using SKSurface surface = SKSurface.Create(new SKImageInfo(resized.Width, resized.Height));
            surface.Canvas.Clear(SKColors.White);
            surface.Canvas.DrawBitmap(resized, 0, 0);

            using SKImage image = surface.Snapshot();
            using SKData encoded = image.Encode(SKEncodedImageFormat.Jpeg, quality);
            return encoded.ToArray();
        }

        private static SKBitmap Orient(SKBitmap src, SKEncodedOrigin origin)
        {
            switch (origin)
            {
                case SKEncodedOrigin.BottomRight: return Rotate(src, 180);
                case SKEncodedOrigin.RightTop: return Rotate(src, 90);
                case SKEncodedOrigin.LeftBottom: return Rotate(src, 270);
                default: return src.Copy();
            }
        }

        private static SKBitmap Rotate(SKBitmap src, int degrees)
        {
            bool swap = degrees != 180;
            var dst = new SKBitmap(swap ? src.Height : src.Width, swap ? src.Width : src.Height);
            using var canvas = new SKCanvas(dst);
            canvas.Clear();
            if (degrees == 90) { canvas.Translate(dst.Width, 0); canvas.RotateDegrees(90); }
            else if (degrees == 180) { canvas.Translate(dst.Width, dst.Height); canvas.RotateDegrees(180); }
            else { canvas.Translate(0, dst.Height); canvas.RotateDegrees(270); }
            canvas.DrawBitmap(src, 0, 0);
            return dst;
        }
    }
}

namespace Zypher
{
    // A faint "chat wallpaper": small outlined shapes in a staggered grid, in the theme's accent color.
    public class PatternDrawable : IDrawable
    {
        // Puts the wallpaper behind a list (works whether or not the XAML already contains a GraphicsView).
        public static void AddBehind(View anchor)
        {
            if (anchor.Parent is not Grid grid) return;

            GraphicsView existing = grid.Children.OfType<GraphicsView>().FirstOrDefault();
            if (existing != null)
            {
                existing.Drawable = new PatternDrawable();
                return;
            }

            var view = new GraphicsView { Drawable = new PatternDrawable(), InputTransparent = true };
            Grid.SetRow(view, Grid.GetRow(anchor));
            Grid.SetColumn(view, Grid.GetColumn(anchor));
            grid.Children.Insert(0, view);   // index 0 = behind everything else
        }

        public void Draw(ICanvas canvas, RectF rect)
        {
            const float cell = 72f;

            canvas.StrokeColor = Theme.Accent.WithAlpha(0.08f);
            canvas.StrokeSize = 1.4f;
            canvas.StrokeLineCap = LineCap.Round;

            int rows = (int)(rect.Height / cell) + 2;
            int cols = (int)(rect.Width / cell) + 2;

            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    float x = c * cell + (r % 2 == 1 ? cell / 2f : 0f) + 18f;
                    float y = r * cell + 18f;

                    switch ((r * 3 + c) % 4)
                    {
                        case 0: // circle
                            canvas.DrawCircle(x, y, 5f);
                            break;

                        case 1: // plus
                            canvas.DrawLine(x - 5f, y, x + 5f, y);
                            canvas.DrawLine(x, y - 5f, x, y + 5f);
                            break;

                        case 2: // diamond
                            canvas.SaveState();
                            canvas.Translate(x, y);
                            canvas.Rotate(45f);
                            canvas.DrawRoundedRectangle(-4f, -4f, 8f, 8f, 2f);
                            canvas.RestoreState();
                            break;

                        default: // triangle
                            var path = new PathF();
                            path.MoveTo(x, y - 6f);
                            path.LineTo(x + 6f, y + 5f);
                            path.LineTo(x - 6f, y + 5f);
                            path.Close();
                            canvas.DrawPath(path);
                            break;
                    }
                }
            }
        }
    }
}
