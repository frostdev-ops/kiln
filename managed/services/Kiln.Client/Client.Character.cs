// SPDX-License-Identifier: MIT
// The character the local player plays (kiln.characters local, since 1.0): its CharacterId and name, as the game's main
// menu selected it (native/services/characters/local_character.cpp, docs/re/characters.md section 9).
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>The character a player plays on this computer (<see cref="Client.TryGetCharacter"/>). Since 1.0.</summary>
/// <param name="Id">The game's CharacterId: the same for this character on every server and world, across restarts and a
/// rename, so it is the key to keep a player's own data under. A copy made with the game's copy function is a new character
/// with its own id. A server with Kiln sees the same id (<c>Player.CharacterId</c>).</param>
/// <param name="Name">Its name as the game's character list shows it (not the platform's user name); "" when the game has
/// none.</param>
/// <param name="ClientWorldSession">The world it is playing (<see cref="Client.ClientWorldSession"/>).</param>
public readonly record struct LocalCharacter(Guid Id, string Name, uint ClientWorldSession);

public static unsafe partial class Client
{
    /// <summary>The capability row: the character this player plays can be read (a game client of a measured build; off on
    /// a dedicated server). Since 1.0.</summary>
    public const string CharacterCapability = "characters.local";

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeCharacter
    {
        public uint Size, Session, Slot, Steam;
        public fixed byte Id[16];
        public uint NameLength;
        public fixed byte Name[124];
    }

    // kiln_characters.h's KilnCharactersApi with 1.0's local and client_players; the members before them are Kiln.Players' and
    // Kiln.Saves'
    [StructLayout(LayoutKind.Sequential)]
    internal struct CharacterTable
    {
        public ServiceHeader Header;
        public nint Status, ByHandle, BySlot, Simulate, Availability, Enable;
        public delegate* unmanaged[Cdecl]<NativeCharacter*, int> Local;
        public delegate* unmanaged[Cdecl]<NativePlayer*, uint, uint*, int> ClientPlayers;
    }

    // how long the table is with each of 1.0's members (a shorter table lacks it)
    private const uint LocalEnd = 64, PlayersEnd = 72;

    private static CharacterTable* _characters;
    private static CharacterTable* Characters =>
        _characters != null ? _characters : (_characters = Services.Get<CharacterTable>("kiln.characters", 1));

    /// <summary>Tests: kiln.characters' table again.</summary>
    internal static void ResetCharacterForTests() => _characters = null;

    /// <summary>The character the local player plays in the world the game is in (hosting or joined, a server without Kiln
    /// or the mod too). False in the main menu and while loading, on a dedicated server, on a game build Kiln has not
    /// measured, and on a Kiln before 1.0. Any thread; ask again in each new world
    /// (<see cref="ClientWorldSession"/>). Since 1.0.</summary>
    /// <example><code>
    /// if (Client.TryGetCharacter(out var me))
    ///     path = Path.Combine(folder, me.Id.ToString("N") + ".json");   // one file per character, whatever the server
    /// </code></example>
    [AnyThread]
    public static bool TryGetCharacter(out LocalCharacter character)
    {
        character = default;
        var t = Characters;
        if (t == null || t->Header.Size < LocalEnd || t->Local == null) return false;
        NativeCharacter n = default;
        n.Size = (uint)sizeof(NativeCharacter);
        if (t->Local(&n) != 0) return false;
        var id = new Guid(new ReadOnlySpan<byte>(n.Id, 16));
        var name = Encoding.UTF8.GetString(n.Name, (int)Math.Min(n.NameLength, 124u));
        character = new LocalCharacter(id, name, n.Session);
        return true;
    }
}
