// Made by tools/docs-site/snippets.py from docs/kiln/modding/blocks.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_blocks_5
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 306 "docs/kiln/modding/blocks.md"
var dazed = Blocks.Define("dazed", new StatusBlock
{
    Name = "Dazed", Seconds = 2,
    Controls = StatusControl.Stun,   // a creature stands still; a player can't move, attack, cast, block or use items
    StunPlayers = true,              // left out: true in a mod made for mod API 1.0.0, false in a 0.x mod
});
Blocks.Define("daze", new EffectBlock { Applies = dazed });
#line default
        }
    }
}
