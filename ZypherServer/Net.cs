using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace ZypherServer
{
    // Everything that moves bytes between the server and the apps, written with the Socket class only.
    //
    // Every message looks the same:
    //     [4 bytes: the length N][N bytes: the text in UTF-8]
    // TCP is one long stream of bytes with no borders between messages, so the length in front
    // tells the receiver where one message ends and the next one starts.
    internal partial class Program
    {
        private const int MaxMessageBytes = 8000000;   // refuse crazy sizes (a photo is well below this)

        // Creates the listening socket: bind it to the port on every network card, then listen.
        private static Socket CreateListener(int port)
        {
            Socket listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Any, port));
            listener.Listen(100);   // up to 100 apps may wait in line to be accepted
            return listener;
        }

        // Reads one whole message. Returns null when the other side closed the connection.
        private static async Task<string> ReadMessageAsync(Socket socket)
        {
            // 1. The length (4 bytes).
            byte[] lengthBuffer = new byte[4];
            bool ok = await ReceiveExactAsync(socket, lengthBuffer, 4);
            if (!ok)
                return null;

            int messageLength = BitConverter.ToInt32(lengthBuffer, 0);
            if (messageLength < 0 || messageLength > MaxMessageBytes)
                return null;

            // 2. The text itself.
            byte[] messageBuffer = new byte[messageLength];
            ok = await ReceiveExactAsync(socket, messageBuffer, messageLength);
            if (!ok)
                return null;

            return Encoding.UTF8.GetString(messageBuffer);
        }

        // ReceiveAsync may give back fewer bytes than we asked for, so we keep receiving until we have all of them.
        // ReceiveAsync returning 0 means the other side closed the connection.
        private static async Task<bool> ReceiveExactAsync(Socket socket, byte[] buffer, int count)
        {
            int total = 0;
            while (total < count)
            {
                // ArraySegment = "the part of the buffer from position 'total', of length 'count - total'".
                ArraySegment<byte> freePart = new ArraySegment<byte>(buffer, total, count - total);
                int received = await socket.ReceiveAsync(freePart, SocketFlags.None);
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
            byte[] text = Encoding.UTF8.GetBytes(message);
            byte[] length = BitConverter.GetBytes(text.Length);

            byte[] packet = new byte[4 + text.Length];
            Array.Copy(length, 0, packet, 0, 4);
            Array.Copy(text, 0, packet, 4, text.Length);

            lock (socket)
            {
                int sent = 0;
                while (sent < packet.Length)
                {
                    sent = sent + socket.Send(packet, sent, packet.Length - sent, SocketFlags.None);
                }
            }
            return Task.CompletedTask;
        }

        // Closes a connection: Shutdown tells the other side we are done, Close frees the socket.
        private static void CloseSocket(Socket socket)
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
