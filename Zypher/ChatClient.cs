using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Zypher
{
    // Handles the TCP connection from the MAUI app to the ZypherServer.
    //
    // Account actions (CHECK, REGISTER, VERIFY, LOGIN, FORGOT, RESET) are "requests":
    // you send one command and get exactly one reply back (RequestAsync).
    // Chat lines (MSG|..., HIST|..., SYS|..., NEW|...) arrive on their own and are handed to the chat page.
    public class ChatClient
    {
        // "127.0.0.1" works when the server runs on the SAME computer as the app.
        // Android emulator: use "10.0.2.2". A real phone: use the server computer's IP address.
        public string ServerIp { get; set; } = "192.168.1.217";
        public int ServerPort { get; set; } = 5000;

        private TcpClient _client;
        private NetworkStream _stream;

        private readonly SemaphoreSlim _requestLock = new(1, 1);
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private TaskCompletionSource<string> _pendingReply;

        // Chat lines that arrive while no chat page is listening are kept here (e.g. the history
        // the server sends right after login, before the chat page has opened).
        private readonly object _chatLock = new();
        private Action<string> _chatHandler;
        private readonly Queue<string> _backlog = new();

        public bool IsConnected => _client?.Connected ?? false;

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
            await EnsureConnectedAsync();
            await WriteAsync(line);
        }

        // Sends a photo (already shrunk to a JPEG) to one conversation.
        public async Task SendImageAsync(int conversationId, byte[] jpeg)
        {
            await EnsureConnectedAsync();
            await WriteAsync("IMG|" + conversationId + "|" + Convert.ToBase64String(jpeg));
        }

        // Sends a GIF (a GIPHY link chosen in the GIF picker) to one conversation.
        public async Task SendGifAsync(int conversationId, string url)
        {
            await EnsureConnectedAsync();
            await WriteAsync("GIF|" + conversationId + "|" + url);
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
            if (IsConnected && _stream != null) return;

            Disconnect();

            var client = new TcpClient();
            await client.ConnectAsync(ServerIp, ServerPort);
            _client = client;
            _stream = client.GetStream();

            _ = ListenForMessagesAsync(_stream);
        }

        private async Task WriteAsync(string message)
        {
            NetworkStream stream = _stream;
            if (stream == null) throw new IOException("Not connected.");

            byte[] messageBytes = Encoding.UTF8.GetBytes(message);
            byte[] lengthBytes = BitConverter.GetBytes(messageBytes.Length);

            await _writeLock.WaitAsync();
            try
            {
                await stream.WriteAsync(lengthBytes, 0, 4);
                await stream.WriteAsync(messageBytes, 0, messageBytes.Length);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        private async Task ListenForMessagesAsync(NetworkStream stream)
        {
            try
            {
                while (true)
                {
                    string message = await ReadMessageAsync(stream);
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
                // (a deliberate Disconnect() clears _stream first, so it stays quiet).
                if (ReferenceEquals(stream, _stream))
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
            message.StartsWith("GAME|");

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

        private static async Task<string> ReadMessageAsync(NetworkStream stream)
        {
            byte[] lengthBuffer = new byte[4];
            if (!await ReadExactAsync(stream, lengthBuffer, 4)) return null;

            int messageLength = BitConverter.ToInt32(lengthBuffer, 0);
            if (messageLength < 0 || messageLength > 8_000_000) return null;

            byte[] messageBuffer = new byte[messageLength];
            if (!await ReadExactAsync(stream, messageBuffer, messageLength)) return null;

            return Encoding.UTF8.GetString(messageBuffer);
        }

        private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = await stream.ReadAsync(buffer, total, count - total);
                if (n == 0) return false;
                total += n;
            }
            return true;
        }

        public void Disconnect()
        {
            NetworkStream stream = _stream;
            TcpClient client = _client;
            _stream = null;
            _client = null;

            try { stream?.Close(); } catch { }
            try { client?.Close(); } catch { }

            lock (_chatLock)
            {
                _backlog.Clear();
            }
        }
    }
}
