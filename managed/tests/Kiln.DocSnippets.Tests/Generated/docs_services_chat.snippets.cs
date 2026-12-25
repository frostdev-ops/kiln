// Made by tools/docs-site/snippets.py from docs/kiln/services/chat.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_chat_3
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 65 "docs/kiln/services/chat.md"
const string Channel = "mymod";
if (Capabilities.Is("kiln.chat"))        // the server half: a dedicated server, or a game that hosts
    HiddenLines.OnServer(Channel, line =>
    {
        if (line.Text == "ping") HiddenLines.SendTo(line.Sender, Channel, "pong");
    }, keep: true);                      // keep: players' lines on this channel reach only the server
if (Capabilities.Is("chat.hidden"))      // the client half
{
    HiddenLines.On(Channel, line =>
    {
        if (line.Origin == HiddenLineOrigin.Server) Log.Info($"the server says {line.Text}");
        else if (line.Origin == HiddenLineOrigin.Player) Log.Info($"{line.SenderName} says {line.Text}");
    });
}
// later, in a world:
if (!HiddenLines.Send(Channel, "ping")) Log.Info(HiddenLines.Status.ClientReason);
#line default
        }
    }
}
