using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Zypher
{
    // A person's name and picture.
    public class ProfileInfo
    {
        public string Username { get; set; } = "";
        public string Display { get; set; } = "";   // the display name, or the username if none was set
        public byte[] Avatar { get; set; }          // the picture (JPEG bytes), or null
    }

    // Remembers other people's name + picture, so each one is asked from the server only once.
    public static class ProfileCache
    {
        // We keep the Task itself (not only the answer), so that when 10 messages of the same person
        // ask for the profile at the same time, there is still only one request to the server.
        private static Dictionary<string, Task<ProfileInfo>> Cache =
            new Dictionary<string, Task<ProfileInfo>>(StringComparer.OrdinalIgnoreCase);

        public static Task<ProfileInfo> GetAsync(string username)
        {
            lock (Cache)
            {
                if (!Cache.ContainsKey(username))
                    Cache[username] = LoadAsync(username);
                return Cache[username];
            }
        }

        // Called after a profile changes, so the next time we ask the server again.
        public static void Forget(string username)
        {
            if (string.IsNullOrEmpty(username))
                return;
            lock (Cache)
            {
                Cache.Remove(username);
            }
        }

        private static async Task<ProfileInfo> LoadAsync(string username)
        {
            ProfileInfo fallback = new ProfileInfo();
            fallback.Username = username;
            fallback.Display = username;

            try
            {
                await Task.Yield();   // let GetAsync finish saving the task first

                // PROFILE|username<TAB>displayName<TAB>bio<TAB>pictureBase64
                string reply = await UserSession.Connection.RequestAsync("PROFILE|" + username);
                if (reply == null || !reply.StartsWith("PROFILE|"))
                {
                    Forget(username);
                    return fallback;
                }

                string[] f = reply.Substring(8).Split('\t');
                ProfileInfo info = new ProfileInfo();
                info.Username = username;
                info.Display = username;
                if (f.Length > 1 && f[1].Length > 0)
                    info.Display = f[1];
                if (f.Length > 3 && f[3].Length > 0)
                    info.Avatar = Convert.FromBase64String(f[3]);
                return info;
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
