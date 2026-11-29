using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Controls.Shapes;
using Microsoft.Maui.Graphics;
using Colors = Microsoft.Maui.Graphics.Colors;

namespace Zypher
{
    // One message that can be searched.
    public class SearchMessage
    {
        public long Id { get; }
        public string Sender { get; }
        public DateTime Time { get; }
        public string Text { get; }

        public SearchMessage(long id, string sender, DateTime time, string text)
        {
            Id = id;
            Sender = sender;
            Time = time;
            Text = text;
        }
    }

    // One row in the results.
    public class SearchResult
    {
        public string Header { get; set; } = "";
        public string Snippet { get; set; } = "";
    }

    // Search inside one chat.
    //
    // The server can't search: it only has encrypted text. So the app downloads the encrypted messages
    // (SEARCHDATA), unlocks them here with the chat key, and builds a small search index in memory:
    //
    //   1. Inverted index: every word -> the messages that have it   ("park" -> {12, 40, 41})
    //   2. All the words, sorted. A search word is the START of a word ("par" finds "park", "party"),
    //      so a binary search finds where the words starting with it begin in the sorted array,
    //      and they all come one after the other from there.
    //   3. With several search words, a message must have all of them (the sets are intersected).
    public class SearchPage : ContentPage
    {
        private int conversationId;

        // The messages, newest first (the server sends them like that).
        private List<SearchMessage> messages = new List<SearchMessage>();

        // word -> the positions (in 'messages') of the messages that have this word.
        private Dictionary<string, List<int>> index = new Dictionary<string, List<int>>();

        // All the words of the index, sorted, for the binary search.
        private string[] words = new string[0];

        // username -> the name to show ("You", the display name...).
        private Dictionary<string, string> names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private ObservableCollection<SearchResult> results = new ObservableCollection<SearchResult>();
        private Entry box = new Entry();
        private Label status = new Label();
        private bool loaded;
        private int searchVersion;

        public SearchPage(int conversationId, string chatTitle)
        {
            this.conversationId = conversationId;
            NavigationPage.SetHasNavigationBar(this, false);
            this.SetDynamicResource(BackgroundColorProperty, "Bg");

            // The top: a back arrow and the title.
            Button back = new Button();
            back.Text = "←";
            back.FontSize = 20;
            back.WidthRequest = 44;
            back.HeightRequest = 44;
            back.Padding = 0;
            back.CornerRadius = 12;
            back.BorderWidth = 1;
            back.BackgroundColor = Colors.Transparent;
            back.SetDynamicResource(Button.TextColorProperty, "Accent");
            back.SetDynamicResource(Button.BorderColorProperty, "Line");
            back.Clicked += OnBackClicked;

            Label title = new Label();
            title.Text = "Search in " + chatTitle;
            title.FontSize = 17;
            title.FontAttributes = FontAttributes.Bold;
            title.VerticalOptions = LayoutOptions.Center;
            title.SetDynamicResource(Label.TextColorProperty, "Text");

            Grid header = new Grid();
            header.Padding = new Thickness(14, 12);
            header.ColumnSpacing = 12;
            header.SetDynamicResource(VisualElement.BackgroundColorProperty, "Surface");
            header.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            header.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            header.Add(back, 0, 0);
            header.Add(title, 1, 0);

            // The search box.
            box.Placeholder = "Search messages";
            box.HeightRequest = 46;
            box.BackgroundColor = Colors.Transparent;
            box.SetDynamicResource(Entry.TextColorProperty, "Text");
            box.SetDynamicResource(Entry.PlaceholderColorProperty, "Faint");
            box.TextChanged += OnSearchTextChanged;

            Border boxFrame = new Border();
            boxFrame.StrokeThickness = 1;
            boxFrame.StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(12) };
            boxFrame.Padding = new Thickness(14, 0);
            boxFrame.Margin = new Thickness(14, 14, 14, 0);
            boxFrame.Content = box;
            boxFrame.SetDynamicResource(VisualElement.BackgroundColorProperty, "Surface");
            boxFrame.SetDynamicResource(Border.StrokeProperty, "LineBrush");

            status.FontSize = 13;
            status.Margin = new Thickness(18, 8);
            status.SetDynamicResource(Label.TextColorProperty, "Muted");
            status.Text = "Unlocking messages...";

