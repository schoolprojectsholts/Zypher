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

        // Shared connection to the server, available to any page once logged in.
        public static ChatClient Connection { get; } = new ChatClient();

        public static bool IsLoggedIn => !string.IsNullOrEmpty(Username);

        public static void Clear()
        {
            Username = null;
            PasswordHash = null;
            Connection.Disconnect();
        }
    }
}

