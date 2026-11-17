using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Controls.Shapes;
using Microsoft.Maui.Graphics;
using Microsoft.Maui.Storage;

namespace Zypher
{
    // Your own profile (editable) or another user's profile (read-only).
    public partial class ProfilePage : ContentPage
    {
        private readonly string _target;   // whose profile; null = yours
        private readonly bool _mine;
        private readonly bool _firstTime;
        private bool _loaded;
        private string _username = "";

        public ProfilePage(string username = null, bool firstTime = false)
        {
            InitializeComponent();
            _target = username;
            _mine = string.IsNullOrEmpty(username) ||
                    string.Equals(username, UserSession.Username, StringComparison.OrdinalIgnoreCase);
            _firstTime = firstTime && _mine;

            if (!_mine)
            {
                // Someone else's profile: just show it as text. No boxes, no buttons.
                EditSection.IsVisible = false;
                ViewSection.IsVisible = true;
                ViewNameLabel.IsVisible = true;
                PhotoButtons.IsVisible = false;
                SaveButton.IsVisible = false;
                ThemeSection.IsVisible = false;
            }
            else
            {
                BuildThemeCards();
            }
            WelcomeLabel.IsVisible = _firstTime;
            HeaderLabel.Text = _mine ? "My profile" : "Profile";
        }

        protected override async void OnAppearing()
        {
            base.OnAppearing();
            if (_loaded) return;
            _loaded = true;
            await LoadAsync();
        }

        private async Task LoadAsync()
        {
            try
            {
                string reply = await UserSession.Connection.RequestAsync($"PROFILE|{_target ?? ""}");
                if (reply == null || !reply.StartsWith("PROFILE|"))
                {
                    ShowStatus(ChatClient.ErrorText(reply));
                    return;
                }

                string[] f = reply.Substring(8).Split('\t');
                _username = f.Length > 0 ? f[0] : "";
                string display = f.Length > 1 ? f[1] : "";
                string bio = f.Length > 2 ? f[2] : "";
                string avatar = f.Length > 3 ? f[3] : "";

                UsernameLabel.Text = "@" + _username;
                DisplayEntry.Text = display;
                BioEditor.Text = bio;
                UpdateInitial(display);
                if (!_mine)
                {
                    HeaderLabel.Text = display.Length > 0 ? display : _username;
                    ViewNameLabel.Text = display.Length > 0 ? display : _username;
                    ViewBioLabel.Text = bio.Length > 0 ? bio : "No bio yet";
                    ViewBioLabel.TextColor = bio.Length > 0 ? Theme.Text : Theme.Faint;
                }

                if (avatar.Length > 0)
                    ShowAvatar(Convert.FromBase64String(avatar));
            }
            catch (Exception ex)
            {
                ShowStatus("Could not load the profile.");
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        private void UpdateInitial(string display)
        {
            string name = display.Length > 0 ? display : _username;
            InitialLabel.Text = name.Length > 0 ? name.Substring(0, 1).ToUpperInvariant() : "?";
        }

        private void ShowAvatar(byte[] jpeg)
        {
            AvatarImage.Source = ImageSource.FromStream(() => new MemoryStream(jpeg));
            AvatarImage.IsVisible = true;
            InitialLabel.IsVisible = false;
        }

        private void ClearAvatar()
        {
            AvatarImage.Source = null;
            AvatarImage.IsVisible = false;
            InitialLabel.IsVisible = true;
        }

        private void ShowStatus(string message, bool error = true)
        {
            StatusLabel.Text = message;
            StatusLabel.TextColor = error ? Theme.Danger : Theme.Ok;
            StatusLabel.IsVisible = true;
        }

        // ---------- theme picker ----------

        // One card per theme: a tiny chat preview in that theme's colors, its name, and a check mark on the current one.
        private void BuildThemeCards()
        {
            ThemeList.Children.Clear();
            foreach (Theme.Option option in Theme.All)
            {
                string id = option.Id;
                bool current = id == Theme.Current;

                var preview = new VerticalStackLayout
                {
                    Spacing = 3,
                    Padding = new Thickness(5),
                    VerticalOptions = LayoutOptions.Center,
                    Children =
                    {
                        PreviewBar(Theme.Preview(id, "Theirs"), 30, LayoutOptions.Start, Theme.Preview(id, "Line")),
                        PreviewBar(Theme.Preview(id, "Mine"), 26, LayoutOptions.End, null),
                        PreviewBar(Theme.Preview(id, "Accent"), 18, LayoutOptions.End, null)
                    }
                };
                var mini = new Border
                {
                    WidthRequest = 58,
                    HeightRequest = 42,
                    BackgroundColor = Theme.Preview(id, "Bg"),
                    Stroke = new SolidColorBrush(Theme.Preview(id, "Line")),
                    StrokeThickness = 1,
                    StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(8) },
                    Content = preview
                };

                var texts = new VerticalStackLayout
                {
                    Spacing = 1,
                    VerticalOptions = LayoutOptions.Center,
                    Children =
                    {
                        new Label { Text = option.Name, TextColor = Theme.Text, FontSize = 15, FontAttributes = FontAttributes.Bold },
                        new Label { Text = option.Description, TextColor = Theme.Muted, FontSize = 12 }
                    }
                };

                var row = new Grid { ColumnSpacing = 12 };
                row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
                row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
                row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
                row.Add(mini, 0, 0);
                row.Add(texts, 1, 0);
                if (current)
                    row.Add(new Label { Text = "\u2713", TextColor = Theme.Accent, FontSize = 18, FontAttributes = FontAttributes.Bold, VerticalOptions = LayoutOptions.Center }, 2, 0);

                var card = new Border
                {
                    BackgroundColor = Theme.Surface,
                    Stroke = new SolidColorBrush(current ? Theme.Accent : Theme.Line),
                    StrokeThickness = current ? 2 : 1,
                    StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(12) },
                    Padding = new Thickness(10),
                    Content = row
                };
                var tap = new TapGestureRecognizer();
                tap.Tapped += (s, e) =>
                {
                    Theme.Apply(id);      // recolors every screen that uses DynamicResource
                    BuildThemeCards();    // these cards were drawn by hand, so draw them again
                };
                card.GestureRecognizers.Add(tap);
                ThemeList.Children.Add(card);
            }
        }

