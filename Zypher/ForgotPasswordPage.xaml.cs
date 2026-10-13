using System;
using System.Linq;
using Microsoft.Maui.Controls;

namespace Zypher
{
    public partial class ForgotPasswordPage : ContentPage
    {
        // What the user typed in step 1 (username or email); needed again in step 2.
        private string _identifier = "";

        public ForgotPasswordPage(string prefillUsername = "")
        {
            InitializeComponent();
            IdentifierEntry.Text = prefillUsername;
        }

        // Step 1: ask the server to email a reset code.
        private async void OnSendCodeClicked(object sender, EventArgs e)
        {
            HideError();

            string identifier = IdentifierEntry.Text?.Trim() ?? "";
            if (identifier.Length == 0)
            {
                ShowError("Please enter your username or email.");
                return;
            }

            SendCodeButton.IsEnabled = false;
            SendCodeButton.Text = "SENDING...";
            try
            {
                string reply = await UserSession.Connection.RequestAsync($"FORGOT|{identifier}");

                if (reply == "CODE_SENT")
                {
                    _identifier = identifier;
                    Step1Panel.IsVisible = false;
                    Step2Panel.IsVisible = true;
                    InfoLabel.Text = "If an account exists, we sent a 6-digit code to its email.\nEnter it below with your new password.";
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
                SendCodeButton.IsEnabled = true;
                SendCodeButton.Text = "SEND CODE";
            }
        }

        // Step 2: send the code and the new password.
        private async void OnResetClicked(object sender, EventArgs e)
        {
            HideError();

            string code = CodeEntry.Text?.Trim() ?? "";
            string password = NewPasswordEntry.Text ?? "";
            string confirm = ConfirmEntry.Text ?? "";

            if (code.Length != 6)
            {
                ShowError("Please enter the 6-digit code.");
                return;
            }
            if (password.Length < 8 || !password.Any(char.IsLetter) || !password.Any(char.IsDigit))
            {
                ShowError("Password must be at least 8 characters and include letters and numbers.");
                return;
            }
            if (password != confirm)
            {
                ShowError("Passwords do not match.");
                return;
            }

            string newHash = CryptoHelper.HashPassword(password);

            ResetButton.IsEnabled = false;
            ResetButton.Text = "RESETTING...";
            try
            {
                string reply = await UserSession.Connection.RequestAsync($"RESET|{_identifier}|{code}|{newHash}");

                if (reply == "OK")
                {
                    await DisplayAlert("Password changed", "You can now log in with your new password.", "OK");
                    await Navigation.PopToRootAsync();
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
                ResetButton.IsEnabled = true;
                ResetButton.Text = "RESET PASSWORD";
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