            // The results. The DataTemplate says how to build the view of one row (MakeResultRow).
            CollectionView list = new CollectionView();
            list.ItemsSource = results;
            list.SelectionMode = SelectionMode.None;
            list.ItemTemplate = new DataTemplate(MakeResultRow);

            Grid root = new Grid();
            root.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            root.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            root.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            root.RowDefinitions.Add(new RowDefinition(GridLength.Star));
            root.Add(header, 0, 0);
            root.Add(boxFrame, 0, 1);
            root.Add(status, 0, 2);
            root.Add(list, 0, 3);
            Content = root;
        }

        // One row of the results: who and when, then a piece of the message, then a thin line.
        private object MakeResultRow()
        {
            Label head = new Label();
            head.FontSize = 12;
            head.SetDynamicResource(Label.TextColorProperty, "Muted");
            head.SetBinding(Label.TextProperty, "Header");     // shows the Header of the SearchResult

            Label snippet = new Label();
            snippet.FontSize = 15;
            snippet.SetDynamicResource(Label.TextColorProperty, "Text");
            snippet.SetBinding(Label.TextProperty, "Snippet");

            BoxView line = new BoxView();
            line.HeightRequest = 1;
            line.Margin = new Thickness(0, 10, 0, 0);
            line.SetDynamicResource(BoxView.ColorProperty, "Line");

            VerticalStackLayout row = new VerticalStackLayout();
            row.Padding = new Thickness(18, 10, 18, 0);
            row.Spacing = 3;
            row.Children.Add(head);
            row.Children.Add(snippet);
            row.Children.Add(line);
            return row;
        }

        private async void OnBackClicked(object sender, EventArgs e)
        {
            await Navigation.PopAsync();
        }

        protected override async void OnAppearing()
        {
            base.OnAppearing();
            if (loaded)
                return;
            loaded = true;
            await LoadAsync();
            box.Focus();
        }

        // =================== DOWNLOAD, UNLOCK, INDEX ===================

