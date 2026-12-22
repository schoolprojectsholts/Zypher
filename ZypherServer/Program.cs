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
        // If SmtpUser is empty, codes can't be sent: sign-up and password reset answer with an error.
        // (The codes are never printed in the console: anyone watching the screen could use them.)
        private const string SmtpHost = "smtp.gmail.com";
        private const int SmtpPort = 587;

        // The real passwords and keys are in secrets.txt (it is not uploaded to GitHub).
        private static Dictionary<string, string> SecretValues = LoadSecrets();
        private static string SecretsFolder;   // the folder where secrets.txt was found (null = not found)

        private static string SmtpUser = Secret("SmtpUser");          // "yourname@gmail.com"
        private static string SmtpPass = Secret("SmtpPass");          // the Gmail app password
        private static string FromAddress = Secret("FromAddress");    // the sender people see (empty = SmtpUser)
        private static string GiphyApiKey = Secret("GiphyApiKey");    // empty = GIF search is off


        internal const int HistoryCount = 50;     // messages loaded when a chat is opened

        // Where photos are saved, and the biggest sizes allowed.
        internal static string ImageFolder = Path.Combine(AppContext.BaseDirectory, "images");
        internal static string AvatarFolder = Path.Combine(AppContext.BaseDirectory, "avatars");
        internal const int MaxImageBytes = 3000000;
        private const int MaxAvatarBytes = 300000;

        // Rules for what the apps send (internal: AccountService.cs uses them too).
        internal static Regex UsernameRegex = new Regex(@"^[A-Za-z0-9_]{3,20}$");
        internal static Regex EmailRegex = new Regex(@"^[^@\s|]+@[^@\s|]+\.[^@\s|]+$");
        internal static Regex HashRegex = new Regex(@"^[A-Fa-f0-9]{64}$");       // SHA-256 in hex
        internal static Regex GroupNameRegex = new Regex(@"^[^|\t\r\n]{1,30}$");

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

        // ======================= START =======================

        private static async Task Main(string[] args)
        {
            Console.WriteLine("[SERVER] Zypher server");

            // The database login, from secrets.txt (DbUser, DbPassword) - never written in the code.
            // Use a MySQL user that can only reach the zypher database (see secrets.example.txt).
            if (!Database.Configure(Secret("DbUser"), Secret("DbPassword")))
            {
                Console.WriteLine("[SERVER] DbUser and DbPassword are missing in secrets.txt.");
                Console.WriteLine("[SERVER] Add them (see secrets.example.txt and the README) and start the server again.");
                Console.WriteLine("Press Enter to close.");
                Console.ReadLine();
                return;
            }
            if (!AccountService.Configure(Secret("CodeSecret")))
            {
                Console.WriteLine("[SERVER] CodeSecret is missing in secrets.txt, or shorter than 16 characters.");
                Console.WriteLine("[SERVER] Add it (see secrets.example.txt) and start the server again.");
                Console.WriteLine("Press Enter to close.");
                Console.ReadLine();
                return;
            }
            // Without the database nothing works (login, chats, keys), so the server doesn't start half-working.
            if (!await InitDatabaseAsync())
            {
                Console.WriteLine("[SERVER] Fix the database problem above and start the server again.");
                Console.WriteLine("Press Enter to close.");
                Console.ReadLine();
                return;
            }
            if (!LoadCertificate())                     // the TLS certificate (Net.cs)
            {
                Console.WriteLine("Press Enter to close.");
                Console.ReadLine();
                return;
            }

            // These run in the background for as long as the server runs (they are not awaited).
            Task sweeper = ChatService.RunExpirySweeperAsync();     // removes disappearing messages (ChatService.cs)
            Task reminders = ReminderService.RunReminderLoopAsync();    // sends reminders on time (ReminderService.cs)
            Task rateCleanup = RunRateCleanupAsync();                   // deletes old saved tries (RateLimits.cs)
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

        // Returns false if MySQL can't be reached or the tables can't be made.
        private static async Task<bool> InitDatabaseAsync()
        {
            Console.WriteLine("[DB] Connecting as " + Database.UserName);
            if (Database.UserName == "root")
                Console.WriteLine("[DB] Warning: root can reach every database. Better: a user only for zypher (see the README).");

            try
            {
                // Create the database itself if it doesn't exist yet.
                await Database.CreateDatabaseIfMissingAsync();

                using (MySqlConnection conn = await Database.OpenAsync())
                {
                    await Database.RunSqlAsync(conn, @"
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
                        await Database.RunSqlAsync(conn, "ALTER TABLE " + table + " CONVERT TO CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;");
                    }

                    // Each message has a kind: text, image, gif, once or poll.
                    await Database.AddColumnIfMissingAsync(conn, "chat_messages", "kind", "VARCHAR(8) NOT NULL DEFAULT 'text'");

                    // The tables of the other files.
                    await ChatService.InitExtrasAsync(conn);
                    await InitKeysAsync(conn);
                    await InitGoogleAsync(conn);
                    await ReminderService.InitRemindersAsync(conn);
                    await InitPollsAsync(conn);
                    await InitSessionsAsync(conn);
                    await InitRateLimitsAsync(conn);   // RateLimits.cs: load the recent wrong tries
                }

                Directory.CreateDirectory(ImageFolder);
                Directory.CreateDirectory(AvatarFolder);
                Console.WriteLine("[SERVER] Connected to MySQL on port 3306.");

                if (GiphyApiKey == "")
                    Console.WriteLine("[SERVER] GIPHY key not set: GIF search is turned off.");
                if (SmtpUser == "")
                    Console.WriteLine("[SERVER] Email not configured (SmtpUser in secrets.txt): sign-up and password reset will not work.");
            }
            catch (Exception ex)
            {
                Console.WriteLine("[SERVER] Could not connect to MySQL: " + ex.Message);
                Console.WriteLine("[SERVER] Is MySQL started in XAMPP? Are DbUser / DbPassword in secrets.txt right?");
                return false;
            }
            return true;
        }

        // Usernames are compared without caring about capital letters ("Adam" = "adam").
        internal static bool SameName(string a, string b)
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        // =================== EMAIL CODES ===================
        // (Passwords and the codes themselves are in AccountService.cs.)

        // Sends the code by email (any CodeEmail: a SignUpEmail or a PasswordResetEmail, see Mailer.cs).
        // Returns false if it couldn't be sent - also when email isn't set up in secrets.txt.
        // The code itself is never printed anywhere.
        internal static async Task<bool> SendCodeAsync(CodeEmail mail)
        {
            if (SmtpUser == "")
            {
                // No email account set: the code is NOT shown anywhere, the app gets an error.
                Console.WriteLine("[MAIL] Can't send " + mail.ToString() + ": email is not configured in secrets.txt.");
                return false;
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

        // =================== ACCOUNT COMMANDS ===================
        // These are the only commands allowed before logging in.
        // The work itself is in AccountService.cs; this method only chooses which one to run.

        // (Before this runs, HandleAuthAsync in RateLimits.cs checks that the app isn't trying too often.)
        private static async Task<AuthResult> RunAuthCommandAsync(string[] p)
        {
            string cmd = p[0].ToUpperInvariant();
            try
            {
                switch (cmd)
                {
                    case "REGISTER":
                        return new AuthResult(await AccountService.RegisterAsync(Arg(p, 1), Arg(p, 2).ToLowerInvariant(), Arg(p, 3)), null);
                    case "VERIFY":
                        return new AuthResult(await AccountService.VerifyAsync(Arg(p, 1), Arg(p, 2)), null);
                    case "LOGIN":
                        return await AccountService.LoginAsync(Arg(p, 1), Arg(p, 2));
                    case "FORGOT":
                        return new AuthResult(await AccountService.ForgotAsync(Arg(p, 1)), null);
                    case "RESEND":
                        return new AuthResult(await AccountService.ResendAsync(Arg(p, 1)), null);
                    case "RESET":
                        return new AuthResult(await AccountService.ResetAsync(Arg(p, 1), Arg(p, 2), Arg(p, 3)), null);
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
                    case "CHATS": return await ChatService.ListChatsAsync(username);
                    case "DM": return await ChatService.StartDmAsync(username, Arg(p, 1));
                    case "GROUP": return await ChatService.CreateGroupAsync(username, Arg(p, 1), Arg(p, 2));
                    case "GIFS": return await GifSearchAsync(Arg(p, 1));
                    case "PROFILE": return await GetProfileAsync(username, Arg(p, 1));
                    case "SETPROFILE": return await SetProfileAsync(username, Arg(p, 1), Rest(p, 2));
                    case "SETAVATAR": return await SetAvatarAsync(username, Arg(p, 1));
                    case "SESSION": return await NewSessionAsync(username);
                    case "LOGOUT": return await LogoutAsync(Arg(p, 1));
                    case "REMIND": return await ReminderService.AddReminderAsync(username, line);
                    case "POLL": return await CreatePollAsync(username, line);
                    case "VOTE": return await VoteAsync(username, line);

                    // Encryption keys (Keys.cs)
                    case "SETPUBKEY":
                    case "PUBKEYS":
                    case "CONTACTKEYS":
                    case "GETKEY":
                    case "KEYINFO":
                    case "SETKEYS":
                        return await HandleKeyCommandAsync(username, line);

                    // Chat settings and deleting (ChatService.cs)
                    case "SETTTL":
                    case "VIEWONCE":
                    case "GETIMG":
                    case "DELMSG":
                    case "DELCHAT":
                    case "LEAVEGROUP":
                    case "GINFO":
                    case "SETGROUP":
                    case "SETGROUPAVATAR":
                        return await ChatService.HandleExtraCommandAsync(username, line);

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
        internal static string Rest(string[] p, int i)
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
        internal static string OneLine(string s, int max)
        {
            s = s.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
            if (s.Length > max)
                return Cut(s, max) + "...";
            return s;
        }

        // Text for a profile or a group: no special characters, at most max characters.
        internal static string CleanText(string s, int max)
        {
            s = s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Replace('|', ' ').Trim();
            return Cut(s, max);
        }

        // =================== PROFILES ===================
        // PROFILE|username      ->  PROFILE|username<TAB>displayName<TAB>bio<TAB>pictureBase64   (empty = yourself)
        // SETPROFILE|name|bio   ->  OK
        // SETAVATAR|base64Jpeg  ->  OK   (empty = remove the picture)

        internal static async Task<string> GetDisplayNameAsync(MySqlConnection conn, string username)
        {
            using (MySqlCommand cmd = new MySqlCommand("SELECT display_name FROM profiles WHERE username=@u;", conn))
            {
                cmd.Parameters.AddWithValue("@u", username);
                string name = Database.AsText(await cmd.ExecuteScalarAsync());
                if (name == null)
                    return "";
                return name;
            }
        }

        // Reads a saved picture file as base64 text ("" if there is none).
        internal static string ReadPicture(string folder, string fileName)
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
            using (MySqlConnection conn = await Database.OpenAsync())
            {
                string target = me;
                if (who != "")
                    target = await ChatService.FindUserAsync(conn, who);
                if (target == null)
                    return "ERR|" + ChatService.NoSuchUser;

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

            using (MySqlConnection conn = await Database.OpenAsync())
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
        internal static async Task<string> SaveJpegAsync(string folder, string base64)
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
        internal static void DeleteFile(string folder, string fileName)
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

            using (MySqlConnection conn = await Database.OpenAsync())
            {
                string oldFile;
                using (MySqlCommand sel = new MySqlCommand("SELECT avatar_file FROM profiles WHERE username=@u;", conn))
                {
                    sel.Parameters.AddWithValue("@u", username);
                    oldFile = Database.AsText(await sel.ExecuteScalarAsync());
                }

                using (MySqlCommand upd = new MySqlCommand(
                    "INSERT INTO profiles (username, avatar_file, updated_at) VALUES (@u,@f,@t) " +
                    "ON DUPLICATE KEY UPDATE avatar_file=VALUES(avatar_file), updated_at=VALUES(updated_at);", conn))
                {
                    upd.Parameters.AddWithValue("@u", username);
                    upd.Parameters.AddWithValue("@f", Database.ToDb(newFile));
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

        // The logged-in apps. Key = username, value = that app's ClientSession (ClientSession.cs).
        // Many apps are handled at the same time (on different threads), so every use of the
        // dictionary is inside lock (Clients): only one thread at a time may touch it.
        private static Dictionary<string, ClientSession> Clients = new Dictionary<string, ClientSession>(StringComparer.OrdinalIgnoreCase);

        // Saves the user's connection. If the user was already connected from another place
        // (another device or another window), the OLD connection is closed: only the newest
        // login stays. Before closing, the old app is told why (KICKED), so it logs out
        // instead of reconnecting by itself.
        private static async Task AddClientAsync(ClientSession client)
        {
            ClientSession old = null;
            lock (Clients)
            {
                if (Clients.ContainsKey(client.Username) && Clients[client.Username] != client)
                    old = Clients[client.Username];
                Clients[client.Username] = client;
            }

            if (old != null)
            {
                Console.WriteLine("[SERVER] " + client.Username + " logged in again - closing the old connection");
                try
                {
                    await old.SendAsync("KICKED|You logged in on another device");
                }
                catch
                {
                    // the old connection is already broken - closing it is enough
                }
                old.Close();   // its HandleClientAsync notices; RemoveClient won't remove the new one
            }
        }

        // Removes the user, but only if this is still their connection
        // (they may have logged in again from another device in the meantime).
        private static void RemoveClient(ClientSession client)
        {
            lock (Clients)
            {
                if (Clients.ContainsKey(client.Username) && Clients[client.Username] == client)
                    Clients.Remove(client.Username);
            }
        }

        // The user's connection, or null if they are not online.
        internal static ClientSession GetClient(string username)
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
        internal static async Task NotifyAsync(string username, string message)
        {
            ClientSession client = GetClient(username);
            if (client == null)
                return;
            try
            {
                await client.SendAsync(message);
            }
            catch
            {
                // That app has a problem. Its own read loop will notice and clean it up.
            }
        }

        // =================== ONE CONNECTED APP ===================

        // One of these runs for every connected app, each with its own ClientSession.
        private static async Task HandleClientAsync(Socket socket)
        {
            ClientSession client = new ClientSession(socket);

            // Too many connections already (in total, or from this IP)? Refuse this one (Net.cs).
            if (!TryAddConnection(client.Ip))
            {
                Console.WriteLine("[LIMIT] Too many connections, refused " + client.Ip);
                client.Close();
                return;
            }

            try
            {
                // First the TLS handshake: from here on everything on this connection is encrypted.
                bool secure = await client.StartTlsAsync(Certificate);
                if (!secure)
                    return;   // finally (below) closes the connection

                while (true)
                {
                    string line = await client.ReadMessageAsync();
                    if (line == null)
                        break;   // the app disconnected

                    string username = client.Username;
                    if (username == null)
                    {
                        // Not logged in yet: only account commands are allowed.
                        AuthResult result = await HandleAuthAsync(line.Split('|'), client.Ip);
                        await client.SendAsync(result.Reply);

                        if (result.LoggedInUser != null)
                        {
                            client.Username = result.LoggedInUser;
                            await AddClientAsync(client);
                            Console.WriteLine("[SERVER] " + client.Username + " logged in. (" + OnlineCount() + " online)");
                            Task missed = ReminderService.DeliverMissedRemindersAsync(client.Username);   // reminders that came while offline
                        }
                    }
                    else if (!await CheckCommandLimitsAsync(client, line))
                    {
                        // Too many commands too fast (RateLimits.cs): this one was refused, wait for the next.
                    }
                    else if (line.StartsWith("MSG|"))
                    {
                        await ChatService.SendTextAsync(username, line);
                    }
                    else if (line.StartsWith("GIF|"))
                    {
                        await ChatService.SendGifMessageAsync(username, line);
                    }
                    else if (line.StartsWith("IMG|"))
                    {
                        await ChatService.SendImageMessageAsync(username, line);
                    }
                    else if (line.StartsWith("IMGONCE|"))
                    {
                        await ChatService.SendOnceMessageAsync(username, line);
                    }
                    else if (line.StartsWith("TYPING|"))
                    {
                        await ChatService.HandleTypingAsync(username, line);
                    }
                    else if (line.StartsWith("READ|"))
                    {
                        await ChatService.HandleReadAsync(username, line);
                    }
                    else if (line.StartsWith("OPEN|"))
                    {
                        await ChatService.OpenChatAsync(client, username, line);
                    }
                    else
                    {
                        // Every other command gets exactly one answer.
                        string reply = await HandleChatCommandAsync(username, line);
                        await client.SendAsync(reply);
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[SERVER] Error handling " + client + ": " + ex.Message);
            }
            finally
            {
                if (client.IsLoggedIn)
                {
                    RemoveClient(client);
                    Console.WriteLine("[SERVER] " + client.Username + " disconnected. (" + OnlineCount() + " online)");
                }
                client.Close();
                RemoveConnection(client.Ip);
            }
        }
    }
}
