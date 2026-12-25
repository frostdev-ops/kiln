// Made by tools/docs-site/snippets.py from docs/kiln/services/world.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_world_2
{
    using static DocSnippets.docs_services_world_2.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
        public static WorldPosition far => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 93 "docs/kiln/services/world.md"
var r = await Teleport.To(player, far, new TeleportOptions { WaitForGround = true, GroundWait = TimeSpan.FromSeconds(20) });
if ((r.Flags & TeleportFlags.NotLoaded) != 0) Log.Info("the place did not load in time: not moved");
#line default
        }
    }
}

namespace DocSnippets.docs_services_world_3
{
    using static DocSnippets.docs_services_world_3.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
        public static WorldPosition home => default!;
        public static bool Forbidden(WorldPosition to) => false;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 109 "docs/kiln/services/world.md"
var cast = Teleport.Cast(player, home, new TeleportCastOptions { FindGround = true });
await cast.Completion;                              // Arrived or Canceled
if (cast.State == TeleportCastState.Canceled) Log.Info($"not home: {cast.End} {cast.Reason}");

Events.On<TeleportCastEvent>(e =>                   // every travel, the game's own from the map and altars too
{
    if (e.State != TeleportCastState.Landing) return;
    if (e.Cast.Target is { } to && Forbidden(to)) e.Cast.Cancel();   // or e.Cast.SetTarget(elsewhere)
});
#line default
        }
    }
}
