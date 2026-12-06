using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MySqlConnector;

namespace ZypherServer
{
    // Polls ("Where do we meet? A / B / C").
    //
    //   POLL|chat|ENC2:...              -> OK      everybody gets  POLL|chat|id|sender|ENC2:...
    //   VOTE|chat|pollId|choice         -> OK      everybody gets  PVOTE|chat|pollId|user|choice
    //
    // The question and the answers are encrypted by the app. The server only sees
    // "user X picked answer number 2", never what answer number 2 says.
    internal partial class Program
    {
        private const int MaxPollChoices = 10;

        private static async Task InitPollsAsync(MySqlConnection conn)
        {
            await Database.RunSqlAsync(conn, @"
                CREATE TABLE IF NOT EXISTS poll_votes (
                    message_id BIGINT NOT NULL,
                    username VARCHAR(20) NOT NULL,
                    choice INT NOT NULL,
                    PRIMARY KEY (message_id, username)
                );");
        }

        // POLL|chat|ENC2:...   (the poll is saved like a message, with kind = 'poll')
        private static async Task<string> CreatePollAsync(string username, string line)
        {
            string[] p = line.Split('|', 3);
            int convId;
            if (p.Length < 3 || !int.TryParse(p[1], out convId))
                return "ERR|Chat not found";

            string content = p[2];
            if (!IsSealed(content) || content.Length > 8000)
                return "ERR|Bad poll";
            // (CheckKeyVersionAsync checks first that I am a member of the chat.)
            string keyProblem = await CheckKeyVersionAsync(username, convId, content);
            if (keyProblem != null)
                return "ERR|" + keyProblem;

            using (MySqlConnection conn = await Database.OpenAsync())
            {
                List<string> members = await ChatService.GetMembersAsync(conn, convId);
                if (!ChatService.IsMember(members, username))
                    return "ERR|Chat not found";

                long id = await ChatService.InsertMessageAsync(conn, convId, username, content, "poll");
                Console.WriteLine("[" + username + " -> chat " + convId + "] poll");
                await ChatService.BroadcastAsync(members, "POLL|" + convId + "|" + id + "|" + username + "|" + content);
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

            using (MySqlConnection conn = await Database.OpenAsync())
            {
                List<string> members = await ChatService.GetMembersAsync(conn, convId);
                if (!ChatService.IsMember(members, username))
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

                await ChatService.BroadcastAsync(members, "PVOTE|" + convId + "|" + pollId + "|" + username + "|" + choice);
            }
            return "OK";
        }

        // When a chat is opened: the votes of the polls in it (sent after the history lines).
        // ONE query for the votes of all the chat's polls (before: one query per poll = "N+1").
        // Only the votes of the polls that were sent now (pollIds) are kept.
        internal static async Task<List<string>> PollVoteLinesAsync(MySqlConnection conn, int convId, List<long> pollIds)
        {
            List<string> lines = new List<string>();
            if (pollIds.Count == 0)
                return lines;

            using (MySqlCommand cmd = new MySqlCommand(
                "SELECT v.message_id, v.username, v.choice FROM poll_votes v " +
                "JOIN chat_messages m ON m.id = v.message_id " +
                "WHERE m.conversation_id=@c AND m.kind='poll';", conn))
            {
                cmd.Parameters.AddWithValue("@c", convId);
                using (MySqlDataReader r = await cmd.ExecuteReaderAsync())
                {
                    while (await r.ReadAsync())
                    {
                        long pollId = r.GetInt64(0);
                        if (pollIds.Contains(pollId))
                            lines.Add("PVOTE|" + convId + "|" + pollId + "|" + r.GetString(1) + "|" + r.GetInt32(2));
                    }
                }
            }
            return lines;
        }
    }
}
