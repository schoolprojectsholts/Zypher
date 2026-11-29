using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Maui.ApplicationModel;

namespace Zypher
{
    // "Continue with Google" on Windows (OAuth 2.0 with PKCE).
    //
    // 1. Ask our server for the public Google client ID (GOOGLEID).
    // 2. Open a small listening Socket on 127.0.0.1 (this computer only) on a free port.
    // 3. Open Google's sign-in page in the browser. After the user picks an account,
    //    Google sends the browser back to http://127.0.0.1:<port>/?code=...
    // 4. Our socket gets that request, reads the one-time code and shows "you can close this tab".
    // 5. Send the code to our server (GOOGLE|...). The server checks it with Google and logs us in.
    //
    // PKCE: we make a random secret (the "verifier") and send Google only its SHA-256 (the "challenge").
    // Later our server sends the verifier itself. So even if someone stole the code on the way,
    // they couldn't use it without the verifier, which never left this app.
    public static class GoogleSignIn
    {
        // Returns the server's answer: "OK|username" when signed in, otherwise "ERR|reason".
        public static async Task<string> SignInAsync()
        {
            string idReply = await UserSession.Connection.RequestAsync("GOOGLEID");
            if (!idReply.StartsWith("GOOGLEID|"))
                return idReply;
            string clientId = idReply.Substring(9);

            string verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
            string challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            string state = Base64Url(RandomNumberGenerator.GetBytes(16));   // proves the answer belongs to OUR request

            using (Socket listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            {
                listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));   // port 0 = "give me any free port"
                listener.Listen(5);
                IPEndPoint endPoint = (IPEndPoint)listener.LocalEndPoint;
                string redirectUri = "http://127.0.0.1:" + endPoint.Port + "/";

                string url = "https://accounts.google.com/o/oauth2/v2/auth" +
                    "?client_id=" + Uri.EscapeDataString(clientId) +
                    "&redirect_uri=" + Uri.EscapeDataString(redirectUri) +
                    "&response_type=code" +
                    "&scope=" + Uri.EscapeDataString("openid email profile") +
                    "&code_challenge=" + challenge +
                    "&code_challenge_method=S256" +
                    "&state=" + state +
                    "&prompt=select_account";

                await Launcher.Default.OpenAsync(new Uri(url));

                // Wait up to 3 minutes for the browser to come back.
                using (CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3)))
                {
                    try
                    {
                        while (true)
                        {
                            Socket browser = await listener.AcceptAsync(timeout.Token);
                            Dictionary<string, string> query = await ReadRequestQueryAsync(browser, timeout.Token);

                            // The browser sometimes asks for other things too (like /favicon.ico). Ignore those.
                            if (!query.ContainsKey("code") && !query.ContainsKey("error"))
                            {
                                Respond(browser, "404 Not Found", "");
                                continue;
                            }

                            bool ok = query.ContainsKey("code") && query.ContainsKey("state") && query["state"] == state;
                            if (!ok)
                            {
                                Respond(browser, "200 OK", "Sign-in was cancelled. You can close this tab.");
                                return "ERR|Google sign-in was cancelled.";
                            }

                            Respond(browser, "200 OK", "You're signed in. You can close this tab and go back to Zypher.");
                            string code = query["code"];
                            return await UserSession.Connection.RequestAsync("GOOGLE|" + code + "|" + verifier + "|" + redirectUri);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        return "ERR|Google sign-in timed out. Please try again.";
                    }
                }
            }
        }

        // Reads the browser's request ("GET /?code=...&state=... HTTP/1.1" + headers)
        // and returns the part after '?' as name -> value.
        private static async Task<Dictionary<string, string>> ReadRequestQueryAsync(Socket browser, CancellationToken token)
        {
            StringBuilder request = new StringBuilder();
            byte[] buffer = new byte[4096];
            while (request.Length < 16000 && !request.ToString().Contains("\r\n\r\n"))
            {
                int n = await browser.ReceiveAsync(new Memory<byte>(buffer), SocketFlags.None, token);
                if (n == 0)
                    break;
                request.Append(Encoding.ASCII.GetString(buffer, 0, n));
            }

            Dictionary<string, string> result = new Dictionary<string, string>();
            string firstLine = request.ToString().Split("\r\n")[0];   // GET /?code=...&state=... HTTP/1.1
            string[] parts = firstLine.Split(' ');
            if (parts.Length < 2)
                return result;

            int question = parts[1].IndexOf('?');
            if (question < 0)
                return result;

            string[] pairs = parts[1].Substring(question + 1).Split('&');
            foreach (string pair in pairs)
            {
                int equals = pair.IndexOf('=');
                if (equals <= 0)
                    continue;
                string name = pair.Substring(0, equals);
                string value = Uri.UnescapeDataString(pair.Substring(equals + 1).Replace('+', ' '));
                result[name] = value;
            }
            return result;
        }

        // Sends a small web page back to the browser and closes the connection.
        private static void Respond(Socket browser, string status, string message)
        {
            string html = "<!doctype html><html><head><meta charset='utf-8'><title>Zypher</title></head>" +
                "<body style='font-family:Segoe UI,sans-serif;background:#1C1A17;color:#ECE6DC;" +
                "display:flex;align-items:center;justify-content:center;height:100vh;margin:0'>" +
                "<p style='font-size:18px'>" + WebUtility.HtmlEncode(message) + "</p></body></html>";
            byte[] body = Encoding.UTF8.GetBytes(html);
            string headers = "HTTP/1.1 " + status + "\r\n" +
                             "Content-Type: text/html; charset=utf-8\r\n" +
                             "Content-Length: " + body.Length + "\r\n" +
                             "Connection: close\r\n\r\n";
            try
            {
                browser.Send(Encoding.ASCII.GetBytes(headers));
                browser.Send(body);
                browser.Shutdown(SocketShutdown.Both);
                browser.Close();
            }
            catch
            {
                // The browser already left.
            }
        }

        // Base64 that is safe inside a web address: '-' and '_' instead of '+' and '/', no '=' at the end.
        private static string Base64Url(byte[] data)
        {
            return Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
    }
}
