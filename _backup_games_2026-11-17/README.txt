The chat games as they were on 17/11/2026 (already using the new themes).

To bring them back:
1. Copy the ChatGames folder back into Zypher\Zypher\ (but NOT Ink.cs - it now lives in Zypher\Zypher\Ink.cs).
2. In ChatGames\Games.cs delete the GameChannel class (it now lives in Zypher\Zypher\GameChannel.cs).
3. Copy ChatPage.xaml and ChatPage.xaml.cs from here over the current ones
   (or ask Claude to re-add the games button and the invite handling to the current ChatPage).
The server needs no change: it still relays GAME| lines.
