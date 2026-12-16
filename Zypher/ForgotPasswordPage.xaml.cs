using System;
using Microsoft.Maui.Controls;

namespace Zypher
{
    public partial class ForgotPasswordPage : ContentPage
    {
        // What the user typed in step 1 (username or email); needed again in step 2.
        private string identifier = "";

        public ForgotPasswordPage(string prefillUsername)
        {
            InitializeComponent();
            IdentifierEntry.Text = prefillUsername;
        }

        // Step 1: ask the server to email a reset code.
        private async void OnSendCodeClicked(object sender, EventArgs e)
        {
            HideError();

            string typed = Input.TextOf(IdentifierEntry);
            if (typed.Length == 0)
            {
                ShowError("Please enter your username or email.");
                return;
            }
            // A valid username or email can't contain '|' (it separates the parts of a command).
            if (!Input.IsValidUsername(typed) && !Input.IsValidEmail(typed))
            {
                ShowError("That isn't a valid username or email.");
                return;
            }

            SendCodeButton.IsEnabled = false;
            SendCodeButton.Text = "Sending…";
            try
            {
                string reply = await UserSession.Connection.RequestAsync("FORGOT|" + typed);

                if (reply == "CODE_SENT")
                {
                    identifier = typed;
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
                SendCodeButton.Text = "Send code";
            }
        }

        private static bool IsAllDigits(string text)
        {
            foreach (char c in text)
            {
                if (c < '0' || c > '9')
                    return false;
            }
            return true;
        }

        // Step 2: send the code and the new password.
        private async void OnResetClicked(object sender, EventArgs e)
        {
            HideError();

            string code = Input.TextOf(CodeEntry);
            string password = Input.RawTextOf(NewPasswordEntry);
            string confirm = Input.RawTextOf(ConfirmEntry);

            if (code.Length != 6 || !IsAllDigits(code))
            {
                ShowError("Please enter the 6-digit code.");
                return;
            }
            if (!Input.IsStrongPassword(password))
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
            ResetButton.Text = "Resetting…";
            try
            {
                string reply = await UserSession.Connection.RequestAsync("RESET|" + identifier + "|" + code + "|" + newHash);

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
                ResetButton.Text = "Reset password";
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
