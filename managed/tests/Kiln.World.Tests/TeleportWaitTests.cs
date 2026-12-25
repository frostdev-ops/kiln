// SPDX-License-Identifier: MIT
// TeleportOptions.Exact and WaitForGround (since 1.0) over fake kiln.world and kiln.world.travel tables: a request without
// them is the request it was before, Exact takes no offset and asks for no ground search, and a wait for the ground goes
// into the request with its limit and its end.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.WorldTests;

[Collection("kiln.world backend")]
public sealed unsafe class TeleportWaitTests
{
    private sealed class WaitBackend(nint world, nint travel) : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) =>
            name == WorldNative.Name ? world : name == TravelNative.Service ? travel : 0;
        public ulong OwnerCreate(string id) => 42;
    }

    private static uint _parts;
    private static int _teleports, _partsReads;
    private static uint _flags, _waitMs, _spawn;
    private static float _yaw;
    private static WorldNative.Vec3 _target;

    private static readonly EntityId P = new(7), Other = new(8), Altar = new(9);
    private static readonly WorldPosition There = new(1000, 50, 2000);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Parts()
    {
        _partsReads++;
        return _parts;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Teleported(ulong owner, WorldNative.TeleportRequest* r, ulong* id)
    {
        _teleports++;
        (_flags, _waitMs, _spawn, _yaw, _target) = (r->Flags, r->WaitMs, r->SpawnPoint, r->YawDeg, r->Target);
        *id = (ulong)_teleports;
        return WorldNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Cancelled(ulong id) => WorldNative.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PositionOf(uint entity, WorldNative.Vec3* position)
    {
        *position = new WorldNative.Vec3 { X = 100, Y = 20, Z = 300 };
        return WorldNative.Ok;
    }

    private static void With(Action body, uint parts = 0)
    {
        var world = (WorldNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(WorldNative.Table));
        world->Header = new ServiceHeader { Size = (uint)sizeof(WorldNative.Table), Version = WorldNative.Version };
        world->Teleport = &Teleported;
        world->TeleportCancel = &Cancelled;
        world->GetPosition = &PositionOf;
        var travel = (TravelNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(TravelNative.Table));
        travel->Header = new ServiceHeader { Size = (uint)sizeof(TravelNative.Table), Version = TravelNative.Version };
        travel->Parts = &Parts;
        var old = Backend.Current;
        Backend.Current = new WaitBackend((nint)world, (nint)travel);
        WorldNative.Reset();
        TravelNative.Forget();
        _parts = parts;
        _teleports = _partsReads = 0;
        _flags = _waitMs = _spawn = 0;
        _yaw = 0;
        _target = default;
        try
        {
            body();
        }
        finally
        {
            Backend.Current = old;
            WorldNative.Reset();
            TravelNative.Forget();
        }
    }

    // refused at the call, not through the task
    private static void Ask(TeleportOptions options) => _ = Teleport.To(P, There, options);

    [Fact]
    public void Without_the_new_options_the_request_is_as_before_and_nothing_else_is_read() => With(() =>
    {
        Teleport.To(P, There);
        Assert.Equal((1, 0u, 0u, 0u, 0f), (_teleports, _flags, _waitMs, _spawn, _yaw));
        Assert.Equal((1000.0, 50.0, 2000.0), (_target.X, _target.Y, _target.Z));
        Teleport.To(P, There, new TeleportOptions { YawDegrees = 90 });
        Assert.Equal((2u, 0u, 90f), (_flags, _waitMs, _yaw));
        Teleport.To(P, There, new TeleportOptions { FindGround = true, Checkpoint = true, GroundWait = TimeSpan.FromSeconds(5) });
        Assert.Equal((5u, 0u), (_flags, _waitMs));  // a wait's length without WaitForGround is not asked for
        Teleport.ToEntity(P, Other);
        Assert.Equal((1u, 101.5, 300.0), (_flags, _target.X, _target.Z));
        Teleport.ToSpawnPoint(P, Altar);
        Assert.Equal((9u, 0.0, 0.0), (_spawn, _target.X, _target.Z));
        Assert.Equal(0, _partsReads);
    });

    [Fact]
    public void Exact_takes_no_offset_and_no_ground_search() => With(() =>
    {
        Teleport.To(P, There, new TeleportOptions { Exact = true, FindGround = true, YawDegrees = 45 });
        Assert.Equal((2u, 1000.0, 45f), (_flags, _target.X, _yaw));
        Teleport.ToEntity(P, Other, options: new TeleportOptions { Exact = true });
        Assert.Equal((0u, 100.0, 20.0, 300.0), (_flags, _target.X, _target.Y, _target.Z));
        Teleport.ToSpawnPoint(P, Altar, new TeleportOptions { Exact = true });
        Assert.Equal((0u, 0u, 100.0, 300.0), (_flags, _spawn, _target.X, _target.Z));
        Assert.Equal(0, _partsReads);
    });

    [Fact]
    public void A_wait_for_the_ground_says_how_long_and_what_then() => With(() =>
    {
        Assert.True(Teleport.CanWaitForGround);
        Teleport.To(P, There, new TeleportOptions { WaitForGround = true });
        Assert.Equal((8u, 0u), (_flags, _waitMs));
        Teleport.To(P, There, new TeleportOptions
        {
            WaitForGround = true, GroundWait = TimeSpan.FromSeconds(2.5), OnGroundTimeout = TeleportGroundTimeout.Land,
        });
        Assert.Equal((24u, 2500u), (_flags, _waitMs));
        foreach (var wrong in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(-1) })
            Assert.Throws<ArgumentOutOfRangeException>(() => Ask(new TeleportOptions { WaitForGround = true, GroundWait = wrong }));
        Assert.Equal(2, _teleports);
        Teleport.To(P, There, new TeleportOptions { WaitForGround = true, GroundWait = TimeSpan.FromMinutes(10) });
        Assert.Equal(600_000u, _waitMs);  // long is not wrong
        Teleport.To(P, There, new TeleportOptions { WaitForGround = true, GroundWait = TimeSpan.MaxValue });
        Assert.Equal((uint.MaxValue, 4), (_waitMs, _teleports));
    }, parts: TravelNative.WaitPart);

    [Fact]
    public void Where_the_game_cannot_wait_a_teleport_that_asks_for_it_moves_nobody() => With(() =>
    {
        Assert.False(Teleport.CanWaitForGround);
        var no = Teleport.To(P, There, new TeleportOptions { WaitForGround = true }).GetAwaiter().GetResult();
        Assert.Equal((TeleportStatus.Failed, 0), (no.Status, _teleports));
        Assert.Contains("world.teleport_wait", no.Reason);
    });
}
