using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using Color = Microsoft.Maui.Graphics.Color;
using Colors = Microsoft.Maui.Graphics.Colors;

namespace Zypher
{
    // Search inside one chat.
    //
    // The server can't search: it only stores encrypted text. So the app downloads the encrypted messages
    // (SEARCHDATA), decrypts them here with the chat key, and builds a small search index in memory:
    //
    //   1. Inverted index: every word -> the messages that contain it   ("park" -> {12, 40, 41})
    //   2. All the words, sorted. A search word is treated as the START of a word ("par" finds "park", "party"),
    //      so a binary search finds where the words starting with it begin in the sorted list,
    //      and they all sit next to each other from there.
    //   3. With several search words, a message must contain all of them (the sets are intersected).
    public class SearchPage : ContentPage
    {
        private class Message
        {
            public long Id;
            public string Sender = "";
            public DateTime Time;
            public string Text = "";
        }

        public class Result
        {
            public string Header { get; set; } = "";
            public string Snippet { get; set; } = "";
        }

        private readonly int _conversationId;
        private readonly List<Message> _messages = new();
        private readonly Dictionary<string, List<int>> _index = new();   // word -> positions in _messages
        private string[] _words = Array.Empty<string>();                 // all words, sorted
        private readonly ObservableCollection<Result> _results = new();
        private readonly Dictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);

        private readonly Entry _box = new Entry { Placeholder = "Search messages", HeightRequest = 46, BackgroundColor = Colors.Transparent };
        private readonly Label _status = new Label { FontSize = 13, Margin = new Thickness(18, 8) };
        private bool _loaded;
        private int _searchVersion;

        public SearchPage(int conversationId, string chatTitle)
        {
            _conversationId = conversationId;
            NavigationPage.SetHasNavigationBar(this, false);
            this.SetDynamicResource(BackgroundColorProperty, "Bg");

            // Header: back arrow + title.
            var back = new Button { Text = "←", FontSize = 20, WidthRequest = 44, HeightRequest = 44, Padding = 0, CornerRadius = 12, BorderWidth = 1, BackgroundColor = Colors.Transparent };
            back.SetDynamicResource(Button.TextColorProperty, "Accent");
            back.SetDynamicResource(Button.BorderColorProperty, "Line");
            back.Clicked += async (s, e) => await Navigation.PopAsync();

            var title = new Label { Text = "Search in " + chatTitle, FontSize = 17, FontAttributes = FontAttributes.Bold, VerticalOptions = LayoutOptions.Center };
            title.SetDynamicResource(Label.TextColorProperty, "Text");

            var header = new Grid { Padding = new Thickness(14, 12), ColumnSpacing = 12 };
            header.SetDynamicResource(VisualElement.BackgroundColorProperty, "Surface");
            header.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            header.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            header.Add(back, 0, 0);
            header.Add(title, 1, 0);

            // The search box.
            _box.SetDynamicResource(Entry.TextColorProperty, "Text");
            _box.SetDynamicResource(Entry.PlaceholderColorProperty, "Faint");
            _box.TextChanged += (s, e) => _ = SearchSoonAsync();
            var boxFrame = new Border
            {
                StrokeThickness = 1,
                StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = new CornerRadius(12) },
                Padding = new Thickness(14, 0),
                Margin = new Thickness(14, 14, 14, 0),
                Content = _box
            };
            boxFrame.SetDynamicResource(VisualElement.BackgroundColorProperty, "Surface");
            boxFrame.SetDynamicResource(Border.StrokeProperty, "LineBrush");

            _status.SetDynamicResource(Label.TextColorProperty, "Muted");
            _status.Text = "Unlocking messages...";

