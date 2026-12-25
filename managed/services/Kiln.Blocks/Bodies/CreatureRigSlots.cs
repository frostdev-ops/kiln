// SPDX-License-Identifier: MIT
// Which of a graph's creature points are on a joint of their own (since 0.2.0-dev.33.33). The game's graphs: the generated
// table (CreatureRigs.g.cs, tools/kfc/creature_points.py), no read. Any other graph (a copy of one of the game's that a mod
// made, with a graph step or by hand, or one it cooked): that graph's slotBoneIndexMapping, by the generator's rule (the Root
// slot and each slot that is not on the root joint), read once for each copy that is served in a world: a graph its mod
// registers again with a change is read again. A graph that cannot be read has no points, and kiln.log says so once.
namespace Kiln;

internal static class CreatureRigSlots
{
    private const string GraphType = "keen::anim_graph::runtime_graph::AnimationGraphResource2_0";
    private const string SkeletonType = "keen::ModelHierarchyResource";
    private const int SlotCount = 36;

    /// <summary>A graph as read: each game slot's joint, and how many joints its skeleton has (0: not read).
    /// <paramref name="Broken"/>: it is there and does not decode, with why.</summary>
    internal sealed record Graph(IReadOnlyList<long> Joints, int JointCount, string? Broken = null);

    // Seams for tests.
    internal static Func<Guid, (Graph? Graph, string Why)> Read = ReadGame;
    internal static Func<Guid, nuint> Served = ServedAt;  // which copy is served: 0, none
    internal static Func<Slot, uint?> GameSlot = static s => VfxSlots.TryNative(s, out var bit, out _) ? bit : null;
    internal static Func<long> Session = static () => Lifecycle.ServerSession;
    internal static Action<string> Say = static text => RegistryReads.LogOnce(LogLevel.Warn, text);

    private static readonly object Gate = new();
    private static readonly Dictionary<Guid, (nuint Copy, ulong Mask)> Masks = [];
    private static readonly HashSet<Guid> Unread = [];
    private static long _session;

    /// <summary>The mapped points of a graph, a bit per Kiln slot id. 0: none, or it cannot be read.</summary>
    internal static ulong Of(Guid graph)
    {
        if (CreatureRigs.Slots.TryGetValue(graph, out var stock)) return stock;
        if (graph == Guid.Empty) return 0;
        lock (Gate)
        {
            var session = Session();
            if (session != _session)
            {
                Masks.Clear();
                Unread.Clear();
                _session = session;
            }
            var copy = Served(graph);
            // served no more (its mod is gone): a creature in the world still has the graph it was loaded with
            if (Masks.TryGetValue(graph, out var known) && (copy == known.Copy || copy == 0)) return known.Mask;
            var (read, why) = Read(graph);
            if (read is null)  // not kept: it may be readable later
            {
                if (Unread.Add(graph)) Say(NoPoints(graph, why));
                return 0;
            }
            ulong mask = 0;
            if (read.Broken is { } broken) Say(NoPoints(graph, broken));
            else if (Mask(read) is { } found) mask = found;
            else Say(NoPoints(graph, $"its slot table has {read.Joints.Count} entries or names a joint its skeleton does not have"));
            Masks[graph] = (copy, mask);
            return mask;
        }
    }

    internal static void Reset()
    {
        lock (Gate)
        {
            Masks.Clear();
            Unread.Clear();
            _session = 0;
        }
    }

    private static string NoPoints(Guid graph, string why) =>
        $"creature visuals: the points of the animation graph {graph:D} cannot be read here ({why}): " +
        "none are listed for a creature that uses it, and no look is put on one by a stock point name";

    // tools/kfc/creature_points.py's rule: 36 entries, each a joint of the skeleton; joint 0 is where unused slots point
    private static ulong? Mask(Graph graph)
    {
        if (graph.Joints.Count != SlotCount || graph.JointCount > 0 && graph.Joints.Any(j => j >= graph.JointCount)) return null;
        ulong mask = 0;
        foreach (var slot in Enum.GetValues<Slot>())
            if (GameSlot(slot) is { } bit && bit < SlotCount && (slot == Slot.Root || graph.Joints[(int)bit] != 0))
                mask |= 1UL << (int)slot;
        return mask;
    }

    // Where the bytes the game gets for a graph lie, 0 when nothing serves it. kiln.assets never gives a served copy's place
    // to other bytes, so a graph that its mod registers again with a change is at another one.
    private static nuint ServedAt(Guid guid)
    {
        if (!ReflectedResources.Available || GameTypes.Find(GraphType) is not { } type) return 0;
        ResourceStore.ResidentView(new ResourceId(guid, type.Hash, 0), out var copy);
        return copy;
    }

    private static (Graph?, string) ReadGame(Guid guid)
    {
        if (!ReflectedResources.Available) return (null, "kiln.assets or kiln.types is not running");
        try
        {
            if (ReflectedResources.Get(guid, GraphType) is not { } graph) return (null, "there is no such resource");
            var joints = graph.GetAll<long>("slotBoneIndexMapping");
            var count = graph["hierarchy"] is Guid skeleton && ReflectedResources.Get(skeleton, SkeletonType) is { } bones
                ? bones.Get<int>("jointCount")
                : 0;
            return (new Graph(joints, count), "");
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException)
        {
            return (null, e.Message);  // gone or changed while it was read
        }
        catch (Exception e) when (MoveRuntime.Readable(e) || e is InvalidDataException or InvalidCastException or OverflowException)
        {
            return (new Graph([], 0, e.Message), "");  // the same bytes would fail again: not read on every call
        }
    }
}
