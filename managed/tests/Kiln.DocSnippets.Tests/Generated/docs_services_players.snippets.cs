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
