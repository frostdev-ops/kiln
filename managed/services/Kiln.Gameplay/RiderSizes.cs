// SPDX-License-Identifier: MIT
// A seat on a scaled body hands its size to the rider: the game's carry copies the body's whole transform onto them in every
// step (docs/re/mounts.md), and nothing takes it back. So Kiln notes the size they had when they got on and writes it back
// once nothing carries them any more (since 0.2.0-dev.33.31). A write before that would be undone by the next step's carry.
// Nothing of this is saved: the game keeps no size in the character, so whoever joins comes as their template makes them.
using System.Numerics;

namespace Kiln;

/// <summary>The sizes Kiln owes to riders whose rides are over. Tick thread.</summary>
/// <param name="read">The entity's size now, null when it can't be read.</param>
/// <param name="write">Writes the size. The answer is null when it is written, else why not.</param>
/// <param name="say">One line for kiln.log.</param>
internal sealed class RiderSizes(Func<EntityId, Vector3?> read, Func<EntityId, Vector3, Task<string?>> write, Action<string> say)
{
    // Looked at for this many steps (five seconds), and written again at most this often while the ride's size is still there.
    private const int Steps = 300, Tries = 8;
    private readonly Dictionary<EntityId, Owed> _owed = [];

    internal bool Idle => _owed.Count == 0;

    private sealed class Owed(Vector3 size, Func<bool?> stillThem)
    {
        internal Vector3 Size = size;
        internal readonly Func<bool?> StillThem = stillThem;
        internal Vector3? Handed;  // what the ride left them at
        internal Task<string?>? Write;
        internal int Step, Written;
        internal string? Why;
    }

    /// <summary>The ride of <paramref name="rider"/> is over and nothing carries them any more.</summary>
    /// <param name="size">The size they had when they got on.</param>
    /// <param name="stillThem">Whether the entity is still that player: false, somebody else has its number; null, not known now.</param>
    internal void Give(EntityId rider, Vector3 size, Func<bool?> stillThem) => _owed[rider] = new(size, stillThem);

    /// <summary>They sit on something again before they got their size back: the new ride gives it back at its end.</summary>
    internal Vector3? Take(EntityId rider) =>
        _owed.Remove(rider, out var owed) && owed.StillThem() != false ? owed.Size : null;

    /// <summary>A mod asked for another size of a rider: that is their own now.</summary>
    internal void Asked(EntityId rider, Vector3 size)
    {
        if (_owed.TryGetValue(rider, out var owed)) owed.Size = size;
    }

    /// <summary>Each step, after the seats' own.</summary>
    internal void Step()
    {
        foreach (var (rider, owed) in _owed.ToArray())
        {
            if (owed.Write is { } asked)
            {
                if (!asked.IsCompleted) continue;  // the answer comes a step or two later
                owed.Why = asked.IsCompletedSuccessfully ? asked.Result : asked.Exception?.InnerException?.Message;
                owed.Write = null;
            }
            var still = owed.StillThem();
            if (still == false) { _owed.Remove(rider); continue; }
            var last = ++owed.Step >= Steps;
            if (still == true && read(rider) is { } now)
            {
                // Theirs, or a size that neither the ride left nor Kiln wrote: somebody else set one, and it stays.
                if (Near(now, owed.Size) || (owed.Handed is { } handed && !Near(now, handed))) { _owed.Remove(rider); continue; }
                owed.Handed ??= now;
                if (owed.Written < Tries && !last)
                {
                    owed.Written++;
                    owed.Write = write(rider, owed.Size);
                    continue;
                }
                last = true;
            }
            if (!last) continue;
            _owed.Remove(rider);
            // Somebody who left or whose entity is gone needs nothing: they are made anew when they join.
            if (owed.Handed is not null)
                say($"kiln rides: player {rider.Value} keeps the size of what they sat on until they join again: {owed.Why ?? "the write did not hold"}");
        }
    }

    private static bool Near(Vector3 a, Vector3 b) => Vector3.Distance(a, b) <= 0.001f;
}
