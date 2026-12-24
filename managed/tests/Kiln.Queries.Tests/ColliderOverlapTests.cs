// SPDX-License-Identifier: MIT
// 1.0: broad-phase collider and prop proximity queries (Queries.CollidersInBox, CollidersInSphere, PropsInBox, PropsInSphere).
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace QueriesTests;

public sealed class ColliderOverlapTests
{
    private static KilnHarness Started()
    {
        var kiln = new KilnHarness();
        kiln.Step(2);
        return kiln;
    }

    [Fact]
    public void CollidersInBox_and_CollidersInSphere_return_nearest_first_and_respect_exclude_and_max()
    {
        using var kiln = Started();
        var center = new WorldPosition(0, 10, 0);
        var far = kiln.Entities.Create(new WorldPosition(8, 10, 0));
        var near = kiln.Entities.Create(new WorldPosition(3, 10, 0));
        var corner = kiln.Entities.Create(new WorldPosition(9, 10, 9));  // inside 10x10x10 box, outside r=10 sphere (~12.73 m)
        var outside = kiln.Entities.Create(new WorldPosition(25, 10, 0));

        var box = kiln.Run(() => Queries.CollidersInBox(center, new WorldPosition(10, 10, 10)));
        Assert.True(box.Ok);
        Assert.Null(box.Reason);
        Assert.Equal([near, far, corner], box.Entities);
        Assert.Equal(3, box.Total);
        Assert.False(box.Truncated);
        Assert.DoesNotContain(outside, box.Entities);

        var sphere = kiln.Run(() => Queries.CollidersInSphere(center, 10));
        Assert.True(sphere.Ok);
        Assert.Equal([near, far], sphere.Entities);
        Assert.Equal(2, sphere.Total);
        Assert.False(sphere.Truncated);

        var excluded = kiln.Run(() => Queries.CollidersInSphere(center, 10, exclude: near));
        Assert.True(excluded.Ok);
        Assert.Equal([far], excluded.Entities);

        var truncated = kiln.Run(() => Queries.CollidersInSphere(center, 10, max: 1));
        Assert.True(truncated.Ok);
        Assert.Equal([near], truncated.Entities);
        Assert.Equal(2, truncated.Total);
        Assert.True(truncated.Truncated);
    }

    [Fact]
    public void PropsInSphere_and_PropsInBox_omit_creatures_factioned_objects_and_players()
    {
        using var kiln = Started();
        var center = new WorldPosition(100, 10, 100);
        var crate = kiln.Entities.Create(new WorldPosition(102, 10, 100));
        var barrel = kiln.Entities.Create(new WorldPosition(105, 10, 100));
        var wolf = kiln.Entities.Create(new WorldPosition(101, 10, 100));
        kiln.Entities.SetBytes(wolf, "Movement", new byte[80]);
        var trap = kiln.Entities.Create(new WorldPosition(103, 10, 100));
        kiln.Entities.SetBytes(trap, "Faction", new byte[4]);
        var player = kiln.Players.Join("TestPlayer", 76561198000000701, position: new WorldPosition(100.5, 10, 100));

        var allColliders = kiln.Run(() => Queries.CollidersInSphere(center, 10));
        Assert.Contains(crate, allColliders.Entities);
        Assert.Contains(barrel, allColliders.Entities);
        Assert.Contains(wolf, allColliders.Entities);
        Assert.Contains(trap, allColliders.Entities);

        var props = kiln.Run(() => Queries.PropsInSphere(center, 10));
        Assert.True(props.Ok);
        Assert.Equal([crate, barrel], props.Entities);
        Assert.Equal(2, props.Total);
        Assert.False(props.Truncated);
        Assert.DoesNotContain(player.Entity, props.Entities);

        var boxProps = kiln.Run(() => Queries.PropsInBox(center, new WorldPosition(10, 10, 10), max: 1));
        Assert.True(boxProps.Ok);
        Assert.Equal([crate], boxProps.Entities);
        Assert.Equal(2, boxProps.Total);
        Assert.True(boxProps.Truncated);
    }

