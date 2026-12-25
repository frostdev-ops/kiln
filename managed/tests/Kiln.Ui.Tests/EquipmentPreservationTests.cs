// SPDX-License-Identifier: MIT
using System.Numerics;
using Kiln;
using Kiln.FakeUi;
using Xunit;
using Hit = Kiln.EquipmentView.Hit;
using Zone = Kiln.EquipmentView.Zone;

namespace UiInventoryTestSuite;

// Exercise the entire client path between two simulated wire endpoints. The
// server's registration, storage and checked move tests live in ExtraEquipmentTests.
[Collection(UiSerial.Name)]
public sealed class EquipmentPreservationTests : IStorageMirrorLink, IDisposable
{
    private readonly List<EquipmentPick> _sent = [];
    private readonly EquipmentMoves.Gate _gate = new(
        static () => new(ClientState.Remote, 1, 0, new(9)), static () => 100,
        static (_, _, _, _) => throw new InvalidOperationException("Remote pick reached the host path"));
    private readonly EquipmentView _view = new();
    private EquipmentPageLayout Layout => EquipmentPageLayout.Create(1920, 1080, 108, 1, 20, _view.GroupSize,
        PlayerStorageMirror.Sheet?.Slots.Length ?? 0, PlayerStorageMirror.Sheet?.Pack.Length ?? 0);

    public EquipmentPreservationTests()
    {
        PlayerStorageMirror.ResetForTests();
        PlayerStorageMirror.UseLinkForTests(this);
        _view.SubmitMove = _gate.Submit;
    }

    public void Dispose() => PlayerStorageMirror.ResetForTests();
    bool IStorageMirrorLink.Hosting => false;
    EntityId IStorageMirrorLink.LocalPlayer => new(9);
    IReadOnlyList<StorageMirrorViewer> IStorageMirrorLink.Viewers() => [];
    bool IStorageMirrorLink.CanSend(EntityId player) => false;
    bool IStorageMirrorLink.Send(EntityId player, StorageMirrorUpdate update) => false;
    bool IStorageMirrorLink.SendPick(StorageAmmoPick pick) => throw new InvalidOperationException("Unexpected ammo pick");

    bool IStorageMirrorLink.SendEquipmentPick(EquipmentPick pick)
    {
        var writer = new NetWriter();
        EquipmentPick.Encode(pick, writer);
        var reader = new NetReader(writer.WrittenSpan);
        _sent.Add(EquipmentPick.Decode(ref reader));
        return true;
    }

    private static EquipmentSheet Receive(EquipmentSheet update)
    {
        var writer = new NetWriter();
        EquipmentSheet.Encode(update, writer);
        var reader = new NetReader(writer.WrittenSpan);
        PlayerStorageMirror.ReceiveSheet(EquipmentSheet.Decode(ref reader));
        return Assert.IsType<EquipmentSheet>(PlayerStorageMirror.Sheet);
    }

    private Hit Cell(bool pack, int index)
    {
        var rect = Layout.Cell(pack, index);
        Assert.True(rect.Width > 0 && rect.Height > 0);
        return _view.Target(Layout, new Vector2(rect.X + rect.Width / 2, rect.Y + rect.Height / 2));
    }

