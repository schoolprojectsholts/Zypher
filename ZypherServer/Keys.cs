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
    //   GETKEY|chat                              -> WRAPPED|wrappedBy<TAB>wrapperPublicKey<TAB>wrappedKey   or   NOKEY
    //   KEYINFO|chat                             -> KEYINFO|user<TAB>publicKey<TAB>hasKey(0/1)  (one per line)
    //   SETKEYS|chat|user:wrapped,user:wrapped   -> OK   (the members who got a key are told: KEYS|chat)
    internal partial class Program
    {
        // Only one SETKEYS at a time, so two phones can't create two different keys for the same chat.
        // It works like lock, but lock can't be used around await. A SemaphoreSlim with 1 place can:
        // WaitAsync() = take the place (or wait for it), Release() = give it back.
        private static SemaphoreSlim KeyLock = new SemaphoreSlim(1, 1);

        private static async Task InitKeysAsync(MySqlConnection conn)
        {
            try
            {
                // (AddColumnIfMissingAsync works on MySQL and MariaDB.)
                await Database.AddColumnIfMissingAsync(conn, "accounts", "public_key", "VARCHAR(400) NULL");
                await Database.RunSqlAsync(conn, @"CREATE TABLE IF NOT EXISTS chat_keys (
                    conversation_id INT NOT NULL,
                    username VARCHAR(20) NOT NULL,
                    wrapped_by VARCHAR(20) NOT NULL,
                    wrapper_pub VARCHAR(400) NOT NULL,
                    wrapped_key VARCHAR(400) NOT NULL,
                    PRIMARY KEY (conversation_id, username)
                );");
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
            List<string> rows = new List<string>();
            using (MySqlConnection conn = await Database.OpenAsync())
            using (MySqlCommand cmd = new MySqlCommand(
                "SELECT DISTINCT a.username, a.public_key " +
                "FROM conversation_members me " +
                "JOIN conversation_members other ON other.conversation_id = me.conversation_id " +
                "JOIN accounts a ON a.username = other.username " +
                "WHERE me.username = @u AND other.username <> @u AND a.public_key IS NOT NULL;", conn))
            {
                cmd.Parameters.AddWithValue("@u", username);
                using (MySqlDataReader r = await cmd.ExecuteReaderAsync())
                {
                    while (await r.ReadAsync())
                        rows.Add(r.GetString(0) + "\t" + r.GetString(1));
                }
            }
            return "PUBKEYS|" + string.Join("\n", rows);
        }

        // GETKEY|chat -> my locked copy of the chat key.
        private static async Task<string> GetChatKeyAsync(string username, int convId)
        {
            using (MySqlConnection conn = await Database.OpenAsync())
            {
                List<string> members = await ChatService.GetMembersAsync(conn, convId);
                if (!ChatService.IsMember(members, username))
                    return "ERR|Chat not found";

                using (MySqlCommand cmd = new MySqlCommand(
                    "SELECT wrapped_by, wrapper_pub, wrapped_key FROM chat_keys WHERE conversation_id=@c AND username=@u;", conn))
                {
                    cmd.Parameters.AddWithValue("@c", convId);
                    cmd.Parameters.AddWithValue("@u", username);
                    using (MySqlDataReader r = await cmd.ExecuteReaderAsync())
                    {
                        if (!await r.ReadAsync())
                            return "NOKEY";
                        return "WRAPPED|" + r.GetString(0) + "\t" + r.GetString(1) + "\t" + r.GetString(2);
                    }
                }
            }
        }

        // The members of a chat who already have a locked copy of its key.
        private static async Task<List<string>> UsersWithKeyAsync(MySqlConnection conn, int convId)
        {
            List<string> have = new List<string>();
            using (MySqlCommand cmd = new MySqlCommand("SELECT username FROM chat_keys WHERE conversation_id=@c;", conn))
            {
                cmd.Parameters.AddWithValue("@c", convId);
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

                List<string> haveKey = await UsersWithKeyAsync(conn, convId);

                List<string> rows = new List<string>();
                foreach (string member in members)
                {
                    string pub = await GetPublicKeyAsync(conn, member);
                    if (pub == null)
                        pub = "";

                    string has = "0";
                    if (ChatService.IsMember(haveKey, member))
                        has = "1";

                    rows.Add(member + "\t" + pub + "\t" + has);
                }
                return "KEYINFO|" + string.Join("\n", rows);
            }
        }

        // SETKEYS|chat|user:wrapped,user:wrapped
        // Allowed when the chat has no keys yet (the first member creates the key) or when you hold the key yourself.
        // A user who already has a key is never overwritten (INSERT IGNORE).
        private static async Task<string> SetChatKeysAsync(string username, int convId, string data)
        {
            // The members who got a key now - SaveChatKeysAsync fills this list.
            List<string> told = new List<string>();
            string reply;

            await KeyLock.WaitAsync();
            try
            {
                reply = await SaveChatKeysAsync(username, convId, data, told);
            }
            finally
            {
                KeyLock.Release();   // always give the place back, even after an error
            }

            // Tell them only AFTER the lock is released: sending to an app can be slow (a phone on a
            // bad network), and nobody else should have to wait for that before saving their keys.
            foreach (string m in told)
                await NotifyAsync(m, "KEYS|" + convId);
            return reply;
        }

        // The work of SETKEYS. Runs while holding KeyLock, so it only talks to the database.
        private static async Task<string> SaveChatKeysAsync(string username, int convId, string data, List<string> told)
        {
            using (MySqlConnection conn = await Database.OpenAsync())
            {
                List<string> members = await ChatService.GetMembersAsync(conn, convId);
                if (!ChatService.IsMember(members, username))
                    return "ERR|Chat not found";

                List<string> have = await UsersWithKeyAsync(conn, convId);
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
                        "INSERT IGNORE INTO chat_keys (conversation_id, username, wrapped_by, wrapper_pub, wrapped_key) " +
                        "VALUES (@c,@u,@w,@p,@k);", conn))
                    {
                        ins.Parameters.AddWithValue("@c", convId);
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
