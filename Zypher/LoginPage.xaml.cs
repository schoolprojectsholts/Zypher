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
        private bool _isPasswordHidden = true;

        public LoginPage()
        {
            InitializeComponent();

            // Google sign-in uses a loopback socket + the system browser, which is set up for Windows.
            GoogleButton.IsVisible = DeviceInfo.Platform == DevicePlatform.WinUI;
        }

        protected override void OnAppearing()
        {
            base.OnAppearing();
            // Coming back from the chat (log out) or from sign up: start with a clean password box.
            PasswordEntry.Text = string.Empty;
            BuildThemeDots();   // the theme may have been changed on the profile page before logging out
            HideError();
        }

        private async void OnLoginClicked(object sender, EventArgs e)
        {
            HideError();

            string username = UsernameEntry.Text?.Trim();
            string password = PasswordEntry.Text;

            if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
            {
                ShowError("Please enter both username and password.");
                return;
            }

            // Hash immediately - the raw password never gets stored anywhere.
            string passwordHash = CryptoHelper.HashPassword(password);
            password = string.Empty;

            SetLoading(true);

            try
            {
                // Step 1: does this user exist?
                string exists = await UserSession.Connection.RequestAsync($"CHECK|{username}");

                if (exists != "EXISTS")
                {
                    SetLoading(false);
                    bool signUp = await DisplayAlert(
                        "Account not found",
                        $"There is no account named \"{username}\". Would you like to create one?",
                        "Sign up", "Cancel");

                    if (signUp)
                        await Navigation.PushAsync(new RegisterPage(username));
                    return;
                }

                // Step 2: log in.
                string reply = await UserSession.Connection.RequestAsync($"LOGIN|{username}|{passwordHash}");

                if (reply == "OK")
                {
                    UserSession.Username = username;
                    UserSession.PasswordHash = passwordHash;
                    await ChatCrypto.EnsureIdentityAsync();
                    await UserSession.AfterLoginAsync();   // makes this device's encryption key (first login) and shares the public half
                    await Navigation.PushAsync(new HomePage());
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

        // ---------- theme dots ----------

        // Each dot shows a theme's background with its accent color in the middle. Tap one to switch.
        private void BuildThemeDots()
        {
            ThemeDots.Children.Clear();
            foreach (Theme.Option option in Theme.All)
            {
                string id = option.Id;
                bool current = id == Theme.Current;

                var dot = new Border
                {
                    WidthRequest = 28,
                    HeightRequest = 28,
                    BackgroundColor = Theme.Preview(id, "Bg"),
                    Stroke = new SolidColorBrush(current ? Theme.Text : Theme.Line),
                    StrokeThickness = current ? 2 : 1,
                    StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(14) },
                    Content = new Border
                    {
                        WidthRequest = 12,
                        HeightRequest = 12,
                        BackgroundColor = Theme.Preview(id, "Accent"),
                        StrokeThickness = 0,
                        StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(6) },
                        HorizontalOptions = LayoutOptions.Center,
                        VerticalOptions = LayoutOptions.Center
                    }
                };
                SemanticProperties.SetDescription(dot, option.Name + " theme");

                var tap = new TapGestureRecognizer();
                tap.Tapped += (s, e) =>
                {
                    Theme.Apply(id);
                    BuildThemeDots();
                };
                dot.GestureRecognizers.Add(tap);
                ThemeDots.Children.Add(dot);

                if (current) ThemeNameLabel.Text = option.Name;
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
                    await ChatCrypto.EnsureIdentityAsync();
                    await UserSession.AfterLoginAsync();
                    await Navigation.PushAsync(new HomePage());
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

        private void OnTogglePasswordClicked(object sender, EventArgs e)
        {
            _isPasswordHidden = !_isPasswordHidden;
            PasswordEntry.IsPassword = _isPasswordHidden;
            EyeSlash.IsVisible = !_isPasswordHidden;
        }

        private async void OnForgotPasswordTapped(object sender, EventArgs e)
        {
            await Navigation.PushAsync(new ForgotPasswordPage(UsernameEntry.Text?.Trim() ?? ""));
        }

        private async void OnSignUpTapped(object sender, EventArgs e)
        {
            await Navigation.PushAsync(new RegisterPage(UsernameEntry.Text?.Trim() ?? ""));
        }

        private void ShowError(string message)
        {
            ErrorLabel.Text = message;
            ErrorLabel.IsVisible = true;
        }

        private void HideError()
        {
            ErrorLabel.IsVisible = false;
            ErrorLabel.Text = string.Empty;
        }

        private void SetLoading(bool isLoading)
        {
            LoadingIndicator.IsVisible = isLoading;
            LoadingIndicator.IsRunning = isLoading;
            LoginButton.IsEnabled = !isLoading;
            GoogleButton.IsEnabled = !isLoading;
            LoginButton.Text = isLoading ? "" : "Log in";
        }
    }
}