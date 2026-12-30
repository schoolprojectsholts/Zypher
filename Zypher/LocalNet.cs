using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Zypher
{
    // Another Zypher app on the same network that we are connected to (after it proved who it is).
    public class Peer
    {
        public string User { get; }
        public Socket Socket { get; }

        // A key for THIS connection only. Every message on the connection carries a code (HMAC) made
        // with it, so nobody else on the network can add or change messages.
        public byte[] Key { get; }

        // Messages are numbered 1, 2, 3... A number that is not bigger than the last one is a copy
        // (a "replay") and is thrown away.
        public long SentCount { get; set; }
        public long ReceivedCount { get; set; }

        // One send at a time on this connection, so two messages can't mix their bytes and the
        // numbers (SentCount) go out in order. (A SemaphoreSlim works with await; lock doesn't.)
        public SemaphoreSlim SendLock { get; }

        public Peer(string user, Socket socket, byte[] key)
        {
            User = user;
            Socket = socket;
            Key = key;
            SendLock = new SemaphoreSlim(1, 1);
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
    //      on those ports. Whoever answers HELLO, and PROVES who it is (below), is a nearby Zypher app.
    //    - every 5 seconds tries to reach the server again (RESUME with the session token).
    // 3. While offline, a text message goes straight to the nearby apps:  PMSG|chat|number|ENC2:...|code
    //    It is encrypted with the chat key exactly like a normal message, so only chat members can read it.
    //    It is also kept in an "outbox".
    // 4. When the server is back, the outbox is uploaded, so the server's history is complete again.
    //
    // Some networks (schools, hotels) don't let devices find each other by scanning.
    // Then you can connect by IP: one person reads "This computer: 192.168.1.23" from the menu,
    // the other types it in. That address is remembered and tried again in every scan.
    //
    // Proving who you are (the greeting), without the server:
    //    While the server is up, the app downloads the public keys of everyone it shares a chat with
    //    (CONTACTKEYS). Two apps A and B can then both make the same secret key with ECDH
    //    (A's private key + B's public key = B's private key + A's public key). Nobody else can make it.
    //      A -> B   HELLO|2|A|nonceA
    //      B -> A   HELLO|2|B|nonceB|proofB      proofB = HMAC(key, "answer|B|A|nonceA|nonceB")
    //      A -> B   PROOF|proofA                 proofA = HMAC(key, "hello|A|B|nonceA|nonceB")
    //    The nonces are new random numbers every time, so an old greeting can't be played again.
    //    A wrong or missing proof, or a name whose public key we don't know = the connection is closed.
    //    Then both make a key for this connection only: HMAC(key, "session|nonceA|nonceB").
    //
    // Every connection uses the same framing as the server: [4-byte length][UTF-8 text].
    //
    // About CancellationToken: Stop() "cancels" the token, and every loop and every wait that got
    // the token stops by itself. A token with CancelAfter(ms) is also a simple time limit.
    public static class LocalNet
    {
        public const int FirstPort = 5050;
        public const int LastPort = 5059;
        private const string Hello = "HELLO|2|";

        // Used from many threads, so every use is inside lock (gate).
        private static object gate = new object();
        private static Dictionary<string, Peer> peers = new Dictionary<string, Peer>(StringComparer.OrdinalIgnoreCase);
        private static List<OutboxMessage> outbox = new List<OutboxMessage>();
        private static List<IPEndPoint> manual = new List<IPEndPoint>();   // addresses typed in by the user (Connect by IP)
        private static Dictionary<string, HashSet<int>> contactChats =      // user (small letters) -> the chats we share
            new Dictionary<string, HashSet<int>>();
        private static Dictionary<string, string> contactKeys =             // user -> public key (from CONTACTKEYS)
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Limits, so a stranger on the same network can't open endless connections to my app.
        private const int MaxPeers = 20;            // apps connected to me at the same time
        private const int MaxGreetings = 10;        // connections that didn't finish the greeting yet
        private const int PingEverySeconds = 30;    // I say PING this often, so a quiet but alive app isn't dropped
        private const int PeerTimeoutSeconds = 90;  // nothing at all for this long = the other app is gone
        private static int greetings;               // how many greetings are running now (inside lock gate)
        private const int MaxGreetingBytes = 1024;  // before the other app proved who it is, a message is tiny (HELLO / PROOF)
        private const int MaxPeerBytes = 1000000;   // after that: a chat message
        private const int SendSeconds = 10;         // an app that doesn't take a message within this is dropped

        private static Socket listener;
        private static int myPort;
        private static CancellationTokenSource stop;
        private static bool running;

        // True while the server can't be reached.
        // volatile: several tasks read and change it at the same time, and every one must see the newest value
        // (not an old copy kept in a CPU register). Changing it together with a check is done inside lock (gate).
        private static volatile bool offline;
        public static bool Offline
        {
            get { return offline; }
            private set { offline = value; }
        }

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
            Task pinging = PingLoopAsync(stop.Token);

            UserSession.Connection.Disconnected += OnServerLost;
            Task loading = LoadContactKeysAsync();   // while the server is still here
        }

        public static void Stop()
        {
            if (!running)
                return;
            running = false;
            UserSession.Connection.Disconnected -= OnServerLost;
            if (stop != null)
            {
                stop.Cancel();    // every loop stops
                stop.Dispose();   // and its resources are freed
                stop = null;
            }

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
                contactKeys.Clear();
                contactChats.Clear();
            }
            Offline = false;
        }

        // =================== THE SERVER WENT AWAY ===================

        private static void OnServerLost()
        {
            CancellationToken token;
            lock (gate)
            {
                // Check and change together, so two "lost" events at once can't both start the loops.
                if (!running || Offline || stop == null)
                    return;
                Offline = true;
                token = stop.Token;
            }
            RaiseStateChanged();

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
                bool uploadedAll = true;
                for (int i = 0; i < pending.Count; i++)
                {
                    try
                    {
                        await UserSession.Connection.SendChatAsync(pending[i].Conv, pending[i].Secret);
                    }
                    catch
                    {
                        // The connection broke again in the middle: put back this message and the rest
                        // (in the same order, before anything newer) and stay offline.
                        lock (gate)
                        {
                            outbox.InsertRange(0, pending.GetRange(i, pending.Count - i));
                        }
                        uploadedAll = false;
                        break;
                    }
                }
                if (!uploadedAll)
                {
                    // Close what is left of the connection, so the next try starts clean with RESUME.
                    UserSession.Connection.Disconnect();
                    continue;
                }

                Offline = false;
                RaiseStateChanged();
                if (BackOnline != null)
                    BackOnline();
                Task loading = LoadContactKeysAsync();   // new contacts may have joined while we were away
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

            foreach (Peer p in copy)
            {
                Task sending = SendSignedAsync(p, conv, secret);   // all the apps at the same time
            }

            // Show it in my own chat. 0 = it has no number yet (the server gives it one later).
            UserSession.Connection.InjectLine("MSG|" + conv + "|0|" + me + "|" + secret);
        }

        // PMSG|chat|number|ENC2:...|code    (the code proves it comes from me, on this connection, unchanged)
        private static string SignedLine(Peer peer, int conv, string secret)
        {
            long number;
            lock (peer)
            {
                peer.SentCount = peer.SentCount + 1;
                number = peer.SentCount;
            }
            string body = "PMSG|" + conv + "|" + number + "|" + secret;
            return body + "|" + Mac(peer.Key, UserSession.Username.ToLowerInvariant() + "|" + body);
        }

        // =================== PROVING WHO WE ARE ===================

        // Downloads the public keys of everyone I share a chat with (only possible while the server is up).
        private static async Task LoadContactKeysAsync()
        {
            try
            {
                string reply = await UserSession.Connection.RequestAsync("CONTACTKEYS");
                if (reply == null || !reply.StartsWith("PUBKEYS|"))
                    return;

                string[] rows = reply.Substring(8).Split('\n');
                lock (gate)
                {
                    foreach (string row in rows)
                    {
                        string[] f = row.Split('\t');
                        if (f.Length != 3 || f[0].Length == 0 || f[1].Length == 0)
                            continue;
                        contactKeys[f[0]] = f[1];
                        HashSet<int> chats = new HashSet<int>();
                        foreach (string id in f[2].Split(','))
                        {
                            int conv;
                            if (int.TryParse(id, out conv))
                                chats.Add(conv);
                        }
                        contactChats[f[0].ToLowerInvariant()] = chats;
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);   // no keys = nearby apps can't prove who they are
            }
        }

        // Is 'conv' a chat that I share with this user? (From CONTACTKEYS, while the server was up.)
        private static bool SharesChat(string user, int conv)
        {
            lock (gate)
            {
                HashSet<int> chats;
                return contactChats.TryGetValue(user.ToLowerInvariant(), out chats) && chats.Contains(conv);
            }
        }

        // The secret key I share with this user (ECDH), or null if I don't know their public key.
        private static byte[] KeyFor(string user)
        {
            string publicKey = null;
            lock (gate)
            {
                if (contactKeys.ContainsKey(user))
                    publicKey = contactKeys[user];
            }
            if (publicKey == null)
                return null;
            return ChatCrypto.PeerKey(user, publicKey);
        }

        // 16 random bytes as 32 hex characters, new for every greeting.
        private static string NewNonce()
        {
            return Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        }

        private static bool IsNonce(string text)
        {
            if (text == null || text.Length != 32)
                return false;
            foreach (char c in text)
            {
                if (!Uri.IsHexDigit(c))
                    return false;
            }
            return true;
        }

        // HMAC-SHA256 of the text with the key, as hex. Only someone with the key can make it.
        private static string Mac(byte[] key, string text)
        {
            return Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text)));
        }

        // Compares two codes in the same time whether the first letter is wrong or the last one
        // (so the time it takes doesn't give hints).
        private static bool SameMac(string a, string b)
        {
            if (a == null || b == null)
                return false;
            return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a.ToUpperInvariant()), Encoding.UTF8.GetBytes(b.ToUpperInvariant()));
        }

        // The text that each side signs in the greeting (names in small letters, so both sides write it the same).
        private static string ProofText(string label, string from, string to, string nonceA, string nonceB)
        {
            return label + "|" + from.ToLowerInvariant() + "|" + to.ToLowerInvariant() + "|" + nonceA + "|" + nonceB;
        }

        // The key for one connection only, made from the shared key and both random numbers.
        private static byte[] SessionKey(byte[] key, string nonceA, string nonceB)
        {
            return HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("session|" + nonceA + "|" + nonceB));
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

                string me = UserSession.Username;
                string nonceA = NewNonce();
                await SendRawAsync(socket, Hello + me + "|" + nonceA);

                // The answer: HELLO|2|user|nonceB|proof
                string answer;
                using (CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    wait.CancelAfter(2000);
                    answer = await ReadMessageAsync(socket, MaxGreetingBytes, wait.Token);
                }
                if (answer == null || !answer.StartsWith(Hello))
                {
                    Close(socket);
                    return null;
                }
                string[] f = answer.Substring(Hello.Length).Split('|');
                if (f.Length != 3 || !Input.IsValidUsername(f[0]) || !IsNonce(f[1]))
                {
                    Close(socket);
                    return null;
                }
                string user = f[0];
                string nonceB = f[1];

                if (string.Equals(user, me, StringComparison.OrdinalIgnoreCase))
                {
                    Close(socket);   // that's another copy of me
                    return user;
                }

                // Did it prove that it really is 'user'? Only the real user's app can make this code.
                byte[] key = KeyFor(user);
                if (key == null || !SameMac(f[2], Mac(key, ProofText("answer", user, me, nonceA, nonceB))))
                {
                    System.Diagnostics.Debug.WriteLine("[LocalNet] " + user + " could not prove who they are");
                    Close(socket);
                    return null;
                }

                // Now I prove who I am.
                await SendRawAsync(socket, "PROOF|" + Mac(key, ProofText("hello", me, user, nonceA, nonceB)));
                AddPeer(user, socket, SessionKey(key, nonceA, nonceB));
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
            CancellationTokenSource source = stop;   // Stop() may set it to null at any moment
            if (!running || source == null)
                return "Log in first.";
            CancellationToken token = source.Token;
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
                string user = await TryConnectAsync(address, token, 2000);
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
                   "that both computers are on the same network, and that Windows Firewall allowed Zypher. " +
                   "(Only people you share a chat with can connect: they must prove who they are.)";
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

                // Too many apps already? Close the new one right away, before reading anything from it.
                bool allowed;
                lock (gate)
                {
                    allowed = greetings < MaxGreetings && peers.Count < MaxPeers;
                    if (allowed)
                        greetings = greetings + 1;
                }
                if (!allowed)
                {
                    System.Diagnostics.Debug.WriteLine("[LocalNet] too many connections, one was refused");
                    Close(socket);
                    continue;
                }
                Task greeting = GreetAsync(socket, token);
            }
        }

        // The other app must say HELLO first (within 2 seconds); then we answer HELLO with our proof,
        // and wait for its proof (see "Proving who you are" at the top).
        private static async Task GreetAsync(Socket socket, CancellationToken token)
        {
            try
            {
                string me = UserSession.Username;

                // HELLO|2|user|nonceA
                string hello;
                using (CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    wait.CancelAfter(2000);
                    hello = await ReadMessageAsync(socket, MaxGreetingBytes, wait.Token);
                }
                if (hello == null || !hello.StartsWith(Hello))
                {
                    Close(socket);
                    return;
                }
                string[] f = hello.Substring(Hello.Length).Split('|');
                if (f.Length != 2 || !Input.IsValidUsername(f[0]) || !IsNonce(f[1]))
                {
                    Close(socket);
                    return;
                }
                string user = f[0];
                string nonceA = f[1];
                string nonceB = NewNonce();

                if (string.Equals(user, me, StringComparison.OrdinalIgnoreCase))
                {
                    // Another copy of me: just tell it my name, so it knows (no peer is added).
                    await SendRawAsync(socket, Hello + me + "|" + nonceB + "|-");
                    Close(socket);
                    return;
                }

                // I can only check people whose public key I downloaded (people I share a chat with).
                byte[] key = KeyFor(user);
                if (key == null)
                {
                    Close(socket);
                    return;
                }

                await SendRawAsync(socket, Hello + me + "|" + nonceB + "|" + Mac(key, ProofText("answer", me, user, nonceA, nonceB)));

                // PROOF|code
                string proof;
                using (CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    wait.CancelAfter(2000);
                    proof = await ReadMessageAsync(socket, MaxGreetingBytes, wait.Token);
                }
                if (proof == null || !proof.StartsWith("PROOF|") ||
                    !SameMac(proof.Substring(6), Mac(key, ProofText("hello", user, me, nonceA, nonceB))))
                {
                    System.Diagnostics.Debug.WriteLine("[LocalNet] " + user + " could not prove who they are");
                    Close(socket);
                    return;
                }

                AddPeer(user, socket, SessionKey(key, nonceA, nonceB));
            }
            catch
            {
                Close(socket);
            }
            finally
            {
                lock (gate)
                {
                    greetings = greetings - 1;   // this greeting is over (it worked or not)
                }
            }
        }

        // =================== CONNECTED APPS ===================

        private static void AddPeer(string user, Socket socket, byte[] key)
        {
            if (string.IsNullOrEmpty(user) || string.Equals(user, UserSession.Username, StringComparison.OrdinalIgnoreCase))
            {
                Close(socket);   // that was me (or nobody)
                return;
            }

            Peer peer = new Peer(user, socket, key);
            lock (gate)
            {
                if (peers.ContainsKey(user))
                {
                    Close(socket);   // already connected (the other way round)
                    return;
                }
                if (peers.Count >= MaxPeers)
                {
                    Close(socket);   // full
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
                    // An app that sends nothing (not even PING) for 90 seconds is dropped,
                    // so a dead or stuck connection doesn't stay open forever.
                    string line;
                    using (CancellationTokenSource wait = new CancellationTokenSource())
                    {
                        wait.CancelAfter(PeerTimeoutSeconds * 1000);
                        line = await ReadMessageAsync(peer.Socket, MaxPeerBytes, wait.Token);
                    }
                    if (line == null)
                        break;
                    if (line == "PING")
                        continue;   // only "I'm still here"

                    // PMSG|chat|number|ENC2:...|code
                    // The sender is the app on the other end, which proved who it is in the greeting.
                    // The code proves this line came from it on this connection and wasn't changed,
                    // and the number must be bigger than the last one (so a copied old line is ignored).
                    string[] f = line.Split('|');
                    int conv;
                    long number;
                    if (f.Length != 5 || f[0] != "PMSG" || !int.TryParse(f[1], out conv) ||
                        !long.TryParse(f[2], out number) || !f[3].StartsWith(ChatCrypto.Prefix))
                        continue;

                    string body = "PMSG|" + f[1] + "|" + f[2] + "|" + f[3];
                    if (!SameMac(f[4], Mac(peer.Key, peer.User.ToLowerInvariant() + "|" + body)))
                        continue;   // changed or made up by someone else

                    lock (peer)
                    {
                        if (number <= peer.ReceivedCount)
                            continue;   // a copy of an old message
                        peer.ReceivedCount = number;
                    }

                    // Only while the server is down: otherwise messages come from the server.
                    if (!Offline)
                        continue;

                    // The other app may only send into a chat that we BOTH are in (as the server said
                    // the last time it was up). Anything else is thrown away.
                    if (!SharesChat(peer.User, conv))
                        continue;

                    UserSession.Connection.InjectLine("MSG|" + conv + "|0|" + peer.User + "|" + f[3]);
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

        // Every 30 seconds: PING to every connected app, so it knows I'm still here.
        private static async Task PingLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(PingEverySeconds * 1000, token);
                }
                catch
                {
                    return;   // stopped
                }

                List<Peer> list = new List<Peer>();
                lock (gate)
                {
                    foreach (Peer p in peers.Values)
                        list.Add(p);
                }
                foreach (Peer p in list)
                {
                    Task sending = SendToPeerAsync(p, "PING");
                }
            }
        }

        // =================== THE [LENGTH][TEXT] FRAMING ===================

        // A chat message: numbered and signed INSIDE the peer's send lock, so the numbers go out in order.
        private static async Task SendSignedAsync(Peer peer, int conv, string secret)
        {
            await peer.SendLock.WaitAsync();
            try
            {
                await SendRawAsync(peer.Socket, SignedLine(peer, conv, secret));
            }
            catch
            {
                Close(peer.Socket);   // its read loop will notice and remove it
            }
            finally
            {
                peer.SendLock.Release();
            }
        }

        private static async Task SendToPeerAsync(Peer peer, string message)
        {
            await peer.SendLock.WaitAsync();
            try
            {
                await SendRawAsync(peer.Socket, message);
            }
            catch
            {
                Close(peer.Socket);
            }
            finally
            {
                peer.SendLock.Release();
            }
        }

        // Sends [length][text] without blocking a thread, with a time limit: a slow or stuck app
        // can't make my app wait forever (it throws, and the caller closes that connection).
        private static async Task SendRawAsync(Socket socket, string message)
        {
            byte[] text = Encoding.UTF8.GetBytes(message);
            byte[] length = BitConverter.GetBytes(text.Length);
            byte[] packet = new byte[4 + text.Length];
            Array.Copy(length, 0, packet, 0, 4);
            Array.Copy(text, 0, packet, 4, text.Length);

            using (CancellationTokenSource timer = new CancellationTokenSource(TimeSpan.FromSeconds(SendSeconds)))
            {
                int sent = 0;
                while (sent < packet.Length)
                {
                    ReadOnlyMemory<byte> rest = new ReadOnlyMemory<byte>(packet, sent, packet.Length - sent);
                    sent = sent + await socket.SendAsync(rest, SocketFlags.None, timer.Token);
                }
            }
        }

        // maxLength: the biggest message allowed now. Before the other app proved who it is, only a tiny
        // one (MaxGreetingBytes), so a stranger can't make my app reserve 1MB just by saying "1MB is coming".
        private static async Task<string> ReadMessageAsync(Socket socket, int maxLength, CancellationToken token)
        {
            byte[] lengthBuffer = new byte[4];
            if (!await ReceiveExactAsync(socket, lengthBuffer, token))
                return null;

            int length = BitConverter.ToInt32(lengthBuffer, 0);
            if (length < 0 || length > maxLength)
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
