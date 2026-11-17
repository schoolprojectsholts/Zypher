using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Zypher
{
    public class ProfileInfo
    {
        public string Username { get; set; } = "";
        public string Display { get; set; } = "";   // display name, or the username if none was set
        public byte[] Avatar { get; set; }          // JPEG bytes, or null
    }

    // Remembers other people's name + picture so each one is only requested from the server once.
    public static class ProfileCache
    {
        private static readonly Dictionary<string, Task<ProfileInfo>> Cache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly object Gate = new();

        public static Task<ProfileInfo> GetAsync(string username)
        {
            lock (Gate)
            {
                if (!Cache.TryGetValue(username, out Task<ProfileInfo> task))
                {
                    task = LoadAsync(username);
                    Cache[username] = task;
                }
                return task;
            }
        }

        // Call after a profile changes so the next lookup asks the server again.
        public static void Forget(string username)
        {
            if (string.IsNullOrEmpty(username)) return;
            lock (Gate) Cache.Remove(username);
        }

        private static async Task<ProfileInfo> LoadAsync(string username)
        {
            var fallback = new ProfileInfo { Username = username, Display = username };
            try
            {
                await Task.Yield();   // let GetAsync finish storing the task first
                string reply = await UserSession.Connection.RequestAsync("PROFILE|" + username);
                if (reply == null || !reply.StartsWith("PROFILE|"))
                {
                    Forget(username);
                    return fallback;
                }

                string[] f = reply.Substring(8).Split('\t');
                string display = f.Length > 1 ? f[1] : "";
                string avatar = f.Length > 3 ? f[3] : "";
                return new ProfileInfo
                {
                    Username = username,
                    Display = display.Length > 0 ? display : username,
                    Avatar = avatar.Length > 0 ? Convert.FromBase64String(avatar) : null
                };
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                Forget(username);
                return fallback;
            }
        }
    }
}
