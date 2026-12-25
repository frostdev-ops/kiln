// SPDX-License-Identifier: MIT
// Client.TryGetCharacter (1.0): the character the local player plays, from kiln.characters' `local` (kiln_characters.h,
// KilnCharacterLocal, 160 bytes, the table's member at byte 56). Native side: local_character_test.cpp.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class LocalCharacterContractTests : FakeTableTest
{
    private static int _rc;
    private static readonly Guid Id = new("6f2b1a90-3c4d-4e5f-8a9b-0c1d2e3f4a5b");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeLocal(byte* c)
    {
        if (c == null || *(uint*)c < 160) return 1;
        new Span<byte>(c, 160).Clear();
        *(uint*)c = 160;
        if (_rc != 0) return _rc;
        *(uint*)(c + 4) = 3;   // the client world session
        *(uint*)(c + 8) = 2;   // slot
        Id.TryWriteBytes(new Span<byte>(c + 16, 16));
        var name = "Br\u00e9n"u8;
        *(uint*)(c + 32) = (uint)name.Length;
        name.CopyTo(new Span<byte>(c + 36, 124));
        return 0;
    }

    private void Serve(bool withLocal)
    {
        var size = sizeof(ServiceHeader) + (withLocal ? 7 : 6) * sizeof(nint);
        var t = (byte*)NativeMemory.AllocZeroed((nuint)size);  // left allocated, as Alloc's blocks
        *(ServiceHeader*)t = new ServiceHeader { Size = (uint)size, Version = 1 };
        if (withLocal) *(delegate* unmanaged[Cdecl]<byte*, int>*)(t + 56) = &FakeLocal;
        var field = typeof(Client).GetField("_characters", BindingFlags.Static | BindingFlags.NonPublic)!;
        Swap(typeof(Client), "_characters", Pointer.Box(null, field.FieldType));
        Backend.Tables["kiln.characters"] = (nint)t;
    }

    [Fact]
    public void The_character_and_its_id_as_the_native_side_answers()
    {
        _rc = 0;
        Serve(withLocal: true);
        Assert.True(Client.TryGetCharacter(out var me));
        Assert.Equal(new LocalCharacter(Id, "Br\u00e9n", 3), me);
        Assert.Equal("Br\u00e9n", me.DisplayName);
        Assert.Equal("Character", default(LocalCharacter).DisplayName);
        _rc = 4;  // in the main menu, or not read
        Assert.False(Client.TryGetCharacter(out me));
        Assert.Equal(default, me);
    }

    [Fact]
    public void An_older_kiln_answers_false()
    {
        _rc = 0;
        Serve(withLocal: false);
        Assert.False(Client.TryGetCharacter(out _));
    }

    [Fact]
    public void Without_kiln_characters_it_is_false_and_any_thread_may_ask()
    {
        var field = typeof(Client).GetField("_characters", BindingFlags.Static | BindingFlags.NonPublic)!;
        Swap(typeof(Client), "_characters", Pointer.Box(null, field.FieldType));
        Assert.False(Client.TryGetCharacter(out _));
        AssertHas<AnyThreadAttribute>(Method(typeof(Client), "TryGetCharacter", typeof(LocalCharacter).MakeByRefType()));
    }
}
