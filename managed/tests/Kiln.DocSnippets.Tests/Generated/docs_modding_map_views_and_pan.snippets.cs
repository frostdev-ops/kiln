// Made by tools/docs-site/snippets.py from docs/kiln/modding/map-views-and-pan.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_map_views_and_pan_2
{
    using System;
    using System.Numerics;
    using Kiln;
#line 70 "docs/kiln/modding/map-views-and-pan.md"




public static class MinimapHeading
{
    // Call it from your mod's update: what the camera looks at is at the top of the minimap.
    public static void Turn(MapCanvas minimap)
    {
        if (!Map.CanvasRotationAvailable) return;  // a turned canvas would not draw here: stay north up
        if (!Capabilities.Is("camera.rendered_snapshot")) return;
        if (Camera.GetVisual() is not { Ok: true, Snapshot: { } camera }) return;
        var forward = Vector3.Transform(Vector3.UnitZ, camera.Pose.Rotation);
        minimap.Update(minimap.View with { Rotation = Math.Atan2(forward.X, forward.Z) * 180 / Math.PI });
    }
}
#line default
}

namespace DocSnippets.docs_modding_map_views_and_pan_3
{
    using Kiln;
#line 91 "docs/kiln/modding/map-views-and-pan.md"


public static class MinimapLimit
{
    // Call it from your mod's update: a round canvas the frame has no room for becomes a rectangle.
    public static void Fit(MapCanvas minimap)
    {
        if (minimap.Status == MapCanvasStatus.DrawLimit && minimap.View.Shape == MapCanvasShape.Round)
            minimap.Update(minimap.View with { Shape = MapCanvasShape.Rectangle });
    }
}
#line default
}
