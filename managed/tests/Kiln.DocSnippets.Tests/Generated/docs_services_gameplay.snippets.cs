// Made by tools/docs-site/snippets.py from docs/kiln/services/gameplay.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_gameplay_3
{
    using static DocSnippets.docs_services_gameplay_3.Stubs;
    internal static class Stubs
    {
        public static void Recount(CellBox box) { }
        public static void RecountAround(WorldPosition at) { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 100 "docs/kiln/services/gameplay.md"
// the game's own building: placing, taking down, the hammer's terrain tools
Events.On<BuildEvent>(e =>
{
    if (e.ChangedCells() is not { } cells) { RecountAround(e.Position); return; }   // e.ChangedCellsReason() says why
    if (!cells.IsEmpty) Recount(cells);                                          // empty: a prop, or a zone refused it
});

// Kiln's own edits (writes, shapes, pastes, undo and redo, jobs)
Events.On<BuildEditEvent>(e =>
{
    if (!e.ChangedCells.IsEmpty) Recount(e.ChangedCells);
});
#line default
        }
    }
}
