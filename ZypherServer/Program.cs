using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using MySqlConnector;

namespace ZypherServer
{
    // The answer to an account command (LOGIN, GOOGLE, RESUME...):
    // the line to send back, and who is logged in now (null = nobody).
    internal class AuthResult
    {
        public string Reply { get; }
        public string LoggedInUser { get; }

        public AuthResult(string reply, string loggedInUser)
        {
            Reply = reply;
            LoggedInUser = loggedInUser;
        }
    }

    internal partial class Program
    {
        // ======================= SETTINGS =======================

        // Port the chat server listens on. The apps must connect to this same port.
        private const int Port = 5000;

        // Email settings, used to send verification codes (Gmail, with an "App password").
        // If SmtpUser is empty, the codes are printed in this console instead (good for testing).
        private const string SmtpHost = "smtp.gmail.com";
        private const int SmtpPort = 587;

        // The real passwords and keys are in secrets.txt (it is not uploaded to GitHub).
        private static Dictionary<string, string> SecretValues = LoadSecrets();
        private static string SecretsFolder;   // the folder where secrets.txt was found (null = not found)

        private static string SmtpUser = Secret("SmtpUser");          // "yourname@gmail.com"
        private static string SmtpPass = Secret("SmtpPass");          // the Gmail app password
        private static string FromAddress = Secret("FromAddress");    // the sender people see (empty = SmtpUser)
        private static string GiphyApiKey = Secret("GiphyApiKey");    // empty = GIF search is off

        // Database login, from secrets.txt (DbUser, DbPassword) - never written in the code.
        // Use a MySQL user that can only reach the zypher database (see secrets.example.txt).
        // If they are missing, the XAMPP default is used (root, empty password) with a warning.
        private static string DbUser = SecretOrDefault("DbUser", "root");
        private static string DbPassword = Secret("DbPassword");
        private static string ServerConnectionString = BuildConnectionString(false);   // no database chosen (to create it)
        private static string ConnectionString = BuildConnectionString(true);          // the zypher database

        private const int CodeMinutes = 10;      // how long a code stays valid
        private const int MaxCodeTries = 5;      // wrong guesses allowed per code
        private const int HistoryCount = 50;     // messages loaded when a chat is opened

        // Where photos are saved, and the biggest sizes allowed.
        private static string ImageFolder = Path.Combine(AppContext.BaseDirectory, "images");
        private static string AvatarFolder = Path.Combine(AppContext.BaseDirectory, "avatars");
        private const int MaxImageBytes = 3000000;
        private const int MaxAvatarBytes = 300000;

        // Rules for what the apps send.
        private static Regex UsernameRegex = new Regex(@"^[A-Za-z0-9_]{3,20}$");
        private static Regex EmailRegex = new Regex(@"^[^@\s|]+@[^@\s|]+\.[^@\s|]+$");
        private static Regex HashRegex = new Regex(@"^[A-Fa-f0-9]{64}$");       // SHA-256 in hex
        private static Regex GroupNameRegex = new Regex(@"^[^|\t\r\n]{1,30}$");

        // ========================================================

        // Reads secrets.txt (lines like  name=value ). It is looked for next to the program and in the folders above it.
        private static Dictionary<string, string> LoadSecrets()
        {
            Dictionary<string, string> values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string folder = AppContext.BaseDirectory;

            for (int i = 0; i < 6 && folder != null; i++)
            {
                string path = Path.Combine(folder, "secrets.txt");
                if (File.Exists(path))
                {
                    string[] lines = File.ReadAllLines(path);
                    foreach (string raw in lines)
                    {
                        string line = raw.Trim();
                        if (line.Length == 0 || line.StartsWith("#"))
                            continue;

                        int equals = line.IndexOf('=');
                        if (equals <= 0)
                            continue;

                        string name = line.Substring(0, equals).Trim();
                        string value = line.Substring(equals + 1).Trim();
                        values[name] = value;
                    }
                    Console.WriteLine("[SERVER] Loaded secrets.txt");
                    SecretsFolder = folder;
                    return values;
                }
                folder = Path.GetDirectoryName(folder);
            }

            Console.WriteLine("[SERVER] secrets.txt not found: email and GIFs will be off.");
            return values;
        }

        private static string Secret(string name)
        {
            if (SecretValues.ContainsKey(name))
                return SecretValues[name];
            return "";
        }

        // Like Secret, but gives back defaultValue when the line is missing or empty.
        private static string SecretOrDefault(string name, string defaultValue)
        {
            string value = Secret(name);
            if (value == "")
                return defaultValue;
            return value;
        }

        // Builds the MySQL connection text. MySqlConnectionStringBuilder takes care of special
        // characters (a password with ';' in it would break a string we glued together ourselves).
        private static string BuildConnectionString(bool withDatabase)
        {
            MySqlConnectionStringBuilder builder = new MySqlConnectionStringBuilder();
            builder.Server = "localhost";
            builder.Port = 3306;
            builder.UserID = DbUser;
            builder.Password = DbPassword;
            // While a transaction is open on a connection, every command on that connection belongs to it
            // (so helper methods like CreateCodeAsync don't need the transaction passed to them).
            builder.IgnoreCommandTransaction = true;
            if (withDatabase)
                builder.Database = "zypher";
            return builder.ConnectionString;
        }

        // ======================= START =======================

        private static async Task Main(string[] args)
        {
            Console.WriteLine("[SERVER] Zypher server");
            await InitDatabaseAsync();
            LoadCertificate();                          // the TLS certificate (Net.cs)

            // These run in the background for as long as the server runs (they are not awaited).
            Task sweeper = RunExpirySweeperAsync();     // removes disappearing messages (Features.cs)
            Task reminders = RunReminderLoopAsync();    // sends reminders on time (Reminders.cs)
            Task check = CheckServicesAsync();          // checks that Gmail, GIPHY and Google answer (WebRequests.cs)

            Socket listener = CreateListener(Port);
            Console.WriteLine("[SERVER] Zypher server started on port " + Port + ". Waiting for connections...");

            while (true)
            {
                // Accept waits for the next app and gives back a new socket just for that app.
                Socket client;
                try
                {
                    client = await listener.AcceptAsync();
                }
                catch (Exception ex)
                {
                    // One bad connection attempt must not stop the whole server: wait a moment and go on.
                    Console.WriteLine("[SERVER] Accept failed: " + ex.Message);
                    await Task.Delay(500);
                    continue;
                }

                PrepareSocket(client);                        // send timeout + keep-alive (Net.cs)
                Task handler = HandleClientAsync(client);   // each app is handled in the background
            }
        }

