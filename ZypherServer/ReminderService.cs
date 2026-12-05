using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading.Tasks;
using MySqlConnector;

namespace ZypherServer
{
    // Reminders inside a chat ("remind me / remind everyone about this message at 18:30").
    //
    //   REMIND|chat|dueUnixSeconds|everyone(0/1)|ENC2:...   ->  OK|howManyPeople
    //   sent when it is time:  RMD|chat|id|createdBy|ENC2:...
    //
    // The text is encrypted by the app, so the server knows WHEN to remind, but not WHAT about.
    //
    // The waiting reminders are kept in a priority queue sorted by time (a min-heap):
    // the reminder that is due first is always at the top. Looking at the top is O(1),
    // adding or removing one is O(log n). Once a second, a loop checks if the top one is due.
    //
    // A reminder is marked "delivered" only after it was really sent. If sending fails, it stays
    // in the table and is sent when the person logs in again. If something else goes wrong
    // (for example the database is busy), it goes back into the queue and is tried again later.
    internal static class ReminderService
    {
        private const int ReminderRetrySeconds = 30;

        // Each item is a reminder id, and its priority is the time it is due (UTC).
        private static PriorityQueue<long, DateTime> ReminderQueue = new PriorityQueue<long, DateTime>();

        internal static async Task InitRemindersAsync(MySqlConnection conn)
        {
            // One row per person to remind (a reminder for a whole group = one row per member).
            await Database.RunSqlAsync(conn, @"
                CREATE TABLE IF NOT EXISTS reminders (
                    id BIGINT AUTO_INCREMENT PRIMARY KEY,
                    conversation_id INT NOT NULL,
                    created_by VARCHAR(20) NOT NULL,
                    target VARCHAR(20) NOT NULL,
                    due_at DATETIME NOT NULL,
                    payload TEXT NOT NULL,
                    delivered TINYINT(1) NOT NULL DEFAULT 0,
                    INDEX idx_target (target, delivered)
                );");

            // After a restart, every reminder that wasn't sent yet goes back into the queue.
            using (MySqlCommand sel = new MySqlCommand("SELECT id, due_at FROM reminders WHERE delivered=0;", conn))
            using (MySqlDataReader r = await sel.ExecuteReaderAsync())
            {
                while (await r.ReadAsync())
                {
                    long id = r.GetInt64(0);
                    DateTime due = DateTime.SpecifyKind(r.GetDateTime(1), DateTimeKind.Utc);
                    AddToQueue(id, due);
                }
            }
        }

        // The queue is used by several threads, so every use of it is inside lock.
        private static void AddToQueue(long id, DateTime due)
        {
            lock (ReminderQueue)
            {
                ReminderQueue.Enqueue(id, due);
            }
        }

        // If the reminder at the top is due, takes it out of the queue and returns its id. Otherwise returns -1.
        private static long TakeDueReminder()
        {
            lock (ReminderQueue)
            {
                long id;
                DateTime due;
                if (ReminderQueue.TryPeek(out id, out due) && due <= DateTime.UtcNow)
                {
                    ReminderQueue.Dequeue();
                    return id;
                }
                return -1;
            }
        }

        // REMIND|chat|dueUnixSeconds|everyone|ENC2:...
        internal static async Task<string> AddReminderAsync(string username, string line)
        {
            string[] p = line.Split('|', 5);
            if (p.Length < 5)
                return "ERR|Bad reminder";

            int convId;
            long dueUnix;
            if (!int.TryParse(p[1], out convId) || !long.TryParse(p[2], out dueUnix))
                return "ERR|Bad reminder";

            bool everyone = p[3] == "1";
            string payload = p[4];
            if (!Program.IsSealed(payload) || payload.Length > 4000)
                return "ERR|Bad reminder";
            // (CheckKeyVersionAsync checks first that I am a member of the chat.)
            string keyProblem = await Program.CheckKeyVersionAsync(username, convId, payload);
            if (keyProblem != null)
                return "ERR|" + keyProblem;

            // Allowed: from a minute ago (clocks are never exactly equal) up to one year from now.
            long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long oneYear = 366L * 24 * 3600;
            if (dueUnix < nowUnix - 60 || dueUnix > nowUnix + oneYear)
                return "ERR|Pick a time within the next year";
            DateTime due = DateTimeOffset.FromUnixTimeSeconds(dueUnix).UtcDateTime;

            using (MySqlConnection conn = await Database.OpenAsync())
            {
                List<string> members = await ChatService.GetMembersAsync(conn, convId);
                if (!ChatService.IsMember(members, username))
                    return "ERR|Chat not found";

                List<string> targets;
                if (everyone)
                {
                    targets = members;
                }
                else
                {
                    targets = new List<string>();
                    targets.Add(username);
                }

                foreach (string target in targets)
                {
                    long id;
                    using (MySqlCommand ins = new MySqlCommand(
                        "INSERT INTO reminders (conversation_id, created_by, target, due_at, payload) " +
                        "VALUES (@c,@b,@t,@d,@p); SELECT LAST_INSERT_ID();", conn))
                    {
                        ins.Parameters.AddWithValue("@c", convId);
                        ins.Parameters.AddWithValue("@b", username);
                        ins.Parameters.AddWithValue("@t", target);
                        ins.Parameters.AddWithValue("@d", due);
                        ins.Parameters.AddWithValue("@p", payload);
                        id = Convert.ToInt64(await ins.ExecuteScalarAsync());
                    }
                    AddToQueue(id, due);
                }

                Console.WriteLine("[REMIND] " + username + " set a reminder in chat " + convId +
                                  " for " + targets.Count + " people at " + due.ToString("u"));
                return "OK|" + targets.Count;
            }
        }

        // Runs for the whole life of the server: once a second, sends every reminder that is due.
        internal static async Task RunReminderLoopAsync()
        {
            while (true)
            {
                long id = TakeDueReminder();
                while (id != -1)
                {
                    try
                    {
                        await DeliverReminderAsync(id);
                    }
                    catch (Exception ex)
                    {
                        // Don't lose it: put it back and try again in a little while.
                        Console.WriteLine("[REMIND] " + ex.Message + " - trying reminder " + id + " again in " + ReminderRetrySeconds + " seconds");
                        AddToQueue(id, DateTime.UtcNow.AddSeconds(ReminderRetrySeconds));
                    }
                    id = TakeDueReminder();   // maybe more are due right now
                }

                await Task.Delay(1000);
            }
        }

        // Sends one reminder if its person is online. If not, it waits in the table until they log in.
        private static async Task DeliverReminderAsync(long id)
        {
            using (MySqlConnection conn = await Database.OpenAsync())
            {
                int convId;
                string createdBy, target, payload;
                using (MySqlCommand sel = new MySqlCommand(
                    "SELECT conversation_id, created_by, target, payload FROM reminders WHERE id=@i AND delivered=0;", conn))
                {
                    sel.Parameters.AddWithValue("@i", id);
                    using (MySqlDataReader r = await sel.ExecuteReaderAsync())
                    {
                        if (!await r.ReadAsync())
                            return;
                        convId = r.GetInt32(0);
                        createdBy = r.GetString(1);
                        target = r.GetString(2);
                        payload = r.GetString(3);
                    }
                }

                // Offline, or the sending failed: it stays "not delivered" in the table,
                // and is sent when they log in (DeliverMissedRemindersAsync).
                bool sent = await TrySendToUserAsync(target, "RMD|" + convId + "|" + id + "|" + createdBy + "|" + payload);
                if (sent)
                    await MarkReminderDeliveredAsync(conn, id);
            }
        }

        // Right after a login: every reminder that became due while this person was offline.
        internal static async Task DeliverMissedRemindersAsync(string username)
        {
            try
            {
                using (MySqlConnection conn = await Database.OpenAsync())
                {
                    // First read the lines and the ids, then send them (one reader at a time per connection).
                    List<long> ids = new List<long>();
                    List<string> lines = new List<string>();
                    using (MySqlCommand sel = new MySqlCommand(
                        "SELECT id, conversation_id, created_by, payload FROM reminders " +
                        "WHERE target=@u AND delivered=0 AND due_at<=@now ORDER BY due_at;", conn))
                    {
                        sel.Parameters.AddWithValue("@u", username);
                        sel.Parameters.AddWithValue("@now", DateTime.UtcNow);
                        using (MySqlDataReader r = await sel.ExecuteReaderAsync())
                        {
                            while (await r.ReadAsync())
                            {
                                long id = r.GetInt64(0);
                                ids.Add(id);
                                lines.Add("RMD|" + r.GetInt32(1) + "|" + id + "|" + r.GetString(2) + "|" + r.GetString(3));
                            }
                        }
                    }

                    for (int i = 0; i < ids.Count; i++)
                    {
                        bool sent = await TrySendToUserAsync(username, lines[i]);
                        if (!sent)
                            break;   // the connection has a problem: the rest wait for the next login
                        await MarkReminderDeliveredAsync(conn, ids[i]);
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[REMIND] " + ex.Message);
            }
        }

        // Like Program.NotifyAsync, but tells us if the message was really sent:
        // false if the person is offline or sending to their app failed.
        private static async Task<bool> TrySendToUserAsync(string username, string message)
        {
            ClientSession client = Program.GetClient(username);
            if (client == null)
                return false;
            try
            {
                await client.SendAsync(message);
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine("[REMIND] Could not send to " + username + ": " + ex.Message);
                return false;
            }
        }

        private static async Task MarkReminderDeliveredAsync(MySqlConnection conn, long id)
        {
            using (MySqlCommand upd = new MySqlCommand("UPDATE reminders SET delivered=1 WHERE id=@i;", conn))
            {
                upd.Parameters.AddWithValue("@i", id);
                await upd.ExecuteNonQueryAsync();
            }
        }
    }
}