            // The results.
            var list = new CollectionView
            {
                ItemsSource = _results,
                SelectionMode = SelectionMode.None,
                ItemTemplate = new DataTemplate(() =>
                {
                    var head = new Label { FontSize = 12 };
                    head.SetDynamicResource(Label.TextColorProperty, "Muted");
                    head.SetBinding(Label.TextProperty, nameof(Result.Header));

                    var snippet = new Label { FontSize = 15 };
                    snippet.SetDynamicResource(Label.TextColorProperty, "Text");
                    snippet.SetBinding(Label.TextProperty, nameof(Result.Snippet));

                    var line = new BoxView { HeightRequest = 1, Margin = new Thickness(0, 10, 0, 0) };
                    line.SetDynamicResource(BoxView.ColorProperty, "Line");

                    return new VerticalStackLayout { Padding = new Thickness(18, 10, 18, 0), Spacing = 3, Children = { head, snippet, line } };
                })
            };

            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            root.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            root.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            root.RowDefinitions.Add(new RowDefinition(GridLength.Star));
            root.Add(header, 0, 0);
            root.Add(boxFrame, 0, 1);
            root.Add(_status, 0, 2);
            root.Add(list, 0, 3);
            Content = root;
        }

        protected override async void OnAppearing()
        {
            base.OnAppearing();
            if (_loaded) return;
            _loaded = true;
            await LoadAsync();
            _box.Focus();
        }

        // ---------- download, decrypt, index ----------

        private async Task LoadAsync()
        {
            try
            {
                if (LocalNet.Offline) { _status.Text = "Search needs the server. Try again when it's back."; return; }

                await ChatCrypto.GetChatKeyAsync(_conversationId, create: false);
                string reply = await UserSession.Connection.RequestAsync("SEARCHDATA|" + _conversationId);
                if (!reply.StartsWith("SEARCHDATA|"))
                {
                    _status.Text = ChatClient.ErrorText(reply);
                    return;
                }

                string body = reply.Substring("SEARCHDATA|".Length);
                foreach (string row in body.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    // id <TAB> sender <TAB> unixTime <TAB> ENC1:...
                    string[] f = row.Split('\t');
                    if (f.Length < 4 || !long.TryParse(f[0], out long id) || !long.TryParse(f[2], out long unix)) continue;
                    string text = ChatCrypto.DecryptText(_conversationId, f[3]);
                    if (string.IsNullOrEmpty(text)) continue;
                    _messages.Add(new Message
                    {
                        Id = id,
                        Sender = f[1],
                        Time = DateTimeOffset.FromUnixTimeSeconds(unix).LocalDateTime,
                        Text = text
                    });
                }

                BuildIndex();
                foreach (string sender in _messages.Select(m => m.Sender).Distinct(StringComparer.OrdinalIgnoreCase))
                    _names[sender] = await NameOfAsync(sender);

                _status.Text = _messages.Count == 0
                    ? "No text messages to search yet."
                    : _messages.Count + " messages unlocked on this device. Type to search.";
            }
            catch (Exception ex)
            {
                _status.Text = "Could not load the messages.";
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        private void BuildIndex()
        {
            for (int i = 0; i < _messages.Count; i++)
            {
                foreach (string word in Words(_messages[i].Text).Distinct())
                {
                    if (!_index.TryGetValue(word, out List<int> list))
                        _index[word] = list = new List<int>();
                    list.Add(i);
                }
            }
            _words = _index.Keys.ToArray();
            Array.Sort(_words, StringComparer.Ordinal);
        }

        // Splits text into lowercase words (letters and digits; works for Hebrew too).
        private static IEnumerable<string> Words(string text)
        {
            var word = new StringBuilder();
            foreach (char ch in text.ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(ch)) { word.Append(ch); continue; }
                if (word.Length > 0) { yield return word.ToString(); word.Clear(); }
            }
            if (word.Length > 0) yield return word.ToString();
        }

        // ---------- searching ----------

        // Waits a moment after the last key press, so we don't search on every letter while typing fast.
        private async Task SearchSoonAsync()
        {
            int version = ++_searchVersion;
            await Task.Delay(200);
            if (version == _searchVersion) Search(_box.Text ?? "");
        }

        private void Search(string query)
        {
            _results.Clear();
            List<string> terms = Words(query).Distinct().ToList();
            if (terms.Count == 0 || _messages.Count == 0)
            {
                if (_messages.Count > 0) _status.Text = _messages.Count + " messages unlocked on this device. Type to search.";
                return;
            }

            HashSet<int> found = null;
            foreach (string term in terms)
            {
                HashSet<int> withTerm = MessagesWithPrefix(term);
                if (found == null) found = withTerm;
                else found.IntersectWith(withTerm);   // must contain every word
                if (found.Count == 0) break;
            }

            List<int> order = found.OrderByDescending(i => _messages[i].Id).Take(200).ToList();   // newest first
            foreach (int i in order)
            {
                Message m = _messages[i];
                _results.Add(new Result
                {
                    Header = _names.GetValueOrDefault(m.Sender, m.Sender) + "  ·  " + m.Time.ToString("d MMM yyyy, HH:mm", CultureInfo.InvariantCulture),
                    Snippet = Snippet(m.Text, terms[0])
                });
            }
            _status.Text = found.Count == 0 ? "Nothing found." : found.Count == 1 ? "1 message" : found.Count + " messages";
        }

        // Binary search for the first word >= prefix, then walk forward while words still start with it.
        private HashSet<int> MessagesWithPrefix(string prefix)
        {
            var result = new HashSet<int>();
            int lo = 0, hi = _words.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (string.CompareOrdinal(_words[mid], prefix) < 0) lo = mid + 1;
                else hi = mid;
            }
            for (int i = lo; i < _words.Length && _words[i].StartsWith(prefix, StringComparison.Ordinal); i++)
                result.UnionWith(_index[_words[i]]);
            return result;
        }

        // A short piece of the message around the first match.
        private static string Snippet(string text, string term)
        {
            text = text.Replace('\n', ' ');
            int at = text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
            if (text.Length <= 140) return text;
            int start = Math.Max(0, at - 50);
            int length = Math.Min(140, text.Length - start);
            return (start > 0 ? "..." : "") + text.Substring(start, length) + (start + length < text.Length ? "..." : "");
        }

        private static async Task<string> NameOfAsync(string username)
        {
            if (string.Equals(username, UserSession.Username, StringComparison.OrdinalIgnoreCase)) return "You";
            try
            {
                ProfileInfo info = await ProfileCache.GetAsync(username);
                return string.IsNullOrEmpty(info.Display) ? username : info.Display;
            }
            catch
            {
                return username;
            }
        }
    }
}
