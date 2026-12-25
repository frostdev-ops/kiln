// SPDX-License-Identifier: MIT
// Players.ResendWorld and Players.SendRangeOf (since 1.0) over a fake kiln.world.area table: the player's slot goes to
// the native side, the range comes back as read, and a kiln.world whose table ends before the two calls turns them off.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.PlayerTests;

public sealed unsafe class PlayerResendTests : IDisposable
{
    private sealed class AreaBackend(nint area) : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => name == "world.resend";
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => name == AreaNative.Service ? area : 0;
        public ulong OwnerCreate(string id) => 42;
    }

    private static int _resends, _reads, _answer;
    private static uint _slot, _flags;
    private static float _factor;

    private static readonly EntityId Ada = new(3), Wolf = new(301);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Resend(ulong owner, uint slot)
    {
        _resends++;
        _slot = slot;
        return _answer;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Range(uint slot, AreaNative.SendRangeRecord* o)
    {
        _reads++;
        _slot = slot;
        if (o->Size != 24) return AreaNative.InvalidArgument;
        o->Flags = _flags;
        o->Factor = _factor;
        o->NearMetres = _factor * 100;
        o->FarMetres = _factor * 200;
        return _answer;
    }

    private readonly IKilnBackend _previous = Backend.Current;

    public PlayerResendTests()
    {
        _resends = _reads = _answer = 0;
        _slot = _flags = 0;
        _factor = 1;
        Players.SendSlotOverride = p => p == Ada ? 2 : null;
    }

    public void Dispose()
    {
        Players.SendSlotOverride = null;
        Backend.Current = _previous;
        AreaNative.Forget();
        Capabilities.Reset();
    }

    // tableSize: an older kiln.world publishes a table that ends before resend
    private static void Use(int tableSize = 0)
    {
        var t = (AreaNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(AreaNative.Table));
        t->Header = new ServiceHeader { Size = (uint)(tableSize == 0 ? sizeof(AreaNative.Table) : tableSize), Version = AreaNative.Version };
        t->Resend = &Resend;
        t->GetSendRange = &Range;
        Backend.Current = new AreaBackend((nint)t);
        AreaNative.Forget();
        Capabilities.Reset();
    }

    [Fact]
    public void A_resend_goes_to_the_players_slot()
    {
        Use();
        Assert.True(Players.ResendWorld(Ada));
        Assert.Equal((1, 2u), (_resends, _slot));
        Assert.False(Players.ResendWorld(Wolf));
        Assert.False(Players.ResendWorld(EntityId.None));
        Assert.Equal(1, _resends);
        _answer = AreaNative.Unavailable;  // no server world
        Assert.False(Players.ResendWorld(Ada));
    }

    [Fact]
    public void The_range_is_the_games_factor_and_says_when_it_is_cut()
    {
        Use();
        var full = Players.SendRangeOf(Ada)!.Value;
        Assert.Equal((1f, false, false, 100f, 200f), (full.Factor, full.Cut, full.Resending, full.NearMetres, full.FarMetres));
        _factor = 0.25f;
        _flags = AreaNative.SendCut | AreaNative.SendResending;
        var cut = Players.SendRangeOf(Ada)!.Value;
        Assert.Equal((true, true, 25f, 50f), (cut.Cut, cut.Resending, cut.NearMetres, cut.FarMetres));
        Assert.Null(Players.SendRangeOf(Wolf));
        _answer = AreaNative.NotFound;
        Assert.Null(Players.SendRangeOf(Ada));
    }

    [Fact]
    public void An_older_kiln_world_has_neither_and_says_so()
    {
        Use(tableSize: (int)Marshal.OffsetOf<AreaNative.Table>(nameof(AreaNative.Table.Resend)));
        Assert.Throws<KilnUnavailableException>(() => Players.ResendWorld(Ada));
        Assert.Null(Players.SendRangeOf(Ada));
        Assert.Equal((0, 0), (_resends, _reads));
    }
}
