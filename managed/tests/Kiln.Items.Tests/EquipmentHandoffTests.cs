// SPDX-License-Identifier: MIT
using Kiln.TestKit;
using Xunit;

namespace Kiln.ItemsTests;

// Also runs against the stock service assemblies. Exercise the remote handlers
// and v1 codecs. TestKit has no native MoveChecked, so stop there with a refusal.
public sealed class EquipmentHandoffTests : IDisposable
{
    private sealed class Peer(StorageMirrorViewer viewer) : IStorageMirrorLink
    {
        internal bool Listed = true, Online = true;
        internal readonly List<EquipmentSheet> Sheets = [];
        public bool Hosting => false;
        public EntityId LocalPlayer => default;
        public IReadOnlyList<StorageMirrorViewer> Viewers() => Listed ? [viewer] : [];
        public bool CanSend(EntityId player) => Online && player == viewer.Player;
        public bool Send(EntityId player, StorageMirrorUpdate update) => true;
        public bool SendPick(StorageAmmoPick pick) => false;

        public bool SendSheet(EntityId player, EquipmentSheet sheet)
        {
            Assert.Equal(viewer.Player, player);
            var writer = new NetWriter();
            EquipmentSheet.Encode(sheet, writer);
            var reader = new NetReader(writer.WrittenSpan);
            Sheets.Add(EquipmentSheet.Decode(ref reader));
            return true;
        }
    }

    private readonly KilnHarness _kit = new();
    private readonly FakePlayer _player;
    private readonly ExtraEquipmentSlot _slot;
    private readonly ItemId _gear;
    private readonly Peer _peer;
    private long _now;

    public EquipmentHandoffTests()
    {
        _gear = _kit.Items.AddItem("Test_Gear", 1, ItemCategory.Equipment, true, ItemRarity.Rare, 9, 9);
        _player = _kit.Players.Join("Player", 1, position: default(WorldPosition));
        _kit.Step(2);
        var mod = HostAccess.CreateContext(new ModInfo("gear", "Gear", "1.0", Path.GetTempPath()),
            Backend.Current.OwnerCreate("mod:gear"), Path.GetTempPath());
        _slot = _kit.Run(() =>
        {
            var previous = HostAccess.Current;
            HostAccess.Current = mod;
            try { return Items.RegisterEquipmentSlot("slot", "Gear", _gear, StorageFilter.Items(_gear)); }
            finally { HostAccess.Current = previous; }
        });
        var p = _kit.Run(() => Players.Find(_player.Entity))!;
        _peer = new(new(p.Entity, p.AccountId, false, p.Handle, p.JoinedStep));
    }

    public void Dispose() => _kit.Dispose();

    private EquipmentSheet Start(bool equipped)
    {
        if (equipped)
        {
            _kit.PlayerStorage.Join(_player);
            _kit.PlayerStorage.Restore(_player, PlayerStorageSource.Server, true, 11,
                new HarnessStorageCopy(_slot.Storage.FullKey, 1, [new(0, _gear, 1, 9)]));
            _kit.PlayerStorage.Apply(_player);
        }
        else _kit.PlayerStorage.JoinAndRestore(_player);
        _kit.Step();
        _kit.Run(() => Capabilities.Report("saves.player_storage", CapabilityState.Available));
        PlayerStorageMirror.UseLinkForTests(_peer);
        PlayerStorageMirror.Clock = () => _now;
        Pass();
        return Assert.Single(_peer.Sheets);
    }

    private void Pass()
    {
        _now += 300;
        _kit.Run(PlayerStorageMirror.Pass);
    }

    private void Pick(EquipmentSheet sheet, int choice)
    {
        var writer = new NetWriter();
        EquipmentPick.Encode(new(sheet.View, sheet.Seq, 0, choice), writer);
        var reader = new NetReader(writer.WrittenSpan);
        var pick = EquipmentPick.Decode(ref reader);
        _kit.Run(() => PlayerStorageMirror.HandleEquipment(_player.Entity, pick));
    }

