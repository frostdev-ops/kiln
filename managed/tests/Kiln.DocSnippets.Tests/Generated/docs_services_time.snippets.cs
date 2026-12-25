// Made by tools/docs-site/snippets.py from docs/kiln/services/time.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_time_6
{
    using Kiln;
    public sealed partial class Snippet : Mod
    {
#line 255 "docs/kiln/services/time.md"


uint seen = 0;
// call this from any client tick
void Watch()
{
    if (!ClientWeather.TryGetState(out var weather) || weather.Revision == seen) return;
    seen = weather.Revision;
    Console.WriteLine($"{weather.Kind}, {weather.Strength:P0}; rain {weather.Rain:P0}");
}
#line default
    }
}
