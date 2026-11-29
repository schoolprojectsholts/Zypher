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
    // My own profile (I can change it) or another user's profile (only to look at).
    public partial class ProfilePage : ContentPage
    {
        private string target;        // whose profile; null = mine
        private bool mine;
        private bool firstTime;       // opened right after the first login
        private bool loaded;
        private string username = "";

        public ProfilePage(string username, bool firstTime)
        {
            InitializeComponent();
            target = username;
            mine = string.IsNullOrEmpty(username) ||
                   string.Equals(username, UserSession.Username, StringComparison.OrdinalIgnoreCase);
            this.firstTime = firstTime && mine;

            if (mine)
            {
                BuildThemeCards();
                HeaderLabel.Text = "My profile";
            }
            else
            {
                // Somebody else's profile: just show it as text. No boxes, no buttons.
                EditSection.IsVisible = false;
                ViewSection.IsVisible = true;
                ViewNameLabel.IsVisible = true;
                PhotoButtons.IsVisible = false;
                SaveButton.IsVisible = false;
                ThemeSection.IsVisible = false;
                HeaderLabel.Text = "Profile";
            }
            WelcomeLabel.IsVisible = this.firstTime;
        }

        protected override async void OnAppearing()
        {
            base.OnAppearing();
            if (loaded)
                return;
            loaded = true;
            await LoadAsync();
        }

        // PROFILE|username -> PROFILE|username<TAB>displayName<TAB>bio<TAB>pictureBase64
        private async Task LoadAsync()
        {
            try
            {
                string who = target;
                if (who == null)
                    who = "";   // empty = my own profile
                string reply = await UserSession.Connection.RequestAsync("PROFILE|" + who);
                if (reply == null || !reply.StartsWith("PROFILE|"))
                {
                    ShowStatus(ChatClient.ErrorText(reply), true);
                    return;
                }

                string[] f = reply.Substring(8).Split('\t');
                string display = "", bio = "", avatar = "";
                if (f.Length > 0) username = f[0];
                if (f.Length > 1) display = f[1];
                if (f.Length > 2) bio = f[2];
                if (f.Length > 3) avatar = f[3];

                UsernameLabel.Text = "@" + username;
                DisplayEntry.Text = display;
                BioEditor.Text = bio;
                UpdateInitial(display);

                if (!mine)
                {
                    string name = display;
                    if (name.Length == 0)
                        name = username;
                    HeaderLabel.Text = name;
                    ViewNameLabel.Text = name;

                    if (bio.Length > 0)
                    {
                        ViewBioLabel.Text = bio;
                        ViewBioLabel.TextColor = Theme.Text;
                    }
                    else
                    {
                        ViewBioLabel.Text = "No bio yet";
                        ViewBioLabel.TextColor = Theme.Faint;
                    }
                }

                if (avatar.Length > 0)
                    ShowAvatar(Convert.FromBase64String(avatar));
            }
            catch (Exception ex)
            {
                ShowStatus("Could not load the profile.", true);
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // The first letter of the name, shown when there is no picture.
        private void UpdateInitial(string display)
        {
            string name = display;
            if (name.Length == 0)
                name = username;

            if (name.Length > 0)
                InitialLabel.Text = name.Substring(0, 1).ToUpperInvariant();
            else
                InitialLabel.Text = "?";
        }

        private void ShowAvatar(byte[] jpeg)
        {
            AvatarImage.Source = ChatItem.PictureFromBytes(jpeg);
            AvatarImage.IsVisible = true;
            InitialLabel.IsVisible = false;
        }

        private void ClearAvatar()
        {
            AvatarImage.Source = null;
            AvatarImage.IsVisible = false;
            InitialLabel.IsVisible = true;
        }

        private void ShowStatus(string message, bool error)
        {
            StatusLabel.Text = message;
            if (error)
                StatusLabel.TextColor = Theme.Danger;
            else
                StatusLabel.TextColor = Theme.Ok;
            StatusLabel.IsVisible = true;
        }

        // =================== THE THEME PICKER ===================

        // One card per theme: a tiny chat preview in that theme's colors, its name, and a check mark on the current one.
        private void BuildThemeCards()
        {
            ThemeList.Children.Clear();
            foreach (ThemeOption option in Theme.All)
                ThemeList.Children.Add(MakeThemeCard(option));
        }

        private Border MakeThemeCard(ThemeOption option)
        {
            string id = option.Id;
            bool current = id == Theme.Current;

            // The tiny chat preview: two bubbles and a button, in this theme's colors.
            VerticalStackLayout preview = new VerticalStackLayout();
            preview.Spacing = 3;
            preview.Padding = new Thickness(5);
            preview.VerticalOptions = LayoutOptions.Center;
            preview.Children.Add(PreviewBar(Theme.Preview(id, "Theirs"), 30, LayoutOptions.Start, Theme.Preview(id, "Line")));
            preview.Children.Add(PreviewBar(Theme.Preview(id, "Mine"), 26, LayoutOptions.End, null));
            preview.Children.Add(PreviewBar(Theme.Preview(id, "Accent"), 18, LayoutOptions.End, null));

            Border mini = new Border();
            mini.WidthRequest = 58;
            mini.HeightRequest = 42;
            mini.BackgroundColor = Theme.Preview(id, "Bg");
            mini.Stroke = new SolidColorBrush(Theme.Preview(id, "Line"));
            mini.StrokeThickness = 1;
            mini.StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(8) };
            mini.Content = preview;

            // The name and the description.
            Label name = new Label();
            name.Text = option.Name;
            name.TextColor = Theme.Text;
            name.FontSize = 15;
            name.FontAttributes = FontAttributes.Bold;

            Label description = new Label();
            description.Text = option.Description;
            description.TextColor = Theme.Muted;
            description.FontSize = 12;

            VerticalStackLayout texts = new VerticalStackLayout();
            texts.Spacing = 1;
            texts.VerticalOptions = LayoutOptions.Center;
            texts.Children.Add(name);
            texts.Children.Add(description);

            Grid row = new Grid();
            row.ColumnSpacing = 12;
            row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            row.Add(mini, 0, 0);
            row.Add(texts, 1, 0);

            if (current)
            {
                Label check = new Label();
                check.Text = "✓";   // ✓
                check.TextColor = Theme.Accent;
                check.FontSize = 18;
                check.FontAttributes = FontAttributes.Bold;
                check.VerticalOptions = LayoutOptions.Center;
                row.Add(check, 2, 0);
            }

            Border card = new Border();
            card.BackgroundColor = Theme.Surface;
            card.StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(12) };
            card.Padding = new Thickness(10);
            card.Content = row;
            if (current)
            {
                card.Stroke = new SolidColorBrush(Theme.Accent);
                card.StrokeThickness = 2;
            }
            else
            {
                card.Stroke = new SolidColorBrush(Theme.Line);
                card.StrokeThickness = 1;
            }

            // The card remembers its theme in ClassId, so one method handles the tap of every card.
            card.ClassId = id;
            TapGestureRecognizer tap = new TapGestureRecognizer();
            tap.Tapped += OnThemeCardTapped;
            card.GestureRecognizers.Add(tap);
            return card;
        }

        private void OnThemeCardTapped(object sender, TappedEventArgs e)
        {
            Border card = (Border)sender;
            Theme.Apply(card.ClassId);   // recolors every screen that uses DynamicResource
            BuildThemeCards();           // these cards were made in code, so make them again
        }

        // One small bar of the preview. outline = the color of its edge (null = no edge).
        private static View PreviewBar(Color color, double width, LayoutOptions side, Color outline)
        {
            Border bar = new Border();
            bar.WidthRequest = width;
            bar.HeightRequest = 7;
            bar.HorizontalOptions = side;
            bar.BackgroundColor = color;
            bar.StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(4) };
            if (outline == null)
            {
                bar.Stroke = new SolidColorBrush(color);
                bar.StrokeThickness = 0;
            }
            else
            {
                bar.Stroke = new SolidColorBrush(outline);
                bar.StrokeThickness = 1;
            }
            return bar;
        }

        // =================== THE PICTURE ===================

        private async void OnChangePhotoClicked(object sender, EventArgs e)
        {
            ChangePhotoButton.IsEnabled = false;
            try
            {
                PickOptions options = new PickOptions();
                options.PickerTitle = "Choose a profile photo";
                options.FileTypes = FilePickerFileType.Images;
                FileResult file = await FilePicker.Default.PickAsync(options);
                if (file == null)
                    return;

                // A small square-ish picture is enough for a profile (256 pixels).
                byte[] jpeg;
                using (Stream stream = await file.OpenReadAsync())
                {
                    jpeg = await Task.Run(() => ImageHelper.ShrinkToJpeg(stream, 256, 80));
                }

                string reply = await UserSession.Connection.RequestAsync("SETAVATAR|" + Convert.ToBase64String(jpeg));
                if (reply == "OK")
                {
                    ProfileCache.Forget(UserSession.Username);   // so everybody's screens ask for the new one
                    ShowAvatar(jpeg);
                    StatusLabel.IsVisible = false;
                }
                else
                {
                    ShowStatus(ChatClient.ErrorText(reply), true);
                }
            }
            catch (Exception ex)
            {
                ShowStatus("Could not change the photo.", true);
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
                string reply = await UserSession.Connection.RequestAsync("SETAVATAR|");   // empty = remove
                if (reply == "OK")
                {
                    ProfileCache.Forget(UserSession.Username);
                    ClearAvatar();
                }
                else
                {
                    ShowStatus(ChatClient.ErrorText(reply), true);
                }
            }
            catch (Exception ex)
            {
                ShowStatus("Could not remove the photo.", true);
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // =================== SAVING ===================

        private async void OnSaveClicked(object sender, EventArgs e)
        {
            StatusLabel.IsVisible = false;

            string display = Input.TextOf(DisplayEntry);
            string bio = "";
            if (BioEditor.Text != null)
                bio = BioEditor.Text.Replace('\r', ' ').Replace('\n', ' ').Trim();

            if (display.Length == 0)
            {
                ShowStatus("Please enter a display name.", true);
                return;
            }
            if (display.Contains("|") || bio.Contains("|"))
            {
                ShowStatus("The | symbol can't be used.", true);
                return;
            }

            SaveButton.IsEnabled = false;
            try
            {
                string reply = await UserSession.Connection.RequestAsync("SETPROFILE|" + display + "|" + bio);
                if (reply == "OK")
                {
                    ProfileCache.Forget(UserSession.Username);
                    await Navigation.PopAsync();
                }
                else
                {
                    ShowStatus(ChatClient.ErrorText(reply), true);
                }
            }
            catch (Exception ex)
            {
                ShowStatus("Could not reach the server.", true);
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