    [Fact]
    public void Invalid_extents_off_tick_and_unavailable_capability_throw_cleanly()
    {
        using var kiln = Started();
        var center = new WorldPosition(0, 10, 0);

        Assert.Throws<InvalidOperationException>(() => Queries.CollidersInSphere(center, 5));
        Assert.Throws<InvalidOperationException>(() => Queries.PropsInBox(center, new WorldPosition(5, 5, 5)));

        Assert.Throws<ArgumentException>(() => kiln.Run(() => Queries.CollidersInSphere(center, -1)));
        Assert.Throws<ArgumentException>(() => kiln.Run(() => Queries.CollidersInSphere(center, Queries.MaxColliderExtent + 1)));
        Assert.Throws<ArgumentException>(() => kiln.Run(() => Queries.CollidersInBox(center, new WorldPosition(300, 1, 1))));
        Assert.Throws<ArgumentException>(() => kiln.Run(() => Queries.PropsInSphere(center, double.NaN)));
        Assert.Throws<ArgumentException>(() => kiln.Run(() => Queries.PropsInSphere(center, 5, max: 0)));

        kiln.Run(() => Capabilities.Report("queries.collider_volume", CapabilityState.Unavailable, CapabilityReason.Faulted, "off"));
        try
        {
            Assert.Equal("queries.collider_volume",
                Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => Queries.CollidersInSphere(center, 5))).Capability);
            Assert.Equal("queries.collider_volume",
                Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => Queries.PropsInBox(center, new WorldPosition(5, 5, 5)))).Capability);
        }
        finally
        {
            kiln.Run(() => Capabilities.Report("queries.collider_volume", CapabilityState.Available));
        }
    }

    [Fact]
    public void Native_broad_phase_buffer_truncation_sets_Truncated_and_keeps_Reason_null()
    {
        using var kiln = Started();
        var center = new WorldPosition(0, 10, 0);
        var crate = kiln.Entities.Create(new WorldPosition(2, 10, 0));
        KitFakes.State<QueriesFakeState>(kiln).ColliderBufferTruncated = true;

        var raw = kiln.Run(() => Queries.CollidersInBox(center, new WorldPosition(10, 10, 10), max: 16));
        Assert.True(raw.Ok);
        Assert.Null(raw.Reason);
        Assert.Equal([crate], raw.Entities);
        Assert.Equal(1, raw.Total);
        Assert.True(raw.Truncated);

        var props = kiln.Run(() => Queries.PropsInBox(center, new WorldPosition(10, 10, 10), max: 16));
        Assert.True(props.Ok);
        Assert.Null(props.Reason);
        Assert.Equal([crate], props.Entities);
        Assert.True(props.Truncated);
    }

    [Fact]
    public void Late_calls_after_mod_unload_return_OwnerRetired_without_throwing()
    {
        using var kiln = Started();
        var center = new WorldPosition(0, 10, 0);
        var crate = kiln.Entities.Create(new WorldPosition(2, 10, 0));
        var old = new ModContext(new ModInfo("queries-late", "queries-late", "1.0.0", Path.GetTempPath()), new Logger(0), Path.GetTempPath());
        var results = new List<EntityQueryResult>();

        kiln.Run(() =>
        {
            LateCalls.LateCall(old, () => results.Add(Queries.CollidersInBox(center, new WorldPosition(5, 5, 5))), () => 0, LateCallShapes.OnTick);
            LateCalls.LateCall(old, () => results.Add(Queries.CollidersInSphere(center, 5)), () => 0, LateCallShapes.OnTick);
            LateCalls.LateCall(old, () => results.Add(Queries.PropsInBox(center, new WorldPosition(5, 5, 5))), () => 0, LateCallShapes.OnTick);
            LateCalls.LateCall(old, () => results.Add(Queries.PropsInSphere(center, 5)), () => 0, LateCallShapes.OnTick);
        });

        Assert.Equal(4, results.Count);
        Assert.All(results, r =>
        {
            Assert.False(r.Ok);
            Assert.Equal("OwnerRetired", r.Reason);
            Assert.Empty(r.Entities);
            Assert.Equal(0, r.Total);
            Assert.False(r.Truncated);
        });
        Assert.NotEqual(EntityId.None, crate);
    }

    [Fact]
    public void Result_snapshot_survives_entities_dying_during_iteration()
    {
        using var kiln = Started();
        var center = new WorldPosition(0, 10, 0);
        var a = kiln.Entities.Create(new WorldPosition(1, 10, 0));
        var b = kiln.Entities.Create(new WorldPosition(2, 10, 0));
        var c = kiln.Entities.Create(new WorldPosition(3, 10, 0));

        var res = kiln.Run(() => Queries.PropsInSphere(center, 10));
        Assert.True(res.Ok);
        Assert.Equal([a, b, c], res.Entities);

        var visited = new List<EntityId>();
        kiln.Run(() =>
        {
            foreach (var e in res.Entities)
            {
                visited.Add(e);
                if (e == a) kiln.Entities.Destroy(b);
            }
        });
        Assert.Equal([a, b, c], visited);
        Assert.False(kiln.Run(() => World.Exists(b)));
    }
}
