using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Maui.Storage;

namespace Zypher
{
    // All the keys of one chat that this device has.
    // A group gets a NEW key (a new "version") every time somebody leaves it, so the person who left
    // can't read what is written after that. Old messages still need the old keys, so all of them are kept.
    public class ChatKeySet
    {
        public int Current { get; }                 // the version that new messages must use
        public bool Fresh { get; set; }             // false = the server said the keys changed: ask again before sending
        public Dictionary<int, byte[]> Keys { get; }  // version -> key

        public ChatKeySet(int current)
        {
            Current = current;
            Fresh = true;
            Keys = new Dictionary<int, byte[]>();
        }

        // The key for new messages, or null if this device doesn't have it (yet).
        public byte[] CurrentKey()
        {
            if (Keys.ContainsKey(Current))
                return Keys[Current];
            return null;
        }
    }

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
    // Encrypted text looks like  ENC2:base64( keyVersion(4 bytes) + nonce(12 bytes) + tag(16 bytes) + encrypted bytes ).
    // The chat number, the sender's name and the key version are sealed together with the message (AAD), so a
    // message can't be moved to another chat or shown as if somebody else sent it: it would fail to open.
    // ONLY "ENC2:" is accepted. Anything else (plain text, the old "ENC1:" format without AAD, a photo that
    // isn't encrypted) is NOT shown as a message: a hacked server could use it to put words in someone's mouth
    // ("downgrade"). The chat shows it as an unverified message instead.
    public static class ChatCrypto
    {
        public const string Prefix = "ENC2:";

        private static ECDiffieHellman identity;     // my key pair
        private static string identityUser;          // whose key pair it is
        private static string publicKeyBase64;

        // The chat keys this device already unlocked: chat number -> all its key versions.
        private static Dictionary<int, ChatKeySet> chatKeys = new Dictionary<int, ChatKeySet>();
        // When I last gave copies of a chat key to new members (so it isn't done on every message).
        private static Dictionary<int, DateTime> lastSync = new Dictionary<int, DateTime>();

        // Contacts whose public key changed and that I didn't confirm yet: chat number -> names (see CheckPinnedKey).
        private static Dictionary<int, List<string>> changedKeys = new Dictionary<int, List<string>>();
        // name -> the hash of their NEW (not confirmed) key. Saved as trusted only when I confirm it.
        private static Dictionary<string, string> unconfirmedKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Contacts whose (first) key I use but never confirmed by comparing the security code: chat number -> names.
        private static Dictionary<int, List<string>> notVerified = new Dictionary<int, List<string>>();

        // Only one key operation at a time (lock can't be used around await, a SemaphoreSlim can).
        private static SemaphoreSlim keyLock = new SemaphoreSlim(1, 1);

        // =================== MY OWN KEY PAIR ===================

