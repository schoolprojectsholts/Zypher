using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Zypher
{
    // Handles the connection from the MAUI app to the ZypherServer, using the Socket class only.
    // Every message is [4-byte length][UTF-8 text], exactly like on the server (Net.cs).
    //
    // Account actions (CHECK, REGISTER, VERIFY, LOGIN, FORGOT, RESET) are "requests":
    // you send one command and get exactly one reply back (RequestAsync).
    // Chat lines (MSG|..., HIST|..., SYS|..., NEW|...) arrive on their own and are handed to the chat page.
    public class ChatClient
    {
        // "127.0.0.1" works when the server runs on the SAME computer as the app.
        // Android emulator: use "10.0.2.2". A real phone: use the server computer's IP address.
        public string ServerIp { get; set; } = "127.0.0.1";
        public int ServerPort { get; set; } = 5000;

        private Socket _socket;

        private readonly SemaphoreSlim _requestLock = new(1, 1);
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private TaskCompletionSource<string> _pendingReply;

        // Chat lines that arrive while no chat page is listening are kept here (e.g. the history
        // the server sends right after login, before the chat page has opened).
        private readonly object _chatLock = new();
        private Action<string> _chatHandler;
        private readonly Queue<string> _backlog = new();

        public bool IsConnected => _socket?.Connected ?? false;

        // Raised when the server closes the connection unexpectedly.
        public event Action Disconnected;

        // ---------- Requests (account commands) ----------

        // Sends one command, waits for the server's single reply, and returns it.
        // Throws if the server can't be reached or doesn't answer in 15 seconds.
        public async Task<string> RequestAsync(string command)
        {
            await _requestLock.WaitAsync();
            try
            {
                await EnsureConnectedAsync();

                var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingReply = tcs;

                await WriteAsync(command);

                var finished = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(15)));
                if (finished != tcs.Task)
                    throw new TimeoutException("The server did not respond.");

                string reply = tcs.Task.Result;
                if (reply == null)
                    throw new IOException("Connection to the server was lost.");

                return reply;
            }
            finally
            {
                _pendingReply = null;
                _requestLock.Release();
            }
        }

        // Turns "ERR|Some reason" into "Some reason" for showing to the user.
        public static string ErrorText(string reply)
        {
            if (reply != null && reply.StartsWith("ERR|"))
                return reply.Substring(4);
            return "Unexpected response from the server.";
        }

        // ---------- Chat ----------

        // Sends a message to one conversation (a 1-to-1 chat or a group).
        public async Task SendChatAsync(int conversationId, string text)
        {
            await EnsureConnectedAsync();
            await WriteAsync("MSG|" + conversationId + "|" + text);
        }

        // Sends any one line that gets no reply (typing and read signals).
        public async Task SendLineAsync(string line)
        {
            // While the server is down these small signals are skipped (and they must not reach a new,
            // not-yet-logged-in connection before RESUME does).
            if (LocalNet.Offline) return;
            await EnsureConnectedAsync();
            await WriteAsync(line);
        }

        // The chat page calls this when it appears. Any lines that arrived earlier are delivered first.
        public void AttachChatHandler(Action<string> handler)
        {
            lock (_chatLock)
            {
                while (_backlog.Count > 0)
                    handler(_backlog.Dequeue());
                _chatHandler = handler;
            }
        }

        public void DetachChatHandler()
        {
            lock (_chatLock)
            {
                _chatHandler = null;
            }
        }

        // ---------- Connection ----------

        private async Task EnsureConnectedAsync()
        {
            if (IsConnected) return;

            Disconnect();

            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(ServerIp, ServerPort);
            _socket = socket;

            _ = ListenForMessagesAsync(socket);
        }

        private async Task WriteAsync(string message)
        {
            Socket socket = _socket;
            if (socket == null) throw new IOException("Not connected.");

            // Length and text go out as one packet.
            byte[] text = Encoding.UTF8.GetBytes(message);
            byte[] packet = new byte[4 + text.Length];
            BitConverter.GetBytes(text.Length).CopyTo(packet, 0);
            text.CopyTo(packet, 4);

            await _writeLock.WaitAsync();
            try
            {
                int sent = 0;
                while (sent < packet.Length)
                    sent += await socket.SendAsync(new ArraySegment<byte>(packet, sent, packet.Length - sent), SocketFlags.None);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        private async Task ListenForMessagesAsync(Socket socket)
        {
            try
            {
                while (true)
                {
                    string message = await ReadMessageAsync(socket);
                    if (message == null)
                        break; // server closed the connection

                    if (IsChatLine(message))
                        DeliverChatLine(message);
                    else
                        _pendingReply?.TrySetResult(message);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ChatClient] Listen error: {ex.Message}");
            }
            finally
            {
                // Wake up any request that is still waiting.
                _pendingReply?.TrySetResult(null);

                // Only report it if this is still the current connection
                // (a deliberate Disconnect() clears _socket first, so it stays quiet).
                if (ReferenceEquals(socket, _socket))
                    Disconnected?.Invoke();
            }
        }

        private static bool IsChatLine(string message) =>
            message.StartsWith("MSG|") || message.StartsWith("HIST|") || message.StartsWith("SYS|") || message.StartsWith("NEW|") ||
            message.StartsWith("IMG|") || message.StartsWith("HISTIMG|") ||
            message.StartsWith("GIF|") || message.StartsWith("HISTGIF|") ||
            message.StartsWith("TYP|") || message.StartsWith("SEEN|") || message.StartsWith("DEL|") ||
            message.StartsWith("GONE|") || message.StartsWith("GUPD|") || message.StartsWith("KEYS|") ||
            message.StartsWith("ONCE|") || message.StartsWith("HISTONCE|") || message.StartsWith("VIEWED|") || message.StartsWith("TTL|") ||
            message.StartsWith("GAME|") || message.StartsWith("RMD|") ||
            message.StartsWith("POLL|") || message.StartsWith("HISTPOLL|") || message.StartsWith("PVOTE|");

        // Hands a line to the chat screens as if the server had sent it.
        // Used in local network mode (LocalNet.cs), when messages come straight from another app.
        public void InjectLine(string line) => DeliverChatLine(line);

        private void DeliverChatLine(string line)
        {
            lock (_chatLock)
            {
                if (_chatHandler == null)
                    _backlog.Enqueue(line);
                else
                    _chatHandler(line);
            }
        }

        private static async Task<string> ReadMessageAsync(Socket socket)
        {
            byte[] lengthBuffer = new byte[4];
            if (!await ReceiveExactAsync(socket, lengthBuffer, 4)) return null;

            int messageLength = BitConverter.ToInt32(lengthBuffer, 0);
            if (messageLength < 0 || messageLength > 8_000_000) return null;

            byte[] messageBuffer = new byte[messageLength];
            if (!await ReceiveExactAsync(socket, messageBuffer, messageLength)) return null;

            return Encoding.UTF8.GetString(messageBuffer);
        }

        // Receive may return fewer bytes than asked for, so keep going. 0 means the server closed the connection.
        private static async Task<bool> ReceiveExactAsync(Socket socket, byte[] buffer, int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, total, count - total), SocketFlags.None);
                if (n == 0) return false;
                total += n;
            }
            return true;
        }

        public void Disconnect()
        {
            Socket socket = _socket;
            _socket = null;

            if (socket != null)
            {
                try { socket.Shutdown(SocketShutdown.Both); } catch { }
                try { socket.Close(); } catch { }
            }

            lock (_chatLock)
            {
                _backlog.Clear();
            }
        }
    }
}