        // =================== DATABASE SETUP ===================

        private static async Task InitDatabaseAsync()
        {
            if (DbUser == "root")
                Console.WriteLine("[DB] Warning: connecting as root. Put DbUser and DbPassword (a user only for zypher) in secrets.txt.");
            else
                Console.WriteLine("[DB] Connecting as " + DbUser);

            try
            {
                // Create the database itself if it doesn't exist yet.
                using (MySqlConnection serverConn = new MySqlConnection(ServerConnectionString))
                {
                    await serverConn.OpenAsync();
                    await RunSqlAsync(serverConn, "CREATE DATABASE IF NOT EXISTS zypher CHARACTER SET utf8mb4;");
                }

                using (MySqlConnection conn = await OpenAsync())
                {
                    await RunSqlAsync(conn, @"
                        CREATE TABLE IF NOT EXISTS accounts (
                            id INT AUTO_INCREMENT PRIMARY KEY,
                            username VARCHAR(20) NOT NULL UNIQUE,
                            email VARCHAR(190) NOT NULL UNIQUE,
                            password_hash VARCHAR(64) NOT NULL,
                            salt VARCHAR(32) NOT NULL,
                            verified TINYINT(1) NOT NULL DEFAULT 0,
                            created_at DATETIME NOT NULL,
                            last_login DATETIME NULL
                        );
                        CREATE TABLE IF NOT EXISTS verification_codes (
                            id INT AUTO_INCREMENT PRIMARY KEY,
                            account_id INT NOT NULL,
                            purpose VARCHAR(16) NOT NULL,
                            code_hash VARCHAR(64) NOT NULL,
                            expires_at DATETIME NOT NULL,
                            attempts INT NOT NULL DEFAULT 0
                        );
                        CREATE TABLE IF NOT EXISTS conversations (
                            id INT AUTO_INCREMENT PRIMARY KEY,
                            type VARCHAR(8) NOT NULL,
                            name VARCHAR(60) NULL,
                            dm_key VARCHAR(45) NULL UNIQUE,
                            created_by VARCHAR(20) NOT NULL,
                            created_at DATETIME NOT NULL
                        );
                        CREATE TABLE IF NOT EXISTS conversation_members (
                            conversation_id INT NOT NULL,
                            username VARCHAR(20) NOT NULL,
                            PRIMARY KEY (conversation_id, username)
                        );
                        CREATE TABLE IF NOT EXISTS profiles (
                            username VARCHAR(20) NOT NULL PRIMARY KEY,
                            display_name VARCHAR(30) NOT NULL DEFAULT '',
                            bio VARCHAR(150) NOT NULL DEFAULT '',
                            avatar_file VARCHAR(64) NULL,
                            updated_at DATETIME NOT NULL
                        );
                        CREATE TABLE IF NOT EXISTS chat_messages (
                            id BIGINT AUTO_INCREMENT PRIMARY KEY,
                            conversation_id INT NOT NULL,
                            sender VARCHAR(20) NOT NULL,
                            content TEXT NOT NULL,
                            sent_at DATETIME NOT NULL,
                            INDEX idx_conv (conversation_id, id)
                        );");

                    // Emoji need utf8mb4. Make sure the chat tables use it (safe to run every time).
                    string[] tables = { "chat_messages", "conversations", "profiles" };
                    foreach (string table in tables)
                    {
                        await RunSqlAsync(conn, "ALTER TABLE " + table + " CONVERT TO CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;");
                    }

                    // Each message has a kind: text, image, gif, once or poll.
                    await AddColumnIfMissingAsync(conn, "chat_messages", "kind", "VARCHAR(8) NOT NULL DEFAULT 'text'");

                    // The tables of the other files.
                    await InitExtrasAsync(conn);
                    await InitKeysAsync(conn);
                    await InitGoogleAsync(conn);
                    await InitRemindersAsync(conn);
                    await InitPollsAsync(conn);
                    await InitSessionsAsync(conn);
                }

                Directory.CreateDirectory(ImageFolder);
                Directory.CreateDirectory(AvatarFolder);
                Console.WriteLine("[SERVER] Connected to MySQL on port 3306.");

                if (GiphyApiKey == "")
                    Console.WriteLine("[SERVER] GIPHY key not set: GIF search is turned off.");
                if (SmtpUser == "")
                    Console.WriteLine("[SERVER] Email not configured: verification codes will be printed here.");
            }
            catch (Exception ex)
            {
                Console.WriteLine("[SERVER] Could not connect to MySQL: " + ex.Message);
                Console.WriteLine("[SERVER] Sign up / login will not work until this is fixed.");
            }
        }

        // Opens a new connection to the zypher database. The caller closes it (using).
        private static async Task<MySqlConnection> OpenAsync()
        {
            MySqlConnection conn = new MySqlConnection(ConnectionString);
            await conn.OpenAsync();
            return conn;
        }

        // Runs an SQL command that returns nothing (CREATE, ALTER...).
        private static async Task RunSqlAsync(MySqlConnection conn, string sql)
        {
            using (MySqlCommand cmd = new MySqlCommand(sql, conn))
            {
                await cmd.ExecuteNonQueryAsync();
            }
        }

        // Adds a column to a table that was created by an older version of the server.
        // ("ADD COLUMN IF NOT EXISTS" works only in MariaDB, not in MySQL, so we first ask the database
        // itself - in information_schema - whether the column is already there. This works in both.)
        private static async Task AddColumnIfMissingAsync(MySqlConnection conn, string table, string column, string definition)
        {
            using (MySqlCommand check = new MySqlCommand(
                "SELECT COUNT(*) FROM information_schema.COLUMNS " +
                "WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @t AND COLUMN_NAME = @c;", conn))
            {
                check.Parameters.AddWithValue("@t", table);
                check.Parameters.AddWithValue("@c", column);
                int found = Convert.ToInt32(await check.ExecuteScalarAsync());
                if (found > 0)
                    return;   // already there
            }

            // The names come only from our own code (never from an app), so building the SQL is safe here.
            await RunSqlAsync(conn, "ALTER TABLE " + table + " ADD COLUMN " + column + " " + definition + ";");
            Console.WriteLine("[DB] Added the column " + table + "." + column);
        }

        // A value read from the database as text, or null if it is empty (NULL).
        private static string AsText(object value)
        {
            if (value == null || value == DBNull.Value)
                return null;
            return value.ToString();
        }

        // A C# null must be written to the database as DBNull.Value.
        private static object ToDb(string value)
        {
            if (value == null)
                return DBNull.Value;
            return value;
        }

        // Usernames are compared without caring about capital letters ("Adam" = "adam").
        private static bool SameName(string a, string b)
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        // =================== PASSWORDS & CODES ===================

        // The app sends a SHA-256 of the password. We hash it AGAIN with a random salt (PBKDF2) before storing it.
        private static void HashPassword(string clientHash, out string hash, out string salt)
        {
            byte[] saltBytes = RandomNumberGenerator.GetBytes(16);
            byte[] hashBytes = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(clientHash.ToLowerInvariant()),
                saltBytes, 100000, HashAlgorithmName.SHA256, 32);
            hash = Convert.ToBase64String(hashBytes);
            salt = Convert.ToBase64String(saltBytes);
        }

