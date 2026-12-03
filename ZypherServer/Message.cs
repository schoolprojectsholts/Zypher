using System;
using System.IO;

namespace ZypherServer
{
    // One message of a chat, as it is stored in the chat_messages table.
    // The server can't read it: Content is encrypted text ("ENC1:..."), or the name of an
    // encrypted photo file, depending on Kind.
    internal class Message
    {
        public long Id { get; }
        public int ChatId { get; }
        public string Sender { get; }
        public string Content { get; }
        public string Kind { get; }          // "text", "image", "once" (view-once photo), "gif" or "poll"

        // For a view-once photo: was it already opened? (filled in by OpenChatAsync)
        public bool Opened { get; set; }

        public Message(long id, int chatId, string sender, string content, string kind)
        {
            Id = id;
            ChatId = chatId;
            Sender = sender;
            Content = content;
            Kind = kind;
        }

        public bool IsViewOnce
        {
            get { return Kind == "once"; }
        }

        public bool IsPoll
        {
            get { return Kind == "poll"; }
        }

        // The line the app gets for this message when it opens the chat:
        //   HIST|chat|id|sender|text        HISTGIF|...|link        HISTPOLL|...|poll
        //   HISTIMG|...|ENC2:photo          HISTONCE|...|pending/opened
        // imageFolder = where the photo files are kept.
        public string ToHistoryLine(string imageFolder)
        {
            string start = ChatId + "|" + Id + "|" + Sender + "|";

            if (Kind == "gif")
                return "HISTGIF|" + start + Content;
            if (Kind == "poll")
                return "HISTPOLL|" + start + Content;
            if (Kind == "once")
            {
                // The photo itself is NOT sent here: the receiver asks for it when they tap it (VIEWONCE).
                if (Opened)
                    return "HISTONCE|" + start + "opened";
                return "HISTONCE|" + start + "pending";
            }
            if (Kind == "image")
            {
                string path = Path.Combine(imageFolder, Path.GetFileName(Content));
                if (!File.Exists(path))
                    return "HIST|" + start + "[photo no longer available]";

                return "HISTIMG|" + start + PhotoPrefix(path) + Convert.ToBase64String(File.ReadAllBytes(path));
            }
            return "HIST|" + start + Content;
        }

        // How the bytes of a saved photo file must be labelled for the app:
        //   .enc2 = "ENC2:" (new: with key version and AAD)   .enc = "ENC1:" (older)   anything else = a very old plain JPEG
        public static string PhotoPrefix(string path)
        {
            if (path.EndsWith(".enc2"))
                return "ENC2:";
            if (path.EndsWith(".enc"))
                return "ENC1:";
            return "";
        }

        public override string ToString()
        {
            return "message " + Id + " (" + Kind + ") from " + Sender + " in chat " + ChatId;
        }
    }

    // One row of the chat list (the left panel of the app).
    internal class ChatSummary
    {
        public int Id { get; set; }
        public string Type { get; set; }         // "dm" or "group"
        public string Title { get; set; }        // the group's name, or the other person's (display) name, one line
        public string OtherUser { get; set; }    // in a direct chat: the other person's username ("" in a group)
        public string LastSender { get; set; }   // who sent the last message ("" = no messages)
        public string LastKind { get; set; }     // the kind of the last message ("" = no messages)
        public string LastText { get; set; }     // the last text message, still encrypted (the app unlocks it)

        // The line for the app: id<TAB>type<TAB>title<TAB>preview<TAB>other<TAB>sender<TAB>kind<TAB>text
        public string ToLine()
        {
            string preview = "";
            if (LastKind == "")
                preview = "No messages yet";

            return Id + "\t" + Type + "\t" + Title + "\t" + preview + "\t" +
                   OtherUser + "\t" + LastSender + "\t" + LastKind + "\t" + LastText;
        }
    }
}
