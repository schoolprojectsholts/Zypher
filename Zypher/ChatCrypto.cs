using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Maui.Storage;

namespace Zypher
{
    // One member of a chat, as KEYINFO describes them.
    public class KeyMember
    {
        public string Name { get; }
        public string PublicKey { get; }   // "" if they never logged in with encryption
        public bool HasKey { get; }        // do they already have a locked copy of the chat key?

        public KeyMember(string name, string publicKey, bool hasKey)
        {
            Name = name;
            PublicKey = publicKey;
            HasKey = hasKey;
        }
    }

    // End-to-end encryption.
    //
    //  * Every user has a key pair (ECDH, curve P-256). The PRIVATE key is made on this device, kept in
    //    secure storage and never sent anywhere. The PUBLIC key is uploaded to the server.
    //  * Every chat has one random 256-bit AES key. It is "wrapped" (locked) for each member with a key
    //    that only that member's private key + the wrapper's public key can produce (ECDH), and the server
    //    stores the locked copies. The server can't unlock them.
    //  * Messages, photos and GIF links are encrypted on the sender's device with AES-GCM using the chat
    //    key, and decrypted on the receivers' devices. The server only ever sees scrambled text.
    //
    // Encrypted text looks like  ENC1:base64( nonce(12 bytes) + tag(16 bytes) + encrypted bytes ).
    public static class ChatCrypto
    {
        public const string Prefix = "ENC1:";

        private static ECDiffieHellman identity;     // my key pair
        private static string identityUser;          // whose key pair it is
        private static string publicKeyBase64;

        // The chat keys this device already unlocked: chat number -> key.
        private static Dictionary<int, byte[]> chatKeys = new Dictionary<int, byte[]>();
        // When I last gave copies of a chat key to new members (so it isn't done on every message).
        private static Dictionary<int, DateTime> lastSync = new Dictionary<int, DateTime>();

        // Only one key operation at a time (lock can't be used around await, a SemaphoreSlim can).
        private static SemaphoreSlim keyLock = new SemaphoreSlim(1, 1);

        // =================== MY OWN KEY PAIR ===================

        // Called right after a successful login. Makes the key pair on the first login on this device.
        public static async Task<bool> EnsureIdentityAsync()
        {
            try
            {
                if (string.IsNullOrEmpty(UserSession.Username))
                    return false;
                string user = UserSession.Username.ToLowerInvariant();

                // A new login: forget everything of the previous user.
                lock (chatKeys)
                {
                    chatKeys.Clear();
                }
                lastSync.Clear();
                if (identity != null)
                    identity.Dispose();
                identity = null;
                identityUser = null;

                // Is there a saved private key for this user on this device?
                string storageKey = "zypher_private_key_" + user;
                string saved = await LoadAsync(storageKey);

                ECDiffieHellman key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
                bool loaded = false;
                if (!string.IsNullOrEmpty(saved))
                {
                    try
                    {
                        int bytesRead;
                        key.ImportPkcs8PrivateKey(Convert.FromBase64String(saved), out bytesRead);
                        loaded = true;
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine(ex);
                    }
                }
                if (!loaded)
                {
                    // The first login on this device: make a new key pair and save the private half.
                    key.Dispose();
                    key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
                    bool stored = await SaveAsync(storageKey, Convert.ToBase64String(key.ExportPkcs8PrivateKey()));
                    if (!stored)
                    {
                        // No safe place on this device. The key is used only until the app closes,
                        // and the next login makes a new one. Better than leaving it readable on disk.
                        System.Diagnostics.Debug.WriteLine("Secure storage is not available, the private key is kept in memory only.");
                    }
                }

                identity = key;
                identityUser = user;
                publicKeyBase64 = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());

                // The public half goes to the server, so others can lock chat keys for me.
                string reply = await UserSession.Connection.RequestAsync("SETPUBKEY|" + publicKeyBase64);
                return reply == "OK";
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                return false;
            }
        }

        // Is my key pair loaded, and does it belong to the user who is logged in now?
        private static bool Ready()
        {
            return identity != null && string.Equals(identityUser, UserSession.Username, StringComparison.OrdinalIgnoreCase);
        }

