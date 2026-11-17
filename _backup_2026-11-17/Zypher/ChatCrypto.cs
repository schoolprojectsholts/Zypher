using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Maui.Storage;

namespace Zypher
{
    // End-to-end encryption.
    //
    //  * Every user has a key pair (ECDH, curve P-256). The PRIVATE key is made on this device, kept in
    //    secure storage and never sent anywhere. The PUBLIC key is uploaded to the server.
    //  * Every chat has one random 256-bit AES key. It is "wrapped" (locked) for each member with a key
    //    that only that member's private key + the wrapper's public key can produce, and the server
    //    stores the locked copies. The server cannot unlock them.
    //  * Messages, photos and GIF links are encrypted on the sender's device with AES-GCM using the chat
    //    key, and decrypted on the receivers' devices. The server only ever sees scrambled text.
    //
    // Encrypted text looks like  ENC1:base64( nonce(12) + tag(16) + encryptedBytes ).
    public static class ChatCrypto
    {
        public const string Prefix = "ENC1:";

        private static ECDiffieHellman _identity;     // my key pair
        private static string _identityUser;          // whose key pair it is
        private static string _publicKeyBase64;
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte[]> ChatKeys = new();
        private static readonly Dictionary<int, DateTime> LastSync = new();
        private static readonly System.Threading.SemaphoreSlim KeyLock = new(1, 1);

        // ---------- my own key pair ----------

        // Call right after a successful login. Makes the key pair on the first login on this device.
        public static async Task<bool> EnsureIdentityAsync()
        {
            try
            {
                string user = (UserSession.Username ?? "").ToLowerInvariant();
                if (user.Length == 0) return false;

                ChatKeys.Clear();
                LastSync.Clear();
                _identity?.Dispose();
                _identity = null;
                _identityUser = null;

                string storageKey = "zypher_private_key_" + user;
                string saved = await LoadAsync(storageKey);

                var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
                bool loaded = false;
                if (!string.IsNullOrEmpty(saved))
                {
                    try
                    {
                        key.ImportPkcs8PrivateKey(Convert.FromBase64String(saved), out _);
                        loaded = true;
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine(ex);
                    }
                }
                if (!loaded)
                {
                    key.Dispose();
                    key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
                    await SaveAsync(storageKey, Convert.ToBase64String(key.ExportPkcs8PrivateKey()));
                }

                _identity = key;
                _identityUser = user;
                _publicKeyBase64 = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());

                string reply = await UserSession.Connection.RequestAsync("SETPUBKEY|" + _publicKeyBase64);
                return reply == "OK";
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                return false;
            }
        }

        private static bool Ready =>
            _identity != null && string.Equals(_identityUser, UserSession.Username, StringComparison.OrdinalIgnoreCase);

