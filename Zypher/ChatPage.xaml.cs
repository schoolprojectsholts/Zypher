using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Maui;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using Microsoft.Maui.Storage;
using SkiaSharp;
using Color = Microsoft.Maui.Graphics.Color;
using Colors = Microsoft.Maui.Graphics.Colors;

namespace Zypher
{
    // A tiny profile picture shown under a message: "this person has read it".
    public class SeenAvatar
    {
        public string Initial { get; set; }
        public ImageSource Picture { get; set; }

        public bool HasPicture
        {
            get { return Picture != null; }
        }

        public bool NoPicture
        {
            get { return Picture == null; }
        }
    }

    // ===================== THE MESSAGES IN THE LIST =====================
    // Every row in the message list is a ChatItem. The base class holds what every row shares
    // (who wrote it, the picture next to it, the colors, who has read it), and each kind of
    // message is a class that inherits from it and changes only what is different:
    //
    //   ChatItem (abstract)
    //     |-- TextMessage       a normal message (also the "locked" / "changed on the way" notes)
    //     |-- PhotoMessage      a photo or a GIF: no bubble around it, tap = open it big
    //     |-- ViewOnceMessage   a view-once photo: tap = ask the server for it, one time only
    //     |-- PollMessage       a poll: tap = vote, the text is rebuilt after every vote
    //     |-- SystemMessage     a small grey line in the middle ("Reminder set", errors)
    //
    // The list on screen holds ChatItem, and ChatPage never checks which kind a message is:
    // it calls item.OnTappedAsync(this) and every kind does its own thing (polymorphism).
    //
    // INotifyPropertyChanged = a message can tell the screen "my text/color changed, draw me again".
    public abstract class ChatItem : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        // protected: the subclasses tell the screen when something they own has changed.
        protected void Changed(string property)
        {
            if (PropertyChanged != null)
                PropertyChanged(this, new PropertyChangedEventArgs(property));
        }

        // A message somebody wrote. Mine goes on the right, everybody else's on the left.
        protected ChatItem(string sender, long id)
        {
            bool mine = string.Equals(sender, UserSession.Username, StringComparison.OrdinalIgnoreCase);
            Id = id;
            IsMine = mine;
            if (mine)
            {
                Username = UserSession.Username;
                Alignment = LayoutOptions.End;
            }
            else
            {
                Username = sender;
                Alignment = LayoutOptions.Start;
            }
            displayName = Username;
            if (displayName == null)
                displayName = "";
        }

        // A line nobody wrote (only SystemMessage uses this one).
        protected ChatItem()
        {
            Alignment = LayoutOptions.Center;
        }

        public long Id { get; private set; }             // the message's number on the server (0 = not known yet)
        public string Username { get; }                  // who wrote it (null for system lines)
        public bool IsMine { get; }
        public LayoutOptions Alignment { get; }

        // A message sent while offline gets its number from the server later.
        public void SetId(long id)
        {
            Id = id;
        }

        // ---------- what every kind decides for itself ----------
        // virtual = there is a usual answer, a subclass may change it. abstract = every subclass must answer.

        public virtual bool IsSystem { get { return false; } }
        public virtual bool IsText { get { return true; } }       // the screen shows the text label
        public virtual bool IsImage { get { return false; } }     // the screen shows the picture
        public virtual bool IsOnce { get { return false; } }      // the screen shows the little lock
        public virtual ImageSource Picture { get { return null; } }
        protected virtual bool HasBubble { get { return true; } } // photos and system lines have no bubble
        public virtual double FontSize { get { return 15; } }
        public virtual Thickness BubblePadding { get { return new Thickness(14, 10); } }
        public virtual Thickness NameMargin { get { return new Thickness(0); } }
        public virtual bool CanRemind { get { return false; } }   // "Remind me..." in the right-click menu

        // The title of the right-click menu. Every subclass must give one.
        public abstract string MenuTitle { get; }

        // A left click on the message. By default nothing happens.
        public virtual Task OnTappedAsync(ChatPage page)
        {
            return Task.CompletedTask;
        }

        // Only the subclasses can change the text (encapsulation): a poll rebuilds it, a view-once photo updates it.
        private string text = "";
        public string Text
        {
            get { return text; }
            protected set
            {
                if (value == null)
                    value = "";
                text = value;
                Changed("Text");
            }
        }

        // ---------- the writer's name and picture ----------

        private string displayName = "";
        public string DisplayName
        {
            get { return displayName; }
            private set
            {
                displayName = value;
                Changed("DisplayName");
                Changed("Initial");
            }
        }

        public string Initial
        {
            get
            {
                if (string.IsNullOrEmpty(displayName))
                    return "?";
                return displayName.Substring(0, 1).ToUpperInvariant();
            }
        }

        private ImageSource avatar;
        public ImageSource AvatarSource
        {
            get { return avatar; }
            private set
            {
                avatar = value;
                Changed("AvatarSource");
                Changed("HasAvatar");
                Changed("NoAvatar");
            }
        }

        public bool HasAvatar { get { return avatar != null; } }
        public bool NoAvatar { get { return avatar == null; } }

        // Names are shown above messages only in groups with 3 or more people.
        private bool namesOn;
        public bool ShowName { get { return namesOn && !IsSystem; } }

        public void SetNamesOn(bool on)
        {
            namesOn = on;
            Changed("ShowName");
        }

        // Only the last message of a run from the same person shows the picture
        // (the other messages keep an invisible gap so the bubbles stay lined up).
        private bool lastInRun = true;
        public bool IsLastInRun
        {
            get { return lastInRun; }
            set
            {
                lastInRun = value;
                Changed("AvatarOpacity");
            }
        }

        public double AvatarOpacity
        {
            get
            {
                if (lastInRun)
                    return 1.0;
                return 0.0;
            }
        }

        // The people who have read this message (shown as tiny pictures under it).
        private List<SeenAvatar> seenBy = new List<SeenAvatar>();
        public List<SeenAvatar> SeenBy { get { return seenBy; } }
        public bool HasSeen { get { return seenBy.Count > 0; } }

        public void SetSeenBy(List<SeenAvatar> list)
        {
            seenBy = list;
            Changed("SeenBy");
            Changed("HasSeen");
        }

        public bool ShowLeftAvatar { get { return !IsMine && !IsSystem; } }
        public bool ShowRightAvatar { get { return IsMine && !IsSystem; } }

        // ---------- colors ----------
        // They come from the current theme every time they are read,
        // so RefreshColors() is enough to recolor a message after the theme changes.

        public Color BubbleColor
        {
            get
            {
                if (!HasBubble)
                    return Colors.Transparent;
                if (IsMine)
                    return Theme.Mine;
                return Theme.Theirs;
            }
        }

        public Brush BubbleStroke
        {
            get
            {
                Color color;
                if (!HasBubble)
                    color = Colors.Transparent;
                else if (!IsMine)
                    color = Theme.Line;
                else if (Theme.IsNeon)
                    color = Theme.Accent;   // the neon theme gives my bubbles a glowing edge
                else
                    color = Theme.Mine;
                return new SolidColorBrush(color);
            }
        }

        public Color TextColor
        {
            get
            {
                if (IsSystem)
                    return Theme.Muted;
                if (IsMine)
                    return Theme.MineText;
                return Theme.Text;
            }
        }

        public Brush TextBrush { get { return new SolidColorBrush(TextColor); } }

        public Color NameColor
        {
            get
            {
                if (IsMine)
                    return Theme.MineText;
                return Theme.Accent;
            }
        }

        public void RefreshColors()
        {
            Changed("BubbleColor");
            Changed("BubbleStroke");
            Changed("TextColor");
            Changed("TextBrush");
            Changed("NameColor");
        }

