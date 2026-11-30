using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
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
    internal partial class Program
    {
        private const int MaxMessageBytes = 8000000;   // refuse crazy sizes (a photo is well below this)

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
            Console.WriteLine("[TLS] Certificate fingerprint: " + Certificate.GetCertHashString(HashAlgorithmName.SHA256));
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

        // The TLS "handshake" with a new app: the server shows its certificate and both sides agree on keys.
        // Returns false if it failed (for example an old app without TLS, or a wrong certificate).
        private static async Task<bool> StartTlsAsync(Socket socket)
        {
            // false = closing the stream does not close the socket (CloseSocket closes it).
            SslStream tls = new SslStream(new NetworkStream(socket, false), false);
            try
            {
                await tls.AuthenticateAsServerAsync(Certificate, false, false);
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

        // Reads one whole message. Returns null when the other side closed the connection.
        private static async Task<string> ReadMessageAsync(Socket socket)
        {
            SslStream stream = StreamOf(socket);
            if (stream == null)
                return null;

            // 1. The length (4 bytes).
            byte[] lengthBuffer = new byte[4];
            bool ok = await ReceiveExactAsync(stream, lengthBuffer, 4);
            if (!ok)
                return null;

            int messageLength = BitConverter.ToInt32(lengthBuffer, 0);
            if (messageLength < 0 || messageLength > MaxMessageBytes)
                return null;

            // 2. The text itself.
            byte[] messageBuffer = new byte[messageLength];
            ok = await ReceiveExactAsync(stream, messageBuffer, messageLength);
            if (!ok)
                return null;

            return Encoding.UTF8.GetString(messageBuffer);
        }

        // ReadAsync may give back fewer bytes than we asked for, so we keep reading until we have all of them.
        // ReadAsync returning 0 means the other side closed the connection.
        private static async Task<bool> ReceiveExactAsync(Stream stream, byte[] buffer, int count)
        {
            int total = 0;
            while (total < count)
            {
                int received = await stream.ReadAsync(buffer, total, count - total);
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

            lock (socket)
            {
                stream.Write(packet, 0, packet.Length);   // SslStream encrypts the bytes before they go out
                stream.Flush();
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