    private void Pointer(Hit from, Hit to, bool right = false)
    {
        _view.Gesture(default, false, false, true);
        _view.Gesture(from, !right, right, true);
        _view.Gesture(to, !right, right, true);
        var press = _view.Gesture(to, false, false, true);
        Assert.Equal((from, to, right), press);
        _view.Act(press.Start, press.End, press.Right, Layout, true, static () => true);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(24)]
    public void EveryRegisteredSlotRoutesItsFilteredChoiceToTheOriginalWireIndex(int count)
    {
        // Two owners share the same local IDs and labels. Each group contains
        // one pair. A common item precedes the per-slot items in reverse order.
        var slots = new ExtraEquipmentSlotView[count];
        var pack = new List<EquipmentChoice>();
        if (count > 0) pack.Add(new(new(1), 1, 0, (1u << count) - 1));
        for (int i = 0; i < count; i++)
        {
            var owner = i % 2 == 0 ? "amber" : "blue";
            slots[i] = new($"{owner}:accessory{i / 2:D2}", "Charm", $"Set {i / 2:D2}", new(2), default, 0, 0);
            pack.Add(new(new((uint)(100 + i)), 1, 0, 1u << (count - i - 1)));
        }

        Assert.Null(PlayerStorageMirror.Sheet);
        var sheet = Receive(new(7, 1, slots, [.. pack], ItemsStatus.Done));
        Assert.True(_view.Bind(sheet));
        Assert.Equal(slots.Select(s => s.FullId), Items.LocalExtraEquipment.Select(s => s.FullId));
        Assert.Equal((count + 1) / 2, _view.Groups);
        Assert.Equal(count > 0, _gate.Status(sheet).Enabled);
        for (int i = 0; i < count; i++)
        {
            if (i > 0 && i % 2 == 0) _view.ChangeGroup(1);
            var slot = Cell(false, i % 2);
            Assert.Equal(new Hit(Zone.Slot, i), slot);
            Pointer(slot, slot);
            Assert.Equal((i, 2), (_view.Slot, _view.Matching));
            var choice = Cell(true, 1);
            Assert.Equal(new Hit(Zone.Pack, 1), choice);
            Pointer(choice, choice, true);
            Assert.True(_gate.Pending(sheet));
            // A retransmission and a second device's confirm during the same
            // frame must leave exactly one request for this revision.
            Assert.Same(sheet, Receive(sheet));
            _view.Act(new(Zone.Action), new(Zone.Action), false, Layout, true, static () => true);
            Assert.Equal(new EquipmentPick(7, sheet.Seq, i, count - i), Assert.Single(_sent));
            _sent.Clear();
            sheet = Receive(sheet with { Seq = sheet.Seq + 1, Result = ItemsStatus.Refused });
            Assert.True(_view.Bind(sheet));
            Assert.True(_gate.Status(sheet).Enabled);
            Assert.Contains("refused", _gate.Status(sheet).Message);
            Assert.Equal((i, -1), (_view.Slot, _view.Choice));
            Assert.True(Items.LocalExtraEquipment[i].Item.IsNone);
        }

        var cleared = Receive(new(7, sheet.Seq + 1, [], [], ItemsStatus.Done));
        Assert.True(_view.Bind(cleared));
        Assert.Same(cleared, Receive(sheet));
        Assert.Empty(Items.LocalExtraEquipment);
        Assert.Equal((0, 0), (_view.Groups, _view.Matching));
        Assert.False(_gate.Submit(sheet, 0, 0, static () => true));
        Assert.Empty(_sent);
    }

    [Theory]
    [InlineData("drag")]
    [InlineData("right")]
    [InlineData("confirm")]
    public void EquipAndUnequipRequireFreshRepliesAndKeepTheItemOnNoRoom(string gesture)
    {
        var variants = Enumerable.Range(1, 8).Select(i => new EquipmentChoice(new((uint)i), 1, 0, 1)).ToArray();
        ExtraEquipmentSlotView Slot(bool worn) => new("fixture:light", "Light", "Accessories", new(9),
            worn ? variants[1].Item : default, worn ? 1 : 0, 0);
        var sheet = Receive(new(8, 1, [Slot(false)], variants, ItemsStatus.Done));
        _view.Bind(sheet);
        Assert.Equal(8, _view.Matching);
        void Confirm() => _view.Act(new(Zone.Action), new(Zone.Action), false, Layout, true, static () => true);
        var item = Cell(true, 1);
        var slot = Cell(false, 0);
        if (gesture == "drag") Pointer(item, slot);
        else if (gesture == "right") Pointer(item, item, true);
        else
        {
            _view.FocusPack(true);
            _view.Move(1, 0, Layout);
            Confirm();
        }
        Assert.Equal(new EquipmentPick(8, 1, 0, 1), Assert.Single(_sent));
        Assert.True(Assert.Single(Items.LocalExtraEquipment).Item.IsNone);
        var worn = Receive(sheet with { Seq = 2, Slots = [Slot(true)], Pack = [.. variants.Where((_, i) => i != 1)] });
        _view.Bind(worn);
        Assert.Equal(variants[1].Item, Assert.Single(Items.LocalExtraEquipment).Item);
        slot = Cell(false, 0);
        if (gesture == "drag") Pointer(slot, Cell(true, 0));
        else if (gesture == "right") Pointer(slot, slot, true);
        else Confirm();
        Assert.Equal(new EquipmentPick(8, 2, 0, -1), _sent[1]);
        _gate.Cancel();
        Confirm();
        Assert.True(_gate.Pending(worn));
        var refusal = Receive(worn with { Seq = 3, Pack = [], Result = ItemsStatus.NoRoom });
        _view.Bind(refusal);
        Assert.Contains("backpack", _gate.Status(refusal).Message);
        Assert.Equal(variants[1].Item, Assert.Single(Items.LocalExtraEquipment).Item);
        Assert.Equal(0, _view.Matching);
        Confirm(); // explicit retry after the refusal
        var returned = Receive(sheet with { Seq = 4, Pack = [variants[1]] });
        _view.Bind(returned);
        Assert.True(Assert.Single(Items.LocalExtraEquipment).Item.IsNone);
        Assert.Same(returned, Receive(refusal));
        _view.FocusPack(true);
        PlayerStorageMirror.WorldStopping();
        Confirm();
        Assert.Empty(Items.LocalExtraEquipment);
        Assert.False(_gate.Status(returned).Enabled);
        Assert.Equal(new EquipmentPick[] { new(8, 1, 0, 1), new(8, 2, 0, -1), new(8, 3, 0, -1) }, _sent);
    }
}
