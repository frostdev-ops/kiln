// SPDX-License-Identifier: MIT
// Players.ResendWorld and Players.SendRangeOf (since 1.0): the game's send factor for one player, through
// kiln.world.area (native/services/world/area.cpp). Town Portals (GreeneyeDS / Greeneye0, MIT) showed that holding it at
// 0 for a moment makes the game send everything near again. Docs: docs/kiln/services/players.md.
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>How far the game sends a player things now (<see cref="Players.SendRangeOf"/>). Since 1.0.</summary>
/// <param name="Factor">The game's send factor for the player, 0.1 to 1: it scales how far from them things are sent. 1
/// is the full range.</param>
/// <param name="Resending">A <see cref="Players.ResendWorld"/> runs for the player; <see cref="Factor"/> is the one from
/// before it.</param>
/// <param name="NearMetres">Metres from the player within which near things are sent now; 0 when the game's distance is not
/// known on this build.</param>
/// <param name="FarMetres">The same for the things the game sends from further off.</param>
public readonly record struct SendRange(float Factor, bool Resending, float NearMetres, float FarMetres)
{
    /// <summary>The game has cut the range: their game was not keeping up, and things further off are missing for them.</summary>
    public bool Cut => Factor < 0.999f;  // kiln-game-value: not a game value: under the full factor 1, with rounding
}

public static unsafe partial class Players
{
    private const string ResendCapability = "world.resend";

    /// <summary>Tests: a player's slot (null: not in game) in place of kiln.players.</summary>
    internal static Func<EntityId, int?>? SendSlotOverride;

    private static int? SendSlot(EntityId player) =>
        SendSlotOverride is { } of ? of(player)
        : player.IsNone || Find(player) is not { InGame: true } p ? null : p.Slot;

    /// <summary>Sends <paramref name="player"/> everything near them again. Their game drops what it was sent and gets it
    /// anew over the next moments: what a game lost in a long freeze (a chest that is only its glow, a door that blocks but
    /// does not show) is there again. For 300 ms the server sends them only what is always sent. One runs per player at a
    /// time: a call while one runs adds nothing. Server, tick thread.</summary>
    /// <returns>False when nothing was done: <paramref name="player"/> is not a player in game, or the server world is not
    /// up.</returns>
    /// <exception cref="KilnUnavailableException"><c>world.resend</c> is off on this build.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability(PlayersCaps.Service), RequiresCapability(ResendCapability)]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // the caller of a mod's await is the calling assembly's (1.0)
    public static bool ResendWorld(EntityId player)
    {
        const string api = "Players.ResendWorld";
        if (!ModContext.TryCallerOrRetired(api, Assembly.GetCallingAssembly(), out var mod)) return false;
        Services.RequireTickThread(api);
        var t = AreaNative.T;
        if (!AreaNative.HasSend(t) || !Capabilities.Is(ResendCapability)) throw ServiceCaps.Unavailable(ResendCapability);
        if (ModContext.LateCall(api, mod)) return false;
        if (SendSlot(player) is not { } slot) return false;
        // the mod's, so the factor goes back at its unload, also from its own await (1.0)
        var owner = mod?.Owner is { } o && o != 0 ? o : Services.CallerOwner;
        return t->Resend(owner, (uint)slot) == AreaNative.Ok;
    }

    /// <summary>How far the game sends <paramref name="player"/> things now, and whether it has cut that range. Server,
    /// tick thread.</summary>
    /// <returns>Null when it cannot be read: not a player in game, no server world, or <c>world.resend</c> is off.</returns>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability(PlayersCaps.Service)]
    public static SendRange? SendRangeOf(EntityId player)
    {
        Services.RequireTickThread("Players.SendRangeOf");
        var t = AreaNative.T;
        if (!AreaNative.HasSend(t) || SendSlot(player) is not { } slot) return null;
        var r = new AreaNative.SendRangeRecord { Size = (uint)sizeof(AreaNative.SendRangeRecord) };
        if (t->GetSendRange((uint)slot, &r) != AreaNative.Ok) return null;
        return new SendRange(r.Factor, (r.Flags & AreaNative.SendResending) != 0, r.NearMetres, r.FarMetres);
    }
}
