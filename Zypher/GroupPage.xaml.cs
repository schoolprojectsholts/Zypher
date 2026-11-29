using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Controls.Shapes;
using Microsoft.Maui.Storage;

namespace Zypher
{
    // Group info: the picture, the description and the list of members.
    // Any member can change the picture and the description.
    public partial class GroupPage : ContentPage
    {
        private int conversationId;
        private bool loaded;

        public GroupPage(int conversationId)
        {
            InitializeComponent();
            this.conversationId = conversationId;
        }

        protected override async void OnAppearing()
        {
            base.OnAppearing();
            if (loaded)
                return;
            loaded = true;
            await LoadAsync();
        }

        // GINFO|chat -> GINFO|name<TAB>bio<TAB>picture<TAB>creator<TAB>member1,member2,...
        private async Task LoadAsync()
        {
            try
            {
                string reply = await UserSession.Connection.RequestAsync("GINFO|" + conversationId);
                if (reply == null || !reply.StartsWith("GINFO|"))
                {
                    ShowStatus(ChatClient.ErrorText(reply));
                    return;
                }

                string[] f = reply.Substring(6).Split('\t');
                string name = "", bio = "", picture = "", creator = "", members = "";
                if (f.Length > 0) name = f[0];
                if (f.Length > 1) bio = f[1];
                if (f.Length > 2) picture = f[2];
                if (f.Length > 3) creator = f[3];
                if (f.Length > 4) members = f[4];

                NameLabel.Text = name;
                if (name.Length > 0)
                    InitialLabel.Text = name.Substring(0, 1).ToUpperInvariant();
                else
                    InitialLabel.Text = "?";
                if (creator.Length > 0)
                    CreatorLabel.Text = "Created by " + creator;
                else
                    CreatorLabel.Text = "";
                BioEditor.Text = bio;
                if (picture.Length > 0)
                    ShowPicture(Convert.FromBase64String(picture));

                string[] names = members.Split(',', StringSplitOptions.RemoveEmptyEntries);
                MembersTitle.Text = "Members (" + names.Length + ")";
                foreach (string username in names)
                    await AddMemberRowAsync(username);
            }
            catch (Exception ex)
            {
                ShowStatus("Could not load the group.");
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // One row per member: a small picture + the display name + @username. Tap it to open their profile.
        private async Task AddMemberRowAsync(string username)
        {
            ProfileInfo info = await ProfileCache.GetAsync(username);

            // The round picture: the first letter, and the photo on top of it (if there is one).
            Label letter = new Label();
            if (string.IsNullOrEmpty(info.Display))
                letter.Text = "?";
            else
                letter.Text = info.Display.Substring(0, 1).ToUpperInvariant();
            letter.TextColor = Theme.Text;
            letter.FontAttributes = FontAttributes.Bold;
            letter.HorizontalOptions = LayoutOptions.Center;
            letter.VerticalOptions = LayoutOptions.Center;

            Grid picture = new Grid();
            picture.Children.Add(letter);
            if (info.Avatar != null)
            {
                Image photo = new Image();
                photo.Source = ChatItem.PictureFromBytes(info.Avatar);
                photo.Aspect = Aspect.AspectFill;
                picture.Children.Add(photo);
            }

            Border circle = new Border();
            circle.WidthRequest = 40;
            circle.HeightRequest = 40;
            circle.StrokeThickness = 0;
            circle.StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(20) };
            circle.BackgroundColor = Theme.AvatarTint(username.Length);
            circle.Content = picture;

            // The names.
            Label display = new Label();
            display.Text = info.Display;
            display.TextColor = Theme.Text;
            display.FontSize = 15;
            display.FontAttributes = FontAttributes.Bold;

            Label user = new Label();
            user.Text = "@" + username;
            user.TextColor = Theme.Muted;
            user.FontSize = 12;

            VerticalStackLayout texts = new VerticalStackLayout();
            texts.Spacing = 1;
            texts.VerticalOptions = LayoutOptions.Center;
            texts.Children.Add(display);
            texts.Children.Add(user);

            HorizontalStackLayout row = new HorizontalStackLayout();
            row.Spacing = 12;
            row.Children.Add(circle);
            row.Children.Add(texts);

            // The row remembers the username in ClassId, so one method handles the tap of every row.
            row.ClassId = username;
            TapGestureRecognizer tap = new TapGestureRecognizer();
            tap.Tapped += OnMemberTapped;
            row.GestureRecognizers.Add(tap);
            MembersList.Children.Add(row);
        }

        private async void OnMemberTapped(object sender, TappedEventArgs e)
        {
            View row = (View)sender;
            await Navigation.PushAsync(new ProfilePage(row.ClassId, false));
        }

        private void ShowPicture(byte[] jpeg)
        {
            GroupImage.Source = ChatItem.PictureFromBytes(jpeg);
            GroupImage.IsVisible = true;
            InitialLabel.IsVisible = false;
        }

        private void ShowStatus(string message)
        {
            StatusLabel.Text = message;
            StatusLabel.IsVisible = true;
        }

        // =================== THE PICTURE ===================

        private async void OnChangePhotoClicked(object sender, EventArgs e)
        {
            ChangePhotoButton.IsEnabled = false;
            try
            {
                PickOptions options = new PickOptions();
                options.PickerTitle = "Choose a group picture";
                options.FileTypes = FilePickerFileType.Images;
                FileResult file = await FilePicker.Default.PickAsync(options);
                if (file == null)
                    return;

                byte[] jpeg;
                using (Stream stream = await file.OpenReadAsync())
                {
                    jpeg = await Task.Run(() => ImageHelper.ShrinkToJpeg(stream, 256, 80));
                }

                string reply = await UserSession.Connection.RequestAsync(
                    "SETGROUPAVATAR|" + conversationId + "|" + Convert.ToBase64String(jpeg));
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
                string reply = await UserSession.Connection.RequestAsync("SETGROUPAVATAR|" + conversationId + "|");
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

        // =================== THE DESCRIPTION ===================

        private async void OnSaveClicked(object sender, EventArgs e)
        {
            StatusLabel.IsVisible = false;
            string bio = "";
            if (BioEditor.Text != null)
                bio = BioEditor.Text.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (bio.Contains("|"))
            {
                ShowStatus("The | symbol can't be used.");
                return;
            }

            SaveButton.IsEnabled = false;
            try
            {
                string reply = await UserSession.Connection.RequestAsync("SETGROUP|" + conversationId + "|" + bio);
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
