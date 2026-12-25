// SPDX-License-Identifier: MIT
// Client.TryGetOtherPlayers (1.0): the players a game client knows of, from kiln.characters' `client_players`
// (kiln_characters.h, KilnClientPlayer, 168 bytes, the table's member at byte 64). Native side: client_players_test.cpp.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class ClientPlayersContractTests : FakeTableTest
{
    private static int _rc;
    private static uint _count;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakePlayers(byte* o, uint capacity, uint* count)
    {
        if (count == null || capacity < 3 || o == null || *(uint*)o != 168) return 1;
        *count = 0;
        if (_rc != 0) return _rc;
        new Span<byte>(o, (int)capacity * 168).Clear();
        Put(o, 1, 2 | 1, "Me", 1, 2, 3);             // the local player: not one of the others
        Put(o + 168, 3, 1, "Br\u00e9n", 100.5, 20, 300);
        Put(o + 336, 4, 0, "", 9, 9, 9);              // not loaded: its position is not read
        *count = _count;
        return 0;

        static void Put(byte* at, uint entity, uint flags, string name, double x, double y, double z)
        {
            var text = System.Text.Encoding.UTF8.GetBytes(name);
            *(uint*)at = 168;
            *(uint*)(at + 4) = entity;
            *(uint*)(at + 8) = flags;
            *(uint*)(at + 12) = (uint)text.Length;
            *(double*)(at + 16) = x;
            *(double*)(at + 24) = y;
            *(double*)(at + 32) = z;
            text.CopyTo(new Span<byte>(at + 40, 128));
        }
    }

    private void Serve(bool withPlayers)
    {
        var size = sizeof(ServiceHeader) + (withPlayers ? 8 : 7) * sizeof(nint);
        var t = (byte*)NativeMemory.AllocZeroed((nuint)size);  // left allocated, as Alloc's blocks
        *(ServiceHeader*)t = new ServiceHeader { Size = (uint)size, Version = 1 };
        if (withPlayers) *(delegate* unmanaged[Cdecl]<byte*, uint, uint*, int>*)(t + 64) = &FakePlayers;
        var field = typeof(Client).GetField("_playerList", BindingFlags.Static | BindingFlags.NonPublic)!;
        Swap(typeof(Client), "_playerList", Pointer.Box(null, field.FieldType));
        Backend.Tables["kiln.characters"] = (nint)t;
    }

    [Fact]
    public void The_others_without_the_local_player_loaded_or_not()
    {
        (_rc, _count) = (0, 3);
        Serve(withPlayers: true);
        Assert.True(Client.TryGetOtherPlayers(out var others));
        Assert.Equal(
            [new ClientPlayer(new EntityId(3), "Br\u00e9n", true, new WorldPosition(100.5, 20, 300)),
             new ClientPlayer(new EntityId(4), "", false, null)],
            others);
        Assert.Equal("Br\u00e9n", others[0].DisplayName);
        Assert.Equal("Player 4", others[1].DisplayName);
    }

    [Fact]
    public void Alone_is_an_empty_list_and_no_answer_is_false()
    {
        (_rc, _count) = (0, 1);
        Serve(withPlayers: true);
        Assert.True(Client.TryGetOtherPlayers(out var others));
        Assert.Empty(others);
        _rc = 4;  // the main menu or loading
        Assert.False(Client.TryGetOtherPlayers(out others));
        Assert.Empty(others);
    }

    [Fact]
    public void A_table_without_the_member_is_false_and_any_thread_may_ask()
    {
        Serve(withPlayers: false);
        Assert.False(Client.TryGetOtherPlayers(out var others));
        Assert.Empty(others);
        AssertHas<AnyThreadAttribute>(Method(typeof(Client), "TryGetOtherPlayers",
            typeof(IReadOnlyList<ClientPlayer>).MakeByRefType()));
    }
}
