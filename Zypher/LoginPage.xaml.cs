using System;
using System.Threading.Tasks;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Controls.Shapes;
using Microsoft.Maui.Devices;
using Microsoft.Maui.Graphics;

namespace Zypher
{
    public partial class LoginPage : ContentPage
    {
        private bool isPasswordHidden = true;

        public LoginPage()
        {
            InitializeComponent();

            // Google sign-in opens the browser and waits on 127.0.0.1, which is set up for Windows only.
            GoogleButton.IsVisible = DeviceInfo.Platform == DevicePlatform.WinUI;
        }

        protected override void OnAppearing()
        {
            base.OnAppearing();
            // Coming back after logging out or from sign up: start with an empty password box.
            PasswordEntry.Text = "";
            BuildThemeDots();   // the theme may have been changed on the profile page
            HideError();
            ShowServerAddress();
        }

        // =================== THE SERVER ADDRESS ===================

        private void ShowServerAddress()
        {
            ServerLabel.Text = "Server: " + UserSession.Connection.ServerIp;
        }

        // "Change": asks for the IP address of the computer that runs ZypherServer.
        private async void OnChangeServerTapped(object sender, EventArgs e)
        {
            string typed = await DisplayPromptAsync("Server address",
                "The IP address of the computer running ZypherServer.\n" +
                "Same computer: 127.0.0.1   Android emulator: 10.0.2.2",
                "Save", "Cancel", "192.168.1.20", 100, Microsoft.Maui.Keyboard.Url, UserSession.Connection.ServerIp);

            if (typed == null)
                return;   // Cancel
            typed = typed.Trim();

            if (!ChatClient.IsValidServerAddress(typed))
            {
                ShowError("That is not a valid server address.");
                return;
            }

            UserSession.Connection.SetServerIp(typed);
            ShowServerAddress();
            HideError();
        }

        private async void OnLoginClicked(object sender, EventArgs e)
        {
            HideError();

            string username = Input.TextOf(UsernameEntry);
            string password = Input.RawTextOf(PasswordEntry);
            if (username == "" || password.Trim() == "")
            {
                ShowError("Please enter both username and password.");
                return;
            }
            // Check the username before sending it: a wrong one (spaces, '|', too long...) would never
            // log in anyway, and '|' would even break the LOGIN command into wrong parts.
            if (!Input.IsValidUsername(username))
            {
                ShowError("Username must be 3-20 letters, numbers or underscores.");
                return;
            }

            // Hash it right away: the password itself is never sent or saved anywhere.
            string passwordHash = CryptoHelper.HashPassword(password);

            SetLoading(true);
            try
            {
                // We don't ask the server first whether the username exists: an answer like that would
                // let anyone find out who has an account. A wrong username and a wrong password get
                // the same answer ("Wrong username or password"), and new users use "Sign up" below.
                string reply = await UserSession.Connection.RequestAsync("LOGIN|" + username + "|" + passwordHash);
                if (reply == "OK")
                {
                    UserSession.Username = username;
                    UserSession.PasswordHash = passwordHash;
                    await OpenHomeAsync();
                }
                else
                {
                    ShowError(ChatClient.ErrorText(reply));
                }
            }
            catch (Exception ex)
            {
                ShowError("Could not reach the server. Is it running?");
                System.Diagnostics.Debug.WriteLine(ex);
            }
            finally
            {
                SetLoading(false);
            }
        }

        private async void OnGoogleClicked(object sender, EventArgs e)
        {
            HideError();
            SetLoading(true);
            try
            {
                string reply = await GoogleSignIn.SignInAsync();
                if (reply.StartsWith("OK|"))
                {
                    UserSession.Username = reply.Substring(3);   // the server tells us our username
                    UserSession.PasswordHash = null;             // no password was typed
                    await OpenHomeAsync();
                }
                else
                {
                    ShowError(ChatClient.ErrorText(reply));
                }
            }
            catch (Exception ex)
            {
                ShowError("Could not reach the server. Is it running?");
                System.Diagnostics.Debug.WriteLine(ex);
            }
            finally
            {
                SetLoading(false);
            }
        }