        // The private key goes into secure storage. If a device has none, plain app preferences are used instead.
        private static async Task<string> LoadAsync(string key)
        {
            try
            {
                string v = await SecureStorage.Default.GetAsync(key);
                if (!string.IsNullOrEmpty(v)) return v;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
            string p = Preferences.Default.Get(key, "");
            return p.Length > 0 ? p : null;
        }

        private static async Task SaveAsync(string key, string value)
        {
            try
            {
                await SecureStorage.Default.SetAsync(key, value);
                return;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
            Preferences.Default.Set(key, value);
        }

        // ---------- locking / unlocking keys ----------

        private static byte[] SharedKey(byte[] otherPublicSpki, string info)
        {
            using var other = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            other.ImportSubjectPublicKeyInfo(otherPublicSpki, out _);
            return _identity.DeriveKeyFromHash(other.PublicKey, HashAlgorithmName.SHA256, null, Encoding.UTF8.GetBytes(info));
        }

        private static string WrapInfo(int conv, string wrapper, string recipient) =>
            "zypher-wrap|" + conv + "|" + wrapper.ToLowerInvariant() + "|" + recipient.ToLowerInvariant();

        private static string WrapFor(int conv, byte[] chatKey, string recipient, string recipientPublic)
        {
            string info = WrapInfo(conv, UserSession.Username, recipient);
            byte[] kek = SharedKey(Convert.FromBase64String(recipientPublic), info);
            return Convert.ToBase64String(Seal(kek, chatKey, Encoding.UTF8.GetBytes(info)));
        }

        private static byte[] Unwrap(int conv, string wrapper, string wrapperPublic, string wrapped)
        {
            string info = WrapInfo(conv, wrapper, UserSession.Username);
            byte[] kek = SharedKey(Convert.FromBase64String(wrapperPublic), info);
            return Open(kek, Convert.FromBase64String(wrapped), Encoding.UTF8.GetBytes(info));
        }

        // ---------- AES-GCM ----------

        private static byte[] Seal(byte[] key, byte[] plain, byte[] aad)
        {
            byte[] nonce = RandomNumberGenerator.GetBytes(12);
            byte[] tag = new byte[16];
            byte[] cipher = new byte[plain.Length];
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, plain, cipher, tag, aad);

            byte[] result = new byte[12 + 16 + cipher.Length];
            Buffer.BlockCopy(nonce, 0, result, 0, 12);
            Buffer.BlockCopy(tag, 0, result, 12, 16);
            Buffer.BlockCopy(cipher, 0, result, 28, cipher.Length);
            return result;
        }

        private static byte[] Open(byte[] key, byte[] data, byte[] aad)
        {
            if (data.Length < 28) throw new CryptographicException("Data too short.");
            byte[] nonce = data.AsSpan(0, 12).ToArray();
            byte[] tag = data.AsSpan(12, 16).ToArray();
            byte[] cipher = data.AsSpan(28).ToArray();
            byte[] plain = new byte[cipher.Length];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, cipher, tag, plain, aad);
            return plain;
        }

        // ---------- the chat key ----------

        // Returns the chat's key, or null if this device doesn't have it (yet).
        // With create = true, a chat that has no key at all gets a brand new one,
        // and members who are missing their copy get one (if I hold the key).
        public static async Task<byte[]> GetChatKeyAsync(int conv, bool create)
        {
            if (!Ready) return null;

            await KeyLock.WaitAsync();
            try
            {
                byte[] key = null;
                ChatKeys.TryGetValue(conv, out key);

                if (key == null)
                    key = await FetchKeyAsync(conv);

                if (key == null && create)
                {
                    if (await CreateKeyAsync(conv))
                        key = await FetchKeyAsync(conv);
                }
                else if (key != null && create)
                {
                    await ShareKeyAsync(conv, key, force: false);
                }

                if (key != null) ChatKeys[conv] = key;
                return key;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                return null;
            }
            finally
            {
                KeyLock.Release();
            }
        }

        // Forget a cached key (used when the server tells us a new copy is available).
        public static void Forget(int conv)
        {
            ChatKeys.TryRemove(conv, out _);
        }

        private static async Task<byte[]> FetchKeyAsync(int conv)
        {
            string reply = await UserSession.Connection.RequestAsync("GETKEY|" + conv);
            if (reply == null || !reply.StartsWith("WRAPPED|")) return null;

            string[] f = reply.Substring(8).Split((char)9);
            if (f.Length < 3) return null;
            try
            {
                return Unwrap(conv, f[0], f[1], f[2]);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                return null;
            }
        }

        private class Member
        {
            public string Name;
            public string Public;
            public bool HasKey;
        }

        private static async Task<List<Member>> GetMembersAsync(int conv)
        {
            string reply = await UserSession.Connection.RequestAsync("KEYINFO|" + conv);
            var list = new List<Member>();
            if (reply == null || !reply.StartsWith("KEYINFO|")) return list;

            foreach (string row in reply.Substring(8).Split((char)10))
            {
                string[] f = row.Split((char)9);
                if (f.Length < 3 || f[0].Length == 0) continue;
                list.Add(new Member { Name = f[0], Public = f[1], HasKey = f[2] == "1" });
            }
            return list;
        }

