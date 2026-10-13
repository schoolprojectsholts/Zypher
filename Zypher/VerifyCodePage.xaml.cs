using System;
using System.Threading.Tasks;
using Microsoft.Maui.Controls;

namespace Zypher
{
    public partial class VerifyCodePage : ContentPage
    {
        private readonly string _username;
        private readonly string _email;
        private readonly string _passwordHash;
        private bool _resendCooldown;

        public VerifyCodePage(string username, string email, string passwordHash)
        {
            InitializeComponent();
            _username = username;
            _email = email;
            _passwordHash = passwordHash;
            InfoLabel.Text = $"We sent a 6-digit code to\n{email}\nIt expires in 10 minutes.";
        }

        private async void OnVerifyClicked(object sender, EventArgs e)
        {
            HideError();

            string code = CodeEntry.Text?.Trim() ?? "";
            if (code.Length != 6)
            {
                ShowError("Please enter the 6-digit code.");
                return;
            }

            VerifyButton.IsEnabled = false;
            VerifyButton.Text = "CHECKING...";
            try
            {
                string reply = await UserSession.Connection.RequestAsync($"VERIFY|{_username}|{code}");

                if (reply == "OK")
                {
                    await DisplayAlert("Verified", "Your account is ready. Please log in.", "OK");
                    await Navigation.PopToRootAsync(); // back to the login page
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
                VerifyButton.IsEnabled = true;
                VerifyButton.Text = "VERIFY";
            }
        }

        private async void OnResendTapped(object sender, EventArgs e)
        {
            if (_resendCooldown) return;
            HideError();

            try
            {
                string reply = await UserSession.Connection.RequestAsync($"REGISTER|{_username}|{_email}|{_passwordHash}");

                if (reply == "CODE_SENT")
                {
                    await DisplayAlert("Code sent", "A new code was sent to your email.", "OK");
                    _resendCooldown = true;
                    ResendLabel.Opacity = 0.4;
                    await Task.Delay(TimeSpan.FromSeconds(30));
                    _resendCooldown = false;
                    ResendLabel.Opacity = 1;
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
        }

        private async void OnBackTapped(object sender, EventArgs e)
        {
            await Navigation.PopAsync();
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
    }
}
