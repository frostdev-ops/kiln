// SPDX-License-Identifier: MIT
// Teleport's read of the game's fast-travel check (since 1.0): may this player travel now, and if not, why.
namespace Kiln;

/// <summary>Why the game would refuse a player's fast travel; combine with the bitwise or. Since 1.0.</summary>
[Flags]
public enum TravelRefusals
{
    /// <summary>Nothing refuses it.</summary>
    None = 0,
    /// <summary>The player is in the Shroud.</summary>
    InShroud = 0x01,
    /// <summary>The player is falling.</summary>
    Falling = 0x02,
    /// <summary>The player is under water.</summary>
    UnderWater = 0x04,
    /// <summary>The glider is open.</summary>
    Gliding = 0x08,
    /// <summary>The player is dead.</summary>
    Dead = 0x10,
}

/// <summary>What a fast travel of one player would get now (<see cref="Teleport.CanTravel"/>). Since 1.0.</summary>
/// <param name="Known">True when the player and their state could be read. When false nothing else here means anything:
/// no such player, or this game build or Kiln has no such read.</param>
/// <param name="Refused">Why a travel would be refused now, with the travel rules taken into account
/// (<see cref="TravelRefusals.None"/>: it may start).</param>
/// <param name="GameRefused">What the game alone would say.</param>
/// <param name="Mounted">True when the player sits on a creature: the travel rules are for a player on foot, so
/// <paramref name="Refused"/> is then the game's own answer.</param>
public sealed record TravelCheck(bool Known, TravelRefusals Refused, TravelRefusals GameRefused, bool Mounted)
{
    /// <summary>A travel may start now.</summary>
    public bool Allowed => Known && Refused == TravelRefusals.None;

    internal static readonly TravelCheck Unknown = new(false, TravelRefusals.None, TravelRefusals.None, false);
}

public static partial class Teleport
{
    /// <summary>Whether <paramref name="player"/> may fast travel now, and if not why: what the game's check and Kiln's
    /// travel rules (<c>PlayerRules.TravelFromShroud</c> and the other three) say together. A read: it changes and hooks
    /// nothing. Since 1.0.</summary>
    [TickThreadOnly]
    public static unsafe TravelCheck CanTravel(EntityId player)
    {
        var t = TravelNative.T;
        if (t == null) return TravelCheck.Unknown;
        Services.RequireTickThread("Teleport.CanTravel");
        TravelNative.Check check = new() { Size = (uint)sizeof(TravelNative.Check) };
        if (player.IsNone || t->Read(player.Value, &check) != TravelNative.Ok || check.Known == 0) return TravelCheck.Unknown;
        return new TravelCheck(true, (TravelRefusals)check.Refused, (TravelRefusals)check.GameRefused, check.Mounted != 0);
    }
}
