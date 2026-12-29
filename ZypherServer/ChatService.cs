using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Threading.Tasks;
using MySqlConnector;

namespace ZypherServer
{
    // The chat features: sending messages, opening a chat, read receipts, typing, deleting,
    // group info, disappearing messages and view-once photos.
    //
    // Lines the server sends to the apps:
    //   MSG|chat|id|sender|text       IMG|chat|id|sender|photo       GIF|chat|id|sender|url   (HIST... = history)
    //   TYP|chat|sender               somebody is typing
    //   SEEN|chat|user|lastMessageId  user has read the chat up to that message
    //   DEL|chat|id                   a message was deleted
    //   GONE|chat                     the whole chat was deleted
    //   GUPD|chat                     the group's picture or bio changed
    internal static class ChatService
    {
        // The same answer for "no such user" everywhere (DM, group, profile) - it doesn't repeat the name back,
        // and the DM limit (20 a minute, RateLimits.cs) makes checking many names slow.
        public const string NoSuchUser = "Couldn't find that user. Check the username";

        // =================== SETUP ===================

        internal static async Task InitExtrasAsync(MySqlConnection conn)
        {
            // New columns for tables made by older versions (AddColumnIfMissingAsync works on MySQL and MariaDB).
            try
            {
                await Database.AddColumnIfMissingAsync(conn, "conversations", "bio", "VARCHAR(150) NOT NULL DEFAULT ''");
                await Database.AddColumnIfMissingAsync(conn, "conversations", "avatar_file", "VARCHAR(64) NULL");
                await Database.AddColumnIfMissingAsync(conn, "conversation_members", "last_read_id", "BIGINT NOT NULL DEFAULT 0");
                await Database.AddColumnIfMissingAsync(conn, "conversations", "ttl_seconds", "INT NOT NULL DEFAULT 0");
                await Database.AddColumnIfMissingAsync(conn, "chat_messages", "expires_at", "DATETIME NULL");
                await Database.RunSqlAsync(conn, "CREATE TABLE IF NOT EXISTS once_views (message_id BIGINT NOT NULL, username VARCHAR(20) NOT NULL, PRIMARY KEY (message_id, username));");
            }
            catch (Exception ex)
            {
                Console.WriteLine("[SERVER] Could not update the tables: " + ex.Message);
            }
        }

        // =================== HELPERS ===================

        // Is this user in the list? (without caring about capital letters)
        internal static bool IsMember(List<string> members, string username)
        {
            foreach (string member in members)
            {
                if (Program.SameName(member, username))
                    return true;
            }
            return false;
        }

        // The disappearing-messages timer of a chat, in seconds (0 = off).
        private static async Task<int> GetTimerAsync(MySqlConnection conn, int convId)
        {
            using (MySqlCommand cmd = new MySqlCommand("SELECT ttl_seconds FROM conversations WHERE id=@c;", conn))
            {
                cmd.Parameters.AddWithValue("@c", convId);
                object value = await cmd.ExecuteScalarAsync();
                if (value == null || value == DBNull.Value)
                    return 0;
                return Convert.ToInt32(value);
            }
        }

        // Saves a message and returns its new id.
        internal static async Task<long> InsertMessageAsync(MySqlConnection conn, int convId, string sender, string content, string kind)
        {
            // If the chat has a disappearing-messages timer, the message gets an expiry time.
            int ttl = await GetTimerAsync(conn, convId);
            object expires = DBNull.Value;
            if (ttl > 0)
                expires = DateTime.UtcNow.AddSeconds(ttl);

            using (MySqlCommand ins = new MySqlCommand(
                "INSERT INTO chat_messages (conversation_id, sender, content, kind, sent_at, expires_at) " +
                "VALUES (@c,@s,@t,@k,@d,@x); SELECT LAST_INSERT_ID();", conn))
            {
                ins.Parameters.AddWithValue("@c", convId);
                ins.Parameters.AddWithValue("@s", sender);
                ins.Parameters.AddWithValue("@t", content);
                ins.Parameters.AddWithValue("@k", kind);
                ins.Parameters.AddWithValue("@d", DateTime.UtcNow);
                ins.Parameters.AddWithValue("@x", expires);
                return Convert.ToInt64(await ins.ExecuteScalarAsync());
            }
        }

        // Sends a line to everybody in the list (also to the sender, so every message gets its id back).
        // All the sends start together and we wait for all of them (Task.WhenAll), so one slow app
        // doesn't make everybody after it in the list wait.
        internal static async Task BroadcastAsync(List<string> members, string line)
        {
            List<Task> sends = new List<Task>();
            foreach (string member in members)
                sends.Add(Program.NotifyAsync(member, line));
            await Task.WhenAll(sends);
        }

        // Sends a line to everybody in the list except me (also all at the same time).
        private static async Task BroadcastToOthersAsync(List<string> members, string me, string line)
        {
            List<Task> sends = new List<Task>();
            foreach (string member in members)
            {
                if (!Program.SameName(member, me))
                    sends.Add(Program.NotifyAsync(member, line));
            }
            await Task.WhenAll(sends);
        }

        // Reads the chat number from a line like "TYPING|12". Returns -1 if it is missing or not a number.
        private static int ChatIdOf(string[] p)
        {
            int convId;
            if (p.Length < 2 || !int.TryParse(p[1], out convId))
                return -1;
            return convId;
        }

        // An encrypted photo arrives as "ENC2:" + base64. Returns its bytes, or null if it is not OK.
        private static byte[] ReadEncryptedPhoto(string data)
        {
            if (!Program.IsSealed(data))
                return null;

            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(data.Substring(5));
            }
            catch
            {
                return null;
            }

            if (bytes.Length < 40 || bytes.Length > Program.MaxImageBytes + 100)
                return null;
            return bytes;
        }

        // =================== SENDING MESSAGES ===================

        // Tells only the sender that their message was NOT saved or sent:  SENDERR|chat|reason
        // For the app it is a "chat line" (like MSG), not the answer to a request, so it can come any time.
        internal static async Task SendFailedAsync(string username, int convId, string reason)
        {
            Console.WriteLine("[" + username + " -> chat " + convId + "] NOT sent: " + reason);
            await Program.NotifyAsync(username, "SENDERR|" + convId + "|" + reason);
        }

