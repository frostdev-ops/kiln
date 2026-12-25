// SPDX-License-Identifier: MIT
// The glider's updraft on a player: whether one is lifting, and ending it (KilnPlayerStateApi.updraft;
// native/services/players/playerstate.cpp). How many a flight gives is kiln.rules' PlayerRules.UpdraftsPerFlight.
using System.Runtime.InteropServices;

namespace Kiln;

public static unsafe partial class PlayerStates
{
    /// <summary>Whether a glider updraft is lifting the player: the game runs the updraft's action, or one of its upward
    /// pushes is still running or to come. False also when the player is not in game, on a joined client, or when this game
    /// build lacks a part.</summary>
    /// <param name="player">A player entity (1 to 1023).</param>
    /// <exception cref="InvalidOperationException">Called off the server tick thread or inside a program wrap.</exception>
    /// <remarks>Server tick thread. Since mod API 1.0.0.</remarks>
    [TickThreadOnly]
    public static bool InUpdraft(EntityId player) => PlayerUpdraftRuntime.Read(player);

    /// <summary>Ends the updraft that is lifting the player: its action stops and the pushes it still had are taken away.
    /// The speed the character already has stays, and gravity and the glide take it back (a hold or a write of
    /// <c>velocity.y</c> changes that). It does not give the updraft back (<c>playerState.updraftUsed</c>). The player's own
    /// game follows the server, so a joined player sees the end a moment later.</summary>
    /// <param name="player">An in-game player entity (1 to 1023) on the server world.</param>
    /// <returns>True when there was one to end. False when there was none, the player is not in game, or this game build
    /// lacks a part.</returns>
    /// <exception cref="ArgumentException"><paramref name="player"/> is not a player entity.</exception>
    /// <exception cref="InvalidOperationException">Called off the server tick thread, inside a program wrap, or with no
    /// running server world.</exception>
    /// <remarks>Since mod API 1.0.0.</remarks>
    [ServerOnly]
    [TickThreadOnly]
    public static bool EndUpdraft(EntityId player) => PlayerUpdraftRuntime.End(player);
}

public sealed partial record Player
{
    /// <summary><see cref="PlayerStates.InUpdraft"/> of this player. Server tick thread. Since mod API 1.0.0.</summary>
    [TickThreadOnly]
    public bool InUpdraft => PlayerStates.InUpdraft(Entity);

    /// <summary>Ends the updraft lifting this player (<see cref="PlayerStates.EndUpdraft"/>). Server tick thread. Since mod
    /// API 1.0.0.</summary>
    [ServerOnly]
    [TickThreadOnly]
    public bool EndUpdraft() => PlayerStates.EndUpdraft(Entity);
}

internal static unsafe class PlayerUpdraftRuntime
{
    internal interface IBackend
    {
        int Updraft(EntityId player, bool end, out uint lifts, out uint action);
    }

    // Appended in 1.0 (KilnPlayerStateApi.updraft); Services.Get answers null for a shorter table.
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeTable
    {
        public PlayerAutoCollectRuntime.NativeTable AutoCollect;
        public delegate* unmanaged[Cdecl]<uint, uint, uint*, uint*, int> Updraft;
    }

    internal static IBackend? TestBackend;
    private static IBackend Current => TestBackend ?? NativeBackend.Instance;

    internal static bool Read(EntityId player)
    {
        Services.RequireTickThread("PlayerStates.InUpdraft");
        if (!player.IsPlayer) return false;
        var rc = Current.Updraft(player, false, out var lifts, out var action);
        if (rc == PlayerStates.Native.WrongThread) throw Thread("PlayerStates.InUpdraft");
        return rc == PlayerStates.Native.Ok && (lifts > 0 || action != 0);
    }

    internal static bool End(EntityId player)
    {
        const string api = "PlayerStates.EndUpdraft";
        if (!ModContext.TryCallerOrRetired(api, out var mod)) return false;
        if (!player.IsPlayer) throw new ArgumentException($"{api}: {player} is not a player entity (1 to 1023)", nameof(player));
        Services.RequireTickThread(api);
        if (!Backend.Current.OnServerWorldThread)
            throw new InvalidOperationException($"{api}: no server world runs here (writes require server authority)");
        // A retired instance's late call does not undo what a newer instance of the mod chose.
        if (mod is { Gone: true } && ModContext.Replaced(mod) && ModContext.LateCall(api, mod)) return false;
        var rc = Current.Updraft(player, true, out var lifts, out var action);
        if (rc == PlayerStates.Native.WrongThread) throw Thread(api);
        return rc == PlayerStates.Native.Ok && (lifts > 0 || action != 0);
    }

    private static InvalidOperationException Thread(string api) =>
        new($"{api} must be called on the server world's thread, outside a program wrap, with a running server world.");

    private sealed class NativeBackend : IBackend
    {
        public static readonly NativeBackend Instance = new();

        public int Updraft(EntityId player, bool end, out uint lifts, out uint action)
        {
            lifts = action = 0;
            var t = Services.Get<NativeTable>("kiln.playerstate", 1);
            if (t == null || t->Updraft == null) return PlayerStates.Native.Unavailable;
            uint l = 0, a = 0;
            var rc = t->Updraft(player.Value, end ? 1u : 0u, &l, &a);
            (lifts, action) = (l, a);
            return rc;
        }
    }
}
