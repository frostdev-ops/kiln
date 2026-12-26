// SPDX-License-Identifier: MIT
using Kiln.TestKit;
using Xunit;

namespace Kiln.ItemsTests;

public sealed class EquipmentOverlayNetworkTests
{
    // Two recipients on one server, with the actual sheet and pick codecs.
    private sealed class Link(StorageMirrorViewer first, StorageMirrorViewer second) : IStorageMirrorLink
    {
        public readonly Dictionary<EntityId, EquipmentSheet> Latest = [];
        public bool Hosting => false;
        public EntityId LocalPlayer => default;
        public IReadOnlyList<StorageMirrorViewer> Viewers() => [first, second];
        public bool CanSend(EntityId player) => player == first.Player || player == second.Player;
        public bool Send(EntityId player, StorageMirrorUpdate update) => true;
        public bool SendPick(StorageAmmoPick pick) => false;
        public bool SendSheet(EntityId player, EquipmentSheet sheet)
        {
            var writer = new NetWriter();
            EquipmentSheet.Encode(sheet, writer);
            var reader = new NetReader(writer.WrittenSpan);
            Latest[player] = EquipmentSheet.Decode(ref reader);
            return true;
        }
    }

    [Fact]
    public void TwoOwnersKeepIndependentRestoresPicksAndPendingResultsWithIdenticalGear()
    {
        using var kit = new KilnHarness();
        var gear = kit.Items.AddItem("Test_Gear", 1, ItemCategory.Equipment, gear: true);
        var saved = kit.Items.AddItem("Test_Saved", 1, ItemCategory.Equipment);
        var a = kit.Players.Join("First", 1, position: default(WorldPosition));
        var b = kit.Players.Join("Second", 2, position: default(WorldPosition));
        kit.Step(2);
        var mod = HostAccess.CreateContext(new ModInfo("accessories", "Accessories", "1.0", Path.GetTempPath()),
            Backend.Current.OwnerCreate("mod:accessories"), Path.GetTempPath());
        var (target, restored) = kit.Run(() =>
        {
            var previous = HostAccess.Current;
            HostAccess.Current = mod;
            try
            {
                return (Items.RegisterEquipmentSlot("target", "Target", gear, order: 1),
                    Items.RegisterEquipmentSlot("other", "Other", saved, order: 2));
            }
            finally { HostAccess.Current = previous; }
        });
        kit.PlayerStorage.JoinAndRestore(a);
        kit.PlayerStorage.Join(b);
        kit.PlayerStorage.Restore(b, PlayerStorageSource.Client, true, 9,
            new HarnessStorageCopy(restored.Storage.FullKey, 1, [new(0, saved, 1)]));
        kit.PlayerStorage.Apply(b);
        kit.Step();
        kit.Run(() => Capabilities.Report("saves.player_storage", CapabilityState.Available));
        Assert.Equal(2, a.Inventory.Put(gear, 2));
        Assert.Equal(2, b.Inventory.Put(gear, 2));

        StorageMirrorViewer Viewer(FakePlayer player)
        {
            var p = kit.Run(() => Players.Find(player.Entity))!;
            return new(p.Entity, p.AccountId, false, p.Handle, p.JoinedStep);
        }
        var link = new Link(Viewer(a), Viewer(b));
        PlayerStorageMirror.UseLinkForTests(link);
        long now = 0;
        PlayerStorageMirror.Clock = () => now;
        void Pass()
        {
            now += 300;
            kit.Run(PlayerStorageMirror.Pass);
        }
        void Pick(FakePlayer sender, EquipmentSheet sheet)
        {
            var writer = new NetWriter();
            EquipmentPick.Encode(new(sheet.View, sheet.Seq, 0, 1), writer);
            var reader = new NetReader(writer.WrittenSpan);
            var pick = EquipmentPick.Decode(ref reader);
            kit.Run(() => PlayerStorageMirror.HandleEquipment(sender.Entity, pick));
        }
        Pass();
        var first = link.Latest[a.Entity];
        var second = link.Latest[b.Entity];
        Assert.Equal(target.FullId, first.Slots[0].FullId);
        Assert.True(first.Slots[1].Item.IsNone);
        Assert.Equal(saved, second.Slots[1].Item);
        Assert.True(first.Allows(0, 1) && second.Allows(0, 1));
        Assert.Equal(first.Pack[0], first.Pack[1]);
        Assert.Equal(first.Pack, second.Pack);
        var calls = new List<EntityId>();
        var pending = new TaskCompletionSource<MoveResult>();
        var holder = kit.Run(() => target.Storage.EntityOf(a.Entity));
        // The kit lacks native checked moves. Capture the exact source and return
        // refusals at that boundary without reconstructing an inventory.
        EquipmentWatch.Move = (from, source, to, count, destination) =>
        {
            calls.Add(from);
            var items = Items.Read(from)!.Slots.Where(s => !s.IsEmpty).ToArray();
            Assert.NotEqual(items[0].Ref, items[1].Ref);
            Assert.Equal(items[1], source);
            Assert.Equal(target.Storage.EntityOf(from), to);
            Assert.True(destination!.IsEmpty);
            return from == a.Entity ? pending.Task :
                Task.FromResult(MoveResult.Fail(ItemsStatus.NoRoom, MoveKind.Stack, from, to, "test"));
        };
        Pick(b, first);
        Pick(a, second);
        Assert.Empty(calls);
        a.Inventory.Clear();
        Assert.Equal(2, a.Inventory.Put(gear, 2)); // same cells, definitions and levels, new instances
        Pick(a, first);
        Pass();
        Assert.Empty(calls);
        var refreshed = link.Latest[a.Entity];
        Assert.Equal(ItemsStatus.SlotChanged, refreshed.Result);
        Pick(a, refreshed);
        Pick(a, refreshed);
        Pick(b, second);
        Pass();
        Assert.Equal([a.Entity, b.Entity], calls.ToArray());
        Assert.Same(refreshed, link.Latest[a.Entity]);
        Assert.Equal(ItemsStatus.NoRoom, link.Latest[b.Entity].Result);
        pending.SetResult(MoveResult.Fail(ItemsStatus.Refused, MoveKind.Stack, a.Entity, holder, "test"));
        Pass();
        Assert.Equal(ItemsStatus.Refused, link.Latest[a.Entity].Result);
        Assert.Equal(ItemsStatus.NoRoom, link.Latest[b.Entity].Result);
        Assert.Equal(saved, link.Latest[b.Entity].Slots[1].Item);
        Assert.True(link.Latest[a.Entity].Slots[1].Item.IsNone);
        Assert.Equal(2, a.Inventory.Count(gear));
        Assert.Equal(2, b.Inventory.Count(gear));
    }
}
