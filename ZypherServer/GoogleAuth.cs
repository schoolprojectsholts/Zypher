using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using MySqlConnector;

namespace ZypherServer
{
    // "Continue with Google" (OAuth 2.0 with PKCE).
    //   GOOGLEID                                  -> GOOGLEID|clientId   (or ERR if Google is not set up)
    //   GOOGLE|code|codeVerifier|redirectUri      -> OK|username         (and this connection is logged in)
    //
    // The app opens Google's sign-in page in the browser and gets back a one-time code.
    // The server swaps that code for the user's identity, directly with Google over HTTPS (WebRequests.cs),
    // using the "client secret" that only the server knows (it is in secrets.txt).
    internal partial class Program
    {
        private static string GoogleClientId()
        {
            return Secret("GoogleClientId");
        }

        private static string GoogleClientSecret()
        {
            return Secret("GoogleClientSecret");
        }

        private static bool GoogleReady()
        {
            return GoogleClientId() != "" && GoogleClientSecret() != "";
        }

        // The app may only ask Google to send the code back to its own computer (127.0.0.1).
        private static Regex LoopbackRegex = new Regex(@"^http://127\.0\.0\.1:\d{1,5}/$");

        // Adds the column that links an account to a Google account (safe to run every time).
        private static async Task InitGoogleAsync(MySqlConnection conn)
        {
            await Database.AddColumnIfMissingAsync(conn, "accounts", "google_sub", "VARCHAR(64) NULL UNIQUE");

            if (!GoogleReady())
                Console.WriteLine("[SERVER] Google sign-in not set up (GoogleClientId / GoogleClientSecret in secrets.txt).");
        }

        // GOOGLEID -> the public client ID the app needs to open Google's sign-in page.
        private static string GoogleIdReply()
        {
            if (GoogleReady())
                return "GOOGLEID|" + GoogleClientId();
            return "ERR|Google sign-in is not set up on the server";
        }

        // A text field of a JSON object, or "" if it is missing.
        private static string JsonText(JsonElement obj, string name)
        {
            JsonElement value;
            if (obj.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.String)
                return value.GetString();
            return "";
        }