        // Called right after a successful login. Makes the key pair on the first login on this device.
        public static async Task<bool> EnsureIdentityAsync()
        {
            await SecureSettings.LoadAsync();   // the trusted keys of my contacts live there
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
                lock (changedKeys)
                {
                    changedKeys.Clear();
                    unconfirmedKeys.Clear();
                    notVerified.Clear();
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

        // Extra text mixed into the locking, so a locked copy only works for this chat, these two people
        // and this key version. (Version 1 = the keys made before versions existed, they keep the old text.)
        private static string WrapInfo(int conv, int version, string wrapper, string recipient)
        {
            string info = "zypher-wrap|" + conv + "|" + wrapper.ToLowerInvariant() + "|" + recipient.ToLowerInvariant();
            if (version > 1)
                info = info + "|" + version;
            return info;
        }

        // Locks the chat key for one member.
        private static string WrapFor(int conv, int version, byte[] chatKey, string recipient, string recipientPublic)
        {
            string info = WrapInfo(conv, version, UserSession.Username, recipient);
            byte[] lockKey = SharedKey(Convert.FromBase64String(recipientPublic), info);
            return Convert.ToBase64String(Seal(lockKey, chatKey, Encoding.UTF8.GetBytes(info)));
        }

        // Unlocks my copy of a chat key, which 'wrapper' locked for me.
        private static byte[] Unwrap(int conv, int version, string wrapper, string wrapperPublic, string wrapped)
        {
            string info = WrapInfo(conv, version, wrapper, UserSession.Username);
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

        // The keys of a chat that this device already unlocked, or null.
        private static ChatKeySet CachedSet(int conv)
        {
            lock (chatKeys)
            {
                if (chatKeys.ContainsKey(conv))
                    return chatKeys[conv];
                return null;
            }
        }

        // The key for NEW messages of a chat, if this device already has it, or null.
        private static byte[] CachedKey(int conv)
        {
            ChatKeySet keySet = CachedSet(conv);
            if (keySet == null)
                return null;
            return keySet.CurrentKey();
        }

        // KEYS|chat arrived: somebody gave me a key, or the group got a new key because a member left.
        // The keys I have stay (old messages need them), but before the next message is sent, ask the server again.
        public static void ForgetChat(int conv)
        {
            lock (chatKeys)
            {
                if (chatKeys.ContainsKey(conv))
                    chatKeys[conv].Fresh = false;
            }
        }

        // Returns the chat's key for new messages, or null if this device doesn't have it (yet).
        // With create = true, a chat that has no key for its current version gets a brand new one,
        // and members who are missing their copy get one (if I hold the key).
        public static async Task<byte[]> GetChatKeyAsync(int conv, bool create)
        {
            if (!Ready())
                return null;

            await keyLock.WaitAsync();
            try
            {
                ChatKeySet keySet = CachedSet(conv);
                if (keySet == null || !keySet.Fresh || keySet.CurrentKey() == null)
                {
                    ChatKeySet fetched = await FetchKeysAsync(conv);
                    if (fetched != null)
                        keySet = fetched;   // if the server can't be asked (offline), keep what I have
                }

                if (keySet != null && keySet.CurrentKey() == null && create)
                {
                    // Nobody made the key of this version yet (a new chat, or somebody just left the group).
                    bool made = await CreateKeyAsync(conv, keySet.Current);
                    if (made)
                    {
                        ChatKeySet fetched = await FetchKeysAsync(conv);
                        if (fetched != null)
                            keySet = fetched;
                    }
                }
                else if (keySet != null && keySet.CurrentKey() != null && create)
                {
                    await ShareKeyAsync(conv, keySet.Current, keySet.CurrentKey());
                }

                if (keySet == null)
                    return null;
                lock (chatKeys)
                {
                    chatKeys[conv] = keySet;
                }
                return keySet.CurrentKey();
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

        // GETKEY|chat -> WRAPPED|currentVersion  and then one line per key version I have:
        //                version<TAB>wrappedBy<TAB>wrapperPublicKey<TAB>wrappedKey
        // My locked copies are unlocked here.
        private static async Task<ChatKeySet> FetchKeysAsync(int conv)
        {
            string reply = await UserSession.Connection.RequestAsync("GETKEY|" + conv);
            if (reply == null || !reply.StartsWith("WRAPPED|"))
                return null;

            string[] lines = reply.Substring(8).Split('\n');
            int current;
            if (!int.TryParse(lines[0], out current))
                return null;

            ChatKeySet keySet = new ChatKeySet(current);
            for (int i = 1; i < lines.Length; i++)
            {
                string[] f = lines[i].Split('\t');
                int version;
                if (f.Length < 4 || !int.TryParse(f[0], out version))
                    continue;
                CheckPinnedKey(conv, f[1], f[2]);   // the key of the member who locked this copy for me
                if (!IsKeyTrusted(f[1], f[2]))
                    continue;   // locked with a key I didn't confirm: it could be a fake chat key from the server
                try
                {
                    keySet.Keys[version] = Unwrap(conv, version, f[1], f[2], f[3]);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(ex);   // a broken copy: skip it
                }
            }
            return keySet;
        }

        // KEYINFO|chat -> one line per member: name<TAB>publicKey<TAB>hasKey(0/1)   (hasKey = of the current version)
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
                CheckPinnedKey(conv, f[0], f[1]);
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

        // The chat has no key for this version yet: make one and lock a copy for every member who has a public key.
        // Returns true if the server accepted it.
        private static async Task<bool> CreateKeyAsync(int conv, int version)
        {
            List<KeyMember> members = await GetMembersAsync(conv);
            if (members.Count == 0)
                return false;

            // Somebody else already has a key: I have to wait until they lock a copy for me.
            List<KeyMember> missing = WithoutKey(members);
            if (missing.Count < members.Count)
                return false;

            byte[] chatKey = RandomNumberGenerator.GetBytes(32);   // 32 bytes = 256 bits
            string data = BuildShares(conv, version, chatKey, missing);
            if (data.Length == 0)
                return false;

            string reply = await UserSession.Connection.RequestAsync("SETKEYS|" + conv + "|" + version + "|" + data);
            return reply == "OK";
        }

        // I hold the key: give a locked copy to the members who don't have one yet (at most every 20 seconds).
        private static async Task ShareKeyAsync(int conv, int version, byte[] chatKey)
        {
            if (lastSync.ContainsKey(conv) && (DateTime.UtcNow - lastSync[conv]).TotalSeconds < 20)
                return;
            lastSync[conv] = DateTime.UtcNow;

            List<KeyMember> members = await GetMembersAsync(conv);
            List<KeyMember> missing = WithoutKey(members);
            if (missing.Count == 0)
                return;

            string data = BuildShares(conv, version, chatKey, missing);
            if (data.Length > 0)
                await UserSession.Connection.RequestAsync("SETKEYS|" + conv + "|" + version + "|" + data);
        }

        // "user:lockedKey,user:lockedKey" for SETKEYS.
        private static string BuildShares(int conv, int version, byte[] chatKey, List<KeyMember> targets)
        {
            List<string> parts = new List<string>();
            foreach (KeyMember m in targets)
            {
                if (string.IsNullOrEmpty(m.PublicKey))
                    continue;   // this person hasn't logged in with encryption yet
                if (!IsKeyTrusted(m.Name, m.PublicKey))
                    continue;   // their key changed and I didn't confirm it: don't give the chat key to a key that could be the server's
                try
                {
                    parts.Add(m.Name + ":" + WrapFor(conv, version, chatKey, m.Name, m.PublicKey));
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(ex);
                }
            }
            return string.Join(",", parts);
        }

        // =================== SAFETY NUMBERS AND KEY PINNING ===================
        // The public keys come from the server. A dishonest server could give me ITS OWN key instead of my
        // friend's. Then my app would lock the chat key for the server, and the server could read the chat
        // ("man in the middle"). Two defences:
        //   1. The security code: both people compute a number from the two public keys and compare it in
        //      person or on a call. If the server swapped a key, the two phones show different numbers.
        //   2. Key pinning: the app remembers every contact's key the first time it sees it. If it changes
        //      later, the chat shows a warning, so a key can't be swapped silently.

        // The security code of two people: 30 digits in 6 groups of 5. Both phones get the same code,
        // because the two names are always put in the same (alphabetical) order.
        public static string SafetyNumber(string userA, string keyA, string userB, string keyB)
        {
            string a = userA.ToLowerInvariant() + ":" + keyA;
            string b = userB.ToLowerInvariant() + ":" + keyB;
            string both;
            if (string.CompareOrdinal(userA.ToLowerInvariant(), userB.ToLowerInvariant()) < 0)
                both = a + "|" + b;
            else
                both = b + "|" + a;

            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes("zypher-safety|" + both));
            List<string> groups = new List<string>();
            for (int i = 0; i < 6; i++)
            {
                uint number = BitConverter.ToUInt32(hash, i * 4);
                groups.Add((number % 100000).ToString("00000"));
            }
            return string.Join(" ", groups);
        }

        // "name: code" for every other member of the chat who has a key.
        public static async Task<List<string>> GetSafetyNumbersAsync(int conv)
        {
            List<string> lines = new List<string>();
            if (!Ready())
                return lines;
            List<KeyMember> members = await GetMembersAsync(conv);
            foreach (KeyMember m in members)
            {
                if (string.IsNullOrEmpty(m.PublicKey))
                    continue;
                if (string.Equals(m.Name, UserSession.Username, StringComparison.OrdinalIgnoreCase))
                    continue;   // that's me
                lines.Add(m.Name + ":\n" + SafetyNumber(UserSession.Username, publicKeyBase64, m.Name, m.PublicKey));
            }
            return lines;
        }

        // Where the trusted key of a contact is saved (only its SHA-256), in SecureSettings: a public key
        // isn't secret, but WHICH key I trust must not be changeable by other programs on this device.
        private static string PinName(string user)
        {
            return "zypher_seen_key_" + identityUser + "_" + user.ToLowerInvariant();
        }

        // Where the key I CONFIRMED (compared the security code) is saved. Pinned but not confirmed = "not verified".
        private static string VerifiedName(string user)
        {
            return "zypher_verified_key_" + identityUser + "_" + user.ToLowerInvariant();
        }

        private static bool IsVerified(string user)
        {
            string pinned = SecureSettings.Get(PinName(user));
            return pinned.Length > 0 && SecureSettings.Get(VerifiedName(user)) == pinned;
        }

        private static string KeyHash(string publicKey)
        {
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(publicKey)));
        }

        // Is this the key I trust for this contact? The first key ever seen is trusted (like the server's
        // certificate: Trust On First Use). A DIFFERENT key is trusted only after I confirm it.
        private static bool IsKeyTrusted(string user, string publicKey)
        {
            if (!Ready() || string.Equals(user, UserSession.Username, StringComparison.OrdinalIgnoreCase))
                return true;
            string saved = SecureSettings.Get(PinName(user));
            return saved.Length == 0 || saved == KeyHash(publicKey);
        }

        // Called for every contact key that comes from the server.
        // The first time: it is used (otherwise a new chat could never start), but it is marked "not verified"
        // and the chat says so until I compare the security code and confirm it.
        // Later, a different key is NOT saved over the trusted one:
        // it stays "not confirmed", the chat keeps showing a warning, and the chat key isn't given to it,
        // until I compare the security code and confirm (ConfirmKey).
        private static void CheckPinnedKey(int conv, string user, string publicKey)
        {
            if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(publicKey) || !Ready())
                return;
            if (string.Equals(user, UserSession.Username, StringComparison.OrdinalIgnoreCase))
                return;   // my own key

            string hash = KeyHash(publicKey);
            string saved = SecureSettings.Get(PinName(user));
            if (saved.Length == 0)
            {
                SecureSettings.Set(PinName(user), hash);   // the first time I see this contact
                saved = hash;
            }
            if (saved == hash)
            {
                // The same key as always. Not confirmed yet? Then the chat shows "not verified".
                if (!IsVerified(user))
                {
                    lock (changedKeys)
                    {
                        if (!notVerified.ContainsKey(conv))
                            notVerified[conv] = new List<string>();
                        if (!notVerified[conv].Contains(user))
                            notVerified[conv].Add(user);
                    }
                }
                return;
            }

            lock (changedKeys)
            {
                unconfirmedKeys[user] = hash;
                if (!changedKeys.ContainsKey(conv))
                    changedKeys[conv] = new List<string>();
                if (!changedKeys[conv].Contains(user))
                    changedKeys[conv].Add(user);
            }
        }

        // The members of this chat whose key changed and wasn't confirmed yet.
        // (They stay here until confirmed, so the warning shows every time the chat opens.)
        public static List<string> UnconfirmedIn(int conv)
        {
            List<string> names = new List<string>();
            lock (changedKeys)
            {
                if (changedKeys.ContainsKey(conv))
                {
                    foreach (string name in changedKeys[conv])
                    {
                        if (unconfirmedKeys.ContainsKey(name))
                            names.Add(name);
                    }
                }
            }
            return names;
        }

        // The members of this chat whose key I use but never confirmed (and that didn't change).
        public static List<string> NotVerifiedIn(int conv)
        {
            List<string> names = new List<string>();
            lock (changedKeys)
            {
                if (notVerified.ContainsKey(conv))
                {
                    foreach (string name in notVerified[conv])
                    {
                        if (!unconfirmedKeys.ContainsKey(name) && !IsVerified(name))
                            names.Add(name);
                    }
                }
            }
            return names;
        }

        // I compared the security code with this person and it matched: their key (a new one too) becomes
        // the trusted AND verified one.
        public static void ConfirmKey(string user)
        {
            lock (changedKeys)
            {
                if (unconfirmedKeys.ContainsKey(user))
                {
                    SecureSettings.Set(PinName(user), unconfirmedKeys[user]);
                    unconfirmedKeys.Remove(user);
                    foreach (List<string> names in changedKeys.Values)
                        names.Remove(user);
                }
                string pinned = SecureSettings.Get(PinName(user));
                if (pinned.Length > 0)
                    SecureSettings.Set(VerifiedName(user), pinned);
                foreach (List<string> names in notVerified.Values)
                    names.Remove(user);
            }
            lastSync.Clear();   // so the chat key is given to them on the next GetChatKeyAsync
        }

        // =================== REPLAY (an old message sent again) ===================
        // A hacked server can't read or change a message, but it could send an old encrypted message again
        // as if it were new ("replay"). Every ENC2 message carries a random 12-byte nonce, chosen by the
        // sender and protected by AES-GCM (a changed nonce = the message doesn't open). So two different
        // messages never have the same nonce: the same nonce under a different message number = a copy.
        // The app remembers chat + nonce -> message number, also on disk, so it works after a restart too.

        private static Dictionary<string, long> seenNonces = new Dictionary<string, long>();
        private static string seenFile;   // the file of the user who is logged in
        private const int MaxSeen = 50000;   // about 2 MB; older messages are very unlikely to be replayed

        // True if this message is a copy of an older one. id = the server's number (0 = arrived over the LAN).
        public static bool IsReplay(int conv, long id, string content)
        {
            string nonce = NonceOf(content);
            if (nonce == null || id <= 0)
                return false;   // not ENC2, or a LAN message that has no server number yet
            LoadSeen();

            string key = conv + ":" + nonce;
            lock (seenNonces)
            {
                if (seenNonces.ContainsKey(key))
                    return seenNonces[key] != id;   // the same message again (a reload) is fine
                seenNonces[key] = id;
            }
            try
            {
                if (seenFile != null)
                    System.IO.File.AppendAllText(seenFile, key + "\t" + id + "\n");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
            return false;
        }

        // The nonce of an ENC2 message as hex: bytes 4-15 (after the 4 bytes of the key version).
        private static string NonceOf(string content)
        {
            if (!IsEncrypted(content))
                return null;
            try
            {
                byte[] all = Convert.FromBase64String(content.Substring(Prefix.Length));
                if (all.Length < 4 + 28)
                    return null;
                return Convert.ToHexString(all, 4, 12);
            }
            catch
            {
                return null;
            }
        }

        // Reads the saved list once for the logged-in user (one line per message: chat:nonce<TAB>number).
        private static void LoadSeen()
        {
            string file = System.IO.Path.Combine(FileSystem.AppDataDirectory, "seen_" + identityUser + ".txt");
            lock (seenNonces)
            {
                if (file == seenFile)
                    return;
                seenNonces.Clear();
                seenFile = file;
                try
                {
                    if (System.IO.File.Exists(file))
                    {
                        string[] lines = System.IO.File.ReadAllLines(file);
                        // Keep the file from growing forever: only the newest MaxSeen messages are remembered.
                        if (lines.Length > MaxSeen)
                        {
                            lines = lines[(lines.Length - MaxSeen)..];
                            System.IO.File.WriteAllLines(file, lines);
                        }
                        foreach (string line in lines)
                        {
                            string[] f = line.Split('\t');
                            long id;
                            if (f.Length == 2 && long.TryParse(f[1], out id))
                                seenNonces[f[0]] = id;
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(ex);
                }
            }
        }

        // =================== ENCRYPTING AND DECRYPTING ===================

        // Only the current format counts as encrypted (see the top of this file).
        public static bool IsEncrypted(string content)
        {
            return content != null && content.StartsWith(Prefix);
        }

        // The AAD ("additional authenticated data"): text that is NOT secret and NOT inside the message,
        // but is checked together with it. The receiver builds it again from what the server tells them
        // (this chat, this sender). If it is different, AES-GCM refuses to open the message.
        private static byte[] MessageInfo(int conv, string sender, int version)
        {
            return Encoding.UTF8.GetBytes("zypher-msg|" + conv + "|" + sender.ToLowerInvariant() + "|" + version);
        }

        // Encrypts with the chat's newest key. I am the sender. null if this device has no key for the chat.
        private static async Task<string> EncryptAsync(int conv, byte[] data)
        {
            byte[] key = await GetChatKeyAsync(conv, true);
            ChatKeySet keySet = CachedSet(conv);
            if (key == null || keySet == null)
                return null;
            int version = keySet.Current;

            byte[] sealedData = Seal(key, data, MessageInfo(conv, UserSession.Username, version));

            // The version goes first (not secret: it only says which key opens the message).
            byte[] result = new byte[4 + sealedData.Length];
            Array.Copy(BitConverter.GetBytes(version), 0, result, 0, 4);
            Array.Copy(sealedData, 0, result, 4, sealedData.Length);
            return Prefix + Convert.ToBase64String(result);
        }

        // Text (or a GIF link) -> "ENC2:..." ; null if this device has no key for the chat.
        public static Task<string> EncryptTextAsync(int conv, string text)
        {
            return EncryptAsync(conv, Encoding.UTF8.GetBytes(text));
        }

        // Photo bytes -> "ENC2:..." ; null if no key.
        public static Task<string> EncryptBytesAsync(int conv, byte[] data)
        {
            return EncryptAsync(conv, data);
        }

        // "ENC2:..." -> text. sender = who the server says sent it. Returns null when it can't be unlocked
        // OR isn't ENC2 at all (plain text is never shown as a message: see the top of this file).
        // Uses the keys on this device (load them first with GetChatKeyAsync).
        public static string DecryptText(int conv, string sender, string content)
        {
            if (!IsEncrypted(content))
                return null;
            byte[] plain = DecryptBytes(conv, sender, content);
            if (plain == null)
                return null;
            return Encoding.UTF8.GetString(plain);
        }

        public static byte[] DecryptBytes(int conv, string sender, string content)
        {
            if (!IsEncrypted(content))
                return null;
            try
            {
                int version;
                byte[] data = Unpack(content, out version);
                byte[] key = KeyFor(conv, version);
                if (data == null)
                    return null;
                if (key == null)
                {
                    ForgetChat(conv);   // a version I don't have yet: ask the server again next time
                    return null;
                }

                return Open(key, data, MessageInfo(conv, sender, version));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                return null;   // a wrong key, a wrong chat or sender, or the message was changed
            }
        }

        // Takes the "ENC2:" text apart: returns nonce + tag + encrypted bytes, and which key version it needs.
        private static byte[] Unpack(string content, out int version)
        {
            byte[] all = Convert.FromBase64String(content.Substring(Prefix.Length));
            if (all.Length < 4 + 28)
            {
                version = 0;
                return null;
            }
            version = BitConverter.ToInt32(all, 0);
            byte[] rest = new byte[all.Length - 4];
            Array.Copy(all, 4, rest, 0, rest.Length);
            return rest;
        }

        // The key of one version of a chat, if this device has it.
        private static byte[] KeyFor(int conv, int version)
        {
            ChatKeySet keySet = CachedSet(conv);
            if (keySet == null || !keySet.Keys.ContainsKey(version))
                return null;
            return keySet.Keys[version];
        }

        public static bool HasCachedKey(int conv)
        {
            return CachedKey(conv) != null;
        }

        // True when I HAVE the right key but the message still fails the AES-GCM check.
        // That means it was changed (on the server or on the way), moved from another chat,
        // or is shown with the wrong sender.
        public static bool IsTampered(int conv, string sender, string content)
        {
            if (!IsEncrypted(content))
                return false;
            try
            {
                int version;
                Unpack(content, out version);
                if (KeyFor(conv, version) == null)
                    return false;   // I just don't have that key: locked, not changed
            }
            catch
            {
                return true;        // not even valid base64
            }
            return DecryptBytes(conv, sender, content) == null;
        }
    }
}
