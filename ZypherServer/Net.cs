using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ZypherServer
{
    // Everything that moves bytes between the server and the apps, written with the Socket class.
    //
    // Every connection is encrypted with TLS (SslStream on top of the socket), so nobody who listens
    // to the network can read the commands (LOGIN, the password hash, the session token...).
    //
    // Every message looks the same (inside the TLS encryption):
    //     [4 bytes: the length N][N bytes: the text in UTF-8]
    // TCP is one long stream of bytes with no borders between messages, so the length in front
    // tells the receiver where one message ends and the next one starts.
    //
    // Protection against DoS (someone trying to make the server stop working for everybody):
    //   - the TLS handshake must finish within HandshakeSeconds
    //   - before logging in, a message may be at most 16KB, and the app must send something
    //     at least every LoginWaitSeconds (an app that just connects and waits is closed)
    //   - once a message has started, all of it must arrive within a time limit
    //     (stops "slow" attacks that send one byte at a time to keep the server busy)
    //   - at most MaxConnections apps at once, and at most MaxConnectionsPerIp from one IP address
    //   - sending to an app that stopped reading gives up after SendTimeoutMs, and that app is
    //     disconnected (otherwise it could block messages to everybody else in a group)
    internal partial class Program
    {
        private const int MaxMessageBytes = 8000000;       // after login (a photo is well below this)
        private const int MaxBytesBeforeLogin = 16 * 1024; // LOGIN, REGISTER... are tiny
        private const int HandshakeSeconds = 10;
        private const int LoginWaitSeconds = 300;          // 5 minutes
        private const int MessageSecondsBeforeLogin = 15;
        private const int MessageSecondsAfterLogin = 120;  // a big photo on a slow phone network
        private const int MaxConnections = 500;
        private const int MaxConnectionsPerIp = 20;
        private const int SendTimeoutMs = 20000;           // 20 seconds (enough for a big photo)

        // How many connections are open right now, in total and from every IP address.
        // Every use is inside lock (ConnectionsPerIp).
        private static Dictionary<string, int> ConnectionsPerIp = new Dictionary<string, int>();
        private static int TotalConnections = 0;

        // The server's certificate: proves to the apps that they are talking to THIS server.
        private static X509Certificate2 Certificate;

        // For every connected app: its socket -> the encrypted stream on top of it.
        // Many apps are handled at the same time, so every use of it is inside lock (Streams).
        private static Dictionary<Socket, SslStream> Streams = new Dictionary<Socket, SslStream>();

        // =================== THE CERTIFICATE ===================

        // Loads server.pfx (the certificate and its private key). The first time, it is created.
        // It is kept next to secrets.txt, and like secrets.txt it must never be uploaded to Git.
        private static void LoadCertificate()
        {
            string folder = SecretsFolder;
            if (folder == null)
                folder = AppContext.BaseDirectory;
            string path = Path.Combine(folder, "server.pfx");

            if (!File.Exists(path))
            {
                // A "self-signed" certificate: the server signs it itself (no certificate company).
                // The apps remember its fingerprint the first time they connect (see ChatClient.cs).
                using (RSA rsa = RSA.Create(2048))
                {
                    CertificateRequest request = new CertificateRequest("CN=ZypherServer", rsa,
                        HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                    using (X509Certificate2 made = request.CreateSelfSigned(
                        DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5)))
                    {
                        File.WriteAllBytes(path, made.Export(X509ContentType.Pfx));
                    }
                }
                Console.WriteLine("[TLS] Created a new certificate: " + path);
            }

            Certificate = X509CertificateLoader.LoadPkcs12FromFile(path, null);
            // Printed in groups of 8 - the app shows it the same way on the first connection, to compare.
            string fingerprint = Certificate.GetCertHashString(HashAlgorithmName.SHA256);
            StringBuilder grouped = new StringBuilder();
            for (int i = 0; i < fingerprint.Length; i++)
            {
                if (i > 0 && i % 8 == 0)
                    grouped.Append(' ');
                grouped.Append(fingerprint[i]);
            }
            Console.WriteLine("[TLS] Certificate fingerprint: " + grouped.ToString());
        }

        // =================== LISTENING ===================

        // Creates the listening socket: bind it to the port on every network card, then listen.
        private static Socket CreateListener(int port)
        {
            Socket listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Any, port));
            listener.Listen(100);   // up to 100 apps may wait in line to be accepted
            return listener;
        }

        // Settings for every new socket:
        //   SendTimeout - a send that can't finish in time throws an error instead of waiting forever.
        //   KeepAlive   - the system checks now and then that the other side is still there,
        //                 so a phone that vanished (no "goodbye") is noticed and cleaned up.
        private static void PrepareSocket(Socket socket)
        {
            try
            {
                socket.SendTimeout = SendTimeoutMs;
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            }
            catch (Exception ex)
            {
                Console.WriteLine("[SERVER] Could not set the socket options: " + ex.Message);
            }
        }

        // Counts a new connection. Returns false (and counts nothing) if there are already too many.
        private static bool TryAddConnection(string ip)
        {
            lock (ConnectionsPerIp)
            {
                int fromThisIp = 0;
                if (ConnectionsPerIp.ContainsKey(ip))
                    fromThisIp = ConnectionsPerIp[ip];

                if (TotalConnections >= MaxConnections || fromThisIp >= MaxConnectionsPerIp)
                    return false;

                ConnectionsPerIp[ip] = fromThisIp + 1;
                TotalConnections++;
                return true;
            }
        }

        // Called when a counted connection closes.
        private static void RemoveConnection(string ip)
        {
            lock (ConnectionsPerIp)
            {
                if (!ConnectionsPerIp.ContainsKey(ip))
                    return;

                int left = ConnectionsPerIp[ip] - 1;
                if (left <= 0)
                    ConnectionsPerIp.Remove(ip);
                else
                    ConnectionsPerIp[ip] = left;
                TotalConnections--;
            }
        }

        // The TLS "handshake" with a new app: the server shows its certificate and both sides agree on keys.
        // Returns false if it failed (for example an old app without TLS, or a wrong certificate).
        private static async Task<bool> StartTlsAsync(Socket socket)
        {
            // false = closing the stream does not close the socket (CloseSocket closes it).
            SslStream tls = new SslStream(new NetworkStream(socket, false), false);

            SslServerAuthenticationOptions options = new SslServerAuthenticationOptions();
            options.ServerCertificate = Certificate;
            options.ClientCertificateRequired = false;
            options.CertificateRevocationCheckMode = X509RevocationMode.NoCheck;

            try
            {
                // An app that starts the handshake and then stays silent is dropped after HandshakeSeconds.
                using (CancellationTokenSource timer = new CancellationTokenSource(TimeSpan.FromSeconds(HandshakeSeconds)))
                {
                    await tls.AuthenticateAsServerAsync(options, timer.Token);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[TLS] Handshake failed: " + ex.Message);
                tls.Dispose();
                return false;
            }

            lock (Streams)
            {
                Streams[socket] = tls;
            }
            return true;
        }

        // The encrypted stream of a socket, or null if it has none (yet).
        private static SslStream StreamOf(Socket socket)
        {
            lock (Streams)
            {
                if (Streams.ContainsKey(socket))
                    return Streams[socket];
                return null;
            }
        }

        // =================== READING AND SENDING ===================

        // Reads one whole message. Returns null when the connection should end:
        // the other side closed it, the message is too big, or it took too long.
        // loggedIn decides which limits are used (before login they are much stricter).
        private static async Task<string> ReadMessageAsync(Socket socket, bool loggedIn)
        {
            SslStream stream = StreamOf(socket);
            if (stream == null)
                return null;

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
                    Console.WriteLine("[LIMIT] Message too big (" + messageLength + " bytes), closing the connection");
                    return null;
                }

                // 2. The text itself - all of it must arrive within messageSeconds.
                byte[] messageBuffer = new byte[messageLength];
                using (CancellationTokenSource timer = new CancellationTokenSource(TimeSpan.FromSeconds(messageSeconds)))
                {
                    ok = await ReceiveExactAsync(stream, messageBuffer, messageLength, timer.Token);
                }
                if (!ok)
                    return null;

                return Encoding.UTF8.GetString(messageBuffer);
            }
            catch (OperationCanceledException)
            {
                Console.WriteLine("[LIMIT] Connection was too slow or silent, closing it");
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

        // Sends one message: the length and the text together in one array.
        // The lock makes sure two threads sending to the same app can't mix their bytes together.
        // (Sending is quick, so this method does its work right away and returns a finished Task.)
        private static Task SendMessageAsync(Socket socket, string message)
        {
            SslStream stream = StreamOf(socket);
            if (stream == null)
                throw new IOException("This app is not connected");

            byte[] text = Encoding.UTF8.GetBytes(message);
            byte[] length = BitConverter.GetBytes(text.Length);

            byte[] packet = new byte[4 + text.Length];
            Array.Copy(length, 0, packet, 0, 4);
            Array.Copy(text, 0, packet, 4, text.Length);

            try
            {
                lock (socket)
                {
                    stream.Write(packet, 0, packet.Length);   // SslStream encrypts the bytes before they go out
                    stream.Flush();
                }
            }
            catch
            {
                // The send failed or took longer than SendTimeoutMs: this app is stuck or gone.
                // After a failed write the TLS stream can't be used any more, so close the connection
                // (its HandleClientAsync then cleans up), and let the caller know it failed.
                CloseSocket(socket);
                throw;
            }
            return Task.CompletedTask;
        }

        // Closes a connection: the encrypted stream, then Shutdown (tells the other side we are done)
        // and Close (frees the socket).
        private static void CloseSocket(Socket socket)
        {
            SslStream stream = null;
            lock (Streams)
            {
                if (Streams.ContainsKey(socket))
                {
                    stream = Streams[socket];
                    Streams.Remove(socket);
                }
            }
            if (stream != null)
            {
                try
                {
                    stream.Dispose();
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