        private static async Task<AuthResult> GoogleLoginAsync(string code, string verifier, string redirectUri)
        {
            AuthResult failed = new AuthResult("ERR|Google sign-in failed, please try again", null);

            if (!GoogleReady())
                return new AuthResult("ERR|Google sign-in is not set up on the server", null);
            if (code.Length == 0 || code.Length > 512 || verifier.Length < 43 || verifier.Length > 128)
                return failed;
            if (!LoopbackRegex.IsMatch(redirectUri))
                return failed;

            // 1. Swap the one-time code for an "ID token", straight from Google.
            Dictionary<string, string> form = new Dictionary<string, string>();
            form["code"] = code;
            form["client_id"] = GoogleClientId();
            form["client_secret"] = GoogleClientSecret();
            form["redirect_uri"] = redirectUri;
            form["grant_type"] = "authorization_code";
            form["code_verifier"] = verifier;   // PKCE: proves we are the app that started the sign-in

            string json;
            try
            {
                HttpResponse response = await HttpsConnection.PostFormAsync("https://oauth2.googleapis.com/token", form);
                json = response.Text;
                if (response.Status != 200)
                {
                    Console.WriteLine("[GOOGLE] Token request failed (" + response.Status + "): " + json);
                    return failed;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[GOOGLE] Could not reach Google: " + ex.Message);
                return new AuthResult("ERR|Could not reach Google", null);
            }

            // 2. Read who the user is. The ID token has 3 parts: header.claims.signature
            //    It came directly from Google over HTTPS, so we only check that it is meant for us,
            //    still valid, and that the email is verified.
            string sub, email, name;
            try
            {
                string idToken;
                using (JsonDocument tokenDoc = JsonDocument.Parse(json))
                {
                    idToken = JsonText(tokenDoc.RootElement, "id_token");
                }
                string[] parts = idToken.Split('.');
                string claimsJson = Encoding.UTF8.GetString(Base64UrlDecode(parts[1]));

                using (JsonDocument claimsDoc = JsonDocument.Parse(claimsJson))
                {
                    JsonElement c = claimsDoc.RootElement;
                    string iss = JsonText(c, "iss");                  // who made the token
                    string aud = JsonText(c, "aud");                  // who the token is for
                    long exp = c.GetProperty("exp").GetInt64();       // when it stops being valid

                    // email_verified can be true or "true".
                    bool emailVerified = false;
                    JsonElement ev;
                    if (c.TryGetProperty("email_verified", out ev))
                    {
                        if (ev.ValueKind == JsonValueKind.True)
                            emailVerified = true;
                        if (ev.ValueKind == JsonValueKind.String && ev.GetString() == "true")
                            emailVerified = true;
                    }

                    bool fromGoogle = iss == "https://accounts.google.com" || iss == "accounts.google.com";
                    bool forUs = aud == GoogleClientId();
                    bool stillValid = DateTimeOffset.FromUnixTimeSeconds(exp) > DateTimeOffset.UtcNow;
                    if (!fromGoogle || !forUs || !stillValid || !emailVerified)
                        return failed;

                    sub = JsonText(c, "sub");                         // Google's id for this person (never changes)
                    email = JsonText(c, "email").ToLowerInvariant();
                    name = JsonText(c, "name");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[GOOGLE] Could not read the token: " + ex.Message);
                return failed;
            }

            if (sub.Length == 0 || sub.Length > 64 || email.Length > 190 || !EmailRegex.IsMatch(email))
                return failed;

            using (MySqlConnection conn = await Database.OpenAsync())
            {
                // 3a. Signed in with this Google account before?
                string username;
                using (MySqlCommand bySub = new MySqlCommand("SELECT username FROM accounts WHERE google_sub=@g;", conn))
                {
                    bySub.Parameters.AddWithValue("@g", sub);
                    username = Database.AsText(await bySub.ExecuteScalarAsync());
                }

                // 3b. A Zypher account with the same (verified) email: link it to Google.
                if (username == null)
                {
                    using (MySqlCommand byEmail = new MySqlCommand("SELECT username FROM accounts WHERE verified=1 AND email=@e;", conn))
                    {
                        byEmail.Parameters.AddWithValue("@e", email);
                        username = Database.AsText(await byEmail.ExecuteScalarAsync());
                    }
                    if (username != null)
                    {
                        using (MySqlCommand link = new MySqlCommand("UPDATE accounts SET google_sub=@g WHERE username=@u;", conn))
                        {
                            link.Parameters.AddWithValue("@g", sub);
                            link.Parameters.AddWithValue("@u", username);
                            await link.ExecuteNonQueryAsync();
                        }
                        Console.WriteLine("[GOOGLE] Linked Google to existing account " + username);
                    }
                }

                // 3c. A new user: create a verified account (Google already checked the email).
                if (username == null)
                {
                    username = await CreateGoogleAccountAsync(conn, email, sub, name);
                    Console.WriteLine("[GOOGLE] New account " + username);
                }

                using (MySqlCommand upd = new MySqlCommand("UPDATE accounts SET last_login=@t WHERE username=@u;", conn))
                {
                    upd.Parameters.AddWithValue("@t", DateTime.UtcNow);
                    upd.Parameters.AddWithValue("@u", username);
                    await upd.ExecuteNonQueryAsync();
                }

                return new AuthResult("OK|" + username, username);
            }
        }

        // Creates an account for a new Google user and returns its username.
        private static async Task<string> CreateGoogleAccountAsync(MySqlConnection conn, string email, string sub, string name)
        {
            // An unfinished sign-up with the same email is in the way: remove it.
            using (MySqlCommand clean = new MySqlCommand("DELETE FROM accounts WHERE verified=0 AND email=@e;", conn))
            {
                clean.Parameters.AddWithValue("@e", email);
                await clean.ExecuteNonQueryAsync();
            }

            string username = await FreeUsernameAsync(conn, email);

            // A random password nobody knows. The user can still set one later with "Forgot password".
            string randomHash = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            string hash, salt;
            AccountService.HashPassword(randomHash, out hash, out salt);

            using (MySqlCommand ins = new MySqlCommand(
                "INSERT INTO accounts (username, email, password_hash, salt, verified, created_at, google_sub) " +
                "VALUES (@u,@e,@h,@s,1,@t,@g);", conn))
            {
                ins.Parameters.AddWithValue("@u", username);
                ins.Parameters.AddWithValue("@e", email);
                ins.Parameters.AddWithValue("@h", hash);
                ins.Parameters.AddWithValue("@s", salt);
                ins.Parameters.AddWithValue("@t", DateTime.UtcNow);
                ins.Parameters.AddWithValue("@g", sub);
                await ins.ExecuteNonQueryAsync();
            }

            // Their name from Google becomes the display name.
            string displayName = CleanText(name, 30);
            if (displayName.Length > 0)
            {
                using (MySqlCommand prof = new MySqlCommand(
                    "INSERT IGNORE INTO profiles (username, display_name, bio, updated_at) VALUES (@u,@d,'',@t);", conn))
                {
                    prof.Parameters.AddWithValue("@u", username);
                    prof.Parameters.AddWithValue("@d", displayName);
                    prof.Parameters.AddWithValue("@t", DateTime.UtcNow);
                    await prof.ExecuteNonQueryAsync();
                }
            }
            return username;
        }

        // Makes a free username from the email: "adam.levi@gmail.com" -> "adamlevi" (or "adamlevi4821" if taken).
        private static async Task<string> FreeUsernameAsync(MySqlConnection conn, string email)
        {
            StringBuilder sb = new StringBuilder();
            string beforeAt = email.Split('@')[0];
            foreach (char ch in beforeAt)
            {
                if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '_')
                    sb.Append(ch);
            }

            string stem = sb.ToString();
            if (stem.Length < 3)
                stem = "user" + stem;
            if (stem.Length > 15)
                stem = stem.Substring(0, 15);

            string candidate = stem;
            for (int i = 0; i < 20; i++)
            {
                using (MySqlCommand check = new MySqlCommand("SELECT COUNT(*) FROM accounts WHERE username=@u;", conn))
                {
                    check.Parameters.AddWithValue("@u", candidate);
                    if (Convert.ToInt32(await check.ExecuteScalarAsync()) == 0)
                        return candidate;
                }
                candidate = stem + RandomNumberGenerator.GetInt32(1000, 100000);
            }
            throw new Exception("Could not find a free username");
        }

        // The parts of the token are "base64url": '-' and '_' instead of '+' and '/', and no '=' at the end.
        private static byte[] Base64UrlDecode(string s)
        {
            s = s.Replace('-', '+').Replace('_', '/');
            if (s.Length % 4 == 2)
                s = s + "==";
            if (s.Length % 4 == 3)
                s = s + "=";
            return Convert.FromBase64String(s);
        }
    }
}
