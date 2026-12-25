// SPDX-License-Identifier: MIT
// World.KeepAreaLoaded (since 0.2.0-dev.32.14) over a fake kiln.world.area table: the mirror is the header's records,
// bad numbers throw before any native call, a refusal is a result with its reason, a lease carries what was asked and
// releases once, and the row that is off names itself.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.WorldTests;

[Collection("kiln.world backend")]
public sealed unsafe class KeepAreaTests
{
    private sealed class AreaBackend(nint table, bool row, bool tick) : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => tick;
        public bool HasFeature(string name) => row && name == AreaNative.Capability;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => name == AreaNative.Service && table != 0 ? table : 0;
    }

    private static int _keeps, _releases, _renews;
    private static AreaNative.Request _asked;
    private static uint _renewSeconds, _end;
    private static bool _forgotten;
    private static ulong _releasedId;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Parts() => 3;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Keep(ulong owner, AreaNative.Request* r, AreaNative.Reply* o)
    {
        _keeps++;
        _asked = *r;
        if (r->Radius == 99)
        {
            o->Ok = 0;
            o->Refusal = 2;
            o->Reason = Str("TooMany"u8);
            return 0;
        }
        o->Ok = 1;
        o->Lease = 7;
        o->Parts = r->PlayerSlot == AreaNative.NoPlayer ? 3u : 7u;
        o->Reason = Str(""u8);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Renew(ulong owner, ulong lease, uint seconds)
    {
        _renews++;
        _renewSeconds = seconds;
        return _end == 0 ? 0 : 2;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Release(ulong owner, ulong lease)
    {
        _releases++;
        _releasedId = lease;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Info(ulong lease, AreaNative.Info* o)
    {
        if (_forgotten) return 2;  // KILN_ERR_NOT_FOUND: the server keeps the end of the last 64 ended leases only
        o->End = _end;
        o->Parts = _end == 0 ? 7u : 0u;
        o->MsLeft = _end == 0 ? 90_000u : 0u;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Status(AreaNative.Status* o) => 0;

    private static NativeStr Str(ReadOnlySpan<byte> utf8)
    {
        var p = (byte*)NativeMemory.Alloc((nuint)Math.Max(1, utf8.Length));
        utf8.CopyTo(new Span<byte>(p, utf8.Length));
        return new NativeStr { Ptr = p, Len = (nuint)utf8.Length };
    }

    private static T With<T>(Func<T> body, bool table = true, bool row = true, bool tick = true)
    {
        var t = (AreaNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(AreaNative.Table));
        t->Header = new ServiceHeader { Size = (uint)sizeof(AreaNative.Table), Version = AreaNative.Version };
        t->Parts = &Parts;
        t->Keep = &Keep;
        t->Renew = &Renew;
        t->Release = &Release;
        t->GetInfo = &Info;
        t->GetStatus = &Status;
        var old = Backend.Current;
        Backend.Current = new AreaBackend(table ? (nint)t : 0, row, tick);
        AreaNative.Forget();
        _keeps = _releases = _renews = 0;
        _end = 0;
        _forgotten = false;
        try
        {
            return body();
        }
        finally
        {
            Backend.Current = old;
            AreaNative.Forget();
        }
    }

    [Fact]
    public void The_mirror_is_the_headers_records()
    {
        Assert.Equal(48, sizeof(AreaNative.Request));
        Assert.Equal(40, sizeof(AreaNative.Reply));
        Assert.Equal(56, sizeof(AreaNative.Info));
        Assert.Equal(64, sizeof(AreaNative.Status));
        Assert.Equal(72, sizeof(AreaNative.Table));
        Assert.Equal(16, sizeof(AreaNative.SendRangeRecord));
        Assert.Equal(8, (int)Marshal.OffsetOf<AreaNative.Request>(nameof(AreaNative.Request.Center)));
        Assert.Equal(24, (int)Marshal.OffsetOf<AreaNative.Reply>(nameof(AreaNative.Reply.Reason)));
        Assert.Equal(48, (int)Marshal.OffsetOf<AreaNative.Info>(nameof(AreaNative.Info.MsLeft)));
    }

    [Fact]
    public void Numbers_that_are_no_area_throw_before_the_service_is_asked()
    {
        var at = new WorldPosition(1000, 50, 2000);
        With(() =>
        {
            Assert.Throws<ArgumentException>(() => World.KeepAreaLoaded(new WorldPosition(double.NaN, 0, 0), 32));
            Assert.Throws<ArgumentException>(() => World.KeepAreaLoaded(new WorldPosition(3e9, 0, 0), 32));
            Assert.Throws<ArgumentException>(() => World.KeepAreaLoaded(at, 0.5));
            Assert.Throws<ArgumentException>(() => World.KeepAreaLoaded(at, 256.5));
            Assert.Throws<ArgumentOutOfRangeException>(() => World.KeepAreaLoaded(at, 32, playerSlot: -1));
            Assert.Throws<ArgumentOutOfRangeException>(() => World.KeepAreaLoaded(at, 32, duration: TimeSpan.FromMilliseconds(500)));
            Assert.Throws<ArgumentOutOfRangeException>(() => World.KeepAreaLoaded(at, 32, duration: TimeSpan.FromMinutes(31)));
            Assert.Equal(0, _keeps);
            return 0;
        });
        With(() => Assert.Throws<InvalidOperationException>(() => World.KeepAreaLoaded(at, 32)), tick: false);
        Assert.Equal(0, _keeps);
    }

    [Fact]
    public void A_refusal_is_a_result_with_its_reason()
    {
        var r = With(() => World.KeepAreaLoaded(new WorldPosition(0, 0, 0), 99));
        Assert.Equal((false, "TooMany", (AreaLease?)null), (r.Ok, r.Reason, r.Lease));
    }

    [Fact]
    public void A_lease_carries_what_was_asked_and_releases_once()
    {
        var at = new WorldPosition(1000, 50, 2000);
        With(() =>
        {
            Assert.True(World.KeepAreaAvailable);
            Assert.Equal(KeepAreaParts.Cells | KeepAreaParts.Creatures, World.KeepAreaParts);
            var r = World.KeepAreaLoaded(at, 64, playerSlot: 3, duration: TimeSpan.FromSeconds(90));
            Assert.True(r.Ok);
            Assert.Null(r.Reason);
            var lease = r.Lease!;
            Assert.Equal((3u, 64.0, 90u, 1000.0), (_asked.PlayerSlot, _asked.Radius, _asked.Seconds, _asked.Center.X));
            Assert.Equal((7ul, at, 64.0, (int?)3), (lease.Id, lease.Center, lease.Radius, lease.PlayerSlot));
            Assert.Equal(KeepAreaParts.Cells | KeepAreaParts.Creatures | KeepAreaParts.Relevance, lease.Parts);
            Assert.True(lease.IsActive);
            Assert.Equal(TimeSpan.FromSeconds(90), lease.Remaining);
            Assert.Contains("player slot 3", lease.DisplayName);
            Assert.True(lease.Renew(TimeSpan.FromMinutes(30)));
            Assert.Equal(1800u, _renewSeconds);
            lease.Dispose();
            lease.Dispose();
            Assert.Equal((1, 7ul), (_releases, _releasedId));
            Assert.False(lease.Renew());  // released here: the service is not asked
            Assert.Equal(1, _renews);
            // no player, no duration: the service's defaults
            World.KeepAreaLoaded(at, 8);
            Assert.Equal((AreaNative.NoPlayer, 0u), (_asked.PlayerSlot, _asked.Seconds));
            // the server ended it: the lease says why
            _end = (uint)AreaLeaseEnd.PlayerLeft;
            Assert.Equal((AreaLeaseEnd.PlayerLeft, false, KeepAreaParts.None, TimeSpan.Zero), (lease.End, lease.IsActive, lease.Parts, lease.Remaining));
            // the server forgot it: the reason read last stays
            _forgotten = true;
            Assert.Equal((AreaLeaseEnd.PlayerLeft, false), (lease.End, lease.IsActive));
            // one never read after it ended is not live: ended, reason unknown (or released, when this mod released it)
            var unread = World.KeepAreaLoaded(at, 8).Lease!;
            Assert.Equal((AreaLeaseEnd.Forgotten, false, KeepAreaParts.None, TimeSpan.Zero), (unread.End, unread.IsActive, unread.Parts, unread.Remaining));
            _forgotten = false;
            var mine = World.KeepAreaLoaded(at, 8).Lease!;
            mine.Dispose();
            _forgotten = true;
            Assert.Equal(AreaLeaseEnd.Released, mine.End);
            return 0;
        });
    }

    [Fact]
    public void A_row_that_is_off_names_itself()
    {
        var at = new WorldPosition(0, 0, 0);
        Assert.Equal("world.keep_area", With(() => Assert.Throws<KilnUnavailableException>(() => World.KeepAreaLoaded(at, 8)), row: false).Capability);
        Assert.Equal("world.keep_area", With(() => Assert.Throws<KilnUnavailableException>(() => World.KeepAreaLoaded(at, 8)), table: false).Capability);
        Assert.Equal(0, _keeps);
        Assert.Equal(KeepAreaParts.None, With(() => World.KeepAreaParts, table: false));
    }
}
