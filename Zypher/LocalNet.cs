using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Zypher
{
    // Another Zypher app on the same network that we are connected to.
    public class Peer
    {
        public string User { get; }
        public Socket Socket { get; }

        public Peer(string user, Socket socket)
        {
            User = user;
            Socket = socket;
        }
    }

    // A message that was sent while the server was offline. It is uploaded when the server is back.
    public class OutboxMessage
    {
        public int Conv { get; }
        public string Secret { get; }   // already encrypted

        public OutboxMessage(int conv, string secret)
        {
            Conv = conv;
            Secret = secret;
        }
    }

    // Local network mode: when the server goes down, apps on the same Wi-Fi keep chatting directly.
    //
    // 1. After login every app opens a small listening socket (port 5050, or 5051..5059 if it is taken,
    //    so two copies of the app can run on one computer).
    // 2. When the connection to the server is lost, the app goes "offline" and:
    //    - every 8 seconds tries to connect to the other addresses of its network (and to this computer)
    //      on those ports. Whoever answers "HELLO|1|username" is a nearby Zypher app.
    //    - every 5 seconds tries to reach the server again (RESUME with the session token).
    // 3. While offline, a text message goes straight to the nearby apps:  PMSG|chat|sender|ENC1:...
    //    It is encrypted with the chat key exactly like a normal message, so only chat members can read it.
    //    It is also kept in an "outbox".
    // 4. When the server is back, the outbox is uploaded, so the server's history is complete again.
    //
    // Some networks (schools, hotels) don't let devices find each other by scanning.
    // Then you can connect by IP: one person reads "This computer: 192.168.1.23" from the menu,
    // the other types it in. That address is remembered and tried again in every scan.
    //
    // Every connection uses the same framing as the server: [4-byte length][UTF-8 text].
    //
    // About CancellationToken: Stop() "cancels" the token, and every loop and every wait that got
    // the token stops by itself. A token with CancelAfter(ms) is also a simple time limit.
    public static class LocalNet
    {
        public const int FirstPort = 5050;
        public const int LastPort = 5059;
        private const string Hello = "HELLO|1|";

        // Used from many threads, so every use is inside lock (gate).
        private static object gate = new object();
        private static Dictionary<string, Peer> peers = new Dictionary<string, Peer>(StringComparer.OrdinalIgnoreCase);
        private static List<OutboxMessage> outbox = new List<OutboxMessage>();
        private static List<IPEndPoint> manual = new List<IPEndPoint>();   // addresses typed in by the user (Connect by IP)

        private static Socket listener;
        private static int myPort;
        private static CancellationTokenSource stop;
        private static bool running;

        // True while the server can't be reached.
        public static bool Offline { get; private set; }

        public static int NearbyCount
        {
            get
            {
                lock (gate)
                {
                    return peers.Count;
                }
            }
        }

        // Raised (on any thread) when we go offline / come back, or the number of nearby apps changes.
        public static event Action StateChanged;

        // Raised when the server is reachable again and this app is logged in there again.
        public static event Action BackOnline;

        // Raised when the server is back but won't take us back (then the user must log in again).
        public static event Action MustLogInAgain;

        private static void RaiseStateChanged()
        {
            if (StateChanged != null)
                StateChanged();
        }

        // =================== START / STOP ===================

        public static void Start()
        {
            if (running)
                return;
            running = true;
            stop = new CancellationTokenSource();

            // The first free port from 5050 to 5059.
            for (int port = FirstPort; port <= LastPort && listener == null; port++)
            {
                try
                {
                    Socket socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    socket.Bind(new IPEndPoint(IPAddress.Any, port));
                    socket.Listen(16);
                    listener = socket;
                    myPort = port;
                }
                catch (SocketException)
                {
                    // The port is taken (another copy of the app?): try the next one.
                }
            }
            if (listener != null)
            {
                Task accepting = AcceptLoopAsync(listener, stop.Token);   // runs in the background
            }

            UserSession.Connection.Disconnected += OnServerLost;
        }

        public static void Stop()
        {
            if (!running)
                return;
            running = false;
            UserSession.Connection.Disconnected -= OnServerLost;
            if (stop != null)
                stop.Cancel();   // every loop stops

            try
            {
                if (listener != null)
                    listener.Close();
            }
            catch
            {
            }
            listener = null;

            lock (gate)
            {
                foreach (Peer p in peers.Values)
                    Close(p.Socket);
                peers.Clear();
                outbox.Clear();
                manual.Clear();
            }
            Offline = false;
        }

        // =================== THE SERVER WENT AWAY ===================

        private static void OnServerLost()
        {
            if (!running || Offline)
                return;
            Offline = true;
            RaiseStateChanged();

            CancellationToken token = stop.Token;
            Task scanning = ScanLoopAsync(token);
            Task reconnecting = ReconnectLoopAsync(token);
        }

        // Every 5 seconds: is the server back?
        private static async Task ReconnectLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested && Offline)
            {
                try
                {
                    await Task.Delay(5000, token);
                }
                catch
                {
                    return;   // Stop() was called
                }

                string user = UserSession.Username;
                string session = UserSession.SessionToken;
                if (user == null)
                    return;
                if (session == null)
                {
                    Offline = false;
                    if (MustLogInAgain != null)
                        MustLogInAgain();
                    return;
                }

                string reply;
                try
                {
                    reply = await UserSession.Connection.RequestAsync("RESUME|" + user + "|" + session);
                }
                catch
                {
                    continue;   // still down
                }

                // The answer is OK|newToken. The old token is now deleted on the server, so keep the new one.
                if (!reply.StartsWith("OK|"))
                {
                    Offline = false;
                    RaiseStateChanged();
                    if (MustLogInAgain != null)
                        MustLogInAgain();
                    return;
                }
                UserSession.SessionToken = reply.Substring(3);

                // Back! Upload what was sent while offline (the server gives the messages their numbers).
                List<OutboxMessage> pending;
                lock (gate)
                {
                    pending = new List<OutboxMessage>(outbox);
                    outbox.Clear();
                }
                foreach (OutboxMessage m in pending)
                {
                    try
                    {
                        await UserSession.Connection.SendChatAsync(m.Conv, m.Secret);
                    }
                    catch
                    {
                        lock (gate)
                        {
                            outbox.Add(m);   // try again next time
                        }
                    }
                }

                Offline = false;
                RaiseStateChanged();
                if (BackOnline != null)
                    BackOnline();
                return;
            }
        }

        // =================== SENDING WHILE OFFLINE ===================

        // Sends an (already encrypted) message to the nearby apps and shows it here, like the server's echo would.
        public static void SendChat(int conv, string secret)
        {
            string me = UserSession.Username;
            List<Peer> copy;
            lock (gate)
            {
                outbox.Add(new OutboxMessage(conv, secret));
                copy = new List<Peer>(peers.Values);
            }

            string line = "PMSG|" + conv + "|" + me + "|" + secret;
            foreach (Peer p in copy)
                SendToPeer(p, line);

            // Show it in my own chat. 0 = it has no number yet (the server gives it one later).
            UserSession.Connection.InjectLine("MSG|" + conv + "|0|" + me + "|" + secret);
        }

        // =================== FINDING NEARBY APPS ===================

        private static async Task ScanLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested && Offline)
            {
                try
                {
                    await ScanOnceAsync(token);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(ex);
                }

                try
                {
                    await Task.Delay(8000, token);
                }
                catch
                {
                    return;
                }
            }
        }

        private static async Task ScanOnceAsync(CancellationToken token)
        {
            List<IPEndPoint> targets = new List<IPEndPoint>();

            // Addresses the user typed in (Connect by IP).
            lock (gate)
            {
                targets.AddRange(manual);
            }

            // Other copies of the app on this same computer.
            for (int port = FirstPort; port <= LastPort; port++)
            {
                if (port != myPort)
                    targets.Add(new IPEndPoint(IPAddress.Loopback, port));
            }

            // Every address of this Wi-Fi / Ethernet network (the last number 1..254), on the first two ports.
            foreach (IPAddress mine in MyAddresses())
            {
                byte[] b = mine.GetAddressBytes();
                for (int last = 1; last <= 254; last++)
                {
                    if (last == b[3])
                        continue;   // that's me
                    IPAddress ip = new IPAddress(new byte[] { b[0], b[1], b[2], (byte)last });
                    targets.Add(new IPEndPoint(ip, FirstPort));
                    targets.Add(new IPEndPoint(ip, FirstPort + 1));
                }
            }

            // Try them in groups of 64 at the same time (all 500 at once would be too many sockets).
            for (int start = 0; start < targets.Count; start += 64)
            {
                List<Task> group = new List<Task>();
                for (int i = start; i < start + 64 && i < targets.Count; i++)
                    group.Add(TryConnectAsync(targets[i], token, 400));
                await Task.WhenAll(group);   // wait until the whole group is done
            }
        }

        // The IPv4 addresses this computer has on networks that are up (not the loopback 127.0.0.1).
        private static List<IPAddress> MyAddresses()
        {
            List<IPAddress> result = new List<IPAddress>();
            foreach (NetworkInterface card in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (card.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (card.NetworkInterfaceType == NetworkInterfaceType.Loopback || card.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                    continue;

                foreach (UnicastIPAddressInformation a in card.GetIPProperties().UnicastAddresses)
                {
                    if (a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address))
                        result.Add(a.Address);
                }
            }
            return result;
        }

        // Tries one address. Returns the user name of the app that answered, or null.
        private static async Task<string> TryConnectAsync(IPEndPoint address, CancellationToken token, int timeoutMs)
        {
            Socket socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                // Nobody there: give up after timeoutMs (short while scanning).
                using (CancellationTokenSource quick = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    quick.CancelAfter(timeoutMs);
                    await socket.ConnectAsync(address, quick.Token);
                }

                SendRaw(socket, Hello + UserSession.Username);

                string answer;
                using (CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    wait.CancelAfter(2000);
                    answer = await ReadMessageAsync(socket, wait.Token);
                }
                if (answer == null || !answer.StartsWith(Hello))
                {
                    Close(socket);
                    return null;
                }

                string user = answer.Substring(Hello.Length);
                AddPeer(user, socket);
                return user;
            }
            catch
            {
                Close(socket);
                return null;
            }
        }

        // =================== CONNECT BY IP ===================

        // What the other person should type to reach this computer, for example "192.168.1.23"
        // (or "192.168.1.23:5051" when a second copy of the app runs here and got the next port).
        public static string MyAddressText
        {
            get
            {
                List<string> list = new List<string>();
                foreach (IPAddress a in MyAddresses())
                {
                    if (myPort == FirstPort)
                        list.Add(a.ToString());
                    else
                        list.Add(a + ":" + myPort);
                }
                if (list.Count == 0)
                    return "no network";
                return string.Join("  or  ", list);
            }
        }

        // The names of the apps connected right now, in ABC order.
        public static List<string> NearbyNames()
        {
            List<string> names;
            lock (gate)
            {
                names = new List<string>(peers.Keys);
            }
            names.Sort();
            return names;
        }

        // "192.168.1.23" or "192.168.1.23:5051". Returns a sentence to show the user.
        public static async Task<string> ConnectByIpAsync(string typed)
        {
            if (!running)
                return "Log in first.";
            if (typed == null)
                typed = "";
            typed = typed.Trim();

            // Split "address:port" (the port is optional).
            int port = 0;
            string host = typed;
            int colon = typed.LastIndexOf(':');
            if (colon > 0)
            {
                if (!int.TryParse(typed.Substring(colon + 1), out port) || port < 1 || port > 65535)
                    return "The port after the ':' must be a number.";
                host = typed.Substring(0, colon);
            }

            IPAddress ip;
            if (!IPAddress.TryParse(host, out ip) || ip.AddressFamily != AddressFamily.InterNetwork)
                return "That's not an IP address. It looks like 192.168.1.23";

            // No port: try all the ports the app can use (it's the first one almost always).
            int fromPort = FirstPort;
            int toPort = LastPort;
            if (port > 0)
            {
                fromPort = port;
                toPort = port;
            }

            for (int p = fromPort; p <= toPort; p++)
            {
                if (IPAddress.IsLoopback(ip) && p == myPort)
                    continue;   // that's this app

                IPEndPoint address = new IPEndPoint(ip, p);
                string user = await TryConnectAsync(address, stop.Token, 2000);
                if (user == null)
                    continue;

                lock (gate)
                {
                    if (!manual.Contains(address))
                        manual.Add(address);   // try it again in every scan
                }

                if (string.Equals(user, UserSession.Username, StringComparison.OrdinalIgnoreCase))
                    return "That address is this app.";
                return "Connected to " + user + ".";
            }

            return "No Zypher app answered at " + host + ". Check that it's open and logged in, " +
                   "that both computers are on the same network, and that Windows Firewall allowed Zypher.";
        }

        // =================== OTHER APPS CONNECTING TO ME ===================

        private static async Task AcceptLoopAsync(Socket listening, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                Socket socket;
                try
                {
                    socket = await listening.AcceptAsync(token);
                }
                catch
                {
                    return;   // stopped
                }
                Task greeting = GreetAsync(socket, token);
            }
        }

        // The other app must say HELLO first (within 2 seconds); then we answer HELLO too.
        private static async Task GreetAsync(Socket socket, CancellationToken token)
        {
            try
            {
                string hello;
                using (CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    wait.CancelAfter(2000);
                    hello = await ReadMessageAsync(socket, wait.Token);
                }
                if (hello == null || !hello.StartsWith(Hello))
                {
                    Close(socket);
                    return;
                }

                SendRaw(socket, Hello + UserSession.Username);
                AddPeer(hello.Substring(Hello.Length), socket);
            }
            catch
            {
                Close(socket);
            }
        }

        // =================== CONNECTED APPS ===================

        private static void AddPeer(string user, Socket socket)
        {
            if (string.IsNullOrEmpty(user) || string.Equals(user, UserSession.Username, StringComparison.OrdinalIgnoreCase))
            {
                Close(socket);   // that was me (or nobody)
                return;
            }

            Peer peer = new Peer(user, socket);
            lock (gate)
            {
                if (peers.ContainsKey(user))
                {
                    Close(socket);   // already connected (the other way round)
                    return;
                }
                peers[user] = peer;
            }
            RaiseStateChanged();
            Task reading = ReadLoopAsync(peer);
        }

        private static async Task ReadLoopAsync(Peer peer)
        {
            try
            {
                while (true)
                {
                    string line = await ReadMessageAsync(peer.Socket, CancellationToken.None);
                    if (line == null)
                        break;

                    // PMSG|chat|sender|ENC1:...
                    // The sender must be the app on the other end (nobody can pretend to be someone else).
                    string[] f = line.Split('|', 4);
                    int conv;
                    if (f.Length == 4 && f[0] == "PMSG" && int.TryParse(f[1], out conv) &&
                        string.Equals(f[2], peer.User, StringComparison.OrdinalIgnoreCase) && f[3].StartsWith("ENC1:"))
                    {
                        UserSession.Connection.InjectLine("MSG|" + conv + "|0|" + peer.User + "|" + f[3]);
                    }
                }
            }
            catch
            {
            }
            finally
            {
                lock (gate)
                {
                    if (peers.ContainsKey(peer.User) && peers[peer.User] == peer)
                        peers.Remove(peer.User);
                }
                Close(peer.Socket);
                RaiseStateChanged();
            }
        }

        // =================== THE [LENGTH][TEXT] FRAMING ===================

        private static void SendToPeer(Peer peer, string message)
        {
            try
            {
                SendRaw(peer.Socket, message);
            }
            catch
            {
                Close(peer.Socket);   // its read loop will notice and remove it
            }
        }

        // lock: two threads sending to the same app can't mix their bytes together.
        private static void SendRaw(Socket socket, string message)
        {
            byte[] text = Encoding.UTF8.GetBytes(message);
            byte[] length = BitConverter.GetBytes(text.Length);
            byte[] packet = new byte[4 + text.Length];
            Array.Copy(length, 0, packet, 0, 4);
            Array.Copy(text, 0, packet, 4, text.Length);

            lock (socket)
            {
                int sent = 0;
                while (sent < packet.Length)
                    sent = sent + socket.Send(packet, sent, packet.Length - sent, SocketFlags.None);
            }
        }

        private static async Task<string> ReadMessageAsync(Socket socket, CancellationToken token)
        {
            byte[] lengthBuffer = new byte[4];
            if (!await ReceiveExactAsync(socket, lengthBuffer, token))
                return null;

            int length = BitConverter.ToInt32(lengthBuffer, 0);
            if (length < 0 || length > 1000000)
                return null;

            byte[] buffer = new byte[length];
            if (!await ReceiveExactAsync(socket, buffer, token))
                return null;
            return Encoding.UTF8.GetString(buffer);
        }

        private static async Task<bool> ReceiveExactAsync(Socket socket, byte[] buffer, CancellationToken token)
        {
            int total = 0;
            while (total < buffer.Length)
            {
                // Memory<byte>(buffer, total, ...) = "the free part of the buffer".
                Memory<byte> freePart = new Memory<byte>(buffer, total, buffer.Length - total);
                int received = await socket.ReceiveAsync(freePart, SocketFlags.None, token);
                if (received == 0)
                    return false;
                total = total + received;
            }
            return true;
        }

        private static void Close(Socket socket)
        {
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
