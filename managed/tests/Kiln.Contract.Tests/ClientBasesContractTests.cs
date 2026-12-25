// SPDX-License-Identifier: MIT
// ClientBases (1.0): the bases a game client knows, from kiln.bases.client (kiln_client_bases.h: KilnClientBase, 36 bytes,
// and the table { header, list, chests }). Native side: client_bases_test.cpp.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class ClientBasesContractTests : FakeTableTest
{
    private static int _rc;
    private static uint _count, _standing, _player;

    // base i: a box from i*100 to i*100+10, with i chests 500+i*10+c
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeList(byte* o, uint capacity, uint* count)
    {
        if (count == null || o == null || capacity == 0 || *(uint*)o != 36) return 1;
        *count = 0;
        if (_rc != 0) return _rc;
        for (uint i = 0; i < _count && i < capacity; i++)
        {
            var at = o + i * 36;
            *(uint*)at = 36;
            var box = (float*)(at + 4);
            for (var a = 0; a < 3; a++) (box[a], box[3 + a]) = (i * 100, i * 100 + 10);
            *(uint*)(at + 28) = i;
            at[32] = (byte)(i == _standing ? 1 : 0);
        }
        *count = _count;
        return _count <= capacity ? 0 : 5;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeChests(uint index, uint* o, uint capacity, uint* count)
    {
        for (uint c = 0; c < index && c < capacity; c++) o[c] = 500 + index * 10 + c;
        *count = index;
        return index <= capacity ? 0 : 5;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeState(uint* state)
    {
        state[1] = 1;  // a game client
        state[4] = _player;
        return 0;
    }

    private void Serve(bool there)
    {
        foreach (var (owner, name) in new[] { (typeof(ClientBases), "_table"), (typeof(Client), "_table") })
        {
            var field = owner.GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!;
            Swap(owner, name, Pointer.Box(null, field.FieldType));
        }
        var client = (byte*)NativeMemory.AllocZeroed(64);  // left allocated, as Alloc's blocks
        *(ServiceHeader*)client = new ServiceHeader { Size = 64, Version = 1 };
        *(delegate* unmanaged[Cdecl]<uint*, int>*)(client + sizeof(ServiceHeader)) = &FakeState;
        Backend.Tables["kiln.client"] = (nint)client;
        Backend.Tables.Remove("kiln.bases.client");
        if (!there) return;
        var size = sizeof(ServiceHeader) + 2 * sizeof(nint);
        var t = (byte*)NativeMemory.AllocZeroed((nuint)size);
        *(ServiceHeader*)t = new ServiceHeader { Size = (uint)size, Version = 1 };
        *(delegate* unmanaged[Cdecl]<byte*, uint, uint*, int>*)(t + sizeof(ServiceHeader)) = &FakeList;
        *(delegate* unmanaged[Cdecl]<uint, uint*, uint, uint*, int>*)(t + sizeof(ServiceHeader) + sizeof(nint)) = &FakeChests;
        Backend.Tables["kiln.bases.client"] = (nint)t;
    }

    [Fact]
    public void The_bases_their_chests_and_the_one_the_player_stands_in()
    {
        (_rc, _count, _standing, _player) = (0, 3, 2, 7);
        Serve(there: true);
        Assert.True(ClientBases.TryGetAll(out var all));
        Assert.Equal(3, all.Count);
        Assert.Empty(all[0].CraftingStorage);
        Assert.Equal([new EntityId(520), new EntityId(521)], all[2].CraftingStorage);
        Assert.Equal(new WorldPosition(100, 100, 100), all[1].Min);
        Assert.Equal(new WorldPosition(110, 110, 110), all[1].Max);
        Assert.True(all[1].InBox(new WorldPosition(105, 105, 105)));
        Assert.False(all[1].InBox(new WorldPosition(110, 105, 105)));
        Assert.Equal("Base at 105, 105", all[1].DisplayName);
        Assert.Equal(ClientBaseState.Inside, ClientBases.Standing(out var home));
        Assert.True(home!.PlayerInside);
        Assert.Equal(new WorldPosition(200, 200, 200), home.Min);
        _standing = 9;
        Assert.Equal(ClientBaseState.Outside, ClientBases.Standing(out home));
        Assert.Null(home);
        _count = 0;  // known: no base at all
        Assert.True(ClientBases.TryGetAll(out all));
        Assert.Empty(all);
        Assert.Equal(ClientBaseState.Outside, ClientBases.Standing(out _));
    }

    [Fact]
    public void What_cannot_be_told_is_unknown_never_outside()
    {
        (_rc, _count, _standing, _player) = (2, 3, 0, 7);  // no world, or the layout does not hold
        Serve(there: true);
        Assert.False(ClientBases.TryGetAll(out var all));
        Assert.Empty(all);
        Assert.Equal(ClientBaseState.Unknown, ClientBases.Standing(out var home));
        Assert.Null(home);
        (_rc, _player) = (0, 0);  // the player has not spawned
        Assert.Equal(ClientBaseState.Unknown, ClientBases.Standing(out _));
        _player = 7;
        Serve(there: false);  // a Kiln before 1.0
        Assert.False(ClientBases.TryGetAll(out _));
        Assert.Equal(ClientBaseState.Unknown, ClientBases.Standing(out _));
    }

    [Fact]
    public void Off_the_main_thread_it_throws()
    {
        (_rc, _count, _player) = (4, 1, 7);
        Serve(there: true);
        Assert.Throws<InvalidOperationException>(() => ClientBases.TryGetAll(out _));
    }
}
