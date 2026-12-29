using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Maui.Storage;

namespace Zypher
{
    // Small values that protect against a "man in the middle" and must not be changed by someone else:
    // the server's trusted certificate fingerprint, and the trusted keys of my contacts.
    // They are kept in SecureStorage (locked by the operating system: DPAPI on Windows, Keystore on
    // Android), not in Preferences (a normal file that any program on the computer could edit, for example
    // to swap the trusted fingerprint for an attacker's).
    //
    // SecureStorage can only be used with await, but the certificate check during the TLS handshake can't
    // await. So all the values are kept as ONE SecureStorage entry, loaded once (LoadAsync, before connecting
    // and after login) into a Dictionary, read from memory, and saved again in the background on every change.
    public static class SecureSettings
    {
        private const string StorageKey = "zypher_secure_settings";

        private static Dictionary<string, string> values = new Dictionary<string, string>();
        private static bool loaded;

        // False if SecureStorage didn't work on this device: then the trusted values live only until the app
        // closes, and the user is warned (ChatPage) that they will be asked to trust again next time.
        public static bool Available { get; private set; } = true;
        private static SemaphoreSlim saveLock = new SemaphoreSlim(1, 1);   // one save at a time, in order

        // Reads the saved values (only the first time). Each line is  key<TAB>value.
        public static async Task LoadAsync()
        {
            if (loaded)
                return;
            try
            {
                string text = await SecureStorage.Default.GetAsync(StorageKey);
                if (!string.IsNullOrEmpty(text))
                {
                    lock (values)
                    {
                        foreach (string line in text.Split('\n'))
                        {
                            string[] f = line.Split('\t');
                            if (f.Length == 2 && f[0].Length > 0)
                                values[f[0]] = f[1];
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // No working SecureStorage on this device: the values live only until the app closes
                // (safer than writing them to a plain file).
                System.Diagnostics.Debug.WriteLine(ex);
                Available = false;
            }
            loaded = true;
        }

        // The saved value, or "" if there is none.
        public static string Get(string key)
        {
            lock (values)
            {
                if (values.ContainsKey(key))
                    return values[key];
            }

            // Older versions of the app saved these in Preferences. Move such a value here and delete the plain copy.
            if (Preferences.Default.ContainsKey(key))
            {
                string old = Preferences.Default.Get(key, "");
                Preferences.Default.Remove(key);
                if (old.Length > 0)
                    Set(key, old);
                return old;
            }
            return "";
        }

        public static void Set(string key, string value)
        {
            if (key.Contains('\t') || key.Contains('\n') || value.Contains('\t') || value.Contains('\n'))
                return;   // never: these only hold names and hex strings
            lock (values)
            {
                values[key] = value;
            }
            Task saving = SaveAsync();   // in the background
        }

        private static async Task SaveAsync()
        {
            await saveLock.WaitAsync();
            try
            {
                StringBuilder text = new StringBuilder();
                lock (values)
                {
                    foreach (KeyValuePair<string, string> pair in values)
                        text.Append(pair.Key).Append('\t').Append(pair.Value).Append('\n');
                }
                await SecureStorage.Default.SetAsync(StorageKey, text.ToString());
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
            finally
            {
                saveLock.Release();
            }
        }
    }
}
