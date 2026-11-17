using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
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
                    ViewBioLabel.TextColor = bio.Length > 0 ? Color.FromArgb("#FFFFFF") : Color.FromArgb("#6B7A9C");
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
            StatusLabel.TextColor = error ? Color.FromArgb("#FF6B6B") : Color.FromArgb("#6C9BFF");
            StatusLabel.IsVisible = true;
        }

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
