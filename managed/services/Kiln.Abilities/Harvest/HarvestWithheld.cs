// SPDX-License-Identifier: MIT
// HarvestDrops.None (since 0.2.0-dev.33.31). The game's mining_node_events gives a hit's drops only while the new
// "drops left" is under the node's DynamicMiningNode.remainingDropCount, so a node with none left pays nothing to
// anyone (docs/re/combat.md "Resource nodes and harvest hits"). Kiln writes that before the blow and, when the node is
// still standing a little later (the game refused the blow, or a mod's damage handler softened it), writes back what
// it had. A felled node is never given its drops back: the game would pay them to a later hit on the falling tree.
// Tick thread only.
namespace Kiln;

internal static class HarvestWithheld
{
    internal const string UnreadableText = "the node's drop state cannot be read on this build, so its drops cannot be held back";

    /// <summary>Server-world steps after which a node still standing gets its drops back: far more than a blow needs to
    /// land (the impact program's step, the hit conclusion, a damage handlers' hold, the node program).</summary>
    internal const ulong Steps = 25;

    private static readonly NodeDrops Emptied = new(Initialized: true, Left: 0);  // set up, so the game does not count anew
    private static readonly Dictionary<EntityId, (NodeDrops Was, ulong Due)> Held = [];
    private static bool _watching;

    /// <summary>Takes the node's drops away. Null when done, else why not; <paramref name="first"/>: this call did it
    /// (no earlier blow holds them), so this call may give them back.</summary>
    internal static string? Withhold(IHarvestWorld world, EntityId node, out bool first)
    {
        first = false;
        if (world.ReadDrops(node) is not { } now) return UnreadableText;
        // an earlier blow still holds them: keep its count, not the zero it wrote
        var earlier = Held.TryGetValue(node, out var held) && now == Emptied;
        if (!world.WriteDrops(node, Emptied)) return UnreadableText;
        first = !earlier;
        Held[node] = (earlier ? held.Was : now, AbilitiesDispatch.Step + Steps);
        return null;
    }

    /// <summary>The blow never went: give the drops back now.</summary>
    internal static void Undo(IHarvestWorld world, EntityId node)
    {
        if (!Held.Remove(node, out var held)) return;
        world.WriteDrops(node, held.Was);
    }

    /// <summary>One server-world step: what is due is given back to the nodes still standing. A node whose state is no
    /// longer what Kiln wrote is the game's to say.</summary>
    internal static void Step(IHarvestWorld world, ulong step)
    {
        if (Held.Count == 0) return;
        foreach (var (node, held) in Held.Where(h => h.Value.Due <= step).ToArray())
        {
            Held.Remove(node);
            if (world.Standing(node) == true && world.ReadDrops(node) == Emptied) world.WriteDrops(node, held.Was);
        }
    }

    /// <summary>Runs <see cref="Step"/> on every server-world step from now on.</summary>
    internal static void Watch()
    {
        if (_watching) return;
        _watching = true;
        AbilitiesDispatch.Tick += static step =>
        {
            try
            {
                Step(Harvesting.Backend, step);
            }
            catch (Exception e) when (e is InvalidOperationException or NotSupportedException or ArgumentException)
            {
                ModLog.Warn($"kiln.abilities: a node's drops were not given back: {e.Message}");
            }
        };
        AbilitiesDispatch.Ensure();
    }

    internal static void Clear() => Held.Clear();
}