        // The private key is kept only in secure storage (locked by the operating system:
        // Keychain on iOS/Mac, Keystore on Android, DPAPI on Windows). It is never written as plain text.
        private static async Task<string> LoadAsync(string key)
        {
            string value = null;
            try
            {
                value = await SecureStorage.Default.GetAsync(key);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }

            // Older versions of the app could save the key in the normal preferences file as plain text.
            // If it is still there, move it into secure storage and delete the plain copy.
            if (Preferences.Default.ContainsKey(key))
            {
                string old = Preferences.Default.Get(key, "");
                Preferences.Default.Remove(key);
                if (string.IsNullOrEmpty(value) && old.Length > 0)
                {
                    await SaveAsync(key, old);
                    value = old;
                }
            }

            if (string.IsNullOrEmpty(value))
                return null;
            return value;
        }

        // Returns false when the device has no working secure storage. Then nothing is saved.
        private static async Task<bool> SaveAsync(string key, string value)
        {
            try
            {
                await SecureStorage.Default.SetAsync(key, value);
                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                return false;
            }
        }

        // =================== LOCKING AND UNLOCKING KEYS ===================

        // ECDH: my private key + the other person's public key = the same secret they get
        // from their private key + my public key. Nobody else can make it.
        private static byte[] SharedKey(byte[] otherPublicKey, string info)
        {
            using (ECDiffieHellman other = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256))
            {
                int bytesRead;
                other.ImportSubjectPublicKeyInfo(otherPublicKey, out bytesRead);
                return identity.DeriveKeyFromHash(other.PublicKey, HashAlgorithmName.SHA256, null, Encoding.UTF8.GetBytes(info));
            }
        }

        // For local network mode (LocalNet.cs): a key that only I and 'otherUser' can make,
        // from my private key and their public key (ECDH). null if my key pair isn't ready or theirs is broken.
        // Nearby apps use it to PROVE who they are, without the server.
        public static byte[] PeerKey(string otherUser, string otherPublicKey)
        {
            if (!Ready())
                return null;
            try
            {
                // Both sides must use the same text, so the two names go in ABC order.
                string me = UserSession.Username.ToLowerInvariant();
                string other = otherUser.ToLowerInvariant();
                string info;
                if (string.CompareOrdinal(me, other) < 0)
                    info = "zypher-p2p|" + me + "|" + other;
                else
                    info = "zypher-p2p|" + other + "|" + me;
                return SharedKey(Convert.FromBase64String(otherPublicKey), info);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                return null;
            }
        }

        // Extra text mixed into the locking, so a locked copy only works for this chat and these two people.
        private static string WrapInfo(int conv, string wrapper, string recipient)
        {
            return "zypher-wrap|" + conv + "|" + wrapper.ToLowerInvariant() + "|" + recipient.ToLowerInvariant();
        }

        // Locks the chat key for one member.
        private static string WrapFor(int conv, byte[] chatKey, string recipient, string recipientPublic)
        {
            string info = WrapInfo(conv, UserSession.Username, recipient);
            byte[] lockKey = SharedKey(Convert.FromBase64String(recipientPublic), info);
            return Convert.ToBase64String(Seal(lockKey, chatKey, Encoding.UTF8.GetBytes(info)));
        }

        // Unlocks my copy of a chat key, which 'wrapper' locked for me.
        private static byte[] Unwrap(int conv, string wrapper, string wrapperPublic, string wrapped)
        {
            string info = WrapInfo(conv, wrapper, UserSession.Username);
            byte[] lockKey = SharedKey(Convert.FromBase64String(wrapperPublic), info);
            return Open(lockKey, Convert.FromBase64String(wrapped), Encoding.UTF8.GetBytes(info));
        }

        // =================== AES-GCM ===================
        // nonce = 12 random bytes, new for every message (so the same text never looks the same twice).
        // tag = 16 bytes that prove nothing was changed. Open() throws if even one bit is different.

        private static byte[] Seal(byte[] key, byte[] plain, byte[] extra)
        {
            byte[] nonce = RandomNumberGenerator.GetBytes(12);
            byte[] tag = new byte[16];
            byte[] cipher = new byte[plain.Length];
            using (AesGcm aes = new AesGcm(key, 16))
            {
                aes.Encrypt(nonce, plain, cipher, tag, extra);
            }

            // nonce + tag + cipher, one after the other.
            byte[] result = new byte[12 + 16 + cipher.Length];
            Array.Copy(nonce, 0, result, 0, 12);
            Array.Copy(tag, 0, result, 12, 16);
            Array.Copy(cipher, 0, result, 28, cipher.Length);
            return result;
        }

        private static byte[] Open(byte[] key, byte[] data, byte[] extra)
        {
            if (data.Length < 28)
                throw new CryptographicException("Data too short.");

            byte[] nonce = new byte[12];
            byte[] tag = new byte[16];
            byte[] cipher = new byte[data.Length - 28];
            Array.Copy(data, 0, nonce, 0, 12);
            Array.Copy(data, 12, tag, 0, 16);
            Array.Copy(data, 28, cipher, 0, cipher.Length);

            byte[] plain = new byte[cipher.Length];
            using (AesGcm aes = new AesGcm(key, 16))
            {
                aes.Decrypt(nonce, cipher, tag, plain, extra);
            }
            return plain;
        }

        // =================== THE CHAT KEY ===================

        // The key of a chat that this device already unlocked, or null.
        private static byte[] CachedKey(int conv)
        {
            lock (chatKeys)
            {
                if (chatKeys.ContainsKey(conv))
                    return chatKeys[conv];
                return null;
            }
        }

        // Returns the chat's key, or null if this device doesn't have it (yet).
        // With create = true, a chat that has no key at all gets a brand new one,
        // and members who are missing their copy get one (if I hold the key).
        public static async Task<byte[]> GetChatKeyAsync(int conv, bool create)
        {
            if (!Ready())
                return null;

            await keyLock.WaitAsync();
            try
            {
                byte[] key = CachedKey(conv);
                if (key == null)
                    key = await FetchKeyAsync(conv);

                if (key == null && create)
                {
                    bool made = await CreateKeyAsync(conv);
                    if (made)
                        key = await FetchKeyAsync(conv);
                }
                else if (key != null && create)
                {
                    await ShareKeyAsync(conv, key);
                }

                if (key != null)
                {
                    lock (chatKeys)
                    {
                        chatKeys[conv] = key;
                    }
                }
                return key;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                return null;
            }
            finally
            {
                keyLock.Release();
            }
        }

        // GETKEY|chat -> WRAPPED|wrappedBy<TAB>wrapperPublicKey<TAB>wrappedKey : my locked copy, unlocked here.
        private static async Task<byte[]> FetchKeyAsync(int conv)
        {
            string reply = await UserSession.Connection.RequestAsync("GETKEY|" + conv);
            if (reply == null || !reply.StartsWith("WRAPPED|"))
                return null;

            string[] f = reply.Substring(8).Split('\t');
            if (f.Length < 3)
                return null;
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

        // KEYINFO|chat -> one line per member: name<TAB>publicKey<TAB>hasKey(0/1)
        private static async Task<List<KeyMember>> GetMembersAsync(int conv)
        {
            List<KeyMember> list = new List<KeyMember>();
            string reply = await UserSession.Connection.RequestAsync("KEYINFO|" + conv);
            if (reply == null || !reply.StartsWith("KEYINFO|"))
                return list;

            string[] rows = reply.Substring(8).Split('\n');
            foreach (string row in rows)
            {
                string[] f = row.Split('\t');
                if (f.Length < 3 || f[0].Length == 0)
                    continue;
                list.Add(new KeyMember(f[0], f[1], f[2] == "1"));
            }
            return list;
        }

        // The members that don't have a copy of the key yet.
        private static List<KeyMember> WithoutKey(List<KeyMember> members)
        {
            List<KeyMember> missing = new List<KeyMember>();
            foreach (KeyMember m in members)
            {
                if (!m.HasKey)
                    missing.Add(m);
            }
            return missing;
        }

        // The chat has no key yet: make one and lock a copy for every member who has a public key.
        // Returns true if the server accepted it.
        private static async Task<bool> CreateKeyAsync(int conv)
        {
            List<KeyMember> members = await GetMembersAsync(conv);
            if (members.Count == 0)
                return false;

            // Somebody else already has a key: I have to wait until they lock a copy for me.
            List<KeyMember> missing = WithoutKey(members);
            if (missing.Count < members.Count)
                return false;

            byte[] chatKey = RandomNumberGenerator.GetBytes(32);   // 32 bytes = 256 bits
            string data = BuildShares(conv, chatKey, missing);
            if (data.Length == 0)
                return false;

            string reply = await UserSession.Connection.RequestAsync("SETKEYS|" + conv + "|" + data);
            return reply == "OK";
        }

        // I hold the key: give a locked copy to the members who don't have one yet (at most every 20 seconds).
        private static async Task ShareKeyAsync(int conv, byte[] chatKey)
        {
            if (lastSync.ContainsKey(conv) && (DateTime.UtcNow - lastSync[conv]).TotalSeconds < 20)
                return;
            lastSync[conv] = DateTime.UtcNow;

            List<KeyMember> members = await GetMembersAsync(conv);
            List<KeyMember> missing = WithoutKey(members);
            if (missing.Count == 0)
                return;

            string data = BuildShares(conv, chatKey, missing);
            if (data.Length > 0)
                await UserSession.Connection.RequestAsync("SETKEYS|" + conv + "|" + data);
        }

        // "user:lockedKey,user:lockedKey" for SETKEYS.
        private static string BuildShares(int conv, byte[] chatKey, List<KeyMember> targets)
        {
            List<string> parts = new List<string>();
            foreach (KeyMember m in targets)
            {
                if (string.IsNullOrEmpty(m.PublicKey))
                    continue;   // this person hasn't logged in with encryption yet
                try
                {
                    parts.Add(m.Name + ":" + WrapFor(conv, chatKey, m.Name, m.PublicKey));
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(ex);
                }
            }
            return string.Join(",", parts);
        }

        // =================== ENCRYPTING AND DECRYPTING ===================

        public static bool IsEncrypted(string content)
        {
            return content != null && content.StartsWith(Prefix);
        }

        private static string Encrypt(byte[] key, byte[] data)
        {
            return Prefix + Convert.ToBase64String(Seal(key, data, null));
        }

        // Text (or a GIF link) -> "ENC1:..." ; null if this device has no key for the chat.
        public static async Task<string> EncryptTextAsync(int conv, string text)
        {
            byte[] key = await GetChatKeyAsync(conv, true);
            if (key == null)
                return null;
            return Encrypt(key, Encoding.UTF8.GetBytes(text));
        }

        // The same, but only with a key that is already on this device (instant, no questions to the server).
        // Used for the many small messages of the drawing (Ink.cs).
        public static string EncryptTextCached(int conv, string text)
        {
            byte[] key = CachedKey(conv);
            if (key == null)
                return null;
            return Encrypt(key, Encoding.UTF8.GetBytes(text));
        }

        // Photo bytes -> "ENC1:..." ; null if no key.
        public static async Task<string> EncryptBytesAsync(int conv, byte[] data)
        {
            byte[] key = await GetChatKeyAsync(conv, true);
            if (key == null)
                return null;
            return Encrypt(key, data);
        }

        // "ENC1:..." -> text. Old messages that were never encrypted come back as they are.
        // Returns null when it can't be unlocked. Uses the key on this device (load it first with GetChatKeyAsync).
        public static string DecryptText(int conv, string content)
        {
            if (!IsEncrypted(content))
                return content;
            byte[] plain = DecryptBytes(conv, content);
            if (plain == null)
                return null;
            return Encoding.UTF8.GetString(plain);
        }

        public static byte[] DecryptBytes(int conv, string content)
        {
            if (!IsEncrypted(content))
                return null;
            byte[] key = CachedKey(conv);
            if (key == null)
                return null;
            try
            {
                return Open(key, Convert.FromBase64String(content.Substring(Prefix.Length)), null);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                return null;   // a wrong key, or the message was changed
            }
        }

        public static bool HasCachedKey(int conv)
        {
            return CachedKey(conv) != null;
        }

        // True when I HAVE the chat key but the message still fails the AES-GCM check.
        // That means the saved message was changed (on the server or on the way), or isn't from this chat.
        public static bool IsTampered(int conv, string content)
        {
            if (!IsEncrypted(content))
                return false;
            if (!HasCachedKey(conv))
                return false;
            return DecryptBytes(conv, content) == null;
        }
    }
}