        // The chat has no key yet: make one and lock a copy for every member who has published a public key.
        // Returns true if the server accepted it (or somebody else already made one).
        private static async Task<bool> CreateKeyAsync(int conv)
        {
            List<Member> members = await GetMembersAsync(conv);
            if (members.Count == 0) return false;

            // Somebody else already has a key: I have to wait until they lock a copy for me.
            if (members.Any(m => m.HasKey)) return false;

            byte[] chatKey = RandomNumberGenerator.GetBytes(32);
            string data = BuildShares(conv, chatKey, members.Where(m => !m.HasKey).ToList());
            if (data.Length == 0) return false;

            string reply = await UserSession.Connection.RequestAsync("SETKEYS|" + conv + "|" + data);
            return reply == "OK";
        }

        // I hold the key: give a locked copy to members who don't have one yet (at most every 20 seconds).
        private static async Task ShareKeyAsync(int conv, byte[] chatKey, bool force)
        {
            if (!force && LastSync.TryGetValue(conv, out DateTime last) && (DateTime.UtcNow - last).TotalSeconds < 20)
                return;
            LastSync[conv] = DateTime.UtcNow;

            List<Member> members = await GetMembersAsync(conv);
            List<Member> missing = members.Where(m => !m.HasKey).ToList();
            if (missing.Count == 0) return;

            string data = BuildShares(conv, chatKey, missing);
            if (data.Length > 0)
                await UserSession.Connection.RequestAsync("SETKEYS|" + conv + "|" + data);
        }

        private static string BuildShares(int conv, byte[] chatKey, List<Member> targets)
        {
            var parts = new List<string>();
            foreach (Member m in targets)
            {
                if (string.IsNullOrEmpty(m.Public)) continue;      // this person hasn't logged in with the new version yet
                try
                {
                    parts.Add(m.Name + ":" + WrapFor(conv, chatKey, m.Name, m.Public));
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(ex);
                }
            }
            return string.Join(",", parts);
        }

        // ---------- encrypting and decrypting ----------

        public static bool IsEncrypted(string content) =>
            content != null && content.StartsWith(Prefix, StringComparison.Ordinal);

        // Text (or a GIF link) -> "ENC1:..." ; null if this device has no key for the chat.
        public static async Task<string> EncryptTextAsync(int conv, string text)
        {
            byte[] key = await GetChatKeyAsync(conv, create: true);
            if (key == null) return null;
            return Prefix + Convert.ToBase64String(Seal(key, Encoding.UTF8.GetBytes(text), null));
        }

        // Same as EncryptTextAsync but only uses a key that is already on this device (instant, no server calls).
        // Used for the many small messages of games and the drawing board.
        public static string EncryptTextCached(int conv, string text)
        {
            if (!ChatKeys.TryGetValue(conv, out byte[] key)) return null;
            return Prefix + Convert.ToBase64String(Seal(key, Encoding.UTF8.GetBytes(text), null));
        }

        // Photo bytes -> "ENC1:..." ; null if no key.
        public static async Task<string> EncryptBytesAsync(int conv, byte[] data)
        {
            byte[] key = await GetChatKeyAsync(conv, create: true);
            if (key == null) return null;
            return Prefix + Convert.ToBase64String(Seal(key, data, null));
        }

        // "ENC1:..." -> text. Old messages that were never encrypted come back unchanged.
        // Returns null when it can't be unlocked. Uses the cached key (load it first with GetChatKeyAsync).
        public static string DecryptText(int conv, string content)
        {
            if (!IsEncrypted(content)) return content;
            byte[] plain = DecryptBytes(conv, content);
            return plain == null ? null : Encoding.UTF8.GetString(plain);
        }

        public static byte[] DecryptBytes(int conv, string content)
        {
            if (!IsEncrypted(content)) return null;
            if (!ChatKeys.TryGetValue(conv, out byte[] key)) return null;
            try
            {
                return Open(key, Convert.FromBase64String(content.Substring(Prefix.Length)), null);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                return null;
            }
        }

        public static bool HasCachedKey(int conv) => ChatKeys.ContainsKey(conv);

        // True when I HAVE the chat key but this message still fails the AES-GCM check.
        // That means the stored message was changed (on the server or on the way), or is not really from this chat.
        public static bool IsTampered(int conv, string content)
        {
            if (!IsEncrypted(content)) return false;
            if (!ChatKeys.ContainsKey(conv)) return false;
            return DecryptBytes(conv, content) == null;
        }
    }
}
