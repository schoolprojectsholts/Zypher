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
    // The server's side of the network, written with the Socket class: the TLS certificate,
    // the listening socket, the settings of every new socket and how many connections are open.
    // Reading and sending on ONE connection is in ClientSession.cs.
    //
    // Every connection is encrypted with TLS (SslStream on top of the socket), so nobody who listens
    // to the network can read the commands (LOGIN, the password hash, the session token...).
    //
    // Protection against DoS (someone trying to make the server stop working for everybody):
    //   - the limits on one connection (handshake time, message size and time): ClientSession.cs
    //   - at most MaxConnections apps at once, and at most MaxConnectionsPerIp from one IP address
    //   - sending to an app that stopped reading gives up after SendTimeoutMs, and that app is
    //     disconnected (otherwise it could block messages to everybody else in a group)
    internal partial class Program
    {
        private const int MaxConnections = 500;
        private const int MaxConnectionsPerIp = 20;
        private const int SendTimeoutMs = 20000;           // 20 seconds (enough for a big photo)

        // How many connections are open right now, in total and from every IP address.
        // Every use is inside lock (ConnectionsPerIp).
        private static Dictionary<string, int> ConnectionsPerIp = new Dictionary<string, int>();
        private static int TotalConnections = 0;

        // The server's certificate: proves to the apps that they are talking to THIS server.
        private static X509Certificate2 Certificate;

        // =================== THE CERTIFICATE ===================

        // Loads server.pfx (the certificate and its private key). The first time, it is created.
        // It is kept next to secrets.txt, and like secrets.txt it must never be uploaded to Git.
        // The file is locked with a password (CertPassword in secrets.txt), so a copy of the file
        // alone is not enough to pretend to be this server.
        // Returns false if CertPassword is missing or wrong (then the server stops).
        private static bool LoadCertificate()
        {
            string password = Secret("CertPassword");
            if (password == "")
            {
                Console.WriteLine("[TLS] CertPassword is missing in secrets.txt (see secrets.example.txt).");
                return false;
            }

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
                        File.WriteAllBytes(path, made.Export(X509ContentType.Pfx, password));
                    }
                }
                Console.WriteLine("[TLS] Created a new certificate: " + path);
            }

            try
            {
                Certificate = X509CertificateLoader.LoadPkcs12FromFile(path, password);
            }
            catch (CryptographicException)
            {
                // Maybe it is an older server.pfx that was saved WITHOUT a password:
                // lock it with the password now. It is the same certificate, so the apps don't notice.
                if (!LockOldCertificate(path, password))
                {
                    Console.WriteLine("[TLS] Could not open server.pfx: CertPassword in secrets.txt is not its password.");
                    return false;
                }
                Certificate = X509CertificateLoader.LoadPkcs12FromFile(path, password);
            }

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
            return true;
        }

        // An older server.pfx without a password: open it, and save it again locked with the password.
        private static bool LockOldCertificate(string path, string password)
        {
            try
            {
                using (X509Certificate2 old = X509CertificateLoader.LoadPkcs12FromFile(path, null, X509KeyStorageFlags.Exportable))
                {
                    File.WriteAllBytes(path, old.Export(X509ContentType.Pfx, password));
                }
                Console.WriteLine("[TLS] server.pfx is now locked with CertPassword.");
                return true;
            }
            catch
            {
                return false;
            }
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
    }
}
