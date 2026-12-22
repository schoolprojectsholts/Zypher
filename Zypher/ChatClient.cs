using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Maui.Storage;

namespace Zypher
{
    // The connection from the app to the ZypherServer, using the Socket class.
    // The connection is encrypted with TLS (SslStream on top of the socket), like on the server (Net.cs).
    // Every message is [4-byte length][UTF-8 text], exactly like on the server (Net.cs).
    //
    // There are two kinds of lines:
    //   - "Requests": we send one command and get exactly one answer back (RequestAsync).
    //   - "Chat lines" (MSG|..., HIST|..., TYP|...): they arrive by themselves, whenever the server wants,
    //     and are handed to the chat screens.
    public class ChatClient
    {
        // The server's address. It can be changed on the login page ("Server: ... Change"),
        // and is saved on this device (Preferences), so it is typed only once.
        //   "127.0.0.1" = the server runs on the SAME computer as the app (the default).
        //   Android emulator: "10.0.2.2". A real phone: the server computer's IP address (ipconfig).
        private const string ServerIpKey = "zypher_server_ip";
        public string ServerIp { get; private set; } = Preferences.Get(ServerIpKey, "127.0.0.1");
        public int ServerPort { get; set; } = 5000;

        // True if the text can be a server address: an IP address (like 192.168.1.20) or a computer name.
        public static bool IsValidServerAddress(string address)
        {
            if (string.IsNullOrWhiteSpace(address) || address.Length > 100)
                return false;
            return Uri.CheckHostName(address) != UriHostNameType.Unknown;
        }

        // Changes the server address and saves it. The open connection (to the old address) is closed,
        // so the next request connects to the new one.
        public void SetServerIp(string address)
        {
            Disconnect();
            ServerIp = address;
            Preferences.Set(ServerIpKey, address);
        }

        private Socket socket;
        private SslStream tls;   // the encrypted stream on top of the socket

        // About the server's certificate in the last TLS handshake (set by CheckServerCertificate):
        private string seenFingerprint;      // the fingerprint the server showed
        private bool certificateRejected;    // we refused it because it is not the trusted one
        private bool certificateChanged;     // ...and a DIFFERENT one was trusted before

        // Asks the user whether to trust a server certificate: (fingerprint, changed) -> yes/no.
        // Set by App.xaml.cs, because only the screens can show a question.
        public Func<string, bool, Task<bool>> AskToTrustCertificate;

        // Only one request at a time: we must know which answer belongs to which request.
        // (A SemaphoreSlim with 1 place works like lock, but it can be used around await.)
        private SemaphoreSlim requestLock = new SemaphoreSlim(1, 1);

        // The answer we are waiting for. TaskCompletionSource = a Task that we finish ourselves:
        // RequestAsync waits on it, and the listening loop finishes it when the answer arrives.
        private TaskCompletionSource<string> pendingReply;

        // Chat lines that arrive while no chat screen is listening are kept in this queue
        // and handed over as soon as a screen starts listening.
        private object chatLock = new object();
        private Action<string> chatHandler;     // the method that gets each chat line
        private Queue<string> backlog = new Queue<string>();

        public bool IsConnected
        {
            get { return socket != null && socket.Connected && tls != null; }
        }

        // Raised when the server closes the connection unexpectedly.
        public event Action Disconnected;

        // Raised when the server closed the connection because the same user logged in somewhere else
        // (the server sent KICKED). Then the app must NOT reconnect by itself, it logs out.
        public event Action Kicked;

        // =================== REQUESTS ===================

