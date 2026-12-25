// SPDX-License-Identifier: MIT
// A line against the props' boxes (1.0): the props PropsOverlapping finds in the box around the line, each tested against
// the line with its own box. No second index of props; docs/kiln/services/prop-geometry-and-attachments.md.
namespace Kiln;

/// <summary>A prop a line meets (<see cref="Build.RaycastProps"/>). Since 1.0.</summary>
/// <param name="Prop">The prop and the box the line met: <see cref="PropGeometry.Collider"/>, or
/// <see cref="PropGeometry.Model"/> when the model extent was asked for.</param>
/// <param name="Point">Where the line enters that box, in world metres; the start of the line when it starts inside.</param>
/// <param name="Distance">Metres from the start of the line to <paramref name="Point"/>.</param>
public sealed record PropRayHit(PropGeometry Prop, WorldPosition Point, double Distance)
{
    /// <summary>The prop's name as players read it; never null or empty.</summary>
    public string DisplayName => Prop?.DisplayName ?? "Prop";
}

/// <summary>The props a line meets, nearest first (<see cref="Build.RaycastProps"/>). Since 1.0.</summary>
/// <param name="Hits">Every prop whose box the line is known to meet, nearest first (the same distance: by entity id).</param>
/// <param name="Complete">True when every loaded candidate was decided and the cells of the box around the line were
/// resident. When false, a prop may be missing, also one nearer than the first hit.</param>
/// <param name="Reason">Why the answer is incomplete, as players read it; empty when <paramref name="Complete"/>.</param>
public sealed record PropRayResult(IReadOnlyList<PropRayHit> Hits, bool Complete, string Reason)
{
    /// <summary>The nearest hit, or null when the line meets no known prop.</summary>
    public PropRayHit? First => Hits is { Count: > 0 } ? Hits[0] : null;

    /// <summary>Candidates examined (top-level props of the filter that are loaded).</summary>
    public int Scanned { get; init; }

    /// <summary>Candidates whose box could neither be met nor ruled out.</summary>
    public int Undecided { get; init; }

    /// <summary>The answer as players read it; never null or empty.</summary>
    public string DisplayName => Hits is null ? "Props" : Hits.Count == 1
        ? Complete ? "1 prop" : "1 prop (maybe more)"
        : Complete ? $"{Hits.Count} props" : $"{Hits.Count} props (maybe more)";
}

public static partial class Build
{
    /// <summary>The props of <paramref name="filter"/> that the straight line from <paramref name="from"/> to
    /// <paramref name="to"/> meets, nearest first, read on the server world's step (a host's too). Each prop is tested
    /// with one box: the box around its authored collision shapes (<see cref="PropExtent.Collider"/>, also on dedicated
    /// servers) or around its drawn model (<see cref="PropExtent.Model"/>). A hit means the line passes through that box,
    /// not that it touches the prop's surface: a line through the gap under a table hits the table. Terrain, building
    /// blocks, players and creatures neither stop the line nor appear; compare <c>Queries.RaycastVoxels</c> for what
    /// the ground and walls of blocks hide. Since 1.0.</summary>
    /// <remarks>Costs what <see cref="PropsOverlapping"/> over the box around the line costs: one scan of the loaded
    /// entities, so ask when something happens, not for every prop or every step. A long slanted line has a large box
    /// around it; <see cref="PropRayResult.Complete"/> is about that whole box.</remarks>
    /// <exception cref="ArgumentException">A coordinate is NaN or infinite.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="extent"/> is not a <see cref="PropExtent"/> or the filter has unknown bits.</exception>
    /// <exception cref="KilnUnavailableException">kiln.build is not running, or is older than prop extents.</exception>
    /// <exception cref="BuildException">No server world runs in this process (a joined client or the menu).</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static PropRayResult RaycastProps(WorldPosition from, WorldPosition to, PropExtent extent = PropExtent.Collider,
        PropFilter filter = PropFilter.Static)
    {
        if (!Finite(from)) throw new ArgumentException("an end of the line is NaN or infinite", nameof(from));
        if (!Finite(to)) throw new ArgumentException("an end of the line is NaN or infinite", nameof(to));
        var near = Overlapping(from, to, extent, filter, "Build.RaycastProps");
        double x = to.X - from.X, y = to.Y - from.Y, z = to.Z - from.Z;
        var length = Math.Sqrt(x * x + y * y + z * z);
        var hits = new List<PropRayHit>();
        foreach (var prop in near.Matches)
        {
            if ((extent == PropExtent.Collider ? prop.Collider : prop.Model) is not { } box) continue;
            if (!LineBox.Enters(box, from, to, out var t)) continue;
            hits.Add(new PropRayHit(prop, new(from.X + x * t, from.Y + y * t, from.Z + z * t), length * t));
        }
        hits.Sort(static (a, b) => a.Distance != b.Distance
            ? a.Distance.CompareTo(b.Distance)
            : a.Prop.Prop.Entity.Value.CompareTo(b.Prop.Prop.Entity.Value));
        return new PropRayResult(hits, near.Complete, near.Reason) { Scanned = near.Scanned, Undecided = near.Undecided };
    }
}

/// <summary>A line segment against a closed box.</summary>
internal static class LineBox
{
    /// <summary>Whether the segment from <paramref name="from"/> to <paramref name="to"/> meets the box; touching counts.
    /// <paramref name="t"/> is how far along the segment it first does, 0 to 1.</summary>
    public static bool Enters(WorldAabb box, WorldPosition from, WorldPosition to, out double t)
    {
        double first = 0, last = 1;
        var met = Clip(from.X, to.X - from.X, box.Min.X, box.Max.X, ref first, ref last) &&
                  Clip(from.Y, to.Y - from.Y, box.Min.Y, box.Max.Y, ref first, ref last) &&
                  Clip(from.Z, to.Z - from.Z, box.Min.Z, box.Max.Z, ref first, ref last);
        t = met ? first : 0;
        return met;
    }

    // Narrows [first, last] to the part of the segment between the two faces of one axis.
    private static bool Clip(double start, double step, double min, double max, ref double first, ref double last)
    {
        if (step == 0) return start >= min && start <= max;
        double enter = (min - start) / step, leave = (max - start) / step;
        if (enter > leave) (enter, leave) = (leave, enter);
        first = Math.Max(first, enter);
        last = Math.Min(last, leave);
        return first <= last;
    }
}
