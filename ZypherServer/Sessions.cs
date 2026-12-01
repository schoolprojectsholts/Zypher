using System;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using MySqlConnector;

namespace ZypherServer
{
    // Coming back after the server restarts, without typing the password again.
    //
    //   SESSION                   (logged in)     -> SESSION|token     a random token, given once
    //   RESUME|username|token     (not logged in) -> OK|newToken       logged in again + a NEW token
    //   LOGOUT|token              (any time)      -> OK                the token is deleted
    //
    // The app keeps the token only in memory. The server stores only its SHA-256 hash, so a copy of the
    // database is not enough to log in as anyone.
    //
    // Safety rules:
    //   - A token works only ONCE. RESUME deletes it and gives a new one, so a token that was
    //     stolen and already used (a "replay") is worth nothing.
    //   - Logging out deletes the token on the server too, not only in the app.
    //   - A token is valid for SessionDays days at most.
    //   - A password reset deletes all the user's tokens and disconnects them (EndAllSessionsAsync).
    internal partial class Program
    {
        private const int SessionDays = 7;

        private static async Task InitSessionsAsync(MySqlConnection conn)
        {
            await Database.RunSqlAsync(conn, @"
                CREATE TABLE IF NOT EXISTS sessions (
                    token_hash CHAR(64) NOT NULL PRIMARY KEY,
                    username VARCHAR(20) NOT NULL,
                    created_at DATETIME NOT NULL
                );");
        }

        private static string TokenHash(string token)
        {
            return AccountService.Sha256Hex(token).ToLowerInvariant();
        }

        // Makes a new random token for this user, saves its hash and returns the token itself.
        private static async Task<string> SaveNewTokenAsync(MySqlConnection conn, string username)
        {
            // 32 random bytes written as 64 hex characters.
            string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

            // Clean up tokens that are too old anyway.
            using (MySqlCommand old = new MySqlCommand("DELETE FROM sessions WHERE created_at < @old;", conn))
            {
                old.Parameters.AddWithValue("@old", DateTime.UtcNow.AddDays(-SessionDays));
                await old.ExecuteNonQueryAsync();
            }

            using (MySqlCommand ins = new MySqlCommand(
                "INSERT INTO sessions (token_hash, username, created_at) VALUES (@h,@u,@t);", conn))
            {
                ins.Parameters.AddWithValue("@h", TokenHash(token));
                ins.Parameters.AddWithValue("@u", username);
                ins.Parameters.AddWithValue("@t", DateTime.UtcNow);
                await ins.ExecuteNonQueryAsync();
            }
            return token;
        }

        // Deletes one token. Returns how many rows were deleted (0 = the token did not exist).
        private static async Task<int> DeleteTokenAsync(MySqlConnection conn, string token)
        {
            using (MySqlCommand del = new MySqlCommand("DELETE FROM sessions WHERE token_hash=@h;", conn))
            {
                del.Parameters.AddWithValue("@h", TokenHash(token));
                return await del.ExecuteNonQueryAsync();
            }
        }

        // SESSION -> SESSION|token
        private static async Task<string> NewSessionAsync(string username)
        {
            using (MySqlConnection conn = await Database.OpenAsync())
            {
                string token = await SaveNewTokenAsync(conn, username);
                return "SESSION|" + token;
            }
        }

        // RESUME|username|token -> OK|newToken
        private static async Task<AuthResult> ResumeAsync(string username, string token)
        {
            AuthResult again = new AuthResult("ERR|Please log in again", null);
            if (!UsernameRegex.IsMatch(username) || token.Length != 64)
                return again;

            using (MySqlConnection conn = await Database.OpenAsync())
            {
                string owner;
                using (MySqlCommand sel = new MySqlCommand(
                    "SELECT username FROM sessions WHERE token_hash=@h AND created_at >= @old;", conn))
                {
                    sel.Parameters.AddWithValue("@h", TokenHash(token));
                    sel.Parameters.AddWithValue("@old", DateTime.UtcNow.AddDays(-SessionDays));
                    owner = Database.AsText(await sel.ExecuteScalarAsync());
                }

                if (owner == null || !SameName(owner, username))
                    return again;

                // Single use: delete the old token. If it was already deleted a moment ago
                // (two RESUMEs with the same token at the same time), only the first one wins.
                int deleted = await DeleteTokenAsync(conn, token);
                if (deleted == 0)
                    return again;

                string newToken = await SaveNewTokenAsync(conn, owner);

                using (MySqlCommand upd = new MySqlCommand("UPDATE accounts SET last_login=@t WHERE username=@u;", conn))
                {
                    upd.Parameters.AddWithValue("@t", DateTime.UtcNow);
                    upd.Parameters.AddWithValue("@u", owner);
                    await upd.ExecuteNonQueryAsync();
                }
                return new AuthResult("OK|" + newToken, owner);
            }
        }

        // After a password reset: deletes ALL the user's session tokens (no device can come back
        // with RESUME) and closes the connection the user has open right now, if any.
        // The app then sees "Please log in again" and must log in with the new password.
        internal static async Task EndAllSessionsAsync(MySqlConnection conn, string username)
        {
            using (MySqlCommand del = new MySqlCommand("DELETE FROM sessions WHERE username=@u;", conn))
            {
                del.Parameters.AddWithValue("@u", username);
                await del.ExecuteNonQueryAsync();
            }

            ClientSession online = GetClient(username);
            if (online != null)
            {
                Console.WriteLine("[SESSION] Password reset: disconnected " + username);
                online.Close();   // its HandleClientAsync notices and cleans up (RemoveClient)
            }
        }

        // LOGOUT|token -> OK
        // Allowed even before logging in: whoever has the token may throw it away
        // (after the server restarts, the app's new connection is not logged in yet).
        private static async Task<string> LogoutAsync(string token)
        {
            if (token.Length != 64)
                return "OK";

            using (MySqlConnection conn = await Database.OpenAsync())
            {
                await DeleteTokenAsync(conn, token);
            }
            return "OK";
        }
    }
}