        // Sends one command, waits for the server's answer, and returns it.
        // Throws if the server can't be reached or doesn't answer in 15 seconds.
        public async Task<string> RequestAsync(string command)
        {
            await requestLock.WaitAsync();
            try
            {
                await EnsureConnectedAsync();

                TaskCompletionSource<string> reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                pendingReply = reply;

                Write(command);

                // Wait for whichever comes first: the answer, or 15 seconds.
                Task timer = Task.Delay(15000);
                Task first = await Task.WhenAny(reply.Task, timer);
                if (first == timer)
                {
                    // The answer may still come later - and then it would be taken as the answer
                    // to the NEXT request, and every answer after it would be one step behind.
                    // So we close this connection: a late answer can never arrive on it.
                    // (The next request opens a new connection. After login, LocalNet notices the
                    // lost connection and logs in again by itself with the session token.)
                    DropConnection();
                    throw new TimeoutException("The server did not respond.");
                }

                string answer = reply.Task.Result;
                if (answer == null)
                    throw new IOException("Connection to the server was lost.");
                return answer;
            }
            finally
            {
                pendingReply = null;
                requestLock.Release();
            }
        }

        // Turns "ERR|Some reason" into "Some reason", for showing to the user.
        public static string ErrorText(string reply)
        {
            if (reply != null && reply.StartsWith("ERR|"))
                return reply.Substring(4);
            return "Unexpected response from the server.";
        }

        // =================== LINES WITHOUT AN ANSWER ===================

        // Sends a message to one chat.
        public async Task SendChatAsync(int conversationId, string text)
        {
            await EnsureConnectedAsync();
            Write("MSG|" + conversationId + "|" + text);
        }

        // Sends a line that gets no answer (typing, read, drawing...).
        public async Task SendLineAsync(string line)
        {
            // While the server is down these small signals are skipped
            // (and they must not reach a new, not-yet-logged-in connection before RESUME does).
            if (LocalNet.Offline)
                return;
            await EnsureConnectedAsync();
            Write(line);
        }

        // The chat screen calls this when it appears. Lines that arrived earlier are delivered first.
        public void AttachChatHandler(Action<string> handler)
        {
            lock (chatLock)
            {
                while (backlog.Count > 0)
                    handler(backlog.Dequeue());
                chatHandler = handler;
            }
        }

        public void DetachChatHandler()
        {
            lock (chatLock)
            {
                chatHandler = null;
            }
        }

        // Hands a line to the chat screens as if the server had sent it.
        // Used in local network mode (LocalNet.cs), when messages come straight from another app.
        public void InjectLine(string line)
        {
            DeliverChatLine(line);
        }

        private void DeliverChatLine(string line)
        {
            // KEYS|chat : this chat's keys changed (a member left, or somebody gave me a key).
            // Ask the server again before the next message is encrypted, so the old key is never used.
            if (line.StartsWith("KEYS|"))
            {
                int conv;
                if (int.TryParse(line.Substring(5), out conv))
                    ChatCrypto.ForgetChat(conv);
            }

            lock (chatLock)
            {
                if (chatHandler == null)
                    backlog.Enqueue(line);
                else
                    chatHandler(line);
            }
        }

        // =================== THE CONNECTION ===================

