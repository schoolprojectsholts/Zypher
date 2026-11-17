using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Storage;

namespace Zypher
{
    // Group info: picture, description and the list of members. Any member can change the picture and description.
    public partial class GroupPage : ContentPage
    {
        private readonly int _conversationId;
        private bool _loaded;

        public GroupPage(int conversationId)
        {
            InitializeComponent();
            _conversationId = conversationId;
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
                string reply = await UserSession.Connection.RequestAsync("GINFO|" + _conversationId);
                if (reply == null || !reply.StartsWith("GINFO|"))
                {
                    ShowStatus(ChatClient.ErrorText(reply));
                    return;
                }

                // name <TAB> bio <TAB> picture <TAB> creator <TAB> member1,member2,...
                string[] f = reply.Substring(6).Split((char)9);
                string name = f.Length > 0 ? f[0] : "";
                string bio = f.Length > 1 ? f[1] : "";
                string picture = f.Length > 2 ? f[2] : "";
                string creator = f.Length > 3 ? f[3] : "";
                string members = f.Length > 4 ? f[4] : "";

                NameLabel.Text = name;
                InitialLabel.Text = name.Length > 0 ? name.Substring(0, 1).ToUpperInvariant() : "?";
                CreatorLabel.Text = creator.Length > 0 ? "Created by " + creator : "";
                BioEditor.Text = bio;
                if (picture.Length > 0) ShowPicture(Convert.FromBase64String(picture));

                string[] names = members.Split(',', StringSplitOptions.RemoveEmptyEntries);
                MembersTitle.Text = "MEMBERS (" + names.Length + ")";
                foreach (string username in names)
                    await AddMemberRowAsync(username);
            }
            catch (Exception ex)
            {
                ShowStatus("Could not load the group.");
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // One row per member: small picture + display name + @username. Tap to open their profile.
        private async Task AddMemberRowAsync(string username)
        {
            ProfileInfo info = await ProfileCache.GetAsync(username);

            var picture = new Grid();
            picture.Children.Add(new Label
            {
                Text = string.IsNullOrEmpty(info.Display) ? "?" : info.Display.Substring(0, 1).ToUpperInvariant(),
                TextColor = Colors.White,
                FontAttributes = FontAttributes.Bold,
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center
            });
            if (info.Avatar != null)
            {
                byte[] bytes = info.Avatar;
                picture.Children.Add(new Image
                {
                    Source = ImageSource.FromStream(() => new MemoryStream(bytes)),
                    Aspect = Aspect.AspectFill
                });
            }

            var circle = new Border
            {
                WidthRequest = 40,
                HeightRequest = 40,
                StrokeThickness = 0,
                StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = new CornerRadius(20) },
                BackgroundColor = Color.FromArgb("#1B2A4A"),
                Content = picture
            };

            var texts = new VerticalStackLayout
            {
                Spacing = 1,
                VerticalOptions = LayoutOptions.Center,
                Children =
                {
                    new Label { Text = info.Display, TextColor = Colors.White, FontSize = 15, FontAttributes = FontAttributes.Bold },
                    new Label { Text = "@" + username, TextColor = Color.FromArgb("#9AA8C7"), FontSize = 12 }
                }
            };

            var row = new HorizontalStackLayout { Spacing = 12, Children = { circle, texts } };
            var tap = new TapGestureRecognizer();
            tap.Tapped += async (s, e) => await Navigation.PushAsync(new ProfilePage(username));
            row.GestureRecognizers.Add(tap);
            MembersList.Children.Add(row);
        }

        private void ShowPicture(byte[] jpeg)
        {
            GroupImage.Source = ImageSource.FromStream(() => new MemoryStream(jpeg));
            GroupImage.IsVisible = true;
            InitialLabel.IsVisible = false;
        }

        private void ShowStatus(string message)
        {
            StatusLabel.Text = message;
            StatusLabel.IsVisible = true;
        }

        // ---------- picture ----------

        private async void OnChangePhotoClicked(object sender, EventArgs e)
        {
            ChangePhotoButton.IsEnabled = false;
            try
            {
                FileResult file = await FilePicker.Default.PickAsync(new PickOptions
                {
                    PickerTitle = "Choose a group picture",
                    FileTypes = FilePickerFileType.Images
                });
                if (file == null) return;

                byte[] jpeg;
                await using (Stream stream = await file.OpenReadAsync())
                    jpeg = await Task.Run(() => ImageHelper.ShrinkToJpeg(stream, 256, 80));

                string reply = await UserSession.Connection.RequestAsync(
                    "SETGROUPAVATAR|" + _conversationId + "|" + Convert.ToBase64String(jpeg));
                if (reply == "OK")
                {
                    ShowPicture(jpeg);
                    StatusLabel.IsVisible = false;
                }
                else
                {
                    ShowStatus(ChatClient.ErrorText(reply));
                }
            }
            catch (Exception ex)
            {
                ShowStatus("Could not change the picture.");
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
                string reply = await UserSession.Connection.RequestAsync("SETGROUPAVATAR|" + _conversationId + "|");
                if (reply == "OK")
                {
                    GroupImage.Source = null;
                    GroupImage.IsVisible = false;
                    InitialLabel.IsVisible = true;
                }
                else
                {
                    ShowStatus(ChatClient.ErrorText(reply));
                }
            }
            catch (Exception ex)
            {
                ShowStatus("Could not remove the picture.");
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // ---------- description ----------

        private async void OnSaveClicked(object sender, EventArgs e)
        {
            StatusLabel.IsVisible = false;
            string bio = (BioEditor.Text ?? "").Replace((char)13, ' ').Replace((char)10, ' ').Trim();
            if (bio.Contains('|'))
            {
                ShowStatus("The | symbol can't be used.");
                return;
            }

            SaveButton.IsEnabled = false;
            try
            {
                string reply = await UserSession.Connection.RequestAsync("SETGROUP|" + _conversationId + "|" + bio);
                if (reply == "OK")
                    await Navigation.PopAsync();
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
