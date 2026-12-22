using System;
using System.Threading.Tasks;

namespace Zypher
{
    // Information about the logged-in user, for as long as the app is open.
    // Every page can read it after the login. Neither the password nor its hash is kept after the login:
    // the SHA-256 the app sends works like the password itself, so it isn't left lying in memory.
    public static class UserSession
    {
        public static string Username { get; set; }

        // Lets the app log in again by itself after the server restarts (see Sessions.cs on the server).
        // Kept only in memory: closing the app or logging out forgets it.
        // It works only once: every RESUME gives back a new token, which replaces this one.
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

        // Logging out: first tell the server to delete the session token (so nobody can use it again),
        // then forget everything here. If the server can't be reached, we still log out in the app.
        public static async Task LogoutAsync()
        {
            string token = SessionToken;
            if (token != null)
            {
                try
                {
                    await Connection.RequestAsync("LOGOUT|" + token);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(ex);
                }
            }
            Clear();
        }

        public static void Clear()
        {
            LocalNet.Stop();
            Username = null;
            SessionToken = null;
            Connection.Disconnect();
        }
    }
}