        private async Task EnsureConnectedAsync()
        {
            if (IsConnected)
                return;

            Disconnect();
            await SecureSettings.LoadAsync();   // the trusted fingerprint lives there (SecureSettings.cs)

            Socket newSocket = null;
            SslStream newTls = null;
            bool askedUser = false;

            while (true)
            {
                newSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                await newSocket.ConnectAsync(ServerIp, ServerPort);

                // The TLS handshake: the server shows its certificate, CheckServerCertificate decides if we trust it,
                // and both sides agree on the keys. From here on everything is encrypted.
                newTls = new SslStream(new NetworkStream(newSocket, false), false);
                SslClientAuthenticationOptions options = new SslClientAuthenticationOptions();
                options.TargetHost = "ZypherServer";
                options.RemoteCertificateValidationCallback = CheckServerCertificate;
                // Only the modern TLS versions. Older ones (SSL 3, TLS 1.0, 1.1) have known weaknesses,
                // so an attacker in the middle can't push the connection down to them.
                options.EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
                seenFingerprint = null;
                certificateRejected = false;
                certificateChanged = false;
                try
                {
                    await newTls.AuthenticateAsClientAsync(options);
                    break;   // connected
                }
                catch
                {
                    newTls.Dispose();
                    newSocket.Close();

                    // Any other problem (server down, an old server without TLS...): just report it.
                    if (!certificateRejected || seenFingerprint == null)
                        throw;

                    // A certificate we don't trust (yet). The question can't be asked in the middle of the
                    // handshake, so we stopped it, ask the user now, and if they agree - connect again.
                    if (askedUser || AskToTrustCertificate == null)
                        throw new IOException("The server's certificate was not approved.");
                    askedUser = true;

                    bool trust = await AskToTrustCertificate(seenFingerprint, certificateChanged);
                    if (!trust)
                    {
                        if (certificateChanged)
                            throw new IOException("The server's certificate changed. Somebody may be in the middle.");
                        throw new IOException("The server's certificate was not approved.");
                    }
                    SecureSettings.Set(CertificateKey(), seenFingerprint);
                    // and around the loop again: this time the certificate is trusted
                }
            }

            socket = newSocket;
            tls = newTls;

            Task listening = ListenForMessagesAsync(newSocket, newTls);   // runs in the background
        }

        // "Trust on first use" (like SSH), with the user's approval:
        // the first time we connect to a server, the user is shown the fingerprint (SHA-256) of its certificate,
        // compares it with the one printed in the server's console, and approves it. We remember it, and every
        // later connection must show the same certificate. If it is different, somebody may be pretending
        // to be the server (a man in the middle), so the user is warned before anything is sent.
        private bool CheckServerCertificate(object sender, X509Certificate certificate, X509Chain chain, SslPolicyErrors errors)
        {
            if (certificate == null)
                return false;

            string fingerprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
            string saved = SecureSettings.Get(CertificateKey());   // protected storage, not Preferences
            seenFingerprint = fingerprint;

            if (saved == fingerprint)
                return true;

            // Not trusted (yet): EnsureConnectedAsync will ask the user.
            certificateRejected = true;
            certificateChanged = saved != "";
            return false;
        }

        // Where the trusted fingerprint of this server address is saved.
        private string CertificateKey()
        {
            return "zypher_server_cert_" + ServerIp;
        }

        // A fingerprint in groups of 8 characters (easier to compare by eye), the same way the server prints it.
        public static string GroupFingerprint(string fingerprint)
        {
            StringBuilder grouped = new StringBuilder();
            for (int i = 0; i < fingerprint.Length; i++)
            {
                if (i > 0 && i % 8 == 0)
                    grouped.Append(' ');
                grouped.Append(fingerprint[i]);
            }
            return grouped.ToString();
        }

        // Sends one message: the length and the text together.
        // lock: two parts of the app sending at the same moment can't mix their bytes together.
        private void Write(string message)
        {
            Socket current = socket;
            SslStream stream = tls;
            if (current == null || stream == null)
                throw new IOException("Not connected.");

            byte[] text = Encoding.UTF8.GetBytes(message);
            byte[] length = BitConverter.GetBytes(text.Length);
            byte[] packet = new byte[4 + text.Length];
            Array.Copy(length, 0, packet, 0, 4);
            Array.Copy(text, 0, packet, 4, text.Length);

            lock (current)
            {
                stream.Write(packet, 0, packet.Length);   // SslStream encrypts the bytes before they go out
                stream.Flush();
            }
        }

        // Closes the socket but leaves it in 'socket', so ListenForMessagesAsync sees that the connection
        // was lost (and raises Disconnected), just like when the server goes down.
        private void DropConnection()
        {
            Socket current = socket;
            if (current == null)
                return;

            try
            {
                current.Shutdown(SocketShutdown.Both);
            }
            catch
            {
            }
            try
            {
                current.Close();
            }
            catch
            {
            }
        }

