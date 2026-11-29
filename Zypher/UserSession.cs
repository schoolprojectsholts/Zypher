using System;
using System.Threading.Tasks;

namespace Zypher
{
    // Information about the logged-in user, for as long as the app is open.
    // Every page can read it after the login. We never keep the password itself - only its hash.
    public static class UserSession
    {
        public static string Username { get; set; }
        public static string PasswordHash { get; set; }

        // Lets the app log in again by itself after the server restarts (see Sessions.cs on the server).
        // Kept only in memory: closing the app or logging out forgets it.
        public static string SessionToken { get; set; }

        // The one connection to the server, used by every page.
        public static ChatClient Connection { get; } = new ChatClient();

        public static bool IsLoggedIn
        {
            get { return !string.IsNullOrEmpty(Username); }
        }

        // Called once, right after a successful login (password or Google).
        public static async Task AfterLoginAsync()
        {
            try
            {
                string reply = await Connection.RequestAsync("SESSION");
                if (reply.StartsWith("SESSION|"))
                    SessionToken = reply.Substring(8);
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
