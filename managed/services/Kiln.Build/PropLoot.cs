// SPDX-License-Identifier: MIT
// The loot a placed container prop gives (since 1.0). Usage: docs/kiln/services/build.md.
using System.Buffers.Binary;

namespace Kiln;

/// <summary>The loot a container prop gives when it is placed (<see cref="BuildOptions.Loot"/>,
/// <see cref="PasteOptions.Loot"/>): a loot chest, a barrel, anything that rolls loot when a player first opens it. A prop
/// that holds no loot container is placed as usual, whatever the value. Since 1.0.</summary>
public enum PropLoot
{
    /// <summary>The template's own, untouched (the default, as before 1.0). A placed loot chest has no place in the world's
    /// loot tables of its own, so it may give nothing.</summary>
    Template = 0,
    /// <summary>Never gives loot: its random loot counts as rolled and its default stacks as handed out.</summary>
    None = 1,
    /// <summary>Not rolled yet: the game rolls it at the first open, from <see cref="BuildOptions.LootNode"/> (0: the node a
    /// creature spawned there would get, from the nearest loaded spawner; with none near the chest may give nothing).</summary>
    Fresh = 2,
}

/// <summary>What a container holds in the way of random loot (<see cref="Build.LootOf"/>). Since 1.0.</summary>
/// <param name="Container">The entity.</param>
/// <param name="Node">The loot node it rolls from, the place in the world's loot tables: 0 when it has none.</param>
/// <param name="Rolled">Its random loot has been rolled, or it was placed with <see cref="PropLoot.None"/>. The game can
/// roll a chest of the world again when its node's loot is renewed; one with <paramref name="Node"/> 0 stays spent.</param>
public readonly record struct PropLootState(EntityId Container, uint Node, bool Rolled)
{
    /// <summary>One short line for logs and menus.</summary>
    public string DisplayName => Rolled ? Node == 0 ? "no loot" : "loot rolled" : "loot not rolled yet";
}

public static partial class Build
{
    // World.ReadBytes; tests replace it.
    internal static Func<EntityId, string, byte[]?> ReadLootComponent = static (e, c) => World.ReadBytes(e, c);

    /// <summary>The random loot of a container (a loot chest, a barrel, a creature's remains): the node it rolls from and
    /// whether it has rolled. Null when the entity does not exist or holds no random loot container. Since 1.0.</summary>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static PropLootState? LootOf(EntityId entity)
    {
        Ensure("Build.LootOf");
        if (entity.IsNone) return null;
        // RandomLootContainer: spawnedLootVersion +0, parentNodeId +4; SceneLootNodeId (a chest of the world): id +0, which
        // the game prefers when it is there.
        if (ReadLootComponent(entity, "RandomLootContainer") is not { Length: >= 12 } r) return null;
        var node = ReadLootComponent(entity, "SceneLootNodeId") is { Length: >= 4 } s ? BinaryPrimitives.ReadUInt32LittleEndian(s) : 0u;
        if (node == 0) node = BinaryPrimitives.ReadUInt32LittleEndian(r.AsSpan(4));
        return new PropLootState(entity, node, BinaryPrimitives.ReadUInt32LittleEndian(r) != 0);
    }

    // The loot undo and redo put a removed container back with. One that has rolled gives nothing more (its items come back
    // by themselves, JournalItems.cs), so an emptied chest never comes back full; one that has not keeps its node, which the
    // new entity would not have of itself; anything else is its template's own.
    internal static (PropLoot Loot, uint Node) LootToKeep(EntityId entity)
    {
        try
        {
            return LootOf(entity) is not { } loot ? default
                : loot.Rolled ? (PropLoot.None, 0u)
                : loot.Node != 0 ? (PropLoot.Fresh, loot.Node) : default;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return default; }
    }
}
