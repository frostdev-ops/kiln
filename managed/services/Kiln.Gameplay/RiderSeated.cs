// SPDX-License-Identifier: MIT
// Who sits in one of Kiln's seats, as a player's own game hears it (since 0.2.0-dev.33.31): the message on "kiln:riders" and
// what the game keeps of it. What a screen does for somebody seated reads it from here. A Kiln that doesn't know the
// message drops it, and that screen shows the rider as before.
using System.Collections.Concurrent;

namespace Kiln;

/// <summary>The server to everybody near: <paramref name="Rider"/> sits on <paramref name="Body"/> (<see cref="Over"/> among
/// <paramref name="Flags"/>: not any more; <see cref="GroundBlows"/>: the seat has them strike as on the ground). Again every
/// two seconds; a game that hears nothing for five seconds forgets it.</summary>
internal readonly record struct RiderSeated(EntityId Rider, EntityId Body, byte Flags)
{
    internal const byte Over = 1, GroundBlows = 2;

    internal void Encode(NetWriter w) => w.Entity(Rider).Entity(Body).Byte(Flags);

    internal static RiderSeated Decode(ref NetReader r) => new(r.Entity(), r.Entity(), r.Byte());

    internal bool Sound => !Rider.IsNone && !Body.IsNone;

    /// <summary>They sit, and strike as on the ground. Bits a later Kiln adds change nothing about it.</summary>
    internal bool Strikes => (Flags & (Over | GroundBlows)) == GroundBlows;
}

/// <summary>A player's own game: who the server says is seated, their own player and everybody near. Any thread.</summary>
internal static class SeatedRiders
{
    private const long Forgets = 5000;  // milliseconds
    private static readonly ConcurrentDictionary<EntityId, (long Until, byte Flags)> Known = new();
    internal static Func<long> Now = static () => Environment.TickCount64;

    /// <summary>Whether that is this game's own player.</summary>
    internal static Func<EntityId, bool> Own = static player => Client.Available && Client.HasLocalPlayer && Client.LocalPlayer == player;

    /// <summary>This one is seated: what acts on it can put itself in.</summary>
    internal static event Action<EntityId>? Somebody;

    /// <summary>Somebody may be seated.</summary>
    internal static bool Any => !Known.IsEmpty;

    internal static void Heard(RiderSeated seated)
    {
        if (!seated.Sound) return;
        var now = Now();
        foreach (var (rider, known) in Known)
            if (known.Until <= now) Known.TryRemove(new(rider, known));
        if ((seated.Flags & RiderSeated.Over) != 0)
        {
            Known.TryRemove(seated.Rider, out _);
            return;
        }
        Known[seated.Rider] = (now + Forgets, seated.Flags);
        Somebody?.Invoke(seated.Rider);
    }

    internal static bool Sits(EntityId rider, out byte flags)
    {
        var sits = Known.TryGetValue(rider, out var known) && known.Until > Now();
        flags = sits ? known.Flags : (byte)0;
        return sits;
    }

    /// <summary>Off the server: the next one may give the numbers to others.</summary>
    internal static void Clear() => Known.Clear();
}
