using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ZypherServer
{
    // The server talks to three outside services: GIPHY and Google (HTTPS) and Gmail (SMTP).
    // All of them start the same way - a Socket, then TLS encryption on top of it - so that part
    // is written once in a base class, and each protocol is a class that inherits from it:
    //
    //   SecureConnection (abstract)  the Socket, the TLS and the time limit. Opens a connection in fixed steps.
    //     |-- HttpsConnection        sends one HTTP request and reads the answer        (this file)
    //     |-- SmtpConnection         the mail conversation with Gmail                    (Mailer.cs)
    //
    //   HttpMessage (abstract)       the headers and the body, the same for both directions   (this file)
    //     |-- HttpRequest            what we send:     "GET /path HTTP/1.1"
    //     |-- HttpResponse           what comes back:  "HTTP/1.1 200 OK"
    //
    // No HttpClient and no mail library: everything below is a Socket plus SslStream.

    // =================== THE BASE CLASS ===================
    internal abstract class SecureConnection : IDisposable
    {
        // Private: only this class touches the socket and the streams (encapsulation).
        private CancellationTokenSource timeout;   // cancels everything when the time limit is over
        private Socket socket;
        private NetworkStream network;
        private SslStream tls;

        // protected: only subclasses can call it. "new SecureConnection(...)" is not allowed (abstract).
        protected SecureConnection(string host, int port, int seconds)
        {
            if (string.IsNullOrWhiteSpace(host))
                throw new ArgumentException("A host name is needed");
            if (port <= 0 || port > 65535)
                throw new ArgumentException("Bad port number");

            Host = host;
            Port = port;
            timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        }

        public string Host { get; }       // read-only from outside: set once in the constructor
        public int Port { get; }

        public bool IsOpen
        {
            get { return tls != null; }
        }

        // Every kind of connection must say what it is. The base class can't know, so it is abstract.
        public abstract string ServiceName { get; }

        // Subclasses read and write through Channel, never through the socket itself.
        protected Stream Channel
        {
            get
            {
                if (tls == null)
                    throw new InvalidOperationException("Call OpenAsync first");
                return tls;
            }
        }

        // Every read and write gets this, so it stops when the time limit is over.
        protected CancellationToken Token
        {
            get { return timeout.Token; }
        }

        // The same steps for every service. Steps 2 and 4 are different for each protocol,
        // so they are virtual methods that a subclass can override (polymorphism):
        // this code calls BeforeTlsAsync, and C# runs the version of the real object (HTTPS or SMTP).
        public async Task OpenAsync()
        {
            if (IsOpen)
                return;

            // 1. A plain TCP connection.
            socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(Host, Port, Token);
            network = new NetworkStream(socket, true);   // true = closing the stream also closes the socket

            // 2. Whatever must be said before the encryption starts.
            await BeforeTlsAsync(network);

            // 3. TLS: checks the website's certificate (like a browser does) and encrypts everything after it.
            SslStream secure = new SslStream(network, true);
            SslClientAuthenticationOptions options = new SslClientAuthenticationOptions();
            options.TargetHost = Host;
            await secure.AuthenticateAsClientAsync(options, Token);
            tls = secure;

            // 4. Whatever must be said first once everything is encrypted.
            await AfterTlsAsync();
        }

        // HTTPS starts TLS right away, so by default these do nothing. SMTP overrides both.
        protected virtual Task BeforeTlsAsync(Stream plain)
        {
            return Task.CompletedTask;
        }

        protected virtual Task AfterTlsAsync()
        {
            return Task.CompletedTask;
        }

        // Writes bytes to a stream and sends them now. (Before TLS, SMTP passes the plain stream.)
        protected async Task WriteAsync(Stream stream, byte[] bytes)
        {
            await stream.WriteAsync(bytes, 0, bytes.Length, Token);
            await stream.FlushAsync(Token);
        }

        // Overrides object.ToString(), so Console.WriteLine(connection) prints something useful.
        public override string ToString()
        {
            return ServiceName + " " + Host + ":" + Port;
        }

        // "using (...)" calls this at the end, so the socket is always closed.
        public void Dispose()
        {
            if (tls != null)
                tls.Dispose();
            if (network != null)
                network.Dispose();
            if (socket != null)
                socket.Dispose();
            timeout.Dispose();
        }
    }

    // =================== HTTPS ===================
    // Websites only accept HTTPS: TLS on port 443, then a plain HTTP/1.1 request written by hand.
    internal class HttpsConnection : SecureConnection
    {
        private bool used;   // "Connection: close" = the website hangs up after one answer

        public HttpsConnection(string host) : base(host, 443, 10)
        {
        }

        public override string ServiceName
        {
            get { return "HTTPS"; }
        }

        // GET https://host/path?query
        public static async Task<HttpResponse> GetAsync(string url)
        {
            HttpRequest request = HttpRequest.Get(new Uri(url));
            return await SendOnceAsync(request);
        }

        // POST a form (key=value&key=value) to https://host/path
        public static async Task<HttpResponse> PostFormAsync(string url, Dictionary<string, string> fields)
        {
            HttpRequest request = HttpRequest.PostForm(new Uri(url), fields);
            return await SendOnceAsync(request);
        }

        // Opens a connection, sends the request, reads the answer and closes the connection.
        private static async Task<HttpResponse> SendOnceAsync(HttpRequest request)
        {
            using (HttpsConnection connection = new HttpsConnection(request.Host))
            {
                await connection.OpenAsync();
                return await connection.SendAsync(request);
            }
        }

        // Sends the request and reads the whole answer.
        public async Task<HttpResponse> SendAsync(HttpRequest request)
        {
            if (used)
                throw new InvalidOperationException("Only one request per connection");
            if (!request.Host.Equals(Host, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("The request is for a different website");
            used = true;

            await WriteAsync(Channel, request.ToBytes());

            // Read until the answer is complete (or the website closes the connection).
            // The headers are read only ONCE, to learn how long the answer will be. After that every piece is
            // only added, not copied and searched again: O(n) instead of O(n^2) for a big answer.
            const int MaxAnswerBytes = 2 * 1024 * 1024;   // 2MB
            MemoryStream data = new MemoryStream();
            byte[] buffer = new byte[16 * 1024];
            long total = HttpResponse.HeadersMissing;   // the full length of the answer, when the headers say it
            bool chunked = false;
            while (true)
            {
                int n;
                try
                {
                    n = await Channel.ReadAsync(buffer, 0, buffer.Length, Token);
                }
                catch (IOException)
                {
                    // Some websites close the connection without a goodbye. If we already got data, keep it.
                    if (data.Length > 0)
                        break;
                    throw;
                }

                if (n == 0)
                    break;   // the website closed the connection
                data.Write(buffer, 0, n);

                // A ceiling: GIPHY and Google answers are a few KB. A website (or someone pretending to be it)
                // that keeps sending must not fill the server's memory until the time limit ends.
                if (data.Length > MaxAnswerBytes)
                    throw new IOException("The answer is bigger than " + MaxAnswerBytes + " bytes");

                if (total == HttpResponse.HeadersMissing)
                    total = HttpResponse.TotalLength(data.ToArray(), out chunked);   // only until the headers have arrived

                if (total >= 0 && data.Length >= total)
                    break;   // got the whole body ("Content-Length")
                if (chunked && EndsWithLastChunk(data))
                    break;   // got the last "chunked" piece (size 0)
            }
            return HttpResponse.Parse(data.ToArray());
        }

        // Does the data end with "0\r\n\r\n" (the last, empty chunk)? Looks only at the last 5 bytes.
        private static bool EndsWithLastChunk(MemoryStream data)
        {
            if (data.Length < 5)
                return false;
            byte[] all = data.GetBuffer();   // the stream's own array (no copy); only the first data.Length bytes count
            int end = (int)data.Length;
            return all[end - 5] == (byte)'0' && all[end - 4] == 13 && all[end - 3] == 10 && all[end - 2] == 13 && all[end - 1] == 10;
        }
    }

    // =================== HTTP MESSAGES ===================
    // A request and an answer are built the same way: a first line, headers, an empty line, the body.
    // Only the first line is different, so that is the abstract part.
    internal abstract class HttpMessage
    {
        // The end of one line is \r\n. The end of all the headers is \r\n\r\n (an empty line).
        protected static byte[] LineEnd = { 13, 10 };
        protected static byte[] HeadersEnd = { 13, 10, 13, 10 };

        // Private: headers are added only through AddHeader and read only through Header (encapsulation).
        private List<string> headerNames = new List<string>();
        private List<string> headerValues = new List<string>();

        protected HttpMessage(byte[] body)
        {
            if (body == null)
                body = new byte[0];
            Body = body;
        }

        public byte[] Body { get; }

        public string Text
        {
            get { return Encoding.UTF8.GetString(Body); }
        }

        // Every subclass must say what its first line is.
        protected abstract string StartLine { get; }

        // The value of a header, or null if there is no such header.
        public string Header(string name)
        {
            for (int i = 0; i < headerNames.Count; i++)
            {
                if (headerNames[i].Equals(name, StringComparison.OrdinalIgnoreCase))
                    return headerValues[i];
            }
            return null;
        }

        protected void AddHeader(string name, string value)
        {
            headerNames.Add(name);
            headerValues.Add(value);
        }

        // The first line + the headers + the empty line, the way they are sent over the network.
        // StartLine is abstract, so this one method works for both requests and answers (polymorphism).
        protected string HeadText()
        {
            StringBuilder head = new StringBuilder();
            head.Append(StartLine).Append("\r\n");
            for (int i = 0; i < headerNames.Count; i++)
                head.Append(headerNames[i]).Append(": ").Append(headerValues[i]).Append("\r\n");
            head.Append("\r\n");
            return head.ToString();
        }

        public override string ToString()
        {
            return StartLine + " (" + Body.Length + " bytes)";
        }

        // Where a byte pattern starts inside the data (from position 'start'). -1 if it isn't there.
        protected static int IndexOf(byte[] data, byte[] pattern, int start)
        {
            for (int i = start; i <= data.Length - pattern.Length; i++)
            {
                bool same = true;
                for (int j = 0; j < pattern.Length; j++)
                {
                    if (data[i + j] != pattern[j])
                    {
                        same = false;
                        break;
                    }
                }
                if (same)
                    return i;
            }
            return -1;
        }
    }

    // =================== ONE REQUEST ===================
    internal class HttpRequest : HttpMessage
    {
        // private: the only ways to make a request are Get and PostForm below.
        private HttpRequest(string method, string host, string pathAndQuery, string formBody)
            : base(TextToBytes(formBody))
        {
            Method = method;
            Host = host;
            PathAndQuery = pathAndQuery;

            AddHeader("Host", host);
            AddHeader("User-Agent", "ZypherServer");
            AddHeader("Accept", "application/json");
            AddHeader("Connection", "close");
            if (formBody != null)
            {
                AddHeader("Content-Type", "application/x-www-form-urlencoded");
                AddHeader("Content-Length", Body.Length.ToString());
            }
        }

        public string Method { get; }
        public string Host { get; }
        public string PathAndQuery { get; }

        protected override string StartLine
        {
            get { return Method + " " + PathAndQuery + " HTTP/1.1"; }
        }

        private static byte[] TextToBytes(string text)
        {
            if (text == null)
                return null;
            return Encoding.UTF8.GetBytes(text);
        }

        public static HttpRequest Get(Uri uri)
        {
            return new HttpRequest("GET", uri.Host, uri.PathAndQuery, null);
        }

        // The form is written as key=value&key=value (with special characters escaped).
        public static HttpRequest PostForm(Uri uri, Dictionary<string, string> fields)
        {
            StringBuilder form = new StringBuilder();
            foreach (KeyValuePair<string, string> field in fields)
            {
                if (form.Length > 0)
                    form.Append('&');
                form.Append(Uri.EscapeDataString(field.Key)).Append('=').Append(Uri.EscapeDataString(field.Value));
            }
            return new HttpRequest("POST", uri.Host, uri.PathAndQuery, form.ToString());
        }

        // The whole request as bytes: the head (plain text), then the body.
        public byte[] ToBytes()
        {
            byte[] head = Encoding.ASCII.GetBytes(HeadText());
            byte[] all = new byte[head.Length + Body.Length];
            Array.Copy(head, 0, all, 0, head.Length);
            Array.Copy(Body, 0, all, head.Length, Body.Length);
            return all;
        }
    }

    // =================== ONE ANSWER ===================
    // The only way to make one is Parse, and nothing can change it afterwards (read-only properties).
    internal class HttpResponse : HttpMessage
    {
        private HttpResponse(int status, string reason, byte[] body) : base(body)
        {
            Status = status;
            Reason = reason;
        }

        public int Status { get; }      // 200 = OK, 404 = not found, ...
        public string Reason { get; }   // "OK", "Not Found", ...

        protected override string StartLine
        {
            get { return "HTTP/1.1 " + Status + " " + Reason; }
        }

        public const long HeadersMissing = -2;   // not all the headers have arrived yet
        public const long LengthUnknown = -1;    // "chunked", or no length given (read until the website closes)

        // How long the whole answer (headers + body) will be. The body's length is given either by
        // "Content-Length", or the body comes in "chunked" pieces and the last piece has size 0.
        public static long TotalLength(byte[] data, out bool chunked)
        {
            chunked = false;
            int headEnd = IndexOf(data, HeadersEnd, 0);
            if (headEnd < 0)
                return HeadersMissing;
            string headers = Encoding.ASCII.GetString(data, 0, headEnd);

            string lengthText = RawHeader(headers, "Content-Length");
            int bodyLength;
            if (lengthText != null && int.TryParse(lengthText, out bodyLength))
                return headEnd + 4 + bodyLength;

            chunked = IsChunked(headers);
            return LengthUnknown;
        }

        public static HttpResponse Parse(byte[] data)
        {
            int headEnd = IndexOf(data, HeadersEnd, 0);
            if (headEnd < 0)
                throw new IOException("Bad HTTP answer");

            // The first line, for example "HTTP/1.1 200 OK".
            string headers = Encoding.ASCII.GetString(data, 0, headEnd);
            string[] lines = headers.Split("\r\n");
            string[] first = lines[0].Split(' ', 3);
            int status = int.Parse(first[1]);
            string reason = "";
            if (first.Length > 2)
                reason = first[2];

            // The body: everything after the empty line.
            int bodyStart = headEnd + 4;
            byte[] body;
            if (IsChunked(headers))
            {
                body = DecodeChunked(data, bodyStart);
            }
            else
            {
                body = new byte[data.Length - bodyStart];
                Array.Copy(data, bodyStart, body, 0, body.Length);
            }

            HttpResponse response = new HttpResponse(status, reason, body);
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0)
                    response.AddHeader(lines[i].Substring(0, colon).Trim(), lines[i].Substring(colon + 1).Trim());
            }
            return response;
        }

        // A "chunked" body:  <size in hex>\r\n<bytes>\r\n  <size>\r\n<bytes>\r\n ...  0\r\n\r\n
        private static byte[] DecodeChunked(byte[] data, int position)
        {
            MemoryStream output = new MemoryStream();
            while (position < data.Length)
            {
                int lineEnd = IndexOf(data, LineEnd, position);
                if (lineEnd < 0)
                    break;

                string sizeText = Encoding.ASCII.GetString(data, position, lineEnd - position);
                sizeText = sizeText.Split(';')[0].Trim();
                int size = Convert.ToInt32(sizeText, 16);   // the size is written in hex
                if (size == 0)
                    break;

                position = lineEnd + 2;
                int available = Math.Min(size, data.Length - position);
                output.Write(data, position, available);
                position = position + size + 2;   // skip the piece and the \r\n after it
            }
            return output.ToArray();
        }

        private static bool IsChunked(string headers)
        {
            string value = RawHeader(headers, "Transfer-Encoding");
            if (value == null)
                return false;
            return value.ToLowerInvariant().Contains("chunked");
        }

        // Looks for a header in the raw text of the headers (before the answer is fully read).
        private static string RawHeader(string headers, string name)
        {
            string[] lines = headers.Split("\r\n");
            foreach (string line in lines)
            {
                int colon = line.IndexOf(':');
                if (colon > 0 && line.Substring(0, colon).Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                    return line.Substring(colon + 1).Trim();
            }
            return null;
        }
    }

    // =================== CHECKING THE SERVICES AT START ===================
    internal partial class Program
    {
        // Runs once when the server starts: opens every service that is set up and prints if it works.
        // The list holds the base type, SecureConnection. Each OpenAsync call runs the steps of the
        // real object - straight TLS for HTTPS, EHLO + STARTTLS first for SMTP. That is polymorphism.
        private static async Task CheckServicesAsync()
        {
            List<SecureConnection> services = new List<SecureConnection>();
            if (GiphyApiKey != "")
                services.Add(new HttpsConnection("api.giphy.com"));
            if (GoogleReady())
                services.Add(new HttpsConnection("oauth2.googleapis.com"));
            if (SmtpUser != "")
                services.Add(new SmtpConnection(SmtpHost, SmtpPort));

            foreach (SecureConnection service in services)
            {
                try
                {
                    await service.OpenAsync();
                    Console.WriteLine("[CHECK] " + service.ToString() + ": OK");
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[CHECK] " + service.ToString() + ": not reachable (" + ex.Message + ")");
                }
                finally
                {
                    service.Dispose();
                }
            }
        }
    }
}
