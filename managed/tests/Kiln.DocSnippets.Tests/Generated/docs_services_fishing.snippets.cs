// Made by tools/docs-site/snippets.py from docs/kiln/services/fishing.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_fishing_1
{
#line 27 "docs/kiln/services/fishing.md"
public sealed class MoreFish : Mod
{
    public override void OnLoad()
    {
        if (!Fishing.Available) return;
        // a rule is for fish unless it says otherwise, so boots and treasure stay at one
        Fishing.SetCatchRule(new FishingRule(Factor: 3, Catches: FishingCatches.Fish));
    }
}
#line default
}

namespace DocSnippets.docs_services_fishing_2
{
#line 56 "docs/kiln/services/fishing.md"
public sealed class LuckyAnglers : Mod
{
    public override void OnLoad() => Events.On<FishCaughtEvent>(e =>
    {
        if (e.Kind != FishingCatch.Fish) return;
        Log.Info($"{e.Player} caught {e.Count} x {e.DisplayName}");
        e.Count += 1;          // one more than the rules gave
        // e.Canceled = true;  // or nothing at all
    });
}
#line default
}
