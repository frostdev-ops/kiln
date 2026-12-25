// Made by tools/docs-site/snippets.py from docs/kiln/services/players.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_players_2
{
    using static DocSnippets.docs_services_players_2.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 85 "docs/kiln/services/players.md"
var now = PlayerStates.AutoCollectOf(player);             // null: not in game
if (now is { On: true })
    PlayerStates.SetAutoCollect(player, false);           // held until released
PlayerStates.ReleaseAutoCollect(player);                  // the player's own menu option decides again
#line default
        }
    }
}

namespace DocSnippets.docs_services_players_10
{
    public sealed partial class Snippet { private string _file = ""; }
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

namespace DocSnippets.docs_services_players_11
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 502 "docs/kiln/services/players.md"
if (Client.TryGetOtherPlayers(out var others))
    foreach (var friend in others)
        Log.Info(friend.Position is { } at ? $"{friend.DisplayName} at {at.X:0}, {at.Z:0}" : $"{friend.DisplayName} is far away");
#line default
        }
    }
}