        private static bool PasswordMatches(string clientHash, string storedHash, string storedSalt)
        {
            byte[] salt = Convert.FromBase64String(storedSalt);
            byte[] expected = Convert.FromBase64String(storedHash);
            byte[] actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(clientHash.ToLowerInvariant()),
                salt, 100000, HashAlgorithmName.SHA256, 32);
            // FixedTimeEquals takes the same time whether the first byte is wrong or the last one.
            return CryptographicOperations.FixedTimeEquals(expected, actual);
        }

        private static string Sha256Hex(string text)
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
            return Convert.ToHexString(hash);
        }

        // Creates a 6-digit code for the account, stores its hash, and returns the code.
        private static async Task<string> CreateCodeAsync(MySqlConnection conn, int accountId, string purpose)
        {
            string code = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();

            using (MySqlCommand del = new MySqlCommand(
                "DELETE FROM verification_codes WHERE account_id=@a AND purpose=@p;", conn))
            {
                del.Parameters.AddWithValue("@a", accountId);
                del.Parameters.AddWithValue("@p", purpose);
                await del.ExecuteNonQueryAsync();
            }

            using (MySqlCommand ins = new MySqlCommand(
                "INSERT INTO verification_codes (account_id, purpose, code_hash, expires_at) VALUES (@a,@p,@h,@e);", conn))
            {
                ins.Parameters.AddWithValue("@a", accountId);
                ins.Parameters.AddWithValue("@p", purpose);
                ins.Parameters.AddWithValue("@h", Sha256Hex(code));
                ins.Parameters.AddWithValue("@e", DateTime.UtcNow.AddMinutes(CodeMinutes));
                await ins.ExecuteNonQueryAsync();
            }
            return code;
        }

        // True (and the code is used up) if the code is right, not expired, and not over the try limit.
        private static async Task<bool> CheckCodeAsync(MySqlConnection conn, int accountId, string purpose, string code)
        {
            int codeId;
            string codeHash;
            DateTime expires;
            int attempts;

            using (MySqlCommand sel = new MySqlCommand(
                "SELECT id, code_hash, expires_at, attempts FROM verification_codes WHERE account_id=@a AND purpose=@p;", conn))
            {
                sel.Parameters.AddWithValue("@a", accountId);
                sel.Parameters.AddWithValue("@p", purpose);
                using (MySqlDataReader r = await sel.ExecuteReaderAsync())
                {
                    if (!await r.ReadAsync())
                        return false;
                    codeId = r.GetInt32(0);
                    codeHash = r.GetString(1);
                    expires = r.GetDateTime(2);
                    attempts = r.GetInt32(3);
                }
            }

            if (DateTime.UtcNow > expires || attempts >= MaxCodeTries)
            {
                await DeleteCodeAsync(conn, codeId);
                return false;
            }

            if (codeHash == Sha256Hex(code))
            {
                await DeleteCodeAsync(conn, codeId);
                return true;
            }

            // Wrong code: count the try.
            using (MySqlCommand upd = new MySqlCommand("UPDATE verification_codes SET attempts = attempts + 1 WHERE id=@i;", conn))
            {
                upd.Parameters.AddWithValue("@i", codeId);
                await upd.ExecuteNonQueryAsync();
            }
            return false;
        }

        private static async Task DeleteCodeAsync(MySqlConnection conn, int codeId)
        {
            using (MySqlCommand del = new MySqlCommand("DELETE FROM verification_codes WHERE id=@i;", conn))
            {
                del.Parameters.AddWithValue("@i", codeId);
                await del.ExecuteNonQueryAsync();
            }
        }

        // Sends the code by email (any CodeEmail: a SignUpEmail or a PasswordResetEmail, see Mailer.cs).
        // If email isn't set up, the code is printed in the console instead.
        private static async Task<bool> SendCodeAsync(CodeEmail mail)
        {
            if (SmtpUser == "")
            {
                Console.WriteLine("[DEV] " + mail.Purpose + " code for " + mail.To + ": " + mail.Code);
                return true;
            }

            try
            {
                await SmtpSendAsync(mail.To, mail.Subject, mail.BuildText());
                Console.WriteLine("[MAIL] Sent " + mail.ToString() + ".");
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine("[MAIL] Failed to send " + mail.ToString() + ": " + ex.Message);
                return false;
            }
        }

        // Removes spaces and invisible characters (copying a password from a web page often brings them along).
        private static string CleanPassword(string raw)
        {
            StringBuilder clean = new StringBuilder();
            foreach (char c in raw)
            {
                bool invisible = char.IsWhiteSpace(c) || char.IsControl(c) || c == '‎' || c == '‏' || c == ' ';
                if (!invisible)
                    clean.Append(c);
            }
            return clean.ToString();
        }

        // =================== ACCOUNTS ===================
        // These are the only commands allowed before logging in.

        // (Before this runs, HandleAuthAsync in RateLimits.cs checks that the app isn't trying too often.)
        private static async Task<AuthResult> RunAuthCommandAsync(string[] p)
        {
            string cmd = p[0].ToUpperInvariant();
            try
            {
                switch (cmd)
                {
                    case "REGISTER":
                        return new AuthResult(await RegisterAsync(Arg(p, 1), Arg(p, 2).ToLowerInvariant(), Arg(p, 3)), null);
                    case "VERIFY":
                        return new AuthResult(await VerifyAsync(Arg(p, 1), Arg(p, 2)), null);
                    case "LOGIN":
                        return await LoginAsync(Arg(p, 1), Arg(p, 2));
                    case "FORGOT":
                        return new AuthResult(await ForgotAsync(Arg(p, 1)), null);
                    case "RESET":
                        return new AuthResult(await ResetAsync(Arg(p, 1), Arg(p, 2), Arg(p, 3)), null);
                    case "GOOGLEID":
                        return new AuthResult(GoogleIdReply(), null);
                    case "GOOGLE":
                        return await GoogleLoginAsync(Arg(p, 1), Arg(p, 2), Arg(p, 3));
                    case "RESUME":
                        return await ResumeAsync(Arg(p, 1), Arg(p, 2));
                    case "LOGOUT":
                        return new AuthResult(await LogoutAsync(Arg(p, 1)), null);
                    default:
                        return new AuthResult("ERR|Please log in first", null);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[DB] Error in " + cmd + ": " + ex.Message);
                return new AuthResult("ERR|Server error, please try again", null);
            }
        }

        // REGISTER|username|email|passwordHash  ->  CODE_SENT
        private static async Task<string> RegisterAsync(string username, string email, string passHash)
        {
            if (!UsernameRegex.IsMatch(username)) return "ERR|Username must be 3-20 letters, numbers or _";
            if (!EmailRegex.IsMatch(email) || email.Length > 190) return "ERR|Invalid email address";
            if (!HashRegex.IsMatch(passHash)) return "ERR|Invalid password";

            using (MySqlConnection conn = await OpenAsync())
            {
                // A TRANSACTION: the check, the clean-up, the new account and its code happen together -
                // all of them or none (if anything fails in the middle, everything is undone: "rollback").
                long accountId;
                string code;

                // The slow password hashing is done BEFORE the transaction, so the tables aren't held meanwhile.
                string hash, salt;
                HashPassword(passHash, out hash, out salt);

                using (MySqlTransaction tx = await conn.BeginTransactionAsync())
                {
                    // Is the name or the email already used by a real (verified) account?
                    using (MySqlCommand chk = new MySqlCommand(
                        "SELECT COUNT(*) FROM accounts WHERE verified=1 AND (username=@u OR email=@e);", conn))
                    {
                        chk.Parameters.AddWithValue("@u", username);
                        chk.Parameters.AddWithValue("@e", email);
                        if (Convert.ToInt32(await chk.ExecuteScalarAsync()) > 0)
                            return "ERR|Username or email is already taken";
                    }

                    // Remove an earlier sign-up with the same name/email that was never finished.
                    using (MySqlCommand clean = new MySqlCommand(
                        "DELETE FROM accounts WHERE verified=0 AND (username=@u OR email=@e);", conn))
                    {
                        clean.Parameters.AddWithValue("@u", username);
                        clean.Parameters.AddWithValue("@e", email);
                        await clean.ExecuteNonQueryAsync();
                    }

                    using (MySqlCommand ins = new MySqlCommand(
                        "INSERT INTO accounts (username, email, password_hash, salt, verified, created_at) " +
                        "VALUES (@u,@e,@h,@s,0,@t); SELECT LAST_INSERT_ID();", conn))
                    {
                        ins.Parameters.AddWithValue("@u", username);
                        ins.Parameters.AddWithValue("@e", email);
                        ins.Parameters.AddWithValue("@h", hash);
                        ins.Parameters.AddWithValue("@s", salt);
                        ins.Parameters.AddWithValue("@t", DateTime.UtcNow);
                        accountId = Convert.ToInt64(await ins.ExecuteScalarAsync());
                    }

                    code = await CreateCodeAsync(conn, (int)accountId, "register");
                    await tx.CommitAsync();   // saved for real only here
                }

                // The email is sent AFTER the transaction (sending takes seconds; the tables shouldn't wait).
                bool sent = await SendCodeAsync(new SignUpEmail(email, code, CodeMinutes));
                if (!sent)
                {
                    using (MySqlCommand undo = new MySqlCommand("DELETE FROM accounts WHERE id=@i;", conn))
                    {
                        undo.Parameters.AddWithValue("@i", accountId);
                        await undo.ExecuteNonQueryAsync();
                    }
                    return "ERR|Could not send the email. Check the address and try again";
                }
                return "CODE_SENT";
            }
        }

        // VERIFY|username|code  ->  OK
        private static async Task<string> VerifyAsync(string username, string code)
        {
            using (MySqlConnection conn = await OpenAsync())
            {
                int id = await FindAccountIdAsync(conn, username);
                if (id == -1)
                    return "ERR|Wrong code";

                if (!await CheckCodeAsync(conn, id, "register", code))
                    return "ERR|Wrong or expired code";

                using (MySqlCommand upd = new MySqlCommand("UPDATE accounts SET verified=1 WHERE id=@i;", conn))
                {
                    upd.Parameters.AddWithValue("@i", id);
                    await upd.ExecuteNonQueryAsync();
                }
                return "OK";
            }
        }

        // LOGIN|username|passwordHash  ->  OK  (and this connection is logged in)
        private static async Task<AuthResult> LoginAsync(string username, string passHash)
        {
            AuthResult wrong = new AuthResult("ERR|Wrong username or password", null);
            if (!UsernameRegex.IsMatch(username) || !HashRegex.IsMatch(passHash))
                return wrong;

            using (MySqlConnection conn = await OpenAsync())
            {
                int id;
                string storedHash, storedSalt, realName;
                bool verified;

                using (MySqlCommand sel = new MySqlCommand(
                    "SELECT id, password_hash, salt, verified, username FROM accounts WHERE username=@u;", conn))
                {
                    sel.Parameters.AddWithValue("@u", username);
                    using (MySqlDataReader r = await sel.ExecuteReaderAsync())
                    {
                        if (!await r.ReadAsync())
                        {
                            // No such user. We still do the slow password hashing (and throw the result away),
                            // so the answer takes as long as for a real user with a wrong password -
                            // otherwise the timing alone would tell which usernames exist.
                            string unusedHash, unusedSalt;
                            HashPassword(passHash, out unusedHash, out unusedSalt);
                            return wrong;
                        }
                        id = r.GetInt32(0);
                        storedHash = r.GetString(1);
                        storedSalt = r.GetString(2);
                        verified = r.GetBoolean(3);
                        realName = r.GetString(4);    // the name as it was written at sign-up ("Adam", not "adam")
                    }
                }

                if (!PasswordMatches(passHash, storedHash, storedSalt))
                    return wrong;
                if (!verified)
                    return new AuthResult("ERR|Account not verified yet. Sign up again to get a new code", null);

                using (MySqlCommand upd = new MySqlCommand("UPDATE accounts SET last_login=@t WHERE id=@i;", conn))
                {
                    upd.Parameters.AddWithValue("@t", DateTime.UtcNow);
                    upd.Parameters.AddWithValue("@i", id);
                    await upd.ExecuteNonQueryAsync();
                }
                return new AuthResult("OK", realName);
            }
        }

        // FORGOT|usernameOrEmail  ->  CODE_SENT
        // (always CODE_SENT, so nobody can find out which accounts exist)
        private static async Task<string> ForgotAsync(string identifier)
        {
            identifier = identifier.ToLowerInvariant();
            using (MySqlConnection conn = await OpenAsync())
            {
                int id;
                string email;
                using (MySqlCommand sel = new MySqlCommand(
                    "SELECT id, email FROM accounts WHERE verified=1 AND (LOWER(username)=@i OR email=@i);", conn))
                {
                    sel.Parameters.AddWithValue("@i", identifier);
                    using (MySqlDataReader r = await sel.ExecuteReaderAsync())
                    {
                        if (!await r.ReadAsync())
                            return "CODE_SENT";
                        id = r.GetInt32(0);
                        email = r.GetString(1);
                    }
                }

                string code = await CreateCodeAsync(conn, id, "reset");
                await SendCodeAsync(new PasswordResetEmail(email, code, CodeMinutes));
                return "CODE_SENT";
            }
        }

        // RESET|usernameOrEmail|code|newPasswordHash  ->  OK
        private static async Task<string> ResetAsync(string identifier, string code, string newHash)
        {
            if (!HashRegex.IsMatch(newHash))
                return "ERR|Invalid password";
            identifier = identifier.ToLowerInvariant();

            using (MySqlConnection conn = await OpenAsync())
            {
                int id;
                string username;
                using (MySqlCommand sel = new MySqlCommand(
                    "SELECT id, username FROM accounts WHERE verified=1 AND (LOWER(username)=@i OR email=@i);", conn))
                {
                    sel.Parameters.AddWithValue("@i", identifier);
                    using (MySqlDataReader r = await sel.ExecuteReaderAsync())
                    {
                        if (!await r.ReadAsync())
                            return "ERR|Wrong or expired code";
                        id = r.GetInt32(0);
                        username = r.GetString(1);
                    }
                }

                if (!await CheckCodeAsync(conn, id, "reset", code))
                    return "ERR|Wrong or expired code";

                string hash, salt;
                HashPassword(newHash, out hash, out salt);
                using (MySqlCommand upd = new MySqlCommand("UPDATE accounts SET password_hash=@h, salt=@s WHERE id=@i;", conn))
                {
                    upd.Parameters.AddWithValue("@h", hash);
                    upd.Parameters.AddWithValue("@s", salt);
                    upd.Parameters.AddWithValue("@i", id);
                    await upd.ExecuteNonQueryAsync();
                }

                // The password changed - maybe because someone else knew the old one.
                // So everyone who is logged in with the old password is thrown out (Sessions.cs).
                await EndAllSessionsAsync(conn, username);
                return "OK";
            }
        }

        // The id of an account, or -1 if there is no such account.
        private static async Task<int> FindAccountIdAsync(MySqlConnection conn, string username)
        {
            using (MySqlCommand cmd = new MySqlCommand("SELECT id FROM accounts WHERE username=@u;", conn))
            {
                cmd.Parameters.AddWithValue("@u", username);
                object found = await cmd.ExecuteScalarAsync();
                if (found == null)
                    return -1;
                return Convert.ToInt32(found);
            }
        }

        // =================== CHATS ===================
        // After login the app can send these commands:
        //   CHATS                     -> CHATS|one line per chat
        //   DM|username               -> OK|chatId   (starts or reopens a 1-to-1 chat)
        //   GROUP|name|user1,user2    -> OK|chatId   (creates a group; you are added automatically)
        // Members are told NEW|chatId when a chat that includes them is created.

        private static async Task<string> HandleChatCommandAsync(string username, string line)
        {
            string[] p = line.Split('|', 3);
            string command = p[0].ToUpperInvariant();
            try
            {
                switch (command)
                {
                    case "CHATS": return await ListChatsAsync(username);
                    case "DM": return await StartDmAsync(username, Arg(p, 1));
                    case "GROUP": return await CreateGroupAsync(username, Arg(p, 1), Arg(p, 2));
                    case "GIFS": return await GifSearchAsync(Arg(p, 1));
                    case "PROFILE": return await GetProfileAsync(username, Arg(p, 1));
                    case "SETPROFILE": return await SetProfileAsync(username, Arg(p, 1), Rest(p, 2));
                    case "SETAVATAR": return await SetAvatarAsync(username, Arg(p, 1));
                    case "SESSION": return await NewSessionAsync(username);
                    case "LOGOUT": return await LogoutAsync(Arg(p, 1));
                    case "REMIND": return await AddReminderAsync(username, line);
                    case "POLL": return await CreatePollAsync(username, line);
                    case "VOTE": return await VoteAsync(username, line);
                    case "SEARCHDATA": return await SearchDataAsync(username, line);

                    // Encryption keys (Keys.cs)
                    case "SETPUBKEY":
                    case "PUBKEYS":
                    case "CONTACTKEYS":
                    case "GETKEY":
                    case "KEYINFO":
                    case "SETKEYS":
                        return await HandleKeyCommandAsync(username, line);

                    // Chat settings and deleting (Features.cs)
                    case "SETTTL":
                    case "VIEWONCE":
                    case "DELMSG":
                    case "DELCHAT":
                    case "LEAVEGROUP":
                    case "GINFO":
                    case "SETGROUP":
                    case "SETGROUPAVATAR":
                        return await HandleExtraCommandAsync(username, line);

                    default:
                        return "ERR|Unknown command";
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[DB] Error in " + command + ": " + ex.Message);
                return "ERR|Server error, please try again";
            }
        }

        // Part number i of a command, trimmed. "" when that part is missing.
        private static string Arg(string[] p, int i)
        {
            if (i < p.Length)
                return p[i].Trim();
            return "";
        }

        // Like Arg, but not trimmed (for text where spaces matter).
        private static string Rest(string[] p, int i)
        {
            if (i < p.Length)
                return p[i];
            return "";
        }

        // Cuts a string to at most max characters without splitting an emoji in half.
        private static string Cut(string s, int max)
        {
            if (s.Length <= max)
                return s;
            if (char.IsHighSurrogate(s[max - 1]))
                max--;
            return s.Substring(0, max);
        }

        // One line of text (no line breaks or tabs), at most max characters.
        private static string OneLine(string s, int max)
        {
            s = s.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
            if (s.Length > max)
                return Cut(s, max) + "...";
            return s;
        }

        // Text for a profile or a group: no special characters, at most max characters.
        private static string CleanText(string s, int max)
        {
            s = s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Replace('|', ' ').Trim();
            return Cut(s, max);
        }

        // CHATS -> one line per chat:  id, type, title, preview, other person, last sender, last kind, last text
        // The server can't read the messages, so the app builds the preview text itself.
        private static async Task<string> ListChatsAsync(string username)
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
                  (SELECT MAX(m.id) FROM chat_messages m WHERE m.conversation_id=c.id) AS last_id
                FROM conversations c
                JOIN conversation_members cm ON cm.conversation_id=c.id
                WHERE cm.username=@u
                ORDER BY COALESCE(last_id,0) DESC, c.id DESC;";

            using (MySqlConnection conn = await OpenAsync())
            {
                // First read all the rows (one reader at a time per connection), then build the lines.
                List<string[]> rows = new List<string[]>();
                using (MySqlCommand cmd = new MySqlCommand(sql, conn))
                {
                    cmd.Parameters.AddWithValue("@u", username);
                    using (MySqlDataReader r = await cmd.ExecuteReaderAsync())
                    {
                        while (await r.ReadAsync())
                        {
                            string id = r.GetInt32(0).ToString();
                            string type = r.GetString(1);
                            string title = r.IsDBNull(2) ? "(unknown)" : r.GetString(2);
                            string sender = r.IsDBNull(3) ? "" : r.GetString(3);
                            string kind = r.IsDBNull(4) ? "" : r.GetString(4);

                            string content = "";
                            if (kind == "text" && !r.IsDBNull(5))
                            {
                                content = r.GetString(5);
                                if (content.StartsWith("ENC1:"))
                                {
                                    if (content.Length > 2000)
                                        content = "";            // too long for a preview
                                }
                                else
                                {
                                    content = OneLine(content, 60);   // an old message from before encryption
                                }
                            }
                            rows.Add(new string[] { id, type, title, sender, kind, content });
                        }
                    }
                }

                List<string> lines = new List<string>();
                foreach (string[] row in rows)
                {
                    string id = row[0], type = row[1], title = row[2], sender = row[3], kind = row[4], content = row[5];

                    // A direct chat shows the other person's display name (if they set one).
                    string other = "";
                    if (type == "dm")
                    {
                        other = title;
                        string display = await GetDisplayNameAsync(conn, other);
                        if (display != "")
                            title = display;
                    }

                    string preview = "";
                    if (kind == "")
                        preview = "No messages yet";

                    lines.Add(id + "\t" + type + "\t" + OneLine(title, 40) + "\t" + preview + "\t" +
                              other + "\t" + sender + "\t" + kind + "\t" + content);
                }
                return "CHATS|" + string.Join("\n", lines);
            }
        }

        // The real username (as written at sign-up), or null if there is no such verified user.
        private static async Task<string> FindUserAsync(MySqlConnection conn, string name)
        {
            if (!UsernameRegex.IsMatch(name))
                return null;
            using (MySqlCommand cmd = new MySqlCommand("SELECT username FROM accounts WHERE username=@u AND verified=1;", conn))
            {
                cmd.Parameters.AddWithValue("@u", name);
                return AsText(await cmd.ExecuteScalarAsync());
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
                    ins.Parameters.AddWithValue("@n", ToDb(name));
                    ins.Parameters.AddWithValue("@k", ToDb(dmKey));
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
        private static async Task<string> StartDmAsync(string me, string other)
        {
            using (MySqlConnection conn = await OpenAsync())
            {
                string target = await FindUserAsync(conn, other);
                if (target == null)
                    return "ERR|No user named \"" + other + "\"";
                if (SameName(target, me))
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
                await NotifyAsync(target, "NEW|" + id);
                return "OK|" + id;
            }
        }

        // GROUP|name|user1,user2,...
        private static async Task<string> CreateGroupAsync(string me, string name, string memberList)
        {
            if (!GroupNameRegex.IsMatch(name))
                return "ERR|Group name must be 1-30 characters";

            // The names that were asked for, without repeats and without me.
            List<string> wanted = new List<string>();
            string[] parts = memberList.Split(new char[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string part in parts)
            {
                if (!SameName(part, me) && !IsMember(wanted, part))
                    wanted.Add(part);
            }

            if (wanted.Count == 0) return "ERR|Add at least one other member";
            if (wanted.Count > 50) return "ERR|A group can have up to 50 members";

            using (MySqlConnection conn = await OpenAsync())
            {
                List<string> members = new List<string>();
                members.Add(me);
                foreach (string w in wanted)
                {
                    string found = await FindUserAsync(conn, w);
                    if (found == null)
                        return "ERR|No user named \"" + w + "\"";
                    members.Add(found);
                }

                int id = await AddConversationAsync(conn, "group", name, null, me, members);
                foreach (string member in members)
                {
                    if (member != me)
                        await NotifyAsync(member, "NEW|" + id);
                }
                return "OK|" + id;
            }
        }

        // The usernames of everybody in a chat.
        private static async Task<List<string>> GetMembersAsync(MySqlConnection conn, int conversationId)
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

        // =================== PROFILES ===================
        // PROFILE|username      ->  PROFILE|username<TAB>displayName<TAB>bio<TAB>pictureBase64   (empty = yourself)
        // SETPROFILE|name|bio   ->  OK
        // SETAVATAR|base64Jpeg  ->  OK   (empty = remove the picture)

        private static async Task<string> GetDisplayNameAsync(MySqlConnection conn, string username)
        {
            using (MySqlCommand cmd = new MySqlCommand("SELECT display_name FROM profiles WHERE username=@u;", conn))
            {
                cmd.Parameters.AddWithValue("@u", username);
                string name = AsText(await cmd.ExecuteScalarAsync());
                if (name == null)
                    return "";
                return name;
            }
        }

        // Reads a saved picture file as base64 text ("" if there is none).
        private static string ReadPicture(string folder, string fileName)
        {
            if (fileName == null)
                return "";
            string path = Path.Combine(folder, Path.GetFileName(fileName));
            if (!File.Exists(path))
                return "";
            return Convert.ToBase64String(File.ReadAllBytes(path));
        }

        private static async Task<string> GetProfileAsync(string me, string who)
        {
            using (MySqlConnection conn = await OpenAsync())
            {
                string target = me;
                if (who != "")
                    target = await FindUserAsync(conn, who);
                if (target == null)
                    return "ERR|No user named \"" + who + "\"";

                string display = "", bio = "", avatar = "";
                using (MySqlCommand cmd = new MySqlCommand("SELECT display_name, bio, avatar_file FROM profiles WHERE username=@u;", conn))
                {
                    cmd.Parameters.AddWithValue("@u", target);
                    using (MySqlDataReader r = await cmd.ExecuteReaderAsync())
                    {
                        if (await r.ReadAsync())
                        {
                            display = r.GetString(0);
                            bio = r.GetString(1);
                            if (!r.IsDBNull(2))
                                avatar = ReadPicture(AvatarFolder, r.GetString(2));
                        }
                    }
                }
                return "PROFILE|" + target + "\t" + display + "\t" + bio + "\t" + avatar;
            }
        }

        private static async Task<string> SetProfileAsync(string username, string displayName, string bio)
        {
            string display = CleanText(displayName, 30);
            if (display.Length == 0)
                return "ERR|Display name can't be empty";
            bio = CleanText(bio, 150);

            using (MySqlConnection conn = await OpenAsync())
            using (MySqlCommand cmd = new MySqlCommand(
                "INSERT INTO profiles (username, display_name, bio, updated_at) VALUES (@u,@d,@b,@t) " +
                "ON DUPLICATE KEY UPDATE display_name=VALUES(display_name), bio=VALUES(bio), updated_at=VALUES(updated_at);", conn))
            {
                cmd.Parameters.AddWithValue("@u", username);
                cmd.Parameters.AddWithValue("@d", display);
                cmd.Parameters.AddWithValue("@b", bio);
                cmd.Parameters.AddWithValue("@t", DateTime.UtcNow);
                await cmd.ExecuteNonQueryAsync();
            }
            return "OK";
        }

        // Checks a JPEG picture sent as base64 and saves it in the folder.
        // Returns the new file name, or an "ERR|..." text if the picture is not OK.
        private static async Task<string> SaveJpegAsync(string folder, string base64)
        {
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(base64);
            }
            catch
            {
                return "ERR|Invalid picture";
            }

            if (bytes.Length < 4 || bytes.Length > MaxAvatarBytes)
                return "ERR|Picture is too large";

            // Every JPEG file starts with the bytes FF D8 FF.
            if (bytes[0] != 0xFF || bytes[1] != 0xD8 || bytes[2] != 0xFF)
                return "ERR|Invalid picture";

            Directory.CreateDirectory(folder);
            string fileName = Guid.NewGuid().ToString("N") + ".jpg";
            await File.WriteAllBytesAsync(Path.Combine(folder, fileName), bytes);
            return fileName;
        }

        // Deletes a file and ignores errors (for example if it is already gone).
        private static void DeleteFile(string folder, string fileName)
        {
            if (string.IsNullOrEmpty(fileName))
                return;
            try
            {
                File.Delete(Path.Combine(folder, Path.GetFileName(fileName)));
            }
            catch
            {
            }
        }

        private static async Task<string> SetAvatarAsync(string username, string base64)
        {
            string newFile = null;
            if (base64.Length > 0)
            {
                newFile = await SaveJpegAsync(AvatarFolder, base64);
                if (newFile.StartsWith("ERR|"))
                    return newFile;
            }

            using (MySqlConnection conn = await OpenAsync())
            {
                string oldFile;
                using (MySqlCommand sel = new MySqlCommand("SELECT avatar_file FROM profiles WHERE username=@u;", conn))
                {
                    sel.Parameters.AddWithValue("@u", username);
                    oldFile = AsText(await sel.ExecuteScalarAsync());
                }

                using (MySqlCommand upd = new MySqlCommand(
                    "INSERT INTO profiles (username, avatar_file, updated_at) VALUES (@u,@f,@t) " +
                    "ON DUPLICATE KEY UPDATE avatar_file=VALUES(avatar_file), updated_at=VALUES(updated_at);", conn))
                {
                    upd.Parameters.AddWithValue("@u", username);
                    upd.Parameters.AddWithValue("@f", ToDb(newFile));
                    upd.Parameters.AddWithValue("@t", DateTime.UtcNow);
                    await upd.ExecuteNonQueryAsync();
                }

                DeleteFile(AvatarFolder, oldFile);
            }
            return "OK";
        }

        // =================== GIFS ===================
        // GIFS|search words  ->  GIFS|previewUrl<TAB>fullUrl  (one per line; empty search = trending)

        // The "url" of one picture size in GIPHY's answer, or null.
        private static string GifUrlOf(JsonElement images, string size)
        {
            JsonElement picture, url;
            if (images.TryGetProperty(size, out picture) && picture.TryGetProperty("url", out url))
                return url.GetString();
            return null;
        }

        private static async Task<string> GifSearchAsync(string query)
        {
            if (GiphyApiKey == "")
                return "ERR|GIF search is not set up on the server yet";

            query = query.Replace('|', ' ').Trim();
            string url;
            if (query.Length == 0)
                url = "https://api.giphy.com/v1/gifs/trending?api_key=" + GiphyApiKey + "&limit=24&rating=g";
            else
                url = "https://api.giphy.com/v1/gifs/search?api_key=" + GiphyApiKey + "&q=" + Uri.EscapeDataString(query) + "&limit=24&rating=g";

            string json;
            try
            {
                HttpResponse response = await HttpsConnection.GetAsync(url);
                if (response.Status != 200)
                    throw new Exception("GIPHY answered " + response.Status);
                json = response.Text;
            }
            catch (Exception ex)
            {
                Console.WriteLine("[GIF] Request failed: " + ex.Message);
                return "ERR|Could not reach the GIF service";
            }

            List<string> lines = new List<string>();
            using (JsonDocument doc = JsonDocument.Parse(json))
            {
                foreach (JsonElement item in doc.RootElement.GetProperty("data").EnumerateArray())
                {
                    JsonElement images;
                    if (!item.TryGetProperty("images", out images))
                        continue;

                    string preview = GifUrlOf(images, "fixed_height_small");
                    string full = GifUrlOf(images, "fixed_height");
                    if (preview != null && full != null)
                        lines.Add(preview + "\t" + full);
                }
            }
            return "GIFS|" + string.Join("\n", lines);
        }

        // =================== WHO IS ONLINE ===================

        // The logged-in apps. Key = username, value = that app's socket.
        // Many apps are handled at the same time (on different threads), so every use of the
        // dictionary is inside lock (Clients): only one thread at a time may touch it.
        private static Dictionary<string, Socket> Clients = new Dictionary<string, Socket>(StringComparer.OrdinalIgnoreCase);

        // Saves the user's socket. If the user was already connected from another place
        // (another device or another window), the OLD connection is closed: only the newest
        // login stays. Before closing, the old app is told why (KICKED), so it logs out
        // instead of reconnecting by itself.
        private static async Task AddClientAsync(string username, Socket socket)
        {
            Socket old = null;
            lock (Clients)
            {
                if (Clients.ContainsKey(username) && Clients[username] != socket)
                    old = Clients[username];
                Clients[username] = socket;
            }

            if (old != null)
            {
                Console.WriteLine("[SERVER] " + username + " logged in again - closing the old connection");
                try
                {
                    await SendMessageAsync(old, "KICKED|You logged in on another device");
                }
                catch
                {
                    // the old connection is already broken - closing it is enough
                }
                CloseSocket(old);   // its HandleClientAsync notices; RemoveClient won't remove the new socket
            }
        }

        // Removes the user, but only if this is still their socket
        // (they may have logged in again from another device in the meantime).
        private static void RemoveClient(string username, Socket socket)
        {
            lock (Clients)
            {
                if (Clients.ContainsKey(username) && Clients[username] == socket)
                    Clients.Remove(username);
            }
        }

        // The user's socket, or null if they are not online.
        private static Socket GetClient(string username)
        {
            lock (Clients)
            {
                if (Clients.ContainsKey(username))
                    return Clients[username];
                return null;
            }
        }

        private static int OnlineCount()
        {
            lock (Clients)
            {
                return Clients.Count;
            }
        }

        // Sends a line to one user, if they are online.
        private static async Task NotifyAsync(string username, string message)
        {
            Socket socket = GetClient(username);
            if (socket == null)
                return;
            try
            {
                await SendMessageAsync(socket, message);
            }
            catch
            {
                // That app has a problem. Its own read loop will notice and clean it up.
            }
        }

        // =================== ONE CONNECTED APP ===================

        // One of these runs for every connected app, each with its own socket.
        private static async Task HandleClientAsync(Socket client)
        {
            string username = null;   // stays null until the login succeeds
            string ip = IpOf(client); // used to limit tries per computer/phone (RateLimits.cs)

            // Too many connections already (in total, or from this IP)? Refuse this one (Net.cs).
            if (!TryAddConnection(ip))
            {
                Console.WriteLine("[LIMIT] Too many connections, refused " + ip);
                CloseSocket(client);
                return;
            }

            try
            {
                // First the TLS handshake: from here on everything on this connection is encrypted.
                bool secure = await StartTlsAsync(client);
                if (!secure)
                    return;   // finally (below) closes the socket

                while (true)
                {
                    string line = await ReadMessageAsync(client, username != null);
                    if (line == null)
                        break;   // the app disconnected

                    if (username == null)
                    {
                        // Not logged in yet: only account commands are allowed.
                        AuthResult result = await HandleAuthAsync(line.Split('|'), ip);
                        await SendMessageAsync(client, result.Reply);

                        if (result.LoggedInUser != null)
                        {
                            username = result.LoggedInUser;
                            await AddClientAsync(username, client);
                            Console.WriteLine("[SERVER] " + username + " logged in. (" + OnlineCount() + " online)");
                            Task missed = DeliverMissedRemindersAsync(username);   // reminders that came while offline
                        }
                    }
                    else if (!await CheckCommandLimitsAsync(client, username, line))
                    {
                        // Too many commands too fast (RateLimits.cs): this one was refused, wait for the next.
                    }
                    else if (line.StartsWith("MSG|"))
                    {
                        await SendTextAsync(username, line);
                    }
                    else if (line.StartsWith("GIF|"))
                    {
                        await SendGifMessageAsync(username, line);
                    }
                    else if (line.StartsWith("IMG|"))
                    {
                        await SendImageMessageAsync(username, line);
                    }
                    else if (line.StartsWith("IMGONCE|"))
                    {
                        await SendOnceMessageAsync(username, line);
                    }
                    else if (line.StartsWith("TYPING|"))
                    {
                        await HandleTypingAsync(username, line);
                    }
                    else if (line.StartsWith("DRAW|"))
                    {
                        await HandleDrawAsync(username, line);
                    }
                    else if (line.StartsWith("READ|"))
                    {
                        await HandleReadAsync(username, line);
                    }
                    else if (line.StartsWith("OPEN|"))
                    {
                        await OpenChatAsync(client, username, line);
                    }
                    else
                    {
                        // Every other command gets exactly one answer.
                        string reply = await HandleChatCommandAsync(username, line);
                        await SendMessageAsync(client, reply);
                    }
                }
            }
            catch (Exception ex)
            {
                string who = username;
                if (who == null)
                    who = "unknown client";
                Console.WriteLine("[SERVER] Error handling " + who + ": " + ex.Message);
            }
            finally
            {
                if (username != null)
                {
                    RemoveClient(username, client);
                    Console.WriteLine("[SERVER] " + username + " disconnected. (" + OnlineCount() + " online)");
                }
                CloseSocket(client);
                RemoveConnection(ip);
            }
        }
    }
}