        // Looks up this person's display name and picture (remembered in ProfileCache) and fills them in.
        public async void LoadProfile()
        {
            if (Username == null)
                return;
            try
            {
                ProfileInfo info = await ProfileCache.GetAsync(Username);
                DisplayName = info.Display;
                if (info.Avatar != null)
                    AvatarSource = PictureFromBytes(info.Avatar);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // Turns picture bytes (JPEG) into something an Image can show.
        public static ImageSource PictureFromBytes(byte[] bytes)
        {
            return ImageSource.FromStream(() => new MemoryStream(bytes));
        }
    }

    // A normal message. The right-click menu offers reminders, and its title is the start of the text.
    public class TextMessage : ChatItem
    {
        public TextMessage(string sender, long id, string text) : base(sender, id)
        {
            Text = text;
        }

        public override bool CanRemind { get { return true; } }

        public override string MenuTitle
        {
            get
            {
                if (string.IsNullOrWhiteSpace(Text))
                    return "Message";
                return Text.Replace('\n', ' ');
            }
        }
    }

    // A photo or a GIF. Shown on its own without a bubble; a tap opens it big.
    public class PhotoMessage : ChatItem
    {
        private ImageSource picture;

        public PhotoMessage(string sender, long id, ImageSource picture) : base(sender, id)
        {
            if (picture == null)
                throw new ArgumentNullException("picture");
            this.picture = picture;
        }

        public override ImageSource Picture { get { return picture; } }
        public override bool IsText { get { return false; } }
        public override bool IsImage { get { return true; } }
        protected override bool HasBubble { get { return false; } }
        public override Thickness BubblePadding { get { return new Thickness(0); } }
        public override Thickness NameMargin { get { return new Thickness(4, 0, 0, 2); } }
        public override string MenuTitle { get { return "Photo"; } }

        public override Task OnTappedAsync(ChatPage page)
        {
            page.ShowPhotoViewer(picture);
            return Task.CompletedTask;
        }
    }

    // A view-once photo. The photo itself is not here: it is asked for from the server
    // only when somebody else taps it, and after that it can't be opened again.
    public class ViewOnceMessage : ChatItem
    {
        private bool opened;

        public ViewOnceMessage(string sender, long id, string state) : base(sender, id)
        {
            opened = state == "opened";
            UpdateText();
        }

        public override bool IsOnce { get { return true; } }
        public bool IsOpened { get { return opened; } }
        public override string MenuTitle { get { return "View-once photo"; } }

        public void MarkOpened()
        {
            opened = true;
            UpdateText();
        }

        // My own view-once photo can't be opened by me, and an opened one can't be opened again.
        public override async Task OnTappedAsync(ChatPage page)
        {
            if (!IsMine && !opened && Id > 0)
                await page.OpenOncePhotoAsync(this);
        }

        private void UpdateText()
        {
            if (opened && IsMine)
                Text = "View-once photo · opened";
            else if (opened)
                Text = "Photo · opened";
            else if (IsMine)
                Text = "View-once photo · not opened yet";
            else
                Text = "Tap to view photo (once)";
        }
    }

    // A poll. It arrives encrypted; unlocked, it is the question, then one answer per line.
    // It is shown as a normal bubble whose text is rebuilt every time somebody votes.
    public class PollMessage : ChatItem
    {
        private List<string> options = new List<string>();
        private Dictionary<string, int> votes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);   // user -> answer

        public PollMessage(string sender, long id, string plain) : base(sender, id)
        {
            string[] lines = plain.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length > 0)
                Question = lines[0];
            else
                Question = "Poll";

            for (int i = 1; i < lines.Length && options.Count < 10; i++)
                options.Add(lines[i]);

            RefreshText();
        }

        public string Question { get; }
        public int OptionCount { get { return options.Count; } }
        public override string MenuTitle { get { return Question; } }

        // Read-only from outside: nobody else can change the answers.
        public string OptionAt(int index)
        {
            return options[index];
        }

        // The answer I voted for, or -1.
        public int MyVote
        {
            get
            {
                string me = UserSession.Username;
                if (me != null && votes.ContainsKey(me))
                    return votes[me];
                return -1;
            }
        }

        public void SetVote(string user, int choice)
        {
            if (choice < 0 || choice >= options.Count)
                return;
            votes[user] = choice;
            RefreshText();
        }

        public override Task OnTappedAsync(ChatPage page)
        {
            return page.VoteAsync(this);
        }

        // How many people voted for this answer.
        private int CountVotes(int choice)
        {
            int count = 0;
            foreach (int vote in votes.Values)
            {
                if (vote == choice)
                    count++;
            }
            return count;
        }

