// Made by tools/docs-site/snippets.py from docs/kiln/services/time.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_time_4
{
    using static DocSnippets.docs_services_time_4.Stubs;
    internal static class Stubs
    {
        public static WorldPosition place => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 120 "docs/kiln/services/time.md"
if (Time.WindAvailable)
{
    CloudDrift? drift = Time.CloudDrift;                 // the game's own: Direction, Speed (10..35 m/s), Heading
    PlaceWeather? there = Time.WeatherAt(place);         // the game's own: Clear, Rain, Snow, Blizzard (sum 1)
    if (Time.KilnWindAt(place) is { } wind)              // Kiln's own number, not the game's
        Log.Info($"{wind.DisplayName} {wind.Strength:0.00}, drift {drift?.Speed ?? 0:0} m/s, {there?.DisplayName}");
}
#line default
        }
    }
}

namespace DocSnippets.docs_services_time_5
{
    using static DocSnippets.docs_services_time_5.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
        public static WorldPosition flame => default!;
        public static void PutOut() { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 181 "docs/kiln/services/time.md"
if (Time.WindAvailable && !PlayerStates.Is(player, PlayerStateId.Sheltered) &&
    Time.KilnWindAt(flame) is { Force: >= KilnWindForce.Strong })
    PutOut();
#line default
        }
    }
}
