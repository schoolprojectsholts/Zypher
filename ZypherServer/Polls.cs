using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MySqlConnector;

namespace ZypherServer
{
    // Polls ("Where do we meet? A / B / C") and the data for searching a chat.
    //
    //   POLL|chat|ENC1:...              -> OK      everybody gets  POLL|chat|id|sender|ENC1:...
    //   VOTE|chat|pollId|choice         -> OK      everybody gets  PVOTE|chat|pollId|user|choice
    //   SEARCHDATA|chat                 -> SEARCHDATA|id<TAB>sender<TAB>unixTime<TAB>ENC1:...  (one per line)
    //
    // The question and the answers are encrypted by the app. The server only sees
    // "user X picked answer number 2", never what answer number 2 says.
    internal partial class Program
    {
        private const int MaxPollChoices = 10;
        private const int MaxSearchRows = 3000;

        private static async Task InitPollsAsync(MySqlConnection conn)
        {
            await RunSqlAsync(conn, @"
                CREATE TABLE IF NOT EXISTS poll_votes (
                    message_id BIGINT NOT NULL,
                    username VARCHAR(20) NOT NULL,
                    choice INT NOT NULL,
                    PRIMARY KEY (message_id, username)
                );");
        }

        // POLL|chat|ENC1:...   (the poll is saved like a message, with kind = 'poll')
        private static async Task<string> CreatePollAsync(string username, string line)
        {
            string[] p = line.Split('|', 3);
            int convId;
            if (p.Length < 3 || !int.TryParse(p[1], out convId))
                return "ERR|Chat not found";

            string content = p[2];
            if (!content.StartsWith("ENC1:") || content.Length > 8000)
                return "ERR|Bad poll";

            using (MySqlConnection conn = await OpenAsync())
            {
                List<string> members = await GetMembersAsync(conn, convId);
                if (!IsMember(members, username))
                    return "ERR|Chat not found";

                long id = await InsertMessageAsync(conn, convId, username, content, "poll");
                Console.WriteLine("[" + username + " -> chat " + convId + "] poll");
                await BroadcastAsync(members, "POLL|" + convId + "|" + id + "|" + username + "|" + content);
            }
            return "OK";
        }

        // VOTE|chat|pollId|choice   (voting again replaces your earlier vote)
        private static async Task<string> VoteAsync(string username, string line)
        {
            string[] p = line.Split('|');
            if (p.Length < 4)
                return "ERR|Bad vote";

            int convId, choice;
            long pollId;
            if (!int.TryParse(p[1], out convId) || !long.TryParse(p[2], out pollId) || !int.TryParse(p[3], out choice))
                return "ERR|Bad vote";
            if (choice < 0 || choice >= MaxPollChoices)
                return "ERR|Bad vote";

            using (MySqlConnection conn = await OpenAsync())
            {
                List<string> members = await GetMembersAsync(conn, convId);
                if (!IsMember(members, username))
                    return "ERR|Chat not found";

                // Is there really a poll with this id in this chat?
                using (MySqlCommand chk = new MySqlCommand(
                    "SELECT COUNT(*) FROM chat_messages WHERE id=@i AND conversation_id=@c AND kind='poll';", conn))
                {
                    chk.Parameters.AddWithValue("@i", pollId);
                    chk.Parameters.AddWithValue("@c", convId);
                    if (Convert.ToInt64(await chk.ExecuteScalarAsync()) == 0)
                        return "ERR|Poll not found";
                }

                // REPLACE = insert, or overwrite the row if this user already voted.
                using (MySqlCommand up = new MySqlCommand(
                    "REPLACE INTO poll_votes (message_id, username, choice) VALUES (@i,@u,@k);", conn))
                {
                    up.Parameters.AddWithValue("@i", pollId);
                    up.Parameters.AddWithValue("@u", username);
                    up.Parameters.AddWithValue("@k", choice);
                    await up.ExecuteNonQueryAsync();
                }

                await BroadcastAsync(members, "PVOTE|" + convId + "|" + pollId + "|" + username + "|" + choice);
            }
            return "OK";
        }

        // When a chat is opened: the votes of the polls in it (sent after the history lines).
        private static async Task<List<string>> PollVoteLinesAsync(MySqlConnection conn, int convId, List<long> pollIds)
        {
            List<string> lines = new List<string>();
            foreach (long pollId in pollIds)
            {
                using (MySqlCommand cmd = new MySqlCommand("SELECT username, choice FROM poll_votes WHERE message_id=@i;", conn))
                {
                    cmd.Parameters.AddWithValue("@i", pollId);
                    using (MySqlDataReader r = await cmd.ExecuteReaderAsync())
                    {
                        while (await r.ReadAsync())
                            lines.Add("PVOTE|" + convId + "|" + pollId + "|" + r.GetString(0) + "|" + r.GetInt32(1));
                    }
                }
            }
            return lines;
        }

        // SEARCHDATA|chat : all the (encrypted) text messages, so the app can search them after decrypting.
        // The server itself can't search: it only has scrambled text.
        private static async Task<string> SearchDataAsync(string username, string line)
        {
            string[] p = line.Split('|');
            int convId;
            if (p.Length < 2 || !int.TryParse(p[1], out convId))
                return "ERR|Chat not found";

            List<string> rows = new List<string>();
            using (MySqlConnection conn = await OpenAsync())
            {
                List<string> members = await GetMembersAsync(conn, convId);
                if (!IsMember(members, username))
                    return "ERR|Chat not found";

                using (MySqlCommand cmd = new MySqlCommand(
                    "SELECT id, sender, sent_at, content FROM chat_messages WHERE conversation_id=@c AND kind='text' " +
                    "AND (expires_at IS NULL OR expires_at > @now) ORDER BY id DESC LIMIT @n;", conn))
                {
                    cmd.Parameters.AddWithValue("@c", convId);
                    cmd.Parameters.AddWithValue("@now", DateTime.UtcNow);
                    cmd.Parameters.AddWithValue("@n", MaxSearchRows);
                    using (MySqlDataReader r = await cmd.ExecuteReaderAsync())
                    {
                        while (await r.ReadAsync())
                        {
                            // The time is sent as "Unix time": seconds since 1.1.1970.
                            DateTime sentAt = DateTime.SpecifyKind(r.GetDateTime(2), DateTimeKind.Utc);
                            long unix = new DateTimeOffset(sentAt).ToUnixTimeSeconds();
                            rows.Add(r.GetInt64(0) + "\t" + r.GetString(1) + "\t" + unix + "\t" + r.GetString(3));
                        }
                    }
                }
            }
            return "SEARCHDATA|" + string.Join("\n", rows);
        }
    }
}
