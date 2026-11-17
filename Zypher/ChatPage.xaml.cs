using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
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
        public void SetId(long id) => Id = id;           // a message sent while offline gets its number later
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

        // ---------- polls ----------
        // A poll is shown as a normal bubble whose text is rebuilt every time somebody votes.

        public bool IsPoll { get; private set; }
        public string PollQuestion { get; private set; } = "";
        public string[] PollOptions { get; private set; } = Array.Empty<string>();
        private readonly Dictionary<string, int> _votes = new(StringComparer.OrdinalIgnoreCase);   // user -> answer

        // The poll arrives encrypted; decrypted it is the question, then one answer per line.
        public static ChatItem CreatePoll(string sender, long id, string plain)
        {
            string[] lines = plain.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            ChatItem item = Create(sender, id, "", null);
            item.IsPoll = true;
            item.PollQuestion = lines.Length > 0 ? lines[0] : "Poll";
            item.PollOptions = lines.Skip(1).Take(10).ToArray();
            item.RefreshPollText();
            return item;
        }

        public void SetVote(string user, int choice)
        {
            if (choice < 0 || choice >= PollOptions.Length) return;
            _votes[user] = choice;
            RefreshPollText();
        }

        public int MyVote => _votes.TryGetValue(UserSession.Username ?? "", out int c) ? c : -1;

        private void RefreshPollText()
        {
            var text = new StringBuilder();
            text.Append("\U0001F4CA ").Append(PollQuestion).Append('\n');
            int mine = MyVote;
            for (int i = 0; i < PollOptions.Length; i++)
            {
                int count = _votes.Values.Count(v => v == i);
                text.Append('\n').Append(i == mine ? "\u2713 " : "   ").Append(PollOptions[i])
                    .Append("  \u2014  ").Append(count).Append(count == 1 ? " vote" : " votes");
            }
            text.Append("\n\n").Append(mine < 0 ? "Tap to vote" : "Tap to change your vote");
            Text = text.ToString();
        }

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

        // Text messages by their encrypted form. Every encryption uses a fresh random nonce, so the same
        // ciphertext arriving twice (directly from a nearby app while offline, and later from the server)
        // is the same message: it is shown once.
        private readonly Dictionary<string, ChatItem> _byCipher = new();
        private readonly Dictionary<long, ChatItem> _polls = new();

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

        // Back on the home screen after a profile or the photo preview was open on top of it.
        public async Task OnReturnedAsync()
        {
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
                // Format: GAME|chat|sender|ENC1:...   (a live drawing stroke; see GameChannel.cs)
                string[] parts = line.Split('|', 4);
                if (parts.Length != 4 || parts[1] != _conversationId.ToString()) return;
                string payload = ChatCrypto.DecryptText(_conversationId, parts[3]);
                if (string.IsNullOrEmpty(payload)) return;

                if (payload.StartsWith("INK|") || payload == "INKCLEAR")
                    _ink.OnRemote(parts[2], payload);            // somebody draws on the chat
            }
            else if (line.StartsWith("GUPD|"))
            {
                string[] parts = line.Split('|', 2);
                if (parts.Length == 2 && parts[1] == _conversationId.ToString())
                    _ = LoadHeaderAsync();
            }
            else if (line.StartsWith("POLL|") || line.StartsWith("HISTPOLL|"))
            {
                // POLL|chat|id|sender|ENC1:...
                string[] parts = line.Split('|', 5);
                if (parts.Length != 5 || parts[1] != _conversationId.ToString()) return;
                if (!long.TryParse(parts[2], out long id) || _polls.ContainsKey(id)) return;
                string plain = ChatCrypto.DecryptText(_conversationId, parts[4]);
                ChatItem poll = plain == null
                    ? ChatItem.Create(parts[3], id, LockedText, null)
                    : ChatItem.CreatePoll(parts[3], id, plain);
                if (poll.IsPoll) _polls[id] = poll;
                AddItem(poll);
            }
            else if (line.StartsWith("PVOTE|"))
            {
                // PVOTE|chat|pollId|user|choice
                string[] parts = line.Split('|');
                if (parts.Length != 5 || parts[1] != _conversationId.ToString()) return;
                if (long.TryParse(parts[2], out long pollId) && int.TryParse(parts[4], out int choice) &&
                    _polls.TryGetValue(pollId, out ChatItem poll))
                    poll.SetVote(parts[3], choice);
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
                    // Already on screen (sent over the local network while the server was offline)?
                    if (_byCipher.TryGetValue(content, out ChatItem same))
                    {
                        if (same.Id == 0 && id > 0) same.SetId(id);   // now it has its number from the server
                        return;
                    }
                    string plain = ChatCrypto.DecryptText(_conversationId, content);
                    string shown = plain ?? (ChatCrypto.IsTampered(_conversationId, content) ? TamperedText : LockedText);
                    item = ChatItem.Create(sender, id, shown, null);
                    _byCipher[content] = item;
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
            int[] times = { 0, 10, 60, 3600, 86400 };
            string[] names = { "Off", "10 seconds", "1 minute", "1 hour", "1 day" };
            var items = new List<SheetItem>();
            for (int i = 0; i < times.Length; i++)
                items.Add(new SheetItem(names[i], times[i] == 0 ? SheetIcon.Off : SheetIcon.Timer,
                                        detail: times[i] == _timer ? "Now" : null));
            int pick = await Sheet.ShowAsync("Disappearing messages", items);
            if (pick < 0) return;
            int seconds = times[pick];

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
            _byCipher.Clear();
            _polls.Clear();
            await LoadHistoryAsync();
        }

        // Called by the HomePage when the server is back after being offline.
        public Task ReloadAsync() => ReloadChatAsync();

        private void OnConnectionLost()
        {
            MainThread.BeginInvokeOnMainThread(() =>
                AddItem(ChatItem.System(UserSession.SessionToken != null
                    ? "Server offline. Text messages now go straight to people in this chat who are on the same Wi-Fi."
                    : "Connection to the server was lost. Log out and log in again.")));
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
                if (LocalNet.Offline)
                    LocalNet.SendChat(_conversationId, secret);   // server down: straight to the people nearby
                else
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

            if (item.IsPoll) { await VoteAsync(item); return; }
            if (item.IsImage) ShowPhotoViewer(item.Picture);
        }

        // Each message bubble gets a right-click menu: the same themed pop-up as the chat menu (Sheet.cs).
        // The right-click listener is added once per bubble. Bubbles are reused while scrolling,
        // so the message is read from the bubble only at the moment of the click.
        private void OnBubbleContextChanged(object sender, EventArgs e)
        {
            if (sender is not Border border) return;
            if (border.GestureRecognizers.OfType<TapGestureRecognizer>().Any(t => t.Buttons == ButtonsMask.Secondary)) return;

            var rightClick = new TapGestureRecognizer { Buttons = ButtonsMask.Secondary };
            rightClick.Tapped += async (s, ev) =>
            {
                if (border.BindingContext is ChatItem item && !item.IsSystem)
                    await ShowMessageMenuAsync(item);
            };
            border.GestureRecognizers.Add(rightClick);
        }

        private async Task ShowMessageMenuAsync(ChatItem item)
        {
            const int pickRemindMe = 0, pickRemindAll = 1, pickDelete = 2;
            var items = new List<SheetItem>();
            var actions = new List<int>();   // which action each row in the menu is

            if (item.IsText && !item.IsOnce)
            {
                items.Add(new SheetItem("Remind me...", SheetIcon.Bell));
                actions.Add(pickRemindMe);
                items.Add(new SheetItem(_isGroup ? "Remind the whole group..." : "Remind both of us...",
                                        _isGroup ? SheetIcon.Group : SheetIcon.Person));
                actions.Add(pickRemindAll);
            }
            if (item.IsMine)
            {
                items.Add(new SheetItem("Delete message", SheetIcon.Trash, danger: true, detail: "Deleted for everyone"));
                actions.Add(pickDelete);
            }
            if (items.Count == 0) return;

            // The title is the start of the message, so you can see which one you clicked.
            string title = item.IsText && !item.IsOnce && !string.IsNullOrWhiteSpace(item.Text)
                ? item.Text.Replace('\n', ' ')
                : "Message";

            int pick = await Sheet.ShowAsync(title, items);
            if (pick < 0) return;

            switch (actions[pick])
            {
                case pickRemindMe: await RemindAsync(item, everyone: false); break;
                case pickRemindAll: await RemindAsync(item, everyone: true); break;
                case pickDelete: await DeleteMessageAsync(item); break;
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
            // The themed pop-up menu (Sheet.cs), with a small drawing next to every option.
            const int pickSearch = 0, pickPoll = 1, pickInfo = 2, pickTimer = 3, pickDelete = 4;
            var items = new List<SheetItem>
            {
                new SheetItem("Search in this chat", SheetIcon.Search),
                new SheetItem("New poll", SheetIcon.Poll),
                new SheetItem(_isGroup ? "Group info" : "View profile", _isGroup ? SheetIcon.Group : SheetIcon.Person),
                new SheetItem("Disappearing messages", SheetIcon.Timer, detail: _timer > 0 ? "On  ·  " + TimerName(_timer) : "Off"),
                new SheetItem(_isGroup ? "Delete group" : "Delete chat", SheetIcon.Trash, danger: true)
            };
            int choice = await Sheet.ShowAsync(TitleLabel.Text, items);

            if (choice == pickSearch)
            {
                await Navigation.PushAsync(new SearchPage(_conversationId, TitleLabel.Text));
            }
            else if (choice == pickPoll)
            {
                await CreatePollAsync();
            }
            else if (choice == pickInfo)
            {
                await OpenInfoAsync();
            }
            else if (choice == pickTimer)
            {
                await ChooseTimerAsync();
            }
            else if (choice == pickDelete)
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

        // ---------- reminders ----------

        // Right-click a message -> "Remind me..." -> pick when. The server keeps the reminder (encrypted)
        // and pushes it back at that time (RMD|...), to me or to everybody in the chat.
        private async Task RemindAsync(ChatItem item, bool everyone)
        {
            if (LocalNet.Offline) { AddItem(ChatItem.System("Reminders need the server. Try again when it's back.")); return; }

            DateTime? when = await PickReminderTimeAsync();
            if (when == null) return;

            string who = item.IsMine ? "You" : item.DisplayName;
            string text = who + ": " + item.Text;
            if (text.Length > 300) text = text.Substring(0, 300) + "...";

            try
            {
                string secret = await ChatCrypto.EncryptTextAsync(_conversationId, text);
                if (secret == null) { AddItem(ChatItem.System("This chat has no encryption key on your device yet.")); return; }

                long unix = new DateTimeOffset(when.Value).ToUnixTimeSeconds();
                string reply = await UserSession.Connection.RequestAsync(
                    $"REMIND|{_conversationId}|{unix}|{(everyone ? 1 : 0)}|{secret}");
                if (!reply.StartsWith("OK"))
                {
                    AddItem(ChatItem.System(ChatClient.ErrorText(reply)));
                    return;
                }
                AddItem(ChatItem.System("\u23F0 Reminder set for " + when.Value.ToString("ddd d MMM, HH:mm", CultureInfo.InvariantCulture) +
                                        (everyone ? (_isGroup ? " (for the whole group)" : " (for both of you)") : "")));
            }
            catch (Exception ex)
            {
                AddItem(ChatItem.System("Could not set the reminder."));
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        private async Task<DateTime?> PickReminderTimeAsync()
        {
            DateTime now = DateTime.Now;
            var choices = new List<(string Text, DateTime When)>
            {
                ("In 1 hour", now.AddHours(1))
            };
            if (now.Hour < 19) choices.Add(("This evening at 20:00", now.Date.AddHours(20)));
            choices.Add(("Tomorrow at 08:00", now.Date.AddDays(1).AddHours(8)));
            choices.Add(("Tomorrow at 16:00", now.Date.AddDays(1).AddHours(16)));
            choices.Add(("In 1 week", now.AddDays(7)));
            const string custom = "Pick a day and time...";

            var items = choices.Select(c => new SheetItem(c.Text, SheetIcon.Clock)).ToList();
            items.Add(new SheetItem(custom, SheetIcon.Calendar));
            int pick = await Sheet.ShowAsync("Remind when?", items);
            if (pick < 0) return null;
            if (pick < choices.Count) return choices[pick].When;

            string typed = await DisplayPromptAsync("Remind when?", "Write a day and time like 25/11 18:30, or only a time like 18:30.",
                                                    "Set", "Cancel", "25/11 18:30", 16);
            if (string.IsNullOrWhiteSpace(typed)) return null;

            DateTime? when = ParseReminderTime(typed.Trim(), now);
            if (when == null || when <= now)
            {
                await DisplayAlert("Remind when?", "I couldn't read that time. Try something like 25/11 18:30.", "OK");
                return null;
            }
            return when;
        }

        // "18:30" = today (or tomorrow if that already passed), "25/11 18:30" = this year (or next year), "25/11/2027 18:30".
        private static DateTime? ParseReminderTime(string text, DateTime now)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            if (DateTime.TryParseExact(text, new[] { "H:mm", "HH:mm" }, c, DateTimeStyles.None, out DateTime t))
            {
                DateTime today = now.Date.Add(t.TimeOfDay);
                return today > now ? today : today.AddDays(1);
            }
            if (DateTime.TryParseExact(text, new[] { "d/M H:mm", "d/M HH:mm", "dd/MM H:mm", "dd/MM HH:mm" }, c, DateTimeStyles.None, out DateTime d))
            {
                var thisYear = new DateTime(now.Year, d.Month, d.Day, d.Hour, d.Minute, 0);
                return thisYear > now ? thisYear : thisYear.AddYears(1);
            }
            if (DateTime.TryParseExact(text, new[] { "d/M/yyyy H:mm", "d/M/yyyy HH:mm", "dd/MM/yyyy HH:mm", "d/M/yy H:mm" }, c, DateTimeStyles.None, out DateTime full))
                return full;
            return null;
        }

        // ---------- polls ----------

        private async Task CreatePollAsync()
        {
            if (LocalNet.Offline) { AddItem(ChatItem.System("Polls need the server. Try again when it's back.")); return; }

            string question = await DisplayPromptAsync("New poll", "What do you want to ask?", "Next", "Cancel", "Where do we meet?", 120);
            if (string.IsNullOrWhiteSpace(question)) return;

            string answers = await DisplayPromptAsync("New poll", "The answers, separated by commas (2 to 10).", "Send", "Cancel", "Mall, Park, Cinema", 400);
            if (string.IsNullOrWhiteSpace(answers)) return;

            string[] options = answers.Split(',').Select(a => a.Replace('\n', ' ').Trim()).Where(a => a.Length > 0).Distinct().Take(10).ToArray();
            if (options.Length < 2)
            {
                await DisplayAlert("New poll", "A poll needs at least 2 answers.", "OK");
                return;
            }

            try
            {
                string plain = question.Replace('\n', ' ').Trim() + "\n" + string.Join("\n", options);
                string secret = await ChatCrypto.EncryptTextAsync(_conversationId, plain);
                if (secret == null) { AddItem(ChatItem.System("This chat has no encryption key on your device yet.")); return; }

                string reply = await UserSession.Connection.RequestAsync($"POLL|{_conversationId}|{secret}");
                if (reply != "OK") AddItem(ChatItem.System(ChatClient.ErrorText(reply)));
                // On success the server sends POLL| to everybody, including me.
            }
            catch (Exception ex)
            {
                AddItem(ChatItem.System("Could not send the poll."));
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        private async Task VoteAsync(ChatItem poll)
        {
            if (poll.Id <= 0) return;
            if (LocalNet.Offline) { AddItem(ChatItem.System("Voting needs the server. Try again when it's back.")); return; }

            int mine = poll.MyVote;
            var items = poll.PollOptions
                .Select((text, i) => new SheetItem(text, i == mine ? SheetIcon.RadioOn : SheetIcon.Radio, detail: i == mine ? "Your vote" : null))
                .ToList();
            int choice = await Sheet.ShowAsync(poll.PollQuestion, items);
            if (choice < 0) return;

            try
            {
                string reply = await UserSession.Connection.RequestAsync($"VOTE|{_conversationId}|{poll.Id}|{choice}");
                if (reply != "OK") AddItem(ChatItem.System(ChatClient.ErrorText(reply)));
                // On success everybody (me too) gets PVOTE| and the counts update.
            }
            catch (Exception ex)
            {
                AddItem(ChatItem.System("Could not vote."));
                System.Diagnostics.Debug.WriteLine(ex);
            }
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
