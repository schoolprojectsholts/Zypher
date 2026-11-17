using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Zypher
{
    // Local network mode: when the server goes down, apps on the same Wi-Fi keep chatting directly.
    //
    // 1. After login every app opens a small listening TCP socket (port 5050, or 5051..5059 if taken,
    //    so two copies of the app can run on one computer).
    // 2. When the connection to the server is lost, the app goes "offline" and:
    //    - every few seconds tries TCP connections to the other addresses of its Wi-Fi network
    //      (and to this computer) on those ports. Whoever answers "HELLO|1|username" is a nearby Zypher app.
    //    - every few seconds tries to reach the server again (RESUME with the session token).
    // 3. While offline, a text message goes straight to the nearby apps:  PMSG|chat|sender|ENC1:...
    //    It is encrypted with the chat key exactly like a normal message, so only chat members can read it.
    //    It is also kept in an "outbox".
    // 4. When the server is back, the outbox is uploaded, so the server's history is complete again.
    //
    // Every connection uses the same framing as the server: [4-byte length][UTF-8 text].
    public static class LocalNet
    {
        public const int FirstPort = 5050;
        public const int LastPort = 5059;
        private const string Hello = "HELLO|1|";

        private class Peer
        {
            public string User = "";
            public Socket Socket = null!;
            public readonly SemaphoreSlim WriteLock = new(1, 1);
        }

        private static readonly object Gate = new();
        private static readonly Dictionary<string, Peer> Peers = new(StringComparer.OrdinalIgnoreCase);
        private static readonly List<(int Conv, string Secret)> Outbox = new();
        private static Socket? _listener;
        private static int _myPort;
        private static CancellationTokenSource? _stop;
        private static bool _running;

        // True while the server can't be reached.
        public static bool Offline { get; private set; }

        public static int NearbyCount { get { lock (Gate) return Peers.Count; } }

        // Raised (on any thread) when we go offline / come back, or the number of nearby apps changes.
        public static event Action? StateChanged;

        // Raised when the server is reachable again and this app is logged in there again.
        public static event Action? BackOnline;

        // Raised when the server is back but would not take us back (then the user must log in again).
        public static event Action? MustLogInAgain;

        // ---------- start / stop ----------

        public static void Start()
        {
            if (_running) return;
            _running = true;
            _stop = new CancellationTokenSource();

            for (int port = FirstPort; port <= LastPort && _listener == null; port++)
            {
                try
                {
                    var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    listener.Bind(new IPEndPoint(IPAddress.Any, port));
                    listener.Listen(16);
                    _listener = listener;
                    _myPort = port;
                }
                catch (SocketException) { /* port taken (another copy of the app?): try the next one */ }
            }
            if (_listener != null) _ = AcceptLoopAsync(_listener, _stop.Token);

            UserSession.Connection.Disconnected += OnServerLost;
        }

        public static void Stop()
        {
            if (!_running) return;
            _running = false;
            UserSession.Connection.Disconnected -= OnServerLost;
            _stop?.Cancel();
            try { _listener?.Close(); } catch { }
            _listener = null;

            lock (Gate)
            {
                foreach (Peer p in Peers.Values) Close(p.Socket);
                Peers.Clear();
                Outbox.Clear();
            }
            Offline = false;
        }

        // ---------- the server went away ----------

        private static void OnServerLost()
        {
            if (!_running || Offline) return;
            Offline = true;
            StateChanged?.Invoke();
            CancellationToken token = _stop!.Token;
            _ = ScanLoopAsync(token);
            _ = ReconnectLoopAsync(token);
        }

        private static async Task ReconnectLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested && Offline)
            {
                try { await Task.Delay(5000, token); } catch { return; }

                string? user = UserSession.Username, session = UserSession.SessionToken;
                if (user == null) return;
                if (session == null) { Offline = false; MustLogInAgain?.Invoke(); return; }

                string reply;
                try { reply = await UserSession.Connection.RequestAsync($"RESUME|{user}|{session}"); }
                catch { continue; }   // still down

                if (reply != "OK")
                {
                    Offline = false;
                    StateChanged?.Invoke();
                    MustLogInAgain?.Invoke();
                    return;
                }

                // Back! Upload what was sent while offline (the server gives the messages their numbers).
                List<(int Conv, string Secret)> pending;
                lock (Gate) { pending = new List<(int, string)>(Outbox); Outbox.Clear(); }
                foreach (var m in pending)
                {
                    try { await UserSession.Connection.SendChatAsync(m.Conv, m.Secret); }
                    catch { lock (Gate) Outbox.Add(m); }
                }

                Offline = false;
                StateChanged?.Invoke();
                BackOnline?.Invoke();
                return;
            }
        }

        // ---------- sending while offline ----------

        // Sends an (already encrypted) message to the nearby apps and shows it here, like the server's echo would.
        public static void SendChat(int conv, string secret)
        {
            string me = UserSession.Username ?? "";
            lock (Gate) Outbox.Add((conv, secret));

            string line = $"PMSG|{conv}|{me}|{secret}";
            List<Peer> peers;
            lock (Gate) peers = Peers.Values.ToList();
            foreach (Peer p in peers) _ = SendAsync(p, line);

            UserSession.Connection.InjectLine($"MSG|{conv}|0|{me}|{secret}");
        }

        // ---------- finding nearby apps ----------

        private static async Task ScanLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested && Offline)
            {
                try { await ScanOnceAsync(token); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
                try { await Task.Delay(8000, token); } catch { return; }
            }
        }

        private static async Task ScanOnceAsync(CancellationToken token)
        {
            var targets = new List<IPEndPoint>();

            // Other copies of the app on this same computer.
            for (int port = FirstPort; port <= LastPort; port++)
                if (port != _myPort) targets.Add(new IPEndPoint(IPAddress.Loopback, port));

            // Every address of this Wi-Fi / Ethernet network (the last number 1..254), on the first two ports.
            foreach (IPAddress mine in MyAddresses())
            {
                byte[] b = mine.GetAddressBytes();
                for (int last = 1; last <= 254; last++)
                {
                    if (last == b[3]) continue;   // that's me
                    var ip = new IPAddress(new byte[] { b[0], b[1], b[2], (byte)last });
                    targets.Add(new IPEndPoint(ip, FirstPort));
                    targets.Add(new IPEndPoint(ip, FirstPort + 1));
                }
            }

            using var limit = new SemaphoreSlim(64);   // at most 64 connection attempts at the same time
            var tasks = targets.Select(async ep =>
            {
                await limit.WaitAsync(token);
                try { await TryConnectAsync(ep, token); }
                finally { limit.Release(); }
            });
            await Task.WhenAll(tasks);
        }

        // The IPv4 addresses this computer has on networks that are up (not the loopback 127.0.0.1).
        private static IEnumerable<IPAddress> MyAddresses()
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback || nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                foreach (UnicastIPAddressInformation a in nic.GetIPProperties().UnicastAddresses)
                    if (a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address))
                        yield return a.Address;
            }
        }

        private static async Task TryConnectAsync(IPEndPoint ep, CancellationToken token)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                using (var quick = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    quick.CancelAfter(400);   // nobody there: give up fast
                    await socket.ConnectAsync(ep, quick.Token);
                }
                await SendRawAsync(socket, Hello + UserSession.Username);

                using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
                wait.CancelAfter(2000);
                string? answer = await ReadMessageAsync(socket, wait.Token);
                if (answer == null || !answer.StartsWith(Hello)) { Close(socket); return; }

                AddPeer(answer.Substring(Hello.Length), socket);
            }
            catch
            {
                Close(socket);
            }
        }

        // ---------- other apps connecting to me ----------

        private static async Task AcceptLoopAsync(Socket listener, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                Socket socket;
                try { socket = await listener.AcceptAsync(token); }
                catch { return; }
                _ = GreetAsync(socket, token);
            }
        }

        private static async Task GreetAsync(Socket socket, CancellationToken token)
        {
            try
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
                wait.CancelAfter(2000);
                string? hello = await ReadMessageAsync(socket, wait.Token);
                if (hello == null || !hello.StartsWith(Hello)) { Close(socket); return; }

                await SendRawAsync(socket, Hello + UserSession.Username);
                AddPeer(hello.Substring(Hello.Length), socket);
            }
            catch
            {
                Close(socket);
            }
        }

        // ---------- connected apps ----------

        private static void AddPeer(string user, Socket socket)
        {
            if (string.IsNullOrEmpty(user) || string.Equals(user, UserSession.Username, StringComparison.OrdinalIgnoreCase))
            {
                Close(socket);   // that was me (or nobody)
                return;
            }

            var peer = new Peer { User = user, Socket = socket };
            lock (Gate)
            {
                if (Peers.ContainsKey(user)) { Close(socket); return; }   // already connected the other way round
                Peers[user] = peer;
            }
            StateChanged?.Invoke();
            _ = ReadLoopAsync(peer);
        }

        private static async Task ReadLoopAsync(Peer peer)
        {
            try
            {
                while (true)
                {
                    string? line = await ReadMessageAsync(peer.Socket, CancellationToken.None);
                    if (line == null) break;

                    // PMSG|chat|sender|ENC1:...   The sender must be the app on the other end (no pretending to be someone else).
                    string[] f = line.Split('|', 4);
                    if (f.Length == 4 && f[0] == "PMSG" && int.TryParse(f[1], out int conv) &&
                        string.Equals(f[2], peer.User, StringComparison.OrdinalIgnoreCase) && f[3].StartsWith("ENC1:"))
                    {
                        UserSession.Connection.InjectLine($"MSG|{conv}|0|{peer.User}|{f[3]}");
                    }
                }
            }
            catch { }
            finally
            {
                lock (Gate)
                {
                    if (Peers.TryGetValue(peer.User, out Peer? current) && current == peer)
                        Peers.Remove(peer.User);
                }
                Close(peer.Socket);
                StateChanged?.Invoke();
            }
        }

        // ---------- the [length][text] framing, with Socket only ----------

        private static async Task SendAsync(Peer peer, string message)
        {
            await peer.WriteLock.WaitAsync();
            try { await SendRawAsync(peer.Socket, message); }
            catch { Close(peer.Socket); }
            finally { peer.WriteLock.Release(); }
        }

        private static async Task SendRawAsync(Socket socket, string message)
        {
            byte[] text = Encoding.UTF8.GetBytes(message);
            byte[] packet = new byte[4 + text.Length];
            BitConverter.GetBytes(text.Length).CopyTo(packet, 0);
            text.CopyTo(packet, 4);

            int sent = 0;
            while (sent < packet.Length)
                sent += await socket.SendAsync(new ArraySegment<byte>(packet, sent, packet.Length - sent), SocketFlags.None);
        }

        private static async Task<string?> ReadMessageAsync(Socket socket, CancellationToken token)
        {
            byte[] lengthBuffer = new byte[4];
            if (!await ReceiveExactAsync(socket, lengthBuffer, token)) return null;
            int length = BitConverter.ToInt32(lengthBuffer, 0);
            if (length < 0 || length > 1_000_000) return null;

            byte[] buffer = new byte[length];
            if (!await ReceiveExactAsync(socket, buffer, token)) return null;
            return Encoding.UTF8.GetString(buffer);
        }

        private static async Task<bool> ReceiveExactAsync(Socket socket, byte[] buffer, CancellationToken token)
        {
            int total = 0;
            while (total < buffer.Length)
            {
                int n = await socket.ReceiveAsync(buffer.AsMemory(total), SocketFlags.None, token);
                if (n == 0) return false;
                total += n;
            }
            return true;
        }

        private static void Close(Socket socket)
        {
            try { socket.Shutdown(SocketShutdown.Both); } catch { }
            try { socket.Close(); } catch { }
        }
    }
}
