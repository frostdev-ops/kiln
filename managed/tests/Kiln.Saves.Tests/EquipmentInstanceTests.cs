// SPDX-License-Identifier: MIT
using Xunit;
using static Kiln.InstanceHarness;

namespace Kiln;

[Collection("instance data")]
public sealed class EquipmentInstanceTests
{
    // The checked native transfer and storage restore are simulated. Exercise
    // the real instance tracker, persistence generation and matching logic.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EquipmentAndBackpackLookalikesKeepSeparateDataAcrossAReorderedSaveAndRestart(bool identical)
    {
        using var h = new InstanceHarness();
        var fields = Rec.Of(Rec.Ring, level: 7, perksAvailable: 2);
        var other = identical ? fields : Rec.Of(Rec.Ring, level: 7, perksAvailable: 3);
        var world = h.World;
        var owner = world.Join(Hero);
        var holder = world.Chest(Guid.NewGuid(), default);
        Attach(world, owner, holder);
        var spare = world.Give(owner, 10, other);
        var selected = world.Give(owner, 11, fields);
        h.Tag(spare, 101);
        h.Tag(selected, 202);
        world.Swap(spare, selected);
        world.Move(selected, holder, 0);
        h.Tick();
        Assert.Equal(101, h.Count(world.At(owner, 11)));
        Assert.Equal(202, h.Count(world.At(holder, 0)));
        h.Save(1);
        world.SendCharacter(owner);

        var restored = new FakeInstanceWorld(12550) { PlayerLoaderWornFirst = true };
        restored.CharacterFiles[Hero] = world.SaveGame().Characters[Hero].ToList();
        Assert.Equal(DataMatch.Exact, h.Restart(1, restored, tick: false));
        var player = restored.Join(Hero);
        var equipment = restored.Chest(Guid.NewGuid(), default);
        var worn = restored.Give(equipment, 0, fields);
        Attach(restored, player, equipment);
        Store.Instances.StorageRestored(Hero, player);
        h.Tick();
        if (identical)
        {
            // Cross-link swaps can be invisible. Both tags must remain recoverable
            // and neither may be assigned by guessing from the two slot indices.
            var losses = h.Of<InstanceDataLostEvent>().ToArray();
            Assert.Equal(2, losses.Length);
            Assert.All(losses, e => Assert.Equal(InstanceLossReason.Ambiguous, e.Reason));
            Assert.Null(h.Count(restored.At(player, 11)));
            Assert.Null(h.Count(worn));
            var aside = h.Parked().OrderBy(p => p.FlatSlot).ToArray();
            Assert.Equal(2, aside.Length);
            Assert.All(aside, p => Assert.Equal(ParkedState.SetAside, p.State));
            Assert.Equal(11, aside[0].FlatSlot);
            Assert.Equal(101, aside[0].Value!.Count);
            Assert.Equal(PlayerStorageStore.BandBase, aside[1].FlatSlot);
            Assert.Equal(202, aside[1].Value!.Count);
            return;
        }

        Assert.Equal(101, h.Count(restored.At(player, 11)));
        Assert.Equal(202, h.Count(worn));
        restored.Move(worn, player, 10);
        h.Tick();
        Assert.Equal(202, h.Count(restored.At(player, 10)));
        Assert.Equal(101, h.Count(restored.At(player, 11)));
        Assert.Empty(h.Parked());
        Assert.Empty(h.Of<InstanceDataLostEvent>());

        static void Attach(FakeInstanceWorld w, EntityId p, EntityId slot) =>
            Store.Instances.World = new StorageInstanceWorld(w,
                place => place.Holder == slot ? new(p, PlayerStorageStore.BandBase + place.FlatSlot) : place,
                player => player == p ? [p, slot] : [player], _ => true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IdenticalBackpackItemsRequireAnUnambiguousWitnessAtRejoin(bool reordered)
    {
        using var h = new InstanceHarness();
        var fields = Rec.Of(Rec.Ring, level: 7, perksAvailable: 2);
        var world = h.World;
        world.PlayerLoaderWornFirst = true;
        var owner = world.Join(Hero);
        world.Give(owner, 256, Rec.Of(Rec.Sword, level: 5));
        var spare = world.Give(owner, 10, fields);
        var selected = world.Give(owner, 11, fields);
        h.Tag(spare, 101);
        h.Tag(selected, 202);
        h.Tick();
        if (reordered) world.Swap(spare, selected);
        h.Tick();
        h.Save(1);
        world.SendCharacter(owner);
        world.Crash(owner);
        h.Tick();
        var player = world.Join(Hero);
        h.Tick();
        if (reordered)
        {
            // This simulated abrupt departure lacks a trusted final ordering.
            Assert.Null(h.Count(world.At(player, 10)));
            Assert.Null(h.Count(world.At(player, 11)));
            var aside = h.Parked().OrderBy(p => p.FlatSlot).ToArray();
            Assert.Equal(2, aside.Length);
            Assert.All(aside, p => Assert.Equal(ParkedState.SetAside, p.State));
            Assert.Equal(10, aside[0].FlatSlot);
            Assert.Equal(202, aside[0].Value!.Count);
            Assert.Equal(11, aside[1].FlatSlot);
            Assert.Equal(101, aside[1].Value!.Count);
            var losses = h.Of<InstanceDataLostEvent>().ToArray();
            Assert.Equal(2, losses.Length);
            Assert.All(losses, e => Assert.Equal(InstanceLossReason.Ambiguous, e.Reason));
            return;
        }
        Assert.Equal(101, h.Count(world.At(player, 10)));
        Assert.Equal(202, h.Count(world.At(player, 11)));
        Assert.Empty(h.Parked());
        Assert.Empty(h.Of<InstanceDataLostEvent>());
    }
}
