// SPDX-License-Identifier: MIT
// Teleport.Cast and TeleportCastEvent (since 1.0) over a fake kiln.world.travel table: the mirror is the header's records,
// a cast asks for what its options say, a refusal is a cast that is over, every state reaches the handlers, a landing can
// be sent elsewhere, the game's own travels come through the same event, and nobody's casts are followed for nobody.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.WorldTests;

[Collection("kiln.world backend")]
public sealed unsafe class TeleportCastTests
{
    private sealed class CastBackend(nint table, bool tick) : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => tick;
        public bool HasFeature(string name) => name == TravelNative.CastCapability;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => name == TravelNative.Service ? table : 0;
        public ulong OwnerCreate(string id) => 42;
    }

    private static uint _parts;
    private static int _casts, _refuse, _watches, _unwatches, _cancels;
    private static bool _mounted;
    private static ulong _next, _busyWith;
    private static TravelNative.CastRequest _asked;
    private static TravelNative.CastRecord _record;  // the one cast the fake knows
    private static WorldNative.Vec3 _sentTo;
    private static nint _watcher;

    private static readonly EntityId P = new(7);
    private static readonly WorldPosition There = new(1000, 50, 2000), Elsewhere = new(3000, 60, 4000);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Parts() => _parts;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Check(uint player, TravelNative.Check* o)
    {
        o->Known = 1;
        o->Mounted = _mounted ? 1u : 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Cast(ulong owner, TravelNative.CastRequest* r, ulong* id)
    {
        _casts++;
        _asked = *r;
        if (_refuse != 0)
        {
            *id = _busyWith;
            return _refuse;
        }
        *id = ++_next;
        _record = new TravelNative.CastRecord
        {
            State = (uint)TeleportCastState.Waiting, Id = *id, Player = r->Player, Flags = TravelNative.CastHasTarget, Target = r->Target,
        };
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CastRead(ulong id, TravelNative.CastRecord* o)
    {
        if (id != _record.Id) return WorldNative.NotFound;
        *o = _record;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CastOf(uint player, TravelNative.CastRecord* o)
    {
        if (player != _record.Player || _record.State >= (uint)TeleportCastState.Arrived) return WorldNative.NotFound;
        *o = _record;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CastSetTarget(ulong id, WorldNative.Vec3* target)
    {
        _sentTo = *target;
        _record.Target = *target;
        return id == _record.Id ? 0 : WorldNative.NotFound;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CastCancel(ulong id)
    {
        _cancels++;
        return id == _record.Id ? 0 : WorldNative.NotFound;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CastWatch(ulong owner, delegate* unmanaged[Cdecl]<TravelNative.CastRecord*, void*, void> fn, void* user)
    {
        _watcher = (nint)fn;
        if (fn == null) _unwatches++;
        else _watches++;
        return 0;
    }

    private static void With(Action body, uint parts = TravelNative.CastPart, bool tick = true)
    {
        var t = (TravelNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(TravelNative.Table));
        t->Header = new ServiceHeader { Size = (uint)sizeof(TravelNative.Table), Version = TravelNative.Version };
        t->Parts = &Parts;
        t->Read = &Check;
        t->Cast = &Cast;
        t->CastRead = &CastRead;
        t->CastOf = &CastOf;
        t->CastSetTarget = &CastSetTarget;
        t->CastCancel = &CastCancel;
        t->CastWatch = &CastWatch;
        var old = Backend.Current;
        Backend.Current = new CastBackend((nint)t, tick);
        TravelNative.Forget();
        _parts = parts;
        _casts = _refuse = _watches = _unwatches = _cancels = 0;
        _busyWith = 0;
        _mounted = false;
        _record = default;
        _watcher = 0;
        try
        {
            body();
        }
        finally
        {
            Backend.Current = old;
            TravelNative.Forget();
        }
    }

    // What the native side reports to the managed watcher.
    private static void Report(TeleportCastState state, TeleportCastEnd end = TeleportCastEnd.None)
    {
        _record.State = (uint)state;
        _record.End = (uint)end;
        Assert.NotEqual(0, _watcher);
        var copy = _record;
        ((delegate* unmanaged[Cdecl]<TravelNative.CastRecord*, void*, void>)_watcher)(&copy, null);
    }

    [Fact]
    public void The_mirror_is_the_headers_records()
    {
        Assert.Equal(48, sizeof(TravelNative.CastRequest));
        Assert.Equal(80, sizeof(TravelNative.CastRecord));
        Assert.Equal(88, sizeof(TravelNative.Table));
        Assert.Equal(16, (int)Marshal.OffsetOf<TravelNative.CastRequest>(nameof(TravelNative.CastRequest.Target)));
        Assert.Equal(32, (int)Marshal.OffsetOf<TravelNative.CastRecord>(nameof(TravelNative.CastRecord.Target)));
        Assert.Equal(56, (int)Marshal.OffsetOf<TravelNative.CastRecord>(nameof(TravelNative.CastRecord.From)));
    }

    [Fact]
    public void A_cast_asks_for_what_its_options_say() => With(() =>
    {
        Assert.True(Teleport.CanCast);
        var cast = Teleport.Cast(P, There, new TeleportCastOptions { Replace = true, RespectTravelRules = true, FindGround = true, YawDegrees = 90 });
        Assert.Equal((1, 15u, 7u, 90f, 1000.0), (_casts, _asked.Flags, _asked.Player, _asked.YawDeg, _asked.Target.X));
        Assert.Equal((TeleportCastState.Waiting, TeleportCastEnd.None, false, true), (cast.State, cast.End, cast.FromGame, cast.Running));
        Assert.Equal((P, There), (cast.Player, cast.Target!.Value));
        Assert.False(cast.Completion.IsCompleted);
        Teleport.Cast(P, There);
        Assert.Equal(0u, _asked.Flags);
        Assert.True(cast.Cancel() == false);  // the fake knows only the newer one
        Assert.Equal(1, _cancels);
    });

    [Fact]
    public void A_cast_that_waits_for_the_ground_says_how_long_and_what_then()
    {
        With(() =>
        {
            Teleport.Cast(P, There, new TeleportCastOptions { WaitForGround = true });
            Assert.Equal((TravelNative.CastWaitForGround, 0u), (_asked.Flags, _asked.WaitMs));
            Teleport.Cast(P, There, new TeleportCastOptions
            {
                WaitForGround = true, GroundWait = TimeSpan.FromSeconds(2.5), OnGroundTimeout = TeleportGroundTimeout.Land,
            });
            Assert.Equal((TravelNative.CastWaitForGround | TravelNative.CastLandAnyway, 2500u), (_asked.Flags, _asked.WaitMs));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
            {
                Teleport.Cast(P, There, new TeleportCastOptions { WaitForGround = true, GroundWait = TimeSpan.Zero });
            });
            Assert.Equal(2, _casts);
            Teleport.Cast(P, There, new TeleportCastOptions { WaitForGround = true, GroundWait = TimeSpan.FromMinutes(2) });
            Assert.Equal((120_000u, 3), (_asked.WaitMs, _casts));
        }, parts: TravelNative.CastPart | TravelNative.WaitPart);
        With(() =>
        {
            var no = Teleport.Cast(P, There, new TeleportCastOptions { WaitForGround = true });
            Assert.Equal((TeleportCastEnd.Refused, 0), (no.End, _casts));
            Assert.Contains("world.teleport_wait", no.Reason);
        });
    }

    [Fact]
    public void What_the_native_side_refuses_is_a_cast_that_is_over() => With(() =>
    {
        _refuse = WorldNative.Unavailable;
        var no = Teleport.Cast(P, There);
        Assert.Equal((TeleportCastState.Canceled, TeleportCastEnd.Refused, false), (no.State, no.End, no.Running));
        Assert.Equal(WorldNative.Describe(WorldNative.Unavailable), no.Reason);
        Assert.True(no.Completion.IsCompletedSuccessfully);
        Assert.False(no.SetTarget(Elsewhere));
        Assert.False(no.Cancel());
        _busyWith = 55;
        Assert.Equal(TeleportCastEnd.Busy, Teleport.Cast(P, There).End);
        Assert.Equal(TeleportCastEnd.Refused, Teleport.Cast(EntityId.None, There).End);
        Assert.Equal((2, 0), (_casts, _cancels));
        // a request the game's side takes for wrong says what is wrong with it
        _busyWith = 0;
        _refuse = WorldNative.InvalidArgument;
        no = Teleport.Cast(P, new WorldPosition(90000, 50, 2000));
        Assert.Equal(TeleportCastEnd.Refused, no.End);
        Assert.Contains("no place in the world", no.Reason);
        _mounted = true;
        no = Teleport.Cast(P, There);
        Assert.Equal((TeleportCastEnd.Mounted, "the player sits on a creature"), (no.End, no.Reason));
    });

    [Fact]
    public void A_mod_that_unloaded_starts_no_cast() => With(() =>
    {
        var mod = HostAccess.CreateContext(new ModInfo("m", "Cast mod", "1.0.0", AppContext.BaseDirectory), 777, AppContext.BaseDirectory);
        mod.Retire();
        var before = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try
        {
            var no = Teleport.Cast(P, There);
            Assert.Equal((TeleportCastState.Canceled, TeleportCastEnd.Refused, "the calling mod has unloaded"), (no.State, no.End, no.Reason));
            Assert.Equal((0, 0), (_casts, _watches));
        }
        finally { ModContext.CurrentMod = before; }
    });

    [Fact]
    public void Nothing_is_asked_where_casts_do_not_work()
    {
        With(() =>
        {
            Assert.False(Teleport.CanCast);
            var no = Teleport.Cast(P, There);
            Assert.Equal((TeleportCastState.Canceled, TeleportCastEnd.Refused), (no.State, no.End));
            Assert.Contains("world.travel_casts", no.Reason);
            Assert.Null(Teleport.CurrentCast(P));
            Assert.Equal((0, 0), (_casts, _watches));
        }, parts: 0);
        With(() =>
        {
            Assert.Throws<InvalidOperationException>(() => Teleport.Cast(P, There));
            Assert.Equal((0, 0), (_casts, _watches));
        }, tick: false);
    }

    [Fact]
    public void Every_state_reaches_the_handlers_and_a_landing_can_be_sent_elsewhere() => With(() =>
    {
        var seen = new List<(TeleportCastState State, TeleportCast Cast)>();
        using var sub = Events.On<TeleportCastEvent>(e =>
        {
            seen.Add((e.State, e.Cast));
            Assert.True(e.Involves(P));
            if (e.State == TeleportCastState.Landing) Assert.True(e.Cast.SetTarget(Elsewhere));
        });
        Assert.Equal(1, _watches);
        var cast = Teleport.Cast(P, There);
        Assert.Same(cast, Teleport.CurrentCast(P));
        Report(TeleportCastState.Casting);
        Report(TeleportCastState.Landing);
        Assert.Equal(3000.0, _sentTo.X);
        Assert.Equal(Elsewhere, cast.Target);
        Report(TeleportCastState.Arrived);
        Assert.Equal([TeleportCastState.Casting, TeleportCastState.Landing, TeleportCastState.Arrived], seen.Select(s => s.State));
        Assert.All(seen, s => Assert.Same(cast, s.Cast));
        Assert.Equal((TeleportCastState.Arrived, false), (cast.State, cast.Running));
        Assert.True(cast.Completion.IsCompletedSuccessfully);
        Assert.Equal(0, _unwatches);  // somebody listens
    });

    [Fact]
    public void The_games_own_travels_come_through_the_same_event() => With(() =>
    {
        TeleportCast? met = null;
        var sub = Events.On<TeleportCastEvent>(e => met = e.Cast);
        _record = new TravelNative.CastRecord { Id = 900, Player = P.Value, Flags = TravelNative.CastFromGame };
        Report(TeleportCastState.Casting);
        Assert.NotNull(met);
        Assert.Equal((true, TeleportCastState.Casting, (WorldPosition?)null), (met.FromGame, met.State, met.Target));
        Report(TeleportCastState.Canceled, TeleportCastEnd.Hit);
        Assert.Equal((TeleportCastState.Canceled, TeleportCastEnd.Hit), (met.State, met.End));
        Assert.True(met.Completion.IsCompletedSuccessfully);
        // nobody listens any longer: the next report ends the following
        sub.Dispose();
        _record = new TravelNative.CastRecord { Id = 901, Player = P.Value, Flags = TravelNative.CastFromGame };
        Report(TeleportCastState.Casting);
        Assert.Equal(1, _unwatches);
    });
}