        private async Task LoadAsync()
        {
            try
            {
                if (LocalNet.Offline)
                {
                    status.Text = "Search needs the server. Try again when it's back.";
                    return;
                }

                await ChatCrypto.GetChatKeyAsync(conversationId, false);
                string reply = await UserSession.Connection.RequestAsync("SEARCHDATA|" + conversationId);
                if (!reply.StartsWith("SEARCHDATA|"))
                {
                    status.Text = ChatClient.ErrorText(reply);
                    return;
                }

                // One line per message: id <TAB> sender <TAB> unixTime <TAB> ENC1:...
                string[] rows = reply.Substring(11).Split('\n', StringSplitOptions.RemoveEmptyEntries);
                foreach (string row in rows)
                {
                    string[] f = row.Split('\t');
                    long id, unix;
                    if (f.Length < 4 || !long.TryParse(f[0], out id) || !long.TryParse(f[2], out unix))
                        continue;

                    string text = ChatCrypto.DecryptText(conversationId, f[3]);
                    if (string.IsNullOrEmpty(text))
                        continue;   // can't be unlocked on this device

                    DateTime time = DateTimeOffset.FromUnixTimeSeconds(unix).LocalDateTime;
                    messages.Add(new SearchMessage(id, f[1], time, text));
                }

                BuildIndex();

                // The names of the senders (each one is asked only once).
                foreach (SearchMessage m in messages)
                {
                    if (!names.ContainsKey(m.Sender))
                        names[m.Sender] = await NameOfAsync(m.Sender);
                }

                ShowReadyText();
            }
            catch (Exception ex)
            {
                status.Text = "Could not load the messages.";
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        private void ShowReadyText()
        {
            if (messages.Count == 0)
                status.Text = "No text messages to search yet.";
            else
                status.Text = messages.Count + " messages unlocked on this device. Type to search.";
        }

        // Builds the inverted index (word -> messages) and the sorted array of all the words.
        private void BuildIndex()
        {
            for (int i = 0; i < messages.Count; i++)
            {
                List<string> wordsInMessage = Words(messages[i].Text);
                foreach (string word in wordsInMessage)
                {
                    if (!index.ContainsKey(word))
                        index[word] = new List<int>();
                    index[word].Add(i);
                }
            }

            words = new string[index.Count];
            index.Keys.CopyTo(words, 0);
            Array.Sort(words, StringComparer.Ordinal);
        }

        // Splits text into lowercase words (letters and digits, Hebrew too), each word only once.
        private static List<string> Words(string text)
        {
            List<string> result = new List<string>();
            StringBuilder word = new StringBuilder();
            string lower = text.ToLowerInvariant();

            for (int i = 0; i <= lower.Length; i++)
            {
                // At the end of the text, or at a character that is not a letter/digit, the word is finished.
                if (i < lower.Length && char.IsLetterOrDigit(lower[i]))
                {
                    word.Append(lower[i]);
                }
                else if (word.Length > 0)
                {
                    string w = word.ToString();
                    if (!result.Contains(w))
                        result.Add(w);
                    word.Clear();
                }
            }
            return result;
        }

        // =================== SEARCHING ===================

        // Waits a moment after the last key press, so we don't search on every letter while typing fast.
        private async void OnSearchTextChanged(object sender, TextChangedEventArgs e)
        {
            searchVersion++;
            int version = searchVersion;
            await Task.Delay(200);
            if (version == searchVersion)   // no key was pressed in the meantime
                Search(Input.RawTextOf(box));
        }

        private void Search(string query)
        {
            results.Clear();
            List<string> terms = Words(query);
            if (terms.Count == 0 || messages.Count == 0)
            {
                if (messages.Count > 0)
                    ShowReadyText();
                return;
            }

            // Start with the messages of the first word, then keep only those that also have the next words.
            HashSet<int> found = MessagesWithPrefix(terms[0]);
            for (int t = 1; t < terms.Count && found.Count > 0; t++)
                found.IntersectWith(MessagesWithPrefix(terms[t]));

            // Position 0 is the newest message, so sorting the positions puts the newest first.
            List<int> order = new List<int>(found);
            order.Sort();

            for (int k = 0; k < order.Count && k < 200; k++)
            {
                SearchMessage m = messages[order[k]];
                string name = m.Sender;
                if (names.ContainsKey(m.Sender))
                    name = names[m.Sender];

                SearchResult result = new SearchResult();
                result.Header = name + "  ·  " + m.Time.ToString("d MMM yyyy, HH:mm", CultureInfo.InvariantCulture);
                result.Snippet = Snippet(m.Text, terms[0]);
                results.Add(result);
            }

            if (found.Count == 0)
                status.Text = "Nothing found.";
            else if (found.Count == 1)
                status.Text = "1 message";
            else
                status.Text = found.Count + " messages";
        }

        // Binary search for the first word that is >= prefix (O(log n)),
        // then walk forward while the words still start with it.
        private HashSet<int> MessagesWithPrefix(string prefix)
        {
            HashSet<int> result = new HashSet<int>();

            int low = 0;
            int high = words.Length;
            while (low < high)
            {
                int middle = (low + high) / 2;
                if (string.CompareOrdinal(words[middle], prefix) < 0)
                    low = middle + 1;     // the answer is to the right of middle
                else
                    high = middle;        // middle could be the answer, or it's to its left
            }

            for (int i = low; i < words.Length && words[i].StartsWith(prefix, StringComparison.Ordinal); i++)
            {
                foreach (int position in index[words[i]])
                    result.Add(position);
            }
            return result;
        }

        // A short piece of the message around the first match.
        private static string Snippet(string text, string term)
        {
            text = text.Replace('\n', ' ');
            if (text.Length <= 140)
                return text;

            int at = text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
            int start = Math.Max(0, at - 50);
            int length = Math.Min(140, text.Length - start);

            string piece = text.Substring(start, length);
            if (start > 0)
                piece = "..." + piece;
            if (start + length < text.Length)
                piece = piece + "...";
            return piece;
        }

        private static async Task<string> NameOfAsync(string username)
        {
            if (string.Equals(username, UserSession.Username, StringComparison.OrdinalIgnoreCase))
                return "You";
            try
            {
                ProfileInfo info = await ProfileCache.GetAsync(username);
                if (string.IsNullOrEmpty(info.Display))
                    return username;
                return info.Display;
            }
            catch
            {
                return username;
            }
        }
    }
}