        private void RefreshText()
        {
            StringBuilder s = new StringBuilder();
            s.Append("\U0001F4CA ").Append(Question).Append('\n');   // 📊

            int mine = MyVote;
            for (int i = 0; i < options.Count; i++)
            {
                int count = CountVotes(i);
                s.Append('\n');
                if (i == mine)
                    s.Append("✓ ");   // ✓ next to my answer
                else
                    s.Append("   ");
                s.Append(options[i]).Append("  —  ").Append(count);
                if (count == 1)
                    s.Append(" vote");
                else
                    s.Append(" votes");
            }

            s.Append("\n\n");
            if (mine < 0)
                s.Append("Tap to vote");
            else
                s.Append("Tap to change your vote");
            Text = s.ToString();
        }
    }

    // A small grey line in the middle of the chat: nobody wrote it, it has no bubble and no menu.
    public class SystemMessage : ChatItem
    {
        public SystemMessage(string text) : base()
        {
            Text = text;
        }

        public override bool IsSystem { get { return true; } }
        protected override bool HasBubble { get { return false; } }
        public override double FontSize { get { return 12; } }
        public override string MenuTitle { get { return ""; } }
    }

    // ===================== THE CHAT SCREEN =====================
    // The right panel of the HomePage: the messages of one chat, the message box, emoji, GIFs,
    // photos, polls and reminders.
    public partial class ChatPage : HostedView
    {
        // Text for messages that can't be unlocked.
        private const string LockedText = "🔒 This message can't be unlocked on this device.";
        private const string TamperedText = "⚠ This message was changed and can't be trusted.";
        private const string ReplayText = "⚠ A copy of an older message was sent again, so it is not shown.";
        private const string UnverifiedText = "⚠ Unverified message: it isn't encrypted with this chat's key, so it is not shown.";

        // The list on screen shows whatever is in 'items'.
        private ObservableCollection<ChatItem> items = new ObservableCollection<ChatItem>();

        private int conversationId;
        private bool isGroup;
        private string otherUser;          // direct chats: the other person's username
        private bool namesOn;              // true in groups with 3 or more members

        private string baseSubtitle;       // the grey line under the chat's name
        private string plainSubtitle;      // the same, without the timer
        private int timer;                 // disappearing-messages timer in seconds (0 = off)
        private int typingVersion;         // goes up every time "typing..." is shown
        private DateTime lastTypingSent = DateTime.MinValue;

        // Text messages by their encrypted form. Every encryption uses a new random nonce, so the same
        // encrypted text arriving twice (from a nearby app while offline, and later from the server)
        // is the same message: it is shown once.
        private Dictionary<string, ChatItem> byCipher = new Dictionary<string, ChatItem>();
        private Dictionary<long, PollMessage> polls = new Dictionary<long, PollMessage>();

        // How far each member has read (user -> the number of the last message they saw).
        private Dictionary<string, long> lastRead = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private int seenVersion;

        // Raised when this chat should disappear from the right panel (back button, chat deleted...).
        public event Action Closed;

        public ChatPage(int conversationId, string title, bool isGroup, string otherUser)
        {
            InitializeComponent();
            this.conversationId = conversationId;
            this.isGroup = isGroup;
            this.otherUser = otherUser;

            if (isGroup)
                plainSubtitle = "Group chat  ·  tap for info";
            else
                plainSubtitle = "Direct message  ·  tap for profile";
            baseSubtitle = plainSubtitle;

            TitleLabel.Text = title;
            SubtitleLabel.Text = baseSubtitle;
            if (string.IsNullOrEmpty(title))
                AvatarLabel.Text = "?";
            else
                AvatarLabel.Text = title.Substring(0, 1).ToUpperInvariant();

            MessagesView.ItemsSource = items;
            PatternDrawable.AddBehind(MessagesView);
            BuildEmojiPicker();

            // Recolor when the theme changes (and when coming back, in case it changed while we were hidden).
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
            foreach (ChatItem item in items)
                item.RefreshColors();
            if (PatternView != null)
                PatternView.Invalidate();
        }

        // =================== EMOJI ===================

        private static int[] ExtraEmoji =
        {
            0x1F44D, 0x1F44E, 0x1F44B, 0x1F44F, 0x1F64F, 0x1F4AA, 0x1F44C, 0x270C,
            0x2764, 0x1F494, 0x1F499, 0x1F525, 0x2728, 0x1F389, 0x1F4AF, 0x1F680,
            0x1F31F, 0x1F308, 0x1F355, 0x1F354, 0x2615, 0x1F382, 0x26BD, 0x1F3AE,
            0x1F3B5, 0x1F4F7, 0x1F4BB, 0x1F4A1, 0x1F512, 0x2705, 0x274C, 0x26A1
        };

        // Fills the picker with the standard smiley range plus a few popular symbols.
        private void BuildEmojiPicker()
        {
            List<int> codes = new List<int>();
            for (int c = 0x1F600; c <= 0x1F64F; c++)
                codes.Add(c);
            foreach (int extra in ExtraEmoji)
                codes.Add(extra);

            foreach (int code in codes)
            {
                Button button = new Button();
                button.Text = char.ConvertFromUtf32(code);   // the number of the emoji -> the emoji itself
                button.FontSize = 24;
                button.BackgroundColor = Colors.Transparent;
                button.Padding = 0;
                button.WidthRequest = 48;
                button.HeightRequest = 48;
                button.Clicked += OnEmojiClicked;
                EmojiGrid.Children.Add(button);
            }
        }

        private void OnEmojiClicked(object sender, EventArgs e)
        {
            Button button = (Button)sender;
            InsertEmoji(button.Text);
        }

        private void OnEmojiButtonClicked(object sender, EventArgs e)
        {
            GifPanel.IsVisible = false;
            EmojiPanel.IsVisible = !EmojiPanel.IsVisible;
        }

        // Puts the emoji into the message box where the cursor is.
        private void InsertEmoji(string emoji)
        {
            string text = Input.RawTextOf(MessageEntry);
            int pos = Math.Clamp(MessageEntry.CursorPosition, 0, text.Length);
            MessageEntry.Text = text.Insert(pos, emoji);
            MessageEntry.CursorPosition = pos + emoji.Length;
        }

        // =================== GIFS ===================

        private async void OnGifButtonClicked(object sender, EventArgs e)
        {
            EmojiPanel.IsVisible = false;
            GifPanel.IsVisible = !GifPanel.IsVisible;
            if (GifPanel.IsVisible && GifGrid.Children.Count == 0)
                await LoadGifsAsync("");   // an empty search = the trending GIFs
        }

        private async void OnGifSearchClicked(object sender, EventArgs e)
        {
            await LoadGifsAsync(Input.TextOf(GifSearchEntry));
        }

        // GIFS|words -> one line per GIF: previewUrl<TAB>fullUrl
        private async Task LoadGifsAsync(string query)
        {
            GifStatusLabel.Text = "Loading...";
            GifGrid.Children.Clear();
            try
            {
                string reply = await UserSession.Connection.RequestAsync("GIFS|" + query.Replace('|', ' '));
                if (reply == null || !reply.StartsWith("GIFS|"))
                {
                    GifStatusLabel.Text = ChatClient.ErrorText(reply);
                    return;
                }

                int count = 0;
                string[] rows = reply.Substring(5).Split('\n', StringSplitOptions.RemoveEmptyEntries);
                foreach (string row in rows)
                {
                    string[] f = row.Split('\t');
                    if (f.Length < 2)
                        continue;
                    // Both links must be real GIPHY https links (the same check as a GIF that arrives in the chat),
                    // so a changed answer can't make the app load pictures from any other website.
                    if (!IsGiphyLink(f[0]) || !IsGiphyLink(f[1]))
                        continue;

                    Image picture = new Image();
                    picture.Source = ImageSource.FromUri(new Uri(f[0]));
                    picture.IsAnimationPlaying = true;
                    picture.Aspect = Aspect.AspectFill;
                    picture.WidthRequest = 110;
                    picture.HeightRequest = 90;
                    picture.Margin = new Thickness(3);
                    picture.ClassId = f[1];   // the picture remembers its full-size link, for the tap

                    TapGestureRecognizer tap = new TapGestureRecognizer();
                    tap.Tapped += OnGifTapped;
                    picture.GestureRecognizers.Add(tap);
                    GifGrid.Children.Add(picture);
                    count++;
                }

                if (count == 0)
                    GifStatusLabel.Text = "No GIFs found.";
                else
                    GifStatusLabel.Text = "";
            }
            catch (Exception ex)
            {
                GifStatusLabel.Text = "Could not load GIFs.";
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        private async void OnGifTapped(object sender, TappedEventArgs e)
        {
            Image picture = (Image)sender;
            await SendGifAsync(picture.ClassId);
        }

        // The message appears when the server sends it back (so it already has its number).
        private async Task SendGifAsync(string url)
        {
            GifPanel.IsVisible = false;
            try
            {
                string secret = await ChatCrypto.EncryptTextAsync(conversationId, url);
                if (secret == null)
                {
                    AddItem(new SystemMessage("Can't send yet: this chat has no encryption key on your device."));
                    return;
                }
                await UserSession.Connection.SendLineAsync("GIF|" + conversationId + "|" + secret);
            }
            catch (Exception ex)
            {
                AddItem(new SystemMessage("Could not send the GIF."));
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // GIF links must come from GIPHY (checked after decrypting, because the server can't read them).
        private static bool IsGiphyLink(string url)
        {
            if (url.Length > 500)
                return false;

            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri))
                return false;
            if (uri.Scheme != "https")
                return false;
            return uri.Host == "giphy.com" || uri.Host.EndsWith(".giphy.com");
        }

        // =================== OPENING AND CLOSING THE CHAT ===================

        // The chat was opened in the right panel (called once by the HomePage).
        public async Task StartAsync()
        {
            UserSession.Connection.Disconnected -= OnConnectionLost;
            UserSession.Connection.Disconnected += OnConnectionLost;

            await LoadHeaderAsync();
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
        }

        // The back arrow is only needed when the window is too narrow for two panels.
        public void SetShowBack(bool show)
        {
            BackButton.IsVisible = show;
        }

        private void RaiseClosed()
        {
            if (Closed != null)
                Closed();
        }

        // Gets the chat key (makes it if this is a new chat), then asks the server for the recent messages.
        // They arrive as HIST| lines and are unlocked one by one in HandleLine.
        private async Task LoadHistoryAsync()
        {
            try
            {
                byte[] key = await ChatCrypto.GetChatKeyAsync(conversationId, true);
                if (key == null)
                    AddItem(new SystemMessage("Waiting for the encryption key. It arrives as soon as another member opens this chat."));
                ShowKeyWarnings();

                // OPEN|chat -> "OK|members|timer"
                string reply = await UserSession.Connection.RequestAsync("OPEN|" + conversationId);
                if (reply == null || !reply.StartsWith("OK"))
                {
                    AddItem(new SystemMessage(ChatClient.ErrorText(reply)));
                }
                else
                {
                    string[] parts = reply.Split('|');
                    int members = 0;
                    if (parts.Length > 1)
                        int.TryParse(parts[1], out members);

                    namesOn = isGroup && members >= 3;   // names above messages only in groups of 3+
                    foreach (ChatItem item in items)
                        item.SetNamesOn(namesOn);

                    int ttl;
                    if (parts.Length > 2 && int.TryParse(parts[2], out ttl))
                        ApplyTimer(ttl, false);
                }
                await MarkReadAsync();
            }
            catch (Exception ex)
            {
                AddItem(new SystemMessage("Could not load this chat."));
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

                if (!isGroup)
                {
                    if (string.IsNullOrEmpty(otherUser))
                        return;
                    ProfileInfo info = await ProfileCache.GetAsync(otherUser);
                    name = info.Display;
                    picture = info.Avatar;
                }
                else
                {
                    // GINFO|name<TAB>bio<TAB>picture<TAB>creator<TAB>members
                    string reply = await UserSession.Connection.RequestAsync("GINFO|" + conversationId);
                    if (reply == null || !reply.StartsWith("GINFO|"))
                        return;
                    string[] f = reply.Substring(6).Split('\t');
                    if (f.Length > 0)
                        name = f[0];
                    if (f.Length > 2 && f[2].Length > 0)
                        picture = Convert.FromBase64String(f[2]);
                }

                if (!string.IsNullOrEmpty(name))
                {
                    TitleLabel.Text = name;
                    AvatarLabel.Text = name.Substring(0, 1).ToUpperInvariant();
                }

                if (picture != null)
                {
                    HeaderPhoto.Source = ChatItem.PictureFromBytes(picture);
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
                await UserSession.Connection.SendLineAsync("READ|" + conversationId);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        private async Task ReloadChatAsync()
        {
            items.Clear();
            byCipher.Clear();
            polls.Clear();
            await LoadHistoryAsync();
        }

        // Called by the HomePage when the server is back after being offline.
        public Task ReloadAsync()
        {
            return ReloadChatAsync();
        }

        private void OnConnectionLost()
        {
            MainThread.BeginInvokeOnMainThread(ShowConnectionLost);
        }

        private void ShowConnectionLost()
        {
            if (UserSession.SessionToken != null)
                AddItem(new SystemMessage("Server offline. Text messages now go straight to people in this chat who are on the same Wi-Fi."));
            else
                AddItem(new SystemMessage("Connection to the server was lost. Log out and log in again."));
        }

        private async Task ChatWasDeletedAsync()
        {
            await DisplayAlert("Chat deleted", "This chat was deleted.", "OK");
            RaiseClosed();
        }

        // =================== LINES FROM THE SERVER ===================

        // Every line from the server arrives here (the HomePage passes it on, on the main thread).
        // The second part of every line is the chat number; lines of other chats are ignored.
        public void HandleLine(string line)
        {
            if (line.StartsWith("TYP|"))
                OnTypingLine(line.Split('|', 3));
            else if (line.StartsWith("SEEN|"))
                OnSeenLine(line.Split('|', 4));
            else if (line.StartsWith("DEL|"))
                OnDeleteLine(line.Split('|', 3));
            else if (line.StartsWith("GONE|"))
                OnGoneLine(line.Split('|', 2));
            else if (line.StartsWith("TTL|"))
                OnTimerLine(line.Split('|', 3));
            else if (line.StartsWith("ONCE|") || line.StartsWith("HISTONCE|"))
                OnViewOnceLine(line.Split('|', 5), line.StartsWith("ONCE|"));
            else if (line.StartsWith("VIEWED|"))
                OnViewedLine(line.Split('|', 4));
            else if (line.StartsWith("KEYS|"))
                OnKeysLine(line.Split('|', 2));
            else if (line.StartsWith("GUPD|"))
                OnGroupUpdateLine(line.Split('|', 2));
            else if (line.StartsWith("POLL|") || line.StartsWith("HISTPOLL|"))
                OnPollLine(line.Split('|', 5));
            else if (line.StartsWith("PVOTE|"))
                OnVoteLine(line.Split('|'));
            else if (line.StartsWith("MSG|") || line.StartsWith("HIST|"))
                OnTextLine(line.Split('|', 5), line.StartsWith("MSG|"));
            else if (line.StartsWith("IMG|") || line.StartsWith("HISTIMG|"))
                OnPhotoLine(line.Split('|', 5), line.StartsWith("IMG|"));
            else if (line.StartsWith("HISTPHOTO|"))
                OnHistoryPhotoLine(line.Split('|', 4));
            else if (line.StartsWith("GIF|") || line.StartsWith("HISTGIF|"))
                OnGifLine(line.Split('|', 5), line.StartsWith("GIF|"));
            else if (line.StartsWith("SENDERR|"))
                OnSendErrorLine(line.Split('|', 3));
        }

        // SENDERR|chat|reason : the server did NOT save or send something I sent in this chat.
        private void OnSendErrorLine(string[] f)
        {
            if (!IsThisChat(f, 3))
                return;
            AddItem(new SystemMessage("⚠ Not sent: " + f[2]));
        }

        // Is this line about this chat? (parts[1] is the chat number)
        private bool IsThisChat(string[] parts, int length)
        {
            return parts.Length == length && parts[1] == conversationId.ToString();
        }

        // The message on screen with this number, or null.
        private ChatItem FindItem(long id)
        {
            foreach (ChatItem item in items)
            {
                if (item.Id == id)
                    return item;
            }
            return null;
        }

        // TYP|chat|user : somebody is typing
        private void OnTypingLine(string[] parts)
        {
            if (IsThisChat(parts, 3))
                ShowTyping(parts[2]);
        }

        // SEEN|chat|user|lastMessageId : somebody read the chat up to that message
        private void OnSeenLine(string[] parts)
        {
            long last;
            if (!IsThisChat(parts, 4) || !long.TryParse(parts[3], out last))
                return;

            string user = parts[2];
            if (!lastRead.ContainsKey(user) || last > lastRead[user])
                lastRead[user] = last;
            RefreshSeen();
        }

        // DEL|chat|messageId : a message was deleted
        private void OnDeleteLine(string[] parts)
        {
            long id;
            if (!IsThisChat(parts, 3) || !long.TryParse(parts[2], out id))
                return;

            ChatItem gone = FindItem(id);
            if (gone != null)
            {
                items.Remove(gone);
                RecomputeRuns();
                RefreshSeen();
            }
        }

        // GONE|chat : the whole chat was deleted
        private void OnGoneLine(string[] parts)
        {
            if (IsThisChat(parts, 2))
            {
                Task show = ChatWasDeletedAsync();
            }
        }

        // TTL|chat|seconds : somebody changed the disappearing-messages timer
        private void OnTimerLine(string[] parts)
        {
            int seconds;
            if (IsThisChat(parts, 3) && int.TryParse(parts[2], out seconds))
                ApplyTimer(seconds, true);
        }

        // ONCE|chat|id|sender|pending : a view-once photo (the photo itself is only sent when it is opened)
        private void OnViewOnceLine(string[] parts, bool live)
        {
            long id;
            if (!IsThisChat(parts, 5) || !long.TryParse(parts[2], out id))
                return;

            ViewOnceMessage once = new ViewOnceMessage(parts[3], id, parts[4]);
            AddItem(once);
            if (live && !once.IsMine)
                ReadNewMessage();
        }

        // VIEWED|chat|id|user : somebody opened a view-once photo
        private void OnViewedLine(string[] parts)
        {
            long id;
            if (!IsThisChat(parts, 4) || !long.TryParse(parts[2], out id))
                return;

            ViewOnceMessage photo = FindItem(id) as ViewOnceMessage;
            bool me = string.Equals(parts[3], UserSession.Username, StringComparison.OrdinalIgnoreCase);
            if (photo != null && (photo.IsMine || me))
                photo.MarkOpened();
        }

        // KEYS|chat : somebody locked a copy of this chat's key for me, or the group got a new key
        // (somebody left). Load the chat again, so the new key is fetched and every message can be opened.
        private void OnKeysLine(string[] parts)
        {
            if (IsThisChat(parts, 2))
            {
                Task reload = ReloadChatAsync();
            }
        }

        // GUPD|chat : the group's name or picture changed
        private void OnGroupUpdateLine(string[] parts)
        {
            if (IsThisChat(parts, 2))
            {
                Task load = LoadHeaderAsync();
            }
        }

        // POLL|chat|id|sender|ENC2:...
        private void OnPollLine(string[] parts)
        {
            long id;
            if (!IsThisChat(parts, 5) || !long.TryParse(parts[2], out id) || polls.ContainsKey(id))
                return;

            if (ChatCrypto.IsReplay(conversationId, id, parts[4]))
            {
                AddItem(new TextMessage(parts[3], id, ReplayText));
                return;
            }
            string plain = ChatCrypto.DecryptText(conversationId, parts[3], parts[4]);
            if (plain == null)
            {
                AddItem(new TextMessage(parts[3], id, LockedText));
                return;
            }

            PollMessage poll = new PollMessage(parts[3], id, plain);
            polls[id] = poll;
            AddItem(poll);
        }

        // PVOTE|chat|pollId|user|choice
        private void OnVoteLine(string[] parts)
        {
            long pollId;
            int choice;
            if (!IsThisChat(parts, 5) || !long.TryParse(parts[2], out pollId) || !int.TryParse(parts[4], out choice))
                return;
            if (polls.ContainsKey(pollId))
                polls[pollId].SetVote(parts[3], choice);
        }

        // What to show when a message can't be unlocked.
        private string CantUnlockText(string sender, string content)
        {
            if (!ChatCrypto.IsEncrypted(content))
                return UnverifiedText;   // plain text, the old ENC1 or an unencrypted photo: never shown as real
            if (ChatCrypto.IsTampered(conversationId, sender, content))
                return TamperedText;
            return LockedText;
        }

        // MSG|chat|id|sender|ENC2:...   (HIST = the same, from the history)
        private void OnTextLine(string[] parts, bool live)
        {
            long id;
            if (!IsThisChat(parts, 5) || !long.TryParse(parts[2], out id))
                return;
            string sender = parts[3];
            string content = parts[4];

            // Already on screen (sent over the local network while the server was offline)?
            if (byCipher.ContainsKey(content))
            {
                ChatItem same = byCipher[content];
                if (same.Id == 0 && id > 0)
                    same.SetId(id);   // now it has its number from the server
                return;
            }

            string plain = ChatCrypto.DecryptText(conversationId, sender, content);
            if (plain == null)
                plain = CantUnlockText(sender, content);
            else if (ChatCrypto.IsReplay(conversationId, id, content))
                plain = ReplayText;   // opens fine, but it is a copy of an older message

            TextMessage item = new TextMessage(sender, id, plain);
            byCipher[content] = item;
            AddItem(item);
            if (live && !item.IsMine)
                ReadNewMessage();
        }

        // IMG|chat|id|sender|ENC2:...   (the photo's bytes, encrypted)
        // HISTPHOTO|chat|id|sender : a photo in the history. The photo itself isn't in the line (that would make
        // the history huge): a "loading" line is shown in its place, and the photo is asked for with GETIMG.
        private void OnHistoryPhotoLine(string[] parts)
        {
            long id;
            if (!IsThisChat(parts, 4) || !long.TryParse(parts[2], out id))
                return;
            string sender = parts[3];
            TextMessage placeholder = new TextMessage(sender, id, "📷 Loading photo...");
            AddItem(placeholder);
            Task loading = LoadHistoryPhotoAsync(placeholder, sender, id);
        }

        // Asks the server for one photo and puts it where its "loading" line is.
        private async Task LoadHistoryPhotoAsync(TextMessage placeholder, string sender, long id)
        {
            ChatItem item;
            try
            {
                string reply = await UserSession.Connection.RequestAsync("GETIMG|" + conversationId + "|" + id);
                if (reply == null || !reply.StartsWith("IMGDATA|"))
                {
                    item = new TextMessage(sender, id, "[photo no longer available]");
                }
                else
                {
                    string content = reply.Substring(8);
                    byte[] bytes = ChatCrypto.DecryptBytes(conversationId, sender, content);   // null if not ENC2

                    if (bytes == null)
                        item = new TextMessage(sender, id, CantUnlockText(sender, content));
                    else if (ChatCrypto.IsReplay(conversationId, id, content))
                        item = new TextMessage(sender, id, ReplayText);
                    else
                        item = new PhotoMessage(sender, id, ChatItem.PictureFromBytes(bytes));
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                item = new TextMessage(sender, id, "[the photo couldn't be loaded]");
            }

            MainThread.BeginInvokeOnMainThread(() =>
            {
                int index = items.IndexOf(placeholder);
                if (index < 0)
                    return;   // the chat was closed or reloaded meanwhile
                item.SetNamesOn(namesOn);
                item.LoadProfile();
                items[index] = item;
                RecomputeRuns();
            });
        }

        private void OnPhotoLine(string[] parts, bool live)
        {
            long id;
            if (!IsThisChat(parts, 5) || !long.TryParse(parts[2], out id))
                return;
            string sender = parts[3];
            string content = parts[4];

            // Only an ENC2 photo is shown. An unencrypted one could come from a hacked server.
            byte[] bytes = ChatCrypto.DecryptBytes(conversationId, sender, content);

            ChatItem item;
            if (bytes == null)
                item = new TextMessage(sender, id, CantUnlockText(sender, content));
            else if (ChatCrypto.IsReplay(conversationId, id, content))
                item = new TextMessage(sender, id, ReplayText);
            else
                item = new PhotoMessage(sender, id, ChatItem.PictureFromBytes(bytes));

            AddItem(item);
            if (live && !item.IsMine)
                ReadNewMessage();
        }

        // GIF|chat|id|sender|ENC2:...   (the GIPHY link, encrypted)
        private void OnGifLine(string[] parts, bool live)
        {
            long id;
            if (!IsThisChat(parts, 5) || !long.TryParse(parts[2], out id))
                return;
            string sender = parts[3];
            string content = parts[4];

            ChatItem item;
            string url = ChatCrypto.DecryptText(conversationId, sender, content);
            if (url == null)
            {
                item = new TextMessage(sender, id, CantUnlockText(sender, content));
            }
            else if (ChatCrypto.IsReplay(conversationId, id, content))
            {
                item = new TextMessage(sender, id, ReplayText);
            }
            else
            {
                if (!IsGiphyLink(url))
                    return;
                item = new PhotoMessage(sender, id, ImageSource.FromUri(new Uri(url)));
            }

            AddItem(item);
            if (live && !item.IsMine)
                ReadNewMessage();
        }

        // A live message from somebody else while this chat is open: it has just been read.
        private void ReadNewMessage()
        {
            typingVersion++;
            SubtitleLabel.Text = baseSubtitle;   // they sent it, so they stopped typing
            Task read = MarkReadAsync();
        }

        // =================== DISAPPEARING MESSAGES ===================

        private static string TimerName(int seconds)
        {
            if (seconds == 10) return "10 seconds";
            if (seconds == 60) return "1 minute";
            if (seconds == 3600) return "1 hour";
            if (seconds == 86400) return "1 day";
            return seconds + " seconds";
        }

        // Remembers the timer, shows it under the chat name, and (when it was just changed) writes a line in the chat.
        private void ApplyTimer(int seconds, bool announce)
        {
            timer = seconds;
            if (seconds > 0)
                baseSubtitle = plainSubtitle + "  ·  ⏱ " + TimerName(seconds);
            else
                baseSubtitle = plainSubtitle;
            SubtitleLabel.Text = baseSubtitle;

            if (announce)
            {
                if (seconds > 0)
                    AddItem(new SystemMessage("Disappearing messages are on: new messages vanish after " + TimerName(seconds) + "."));
                else
                    AddItem(new SystemMessage("Disappearing messages are off."));
            }
        }

        private async Task ChooseTimerAsync()
        {
            int[] times = { 0, 10, 60, 3600, 86400 };
            string[] names = { "Off", "10 seconds", "1 minute", "1 hour", "1 day" };

            List<SheetItem> menu = new List<SheetItem>();
            for (int i = 0; i < times.Length; i++)
            {
                SheetIcon icon = SheetIcon.Timer;
                if (times[i] == 0)
                    icon = SheetIcon.Off;
                string detail = null;
                if (times[i] == timer)
                    detail = "Now";
                menu.Add(new SheetItem(names[i], icon, false, detail));
            }

            int pick = await Sheet.ShowAsync("Disappearing messages", menu);
            if (pick < 0)
                return;

            try
            {
                string reply = await UserSession.Connection.RequestAsync("SETTTL|" + conversationId + "|" + times[pick]);
                if (reply != "OK")
                    AddItem(new SystemMessage(ChatClient.ErrorText(reply)));
                // If it worked, the server sends TTL| to everybody, me too.
            }
            catch (Exception ex)
            {
                AddItem(new SystemMessage("Could not change the timer."));
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // =================== PHOTOS ===================

        // A view-once photo is asked for only now, shown on its own, and thrown away when the viewer is closed.
        public async Task OpenOncePhotoAsync(ViewOnceMessage item)
        {
            try
            {
                string reply = await UserSession.Connection.RequestAsync("VIEWONCE|" + conversationId + "|" + item.Id);
                if (reply == null || !reply.StartsWith("ONCEDATA|"))
                {
                    AddItem(new SystemMessage(ChatClient.ErrorText(reply)));
                    return;
                }

                byte[] bytes = ChatCrypto.DecryptBytes(conversationId, item.Username, reply.Substring(9));
                if (bytes == null)
                {
                    AddItem(new SystemMessage("This photo can't be unlocked on this device."));
                    return;
                }

                item.MarkOpened();
                OnceImage.Source = ChatItem.PictureFromBytes(bytes);
                OnceOverlay.IsVisible = true;
            }
            catch (Exception ex)
            {
                AddItem(new SystemMessage("Could not open the photo."));
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        private void OnOnceCloseClicked(object sender, EventArgs e)
        {
            OnceOverlay.IsVisible = false;
            OnceImage.Source = null;      // the photo is gone from memory
        }

        // The big photo viewer (tap a photo or GIF in the chat). It is made the first time it is needed.
        private Grid photoViewer;
        private Image photoViewerImage;

        public void ShowPhotoViewer(ImageSource picture)
        {
            if (picture == null)
                return;

            if (photoViewer == null)
                BuildPhotoViewer();

            photoViewerImage.Source = picture;
            photoViewer.IsVisible = true;
        }

        private void BuildPhotoViewer()
        {
            photoViewerImage = new Image();
            photoViewerImage.Aspect = Aspect.AspectFit;
            photoViewerImage.IsAnimationPlaying = true;
            photoViewerImage.Margin = new Thickness(0, 12);
            TapGestureRecognizer tap = new TapGestureRecognizer();
            tap.Tapped += OnPhotoViewerClose;   // tapping the picture also closes it
            photoViewerImage.GestureRecognizers.Add(tap);

            Button close = new Button();
            close.Text = "Close";
            close.FontAttributes = FontAttributes.Bold;
            close.TextColor = Theme.OnAccent;
            close.BackgroundColor = Theme.Accent;
            close.CornerRadius = 22;
            close.HeightRequest = 44;
            close.WidthRequest = 160;
            close.HorizontalOptions = LayoutOptions.Center;
            close.Clicked += OnPhotoViewerClose;

            photoViewer = new Grid();
            photoViewer.BackgroundColor = Color.FromArgb("#F2121110");   // a dark background in every theme
            photoViewer.Padding = new Thickness(16);
            photoViewer.IsVisible = false;
            photoViewer.RowDefinitions.Add(new RowDefinition(GridLength.Star));
            photoViewer.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            Grid.SetRowSpan(photoViewer, 4);
            photoViewer.Add(photoViewerImage, 0, 0);
            photoViewer.Add(close, 0, 1);

            Grid page = (Grid)Content;
            page.Children.Add(photoViewer);
        }

        private void OnPhotoViewerClose(object sender, EventArgs e)
        {
            photoViewer.IsVisible = false;
            photoViewerImage.Source = null;
        }

        private async void OnPhotoClicked(object sender, EventArgs e)
        {
            PhotoButton.IsEnabled = false;
            try
            {
                PickOptions options = new PickOptions();
                options.PickerTitle = "Choose a photo";
                options.FileTypes = FilePickerFileType.Images;
                FileResult file = await FilePicker.Default.PickAsync(options);
                if (file == null)
                    return;

                // Make it smaller (in the background, so the screen doesn't freeze).
                byte[] jpeg;
                using (Stream stream = await file.OpenReadAsync())
                {
                    jpeg = await Task.Run(() => ImageHelper.ShrinkToJpeg(stream));
                }

                // Look at it (and edit it) first; nothing is sent until the user presses Send.
                PhotoChoice choice = await PhotoPreviewPage.ShowAsync(Navigation, jpeg);
                if (choice == null)
                    return;

                string secret = await ChatCrypto.EncryptBytesAsync(conversationId, choice.Jpeg);
                if (secret == null)
                {
                    AddItem(new SystemMessage("Can't send yet: this chat has no encryption key on your device."));
                    return;
                }

                string command = "IMG|";
                if (choice.ViewOnce)
                    command = "IMGONCE|";
                await UserSession.Connection.SendLineAsync(command + conversationId + "|" + secret);
            }
            catch (Exception ex)
            {
                AddItem(new SystemMessage("Could not send the photo."));
                System.Diagnostics.Debug.WriteLine(ex);
            }
            finally
            {
                PhotoButton.IsEnabled = true;
            }
        }

        // =================== TYPING AND SENDING ===================

        private async void ShowTyping(string user)
        {
            try
            {
                ProfileInfo info = await ProfileCache.GetAsync(user);
                if (isGroup)
                    SubtitleLabel.Text = info.Display + " is typing...";
                else
                    SubtitleLabel.Text = "typing...";

                typingVersion++;
                int version = typingVersion;
                await Task.Delay(3500);
                if (version == typingVersion)   // nothing newer happened in the meantime
                    SubtitleLabel.Text = baseSubtitle;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // While I type, tell the others (at most once every 2 seconds).
        private async void OnEntryTextChanged(object sender, TextChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.NewTextValue))
                return;
            if ((DateTime.UtcNow - lastTypingSent).TotalSeconds < 2)
                return;

            lastTypingSent = DateTime.UtcNow;
            try
            {
                await UserSession.Connection.SendLineAsync("TYPING|" + conversationId);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // The message appears when the server sends it back (so it already has its number).
        private bool sendingText;   // true while a message is on its way (so a double click doesn't send it twice)

        private async void OnSendClicked(object sender, EventArgs e)
        {
            string text = Input.TextOf(MessageEntry);
            if (text == "" || sendingText)
                return;

            sendingText = true;
            try
            {
                if (Encoding.UTF8.GetByteCount(text) > 15000)
                {
                    AddItem(new SystemMessage("That message is too long."));
                    return;
                }

                string secret = await ChatCrypto.EncryptTextAsync(conversationId, text);
                if (secret == null)
                {
                    AddItem(new SystemMessage("Can't send yet: this chat has no encryption key on your device."));
                    return;
                }

                if (LocalNet.Offline)
                    LocalNet.SendChat(conversationId, secret);   // the server is down: straight to the people nearby
                else
                    await UserSession.Connection.SendChatAsync(conversationId, secret);

                // It went out: only now the box is emptied. If sending failed, the text stays,
                // so the user can press Send again instead of typing it all again.
                if (Input.TextOf(MessageEntry) == text)
                    MessageEntry.Text = "";
                MessageEntry.Focus();
            }
            catch (Exception ex)
            {
                AddItem(new SystemMessage("Message not sent. Check your connection and press Send again."));
                System.Diagnostics.Debug.WriteLine(ex);
            }
            finally
            {
                sendingText = false;
            }
        }

        // =================== READ RECEIPTS ===================

        // The last of MY messages that has a number up to lastId (null if there is none).
        private ChatItem LastOfMineUpTo(long lastId)
        {
            for (int i = items.Count - 1; i >= 0; i--)
            {
                ChatItem item = items[i];
                if (item.IsMine && item.Id > 0 && item.Id <= lastId)
                    return item;
            }
            return null;
        }

        // Puts each person's tiny picture under the last of MY messages that they have read.
        private async void RefreshSeen()
        {
            seenVersion++;
            int version = seenVersion;
            try
            {
                Dictionary<ChatItem, List<SeenAvatar>> perItem = new Dictionary<ChatItem, List<SeenAvatar>>();

                // A copy of the names, because lastRead may change during the awaits below.
                List<string> users = new List<string>(lastRead.Keys);
                foreach (string user in users)
                {
                    if (string.Equals(user, UserSession.Username, StringComparison.OrdinalIgnoreCase))
                        continue;

                    ChatItem target = LastOfMineUpTo(lastRead[user]);
                    if (target == null)
                        continue;

                    ProfileInfo info = await ProfileCache.GetAsync(user);
                    SeenAvatar avatar = new SeenAvatar();
                    if (string.IsNullOrEmpty(info.Display))
                        avatar.Initial = "?";
                    else
                        avatar.Initial = info.Display.Substring(0, 1).ToUpperInvariant();
                    if (info.Avatar != null)
                        avatar.Picture = ChatItem.PictureFromBytes(info.Avatar);

                    if (!perItem.ContainsKey(target))
                        perItem[target] = new List<SeenAvatar>();
                    perItem[target].Add(avatar);
                }

                if (version != seenVersion)
                    return;   // a newer refresh is already running

                foreach (ChatItem item in items)
                {
                    if (!item.IsMine)
                        continue;
                    if (perItem.ContainsKey(item))
                        item.SetSeenBy(perItem[item]);
                    else if (item.HasSeen)
                        item.SetSeenBy(new List<SeenAvatar>());
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // =================== CLICKS ON MESSAGES ===================

        // A left click on a message. Every kind of message knows what a tap does (TextMessage: nothing,
        // PhotoMessage: open it big, ViewOnceMessage: open it once, PollMessage: vote). No "if photo / if poll" here.
        private async void OnBubbleTapped(object sender, EventArgs e)
        {
            BindableObject bubble = (BindableObject)sender;
            ChatItem item = bubble.BindingContext as ChatItem;
            if (item != null)
                await item.OnTappedAsync(this);
        }

        // Each message bubble gets a right-click menu (the themed pop-up from Sheet.cs).
        // Bubbles are reused while scrolling, so the right-click listener is added only once per bubble,
        // and the message is read from the bubble at the moment of the click.
        private void OnBubbleContextChanged(object sender, EventArgs e)
        {
            Border border = sender as Border;
            if (border == null)
                return;

            foreach (IGestureRecognizer gesture in border.GestureRecognizers)
            {
                TapGestureRecognizer tap = gesture as TapGestureRecognizer;
                if (tap != null && tap.Buttons == ButtonsMask.Secondary)
                    return;   // this bubble already has one
            }

            TapGestureRecognizer rightClick = new TapGestureRecognizer();
            rightClick.Buttons = ButtonsMask.Secondary;
            rightClick.Tapped += OnBubbleRightClicked;
            border.GestureRecognizers.Add(rightClick);
        }

        private async void OnBubbleRightClicked(object sender, TappedEventArgs e)
        {
            BindableObject bubble = (BindableObject)sender;
            ChatItem item = bubble.BindingContext as ChatItem;
            if (item != null && !item.IsSystem)
                await ShowMessageMenuAsync(item);
        }

        private async Task ShowMessageMenuAsync(ChatItem item)
        {
            const int RemindMe = 0, RemindAll = 1, Delete = 2;
            List<SheetItem> menu = new List<SheetItem>();
            List<int> actions = new List<int>();   // what each row of the menu does

            if (item.CanRemind)
            {
                menu.Add(new SheetItem("Remind me...", SheetIcon.Bell));
                actions.Add(RemindMe);
                if (isGroup)
                    menu.Add(new SheetItem("Remind the whole group...", SheetIcon.Group));
                else
                    menu.Add(new SheetItem("Remind both of us...", SheetIcon.Person));
                actions.Add(RemindAll);
            }
            if (item.IsMine)
            {
                menu.Add(new SheetItem("Delete message", SheetIcon.Trash, true, "Deleted for everyone"));
                actions.Add(Delete);
            }
            if (menu.Count == 0)
                return;

            // The title is the start of the message, so you can see which one you clicked.
            string title = item.MenuTitle;
            if (string.IsNullOrWhiteSpace(title))
                title = "Message";

            int pick = await Sheet.ShowAsync(title, menu);
            if (pick < 0)
                return;

            if (actions[pick] == RemindMe)
                await RemindAsync(item, false);
            else if (actions[pick] == RemindAll)
                await RemindAsync(item, true);
            else if (actions[pick] == Delete)
                await DeleteMessageAsync(item);
        }

        private async Task DeleteMessageAsync(ChatItem item)
        {
            if (item.Id <= 0)
                return;
            try
            {
                string reply = await UserSession.Connection.RequestAsync("DELMSG|" + conversationId + "|" + item.Id);
                if (reply != "OK")
                    AddItem(new SystemMessage(ChatClient.ErrorText(reply)));
                // If it worked, the server sends DEL| and the message disappears.
            }
            catch (Exception ex)
            {
                AddItem(new SystemMessage("Could not delete the message."));
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // Tap somebody's picture or name next to a message: opens their profile (mine opens my own).
        private async void OnPersonTapped(object sender, EventArgs e)
        {
            BindableObject view = (BindableObject)sender;
            ChatItem item = view.BindingContext as ChatItem;
            if (item == null || item.IsSystem || string.IsNullOrEmpty(item.Username))
                return;

            if (item.IsMine)
                await Navigation.PushAsync(new ProfilePage(null, false));
            else
                await Navigation.PushAsync(new ProfilePage(item.Username, false));
        }

        // =================== THE MENU AT THE TOP ===================

        // The three-dots button at the top right: the themed pop-up menu (Sheet.cs).
        private async void OnMenuClicked(object sender, EventArgs e)
        {
            const int MenuPoll = 0, MenuInfo = 1, MenuTimer = 2, MenuCode = 3, MenuDelete = 4;

            List<SheetItem> menu = new List<SheetItem>();
            menu.Add(new SheetItem("New poll", SheetIcon.Poll));
            if (isGroup)
                menu.Add(new SheetItem("Group info", SheetIcon.Group));
            else
                menu.Add(new SheetItem("View profile", SheetIcon.Person));
            if (timer > 0)
                menu.Add(new SheetItem("Disappearing messages", SheetIcon.Timer, false, "On  ·  " + TimerName(timer)));
            else
                menu.Add(new SheetItem("Disappearing messages", SheetIcon.Timer, false, "Off"));
            menu.Add(new SheetItem("Security code", SheetIcon.Lock, false, "Check the encryption"));
            if (isGroup)
                menu.Add(new SheetItem("Delete group", SheetIcon.Trash, true));
            else
                menu.Add(new SheetItem("Delete chat", SheetIcon.Trash, true));

            int choice = await Sheet.ShowAsync(TitleLabel.Text, menu);

            if (choice == MenuPoll)
                await CreatePollAsync();
            else if (choice == MenuInfo)
                await OpenInfoAsync();
            else if (choice == MenuTimer)
                await ChooseTimerAsync();
            else if (choice == MenuCode)
                await ShowSecurityCodeAsync();
            else if (choice == MenuDelete)
                await DeleteThisChatAsync();
        }

        // A member's public key changed since this phone last saw it. Usually they reinstalled the app or use a
        // new phone, but it could also be the server swapping the key. The warning shows every time the chat
        // opens, until the user compares the security code and confirms it.
        private HashSet<string> warned = new HashSet<string>();   // each warning once per time the page is open

        private void ShowKeyWarnings()
        {
            List<string> changed = ChatCrypto.UnconfirmedIn(conversationId);
            foreach (string name in changed)
            {
                if (!warned.Add("changed:" + name))
                    continue;
                AddItem(new SystemMessage("🔐 " + name + "'s security code changed. This happens when they reinstall the app or use a new device. " +
                    "Until you check it, new chat keys are not shared with them. Compare the code: ⋮ → Security code."));
            }

            // A first key that was never checked: it is used, but the user is told it isn't verified yet.
            List<string> notVerified = ChatCrypto.NotVerifiedIn(conversationId);
            foreach (string name in notVerified)
            {
                if (!warned.Add("new:" + name))
                    continue;
                AddItem(new SystemMessage("🔓 " + name + "'s security code is not verified yet. Messages are encrypted, but to be sure " +
                    "nobody (not even the server) is in the middle, compare the code once: ⋮ → Security code."));
            }

            if (!SecureSettings.Available && warned.Add("storage"))
                AddItem(new SystemMessage("⚠ This device's secure storage isn't working, so trusted keys and the server's " +
                    "certificate are only remembered until the app closes."));

            // A new, unverified contact: besides the line in the chat, ask once (ever) with a pop-up.
            if (notVerified.Count > 0)
            {
                string key = "zypher_asked_verify_" + UserSession.Username + "_" + notVerified[0];
                if (SecureSettings.Get(key) == "")
                {
                    SecureSettings.Set(key, "1");
                    Task asking = AskToVerifyAsync(notVerified[0]);
                }
            }
        }

        private async Task AskToVerifyAsync(string name)
        {
            bool now = await DisplayAlert("New contact: " + name,
                "This is the first time you chat with " + name + ". Their key is not verified yet. Compare the security " +
                "code with them (in person or on a call) to be sure nobody, not even the server, is in the middle.",
                "Compare now", "Later");
            if (now)
                await ShowSecurityCodeAsync();
        }

        // Shows the security code(s) of this chat, to compare with the other person in person or on a call.
        private async Task ShowSecurityCodeAsync()
        {
            List<string> codes;
            try
            {
                codes = await ChatCrypto.GetSafetyNumbersAsync(conversationId);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                codes = new List<string>();
            }
            ShowKeyWarnings();

            if (codes.Count == 0)
            {
                await DisplayAlert("Security code", "The other members don't have encryption keys yet.", "OK");
                return;
            }

            string text = "Compare this with the other person, in person or on a call. If both phones show the same " +
                "numbers, your messages are locked only for each other: nobody in the middle, not even the server, can read them.\n\n" +
                string.Join("\n\n", codes);
            await DisplayAlert("Security code", text, "OK");

            // Members whose key changed or was never verified: confirm only if the code really matched.
            List<string> changed = ChatCrypto.UnconfirmedIn(conversationId);
            changed.AddRange(ChatCrypto.NotVerifiedIn(conversationId));
            foreach (string name in changed)
            {
                bool same = await DisplayAlert("Confirm " + name,
                    "Did " + name + "'s phone show exactly the same code as yours?",
                    "Yes, it matches", "Not now");
                if (same)
                {
                    ChatCrypto.ConfirmKey(name);
                    AddItem(new SystemMessage("\u2705 You confirmed " + name + "'s security code."));
                }
            }
            if (changed.Count > 0)
            {
                try
                {
                    await ChatCrypto.GetChatKeyAsync(conversationId, true);   // give the chat key to the confirmed members
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(ex);
                }
            }
        }

        private async Task DeleteThisChatAsync()
        {
            bool sure;
            if (isGroup)
                sure = await DisplayAlert("Delete group",
                    "If you delete this group you will be removed from it. It is only deleted for you; the other members keep the group.",
                    "Delete", "Cancel");
            else
                sure = await DisplayAlert("Delete chat",
                    "This permanently deletes the chat and all of its messages for everyone. It can't be undone.",
                    "Delete", "Cancel");
            if (!sure)
                return;

            try
            {
                string command;
                if (isGroup)
                    command = "LEAVEGROUP|" + conversationId;
                else
                    command = "DELCHAT|" + conversationId;

                string reply = await UserSession.Connection.RequestAsync(command);
                if (reply == "OK")
                    RaiseClosed();
                else
                    await DisplayAlert("Could not delete", ChatClient.ErrorText(reply), "OK");
            }
            catch (Exception ex)
            {
                await DisplayAlert("Could not delete", "Could not reach the server.", "OK");
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // Tap the name or picture at the top: the profile (direct chat) or the group info (group).
        private async void OnHeaderTapped(object sender, EventArgs e)
        {
            await OpenInfoAsync();
        }

        private async Task OpenInfoAsync()
        {
            if (isGroup)
                await Navigation.PushAsync(new GroupPage(conversationId));
            else if (!string.IsNullOrEmpty(otherUser))
                await Navigation.PushAsync(new ProfilePage(otherUser, false));
        }

        private void OnBackClicked(object sender, EventArgs e)
        {
            RaiseClosed();
        }

        // =================== REMINDERS ===================

        // Right-click a message -> "Remind me..." -> pick when. The server keeps the reminder (encrypted)
        // and sends it back at that time (RMD|...), to me or to everybody in the chat.
        private async Task RemindAsync(ChatItem item, bool everyone)
        {
            if (LocalNet.Offline)
            {
                AddItem(new SystemMessage("Reminders need the server. Try again when it's back."));
                return;
            }

            DateTime when = await PickReminderTimeAsync();
            if (when == DateTime.MinValue)
                return;   // cancelled

            string who = item.DisplayName;
            if (item.IsMine)
                who = "You";
            string text = who + ": " + item.Text;
            if (text.Length > 300)
                text = text.Substring(0, 300) + "...";

            try
            {
                string secret = await ChatCrypto.EncryptTextAsync(conversationId, text);
                if (secret == null)
                {
                    AddItem(new SystemMessage("This chat has no encryption key on your device yet."));
                    return;
                }

                // The time is sent as "Unix time": seconds since 1.1.1970.
                long unix = new DateTimeOffset(when).ToUnixTimeSeconds();
                string forEveryone = "0";
                if (everyone)
                    forEveryone = "1";

                string reply = await UserSession.Connection.RequestAsync(
                    "REMIND|" + conversationId + "|" + unix + "|" + forEveryone + "|" + secret);
                if (!reply.StartsWith("OK"))
                {
                    AddItem(new SystemMessage(ChatClient.ErrorText(reply)));
                    return;
                }

                string note = "⏰ Reminder set for " + when.ToString("ddd d MMM, HH:mm", CultureInfo.InvariantCulture);
                if (everyone && isGroup)
                    note = note + " (for the whole group)";
                else if (everyone)
                    note = note + " (for both of you)";
                AddItem(new SystemMessage(note));
            }
            catch (Exception ex)
            {
                AddItem(new SystemMessage("Could not set the reminder."));
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // Shows the times to choose from. Returns DateTime.MinValue if the user cancelled.
        private async Task<DateTime> PickReminderTimeAsync()
        {
            DateTime now = DateTime.Now;
            List<string> texts = new List<string>();
            List<DateTime> times = new List<DateTime>();

            texts.Add("In 1 hour");
            times.Add(now.AddHours(1));
            if (now.Hour < 19)
            {
                texts.Add("This evening at 20:00");
                times.Add(now.Date.AddHours(20));
            }
            texts.Add("Tomorrow at 08:00");
            times.Add(now.Date.AddDays(1).AddHours(8));
            texts.Add("Tomorrow at 16:00");
            times.Add(now.Date.AddDays(1).AddHours(16));
            texts.Add("In 1 week");
            times.Add(now.AddDays(7));

            List<SheetItem> menu = new List<SheetItem>();
            foreach (string text in texts)
                menu.Add(new SheetItem(text, SheetIcon.Clock));
            menu.Add(new SheetItem("Pick a day and time...", SheetIcon.Calendar));

            int pick = await Sheet.ShowAsync("Remind when?", menu);
            if (pick < 0)
                return DateTime.MinValue;
            if (pick < times.Count)
                return times[pick];

            // The last row: the user writes the time.
            string typed = await Sheet.AskAsync("Remind when?",
                "Write a day and time like 25/11 18:30, or only a time like 18:30.", "Set", "25/11 18:30", 16);
            if (string.IsNullOrWhiteSpace(typed))
                return DateTime.MinValue;

            DateTime when = ParseReminderTime(typed.Trim(), now);
            if (when <= now)
            {
                await DisplayAlert("Remind when?", "I couldn't read that time. Try something like 25/11 18:30.", "OK");
                return DateTime.MinValue;
            }
            return when;
        }

        // "18:30" = today (or tomorrow if that time already passed), "25/11 18:30" = this year (or next year),
        // "25/11/2027 18:30" = exactly that. Returns DateTime.MinValue if the text can't be read.
        private static DateTime ParseReminderTime(string text, DateTime now)
        {
            CultureInfo culture = CultureInfo.InvariantCulture;
            DateTime result;

            string[] timeOnly = { "H:mm", "HH:mm" };
            if (DateTime.TryParseExact(text, timeOnly, culture, DateTimeStyles.None, out result))
            {
                DateTime today = now.Date.Add(result.TimeOfDay);
                if (today > now)
                    return today;
                return today.AddDays(1);
            }

            string[] dayAndTime = { "d/M H:mm", "d/M HH:mm", "dd/MM H:mm", "dd/MM HH:mm" };
            if (DateTime.TryParseExact(text, dayAndTime, culture, DateTimeStyles.None, out result))
            {
                DateTime thisYear = new DateTime(now.Year, result.Month, result.Day, result.Hour, result.Minute, 0);
                if (thisYear > now)
                    return thisYear;
                return thisYear.AddYears(1);
            }

            string[] full = { "d/M/yyyy H:mm", "d/M/yyyy HH:mm", "dd/MM/yyyy HH:mm", "d/M/yy H:mm" };
            if (DateTime.TryParseExact(text, full, culture, DateTimeStyles.None, out result))
                return result;

            return DateTime.MinValue;
        }

        // =================== POLLS ===================

        private async Task CreatePollAsync()
        {
            if (LocalNet.Offline)
            {
                AddItem(new SystemMessage("Polls need the server. Try again when it's back."));
                return;
            }

            string question = await Sheet.AskAsync("New poll", "What do you want to ask?", "Next", "Where do we meet?", 120);
            if (string.IsNullOrWhiteSpace(question))
                return;

            string answers = await Sheet.AskAsync("New poll", "The answers, separated by commas (2 to 10).", "Send", "Mall, Park, Cinema", 400);
            if (string.IsNullOrWhiteSpace(answers))
                return;

            // The answers: without spaces at the ends, no empty ones, no repeats, at most 10.
            List<string> options = new List<string>();
            string[] parts = answers.Split(',');
            foreach (string part in parts)
            {
                string option = part.Replace('\n', ' ').Trim();
                if (option.Length > 0 && !options.Contains(option) && options.Count < 10)
                    options.Add(option);
            }
            if (options.Count < 2)
            {
                await DisplayAlert("New poll", "A poll needs at least 2 answers.", "OK");
                return;
            }

            try
            {
                // The poll is one text: the question, then one answer per line. It is encrypted like a message.
                string plain = question.Replace('\n', ' ').Trim() + "\n" + string.Join("\n", options);
                string secret = await ChatCrypto.EncryptTextAsync(conversationId, plain);
                if (secret == null)
                {
                    AddItem(new SystemMessage("This chat has no encryption key on your device yet."));
                    return;
                }

                string reply = await UserSession.Connection.RequestAsync("POLL|" + conversationId + "|" + secret);
                if (reply != "OK")
                    AddItem(new SystemMessage(ChatClient.ErrorText(reply)));
                // If it worked, the server sends POLL| to everybody, me too.
            }
            catch (Exception ex)
            {
                AddItem(new SystemMessage("Could not send the poll."));
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        public async Task VoteAsync(PollMessage poll)
        {
            if (poll.Id <= 0)
                return;
            if (LocalNet.Offline)
            {
                AddItem(new SystemMessage("Voting needs the server. Try again when it's back."));
                return;
            }

            int mine = poll.MyVote;
            List<SheetItem> menu = new List<SheetItem>();
            for (int i = 0; i < poll.OptionCount; i++)
            {
                if (i == mine)
                    menu.Add(new SheetItem(poll.OptionAt(i), SheetIcon.RadioOn, false, "Your vote"));
                else
                    menu.Add(new SheetItem(poll.OptionAt(i), SheetIcon.Radio));
            }

            int choice = await Sheet.ShowAsync(poll.Question, menu);
            if (choice < 0)
                return;

            try
            {
                string reply = await UserSession.Connection.RequestAsync("VOTE|" + conversationId + "|" + poll.Id + "|" + choice);
                if (reply != "OK")
                    AddItem(new SystemMessage(ChatClient.ErrorText(reply)));
                // If it worked, everybody (me too) gets PVOTE| and the counts update.
            }
            catch (Exception ex)
            {
                AddItem(new SystemMessage("Could not vote."));
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // =================== THE LIST ===================

        private void AddItem(ChatItem item)
        {
            item.SetNamesOn(namesOn);
            item.LoadProfile();
            items.Add(item);
            RecomputeRuns();
            MessagesView.ScrollTo(items.Count - 1, -1, ScrollToPosition.End, false);   // scroll to the new message
            if (item.IsMine)
                RefreshSeen();
        }

        // In a run of messages from the same person, only the last one shows the picture.
        private void RecomputeRuns()
        {
            for (int i = 0; i < items.Count; i++)
            {
                ChatItem item = items[i];
                bool last = true;
                if (i + 1 < items.Count)
                {
                    ChatItem next = items[i + 1];
                    if (!item.IsSystem && !next.IsSystem &&
                        string.Equals(item.Username, next.Username, StringComparison.OrdinalIgnoreCase))
                        last = false;
                }
                item.IsLastInRun = last;
            }
        }
    }

    // ===================== MAKING PHOTOS SMALLER =====================
    // At most 1024 pixels on the long side, saved as JPEG (SkiaSharp is a library for working with pictures).
    public static class ImageHelper
    {
        public static byte[] ShrinkToJpeg(Stream input)
        {
            return ShrinkToJpeg(input, 1024, 75);
        }

        public static byte[] ShrinkToJpeg(Stream input, int maxSide, int quality)
        {
            byte[] raw;
            using (MemoryStream copy = new MemoryStream())
            {
                input.CopyTo(copy);
                raw = copy.ToArray();
            }

            using (SKData data = SKData.CreateCopy(raw))
            using (SKCodec codec = SKCodec.Create(data))
            {
                if (codec == null)
                    throw new InvalidDataException("Not a picture.");
                SKEncodedOrigin origin = codec.EncodedOrigin;

                using (SKBitmap decoded = SKBitmap.Decode(codec))
                {
                    if (decoded == null)
                        throw new InvalidDataException("Not a picture.");

                    // Phones save which way is "up" in the file: turn the picture the right way round.
                    using (SKBitmap upright = Orient(decoded, origin))
                    {
                        float scale = Math.Min(1f, maxSide / (float)Math.Max(upright.Width, upright.Height));
                        int w = Math.Max(1, (int)(upright.Width * scale));
                        int h = Math.Max(1, (int)(upright.Height * scale));

                        // Shrink with a smooth filter.
                        SKBitmap resized = upright.Resize(new SKImageInfo(w, h),
                            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                        if (resized == null)
                            resized = upright.Copy();

                        using (resized)
                        using (SKSurface surface = SKSurface.Create(new SKImageInfo(resized.Width, resized.Height)))
                        {
                            // Paint onto white (JPEG has no transparency), then save as JPEG.
                            surface.Canvas.Clear(SKColors.White);
                            surface.Canvas.DrawBitmap(resized, 0, 0);
                            using (SKImage image = surface.Snapshot())
                            using (SKData encoded = image.Encode(SKEncodedImageFormat.Jpeg, quality))
                            {
                                return encoded.ToArray();
                            }
                        }
                    }
                }
            }
        }

        private static SKBitmap Orient(SKBitmap src, SKEncodedOrigin origin)
        {
            if (origin == SKEncodedOrigin.BottomRight)
                return Rotate(src, 180);
            if (origin == SKEncodedOrigin.RightTop)
                return Rotate(src, 90);
            if (origin == SKEncodedOrigin.LeftBottom)
                return Rotate(src, 270);
            return src.Copy();
        }

        private static SKBitmap Rotate(SKBitmap src, int degrees)
        {
            SKBitmap dst;
            if (degrees == 180)
                dst = new SKBitmap(src.Width, src.Height);
            else
                dst = new SKBitmap(src.Height, src.Width);   // 90 or 270: width and height swap

            using (SKCanvas canvas = new SKCanvas(dst))
            {
                canvas.Clear();
                if (degrees == 90)
                {
                    canvas.Translate(dst.Width, 0);
                    canvas.RotateDegrees(90);
                }
                else if (degrees == 180)
                {
                    canvas.Translate(dst.Width, dst.Height);
                    canvas.RotateDegrees(180);
                }
                else
                {
                    canvas.Translate(0, dst.Height);
                    canvas.RotateDegrees(270);
                }
                canvas.DrawBitmap(src, 0, 0);
            }
            return dst;
        }
    }

    // ===================== THE CHAT WALLPAPER =====================
    // Small outlined shapes in a staggered grid, in a very light version of the theme's accent color.
    // IDrawable = "something that can draw itself" - a GraphicsView calls Draw whenever it needs to.
    public class PatternDrawable : IDrawable
    {
        // Puts the wallpaper behind a list (whether or not the XAML already has a GraphicsView for it).
        public static void AddBehind(View anchor)
        {
            Grid grid = anchor.Parent as Grid;
            if (grid == null)
                return;

            foreach (IView child in grid.Children)
            {
                GraphicsView existing = child as GraphicsView;
                if (existing != null)
                {
                    existing.Drawable = new PatternDrawable();
                    return;
                }
            }

            GraphicsView view = new GraphicsView();
            view.Drawable = new PatternDrawable();
            view.InputTransparent = true;
            Grid.SetRow(view, Grid.GetRow(anchor));
            Grid.SetColumn(view, Grid.GetColumn(anchor));
            grid.Children.Insert(0, view);   // position 0 = behind everything else
        }

        public void Draw(ICanvas canvas, RectF rect)
        {
            float cell = 72f;

            canvas.StrokeColor = Theme.Accent.WithAlpha(0.08f);
            canvas.StrokeSize = 1.4f;
            canvas.StrokeLineCap = LineCap.Round;

            int rows = (int)(rect.Height / cell) + 2;
            int cols = (int)(rect.Width / cell) + 2;

            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    float x = c * cell + 18f;
                    if (r % 2 == 1)
                        x = x + cell / 2f;   // every second row is moved half a cell
                    float y = r * cell + 18f;

                    int shape = (r * 3 + c) % 4;
                    if (shape == 0)
                    {
                        canvas.DrawCircle(x, y, 5f);
                    }
                    else if (shape == 1)
                    {
                        // a plus
                        canvas.DrawLine(x - 5f, y, x + 5f, y);
                        canvas.DrawLine(x, y - 5f, x, y + 5f);
                    }
                    else if (shape == 2)
                    {
                        // a diamond = a small square turned 45 degrees
                        canvas.SaveState();
                        canvas.Translate(x, y);
                        canvas.Rotate(45f);
                        canvas.DrawRoundedRectangle(-4f, -4f, 8f, 8f, 2f);
                        canvas.RestoreState();
                    }
                    else
                    {
                        // a triangle
                        PathF path = new PathF();
                        path.MoveTo(x, y - 6f);
                        path.LineTo(x + 6f, y + 5f);
                        path.LineTo(x - 6f, y + 5f);
                        path.Close();
                        canvas.DrawPath(path);
                    }
                }
            }
        }
    }
}
