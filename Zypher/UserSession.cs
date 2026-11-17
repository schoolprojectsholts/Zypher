using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Zypher
{
    // Holds information about the currently logged-in user for the duration
    // of the app session. Other pages can read this after a successful login.
    // Note: we never store the raw password - only its hash.
    public static class UserSession
    {
        public static string? Username { get; set; }
        public static string? PasswordHash { get; set; }

        // Lets the app log in again by itself after the server restarts (see Sessions.cs on the server).
        // Kept only in memory: closing the app or logging out forgets it.
        public static string? SessionToken { get; set; }

        // Shared connection to the server, available to any page once logged in.
        public static ChatClient Connection { get; } = new ChatClient();

        public static bool IsLoggedIn => !string.IsNullOrEmpty(Username);

        // Called once right after a successful login (password or Google).
        public static async Task AfterLoginAsync()
        {
            try
            {
                string reply = await Connection.RequestAsync("SESSION");
                if (reply.StartsWith("SESSION|")) SessionToken = reply.Substring("SESSION|".Length);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
            LocalNet.Start();   // listen for other Zypher apps on this Wi-Fi, in case the server goes down
        }

        public static void Clear()
        {
            LocalNet.Stop();
            Username = null;
            PasswordHash = null;
            SessionToken = null;
            Connection.Disconnect();
        }
    }
}

