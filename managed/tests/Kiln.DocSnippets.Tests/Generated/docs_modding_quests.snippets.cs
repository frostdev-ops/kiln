// Made by tools/docs-site/snippets.py from docs/kiln/modding/quests.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_quests_4
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 318 "docs/kiln/modding/quests.md"
var guide = Blocks.Define("handbook", new GuideBlock
{
    Title = UiText.Of(("en", "Mod Handbook"), ("de", "Mod-Handbuch")),
    Priority = 80,   // higher is listed first
    Pages =
    [
        new GuidePageBlock { Id = "welcome", Title = "Welcome", Text = "Open the crafting menu to begin." },
        new GuidePageBlock { Id = "tips", Title = "Tips", Text = "Stand near a workbench to see more recipes." },
    ],
});
#line default
        }
    }
}

namespace DocSnippets.docs_modding_quests_5
{
    using static DocSnippets.docs_modding_quests_5.Stubs;
    internal static class Stubs
    {
        public static Player player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 371 "docs/kiln/modding/quests.md"
// on the server: the entry with its first page, then the second page
var entry = Guides.Unlock(player, "my-mod:field-notes");
var second = Guides.Unlock(player, "my-mod:field-notes", "two");
if (!entry.Ok || !second.Ok) Log.Warn($"{entry.Reason} {second.Reason}");
#line default
        }
    }
}