        private static View PreviewBar(Color color, double width, LayoutOptions side, Color? outline) => new Border
        {
            WidthRequest = width,
            HeightRequest = 7,
            HorizontalOptions = side,
            BackgroundColor = color,
            Stroke = new SolidColorBrush(outline ?? color),
            StrokeThickness = outline == null ? 0 : 1,
            StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(4) }
        };

        // ---------- photo ----------

        private async void OnChangePhotoClicked(object sender, EventArgs e)
        {
            ChangePhotoButton.IsEnabled = false;
            try
            {
                FileResult file = await FilePicker.Default.PickAsync(new PickOptions
                {
                    PickerTitle = "Choose a profile photo",
                    FileTypes = FilePickerFileType.Images
                });
                if (file == null) return;

                byte[] jpeg;
                await using (Stream stream = await file.OpenReadAsync())
                    jpeg = await Task.Run(() => ImageHelper.ShrinkToJpeg(stream, 256, 80));

                string reply = await UserSession.Connection.RequestAsync("SETAVATAR|" + Convert.ToBase64String(jpeg));
                if (reply == "OK")
                {
                    ProfileCache.Forget(UserSession.Username);
                    ShowAvatar(jpeg);
                    StatusLabel.IsVisible = false;
                }
                else
                {
                    ShowStatus(ChatClient.ErrorText(reply));
                }
            }
            catch (Exception ex)
            {
                ShowStatus("Could not change the photo.");
                System.Diagnostics.Debug.WriteLine(ex);
            }
            finally
            {
                ChangePhotoButton.IsEnabled = true;
            }
        }

        private async void OnRemovePhotoClicked(object sender, EventArgs e)
        {
            try
            {
                string reply = await UserSession.Connection.RequestAsync("SETAVATAR|");
                if (reply == "OK") { ProfileCache.Forget(UserSession.Username); ClearAvatar(); }
                else ShowStatus(ChatClient.ErrorText(reply));
            }
            catch (Exception ex)
            {
                ShowStatus("Could not remove the photo.");
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // ---------- save ----------

        private async void OnSaveClicked(object sender, EventArgs e)
        {
            StatusLabel.IsVisible = false;

            string display = DisplayEntry.Text?.Trim() ?? "";
            string bio = (BioEditor.Text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();

            if (display.Length == 0)
            {
                ShowStatus("Please enter a display name.");
                return;
            }
            if (display.Contains('|') || bio.Contains('|'))
            {
                ShowStatus("The | symbol can't be used.");
                return;
            }

            SaveButton.IsEnabled = false;
            try
            {
                string reply = await UserSession.Connection.RequestAsync($"SETPROFILE|{display}|{bio}");
                if (reply == "OK")
                {
                    ProfileCache.Forget(UserSession.Username);
                    await Navigation.PopAsync();
                }
                else
                    ShowStatus(ChatClient.ErrorText(reply));
            }
            catch (Exception ex)
            {
                ShowStatus("Could not reach the server.");
                System.Diagnostics.Debug.WriteLine(ex);
            }
            finally
            {
                SaveButton.IsEnabled = true;
            }
        }

        private async void OnBackClicked(object sender, EventArgs e)
        {
            await Navigation.PopAsync();
        }
    }
}
