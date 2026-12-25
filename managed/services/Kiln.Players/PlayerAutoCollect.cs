// SPDX-License-Identifier: MIT
// The player's "auto-collect loose loot" option as the server applies it, and a mod's hold on it
// (KilnPlayerStateApi.auto_collect / set_auto_collect; native/services/players/gear_visibility.cpp).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>A player's "auto-collect loose loot" option as the server applies it (<see cref="PlayerStates.AutoCollectOf"/>).
/// With it on, the game draws loose loot near the player to them and takes it (a <c>LootEvent</c> whose
/// <c>GameCollected</c> is true). Since mod API 1.0.0.</summary>
/// <param name="On">The server collects loose loot for this player.</param>
/// <param name="Held">A mod decides it (<see cref="PlayerStates.SetAutoCollect"/>): the player's own menu option is not in
/// effect.</param>
public readonly record struct PlayerAutoCollect(bool On, bool Held)
{
    /// <summary>A short English text: "Auto-collect: on", "Auto-collect: off (set by a mod)".</summary>
    public string DisplayName => $"Auto-collect: {(On ? "on" : "off")}{(Held ? " (set by a mod)" : "")}";
}

public static unsafe partial class PlayerStates
{
    /// <summary>The player's "auto-collect loose loot" option as the server applies it: the player's own choice in the
    /// game's menu, or what a mod holds with <see cref="SetAutoCollect"/>.</summary>
    /// <param name="player">A player entity (1 to 1023).</param>
    /// <returns>Null when that player is not in game, on a joined client, or when this game build lacks the setting.</returns>
    /// <exception cref="InvalidOperationException">Called off the server tick thread or inside a program wrap.</exception>
    /// <remarks>Server tick thread. Since mod API 1.0.0.</remarks>
    [TickThreadOnly]
    public static PlayerAutoCollect? AutoCollectOf(EntityId player) => PlayerAutoCollectRuntime.Read(player);

    /// <summary>Decides the player's auto-collect option on the server until <see cref="ReleaseAutoCollect"/>, the player
    /// leaving, the world stopping or your mod unloading. The player's own menu and saved settings are not changed. The
    /// last call decides, whichever mod made it. The area-loot key still collects while it is held down, and items already
    /// on their way may still arrive.</summary>
    /// <param name="player">An in-game player entity (1 to 1023) on the server world.</param>
    /// <param name="on">True to collect loose loot for the player, false not to.</param>
    /// <returns>True when Kiln holds it. False when the player is not in game or this game build lacks the setting.</returns>
    /// <exception cref="ArgumentException"><paramref name="player"/> is not a player entity.</exception>
    /// <exception cref="InvalidOperationException">Called off the server tick thread, inside a program wrap, or with no
    /// running server world.</exception>
    /// <remarks>Since mod API 1.0.0.</remarks>
    [ServerOnly]
    [TickThreadOnly]
    public static bool SetAutoCollect(EntityId player, bool on) =>
        PlayerAutoCollectRuntime.Write(player, on ? PlayerAutoCollectRuntime.ModeOn : PlayerAutoCollectRuntime.ModeOff,
            "PlayerStates.SetAutoCollect");

    /// <summary>Hands the auto-collect option back to the player: from the next step the choice in their own menu decides
    /// again. Fine when nothing held it.</summary>
    /// <param name="player">An in-game player entity (1 to 1023) on the server world.</param>
    /// <returns>True when the player's own option decides. False when the player is not in game.</returns>
    /// <exception cref="ArgumentException"><paramref name="player"/> is not a player entity.</exception>
    /// <exception cref="InvalidOperationException">Called off the server tick thread, inside a program wrap, or with no
    /// running server world.</exception>
    /// <remarks>Since mod API 1.0.0.</remarks>
    [ServerOnly]
    [TickThreadOnly]
    public static bool ReleaseAutoCollect(EntityId player) =>
        PlayerAutoCollectRuntime.Write(player, PlayerAutoCollectRuntime.ModeOwn, "PlayerStates.ReleaseAutoCollect");
}

internal static unsafe class PlayerAutoCollectRuntime
{
    // kiln-game-value: not a game value: Kiln's own modes, KILN_AUTO_COLLECT_MODE_* of kiln_playerstate.h
    internal const uint ModeOwn = 0, ModeOff = 1, ModeOn = 2;
    private const uint StateOn = 1, StateHeld = 2;              // KILN_AUTO_COLLECT_ON, _HELD

    internal interface IBackend
    {
        int Read(EntityId player, out uint state);
        int Set(ulong owner, EntityId player, uint mode);
    }

    // Appended in 1.0 (KilnPlayerStateApi.auto_collect); Services.Get answers null for a shorter table.
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeTable
    {
        public PlayerGearVisibilityRuntime.NativeGearReleaseTable Release;
        public delegate* unmanaged[Cdecl]<uint, uint*, int> AutoCollect;
        public delegate* unmanaged[Cdecl]<ulong, uint, PlayerStates.Native.InputSessionData*, uint, int> SetAutoCollect;
    }

    internal static IBackend? TestBackend;
    private static IBackend Current => TestBackend ?? NativeBackend.Instance;

    internal static PlayerAutoCollect? Read(EntityId player)
    {
        Services.RequireTickThread("PlayerStates.AutoCollectOf");
        if (!player.IsPlayer) return null;
        var rc = Current.Read(player, out var state);
        if (rc == PlayerStates.Native.WrongThread) throw Thread("PlayerStates.AutoCollectOf");
        return rc == PlayerStates.Native.Ok ? new PlayerAutoCollect((state & StateOn) != 0, (state & StateHeld) != 0) : null;
    }

    internal static bool Write(EntityId player, uint mode, string api)
    {
        if (!ModContext.TryCallerOrRetired(api, out var mod)) return false;
        if (!player.IsPlayer) throw new ArgumentException($"{api}: {player} is not a player entity (1 to 1023)", nameof(player));
        Services.RequireTickThread(api);
        if (!Backend.Current.OnServerWorldThread)
            throw new InvalidOperationException($"{api}: no server world runs here (writes require server authority)");
        // A retired instance's late call does not undo what a newer instance of the mod chose.
        if (mod is { Gone: true } && ModContext.Replaced(mod) && ModContext.LateCall(api, mod)) return false;
        var rc = Current.Set(Services.CallerOwner, player, mode);
        if (rc == PlayerStates.Native.WrongThread) throw Thread(api);
        return rc == PlayerStates.Native.Ok;
    }

    private static InvalidOperationException Thread(string api) =>
        new($"{api} must be called on the server world's thread, outside a program wrap, with a running server world.");

    private sealed class NativeBackend : IBackend
    {
        public static readonly NativeBackend Instance = new();

        private static NativeTable* Table
        {
            get
            {
                var t = Services.Get<NativeTable>("kiln.playerstate", 1);
                return t != null && t->AutoCollect != null && t->SetAutoCollect != null ? t : null;
            }
        }

        public int Read(EntityId player, out uint state)
        {
            state = 0;
            var t = Table;
            if (t == null) return PlayerStates.Native.Unavailable;
            uint raw = 0;
            var rc = t->AutoCollect(player.Value, &raw);
            state = raw;
            return rc;
        }

        public int Set(ulong owner, EntityId player, uint mode)
        {
            var t = Table;
            return t == null ? PlayerStates.Native.Unavailable : t->SetAutoCollect(owner, player.Value, null, mode);
        }
    }
}
