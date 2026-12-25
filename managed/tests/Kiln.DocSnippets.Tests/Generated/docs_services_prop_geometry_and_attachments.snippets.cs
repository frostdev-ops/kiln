// Made by tools/docs-site/snippets.py from docs/kiln/services/prop-geometry-and-attachments.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_prop_geometry_and_attachments_1
{
    using static DocSnippets.docs_services_prop_geometry_and_attachments_1.Stubs;
    internal static class Stubs
    {
        public static WorldPosition eye => default!;
        public static System.Numerics.Vector3 aim => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 63 "docs/kiln/services/prop-geometry-and-attachments.md"
// The first prop within 20 m along the aim, unless terrain or building blocks are in front of it.
if (!Capabilities.Is("kiln.build") || !Capabilities.Is("queries.voxel_ray")) return;
var end = new WorldPosition(eye.X + aim.X * 20, eye.Y + aim.Y * 20, eye.Z + aim.Z * 20);
var ray = Build.RaycastProps(eye, end);
if (ray.First is { } hit)
{
    // (distance 0: the eye is inside the prop's box, so nothing is in front of it)
    if (hit.Distance == 0 || Queries.RaycastVoxels(eye, hit.Point) is { Ok: true, Hit: null })
        Log.Info($"{hit.DisplayName} at {hit.Distance:0.0} m{(ray.Complete ? "" : " (something nearer may be unknown)")}");
}
#line default
        }
    }
}
