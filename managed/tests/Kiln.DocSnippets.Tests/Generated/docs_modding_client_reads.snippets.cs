// Made by tools/docs-site/snippets.py from docs/kiln/modding/client-reads.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_client_reads_1
{
    using static DocSnippets.docs_modding_client_reads_1.Stubs;
    internal static class Stubs
    {
        public static void ShowMyHud() { }
        public static void HideMyHud() { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 18 "docs/kiln/modding/client-reads.md"
var now = Client.Activity;
if (now.Kind == ClientActivityKind.Playing && now.AreaLoaded == true)
    ShowMyHud();
else if (now.Kind != ClientActivityKind.Unknown)
    HideMyHud();
#line default
        }
    }
}

namespace DocSnippets.docs_modding_client_reads_2
{
    using static DocSnippets.docs_modding_client_reads_2.Stubs;
    internal static class Stubs
    {
        public static void Show(EntityId chest, InventoryContents? items, string? name) { }
        public static void HideStorage() { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 48 "docs/kiln/modding/client-reads.md"
var where = ClientBases.Standing(out var home);
if (where == ClientBaseState.Outside)
    HideStorage();
else if (where == ClientBaseState.Inside && Capabilities.Is(ClientItems.ReadCapability))
    foreach (var chest in home!.CraftingStorage)
        Show(chest, ClientItems.Read(chest), ClientItems.ContainerName(chest));
#line default
        }
    }
}

namespace DocSnippets.docs_modding_client_reads_3
{
    using static DocSnippets.docs_modding_client_reads_3.Stubs;
    internal static class Stubs
    {
        public static void PointAt(string label, WorldPosition at) { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 69 "docs/kiln/modding/client-reads.md"
if (ClientPlaces.TryGetGraves(out var graves))
    foreach (var grave in graves)
        PointAt("Your grave", grave);
if (ClientPlaces.TryGetAltars(out var altars))
    foreach (var altar in altars)
        PointAt(altar.IsPreferredSpawn ? "Home: " + altar.DisplayName : altar.DisplayName, altar.Position);
#line default
        }
    }
}
