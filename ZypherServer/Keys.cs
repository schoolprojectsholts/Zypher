using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace ZypherServer
{
    // Storing the keys for end-to-end encryption.
    //
    // The server NEVER sees a private key or a chat key. It only stores:
    //   - each user's PUBLIC key (accounts.public_key)
    //   - for every chat, the chat's secret key locked ("wrapped") separately for each member (chat_keys)
    // Only the members' own devices can unlock those, so the server cannot read any message.
    //
    // Commands (all need a login):
    //   SETPUBKEY|base64                         -> OK
    //   PUBKEYS|user1,user2                      -> PUBKEYS|user<TAB>publicKey  (one per line)
    //   CONTACTKEYS                              -> PUBKEYS|user<TAB>publicKey  of everyone I share a chat with
    //                                               (the app keeps them to check nearby apps in LAN mode, LocalNet.cs)
    //   GETKEY|chat                              -> WRAPPED|currentVersion  + one line per version I have:
    //                                               version<TAB>wrappedBy<TAB>wrapperPublicKey<TAB>wrappedKey
    //   KEYINFO|chat                             -> KEYINFO|user<TAB>publicKey<TAB>hasKey(0/1)  (one per line, current version)
    //   SETKEYS|chat|version|user:wrapped,...    -> OK   (the members who got a key are told: KEYS|chat)
    //
    // Key versions: every chat starts with key version 1. When somebody leaves a group, the version goes up
    // by one (conversations.key_version), the remaining members are told KEYS|chat, and the first of them
    // to send makes a new key. The one who left never gets it, so they can't read anything new.
    // Old versions stay, so the members can still read the old messages.
    internal partial class Program
    {
        // Only one SETKEYS at a time FOR EACH CHAT, so two phones can't create two different keys for the
        // same chat - while SETKEYS of other chats don't wait for it.
        // It works like lock, but lock can't be used around await. A SemaphoreSlim with 1 place can:
        // WaitAsync() = take the place (or wait for it), Release() = give it back.
        private static Dictionary<int, SemaphoreSlim> KeyLocks = new Dictionary<int, SemaphoreSlim>();

        // The lock of one chat (made the first time it is needed). The dictionary itself is guarded by lock.
        private static SemaphoreSlim KeyLockFor(int convId)
        {
            lock (KeyLocks)
            {
                if (!KeyLocks.ContainsKey(convId))
                    KeyLocks[convId] = new SemaphoreSlim(1, 1);
                return KeyLocks[convId];
            }
        }

        // When a chat is deleted its lock isn't needed any more. Without this, the dictionary would keep
        // one SemaphoreSlim for every chat ever created (a slow memory leak on a server that runs for months).
        internal static void RemoveKeyLock(int convId)
        {
            lock (KeyLocks)
            {
                KeyLocks.Remove(convId);
            }
        }

        private static async Task InitKeysAsync(MySqlConnection conn)
        {
            try
            {
                // (AddColumnIfMissingAsync works on MySQL and MariaDB.)
                await Database.AddColumnIfMissingAsync(conn, "accounts", "public_key", "VARCHAR(400) NULL");
                await Database.RunSqlAsync(conn, @"CREATE TABLE IF NOT EXISTS chat_keys (
                    conversation_id INT NOT NULL,
                    username VARCHAR(20) NOT NULL,
                    key_version INT NOT NULL DEFAULT 1,
                    wrapped_by VARCHAR(20) NOT NULL,
                    wrapper_pub VARCHAR(400) NOT NULL,
                    wrapped_key VARCHAR(400) NOT NULL,
                    PRIMARY KEY (conversation_id, username, key_version)
                );");

                // A table from before key versions: add the column (old keys = version 1)
                // and let one person have one row PER VERSION.
                bool added = await Database.AddColumnIfMissingAsync(conn, "chat_keys", "key_version", "INT NOT NULL DEFAULT 1");
                if (added)
                    await Database.RunSqlAsync(conn, "ALTER TABLE chat_keys DROP PRIMARY KEY, ADD PRIMARY KEY (conversation_id, username, key_version);");
                await Database.AddColumnIfMissingAsync(conn, "conversations", "key_version", "INT NOT NULL DEFAULT 1");
            }
            catch (Exception ex)
            {
                Console.WriteLine("[SERVER] Could not set up the encryption tables: " + ex.Message);
            }
        }

        // True if the text has only base64 characters (A-Z a-z 0-9 + / =) and isn't too long.
        private static bool LooksLikeBase64(string s, int maxLength)
        {
            if (string.IsNullOrEmpty(s) || s.Length > maxLength)
                return false;

            foreach (char c in s)
            {
                bool ok = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') ||
                          c == '+' || c == '/' || c == '=';
                if (!ok)
                    return false;
            }
            return true;
        }

        private static async Task<string> HandleKeyCommandAsync(string username, string line)
        {
            string[] p = line.Split('|', 3);
            string command = p[0].ToUpperInvariant();

            if (command == "SETPUBKEY")
                return await SetPublicKeyAsync(username, Arg(p, 1));
            if (command == "PUBKEYS")
                return await GetPublicKeysAsync(Arg(p, 1));
            if (command == "CONTACTKEYS")
                return await GetContactKeysAsync(username);

            // The other commands are about one chat.
            int convId;
            if (!int.TryParse(Arg(p, 1), out convId))
                return "ERR|Chat not found";

            if (command == "GETKEY")
                return await GetChatKeyAsync(username, convId);
            if (command == "KEYINFO")
                return await KeyInfoAsync(username, convId);
            if (command == "SETKEYS")
                return await SetChatKeysAsync(username, convId, Rest(p, 2).Trim());
            return "ERR|Unknown command";
        }

        // The public key of a user, or null if they don't have one.
        private static async Task<string> GetPublicKeyAsync(MySqlConnection conn, string username)
        {
            using (MySqlCommand cmd = new MySqlCommand("SELECT public_key FROM accounts WHERE username=@u;", conn))
            {
                cmd.Parameters.AddWithValue("@u", username);
                return Database.AsText(await cmd.ExecuteScalarAsync());
            }
        }

        // Saves this user's public key. If it is a NEW key (new phone / reinstall), the old locked
        // chat keys are useless, so they are removed. Another member's device will lock the chat key again.
        private static async Task<string> SetPublicKeyAsync(string username, string key)
        {
            if (!LooksLikeBase64(key, 400))
                return "ERR|Invalid key";

            using (MySqlConnection conn = await Database.OpenAsync())
            {
                string old = await GetPublicKeyAsync(conn, username);
                if (old == key)
                    return "OK";   // nothing changed

                using (MySqlCommand upd = new MySqlCommand("UPDATE accounts SET public_key=@k WHERE username=@u;", conn))
                {
                    upd.Parameters.AddWithValue("@k", key);
                    upd.Parameters.AddWithValue("@u", username);
                    await upd.ExecuteNonQueryAsync();
                }

                if (old != null)
                {
                    using (MySqlCommand del = new MySqlCommand("DELETE FROM chat_keys WHERE username=@u;", conn))
                    {
                        del.Parameters.AddWithValue("@u", username);
                        await del.ExecuteNonQueryAsync();
                    }
                    Console.WriteLine("[KEYS] " + username + " has a new device key.");
                }
                else
                {
                    Console.WriteLine("[KEYS] " + username + " published a public key.");
                }
                return "OK";
            }
        }

        // PUBKEYS|user1,user2 -> the public keys of these users (at most 60).
        private static async Task<string> GetPublicKeysAsync(string list)
        {
            // The names that were asked for, without repeats.
            List<string> names = new List<string>();
            string[] parts = list.Split(new char[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string part in parts)
            {
                if (!names.Contains(part) && names.Count < 60)
                    names.Add(part);
            }

            List<string> rows = new List<string>();
            using (MySqlConnection conn = await Database.OpenAsync())
            {
                foreach (string name in names)
                {
                    if (!UsernameRegex.IsMatch(name))
                        continue;

                    using (MySqlCommand cmd = new MySqlCommand(
                        "SELECT username, public_key FROM accounts WHERE username=@u AND public_key IS NOT NULL;", conn))
                    {
                        cmd.Parameters.AddWithValue("@u", name);
                        using (MySqlDataReader r = await cmd.ExecuteReaderAsync())
                        {
                            if (await r.ReadAsync())
                                rows.Add(r.GetString(0) + "\t" + r.GetString(1));
                        }
                    }
                }
            }
            return "PUBKEYS|" + string.Join("\n", rows);
        }

        // CONTACTKEYS -> the public keys of everyone who is in at least one chat with me.
        private static async Task<string> GetContactKeysAsync(string username)
        {
            // One row per contact: name<TAB>publicKey<TAB>the chats we share (for example "4,12").
            // The chat list lets LAN mode check that a nearby app only sends into chats it is really in.
            List<string> rows = new List<string>();
            using (MySqlConnection conn = await Database.OpenAsync())
            using (MySqlCommand cmd = new MySqlCommand(
                "SELECT a.username, a.public_key, GROUP_CONCAT(DISTINCT me.conversation_id) " +
                "FROM conversation_members me " +
                "JOIN conversation_members other ON other.conversation_id = me.conversation_id " +
                "JOIN accounts a ON a.username = other.username " +
                "WHERE me.username = @u AND other.username <> @u AND a.public_key IS NOT NULL " +
                "GROUP BY a.username, a.public_key;", conn))
            {
                cmd.Parameters.AddWithValue("@u", username);
                using (MySqlDataReader r = await cmd.ExecuteReaderAsync())
                {
                    while (await r.ReadAsync())
                        rows.Add(r.GetString(0) + "\t" + r.GetString(1) + "\t" + Convert.ToString(r.GetValue(2)));
                }
            }
            return "PUBKEYS|" + string.Join("\n", rows);
        }

        // =================== KEY VERSIONS ===================

        // The key version that new messages of this chat must use.
        internal static async Task<int> CurrentKeyVersionAsync(MySqlConnection conn, int convId)
        {
            using (MySqlCommand cmd = new MySqlCommand("SELECT key_version FROM conversations WHERE id=@c;", conn))
            {
                cmd.Parameters.AddWithValue("@c", convId);
                object value = await cmd.ExecuteScalarAsync();
                if (value == null || value == DBNull.Value)
                    return 1;
                return Convert.ToInt32(value);
            }
        }

        // New messages must be "ENC2:..." (encrypted by the app, with the chat and sender sealed in - see ChatCrypto.cs).
        internal static bool IsSealed(string content)
        {
            return content != null && content.StartsWith("ENC2:");
        }

        // Which key version an "ENC2:" message was locked with: its first 4 bytes. (The server can read this
        // number - it isn't secret - but not the message.) -1 if it isn't a valid ENC2 message.
        internal static int KeyVersionOf(string content)
        {
            if (!IsSealed(content))
                return -1;
            try
            {
                byte[] bytes = Convert.FromBase64String(content.Substring(5));
                if (bytes.Length < 4 + 28)
                    return -1;
                return BitConverter.ToInt32(bytes, 0);
            }
            catch
            {
                return -1;
            }
        }

        // Checks that a new message uses the chat's CURRENT key. Returns null if it is OK, or why not.
        // Membership is checked FIRST: someone who isn't in the chat only gets "Chat not found",
        // and learns nothing about it (not even its key version).
        // If somebody left the group a moment ago, the sender's app may still have the old key:
        // it is told KEYS|chat (= "ask for the new key"), and the message is refused.
        internal static async Task<string> CheckKeyVersionAsync(string username, int convId, string content)
        {
            int version = KeyVersionOf(content);
            if (version < 1)
                return "The message is not encrypted correctly";

            int current;
            using (MySqlConnection conn = await Database.OpenAsync())
            {
                List<string> members = await ChatService.GetMembersAsync(conn, convId);
                if (!ChatService.IsMember(members, username))
                    return "Chat not found";
                current = await CurrentKeyVersionAsync(conn, convId);
            }
            if (version == current)
                return null;

            await NotifyAsync(username, "KEYS|" + convId);
            return "The chat's key changed (someone left the group). Send it again";
        }

        // GETKEY|chat -> the current version, and my locked copy of every key version I have.
        private static async Task<string> GetChatKeyAsync(string username, int convId)
        {
            using (MySqlConnection conn = await Database.OpenAsync())
            {
                List<string> members = await ChatService.GetMembersAsync(conn, convId);
                if (!ChatService.IsMember(members, username))
                    return "ERR|Chat not found";

                int current = await CurrentKeyVersionAsync(conn, convId);
                string reply = "WRAPPED|" + current;
                using (MySqlCommand cmd = new MySqlCommand(
                    "SELECT key_version, wrapped_by, wrapper_pub, wrapped_key FROM chat_keys " +
                    "WHERE conversation_id=@c AND username=@u ORDER BY key_version;", conn))
                {
                    cmd.Parameters.AddWithValue("@c", convId);
                    cmd.Parameters.AddWithValue("@u", username);
                    using (MySqlDataReader r = await cmd.ExecuteReaderAsync())
                    {
                        while (await r.ReadAsync())
                            reply = reply + "\n" + r.GetInt32(0) + "\t" + r.GetString(1) + "\t" + r.GetString(2) + "\t" + r.GetString(3);
                    }
                }
                return reply;
            }
        }

        // The members of a chat who already have a locked copy of this version of its key.
        private static async Task<List<string>> UsersWithKeyAsync(MySqlConnection conn, int convId, int version)
        {
            List<string> have = new List<string>();
            using (MySqlCommand cmd = new MySqlCommand("SELECT username FROM chat_keys WHERE conversation_id=@c AND key_version=@v;", conn))
            {
                cmd.Parameters.AddWithValue("@c", convId);
                cmd.Parameters.AddWithValue("@v", version);
                using (MySqlDataReader r = await cmd.ExecuteReaderAsync())
                {
                    while (await r.ReadAsync())
                        have.Add(r.GetString(0));
                }
            }
            return have;
        }

        // KEYINFO|chat : who is in the chat, what is their public key, and do they already have the chat key?
        private static async Task<string> KeyInfoAsync(string username, int convId)
        {
            using (MySqlConnection conn = await Database.OpenAsync())
            {
                List<string> members = await ChatService.GetMembersAsync(conn, convId);
                if (!ChatService.IsMember(members, username))
                    return "ERR|Chat not found";

                int current = await CurrentKeyVersionAsync(conn, convId);
                List<string> haveKey = await UsersWithKeyAsync(conn, convId, current);

                // The public keys of ALL the members in one query (before: one query per member = "N+1").
                // COLLATE: the two tables were made with different text rules, so both sides compare the same way.
                Dictionary<string, string> publicKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                using (MySqlCommand cmd = new MySqlCommand(
                    "SELECT m.username, a.public_key FROM conversation_members m " +
                    "JOIN accounts a ON a.username COLLATE utf8mb4_general_ci = m.username COLLATE utf8mb4_general_ci " +
                    "WHERE m.conversation_id=@c;", conn))
                {
                    cmd.Parameters.AddWithValue("@c", convId);
                    using (MySqlDataReader r = await cmd.ExecuteReaderAsync())
                    {
                        while (await r.ReadAsync())
                        {
                            if (!r.IsDBNull(1))
                                publicKeys[r.GetString(0)] = r.GetString(1);
                        }
                    }
                }

                List<string> rows = new List<string>();
                foreach (string member in members)
                {
                    string pub = "";
                    if (publicKeys.ContainsKey(member))
                        pub = publicKeys[member];

                    string has = "0";
                    if (ChatService.IsMember(haveKey, member))
                        has = "1";

                    rows.Add(member + "\t" + pub + "\t" + has);
                }
                return "KEYINFO|" + string.Join("\n", rows);
            }
        }

        // SETKEYS|chat|version|user:wrapped,user:wrapped
        // Only for the chat's current version. Allowed when nobody has that version yet (the first member
        // creates the key) or when you hold that version yourself.
        // A user who already has a key is never overwritten (INSERT IGNORE).
        private static async Task<string> SetChatKeysAsync(string username, int convId, string data)
        {
            // The members who got a key now - SaveChatKeysAsync fills this list.
            List<string> told = new List<string>();
            string reply;

            // "version|user:wrapped,..."
            string[] parts = data.Split('|', 2);
            int version;
            if (parts.Length != 2 || !int.TryParse(parts[0], out version))
                return "ERR|Bad keys";

            SemaphoreSlim chatLock = KeyLockFor(convId);
            await chatLock.WaitAsync();
            try
            {
                reply = await SaveChatKeysAsync(username, convId, version, parts[1], told);
            }
            finally
            {
                chatLock.Release();   // always give the place back, even after an error
            }

            // Tell them only AFTER the lock is released: sending to an app can be slow (a phone on a
            // bad network), and nobody else should have to wait for that before saving their keys.
            foreach (string m in told)
                await NotifyAsync(m, "KEYS|" + convId);
            return reply;
        }

        // The work of SETKEYS. Runs while holding the chat's lock, so it only talks to the database.
        private static async Task<string> SaveChatKeysAsync(string username, int convId, int version, string data, List<string> told)
        {
            using (MySqlConnection conn = await Database.OpenAsync())
            {
                List<string> members = await ChatService.GetMembersAsync(conn, convId);
                if (!ChatService.IsMember(members, username))
                    return "ERR|Chat not found";

                // Only the newest version can get keys (never an old one that the person who left also knows).
                int current = await CurrentKeyVersionAsync(conn, convId);
                if (version != current)
                    return "ERR|The chat's key changed, try again";

                List<string> have = await UsersWithKeyAsync(conn, convId, version);
                bool chatHasNoKeys = have.Count == 0;
                bool iHaveKey = ChatService.IsMember(have, username);
                if (!chatHasNoKeys && !iHaveKey)
                    return "ERR|You do not have this chat's key";

                string myPub = await GetPublicKeyAsync(conn, username);
                if (string.IsNullOrEmpty(myPub))
                    return "ERR|Publish your key first";

                string[] items = data.Split(',', StringSplitOptions.RemoveEmptyEntries);
                foreach (string item in items)
                {
                    // Each item is  user:wrappedKey
                    string[] pair = item.Split(':', 2);
                    if (pair.Length != 2)
                        continue;
                    string user = pair[0].Trim();
                    string wrapped = pair[1].Trim();

                    // The user must be a member of the chat (we take the name as it is written in the members list).
                    string member = null;
                    foreach (string m in members)
                    {
                        if (SameName(m, user))
                            member = m;
                    }
                    if (member == null || !LooksLikeBase64(wrapped, 400))
                        continue;

                    using (MySqlCommand ins = new MySqlCommand(
                        "INSERT IGNORE INTO chat_keys (conversation_id, username, key_version, wrapped_by, wrapper_pub, wrapped_key) " +
                        "VALUES (@c,@u,@v,@w,@p,@k);", conn))
                    {
                        ins.Parameters.AddWithValue("@c", convId);
                        ins.Parameters.AddWithValue("@v", version);
                        ins.Parameters.AddWithValue("@u", member);
                        ins.Parameters.AddWithValue("@w", username);
                        ins.Parameters.AddWithValue("@p", myPub);
                        ins.Parameters.AddWithValue("@k", wrapped);
                        int added = await ins.ExecuteNonQueryAsync();
                        if (added > 0 && !SameName(member, username))
                            told.Add(member);
                    }
                }

                return "OK";
            }
        }
    }
}
