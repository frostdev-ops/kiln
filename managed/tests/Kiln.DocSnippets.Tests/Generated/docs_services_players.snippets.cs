// Made by tools/docs-site/snippets.py from docs/kiln/services/players.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_players_9
{
    public sealed partial class Snippet { private string _file = ""; }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 462 "docs/kiln/services/players.md"
// server or host (tick thread): any player's character
if (Ecs.TryGet(player.Entity, out Ecs.CharacterSetup cs))
    Log.Info($"{player.Name}: {cs.gender}, voice pack 0x{cs.voicePackId.value:x8}");

// a game client, a joined one too (inside a Kiln task or on the tick): the local player's character in the client world
var me = WorldConcurrent.Open(Client.LocalPlayer, WorldKind.Client);
if (me.IsOk && WorldConcurrent.Read<Ecs.CharacterSetup>(me.Value, "CharacterSetup") is { IsOk: true } read)
    Log.Info($"I play a {read.Value.gender} character");
#line default
        }
    }
}

namespace DocSnippets.docs_services_players_10
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 491 "docs/kiln/services/players.md"
if (Client.TryGetCharacter(out var me))
    _file = $"progress-{me.Id:N}.json";   // one file per character, whatever server it plays on
#line default
        }
    }
}