        // MSG|chat|ENC2:...
        internal static async Task SendTextAsync(string username, string line)
        {
            string[] p = line.Split('|', 3);
            int convId = ChatIdOf(p);
            if (convId == -1 || p.Length < 3)
                return;

            // Messages arrive already encrypted by the sender's app ("ENC2:..."). The server cannot read them.
            string text = p[2];
            if (!Program.IsSealed(text) || text.Length > 24000)
            {
                await SendFailedAsync(username, convId, "The message is not encrypted or is too long");
                return;
            }
            string keyProblem = await Program.CheckKeyVersionAsync(username, convId, text);
            if (keyProblem != null)
            {
                await SendFailedAsync(username, convId, keyProblem);
                return;
            }

            List<string> members = null;
            bool isMember = false;
            long id = 0;
            try
            {
                using (MySqlConnection conn = await Database.OpenAsync())
                {
                    members = await GetMembersAsync(conn, convId);
                    isMember = IsMember(members, username);
                    if (isMember)
                        id = await InsertMessageAsync(conn, convId, username, text, "text");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[DB] Failed to save message from " + username + ": " + ex.Message);
                await SendFailedAsync(username, convId, "The server could not save it");
                return;
            }

            if (!isMember)
            {
                await SendFailedAsync(username, convId, "You are not in this chat");
                return;
            }

            // Sent AFTER the database connection is closed: sending to many apps can take a while.
            Console.WriteLine("[" + username + " -> chat " + convId + "] encrypted message (" + text.Length + " chars)");
            await BroadcastAsync(members, "MSG|" + convId + "|" + id + "|" + username + "|" + text);
        }

        // Saves an encrypted photo as a file (the table keeps only its name). kind = "image" or "once".
        // Returns the members (null = failed, and the sender was already told why) and the new message id.
        private static async Task<List<string>> SavePhotoAsync(string username, int convId, string data, string kind, long[] newId)
        {
            byte[] bytes = ReadEncryptedPhoto(data);
            if (bytes == null)
            {
                await SendFailedAsync(username, convId, "The photo is not encrypted or is too big");
                return null;
            }
            string keyProblem = await Program.CheckKeyVersionAsync(username, convId, data);
            if (keyProblem != null)
            {
                await SendFailedAsync(username, convId, keyProblem);
                return null;
            }

            List<string> members = null;
            bool isMember = false;
            try
            {
                using (MySqlConnection conn = await Database.OpenAsync())
                {
                    members = await GetMembersAsync(conn, convId);
                    isMember = IsMember(members, username);
                    if (isMember)
                    {
                        // The scrambled bytes are saved as they are (.enc2 = an "ENC2:" photo). Only the apps can unlock them.
                        Directory.CreateDirectory(Program.ImageFolder);
                        string fileName = Guid.NewGuid().ToString("N") + ".enc2";
                        await File.WriteAllBytesAsync(Path.Combine(Program.ImageFolder, fileName), bytes);
                        newId[0] = await InsertMessageAsync(conn, convId, username, fileName, kind);
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[DB] Failed to save photo from " + username + ": " + ex.Message);
                await SendFailedAsync(username, convId, "The server could not save the photo");
                return null;
            }

            if (!isMember)
            {
                await SendFailedAsync(username, convId, "You are not in this chat");
                return null;
            }
            Console.WriteLine("[" + username + " -> chat " + convId + "] " + kind + " photo (" + (bytes.Length / 1024) + " KB)");
            return members;
        }

        // IMG|chat|ENC2:base64
        internal static async Task SendImageMessageAsync(string username, string line)
        {
            string[] p = line.Split('|', 3);
            int convId = ChatIdOf(p);
            if (convId == -1 || p.Length < 3)
                return;

            long[] newId = new long[1];   // an array, so SavePhotoAsync can fill it in (async methods can't use "out")
            List<string> members = await SavePhotoAsync(username, convId, p[2], "image", newId);
            if (members == null)
                return;

            await BroadcastAsync(members, "IMG|" + convId + "|" + newId[0] + "|" + username + "|" + p[2]);
        }

        // IMGONCE|chat|ENC2:base64 : a photo that each receiver can open only once.
        internal static async Task SendOnceMessageAsync(string username, string line)
        {
            string[] p = line.Split('|', 3);
            int convId = ChatIdOf(p);
            if (convId == -1 || p.Length < 3)
                return;

            long[] newId = new long[1];
            List<string> members = await SavePhotoAsync(username, convId, p[2], "once", newId);
            if (members == null)
                return;

            // The photo itself is NOT sent now. A receiver asks for it when they tap it (VIEWONCE).
            await BroadcastAsync(members, "ONCE|" + convId + "|" + newId[0] + "|" + username + "|pending");
        }

        // GIF|chat|ENC2:...   (the GIPHY link is encrypted too; the receiving app checks it)
        internal static async Task SendGifMessageAsync(string username, string line)
        {
            string[] p = line.Split('|', 3);
            int convId = ChatIdOf(p);
            if (convId == -1 || p.Length < 3)
                return;

            string gifUrl = p[2].Trim();
            if (!Program.IsSealed(gifUrl) || gifUrl.Length > 2000)
            {
                await SendFailedAsync(username, convId, "The GIF is not encrypted or is too long");
                return;
            }
            string keyProblem = await Program.CheckKeyVersionAsync(username, convId, gifUrl);
            if (keyProblem != null)
            {
                await SendFailedAsync(username, convId, keyProblem);
                return;
            }

            List<string> members = null;
            bool isMember = false;
            long id = 0;
            try
            {
                using (MySqlConnection conn = await Database.OpenAsync())
                {
                    members = await GetMembersAsync(conn, convId);
                    isMember = IsMember(members, username);
                    if (isMember)
                        id = await InsertMessageAsync(conn, convId, username, gifUrl, "gif");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[DB] Failed to save GIF from " + username + ": " + ex.Message);
                await SendFailedAsync(username, convId, "The server could not save the GIF");
                return;
            }

            if (!isMember)
            {
                await SendFailedAsync(username, convId, "You are not in this chat");
                return;
            }

            Console.WriteLine("[" + username + " -> chat " + convId + "] GIF");
            await BroadcastAsync(members, "GIF|" + convId + "|" + id + "|" + username + "|" + gifUrl);
        }

        // =================== OPENING A CHAT ===================

        // OPEN|chat : answers "OK|memberCount|timer", then one line per old message, then the votes
        // and who has read what.
        internal static async Task OpenChatAsync(ClientSession client, string username, string line)
        {
            string[] p = line.Split('|', 3);
            int convId = ChatIdOf(p);
            try
            {
                using (MySqlConnection conn = await Database.OpenAsync())
                {
                    List<string> members = new List<string>();
                    if (convId != -1)
                        members = await GetMembersAsync(conn, convId);
                    if (!IsMember(members, username))
                    {
                        await client.SendAsync("ERR|Chat not found");
                        return;
                    }

                    int ttl = await GetTimerAsync(conn, convId);

                    // 1. The last messages (newest 50, then turned back to oldest-first), as Message objects (Message.cs).
                    List<Message> messages = new List<Message>();
                    using (MySqlCommand cmd = new MySqlCommand(
                        "SELECT id, sender, content, kind FROM (SELECT id, sender, content, kind FROM chat_messages " +
                        "WHERE conversation_id=@c AND (expires_at IS NULL OR expires_at > @now) ORDER BY id DESC LIMIT @n) t ORDER BY id ASC;", conn))
                    {
                        cmd.Parameters.AddWithValue("@c", convId);
                        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow);
                        cmd.Parameters.AddWithValue("@n", Program.HistoryCount);
                        using (MySqlDataReader r = await cmd.ExecuteReaderAsync())
                        {
                            while (await r.ReadAsync())
                                messages.Add(new Message(r.GetInt64(0), convId, r.GetString(1), r.GetString(2), r.GetString(3)));
                        }
                    }

                    // 2. View-once photos: is each one still waiting to be opened (for me), or already opened?
                    //    (After the reader above is closed: one reader at a time per connection.)
                    List<long> pollIds = new List<long>();
                    foreach (Message m in messages)
                    {
                        if (m.IsPoll)
                            pollIds.Add(m.Id);
                        if (!m.IsViewOnce)
                            continue;

                        bool opened = m.Content.Length == 0;   // the file is deleted once everybody opened it
                        if (!opened)
                        {
                            string sql;
                            if (Program.SameName(m.Sender, username))
                                sql = "SELECT COUNT(*) FROM once_views WHERE message_id=@i;";        // my photo: did anybody open it?
                            else
                                sql = "SELECT COUNT(*) FROM once_views WHERE message_id=@i AND username=@u;";   // did I open it?

                            using (MySqlCommand q = new MySqlCommand(sql, conn))
                            {
                                q.Parameters.AddWithValue("@i", m.Id);
                                q.Parameters.AddWithValue("@u", username);
                                opened = Convert.ToInt64(await q.ExecuteScalarAsync()) > 0;
                            }
                        }
                        m.Opened = opened;
                    }

                    // 3. The votes of the polls above, and how far each member has read.
                    List<string> extra = await Program.PollVoteLinesAsync(conn, convId, pollIds);
                    using (MySqlCommand cmd = new MySqlCommand(
                        "SELECT username, last_read_id FROM conversation_members WHERE conversation_id=@c;", conn))
                    {
                        cmd.Parameters.AddWithValue("@c", convId);
                        using (MySqlDataReader r = await cmd.ExecuteReaderAsync())
                        {
                            while (await r.ReadAsync())
                            {
                                string who = r.GetString(0);
                                long lastRead = r.GetInt64(1);
                                if (lastRead > 0 && !Program.SameName(who, username))
                                    extra.Add("SEEN|" + convId + "|" + who + "|" + lastRead);
                            }
                        }
                    }

                    // 4. Send it all.
                    await client.SendAsync("OK|" + members.Count + "|" + ttl);
                    foreach (Message m in messages)
                        await client.SendAsync(m.ToHistoryLine(Program.ImageFolder));
                    foreach (string e in extra)
                        await client.SendAsync(e);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[DB] Error in OPEN: " + ex.Message);
                await client.SendAsync("ERR|Server error, please try again");
            }
        }

        // =================== TYPING AND READ RECEIPTS ===================

        // TYPING|chat : tells the others that this user is typing.
        internal static async Task HandleTypingAsync(string username, string line)
        {
            int convId = ChatIdOf(line.Split('|', 3));
            if (convId == -1)
                return;
            try
            {
                using (MySqlConnection conn = await Database.OpenAsync())
                {
                    List<string> members = await GetMembersAsync(conn, convId);
                    if (!IsMember(members, username))
                        return;
                    await BroadcastToOthersAsync(members, username, "TYP|" + convId + "|" + username);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[DB] Error in TYPING: " + ex.Message);
            }
        }

        // READ|chat : this user has seen everything in the chat so far.
        internal static async Task HandleReadAsync(string username, string line)
        {
            int convId = ChatIdOf(line.Split('|', 3));
            if (convId == -1)
                return;
            try
            {
                using (MySqlConnection conn = await Database.OpenAsync())
                {
                    List<string> members = await GetMembersAsync(conn, convId);
                    if (!IsMember(members, username))
                        return;

                    long maxId;
                    using (MySqlCommand sel = new MySqlCommand(
                        "SELECT COALESCE(MAX(id),0) FROM chat_messages WHERE conversation_id=@c;", conn))
                    {
                        sel.Parameters.AddWithValue("@c", convId);
                        maxId = Convert.ToInt64(await sel.ExecuteScalarAsync());
                    }
                    if (maxId == 0)
                        return;

                    // GREATEST = never go back (an old READ that arrives late can't lower the number).
                    using (MySqlCommand upd = new MySqlCommand(
                        "UPDATE conversation_members SET last_read_id=GREATEST(last_read_id,@m) " +
                        "WHERE conversation_id=@c AND username=@u;", conn))
                    {
                        upd.Parameters.AddWithValue("@m", maxId);
                        upd.Parameters.AddWithValue("@c", convId);
                        upd.Parameters.AddWithValue("@u", username);
                        await upd.ExecuteNonQueryAsync();
                    }

                    await BroadcastToOthersAsync(members, username, "SEEN|" + convId + "|" + username + "|" + maxId);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[DB] Error in READ: " + ex.Message);
            }
        }

        // =================== COMMANDS THAT GET AN ANSWER ===================

        // DELMSG|chat|id   DELCHAT|chat   LEAVEGROUP|chat   GINFO|chat   SETGROUP|chat|bio
        // SETGROUPAVATAR|chat|base64   SETTTL|chat|seconds   VIEWONCE|chat|id   GETIMG|chat|id
        internal static async Task<string> HandleExtraCommandAsync(string username, string line)
        {
            string[] p = line.Split('|', 3);
            string command = p[0].ToUpperInvariant();
            int convId = ChatIdOf(p);
            if (convId == -1)
                return "ERR|Chat not found";
            string rest = Program.Rest(p, 2);

            switch (command)
            {
                case "DELMSG": return await DeleteMessageAsync(username, convId, rest.Trim());
                case "DELCHAT": return await DeleteChatAsync(username, convId, false);
                case "LEAVEGROUP": return await LeaveGroupAsync(username, convId);
                case "GINFO": return await GroupInfoAsync(username, convId);
                case "SETGROUP": return await SetGroupBioAsync(username, convId, rest);
                case "SETGROUPAVATAR": return await SetGroupAvatarAsync(username, convId, rest.Trim());
                case "SETTTL": return await SetTimerAsync(username, convId, rest.Trim());
                case "VIEWONCE": return await ViewOncePhotoAsync(username, convId, rest.Trim());
                case "GETIMG": return await GetPhotoAsync(username, convId, rest.Trim());
                default: return "ERR|Unknown command";
            }
        }

        // Runs one DELETE/UPDATE command that uses @c (the chat) and @u (a user).
        private static async Task RunChatSqlAsync(MySqlConnection conn, string sql, int convId, string username)
        {
            using (MySqlCommand cmd = new MySqlCommand(sql, conn))
            {
                cmd.Parameters.AddWithValue("@c", convId);
                cmd.Parameters.AddWithValue("@u", username);
                await cmd.ExecuteNonQueryAsync();
            }
        }

        // DELMSG: you can delete your own messages, for everybody, for good.
        private static async Task<string> DeleteMessageAsync(string username, int convId, string idText)
        {
            long msgId;
            if (!long.TryParse(idText, out msgId))
                return "ERR|Message not found";

            using (MySqlConnection conn = await Database.OpenAsync())
            {
                List<string> members = await GetMembersAsync(conn, convId);
                if (!IsMember(members, username))
                    return "ERR|Chat not found";

                string sender = null, content = "", kind = "text";
                using (MySqlCommand sel = new MySqlCommand(
                    "SELECT sender, content, kind FROM chat_messages WHERE id=@i AND conversation_id=@c;", conn))
                {
                    sel.Parameters.AddWithValue("@i", msgId);
                    sel.Parameters.AddWithValue("@c", convId);
                    using (MySqlDataReader r = await sel.ExecuteReaderAsync())
                    {
                        if (await r.ReadAsync())
                        {
                            sender = r.GetString(0);
                            content = r.GetString(1);
                            kind = r.GetString(2);
                        }
                    }
                }
                if (sender == null)
                    return "ERR|Message not found";
                if (!Program.SameName(sender, username))
                    return "ERR|You can only delete your own messages";

                await DeleteOneMessageAsync(conn, msgId, kind, content);

                Console.WriteLine("[" + username + "] deleted message " + msgId + " in chat " + convId);
                await BroadcastAsync(members, "DEL|" + convId + "|" + msgId);
                return "OK";
            }
        }

        // Removes one message: its row, its photo file (if it has one) and its view-once records.
        private static async Task DeleteOneMessageAsync(MySqlConnection conn, long msgId, string kind, string content)
        {
            if (kind == "image" || kind == "once")
                Program.DeleteFile(Program.ImageFolder, content);

            using (MySqlCommand del = new MySqlCommand("DELETE FROM chat_messages WHERE id=@i;", conn))
            {
                del.Parameters.AddWithValue("@i", msgId);
                await del.ExecuteNonQueryAsync();
            }
            using (MySqlCommand delViews = new MySqlCommand("DELETE FROM once_views WHERE message_id=@i;", conn))
            {
                delViews.Parameters.AddWithValue("@i", msgId);
                await delViews.ExecuteNonQueryAsync();
            }
            using (MySqlCommand delVotes = new MySqlCommand("DELETE FROM poll_votes WHERE message_id=@i;", conn))
            {
                delVotes.Parameters.AddWithValue("@i", msgId);   // if it was a poll, its votes go too
                await delVotes.ExecuteNonQueryAsync();
            }
        }

        // DELCHAT: removes the chat and everything in it, for everybody, for good.
        // force = true skips the "only the creator may delete a group" check (used when the last member leaves).
        private static async Task<string> DeleteChatAsync(string username, int convId, bool force)
        {
            using (MySqlConnection conn = await Database.OpenAsync())
            {
                List<string> members = await GetMembersAsync(conn, convId);
                if (!IsMember(members, username))
                    return "ERR|Chat not found";

                string type, createdBy, avatarFile;
                using (MySqlCommand sel = new MySqlCommand(
                    "SELECT type, created_by, avatar_file FROM conversations WHERE id=@c;", conn))
                {
                    sel.Parameters.AddWithValue("@c", convId);
                    using (MySqlDataReader r = await sel.ExecuteReaderAsync())
                    {
                        if (!await r.ReadAsync())
                            return "ERR|Chat not found";
                        type = r.GetString(0);
                        createdBy = r.GetString(1);
                        avatarFile = null;
                        if (!r.IsDBNull(2))
                            avatarFile = r.GetString(2);
                    }
                }

                if (!force && type == "group" && !Program.SameName(createdBy, username))
                    return "ERR|Only " + createdBy + " (who created the group) can delete it";

                // The photo files of this chat (deleted only after the rows are really gone, below).
                List<string> files = new List<string>();
                using (MySqlCommand sel = new MySqlCommand(
                    "SELECT content FROM chat_messages WHERE conversation_id=@c AND kind IN ('image','once') AND content<>'';", conn))
                {
                    sel.Parameters.AddWithValue("@c", convId);
                    using (MySqlDataReader r = await sel.ExecuteReaderAsync())
                    {
                        while (await r.ReadAsync())
                            files.Add(r.GetString(0));
                    }
                }
                // Delete the rows in every table (the order matters: the messages before the chat itself).
                // A TRANSACTION: all of these happen, or none - never half a chat (for example messages
                // without a chat, or a chat without members).
                string[] statements =
                {
                    "DELETE FROM once_views WHERE message_id IN (SELECT id FROM chat_messages WHERE conversation_id=@c);",
                    "DELETE FROM poll_votes WHERE message_id IN (SELECT id FROM chat_messages WHERE conversation_id=@c);",
                    "DELETE FROM chat_messages WHERE conversation_id=@c;",
                    "DELETE FROM chat_keys WHERE conversation_id=@c;",
                    "DELETE FROM conversation_members WHERE conversation_id=@c;",
                    "DELETE FROM conversations WHERE id=@c;"
                };
                using (MySqlTransaction tx = await conn.BeginTransactionAsync())
                {
                    foreach (string sql in statements)
                        await RunChatSqlAsync(conn, sql, convId, username);
                    await tx.CommitAsync();
                }
                Program.RemoveKeyLock(convId);   // the chat is gone, so is its key lock (Keys.cs)

                // Only now the files: if the database part had failed, the chat would still be there
                // and must still have its photos.
                foreach (string file in files)
                    Program.DeleteFile(Program.ImageFolder, file);
                Program.DeleteFile(Program.AvatarFolder, avatarFile);

                Console.WriteLine("[" + username + "] deleted chat " + convId);
                await BroadcastToOthersAsync(members, username, "GONE|" + convId);
                return "OK";
            }
        }

        // LEAVEGROUP: "deleting" a group only removes you from it. The others keep the group and its messages.
        // When the last member leaves, the group is deleted for good.
        private static async Task<string> LeaveGroupAsync(string username, int convId)
        {
            List<string> members;
            using (MySqlConnection conn = await Database.OpenAsync())
            {
                members = await GetMembersAsync(conn, convId);
                if (!IsMember(members, username))
                    return "ERR|Chat not found";

                string type;
                using (MySqlCommand sel = new MySqlCommand("SELECT type FROM conversations WHERE id=@c;", conn))
                {
                    sel.Parameters.AddWithValue("@c", convId);
                    type = Database.AsText(await sel.ExecuteScalarAsync());
                }
                if (type != "group")
                    return "ERR|Only groups can be left";

                if (members.Count > 1)
                {
                    // All together (a transaction): never "left the group but still has its key".
                    // The key version goes up: the group will get a NEW key that the one who left never sees,
                    // so they can't read anything written after they left (key rotation).
                    using (MySqlTransaction tx = await conn.BeginTransactionAsync())
                    {
                        await RunChatSqlAsync(conn, "DELETE FROM conversation_members WHERE conversation_id=@c AND username=@u;", convId, username);
                        await RunChatSqlAsync(conn, "DELETE FROM chat_keys WHERE conversation_id=@c AND username=@u;", convId, username);
                        await RunChatSqlAsync(conn, "UPDATE conversations SET key_version = key_version + 1 WHERE id=@c;", convId, username);
                        await tx.CommitAsync();
                    }
                    Console.WriteLine("[" + username + "] left group " + convId + " (the group gets a new key)");
                }
                else
                {
                    members = null;
                }
            }

            if (members != null)
            {
                // Tell the others: forget the old key, the next message needs the new one.
                await BroadcastToOthersAsync(members, username, "KEYS|" + convId);
                return "OK";
            }

            // I was the last member: delete the whole group.
            return await DeleteChatAsync(username, convId, true);
        }

        // GINFO -> GINFO|name<TAB>bio<TAB>pictureBase64<TAB>creator<TAB>member1,member2,...
        private static async Task<string> GroupInfoAsync(string username, int convId)
        {
            using (MySqlConnection conn = await Database.OpenAsync())
            {
                List<string> members = await GetMembersAsync(conn, convId);
                if (!IsMember(members, username))
                    return "ERR|Chat not found";

                string type, name, bio, createdBy, avatar;
                using (MySqlCommand sel = new MySqlCommand(
                    "SELECT type, name, bio, created_by, avatar_file FROM conversations WHERE id=@c;", conn))
                {
                    sel.Parameters.AddWithValue("@c", convId);
                    using (MySqlDataReader r = await sel.ExecuteReaderAsync())
                    {
                        if (!await r.ReadAsync())
                            return "ERR|Chat not found";
                        type = r.GetString(0);
                        name = "";
                        if (!r.IsDBNull(1))
                            name = r.GetString(1);
                        bio = r.GetString(2);
                        createdBy = r.GetString(3);
                        avatar = "";
                        if (!r.IsDBNull(4))
                            avatar = Program.ReadPicture(Program.AvatarFolder, r.GetString(4));
                    }
                }
                if (type != "group")
                    return "ERR|This is not a group";

                return "GINFO|" + name + "\t" + bio + "\t" + avatar + "\t" + createdBy + "\t" + string.Join(",", members);
            }
        }

        // Any member may change the group's bio.
        private static async Task<string> SetGroupBioAsync(string username, int convId, string bio)
        {
            using (MySqlConnection conn = await Database.OpenAsync())
            {
                List<string> members = await GetMembersAsync(conn, convId);
                if (!IsMember(members, username))
                    return "ERR|Chat not found";

                using (MySqlCommand upd = new MySqlCommand(
                    "UPDATE conversations SET bio=@b WHERE id=@c AND type='group';", conn))
                {
                    upd.Parameters.AddWithValue("@b", Program.CleanText(bio, 150));
                    upd.Parameters.AddWithValue("@c", convId);
                    int changed = await upd.ExecuteNonQueryAsync();
                    if (changed == 0)
                        return "ERR|This is not a group";
                }

                await BroadcastToOthersAsync(members, username, "GUPD|" + convId);
                return "OK";
            }
        }

        // Any member may change the group's picture (empty = remove it).
        private static async Task<string> SetGroupAvatarAsync(string username, int convId, string base64)
        {
            using (MySqlConnection conn = await Database.OpenAsync())
            {
                List<string> members = await GetMembersAsync(conn, convId);
                if (!IsMember(members, username))
                    return "ERR|Chat not found";

                string newFile = null;
                if (base64.Length > 0)
                {
                    newFile = await Program.SaveJpegAsync(Program.AvatarFolder, base64);
                    if (newFile.StartsWith("ERR|"))
                        return newFile;
                }

                string oldFile;
                using (MySqlCommand sel = new MySqlCommand("SELECT avatar_file FROM conversations WHERE id=@c AND type='group';", conn))
                {
                    sel.Parameters.AddWithValue("@c", convId);
                    oldFile = Database.AsText(await sel.ExecuteScalarAsync());
                }

                using (MySqlCommand upd = new MySqlCommand(
                    "UPDATE conversations SET avatar_file=@f WHERE id=@c AND type='group';", conn))
                {
                    upd.Parameters.AddWithValue("@f", Database.ToDb(newFile));
                    upd.Parameters.AddWithValue("@c", convId);
                    await upd.ExecuteNonQueryAsync();
                }

                Program.DeleteFile(Program.AvatarFolder, oldFile);
                await BroadcastToOthersAsync(members, username, "GUPD|" + convId);
                return "OK";
            }
        }

        // =================== DISAPPEARING MESSAGES ===================

        // Off, 10 seconds, 1 minute, 1 hour, 1 day.
        private static int[] AllowedTimers = { 0, 10, 60, 3600, 86400 };

        // SETTTL|chat|seconds : 0 = off. Applies to messages sent from now on.
        private static async Task<string> SetTimerAsync(string username, int convId, string secondsText)
        {
            int seconds;
            if (!int.TryParse(secondsText, out seconds) || Array.IndexOf(AllowedTimers, seconds) == -1)
                return "ERR|Invalid timer";

            using (MySqlConnection conn = await Database.OpenAsync())
            {
                List<string> members = await GetMembersAsync(conn, convId);
                if (!IsMember(members, username))
                    return "ERR|Chat not found";

                using (MySqlCommand upd = new MySqlCommand("UPDATE conversations SET ttl_seconds=@t WHERE id=@c;", conn))
                {
                    upd.Parameters.AddWithValue("@t", seconds);
                    upd.Parameters.AddWithValue("@c", convId);
                    await upd.ExecuteNonQueryAsync();
                }

                Console.WriteLine("[" + username + "] set the timer of chat " + convId + " to " + seconds + " s");
                await BroadcastAsync(members, "TTL|" + convId + "|" + seconds);
                return "OK";
            }
        }

        // Runs for as long as the server runs: every 5 seconds it removes the messages whose time is up.
        internal static async Task RunExpirySweeperAsync()
        {
            while (true)
            {
                try
                {
                    await DeleteExpiredMessagesAsync();
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[SWEEP] " + ex.Message);
                }
                await Task.Delay(5000);
            }
        }

        private static async Task DeleteExpiredMessagesAsync()
        {
            using (MySqlConnection conn = await Database.OpenAsync())
            {
                // First read the expired messages (one reader at a time per connection)...
                List<long> ids = new List<long>();
                List<int> chats = new List<int>();
                List<string> contents = new List<string>();
                List<string> kinds = new List<string>();

                using (MySqlCommand sel = new MySqlCommand(
                    "SELECT id, conversation_id, content, kind FROM chat_messages " +
                    "WHERE expires_at IS NOT NULL AND expires_at <= @now LIMIT 200;", conn))
                {
                    sel.Parameters.AddWithValue("@now", DateTime.UtcNow);
                    using (MySqlDataReader r = await sel.ExecuteReaderAsync())
                    {
                        while (await r.ReadAsync())
                        {
                            ids.Add(r.GetInt64(0));
                            chats.Add(r.GetInt32(1));
                            contents.Add(r.GetString(2));
                            kinds.Add(r.GetString(3));
                        }
                    }
                }
                if (ids.Count == 0)
                    return;

                // ...then delete them one by one and tell the members of each chat.
                for (int i = 0; i < ids.Count; i++)
                {
                    await DeleteOneMessageAsync(conn, ids[i], kinds[i], contents[i]);
                    List<string> members = await GetMembersAsync(conn, chats[i]);
                    await BroadcastAsync(members, "DEL|" + chats[i] + "|" + ids[i]);
                }
                Console.WriteLine("[SWEEP] removed " + ids.Count + " expired message(s)");
            }
        }

        // =================== PHOTOS ===================

        // GETIMG|chat|messageId -> IMGDATA|ENC2:photo   (one photo of the chat history, see Message.ToHistoryLine)
        // Only for members of the chat, and only for a normal photo (view-once photos use VIEWONCE).
        private static async Task<string> GetPhotoAsync(string username, int convId, string idText)
        {
            long msgId;
            if (!long.TryParse(idText, out msgId))
                return "ERR|Photo not found";

            string content = null;
            using (MySqlConnection conn = await Database.OpenAsync())
            {
                List<string> members = await GetMembersAsync(conn, convId);
                if (!IsMember(members, username))
                    return "ERR|Chat not found";

                using (MySqlCommand sel = new MySqlCommand(
                    "SELECT content FROM chat_messages WHERE id=@i AND conversation_id=@c AND kind='image';", conn))
                {
                    sel.Parameters.AddWithValue("@i", msgId);
                    sel.Parameters.AddWithValue("@c", convId);
                    object value = await sel.ExecuteScalarAsync();
                    if (value != null && value != DBNull.Value)
                        content = Convert.ToString(value);
                }
            }
            if (content == null)
                return "ERR|Photo not found";

            string path = Path.Combine(Program.ImageFolder, Path.GetFileName(content));
            try
            {
                byte[] bytes = await File.ReadAllBytesAsync(path);   // async: doesn't block a thread while reading
                return "IMGDATA|" + Message.PhotoPrefix(path) + Convert.ToBase64String(bytes);
            }
            catch (IOException)
            {
                return "ERR|This photo is no longer available";
            }
        }

        // =================== VIEW-ONCE PHOTOS ===================

        // VIEWONCE|chat|messageId : a receiver opens the photo. Each person can do it once.
        // When every receiver has opened it, the file is deleted from the server (the chat keeps a note).
        private static async Task<string> ViewOncePhotoAsync(string username, int convId, string idText)
        {
            long msgId;
            if (!long.TryParse(idText, out msgId))
                return "ERR|Photo not found";

            using (MySqlConnection conn = await Database.OpenAsync())
            {
                List<string> members = await GetMembersAsync(conn, convId);
                if (!IsMember(members, username))
                    return "ERR|Chat not found";

                string sender = null, content = "", kind = "";
                using (MySqlCommand sel = new MySqlCommand(
                    "SELECT sender, content, kind FROM chat_messages WHERE id=@i AND conversation_id=@c;", conn))
                {
                    sel.Parameters.AddWithValue("@i", msgId);
                    sel.Parameters.AddWithValue("@c", convId);
                    using (MySqlDataReader r = await sel.ExecuteReaderAsync())
                    {
                        if (await r.ReadAsync())
                        {
                            sender = r.GetString(0);
                            content = r.GetString(1);
                            kind = r.GetString(2);
                        }
                    }
                }
                if (sender == null || kind != "once") return "ERR|Photo not found";
                if (Program.SameName(sender, username)) return "ERR|You sent this photo";
                if (content.Length == 0) return "ERR|This photo was already opened";

                // Read the photo FIRST, and only then count this view. (The other way round, two people opening
                // it at the same moment could go wrong: the last one's view deletes the file before the
                // first one has read it. Now the file is only deleted after every viewer already has it.)
                string path = Path.Combine(Program.ImageFolder, Path.GetFileName(content));
                if (!File.Exists(path))
                    return "ERR|This photo is no longer available";
                string data;
                try
                {
                    data = Message.PhotoPrefix(path) + Convert.ToBase64String(await File.ReadAllBytesAsync(path));
                }
                catch (IOException)
                {
                    return "ERR|This photo is no longer available";   // deleted a moment ago
                }

                // INSERT IGNORE adds 0 rows if this person already opened it: only the first open counts.
                using (MySqlCommand ins = new MySqlCommand("INSERT IGNORE INTO once_views (message_id, username) VALUES (@i,@u);", conn))
                {
                    ins.Parameters.AddWithValue("@i", msgId);
                    ins.Parameters.AddWithValue("@u", username);
                    int added = await ins.ExecuteNonQueryAsync();
                    if (added == 0)
                        return "ERR|You already opened this photo";
                }

                // Has everybody (except the sender) opened it now? Then delete the file.
                long views;
                using (MySqlCommand cnt = new MySqlCommand("SELECT COUNT(*) FROM once_views WHERE message_id=@i;", conn))
                {
                    cnt.Parameters.AddWithValue("@i", msgId);
                    views = Convert.ToInt64(await cnt.ExecuteScalarAsync());
                }
                if (views >= members.Count - 1)
                {
                    Program.DeleteFile(Program.ImageFolder, content);
                    using (MySqlCommand clear = new MySqlCommand("UPDATE chat_messages SET content='' WHERE id=@i;", conn))
                    {
                        clear.Parameters.AddWithValue("@i", msgId);
                        await clear.ExecuteNonQueryAsync();
                    }
                    Console.WriteLine("[" + username + "] opened the last view-once photo " + msgId + ": file deleted");
                }

                await BroadcastAsync(members, "VIEWED|" + convId + "|" + msgId + "|" + username);
                return "ONCEDATA|" + data;
            }
        }

        // =================== CREATING AND LISTING CHATS (moved from Program.cs) ===================

        // CHATS -> one line per chat:  id, type, title, preview, other person, last sender, last kind, last text
        // The server can't read the messages, so the app builds the preview text itself.
        internal static async Task<string> ListChatsAsync(string username)
        {
            string sql = @"
                SELECT c.id, c.type,
                  CASE WHEN c.type='dm'
                       THEN (SELECT m2.username FROM conversation_members m2
                             WHERE m2.conversation_id=c.id AND m2.username<>@u LIMIT 1)
                       ELSE c.name END AS title,
                  (SELECT m.sender  FROM chat_messages m WHERE m.conversation_id=c.id ORDER BY m.id DESC LIMIT 1) AS last_sender,
                  (SELECT m.kind    FROM chat_messages m WHERE m.conversation_id=c.id ORDER BY m.id DESC LIMIT 1) AS last_kind,
                  (SELECT m.content FROM chat_messages m WHERE m.conversation_id=c.id AND m.kind='text' ORDER BY m.id DESC LIMIT 1) AS last_text,
                  (SELECT MAX(m.id) FROM chat_messages m WHERE m.conversation_id=c.id) AS last_id,
                  CASE WHEN c.type='dm'
                       THEN (SELECT p.display_name FROM conversation_members m3
                             JOIN profiles p
                               ON p.username COLLATE utf8mb4_general_ci = m3.username COLLATE utf8mb4_general_ci
                             WHERE m3.conversation_id=c.id AND m3.username<>@u LIMIT 1)
                       ELSE NULL END AS other_display
                FROM conversations c
                JOIN conversation_members cm ON cm.conversation_id=c.id
                WHERE cm.username=@u
                ORDER BY COALESCE(last_id,0) DESC, c.id DESC;";

            // ONE query for the whole list. (Before, every direct chat asked the database again for the
            // other person's display name: 1 + N queries, the "N+1" problem. Now it is part of the query.)
            using (MySqlConnection conn = await Database.OpenAsync())
            {
                List<ChatSummary> chats = new List<ChatSummary>();
                using (MySqlCommand cmd = new MySqlCommand(sql, conn))
                {
                    cmd.Parameters.AddWithValue("@u", username);
                    using (MySqlDataReader r = await cmd.ExecuteReaderAsync())
                    {
                        while (await r.ReadAsync())
                        {
                            ChatSummary chat = new ChatSummary();
                            chat.Id = r.GetInt32(0);
                            chat.Type = r.GetString(1);
                            chat.Title = r.IsDBNull(2) ? "(unknown)" : r.GetString(2);
                            chat.LastSender = r.IsDBNull(3) ? "" : r.GetString(3);
                            chat.LastKind = r.IsDBNull(4) ? "" : r.GetString(4);
                            string kind = chat.LastKind;

                            string content = "";
                            if (kind == "text" && !r.IsDBNull(5))
                            {
                                content = r.GetString(5);
                                if (content.StartsWith("ENC1:") || content.StartsWith("ENC2:"))
                                {
                                    if (content.Length > 2000)
                                        content = "";            // too long for a preview
                                }
                                else
                                {
                                    content = Program.OneLine(content, 60);   // an old message from before encryption
                                }
                            }
                            chat.LastText = content;

                            // A direct chat shows the other person's display name (if they set one).
                            chat.OtherUser = "";
                            if (chat.Type == "dm")
                            {
                                chat.OtherUser = chat.Title;
                                if (!r.IsDBNull(7) && r.GetString(7).Length > 0)
                                    chat.Title = r.GetString(7);
                            }
                            chat.Title = Program.OneLine(chat.Title, 40);
                            chats.Add(chat);
                        }
                    }
                }

                List<string> lines = new List<string>();
                foreach (ChatSummary chat in chats)
                    lines.Add(chat.ToLine());   // Message.cs
                return "CHATS|" + string.Join("\n", lines);
            }
        }

        // The real username (as written at sign-up), or null if there is no such verified user.
        internal static async Task<string> FindUserAsync(MySqlConnection conn, string name)
        {
            if (!Program.UsernameRegex.IsMatch(name))
                return null;
            using (MySqlCommand cmd = new MySqlCommand("SELECT username FROM accounts WHERE username=@u AND verified=1;", conn))
            {
                cmd.Parameters.AddWithValue("@u", name);
                return Database.AsText(await cmd.ExecuteScalarAsync());
            }
        }

        // Creates a chat (dm or group) with its members. Returns the new chat's id.
        private static async Task<int> AddConversationAsync(MySqlConnection conn, string type, string name, string dmKey,
            string creator, List<string> members)
        {
            // A TRANSACTION: the chat and all its members are saved together. Without it, an error in the
            // middle could leave a chat with only some of its members (or with none).
            long id;
            using (MySqlTransaction tx = await conn.BeginTransactionAsync())
            {
                using (MySqlCommand ins = new MySqlCommand(
                    "INSERT INTO conversations (type, name, dm_key, created_by, created_at) VALUES (@t,@n,@k,@c,@d); SELECT LAST_INSERT_ID();", conn))
                {
                    ins.Parameters.AddWithValue("@t", type);
                    ins.Parameters.AddWithValue("@n", Database.ToDb(name));
                    ins.Parameters.AddWithValue("@k", Database.ToDb(dmKey));
                    ins.Parameters.AddWithValue("@c", creator);
                    ins.Parameters.AddWithValue("@d", DateTime.UtcNow);
                    id = Convert.ToInt64(await ins.ExecuteScalarAsync());
                }

                foreach (string member in members)
                {
                    using (MySqlCommand add = new MySqlCommand(
                        "INSERT IGNORE INTO conversation_members (conversation_id, username) VALUES (@i,@u);", conn))
                    {
                        add.Parameters.AddWithValue("@i", id);
                        add.Parameters.AddWithValue("@u", member);
                        await add.ExecuteNonQueryAsync();
                    }
                }

                await tx.CommitAsync();   // if we never get here, "using" undoes everything (rollback)
            }
            return (int)id;
        }

        // DM|username
        internal static async Task<string> StartDmAsync(string me, string other)
        {
            using (MySqlConnection conn = await Database.OpenAsync())
            {
                string target = await FindUserAsync(conn, other);
                if (target == null)
                    return "ERR|" + NoSuchUser;
                if (Program.SameName(target, me))
                    return "ERR|You can't message yourself";

                // Each pair of people has one direct chat. Its key is the two names in ABC order: "adam,dana".
                string a = me.ToLowerInvariant();
                string b = target.ToLowerInvariant();
                string key;
                if (string.CompareOrdinal(a, b) < 0)
                    key = a + "," + b;
                else
                    key = b + "," + a;

                using (MySqlCommand sel = new MySqlCommand("SELECT id FROM conversations WHERE dm_key=@k;", conn))
                {
                    sel.Parameters.AddWithValue("@k", key);
                    object found = await sel.ExecuteScalarAsync();
                    if (found != null)
                        return "OK|" + Convert.ToInt32(found);   // the chat already exists
                }

                List<string> members = new List<string>();
                members.Add(me);
                members.Add(target);
                int id = await AddConversationAsync(conn, "dm", null, key, me, members);
                await Program.NotifyAsync(target, "NEW|" + id);
                return "OK|" + id;
            }
        }

        // GROUP|name|user1,user2,...
        internal static async Task<string> CreateGroupAsync(string me, string name, string memberList)
        {
            if (!Program.GroupNameRegex.IsMatch(name))
                return "ERR|Group name must be 1-30 characters";

            // The names that were asked for, without repeats and without me.
            List<string> wanted = new List<string>();
            string[] parts = memberList.Split(new char[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string part in parts)
            {
                if (!Program.UsernameRegex.IsMatch(part))
                    return "ERR|" + NoSuchUser;   // never trust the client: no '|' or other strange characters
                if (!Program.SameName(part, me) && !IsMember(wanted, part))
                    wanted.Add(part);
            }

            if (wanted.Count == 0) return "ERR|Add at least one other member";
            if (wanted.Count > 50) return "ERR|A group can have up to 50 members";

            using (MySqlConnection conn = await Database.OpenAsync())
            {
                List<string> members = new List<string>();
                members.Add(me);
                foreach (string w in wanted)
                {
                    string found = await FindUserAsync(conn, w);
                    if (found == null)
                        return "ERR|" + NoSuchUser;
                    members.Add(found);
                }

                int id = await AddConversationAsync(conn, "group", name, null, me, members);
                foreach (string member in members)
                {
                    if (member != me)
                        await Program.NotifyAsync(member, "NEW|" + id);
                }
                return "OK|" + id;
            }
        }

        // The usernames of everybody in a chat.
        internal static async Task<List<string>> GetMembersAsync(MySqlConnection conn, int conversationId)
        {
            List<string> list = new List<string>();
            using (MySqlCommand cmd = new MySqlCommand("SELECT username FROM conversation_members WHERE conversation_id=@c;", conn))
            {
                cmd.Parameters.AddWithValue("@c", conversationId);
                using (MySqlDataReader r = await cmd.ExecuteReaderAsync())
                {
                    while (await r.ReadAsync())
                        list.Add(r.GetString(0));
                }
            }
            return list;
        }
    }
}
