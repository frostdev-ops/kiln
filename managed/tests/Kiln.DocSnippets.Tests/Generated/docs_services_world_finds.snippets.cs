// Made by tools/docs-site/snippets.py from docs/kiln/services/world-finds.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_world_finds_1
{
    using Kiln;
    using static DocSnippets.docs_services_world_finds_1.Stubs;
    internal static class Stubs
    {
        public static WorldPosition playerPos => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 18 "docs/kiln/services/world-finds.md"


await WorldFinds.WhenReady(); // the index is built in the background, from the first ask on
var area = WorldBox.Around(playerPos, 300);

var clams = WorldFinds.InBox(area, WorldFindKind.PearlClams);
var spots = WorldFinds.InBox(area, WorldFindKind.FishingSpots);
var doors = WorldFinds.InBox(area, WorldFindKind.SecretDoors);
var braziers = WorldFinds.InBox(area, WorldFindKind.ByTemplate("*Brazier*"));

foreach (var found in clams)
    Log.Info($"{found.DisplayName} at {found.Position} (looted: {found.Looted})");
#line default
        }
    }
}

namespace DocSnippets.docs_services_world_finds_2
{
    using static DocSnippets.docs_services_world_finds_2.Stubs;
    internal static class Stubs
    {
        public static WorldPosition pos => default!;
        public static int col => default!;
        public static int row => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 61 "docs/kiln/services/world-finds.md"
if (WorldFinds.InWater(pos))
    Log.Info($"Water surface at {WorldFinds.WaterAt(pos)!.Value.SurfaceY:0.0} m");

// 2D water mask over a 1 km x 1 km box (north-to-south rows, NaN where dry)
var water = WorldFinds.ReadWaterMask(new WorldBox(2000, 2000, 3000, 3000), columns: 256, rows: 256);
if (water is not null && water.HasWater(col, row))
    Log.Info($"Surface {water.SurfaceY[row * water.Columns + col]:0.0} m");
#line default
        }
    }
}

namespace DocSnippets.docs_services_world_finds_3
{
    using static DocSnippets.docs_services_world_finds_3.Stubs;
    internal static class Stubs
    {
        public static WorldPosition pos => default!;
        public static int col => default!;
        public static int row => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 75 "docs/kiln/services/world-finds.md"
if (WorldFinds.RoofAt(pos) is { UnderRoof: true } roof)
    Log.Info($"Under terrain roof at y={roof.RoofY:0.0} m ({roof.Headroom:0.0} m headroom)");

var caves = WorldFinds.ReadCaveMask(new WorldBox(2000, 2000, 3000, 3000), columns: 256, rows: 256);
if (caves is not null && caves.HasCave(col, row))
    Log.Info($"Cave roof at y={caves.RoofY[row * caves.Columns + col]:0.0} m");
#line default
        }
    }
}
