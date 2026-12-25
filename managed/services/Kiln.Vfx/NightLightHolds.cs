// SPDX-License-Identifier: MIT
// The holds of the night light: one per mod and target (everyone, or one player), the newest wins, and the one beneath comes back.
// One book for what server mods hold (NightLight), one for what client mods hold for their own player (ClientNightLight).
// Not thread safe: NightLightRelay's lock guards both.
namespace Kiln;

internal sealed class NightLightHolds
{
    /// <summary><paramref name="Player"/> None: everyone. <paramref name="Order"/>: a later hold has a higher one.</summary>
    internal sealed record Hold(ModContext? Owner, EntityId Player, NightLightOptions Options, long Order)
    {
        public string Id => Owner?.Info.Id ?? "";
        public string Name => Owner?.Info.Name is { Length: > 0 } n ? n : Id.Length > 0 ? Id : "Kiln";
    }

    private readonly List<Hold> _holds = [];  // the newest last
    private long _order;

    public int Count => _holds.Count;

    public void Set(ModContext? owner, EntityId player, NightLightOptions options)
    {
        Release(owner, player);
        _holds.Add(new Hold(owner, player, options, ++_order));
    }

    public Hold? Own(ModContext? owner, EntityId player) => _holds.Find(h => ReferenceEquals(h.Owner, owner) && h.Player == player);

    /// <summary>Takes away this mod's hold on that target; null when it had none.</summary>
    public Hold? Release(ModContext? owner, EntityId player)
    {
        var i = _holds.FindIndex(h => ReferenceEquals(h.Owner, owner) && h.Player == player);
        if (i < 0) return null;
        var hold = _holds[i];
        _holds.RemoveAt(i);
        return hold;
    }

    /// <summary>What is in force for <paramref name="player"/> (None: for everyone without a hold of their own): the newest
    /// hold for that player, else the newest hold for everyone.</summary>
    public Hold? Winner(EntityId player)
    {
        if (!player.IsNone && _holds.FindLast(h => h.Player == player) is { } own) return own;
        return _holds.FindLast(static h => h.Player.IsNone);
    }

    /// <summary>A mod unloads: all its holds. The newest of them, or null when it had none.</summary>
    public Hold? RemoveOwner(ModContext owner) => RemoveAll(h => ReferenceEquals(h.Owner, owner));

    /// <summary>A player left: every mod's hold on them. The newest of them, or null.</summary>
    public Hold? RemovePlayer(EntityId player) => player.IsNone ? null : RemoveAll(h => h.Player == player);

    public void Clear() => _holds.Clear();

    private Hold? RemoveAll(Predicate<Hold> match)
    {
        var last = _holds.FindLast(match);
        if (last is not null) _holds.RemoveAll(match);
        return last;
    }
}