        // After any successful login: make sure this device has its encryption keys, then open the app.
        private async Task OpenHomeAsync()
        {
            await ChatCrypto.EnsureIdentityAsync();   // the first time: creates this device's key pair
            await UserSession.AfterLoginAsync();
            await Navigation.PushAsync(new HomePage());
        }

        // =================== THE THEME DOTS ===================

        // Each dot shows a theme's background with its accent color in the middle. Tap one to switch.
        private void BuildThemeDots()
        {
            ThemeDots.Children.Clear();
            foreach (ThemeOption option in Theme.All)
            {
                Border dot = MakeThemeDot(option.Id);
                SemanticProperties.SetDescription(dot, option.Name + " theme");
                ThemeDots.Children.Add(dot);

                if (option.Id == Theme.Current)
                    ThemeNameLabel.Text = option.Name;
            }
        }

        private Border MakeThemeDot(string id)
        {
            bool current = id == Theme.Current;

            Border middle = new Border();
            middle.WidthRequest = 12;
            middle.HeightRequest = 12;
            middle.BackgroundColor = Theme.Preview(id, "Accent");
            middle.StrokeThickness = 0;
            middle.StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(6) };
            middle.HorizontalOptions = LayoutOptions.Center;
            middle.VerticalOptions = LayoutOptions.Center;

            Border dot = new Border();
            dot.WidthRequest = 28;
            dot.HeightRequest = 28;
            dot.BackgroundColor = Theme.Preview(id, "Bg");
            dot.StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(14) };
            dot.Content = middle;
            if (current)
            {
                dot.Stroke = new SolidColorBrush(Theme.Text);
                dot.StrokeThickness = 2;
            }
            else
            {
                dot.Stroke = new SolidColorBrush(Theme.Line);
                dot.StrokeThickness = 1;
            }

            // The dot remembers its theme in ClassId, so one method can handle the tap of every dot.
            dot.ClassId = id;
            TapGestureRecognizer tap = new TapGestureRecognizer();
            tap.Tapped += OnThemeDotTapped;
            dot.GestureRecognizers.Add(tap);
            return dot;
        }

        private void OnThemeDotTapped(object sender, TappedEventArgs e)
        {
            Border dot = (Border)sender;
            Theme.Apply(dot.ClassId);
            BuildThemeDots();
        }

        // =================== SMALL THINGS ===================

        private void OnTogglePasswordClicked(object sender, EventArgs e)
        {
            isPasswordHidden = !isPasswordHidden;
            PasswordEntry.IsPassword = isPasswordHidden;
            EyeSlash.IsVisible = !isPasswordHidden;
        }

        private async void OnForgotPasswordTapped(object sender, EventArgs e)
        {
            await Navigation.PushAsync(new ForgotPasswordPage(Input.TextOf(UsernameEntry)));
        }

        private async void OnSignUpTapped(object sender, EventArgs e)
        {
            await Navigation.PushAsync(new RegisterPage(Input.TextOf(UsernameEntry)));
        }

        private void ShowError(string message)
        {
            ErrorLabel.Text = message;
            ErrorLabel.IsVisible = true;
        }

        private void HideError()
        {
            ErrorLabel.IsVisible = false;
            ErrorLabel.Text = "";
        }

        private void SetLoading(bool isLoading)
        {
            LoadingIndicator.IsVisible = isLoading;
            LoadingIndicator.IsRunning = isLoading;
            LoginButton.IsEnabled = !isLoading;
            GoogleButton.IsEnabled = !isLoading;
            if (isLoading)
                LoginButton.Text = "";
            else
                LoginButton.Text = "Log in";
        }
    }
}
