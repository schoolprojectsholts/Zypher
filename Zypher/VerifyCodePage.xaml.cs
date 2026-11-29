using System;
using System.Threading.Tasks;
using Microsoft.Maui.Controls;

namespace Zypher
{
    public partial class VerifyCodePage : ContentPage
    {
        private string username;
        private string email;
        private string passwordHash;
        private bool resendCooldown;   // true for 30 seconds after "send again"

        public VerifyCodePage(string username, string email, string passwordHash)
        {
            InitializeComponent();
            this.username = username;
            this.email = email;
            this.passwordHash = passwordHash;
            InfoLabel.Text = "We sent a 6-digit code to\n" + email + "\nIt expires in 10 minutes.";
        }

        private async void OnVerifyClicked(object sender, EventArgs e)
        {
            HideError();

            string code = Input.TextOf(CodeEntry);
            if (code.Length != 6)
            {
                ShowError("Please enter the 6-digit code.");
                return;
            }

            VerifyButton.IsEnabled = false;
            VerifyButton.Text = "Checking…";
            try
            {
                string reply = await UserSession.Connection.RequestAsync("VERIFY|" + username + "|" + code);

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
                VerifyButton.Text = "Verify";
            }
        }

        private async void OnResendTapped(object sender, EventArgs e)
        {
            if (resendCooldown)
                return;
            HideError();

            try
            {
                string reply = await UserSession.Connection.RequestAsync("REGISTER|" + username + "|" + email + "|" + passwordHash);

                if (reply == "CODE_SENT")
                {
                    await DisplayAlert("Code sent", "A new code was sent to your email.", "OK");
                    resendCooldown = true;
                    ResendLabel.Opacity = 0.4;
                    await Task.Delay(30000);
                    resendCooldown = false;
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
