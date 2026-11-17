using System;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Maui.Controls;

namespace Zypher
{
    public partial class RegisterPage : ContentPage
    {
        private static readonly Regex UsernameRegex = new(@"^[A-Za-z0-9_]{3,20}$");
        private static readonly Regex EmailRegex = new(@"^[^@\s|]+@[^@\s|]+\.[^@\s|]+$");

        public RegisterPage(string prefillUsername = "")
        {
            InitializeComponent();
            UsernameEntry.Text = prefillUsername;
        }

        private async void OnRegisterClicked(object sender, EventArgs e)
        {
            HideError();

            string username = UsernameEntry.Text?.Trim() ?? "";
            string email = EmailEntry.Text?.Trim() ?? "";
            string password = PasswordEntry.Text ?? "";
            string confirm = ConfirmEntry.Text ?? "";

            if (!UsernameRegex.IsMatch(username))
            {
                ShowError("Username must be 3-20 letters, numbers or underscores.");
                return;
            }
            if (!EmailRegex.IsMatch(email))
            {
                ShowError("Please enter a valid email address.");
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

            string passwordHash = CryptoHelper.HashPassword(password);

            SetBusy(true);
            try
            {
                string reply = await UserSession.Connection.RequestAsync($"REGISTER|{username}|{email}|{passwordHash}");

                if (reply == "CODE_SENT")
                    await Navigation.PushAsync(new VerifyCodePage(username, email, passwordHash));
                else
                    ShowError(ChatClient.ErrorText(reply));
            }
            catch (Exception ex)
            {
                ShowError("Could not reach the server. Is it running?");
                System.Diagnostics.Debug.WriteLine(ex);
            }
            finally
            {
                SetBusy(false);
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

        private void SetBusy(bool busy)
        {
            RegisterButton.IsEnabled = !busy;
            RegisterButton.Text = busy ? "SENDING..." : "SEND VERIFICATION CODE";
        }
    }
}
