using System;
using System.Threading.Tasks;

namespace Zypher
{
    // A live, encrypted side channel inside a chat. Today it carries the drawing strokes (Ink.cs).
    //
    // Lines travel as   GAME|chat|ENC1:...   - encrypted with the chat key like every other message,
    // so the server only relays scrambled text, and nothing is stored.
    // (The name comes from the chat games, which used the same channel. Keeping it means the server
    //  needs no change and the games can be added back later.)
    public static class GameChannel
    {
        public static async Task<bool> SendAsync(int conversationId, string payload)
        {
            try
            {
                string secret = ChatCrypto.EncryptTextCached(conversationId, payload)
                                ?? await ChatCrypto.EncryptTextAsync(conversationId, payload);
                if (secret == null) return false;
                await UserSession.Connection.SendLineAsync("GAME|" + conversationId + "|" + secret);
                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                return false;
            }
        }
    }
}
