using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using MySqlConnector;

namespace ZypherServer
{
    // Everything about user accounts: signing up, the email codes, logging in with a password,
    // and resetting a forgotten password. (Which command runs is chosen in Program.RunAuthCommandAsync.)
    //
    // Passwords: the app sends a SHA-256 of the password; here it is hashed AGAIN with a random salt
    // (PBKDF2, 100,000 rounds) before it is stored, so a copy of the database doesn't reveal passwords.
    // Email codes: 6 digits, valid for CodeMinutes, at most MaxCodeTries guesses. Only an HMAC of the code is
    // stored, made with a secret key from secrets.txt (CodeSecret): a 6-digit code has only a million
    // possibilities, so a plain SHA-256 in a stolen database could be reversed in a second by trying them
    // all. Without the secret key, the stored values are useless.
    internal static class AccountService
    {
        public const int CodeMinutes = 10;      // how long a code stays valid

        // One answer for every reason a sign-up is refused (name taken, email taken, someone else signing up
        // with it right now), so the answer doesn't tell a stranger which usernames or emails exist.
        public const string CantRegister = "This username or email can't be used. Choose another, or log in if you already have an account";
        private const int MaxCodeTries = 5;     // wrong guesses allowed per code

        private static byte[] codeKey;          // the secret key for the codes' HMAC (from CodeSecret)

        // Called once at start-up with CodeSecret from secrets.txt. False = missing or too short (the server stops).
        public static bool Configure(string codeSecret)
        {
            if (string.IsNullOrEmpty(codeSecret) || codeSecret.Length < 16)
                return false;
            codeKey = Encoding.UTF8.GetBytes(codeSecret);
            return true;
        }

        // What is stored for a code: HMAC-SHA256(secret key, "account|purpose|code") in hex.
        // The account and the purpose are inside too, so a code only fits the account and the action it was made for.
        private static string CodeHash(int accountId, string purpose, string code)
        {
            byte[] mac = HMACSHA256.HashData(codeKey, Encoding.UTF8.GetBytes(accountId + "|" + purpose + "|" + code));
            return Convert.ToHexString(mac);
        }

        // =================== PASSWORDS & CODES ===================

        // The app sends a SHA-256 of the password. We hash it AGAIN with a random salt (PBKDF2) before storing it.
        public static void HashPassword(string clientHash, out string hash, out string salt)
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

        public static string Sha256Hex(string text)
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
                ins.Parameters.AddWithValue("@h", CodeHash(accountId, purpose, code));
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

            // Count this try BEFORE comparing, in one atomic UPDATE: the database checks attempts < max and adds 1
            // in the same step. If many guesses arrive at the same moment, only MaxCodeTries of them get a row
            // changed; the rest get 0 rows and are refused (before, they all read "attempts=0" and all got to guess).
            using (MySqlCommand upd = new MySqlCommand(
                "UPDATE verification_codes SET attempts = attempts + 1 WHERE id=@i AND attempts < @max;", conn))
            {
                upd.Parameters.AddWithValue("@i", codeId);
                upd.Parameters.AddWithValue("@max", MaxCodeTries);
                if (await upd.ExecuteNonQueryAsync() == 0)
                {
                    await DeleteCodeAsync(conn, codeId);
                    return false;   // no tries left
                }
            }

