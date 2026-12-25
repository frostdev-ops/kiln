// SPDX-License-Identifier: MIT
// The players a game client knows of (kiln.characters client_players, since 1.0): the game's own player list and roster
// (native/services/characters/client_players.cpp, docs/re/characters.md section 10).
using System.Collections.Generic;
using System.Text;

namespace Kiln;

/// <summary>Another player, as a game client knows them (<see cref="Client.TryGetOtherPlayers"/>). Since 1.0.</summary>
/// <param name="Entity">The player's entity: the same id in the server's world, so a client and the mod's server side can
/// talk about the same player.</param>
/// <param name="Name">The character's name; "" while this client has not seen it since it entered the world.</param>
/// <param name="IsLoaded">The character is in this client's world (the server sends it here): its position is known and
/// its entity can be read in the client world.</param>
/// <param name="Position">Where the character is; null unless <paramref name="IsLoaded"/>.</param>
public sealed record ClientPlayer(EntityId Entity, string Name, bool IsLoaded, WorldPosition? Position)
{
    /// <summary>What to show: <see cref="Name"/>, or "Player" and the entity's number while the name is not known.</summary>
    public string DisplayName => string.IsNullOrEmpty(Name) ? $"Player {Entity.Value}" : Name;
}

public static unsafe partial class Client
{
    /// <summary>The capability row: the other players of the world can be listed on a game client (a measured build; off
    /// on a dedicated server). Since 1.0.</summary>
    public const string PlayersCapability = "characters.client_players";

    private const int PlayerSlots = 16;          // KILN_CLIENT_PLAYERS_MAX
    private const uint PlayerLoaded = 1, PlayerIsLocal = 2;

    // kiln_characters.h's KilnClientPlayer
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    internal struct NativePlayer
    {
        public uint Size, Entity, Flags, NameLength;
        public double X, Y, Z;
        public fixed byte Name[128];
    }

    // kiln_characters.h's table with 1.0's client_players behind local. Its own type: Services.Get refuses a table shorter
    // than the type asked for, and a table without this member must still serve TryGetCharacter.
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    internal struct PlayerListTable
    {
        public CharacterTable Character;
        public delegate* unmanaged[Cdecl]<NativePlayer*, uint, uint*, int> ClientPlayers;
    }

    private static PlayerListTable* _playerList;
    private static PlayerListTable* PlayerList =>
        _playerList != null ? _playerList : (_playerList = Services.Get<PlayerListTable>("kiln.characters", 1));

    /// <summary>The other players in the world, as this game client knows them: hosting or joined, a server without Kiln or
    /// the mod too. A player far away, whose character the server does not send here, is listed with
    /// <see cref="ClientPlayer.IsLoaded"/> false and no position. The list is as of the client world's last step. True with
    /// an empty list when nobody else is in the game; false in the main menu and while loading, on a dedicated server, on a
    /// game build Kiln has not measured, and on a Kiln before 1.0. Any thread. Since 1.0.</summary>
    /// <example><code>
    /// if (Client.TryGetOtherPlayers(out var others))
    ///     foreach (var friend in others)
    ///         if (friend.Position is { } at) minimapDots.Add((friend.DisplayName, at));
    /// </code></example>
    [AnyThread]
    public static bool TryGetOtherPlayers(out IReadOnlyList<ClientPlayer> players)
    {
        players = [];
        var t = PlayerList;
        if (t == null || t->ClientPlayers == null) return false;
        var native = stackalloc NativePlayer[PlayerSlots];
        native[0].Size = (uint)sizeof(NativePlayer);
        uint count = 0;
        if (t->ClientPlayers(native, PlayerSlots, &count) != 0) return false;
        var list = new List<ClientPlayer>();
        for (var i = 0; i < PlayerSlots && i < count; i++)
        {
            var p = native + i;
            if ((p->Flags & PlayerIsLocal) != 0) continue;
            var loaded = (p->Flags & PlayerLoaded) != 0;
            var name = Encoding.UTF8.GetString(p->Name, (int)Math.Min(p->NameLength, 128u));
            list.Add(new ClientPlayer(new EntityId(p->Entity), name, loaded,
                loaded ? new WorldPosition(p->X, p->Y, p->Z) : null));
        }
        players = list;
        return true;
    }
}
