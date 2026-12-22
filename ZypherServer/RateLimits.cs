using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using MySqlConnector;

namespace ZypherServer
{
    // Limits on how often the account commands may be used.
    // They stop "brute force" (guessing a password or a code again and again)
    // and stop someone from flooding a person's inbox with code emails.
    //
    //   LOGIN             5 wrong passwords for one username FROM ONE IP in 10 minutes -> that username is
    //                     locked for that IP only (so an attacker can't lock a real user out of their own phone)
    //                     30 wrong passwords for one username from ALL IPs in 10 minutes -> that username is
    //                     locked (stops guessing from many computers; needs many IPs to abuse)
    //                     20 wrong logins from one IP address in 10 minutes -> that IP is locked
    //   RESUME, GOOGLE,   10 a minute from one IP address, all of them together (every one of them
    //   GOOGLEID, LOGOUT  opens the database, and GOOGLE also asks Google's server)
    //   VERIFY / RESET    every code allows only 5 wrong guesses (CheckCodeAsync),
    //                     and 20 wrong codes from one IP address in 10 minutes -> that IP is locked
    //   REGISTER / FORGOT 1 email per minute and 5 per hour to the same address/user,
    //   / RESEND          10 emails per hour from one IP address
    //   REGISTER          20 failed sign-ups from one IP address in 10 minutes -> that IP is locked
    //                     (the answer is the same for every reason, but a refused sign-up still hints
    //                     that a name or email is in use, so without this limit someone could test thousands)
    //
    //
    // After login (CheckCommandLimitsAsync):
    //   every command         at most CommandsPerSecond per user (normal use sends only a few a second)
    //   expensive commands    a limit per minute: GIFS (uses our GIPHY quota), REMIND, SESSION,
    //                         photos (saved to disk), new chats and polls
    //
    // "Locked" means: the command is refused until the old tries are more than the time window ago.
    // The counters are kept in memory (fast), and the tries of the account commands are ALSO saved in the
    // table rate_attempts. When the server starts, the last hour is loaded back, so restarting the server
    // does not unlock a username that is being attacked. (The per-second and per-minute command limits
    // after login stay only in memory: they are about seconds, not worth saving.)
    internal partial class Program
    {
        private const int LoginTriesPerUser = 5;          // for one username from one IP
        private const int LoginTriesPerUserAllIps = 30;   // for one username from all IPs together
        private const int PreLoginPerIpPerMinute = 10;    // RESUME, GOOGLE, GOOGLEID
        private const int LoginTriesPerIp = 20;
        private const int CodeTriesPerIp = 20;
        private const int RegisterTriesPerIp = 20;
        private const int TryMinutes = 10;

        private const int EmailsPerAddressPerHour = 5;
        private const int EmailsPerIpPerHour = 10;

        private const int CommandsPerSecond = 20;

        // A 1-second window of commands for one user: when it started and how many came in it.
        private class CommandWindow
        {
            public DateTime Start;
            public int Count;
        }

        // username -> its current window. Every use is inside lock (CommandWindows).
        private static Dictionary<string, CommandWindow> CommandWindows =
            new Dictionary<string, CommandWindow>(StringComparer.OrdinalIgnoreCase);

        // For every key (for example "login-user:adam" or "mail-ip:10.0.0.5"): the times of the tries.
        // Many apps are handled at the same time, so every use of it is inside lock (Attempts).
        private static Dictionary<string, List<DateTime>> Attempts = new Dictionary<string, List<DateTime>>();

        // How many tries this key had in the last few minutes. Older tries are thrown away.
        private static int CountRecent(string key, int minutes)
        {
            DateTime since = DateTime.UtcNow.AddMinutes(-minutes);
            lock (Attempts)
            {
                if (!Attempts.ContainsKey(key))
                    return 0;

                List<DateTime> times = Attempts[key];
                int count = 0;
                foreach (DateTime t in times)
                {
                    if (t >= since)
                        count++;
                }
                return count;
            }
        }

        // Remembers one more try for this key.
        private static void AddAttempt(string key)
        {
            lock (Attempts)
            {
                if (!Attempts.ContainsKey(key))
                    Attempts[key] = new List<DateTime>();

                List<DateTime> times = Attempts[key];
                times.Add(DateTime.UtcNow);

                // Keep only the last hour of this key (the longest window we use).
                DateTime hourAgo = DateTime.UtcNow.AddHours(-1);
                while (times.Count > 0 && times[0] < hourAgo)
                    times.RemoveAt(0);

                // Every so often, forget keys that had no tries in the last hour, so memory doesn't keep growing.
                if (Attempts.Count > 10000)
                    RemoveOldKeys(hourAgo);
            }
        }

