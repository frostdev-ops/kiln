// SPDX-License-Identifier: MIT
// Client.Activity (1.0): what the player of this client is doing, from kiln.ui.activity (kiln_ui_activity.h,
// KilnUiActivity, 8 bytes). Native side: activity_core_test.cpp.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class ClientActivityContractTests : FakeTableTest
{
    private static int _rc, _reads;
    private static byte _kind, _area;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeRead(byte* o)
    {
        if (o == null || *(uint*)o != 8) return 1;
        _reads++;
        if (_rc != 0) return _rc;
        o[4] = _kind;
        o[5] = _area;
        return 0;
    }

    private void Serve(bool there)
    {
        var field = typeof(Client).GetField("_activity", BindingFlags.Static | BindingFlags.NonPublic)!;
        Swap(typeof(Client), "_activity", Pointer.Box(null, field.FieldType));
        Backend.Tables.Remove("kiln.ui.activity");
        if (!there) return;
        var size = sizeof(ServiceHeader) + sizeof(nint);
        var t = (byte*)NativeMemory.AllocZeroed((nuint)size);  // left allocated, as Alloc's blocks
        *(ServiceHeader*)t = new ServiceHeader { Size = (uint)size, Version = 1 };
        *(delegate* unmanaged[Cdecl]<byte*, int>*)(t + sizeof(ServiceHeader)) = &FakeRead;
        Backend.Tables["kiln.ui.activity"] = (nint)t;
    }

    [Theory]
    [InlineData(0, 0, ClientActivityKind.Unknown, null, "Unknown")]
    [InlineData(1, 0, ClientActivityKind.MainMenu, null, "Main menu")]
    [InlineData(2, 1, ClientActivityKind.Loading, false, "Loading")]
    [InlineData(3, 2, ClientActivityKind.Playing, true, "Playing")]
    [InlineData(4, 2, ClientActivityKind.Typing, true, "Typing")]
    [InlineData(5, 2, ClientActivityKind.Menu, true, "In a menu")]
    [InlineData(6, 0, ClientActivityKind.Map, null, "On the map")]
    [InlineData(7, 2, ClientActivityKind.Dead, true, "Dead")]
    [InlineData(99, 9, ClientActivityKind.Unknown, null, "Unknown")]  // a newer Kiln's value
    public void The_answer_as_the_native_side_gives_it(byte kind, byte area, ClientActivityKind expected, bool? loaded,
        string name)
    {
        (_rc, _kind, _area) = (0, kind, area);
        Serve(there: true);
        var now = Client.Activity;
        Assert.Equal(new ClientActivity(expected, loaded), now);
        Assert.Equal(name, now.DisplayName);
    }

    [Fact]
    public void No_answer_is_unknown_never_no()
    {
        (_rc, _kind, _area, _reads) = (4, 3, 2, 0);  // a dedicated server's table, or no snapshot
        Serve(there: true);
        Assert.Equal(new ClientActivity(ClientActivityKind.Unknown, null), Client.Activity);
        Assert.Equal(1, _reads);
        Serve(there: false);  // a Kiln before 1.0
        Assert.Equal(new ClientActivity(ClientActivityKind.Unknown, null), Client.Activity);
        Assert.Equal("Unknown", default(ClientActivity).DisplayName);
    }
}
