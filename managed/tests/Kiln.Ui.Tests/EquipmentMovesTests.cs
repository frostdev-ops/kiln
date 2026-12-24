// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.FakeUi;
using Xunit;

namespace UiInventoryTestSuite;

[Collection(UiSerial.Name)]
public sealed class EquipmentMovesTests : IStorageMirrorLink, IDisposable
{
    private static EquipmentSheet Sheet(uint seq = 1) => new(9, seq,
        [new("a:ring", "Ring", "A", new(1), default, 0, 0),
         new("b:ring", "Ring", "B", new(1), default, 0, 0),
         new("c:ring", "Ring", "C", new(1), new(3), 1, 4)],
        [new(new(2), 1, 3, 3), new(new(2), 1, 3, 3), new(new(3), 1, 4, 4)], ItemsStatus.Done);

    private readonly EquipmentSheet _shown = Sheet();
    private readonly EquipmentMoves.Gate _moves;
    private EquipmentMoves.Session _session = new(ClientState.Remote, 2, 0, new(10));
    private readonly List<EquipmentPick> _remote = [], _local = [];
    private long _now = 100;
    private bool _connected = true;
    public bool Hosting { get; private set; }
    public EntityId LocalPlayer => _session.Player;
    IReadOnlyList<StorageMirrorViewer> IStorageMirrorLink.Viewers() => [];
    bool IStorageMirrorLink.CanSend(EntityId player) => false;
    bool IStorageMirrorLink.Send(EntityId player, StorageMirrorUpdate update) => false;
    bool IStorageMirrorLink.SendPick(StorageAmmoPick pick) => false;
    bool IStorageMirrorLink.SendEquipmentPick(EquipmentPick pick)
    {
        if (!_connected) return false;
        _remote.Add(pick);
        return true;
    }

    public EquipmentMovesTests()
    {
        PlayerStorageMirror.ResetForTests();
        PlayerStorageMirror.UseLinkForTests(this);
        PlayerStorageMirror.ReceiveSheet(_shown);
        _moves = new(() => _session, () => _now, (player, sheet, slot, choice) =>
        {
            _local.Add(new(sheet.View, sheet.Seq, slot, choice));
            return true;
        });
    }

    public void Dispose() => PlayerStorageMirror.ResetForTests();
    private bool Pick() => _moves.Submit(_shown, 1, 1, () => true);
    private void Host()
    {
        _session = new(ClientState.Hosting, 2, 3, new(10));
        Assert.False(Pick());
        _moves.Tick(10, 40);
        Assert.True(_moves.Status(_shown).Enabled);
    }