        // Called inside lock (Attempts).
        private static void RemoveOldKeys(DateTime hourAgo)
        {
            List<string> old = new List<string>();
            foreach (KeyValuePair<string, List<DateTime>> pair in Attempts)
            {
                List<DateTime> times = pair.Value;
                if (times.Count == 0 || times[times.Count - 1] < hourAgo)
                    old.Add(pair.Key);
            }
            foreach (string key in old)
                Attempts.Remove(key);
        }

        // Forgets the tries of a key (after a successful login).
        private static void ClearAttempts(string key)
        {
            lock (Attempts)
            {
                Attempts.Remove(key);
            }
        }

        // =================== SAVED TRIES (survive a restart) ===================

        // Creates the table, throws away tries older than an hour, and loads the rest into memory.
        private static async Task InitRateLimitsAsync(MySqlConnection conn)
        {
            await Database.RunSqlAsync(conn, @"CREATE TABLE IF NOT EXISTS rate_attempts (
                id BIGINT AUTO_INCREMENT PRIMARY KEY,
                attempt_key VARCHAR(200) NOT NULL,
                tried_at DATETIME NOT NULL,
                INDEX (attempt_key)
            );");
            await Database.RunSqlAsync(conn, "DELETE FROM rate_attempts WHERE tried_at < UTC_TIMESTAMP() - INTERVAL 1 HOUR;");

            int loaded = 0;
            using (MySqlCommand cmd = new MySqlCommand("SELECT attempt_key, tried_at FROM rate_attempts ORDER BY id;", conn))
            using (MySqlDataReader r = await cmd.ExecuteReaderAsync())
            {
                lock (Attempts)
                {
                    while (r.Read())
                    {
                        string key = r.GetString(0);
                        DateTime at = DateTime.SpecifyKind(r.GetDateTime(1), DateTimeKind.Utc);
                        if (!Attempts.ContainsKey(key))
                            Attempts[key] = new List<DateTime>();
                        Attempts[key].Add(at);
                        loaded++;
                    }
                }
            }
            if (loaded > 0)
                Console.WriteLine("[LIMIT] Loaded " + loaded + " recent tries from the database");
        }