    [Fact]
    public void WaitingForTheFirstRestoreDoesNotPublishAnEmptyEquipmentSlot()
    {
        // TestKit supplies the first restore explicitly. Only the native host
        // knows when the first successful save of a new character has occurred.
        _kit.PlayerStorage.Join(_player);
        PlayerStorageMirror.UseLinkForTests(_peer);
        PlayerStorageMirror.Clock = () => _now;
        var calls = 0;
        EquipmentWatch.Move = (_, _, _, _, _) => throw new InvalidOperationException($"unexpected call {++calls}");
        Pass();
        Assert.Empty(_peer.Sheets);
        Assert.Empty(_kit.Run(() => EquipmentSnapshot.Read(_player.Entity, [_slot])).Slots);
        _kit.PlayerStorage.Restore(_player);
        _kit.PlayerStorage.Apply(_player);
        _kit.Step();
        Pass();
        var live = Assert.Single(_peer.Sheets);
        Assert.True(Assert.Single(live.Slots).Item.IsNone);
        Assert.False(live.Allows(0, -1));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void ReplacingLookalikesBetweenPublicationAndPickDoesNotRetargetTheMove()
    {
        Assert.Equal(2, _player.Inventory.Put(_gear, 2));
        var sheet = Start(false);
        var original = _kit.Run(() => EquipmentSnapshot.Read(_player.Entity, [_slot]));
        Assert.Equal(original.Choices[0], original.Choices[1]);
        _player.Inventory.Clear();
        Assert.Equal(2, _player.Inventory.Put(_gear, 2));
        var reloaded = _kit.Run(() => EquipmentSnapshot.Read(_player.Entity, [_slot]));
        Assert.Equal(original.Choices, reloaded.Choices);
        Assert.NotEqual(original.Sources[1].Ref, reloaded.Sources[1].Ref);
        Assert.False(original.Same(reloaded));
        var calls = 0;
        EquipmentWatch.Move = (_, _, _, _, _) => throw new InvalidOperationException($"unexpected call {++calls}");
        Pick(sheet, 1);
        Pass();
        var fresh = _peer.Sheets[^1];
        Assert.Equal(ItemsStatus.SlotChanged, fresh.Result);
        Assert.True(fresh.Seq > sheet.Seq);
        Assert.True(Assert.Single(fresh.Slots).Item.IsNone);
        Assert.Equal(reloaded.Choices, fresh.Pack);
        Pick(sheet, 1);
        Assert.Equal(0, calls);
        Assert.True(reloaded.Same(_kit.Run(() => EquipmentSnapshot.Read(_player.Entity, [_slot]))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PendingPickCannotReplayAfterChannelGapOrDeparture(bool departed)
    {
        Assert.Equal(2, _player.Inventory.Put(_gear, 2));
        var sheet = Start(false);
        Assert.Equal(2, sheet.Pack.Length);
        Assert.Equal(sheet.Pack[0], sheet.Pack[1]);
        var original = _kit.Run(() => Items.Read(_player.Entity)!.Slots.Where(s => !s.IsEmpty).ToArray());
        Assert.NotEqual(original[0].Ref, original[1].Ref);
        var pending = new TaskCompletionSource<MoveResult>();
        var calls = 0;
        EquipmentWatch.Move = (from, source, to, count, destination) =>
        {
            ++calls;
            Assert.Equal(original[1], source);
            Assert.Equal((_player.Entity, _slot.Storage.EntityOf(_player.Entity), 1), (from, to, count));
            Assert.True(destination!.IsEmpty);
            return pending.Task;
        };
        Pick(sheet, 1);
        Pick(sheet, 0);
        Assert.Equal(1, calls);

        _peer.Listed = !departed;
        _peer.Online = false;
        Pass();
        Pick(sheet, 1);
        if (departed)
        {
            _kit.PlayerStorage.Leave(_player);
            Assert.True(_kit.Run(() => _slot.Storage.EntityOf(_player.Entity)).IsNone);
            _kit.PlayerStorage.JoinAndRestore(_player);
        }
        _peer.Listed = _peer.Online = true;
        Pass();
        if (!departed) Assert.Single(_peer.Sheets); // still waiting for the move
        pending.SetResult(MoveResult.Fail(ItemsStatus.Refused, MoveKind.Stack, _player.Entity, default, "test"));
        Pass();
        var next = _peer.Sheets[^1];
        Assert.NotEqual(sheet.View, next.View);
        Assert.Equal(departed ? ItemsStatus.Done : ItemsStatus.Refused, next.Result);
        Assert.True(Assert.Single(next.Slots).Item.IsNone);
        Pick(sheet, 1);
        Pass();
        Assert.Equal(1, calls);
        Assert.Equal(original, _kit.Run(() => Items.Read(_player.Entity)!.Slots.Where(s => !s.IsEmpty).ToArray()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RejectedReturnKeepsTheExactEquippedRecordAndBackpack(bool writerAvailable)
    {
        var filler = _kit.Items.AddItem("Filler", 1);
        Assert.True(_player.Inventory.Put(filler, 2048) > 0);
        var sheet = Start(true);
        var player = _player.Entity;
        var original = _kit.Run(() => _slot.Equipped(player))!;
        Assert.Equal(_gear, original.Item);
        var pack = _kit.Run(() => Items.Read(player)!.Slots.ToArray());
        Assert.All(pack, cell => Assert.Equal(filler, cell.Item));
        if (!writerAvailable)
            _kit.Run(() => Capabilities.Report("saves.player_storage", CapabilityState.Unavailable, CapabilityReason.Faulted));
        var calls = 0;
        EquipmentWatch.Move = (from, source, to, count, destination) =>
        {
            ++calls;
            Assert.Equal(original, source);
            Assert.Equal((_slot.Storage.EntityOf(player), player, 1), (from, to, count));
            Assert.Null(destination);
            return Task.FromResult(MoveResult.Fail(ItemsStatus.NoRoom, MoveKind.Stack, from, to, "full"));
        };
        Pick(sheet, -1);
        Pass();
        var refusal = _peer.Sheets[^1];
        Assert.True(refusal.Seq > sheet.Seq);
        Assert.Equal(writerAvailable ? ItemsStatus.NoRoom : ItemsStatus.Unavailable, refusal.Result);
        Pick(sheet, -1);
        Pass();
        Assert.Equal(writerAvailable ? 1 : 0, calls);
        Assert.Equal(original, _kit.Run(() => _slot.Equipped(player)));
        Assert.Equal(pack, _kit.Run(() => Items.Read(player)!.Slots.ToArray()));
    }
}
