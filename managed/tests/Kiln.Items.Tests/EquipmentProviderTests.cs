// SPDX-License-Identifier: MIT
using Kiln.TestKit;
using Xunit;

namespace Kiln.ItemsTests;

public sealed class EquipmentProviderTests : IDisposable
{
    private readonly KilnHarness _kit = new();
    private readonly FakePlayer _player;
    private readonly ItemId _charm, _pouch, _supply;

    public EquipmentProviderTests()
    {
        _charm = _kit.Items.AddItem("Test_Charm", 1, ItemCategory.Equipment);
        _pouch = _kit.Items.AddItem("Test_Pouch", 1, ItemCategory.Equipment);
        _supply = _kit.Items.AddItem("Test_Supply", 10, ItemCategory.Consumables);
        _player = _kit.Players.Join("Test", 1, position: default(WorldPosition));
        _kit.Step(2);
    }

    public void Dispose() => _kit.Dispose();

    private static ModContext Provider(string id) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0", Path.GetTempPath()),
            Backend.Current.OwnerCreate("mod:" + id), Path.GetTempPath());

    private ExtraEquipmentSlot Register(ModContext owner, ItemId item, int order, out PlayerStorage? separate)
    {
        PlayerStorage? storage = null;
        var slot = _kit.Run(() =>
        {
            var previous = HostAccess.Current;
            HostAccess.Current = owner;
            try
            {
                if (item == _pouch)
                    storage = Items.RegisterPlayerStorage("supplies", 8, StorageFilter.Items(_supply));
                return Items.RegisterEquipmentSlot("worn", "Accessory", item, StorageFilter.Items(item), "Trinkets", order);
            }
            finally { HostAccess.Current = previous; }
        });
        separate = storage;
        return slot;
    }

    private void Restore(FakePlayer player, int count, bool absent = false)
    {
        _kit.PlayerStorage.Join(player);
        _kit.PlayerStorage.Restore(player, PlayerStorageSource.Client, true, 17,
            new HarnessStorageCopy("jewels:_e1.worn", 1, [new(0, _charm, 1)]),
            new HarnessStorageCopy("packs:_e1.worn", 1, [new(0, _pouch, 1)], Parked: absent),
            new HarnessStorageCopy("packs:supplies", 8, [new(3, _supply, count)], Parked: absent));
        _kit.PlayerStorage.Apply(player);
        _kit.Step(2);
    }

    private EquipmentSnapshot Snapshot(FakePlayer player) => _kit.Run(() =>
        EquipmentSnapshot.Read(player.Entity, PlayerStorageRuntime.EquipmentSlots()));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EachEquipmentRoundTripLeavesTheOtherSlotAndBothPlayersSuppliesUntouched(bool returnPouch)
    {
        var other = _kit.Players.Join("Other", 2, position: default(WorldPosition));
        _kit.Step(2);
        var pouch = Register(Provider("packs"), _pouch, 2, out var separate);
        var charm = Register(Provider("jewels"), _charm, 1, out _);
        Restore(_player, 3);
        Restore(other, 7);
        var target = returnPouch ? pouch : charm;
        var stable = returnPouch ? charm : pouch;
        var worn = returnPouch ? _pouch : _charm;
        var player = _player.Entity;
        var holder = _kit.Run(() => target.Storage.EntityOf(player));
        var supplies = separate!;
        InventorySlot[] Contents(FakePlayer p) => _kit.Run(() => supplies.Read(p.Entity)!.Slots.ToArray());
        var before = Contents(_player);
        var theirs = Contents(other);
        var otherSnapshot = Snapshot(other);
        var untouched = _kit.Run(() => stable.Equipped(player));
        Assert.NotNull(untouched);
        Assert.Equal(3, Assert.Single(before, s => s.Item == _supply).Count);
        Assert.Equal(7, Assert.Single(theirs, s => s.Item == _supply).Count);
        Assert.Equal([charm.FullId, pouch.FullId], Snapshot(_player).Slots.Select(s => s.Slot.FullId).ToArray());
        var changes = new List<ExtraEquipmentChangedEvent>();
        _kit.Run(() => Events.On<ExtraEquipmentChangedEvent>(changes.Add));
        _kit.Step(2);
        changes.Clear();
        _kit.Run(() => Capabilities.Report("saves.player_storage", CapabilityState.Available));

        // The TestKit has no checked move table. Simulate only the transfer of one isolated stack.
        var calls = 0;
        EquipmentWatch.Move = (from, source, to, amount, destination) =>
        {
            Assert.Equal((worn, 1), (source.Item, amount));
            Assert.Equal(calls++ == 0 ? (holder, player) : (player, holder), (from, to));
            var origin = _kit.Items.Of(from)!;
            Assert.Equal(worn, Assert.Single(origin.Slots, s => s.Item == worn).Item);
            Assert.Equal(1, _kit.Items.Of(to)!.Put(worn));
            origin.Clear();
            return Task.FromResult(new MoveResult(ItemsStatus.Done, MoveKind.Stack, from, to, 1, 1, 1, [], "", 0, false, 1, false));
        };
        void Verify()
        {
            _kit.Step(2);
            var change = Assert.Single(changes);
            Assert.Same(target, change.Slot);
            Assert.Equal(player, change.Player);
            Assert.Equal(untouched, _kit.Run(() => stable.Equipped(player)));
            Assert.True(otherSnapshot.Same(Snapshot(other)));
            Assert.Equal(before, Contents(_player));
            Assert.Equal(theirs, Contents(other));
            changes.Clear();
        }
        Assert.True((await _kit.Run(() => target.Unequip(player))).Succeeded);
        Verify();
        var shown = Snapshot(_player);
        Assert.Equal(returnPouch ? 2u : 1u, Assert.Single(shown.Choices).Fits);
        var source = Assert.Single(shown.Sources);
        Assert.Equal(worn, source.Item);
        Assert.True((await _kit.Run(() => target.Equip(player, source))).Succeeded);
        Verify();
        Assert.Equal(2, calls);
        Assert.Empty(Snapshot(_player).Choices);
        Assert.Equal(worn, _kit.Run(() => target.Equipped(player))!.Item);
        Assert.Equal(0, _player.Inventory.Count(worn));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReturningProviderReclaimsOnlyItsOwnParkedRecords(bool savedAsParked)
    {
        var charm = Register(Provider("jewels"), _charm, 1, out _);
        Restore(_player, 5, savedAsParked);
        var original = Assert.Single(Snapshot(_player).Slots);
        Assert.Same(charm, original.Slot);
        Assert.Equal(_charm, original.Cell.Item);
        Assert.Equal(_pouch, Assert.Single(_kit.PlayerStorage.Parked(_player, "packs:_e1.worn")).Item);
        Assert.Equal(5, Assert.Single(_kit.PlayerStorage.Parked(_player, "packs:supplies")).Count);

        var provider = Provider("packs");
        var pouch = Register(provider, _pouch, 2, out var supplies);
        _kit.Step(2);
        var restored = Snapshot(_player);
        Assert.Equal(2, restored.Slots.Length);
        Assert.Equal(original, restored.Slots[0]);
        Assert.Same(pouch, restored.Slots[1].Slot);
        Assert.Equal(_pouch, restored.Slots[1].Cell.Item);
        Assert.Equal(5, _kit.Run(() => supplies!.Read(_player.Entity))!.Count(_supply));
        Assert.Empty(_kit.PlayerStorage.Parked(_player, pouch.Storage.FullKey));
        Assert.Empty(_kit.PlayerStorage.Parked(_player, supplies!.FullKey));
        Assert.Empty(restored.Choices);
        _kit.Run(provider.Retire);
        _kit.Step();
        Assert.Equal(original, Assert.Single(Snapshot(_player).Slots));
        Assert.Null(_kit.Run(() => pouch.Equipped(_player.Entity)));
    }
}
