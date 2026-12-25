// Made by tools/docs-site/snippets.py from docs/kiln/services/rules.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_rules_4
{
    using static DocSnippets.docs_services_rules_4.Stubs;
    internal static class Stubs
    {
        public static PlayerRef player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 980 "docs/kiln/services/rules.md"
// three jumps in the air for everyone, and a jump out of a fall leaves the character going up at 8 m/s or more
RuleSet jumps = Rules.Apply(RuleScope.Everyone, new PlayerRules { AirJumps = 3, AirJumpSpeed = 8 });

// on the server: this player gets the jumps it has used back, without landing
var key = PlayerKeys.Of(player);
if (Gate.Read(CharacterState.AirJumpsUsed, key) > 0)
    Gate.Write(CharacterState.AirJumpsUsed, key, 0);

// when the mod's effect ends
jumps.Dispose();
#line default
        }
    }
}