        // Runs in the background all the time: every 10 minutes deletes saved tries older than an hour
        // (no limit looks further back), so the table doesn't keep growing while the server runs.
        internal static async Task RunRateCleanupAsync()
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromMinutes(10));
                try
                {
                    using (MySqlConnection conn = await Database.OpenAsync())
                    {
                        await Database.RunSqlAsync(conn, "DELETE FROM rate_attempts WHERE tried_at < UTC_TIMESTAMP() - INTERVAL 1 HOUR;");
                    }
                    lock (Attempts)
                    {
                        RemoveOldKeys(DateTime.UtcNow.AddHours(-1));
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[LIMIT] Cleanup failed: " + ex.Message);
                }
            }
        }

        // Counts a try in memory AND saves it in the table.
        private static async Task AddSavedAttemptAsync(string key)
        {
            AddAttempt(key);
            try
            {
                using (MySqlConnection conn = await Database.OpenAsync())
                using (MySqlCommand cmd = new MySqlCommand("INSERT INTO rate_attempts (attempt_key, tried_at) VALUES (@k, UTC_TIMESTAMP());", conn))
                {
                    cmd.Parameters.AddWithValue("@k", key);
                    await cmd.ExecuteNonQueryAsync();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[LIMIT] Could not save a try: " + ex.Message);   // the memory counter still works
            }
        }

        // Forgets the tries of a key in memory AND in the table.
        private static async Task ClearSavedAttemptsAsync(string key)
        {
            ClearAttempts(key);
            try
            {
                using (MySqlConnection conn = await Database.OpenAsync())
                using (MySqlCommand cmd = new MySqlCommand("DELETE FROM rate_attempts WHERE attempt_key=@k;", conn))
                {
                    cmd.Parameters.AddWithValue("@k", key);
                    await cmd.ExecuteNonQueryAsync();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[LIMIT] Could not clear tries: " + ex.Message);
            }
        }

        // =================== AFTER LOGIN ===================

        // Counts one more command for this user. False if they sent more than CommandsPerSecond in this second.
        private static bool AllowCommand(string username)
        {
            DateTime now = DateTime.UtcNow;
            lock (CommandWindows)
            {
                CommandWindow window;
                if (CommandWindows.ContainsKey(username))
                {
                    window = CommandWindows[username];
                }
                else
                {
                    window = new CommandWindow();
                    window.Start = now;
                    CommandWindows[username] = window;
                }

                // A new second started: count from zero again.
                if ((now - window.Start).TotalSeconds >= 1)
                {
                    window.Start = now;
                    window.Count = 0;
                }

                window.Count++;

                // Users who logged out stay in the dictionary. Every so often, remove the windows
                // that weren't used in the last minute, so it doesn't keep growing.
                if (CommandWindows.Count > 1000)
                    RemoveOldWindows(now);

                return window.Count <= CommandsPerSecond;
            }
        }

        // Called inside lock (CommandWindows).
        private static void RemoveOldWindows(DateTime now)
        {
            List<string> old = new List<string>();
            foreach (KeyValuePair<string, CommandWindow> pair in CommandWindows)
            {
                if ((now - pair.Value.Start).TotalMinutes > 1)
                    old.Add(pair.Key);
            }
            foreach (string name in old)
                CommandWindows.Remove(name);
        }

        // How many times a minute a command may be used (0 = no extra limit).
        private static int PerMinuteLimit(string command)
        {
            switch (command)
            {
                case "GIFS": return 20;          // every search calls GIPHY, and our key has a quota
                case "REMIND": return 10;
                case "SESSION": return 5;
                case "IMG": return 20;           // photos are saved to the disk
                case "IMGONCE": return 20;
                case "GETIMG": return 300;       // photos of the history, one by one (each is read from the disk)
                case "SETAVATAR": return 10;
                case "SETGROUPAVATAR": return 10;
                case "DM": return 20;            // new chats
                case "GROUP": return 20;
                case "POLL": return 20;
                default: return 0;
            }
        }

        // Commands that get no answer from the server (the app doesn't wait for one).
        private static bool IsOneWayCommand(string command)
        {
            return command == "MSG" || command == "GIF" || command == "IMG" || command == "IMGONCE"
                || command == "TYPING" || command == "READ";
        }

        // Checks the limits for one command after login. True = go on and run it.
        // False = refused: commands that expect an answer get "ERR|...", one-way commands are just
        // dropped (an answer nobody waits for would be taken as the answer to the app's next request).
        private static async Task<bool> CheckCommandLimitsAsync(ClientSession client, string line)
        {
            string username = client.Username;
            string command = line;
            int bar = line.IndexOf('|');
            if (bar >= 0)
                command = line.Substring(0, bar);
            command = command.ToUpperInvariant();

            string refused = null;
            if (!AllowCommand(username))
            {
                refused = "Too many commands";
            }
            else
            {
                int limit = PerMinuteLimit(command);
                if (limit > 0)
                {
                    string key = "cmd-" + command + ":" + username.ToLowerInvariant();
                    if (CountRecent(key, 1) >= limit)
                        refused = "Too many " + command + " requests";
                    else
                        AddAttempt(key);
                }
            }

            if (refused == null)
                return true;

            Console.WriteLine("[LIMIT] " + username + ": " + refused);
            if (!IsOneWayCommand(command))
            {
                await client.SendAsync("ERR|" + refused + ". Please wait a moment and try again");
            }
            else if (command == "MSG" || command == "GIF" || command == "IMG" || command == "IMGONCE")
            {
                // A message the user will look for: tell them it was not sent (SENDERR is a chat line, safe to send).
                string[] p = line.Split('|', 3);
                int convId;
                if (p.Length >= 2 && int.TryParse(p[1], out convId))
                    await ChatService.SendFailedAsync(username, convId, "Too many messages too fast. Please wait a moment");
            }
            return false;
        }

        // Every account command goes through here: first check the limits, then run the command
        // (RunAuthCommandAsync in Program.cs), then count the try.
        private static async Task<AuthResult> HandleAuthAsync(string[] p, string ip)
        {
            string cmd = p[0].ToUpperInvariant();
            string userIpKey = "login-user:" + Arg(p, 1).ToLowerInvariant() + "@" + ip;   // this username from this IP
            string userKey = "login-user-all:" + Arg(p, 1).ToLowerInvariant();          // this username from anywhere
            string loginIpKey = "login-ip:" + ip;
            string codeIpKey = "code-ip:" + ip;
            string mailIpKey = "mail-ip:" + ip;
            string registerIpKey = "register-ip:" + ip;

            // REGISTER|username|email|hash -> the email is the address; FORGOT|usernameOrEmail and
            // RESEND|username -> what was typed.
            string mailKey = "mail-to:" + Arg(p, 1).ToLowerInvariant();
            if (cmd == "REGISTER")
                mailKey = "mail-to:" + Arg(p, 2).ToLowerInvariant();

            // 1. Is it allowed right now?
            if (cmd == "LOGIN")
            {
                if (CountRecent(userIpKey, TryMinutes) >= LoginTriesPerUser ||
                    CountRecent(userKey, TryMinutes) >= LoginTriesPerUserAllIps ||
                    CountRecent(loginIpKey, TryMinutes) >= LoginTriesPerIp)
                {
                    Console.WriteLine("[LIMIT] Login blocked for " + Arg(p, 1) + " from " + ip);
                    return new AuthResult("ERR|Too many wrong tries. Wait " + TryMinutes + " minutes and try again", null);
                }
            }
            else if (cmd == "RESUME" || cmd == "GOOGLE" || cmd == "GOOGLEID" || cmd == "LOGOUT")
            {
                // Counted every time (not only when it fails): each one costs the server work.
                string preLoginKey = "prelogin-ip:" + ip;
                if (CountRecent(preLoginKey, 1) >= PreLoginPerIpPerMinute)
                {
                    Console.WriteLine("[LIMIT] " + cmd + " blocked from " + ip);
                    return new AuthResult("ERR|Too many tries. Wait a minute and try again", null);
                }
                AddAttempt(preLoginKey);
            }
            else if (cmd == "VERIFY" || cmd == "RESET")
            {
                if (CountRecent(codeIpKey, TryMinutes) >= CodeTriesPerIp)
                {
                    Console.WriteLine("[LIMIT] Code checks blocked from " + ip);
                    return new AuthResult("ERR|Too many wrong codes. Wait " + TryMinutes + " minutes and try again", null);
                }
            }
            else if (cmd == "REGISTER" || cmd == "FORGOT" || cmd == "RESEND")
            {
                if (cmd == "REGISTER" && CountRecent(registerIpKey, TryMinutes) >= RegisterTriesPerIp)
                {
                    Console.WriteLine("[LIMIT] Sign-ups blocked from " + ip);
                    return new AuthResult("ERR|Too many tries. Wait " + TryMinutes + " minutes and try again", null);
                }
                if (CountRecent(mailKey, 1) >= 1)
                    return new AuthResult("ERR|Please wait a minute before asking for another code", null);
                if (CountRecent(mailKey, 60) >= EmailsPerAddressPerHour || CountRecent(mailIpKey, 60) >= EmailsPerIpPerHour)
                {
                    Console.WriteLine("[LIMIT] Emails blocked for " + mailKey + " from " + ip);
                    return new AuthResult("ERR|Too many codes were sent. Try again in an hour", null);
                }
            }

            // 2. Run the command.
            AuthResult result = await RunAuthCommandAsync(p);
            bool failed = result.Reply.StartsWith("ERR|");

            // 3. Count it.
            if (cmd == "LOGIN")
            {
                if (failed)
                {
                    await AddSavedAttemptAsync(userIpKey);
                    await AddSavedAttemptAsync(userKey);
                    await AddSavedAttemptAsync(loginIpKey);
                }
                else
                {
                    await ClearSavedAttemptsAsync(userIpKey);   // the right password: start counting from zero again
                }
            }
            else if (cmd == "VERIFY" || cmd == "RESET")
            {
                if (failed)
                    await AddSavedAttemptAsync(codeIpKey);
            }
            else if (cmd == "REGISTER" || cmd == "FORGOT" || cmd == "RESEND")
            {
                if (result.Reply == "CODE_SENT")
                {
                    await AddSavedAttemptAsync(mailKey);
                    await AddSavedAttemptAsync(mailIpKey);
                }
                else if (cmd == "REGISTER")
                {
                    await AddSavedAttemptAsync(registerIpKey);
                }
            }

            return result;
        }
    }
}