    [Fact]
    public void OneExactPickAcrossReopenUntilTheNextSheet()
    {
        Assert.True(Pick());
        _moves.Cancel();
        _now += EquipmentMoves.Gate.AnswerMs - 1;
        Assert.False(Pick());
        Assert.True(_moves.Pending(_shown));
        Assert.False(_moves.Status(_shown).Enabled);
        Assert.Equal(new EquipmentPick(9, 1, 1, 1), Assert.Single(_remote));
        PlayerStorageMirror.ReceiveSheet(Sheet());
        Assert.False(Pick()); // duplicate packet cannot re-arm
        var settled = Sheet(2);
        settled.Slots[1] = new("b:ring", "Ring", "B", new(1), new(2), 1, 3);
        PlayerStorageMirror.ReceiveSheet(settled);
        Assert.False(_moves.Pending(settled));
        Assert.False(Pick()); // the old sheet stays retired
        Assert.Equal((true, ""), _moves.Status(settled)); // no invented success message
        Assert.True(_moves.Submit(settled, 2, -1, () => true));
        Assert.Equal(new EquipmentPick(9, 2, 2, -1), _remote[1]);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, -1)]
    [InlineData(0, -2)]
    [InlineData(0, 2)]
    [InlineData(2, 2)]
    [InlineData(3, 1)]
    [InlineData(1, int.MaxValue)]
    public void NeverSubstituteAnotherSlotOrChoice(int slot, int choice)
    {
        Assert.False(_moves.Submit(_shown, slot, choice, () => true));
        Assert.NotEmpty(_moves.Status(_shown).Message);
        Assert.Empty(_remote);
    }

    [Fact]
    public void RejectRetiredSessionChangedSheetUnavailableChannelAndFailedSend()
    {
        Assert.False(_moves.Submit(_shown, 1, 1, () => false));
        Assert.False(_moves.Submit(_shown with { }, 1, 1, () => true));
        _connected = false;
        Assert.False(Pick());
        Assert.False(_moves.Pending(_shown));
        Assert.NotEmpty(_moves.Status(_shown).Message);
        _connected = true;
        Hosting = true;
        Assert.False(Pick()); // remote-only path cannot fall into SheetPicks
        Hosting = false;
        var calls = 0;
        Assert.False(_moves.Submit(_shown, 1, 1, () =>
        {
            if (++calls == 2) PlayerStorageMirror.ReceiveSheet(Sheet(2));
            return true;
        }));
        PlayerStorageMirror.WorldStopping();
        Assert.False(_moves.Status(_shown).Enabled);
        Assert.Empty(_remote);
    }

    [Fact]
    public void DisconnectDoesNotConfirmOrReplayAnOldRequestEvenWithReusedNumbers()
    {
        Assert.True(Pick());
        PlayerStorageMirror.WorldStopping();
        _session = default;
        Assert.False(Pick());
        var next = Sheet();
        PlayerStorageMirror.ReceiveSheet(next);
        Assert.False(_moves.Status(next).Enabled);
        _session = new(ClientState.Remote, 3, 0, new(10));
        Assert.False(Pick());
        Assert.True(_moves.Status(next).Enabled);
        Assert.Single(_remote);
    }

    [Fact]
    public void HostHandsOffOnlyOnceOnTheImmediateNextActiveStep()
    {
        Host();
        Assert.True(Pick());
        Assert.False(Pick());
        Assert.Empty(_local);
        _now += 40;
        _moves.Tick(11, 40);
        _moves.Cancel();
        _moves.Tick(12, 40);
        Assert.True(_moves.Pending(_shown));
        Assert.False(Pick());
        Assert.Equal(new EquipmentPick(9, 1, 1, 1), Assert.Single(_local));
        Assert.Empty(_remote);
    }

    [Theory]
    [InlineData("close")]
    [InlineData("popup")]
    [InlineData("pause")]
    [InlineData("stale")]
    [InlineData("skipped")]
    [InlineData("elapsed")]
    [InlineData("session")]
    [InlineData("player")]
    [InlineData("sheet")]
    [InlineData("disconnected")]
    [InlineData("closingAtDispatch")]
    public void InterruptedHostGestureNeverExecutesOnResume(string interruption)
    {
        Host();
        var active = true;
        var calls = 0;
        Assert.True(_moves.Submit(_shown, 1, 1, () =>
        {
            if (++calls == 2 && interruption == "closingAtDispatch") _moves.Cancel();
            return active;
        }));
        var before = _session;
        switch (interruption)
        {
            case "close": _moves.Cancel(); break;
            case "popup": active = false; break;
            case "pause": _session = default; break;
            case "stale": _now += EquipmentMoves.Gate.MaxStepMs + 1; break;
            case "session": _session = before with { Server = 4 }; break;
            case "player": _session = before with { Player = new(11) }; break;
            case "sheet": PlayerStorageMirror.ReceiveSheet(Sheet(2)); break;
            case "disconnected": PlayerStorageMirror.WorldStopping(); break;
        }
        _moves.Tick(interruption == "skipped" ? 12UL : 11UL, interruption == "elapsed" ? 1000 : 40);
        _session = before;
        active = true;
        _moves.Tick(12, 40);
        _moves.Tick(13, 40);
        Assert.False(_moves.Pending(_shown));
        Assert.Empty(_local);
        Assert.Empty(_remote);
    }

    [Fact]
    public void StalledHostIsReadOnlyAndServerFailuresAreVisible()
    {
        Host();
        _now += EquipmentMoves.Gate.MaxStepMs + 1;
        Assert.False(_moves.Status(_shown).Enabled);
        Assert.False(Pick());
        _moves.Tick(11, 1000);
        Assert.Empty(_local);
        foreach (var status in Enum.GetValues<ItemsStatus>())
            Assert.Equal(status == ItemsStatus.Done, EquipmentMoves.Explanation(status).Length == 0);
        Assert.Contains("backpack", EquipmentMoves.Explanation(ItemsStatus.NoRoom));
        Assert.Contains("changed", EquipmentMoves.Explanation(ItemsStatus.SlotChanged));
    }
}
