using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace ZypherServer
{
    // Sends the verification-code emails through Gmail, with a Socket (no mail library).
    //
    // SMTP is a text conversation. We send one command line, the server answers with a 3-digit code:
    //   server: 220 ready                 we: EHLO zypher         server: 250 (hello + what it supports)
    //   we: STARTTLS                      server: 220             -> from here on everything is encrypted
    //   we: EHLO zypher, AUTH LOGIN, user, password (base64)       server: 235 (logged in)
    //   we: MAIL FROM, RCPT TO, DATA, the email itself, "."        server: 250 (accepted)
    //   we: QUIT
    //
    // SmtpConnection inherits the Socket + TLS part from SecureConnection (WebRequests.cs).
    // Unlike HTTPS, SMTP starts without encryption, so it overrides BeforeTlsAsync and AfterTlsAsync.
    internal class SmtpConnection : SecureConnection
    {
        private string user;   // set by LoginAsync. MAIL FROM must be the account that logged in.

        public SmtpConnection(string host, int port) : base(host, port, 20)
        {
        }

        public override string ServiceName
        {
            get { return "SMTP"; }
        }

        public bool IsLoggedIn
        {
            get { return user != null; }
        }

        // Before TLS: wait for the greeting, say hello and ask to switch to TLS.
        protected override async Task BeforeTlsAsync(Stream plain)
        {
            await ExpectReplyAsync(plain, "220");
            await CommandAsync(plain, "EHLO zypher", "250");
            await CommandAsync(plain, "STARTTLS", "220");
        }

        // After TLS the mail server forgets what was said before, so we say hello again.
        protected override async Task AfterTlsAsync()
        {
            await CommandAsync(Channel, "EHLO zypher", "250");
        }

        // AUTH LOGIN: the user name and the password are sent in base64.
        public async Task LoginAsync(string userName, string password)
        {
            await CommandAsync(Channel, "AUTH LOGIN", "334");
            await CommandAsync(Channel, Convert.ToBase64String(Encoding.UTF8.GetBytes(userName)), "334");
            await CommandAsync(Channel, Convert.ToBase64String(Encoding.UTF8.GetBytes(password)), "235");
            user = userName;
        }

        public async Task SendMailAsync(string shownFrom, string to, string subject, string text)
        {
            if (user == null)
                throw new InvalidOperationException("Call LoginAsync first");

            await CommandAsync(Channel, "MAIL FROM:<" + user + ">", "250");
            await CommandAsync(Channel, "RCPT TO:<" + to + ">", "25");   // 250 or 251 are both fine
            await CommandAsync(Channel, "DATA", "354");

            StringBuilder email = new StringBuilder();
            email.Append("From: Zypher <").Append(shownFrom).Append(">\r\n");
            email.Append("To: <").Append(to).Append(">\r\n");
            email.Append("Subject: ").Append(subject).Append("\r\n");
            email.Append("Date: ").Append(DateTime.UtcNow.ToString("R")).Append("\r\n");
            email.Append("MIME-Version: 1.0\r\n");
            email.Append("Content-Type: text/plain; charset=utf-8\r\n");
            email.Append("Content-Transfer-Encoding: 8bit\r\n");
            email.Append("\r\n");   // an empty line: the headers end, the text starts

            string[] lines = text.Replace("\r\n", "\n").Split('\n');
            foreach (string line in lines)
            {
                // A line that is only "." ends the email, so a line that starts with "." gets one more "." in front.
                if (line.StartsWith("."))
                    email.Append('.');
                email.Append(line).Append("\r\n");
            }
            email.Append('.');   // the end of the email

            await CommandAsync(Channel, email.ToString(), "250");
        }

        public async Task QuitAsync()
        {
            try
            {
                await CommandAsync(Channel, "QUIT", "221");
            }
            catch
            {
                // The email was already sent, so a problem here doesn't matter.
            }
        }

        // Adds to the text of the base class instead of replacing it.
        public override string ToString()
        {
            string text = base.ToString();
            if (IsLoggedIn)
                text = text + " (logged in)";
            return text;
        }

        // Sends one command line and checks that the answer starts with the expected code.
        private async Task CommandAsync(Stream channel, string command, string expectedCode)
        {
            await WriteAsync(channel, Encoding.UTF8.GetBytes(command + "\r\n"));
            await ExpectReplyAsync(channel, expectedCode);
        }

        private async Task ExpectReplyAsync(Stream channel, string expectedCode)
        {
            string reply = await ReadReplyAsync(channel);
            if (!reply.StartsWith(expectedCode))
                throw new IOException("Mail server answered: " + reply.Trim());
        }

        // An answer can be several lines: "250-first", "250-second", "250 last".
        // The last line has a space after the code instead of a dash.
        // A real SMTP answer is a few lines; more than MaxReplyChars means something is wrong, so stop reading.
        private const int MaxReplyChars = 64 * 1024;

        private async Task<string> ReadReplyAsync(Stream channel)
        {
            StringBuilder reply = new StringBuilder();
            StringBuilder line = new StringBuilder();
            byte[] one = new byte[1];
            while (true)
            {
                int n = await channel.ReadAsync(one, 0, 1, Token);
                if (n == 0)
                    throw new IOException("The mail server closed the connection");
                if (reply.Length + line.Length > MaxReplyChars)
                    throw new IOException("The mail server's answer is too long");

                if (one[0] != (byte)'\n')
                {
                    line.Append((char)one[0]);
                    continue;
                }

                // A whole line arrived.
                string text = line.ToString().TrimEnd('\r');
                line.Clear();
                reply.Append(text).Append('\n');
                if (text.Length < 4 || text[3] == ' ')
                    return reply.ToString();
            }
        }
    }

    // =================== THE EMAILS THE SERVER SENDS ===================
    // Both emails carry a one-time code, but each one explains a different situation.
    // The base class builds the text; each subclass fills in only its own parts:
    //
    //   CodeEmail (abstract)      the code, the address, how long the code is valid, the layout of the text
    //     |-- SignUpEmail         "Welcome to Zypher!"           (after REGISTER)
    //     |-- PasswordResetEmail  "Reset your Zypher password"   (after FORGOT)
    internal abstract class CodeEmail
    {
        protected CodeEmail(string to, string code, int minutes)
        {
            if (string.IsNullOrWhiteSpace(to) || !to.Contains("@"))
                throw new ArgumentException("Not an email address");
            if (code == null || code.Length != 6)
                throw new ArgumentException("A code has 6 digits");
            To = to;
            Code = code;
            Minutes = minutes;
        }

        public string To { get; }          // read-only: set once in the constructor
        public string Code { get; }
        public int Minutes { get; }

        public abstract string Purpose { get; }       // "sign-up" / "password reset"
        protected abstract string Intro { get; }      // the first line, different for each email

        public virtual string Subject
        {
            get { return "Your Zypher verification code"; }
        }

        protected virtual string Footer
        {
            get { return "If you didn't request this, you can ignore this email."; }
        }

        // The same layout for every email. The parts in the middle come from the real subclass (polymorphism).
        public string BuildText()
        {
            return Intro + "\n\n" +
                   "Your Zypher " + Purpose + " code is: " + Code + "\n\n" +
                   "It expires in " + Minutes + " minutes.\n" +
                   Footer;
        }

        // Used in the console log. On purpose it does NOT show the code.
        public override string ToString()
        {
            return Purpose + " email to " + To;
        }
    }

    internal class SignUpEmail : CodeEmail
    {
        public SignUpEmail(string to, string code, int minutes) : base(to, code, minutes)
        {
        }

        public override string Purpose
        {
            get { return "sign-up"; }
        }

        protected override string Intro
        {
            get { return "Welcome to Zypher! Enter this code in the app to finish creating your account."; }
        }
    }

    internal class PasswordResetEmail : CodeEmail
    {
        public PasswordResetEmail(string to, string code, int minutes) : base(to, code, minutes)
        {
        }

        public override string Purpose
        {
            get { return "password reset"; }
        }

        public override string Subject
        {
            get { return "Reset your Zypher password"; }
        }

        protected override string Intro
        {
            get { return "Somebody asked to reset the password of your Zypher account."; }
        }

        protected override string Footer
        {
            get { return "If it wasn't you, ignore this email. Your password stays the same."; }
        }
    }

    // =================== HOW THE SERVER SENDS AN EMAIL ===================
    internal partial class Program
    {
        private static async Task SmtpSendAsync(string to, string subject, string text)
        {
            string user = SmtpUser.Trim();
            string from = FromAddress.Trim();
            if (from == "")
                from = user;

            using (SmtpConnection mail = new SmtpConnection(SmtpHost, SmtpPort))
            {
                await mail.OpenAsync();
                await mail.LoginAsync(user, CleanPassword(SmtpPass));   // Gmail shows app passwords with spaces
                await mail.SendMailAsync(from, to, subject, text);
                await mail.QuitAsync();
            }
        }
    }
}
