// SPDX-License-Identifier: MIT
// Who sits in a seat, as the players near hear it (since 0.2.0-dev.33.31): the message and what a screen keeps of it.
using Xunit;

namespace Kiln.ContractTests;

public sealed partial class RideSeatTests
{
    private static readonly EntityId Sitter = new(16), Mount = new(8000);

    [Theory]
    [InlineData("get off")]
    [InlineData("operator")]
    [InlineData("mod unloads")]
    [InlineData("body gone")]
    public void PlayersNearHearWhoSitsAndThatItIsOver(string way)
    {
        List<RiderSeated> told = [];
        var seats = new RideSeatCoordinator(seated: told.Add);
        var binding = new Binding();
        var ride = seats.Board(binding);
        Assert.Empty(told);  // nothing holds them yet
        Step(seats);
        Assert.Equal([new RiderSeated(Sitter, Mount, 0)], told);
        binding.Attachment!.Status = AttachmentStatus.Active;
        for (var i = 0; i < 90; i++) Step(seats);  // under two seconds
        Assert.Single(told);
        for (var i = 0; i < 20; i++) Step(seats);
        Assert.Equal(2, told.Count);  // again, for who came near since

        switch (way)
        {
            case "get off": seats.End(ride.Id, 5); break;
            case "operator": seats.End(ride.Id, 0, forced: true); break;
            case "mod unloads": seats.EndOwner(5, error => throw error); break;
            default:
                binding.Reason = RideReason.Stale;
                Step(seats);
                break;
        }
        binding.Attachment.Status = AttachmentStatus.Ended;
        for (var i = 0; i < 200; i++) Step(seats);
        Assert.Equal(3, told.Count);
        Assert.Equal(new RiderSeated(Sitter, Mount, RiderSeated.Over), told[^1]);
    }

    [Fact]
    public void ARideThatNeverHeldTheRiderIsNotToldOfAtAll()
    {
        List<RiderSeated> told = [];
        var seats = new RideSeatCoordinator(seated: told.Add);
        seats.Board(new Binding { AttachmentFailure = RideReason.AttachmentRefused });
        for (var i = 0; i < 200; i++) Step(seats);
        Assert.Empty(told);
    }

    [Fact]
    public void TheSeatedMessageKeepsItsFields()
    {
        var seated = new RiderSeated(Sitter, Mount, RiderSeated.Over);
        var writer = new NetWriter();
        seated.Encode(writer);
        var reader = new NetReader(writer.WrittenSpan);
        Assert.Equal(seated, RiderSeated.Decode(ref reader));
        Assert.True(seated.Sound);
        Assert.False(new RiderSeated(default, Mount, 0).Sound);
        Assert.False(new RiderSeated(Sitter, default, 0).Sound);
    }

    [Fact]
    public void AScreenForgetsSomebodyItHearsNoMoreOf()
    {
        var (was, now) = (SeatedRiders.Now, 1_000L);
        SeatedRiders.Now = () => now;
        try
        {
            SeatedRiders.Clear();
            SeatedRiders.Heard(new(default, Mount, 0));
            Assert.False(SeatedRiders.Any);

            SeatedRiders.Heard(new(Sitter, Mount, 0));
            Assert.True(SeatedRiders.Sits(Sitter, out _));
            Assert.False(SeatedRiders.Sits(new(17), out _));
            now += 4_999;
            Assert.True(SeatedRiders.Sits(Sitter, out _));
            now += 1;
            Assert.False(SeatedRiders.Sits(Sitter, out _));
            SeatedRiders.Heard(new(new(17), Mount, 0));  // and dropped when the next one is heard of
            SeatedRiders.Heard(new(new(17), Mount, RiderSeated.Over));
            Assert.False(SeatedRiders.Any);

            SeatedRiders.Heard(new(Sitter, Mount, 0));
            SeatedRiders.Heard(new(Sitter, Mount, RiderSeated.Over));
            Assert.False(SeatedRiders.Sits(Sitter, out _));
        }
        finally
        {
            SeatedRiders.Clear();
            SeatedRiders.Now = was;
        }
    }

    // ClientWaterFx as the running build has it: the height, the loop's handle, the state, the flags, whose it is.
    private static readonly RiderSplash.Layout Water = new(Size: 12, LastY: 0, LastState: 8, Flags: 9,
        Waiting: 1 << 2 | 1 << 3, State: 36);

    [Theory]
    [InlineData(0)]   // walking
    [InlineData(2)]   // falling, which a rider counts as for the whole ride
    [InlineData(9)]   // swimming
    [InlineData(10)]  // diving
    public void TheWaterProgramIsToldThatSomebodySeatedHasNotComeDownNorChanged(byte state)
    {
        var water = new byte[12];
        BitConverter.TryWriteBytes(water, 31.5f);
        water.AsSpan(4, 4).Fill(0x5A);
        water[8] = 4;
        water[9] = 0b1111;  // landed, right foot forward, a splash waiting, that one for going in
        water[10] = 1;
        RiderSplash.Still(water, state, Water);
        // Not lower than now: the program splashes only for somebody who came down.
        Assert.Equal(float.NegativeInfinity, BitConverter.ToSingle(water));
        Assert.Equal(state, water[8]);  // no change of state to make a splash of
        Assert.Equal(0b0011, water[9]);  // no splash waits; what is not one stays
        Assert.Equal([0x5A, 0x5A, 0x5A, 0x5A], water[4..8]);
        Assert.Equal(1, water[10]);
    }

    [Fact]
    public void WithoutTheGamesTypesNoSplashStageIsMade() => Assert.Null(RiderSplash.Layout.Read(static _ => null));
}
