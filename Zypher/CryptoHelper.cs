using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Zypher
{
    public static class CryptoHelper
    {
        // The password is never sent as it is: the app sends its SHA-256 (64 hex characters).
        // The server then hashes it again with a salt before saving it.
        public static string HashPassword(string password)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(password);
            byte[] hashBytes = SHA256.HashData(bytes);
            return Convert.ToHexString(hashBytes);
        }
    }

    // Small helpers for reading what the user typed on the login and sign-up pages.
    public static class Input
    {
        // The same rules as on the server (Program.cs), so mistakes are caught before anything is sent.
        private static Regex UsernameRegex = new Regex(@"^[A-Za-z0-9_]{3,20}$");
        private static Regex EmailRegex = new Regex(@"^[^@\s|]+@[^@\s|]+\.[^@\s|]+$");

        // 3-20 English letters, digits or _ (no spaces, no '|', which separates the parts of a command).
        public static bool IsValidUsername(string username)
        {
            return UsernameRegex.IsMatch(username);
        }

        public static bool IsValidEmail(string email)
        {
            return EmailRegex.IsMatch(email);
        }

        // The text of an Entry without spaces at the ends ("" if it is empty).
        public static string TextOf(Microsoft.Maui.Controls.Entry entry)
        {
            if (entry.Text == null)
                return "";
            return entry.Text.Trim();
        }

        // The same, but without trimming (spaces are part of a password).
        public static string RawTextOf(Microsoft.Maui.Controls.Entry entry)
        {
            if (entry.Text == null)
                return "";
            return entry.Text;
        }

        // At least 8 characters, with at least one letter and one digit.
        public static bool IsStrongPassword(string password)
        {
            if (password.Length < 8)
                return false;

            bool hasLetter = false;
            bool hasDigit = false;
            foreach (char c in password)
            {
                if (char.IsLetter(c))
                    hasLetter = true;
                if (char.IsDigit(c))
                    hasDigit = true;
            }
            return hasLetter && hasDigit;
        }
    }
}
