// SPDX-License-Identifier: MIT
// What a BuildEvent's ChangedBox is (1.0). kiln.gameplay works out the box of a keyed dismantle (the block the game looks
// up) and of a terraforming call (its sphere). A block placement's cells are the shape's, so its box comes from the
// shape item's own placement box: read only when a mod asks.
namespace Kiln;

internal static class BuildBoxes
{
    // Extra room round a box worked out from a centre and a reach, in metres: the cell the edge falls in and the next one.
    private const double Margin = 1.0;

    // The farthest a shape reaches from the point it is placed at, in metres, however it is turned; null with a reason when
    // the item's data cannot be read. Tests replace it.
    internal static Func<uint, (double? Reach, string Reason)> ShapeReach = ReadShapeReach;

    internal static (BuildChangeBox? Box, string Reason) Of(BuildEvent e)
    {
        // Refused before the game's code ran: nothing changed. A prop is an entity, not a cell. (RefusedByGame is not here:
        // on a failure the game rolls back the inventory, never voxels.)
        if (e.Outcome is BuildOutcome.DeniedByZone or BuildOutcome.DeniedByObject
            || e.Kind is BuildKind.PlaceProp or BuildKind.PickUpProp)
            return (new BuildChangeBox(e.Position, e.Position, true), "");
        if (e.NativeBox is { } box) return (box, "");
        switch (e.Kind)
        {
            case BuildKind.PlaceBlock:
                var (reach, why) = ShapeReach(e.ItemId);
                if (reach is not { } r) return (null, why);
                r += Margin;
                var at = e.Position;
                return (new BuildChangeBox(new(at.X - r, at.Y - r, at.Z - r), new(at.X + r, at.Y + r, at.Z + r), false), "");
            case BuildKind.Dismantle:
                return (null, "this dismantle does not say which block was removed");
            default:
                return (null, "the game did not say how far this terraforming reaches");
        }
    }

    // The item's placement box, read from the running game's item data. A shape's cells sit inside it, seen from the point
    // the shape was placed at. Which corner that point is does not matter here: the box reaches as far as its longest span
    // each way, so every turn and every choice of corner is inside.
    private static (double? Reach, string Reason) ReadShapeReach(uint item)
    {
        try
        {
            if (Content.ItemData.Get(item) is not { } data) return (null, $"the game data of item {item} is not there");
            var sum = 0.0;
            foreach (var axis in "xyz")
            {
                var low = data.GetNumber($"equipment.placementAABBmin.{axis}");
                var high = data.GetNumber($"equipment.placementAABBmax.{axis}");
                var reach = Math.Max(Math.Max(Math.Abs(low), Math.Abs(high)), high - low);
                sum += reach * reach;
            }
            return sum > 0 && double.IsFinite(sum) ? (Math.Sqrt(sum), "") : (null, $"item {item} has no placement box");
        }
        catch (Exception e) when (e is InvalidOperationException or KeyNotFoundException or ArgumentException
            or NotSupportedException or FormatException)
        {
            return (null, $"the placement box of item {item} could not be read: {e.Message}");
        }
    }
}
