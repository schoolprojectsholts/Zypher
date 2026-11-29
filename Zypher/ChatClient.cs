using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Zypher
{
    // The connection from the app to the ZypherServer, using the Socket class only.
    // Every message is [4-byte length][UTF-8 text], exactly like on the server (Net.cs).
    //
    // There are two kinds of lines:
    //   - "Requests": we send one command and get exactly one answer back (RequestAsync).
    //   - "Chat lines" (MSG|..., HIST|..., TYP|...): they arrive by themselves, whenever the server wants,
    //     and are handed to the chat screens.
    public class ChatClient
    {
        // "127.0.0.1" works when the server runs on the SAME computer as the app.
        // Android emulator: "10.0.2.2". A real phone: the server computer's IP address.
        public string ServerIp { get; set; } = "127.0.0.1";
        public int ServerPort { get; set; } = 5000;

        private Socket socket;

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
            get { return socket != null && socket.Connected; }
        }

        // Raised when the server closes the connection unexpectedly.
        public event Action Disconnected;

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
                    throw new TimeoutException("The server did not respond.");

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

            Socket newSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await newSocket.ConnectAsync(ServerIp, ServerPort);
            socket = newSocket;

            Task listening = ListenForMessagesAsync(newSocket);   // runs in the background
        }

        // Sends one message: the length and the text together.
        // lock: two parts of the app sending at the same moment can't mix their bytes together.
        private void Write(string message)
        {
            Socket current = socket;
            if (current == null)
                throw new IOException("Not connected.");

            byte[] text = Encoding.UTF8.GetBytes(message);
            byte[] length = BitConverter.GetBytes(text.Length);
            byte[] packet = new byte[4 + text.Length];
            Array.Copy(length, 0, packet, 0, 4);
            Array.Copy(text, 0, packet, 4, text.Length);

            lock (current)
            {
                int sent = 0;
                while (sent < packet.Length)
                    sent = sent + current.Send(packet, sent, packet.Length - sent, SocketFlags.None);
            }
        }

        // Runs for as long as the connection is open: reads every line the server sends.
        private async Task ListenForMessagesAsync(Socket mySocket)
        {
            try
            {
                while (true)
                {
                    string message = await ReadMessageAsync(mySocket);
                    if (message == null)
                        break;   // the server closed the connection

                    if (IsChatLine(message))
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
                if (mySocket == socket && Disconnected != null)
                    Disconnected();
            }
        }

        // The lines that start with these words are chat lines. Every other line is an answer to a request.
        private static string[] ChatLineStarts =
        {
            "MSG|", "HIST|", "SYS|", "NEW|", "IMG|", "HISTIMG|", "GIF|", "HISTGIF|",
            "TYP|", "SEEN|", "DEL|", "GONE|", "GUPD|", "KEYS|", "ONCE|", "HISTONCE|",
            "VIEWED|", "TTL|", "DRAW|", "RMD|", "POLL|", "HISTPOLL|", "PVOTE|"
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
        private static async Task<string> ReadMessageAsync(Socket from)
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

        // ReceiveAsync may give fewer bytes than asked for, so keep going. 0 means the server closed the connection.
        private static async Task<bool> ReceiveExactAsync(Socket from, byte[] buffer, int count)
        {
            int total = 0;
            while (total < count)
            {
                ArraySegment<byte> freePart = new ArraySegment<byte>(buffer, total, count - total);
                int received = await from.ReceiveAsync(freePart, SocketFlags.None);
                if (received == 0)
                    return false;
                total = total + received;
            }
            return true;
        }

        public void Disconnect()
        {
            Socket old = socket;
            socket = null;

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
