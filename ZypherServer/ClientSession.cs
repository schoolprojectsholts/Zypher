using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ZypherServer
{
    // ONE connected app. The server makes one ClientSession object for every app that connects,
    // and keeps everything about that connection inside it:
    //   - the socket and the encrypted TLS stream on top of it
    //   - the app's IP address (for the limits in RateLimits.cs)
    //   - who is logged in on it (Username, null until the login succeeds)
    // and the actions on it: the TLS handshake, reading a message, sending a message and closing.
    //
    // Every message looks the same (inside the TLS encryption):
    //     [4 bytes: the length N][N bytes: the text in UTF-8]
    // TCP is one long stream of bytes with no borders between messages, so the length in front
    // tells the receiver where one message ends and the next one starts.
    //
    // Limits against DoS (someone trying to make the server stop working for everybody):
    //   - the TLS handshake must finish within HandshakeSeconds
    //   - before logging in, a message may be at most 16KB, and the app must send something
    //     at least every LoginWaitSeconds (an app that just connects and waits is closed)
    //   - once a message has started, all of it must arrive within a time limit
    //     (stops "slow" attacks that send one byte at a time to keep the server busy)
    //   - the memory for a message is NOT reserved by the length the app claims: the text is read in
    //     pieces of 64KB, so an app that says "8MB is coming" and sends nothing costs almost no memory
    //   - sending has a time limit too, so one stuck app can't hold up the server
    internal class ClientSession
    {
        private const int MaxMessageBytes = 8000000;       // after login (a photo is well below this)
        private const int ChunkBytes = 64 * 1024;          // a message is read in pieces of this size
        private const int SendSeconds = 20;                // an app that can't take a message within this is dropped
        private const int MaxBytesBeforeLogin = 16 * 1024; // LOGIN, REGISTER... are tiny
        private const int HandshakeSeconds = 10;
        private const int LoginWaitSeconds = 300;          // 5 minutes
        private const int MessageSecondsBeforeLogin = 15;
        private const int MessageSecondsAfterLogin = 120;  // a big photo on a slow phone network

        private Socket socket;
        private SslStream tls;                         // null until the handshake succeeded
        // Only one send at a time, so two sends to this app can't mix their bytes.
        // (lock can't be used around await; a SemaphoreSlim can.)
        private SemaphoreSlim sendLock = new SemaphoreSlim(1, 1);
        private object closeLock = new object();       // only one thread closes it
        private bool closed;

        // The app's IP address, for example "192.168.1.20".
        public string Ip { get; }

        // Who is logged in on this connection (null = nobody yet).
        public string Username { get; set; }

        public bool IsLoggedIn
        {
            get { return Username != null; }
        }

        public ClientSession(Socket socket)
        {
            this.socket = socket;
            Ip = IpOf(socket);
        }

        // For the console: the username, or the IP before login.
        public override string ToString()
        {
            if (Username != null)
                return Username;
            return Ip;
        }

        private static string IpOf(Socket socket)
        {
            try
            {
                IPEndPoint remote = socket.RemoteEndPoint as IPEndPoint;
                if (remote != null)
                    return remote.Address.ToString();
            }
            catch
            {
            }
            return "unknown";
        }

        // =================== TLS ===================

        // The TLS "handshake": the server shows its certificate and both sides agree on keys.
        // Returns false if it failed (for example an old app without TLS, or it stayed silent).
        public async Task<bool> StartTlsAsync(X509Certificate2 certificate)
        {
            // false = closing the stream does not close the socket (Close() closes it).
            SslStream stream = new SslStream(new NetworkStream(socket, false), false);

            SslServerAuthenticationOptions options = new SslServerAuthenticationOptions();
            options.ServerCertificate = certificate;
            options.ClientCertificateRequired = false;
            options.CertificateRevocationCheckMode = X509RevocationMode.NoCheck;
            // Only the modern TLS versions, like the app: older ones (SSL 3, TLS 1.0, 1.1) have known weaknesses.
            options.EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;

            try
            {
                using (CancellationTokenSource timer = new CancellationTokenSource(TimeSpan.FromSeconds(HandshakeSeconds)))
                {
                    await stream.AuthenticateAsServerAsync(options, timer.Token);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[TLS] Handshake failed: " + ex.Message);
                stream.Dispose();
                return false;
            }

            tls = stream;
            return true;
        }

        // =================== READING ===================

        // Reads one whole message. Returns null when the connection should end:
        // the other side closed it, the message is too big, or it took too long.
        // Before login the limits are much stricter.
        public async Task<string> ReadMessageAsync()
        {
            SslStream stream = tls;
            if (stream == null)
                return null;

            bool loggedIn = IsLoggedIn;
            int maxBytes = MaxMessageBytes;
            int messageSeconds = MessageSecondsAfterLogin;
            if (!loggedIn)
            {
                maxBytes = MaxBytesBeforeLogin;
                messageSeconds = MessageSecondsBeforeLogin;
            }

            try
            {
                // 1. The length (4 bytes).
                //    After login an app may stay quiet for as long as it wants (waiting for messages).
                //    Before login it must send something within LoginWaitSeconds.
                byte[] lengthBuffer = new byte[4];
                bool ok;
                if (loggedIn)
                {
                    ok = await ReceiveExactAsync(stream, lengthBuffer, 4, CancellationToken.None);
                }
                else
                {
                    using (CancellationTokenSource timer = new CancellationTokenSource(TimeSpan.FromSeconds(LoginWaitSeconds)))
                    {
                        ok = await ReceiveExactAsync(stream, lengthBuffer, 4, timer.Token);
                    }
                }
                if (!ok)
                    return null;

                int messageLength = BitConverter.ToInt32(lengthBuffer, 0);
                if (messageLength < 0 || messageLength > maxBytes)
                {
                    Console.WriteLine("[LIMIT] Message too big (" + messageLength + " bytes) from " + this + ", closing the connection");
                    return null;
                }

                // 2. The text itself - all of it must arrive within messageSeconds.
                //    Read in pieces: the memory grows only as the bytes really arrive.
                MemoryStream message = new MemoryStream();
                byte[] chunk = new byte[Math.Min(ChunkBytes, Math.Max(messageLength, 1))];
                using (CancellationTokenSource timer = new CancellationTokenSource(TimeSpan.FromSeconds(messageSeconds)))
                {
                    int left = messageLength;
                    while (left > 0)
                    {
                        int size = Math.Min(chunk.Length, left);
                        ok = await ReceiveExactAsync(stream, chunk, size, timer.Token);
                        if (!ok)
                            return null;
                        message.Write(chunk, 0, size);
                        left = left - size;
                    }
                }

                return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            }
            catch (OperationCanceledException)
            {
                Console.WriteLine("[LIMIT] " + this + " was too slow or silent, closing the connection");
                return null;
            }
        }

        // ReadAsync may give back fewer bytes than we asked for, so we keep reading until we have all of them.
        // ReadAsync returning 0 means the other side closed the connection.
        // If the timer runs out first, ReadAsync throws OperationCanceledException.
        private static async Task<bool> ReceiveExactAsync(Stream stream, byte[] buffer, int count, CancellationToken timer)
        {
            int total = 0;
            while (total < count)
            {
                int received = await stream.ReadAsync(buffer, total, count - total, timer);
                if (received == 0)
                    return false;
                total = total + received;
            }
            return true;
        }

        // =================== SENDING ===================

        // Sends one message: the length and the text together in one array.
        // WriteAsync doesn't block a thread while the bytes go out, and it has a time limit:
        // an app that doesn't take the message within SendSeconds is stuck, so it is disconnected.
        public async Task SendAsync(string message)
        {
            SslStream stream = tls;
            if (stream == null || closed)
                throw new IOException("This app is not connected");

            byte[] text = Encoding.UTF8.GetBytes(message);
            byte[] length = BitConverter.GetBytes(text.Length);

            byte[] packet = new byte[4 + text.Length];
            Array.Copy(length, 0, packet, 0, 4);
            Array.Copy(text, 0, packet, 4, text.Length);

            await sendLock.WaitAsync();
            try
            {
                using (CancellationTokenSource timer = new CancellationTokenSource(TimeSpan.FromSeconds(SendSeconds)))
                {
                    await stream.WriteAsync(packet, 0, packet.Length, timer.Token);   // SslStream encrypts the bytes before they go out
                    await stream.FlushAsync(timer.Token);
                }
            }
            catch
            {
                // The send failed or took too long: this app is stuck or gone.
                // After a failed write the TLS stream can't be used any more, so close the connection
                // (its HandleClientAsync then cleans up), and let the caller know it failed.
                Close();
                throw;
            }
            finally
            {
                sendLock.Release();
            }
        }

        // =================== CLOSING ===================

        // Closes the encrypted stream, then Shutdown (tells the other side we are done) and Close
        // (frees the socket). Safe to call more than once, and from any thread.
        public void Close()
        {
            lock (closeLock)
            {
                if (closed)
                    return;
                closed = true;
            }

            if (tls != null)
            {
                try
                {
                    tls.Dispose();
                }
                catch
                {
                }
            }
            try
            {
                socket.Shutdown(SocketShutdown.Both);
            }
            catch
            {
            }
            try
            {
                socket.Close();
            }
            catch
            {
            }
        }
    }
}