        // Runs for as long as the connection is open: reads every line the server sends.
        private async Task ListenForMessagesAsync(Socket mySocket, SslStream myTls)
        {
            bool kickedOut = false;
            try
            {
                while (true)
                {
                    string message = await ReadMessageAsync(myTls);
                    if (message == null)
                        break;   // the server closed the connection

                    if (message.StartsWith("KICKED|"))
                    {
                        kickedOut = true;   // the server will close the connection right after this
                    }
                    else if (IsChatLine(message))
                    {
                        DeliverChatLine(message);
                    }
                    else
                    {
                        // It is the answer to the request that is waiting.
                        TaskCompletionSource<string> waiting = pendingReply;
                        if (waiting != null)
                            waiting.TrySetResult(message);
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[ChatClient] Listen error: " + ex.Message);
            }
            finally
            {
                // Wake up a request that is still waiting (null = "the connection was lost").
                TaskCompletionSource<string> waiting = pendingReply;
                if (waiting != null)
                    waiting.TrySetResult(null);

                // Only report it if this is still the current connection
                // (Disconnect() clears 'socket' first, so a planned disconnect stays quiet).
                bool current = mySocket == socket;
                if (current)
                {
                    // The server closed it (for example an idle connection before login):
                    // forget it, so the next request opens a new connection by itself.
                    socket = null;
                    try
                    {
                        mySocket.Close();
                    }
                    catch
                    {
                    }
                }
                if (current && kickedOut)
                {
                    if (Kicked != null)
                        Kicked();
                }
                else if (current && Disconnected != null)
                {
                    Disconnected();
                }
            }
        }

        // The lines that start with these words are chat lines. Every other line is an answer to a request.
        private static string[] ChatLineStarts =
        {
            "MSG|", "HIST|", "NEW|", "IMG|", "HISTIMG|", "HISTPHOTO|", "GIF|", "HISTGIF|",
            "TYP|", "SEEN|", "DEL|", "GONE|", "GUPD|", "KEYS|", "ONCE|", "HISTONCE|",
            "VIEWED|", "TTL|", "RMD|", "POLL|", "HISTPOLL|", "PVOTE|", "SENDERR|"
        };

        private static bool IsChatLine(string message)
        {
            foreach (string start in ChatLineStarts)
            {
                if (message.StartsWith(start))
                    return true;
            }
            return false;
        }

        // Reads one whole message: 4 bytes of length, then the text. null = the connection closed.
        private static async Task<string> ReadMessageAsync(Stream from)
        {
            byte[] lengthBuffer = new byte[4];
            if (!await ReceiveExactAsync(from, lengthBuffer, 4))
                return null;

            int messageLength = BitConverter.ToInt32(lengthBuffer, 0);
            if (messageLength < 0 || messageLength > 8000000)
                return null;

            byte[] messageBuffer = new byte[messageLength];
            if (!await ReceiveExactAsync(from, messageBuffer, messageLength))
                return null;

            return Encoding.UTF8.GetString(messageBuffer);
        }

        // ReadAsync may give fewer bytes than asked for, so keep going. 0 means the server closed the connection.
        private static async Task<bool> ReceiveExactAsync(Stream from, byte[] buffer, int count)
        {
            int total = 0;
            while (total < count)
            {
                int received = await from.ReadAsync(buffer, total, count - total);
                if (received == 0)
                    return false;
                total = total + received;
            }
            return true;
        }

        public void Disconnect()
        {
            Socket old = socket;
            SslStream oldTls = tls;
            socket = null;
            tls = null;

            if (oldTls != null)
            {
                try
                {
                    oldTls.Dispose();
                }
                catch
                {
                }
            }

            if (old != null)
            {
                try
                {
                    old.Shutdown(SocketShutdown.Both);
                }
                catch
                {
                }
                try
                {
                    old.Close();
                }
                catch
                {
                }
            }

            lock (chatLock)
            {
                backlog.Clear();
            }
        }
    }
}
