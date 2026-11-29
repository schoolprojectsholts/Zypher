using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using MySqlConnector;

namespace ZypherServer
{
    // Coming back after the server restarts, without typing the password again.
    //
    //   SESSION                   (logged in)     -> SESSION|token     a random token, given once
    //   RESUME|username|token     (not logged in) -> OK                the connection is logged in again
    //
    // The app keeps the token only in memory. The server stores only its SHA-256 hash, so a copy of the
    // database is not enough to log in as anyone. A token is valid for 30 days.
    internal partial class Program
    {
        private const int SessionDays = 30;

        private static async Task InitSessionsAsync(MySqlConnection conn)
        {
            await RunSqlAsync(conn, @"
                CREATE TABLE IF NOT EXISTS sessions (
                    token_hash CHAR(64) NOT NULL PRIMARY KEY,
                    username VARCHAR(20) NOT NULL,
                    created_at DATETIME NOT NULL
                );");
        }

        private static string TokenHash(string token)
        {
            return Sha256Hex(token).ToLowerInvariant();
        }

        // SESSION -> SESSION|token
        private static async Task<string> NewSessionAsync(string username)
        {
            // 32 random bytes written as 64 hex characters.
            string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

            using (MySqlConnection conn = await OpenAsync())
            {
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
            }
            return "SESSION|" + token;
        }

        // RESUME|username|token -> OK
        private static async Task<AuthResult> ResumeAsync(string username, string token)
        {
            AuthResult again = new AuthResult("ERR|Please log in again", null);
            if (!UsernameRegex.IsMatch(username) || token.Length != 64)
                return again;

            using (MySqlConnection conn = await OpenAsync())
            {
                string owner;
                using (MySqlCommand sel = new MySqlCommand(
                    "SELECT username FROM sessions WHERE token_hash=@h AND created_at >= @old;", conn))
                {
                    sel.Parameters.AddWithValue("@h", TokenHash(token));
                    sel.Parameters.AddWithValue("@old", DateTime.UtcNow.AddDays(-SessionDays));
                    owner = AsText(await sel.ExecuteScalarAsync());
                }

                if (owner == null || !SameName(owner, username))
                    return again;

                using (MySqlCommand upd = new MySqlCommand("UPDATE accounts SET last_login=@t WHERE username=@u;", conn))
                {
                    upd.Parameters.AddWithValue("@t", DateTime.UtcNow);
                    upd.Parameters.AddWithValue("@u", owner);
                    await upd.ExecuteNonQueryAsync();
                }
                return new AuthResult("OK", owner);
            }
        }
    }
}