            // FixedTimeEquals takes the same time whether the first or the last letter is wrong.
            bool same = CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(codeHash), Encoding.ASCII.GetBytes(CodeHash(accountId, purpose, code)));
            if (same)
            {
                await DeleteCodeAsync(conn, codeId);
                return true;
            }
            return false;   // wrong code (the try was already counted above)
        }

        private static async Task DeleteCodeAsync(MySqlConnection conn, int codeId)
        {
            using (MySqlCommand del = new MySqlCommand("DELETE FROM verification_codes WHERE id=@i;", conn))
            {
                del.Parameters.AddWithValue("@i", codeId);
                await del.ExecuteNonQueryAsync();
            }
        }

        // REGISTER|username|email|passwordHash  ->  CODE_SENT
        public static async Task<string> RegisterAsync(string username, string email, string passHash)
        {
            // Emails are kept in small letters, so "Adam@Gmail.com" and "adam@gmail.com" are the same address
            // (Forgot password / Reset find it however it is typed).
            email = email.Trim().ToLowerInvariant();

            if (!Program.UsernameRegex.IsMatch(username)) return "ERR|Username must be 3-20 letters, numbers or _";
            if (!Program.EmailRegex.IsMatch(email) || email.Length > 190) return "ERR|Invalid email address";
            if (!Program.HashRegex.IsMatch(passHash)) return "ERR|Invalid password";

            using (MySqlConnection conn = await Database.OpenAsync())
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
                        "SELECT COUNT(*) FROM accounts WHERE verified=1 AND (username=@u OR LOWER(email)=@e);", conn))
                    {
                        chk.Parameters.AddWithValue("@u", username);
                        chk.Parameters.AddWithValue("@e", email);
                        if (Convert.ToInt32(await chk.ExecuteScalarAsync()) > 0)
                            return "ERR|" + CantRegister;
                    }

                    // An earlier sign-up with the same name or email that was never finished (verified=0):
                    //   - older than the code's lifetime  -> abandoned, remove it
                    //   - SAME name AND SAME email        -> the same person asking for a new code, replace it
                    //   - newer, and only one of the two matches -> SOMEONE ELSE is signing up right now:
                    //     don't delete their sign-up, refuse this one instead (try again later)
                    using (MySqlCommand pending = new MySqlCommand(
                        "SELECT COUNT(*) FROM accounts WHERE verified=0 AND created_at >= @fresh " +
                        "AND (username=@u OR LOWER(email)=@e) AND NOT (username=@u AND LOWER(email)=@e);", conn))
                    {
                        pending.Parameters.AddWithValue("@u", username);
                        pending.Parameters.AddWithValue("@e", email);
                        pending.Parameters.AddWithValue("@fresh", DateTime.UtcNow.AddMinutes(-CodeMinutes));
                        if (Convert.ToInt32(await pending.ExecuteScalarAsync()) > 0)
                            return "ERR|" + CantRegister;
                    }

                    using (MySqlCommand clean = new MySqlCommand(
                        "DELETE FROM accounts WHERE verified=0 AND (username=@u OR LOWER(email)=@e);", conn))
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
                bool sent = await Program.SendCodeAsync(new SignUpEmail(email, code, CodeMinutes));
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

        // RESEND|username  ->  CODE_SENT
        // A new sign-up code for an account that isn't verified yet. Only the username is needed: the app
        // doesn't have to keep the password hash and send it again (it is like the password itself).
        // The answer is CODE_SENT also when there is no such waiting sign-up, so it tells nothing.
        public static async Task<string> ResendAsync(string username)
        {
            if (!Program.UsernameRegex.IsMatch(username))
                return "CODE_SENT";

            using (MySqlConnection conn = await Database.OpenAsync())
            {
                int id;
                string email;
                using (MySqlCommand sel = new MySqlCommand(
                    "SELECT id, email FROM accounts WHERE verified=0 AND username=@u;", conn))
                {
                    sel.Parameters.AddWithValue("@u", username);
                    using (MySqlDataReader r = await sel.ExecuteReaderAsync())
                    {
                        if (!await r.ReadAsync())
                            return "CODE_SENT";
                        id = r.GetInt32(0);
                        email = r.GetString(1);
                    }
                }

                string code = await CreateCodeAsync(conn, id, "register");   // the old code stops working
                bool sent = await Program.SendCodeAsync(new SignUpEmail(email, code, CodeMinutes));
                if (!sent)
                    return "ERR|Could not send the email. Try again later";
                return "CODE_SENT";
            }
        }

        // VERIFY|username|code  ->  OK
        public static async Task<string> VerifyAsync(string username, string code)
        {
            using (MySqlConnection conn = await Database.OpenAsync())
            {
                // The same answer for "no such user" and "wrong code", so VERIFY can't be used
                // to find out which usernames exist.
                int id = await FindAccountIdAsync(conn, username);
                if (id == -1)
                    return "ERR|Wrong or expired code";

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
        public static async Task<AuthResult> LoginAsync(string username, string passHash)
        {
            AuthResult wrong = new AuthResult("ERR|Wrong username or password", null);
            if (!Program.UsernameRegex.IsMatch(username) || !Program.HashRegex.IsMatch(passHash))
                return wrong;

            using (MySqlConnection conn = await Database.OpenAsync())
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
        public static async Task<string> ForgotAsync(string identifier)
        {
            identifier = identifier.ToLowerInvariant();
            using (MySqlConnection conn = await Database.OpenAsync())
            {
                int id;
                string email;
                using (MySqlCommand sel = new MySqlCommand(
                    "SELECT id, email FROM accounts WHERE verified=1 AND (LOWER(username)=@i OR LOWER(email)=@i);", conn))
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
                await Program.SendCodeAsync(new PasswordResetEmail(email, code, CodeMinutes));
                return "CODE_SENT";
            }
        }

        // RESET|usernameOrEmail|code|newPasswordHash  ->  OK
        public static async Task<string> ResetAsync(string identifier, string code, string newHash)
        {
            if (!Program.HashRegex.IsMatch(newHash))
                return "ERR|Invalid password";
            identifier = identifier.ToLowerInvariant();

            using (MySqlConnection conn = await Database.OpenAsync())
            {
                int id;
                string username;
                using (MySqlCommand sel = new MySqlCommand(
                    "SELECT id, username FROM accounts WHERE verified=1 AND (LOWER(username)=@i OR LOWER(email)=@i);", conn))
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
                await Program.EndAllSessionsAsync(conn, username);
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
    }
}
