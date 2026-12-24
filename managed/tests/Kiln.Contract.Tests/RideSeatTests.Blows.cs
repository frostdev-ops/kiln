// SPDX-License-Identifier: MIT
// A seat that has its rider strike as on the ground (RideSeat.GroundBlows, since 0.2.0-dev.33.31): what is told of it, and
// what is done to the game's data for the one program that picks a blow.
using Xunit;

namespace Kiln.ContractTests;

public sealed partial class RideSeatTests
{
    // What somebody is in and the keys they hold, one bit each: standing on the ground; a blow with its tap, hold and release;
    // a weapon's own skill with its tap and hold.
    private static readonly RiderBlows.Layout Blows = new(States: 8, Ground: 1, Keys: 16, Blow: 0b1111, Skill: 0b111UL << 9, Count: 0);
    private const ulong Falling = 1UL << 32;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheSeatsOptionIsToldToThoseNearAndReadBack(bool ground)
    {
        List<RiderSeated> told = [];
        var seats = new RideSeatCoordinator(seated: told.Add);
        var ride = seats.Board(new Binding { GroundBlows = ground });
        Assert.Equal(ground, ride.GroundBlows);
        Step(seats);
        Assert.Equal(new RiderSeated(Sitter, Mount, ground ? RiderSeated.GroundBlows : (byte)0), Assert.Single(told));
        Assert.Equal(ground, seats.Inspect(ride.Id, 5).GroundBlows);
        seats.End(ride.Id, 5);
        for (var i = 0; i < 10; i++) Step(seats);
        Assert.Equal(new RiderSeated(Sitter, Mount, RiderSeated.Over), told[^1]);
    }

    [Theory]
    [InlineData(1UL << 0, true)]             // the key of a blow
    [InlineData(1UL << 1, true)]             // tapped
    [InlineData(1UL << 2, true)]             // held
    [InlineData(1UL << 3, true)]             // let go
    [InlineData(0UL, false)]
    [InlineData(1UL << 30, false)]           // another key
    [InlineData(1UL << 9 | 1UL, false)]      // a weapon's own skill too
    [InlineData(1UL << 11 | 1UL, false)]
    public void TheRiderStandsForTheOneProgramWhileAKeyOfABlowIsDown(ulong keys, bool stands)
    {
        var stance = new RiderBlows.Stance();
        var (actor, input) = Data(Falling, keys);
        Assert.False(stance.Owes(Sitter));  // the stage after the program has run once
        stance.Before(Sitter, sits: true, ref actor[0], in input[0], Blows);
        Assert.Equal(stands, stance.Holds);
        Assert.Equal(stands ? Falling | 1 : Falling, BitConverter.ToUInt64(actor, 8));
        var owes = stance.Owes(Sitter);
        Assert.Equal(stands, owes);
        if (owes) RiderBlows.Stance.TakeOff(ref actor[0], Blows);
        Assert.Equal(Falling, BitConverter.ToUInt64(actor, 8));
        Assert.False(stance.Holds);
    }

    [Fact]
    public void SomebodyWhoStandsAlreadyKeepsStanding()
    {
        var stance = new RiderBlows.Stance();
        var (actor, input) = Data(Falling | 1, 1);
        stance.Owes(Sitter);
        stance.Before(Sitter, sits: true, ref actor[0], in input[0], Blows);
        Assert.False(stance.Owes(Sitter));
        Assert.Equal(Falling | 1, BitConverter.ToUInt64(actor, 8));
    }

    [Fact]
    public void NobodyIsPutThereWhereNothingTakesThemOffAgain()
    {
        var stance = new RiderBlows.Stance();
        var (actor, input) = Data(Falling, 1);
        stance.Before(Sitter, sits: true, ref actor[0], in input[0], Blows);  // the stage after the program hasn't run
        Assert.Equal(Falling, BitConverter.ToUInt64(actor, 8));

        stance.Owes(Sitter);
        stance.Before(Sitter, sits: true, ref actor[0], in input[0], Blows);
        Assert.Equal(Falling | 1, BitConverter.ToUInt64(actor, 8));
        stance.Before(Sitter, sits: true, ref actor[0], in input[0], Blows);  // and then it stops running
        Assert.Equal(Falling, BitConverter.ToUInt64(actor, 8));  // taken off here, and not put again
        Assert.False(stance.Holds);
        var (other, _) = Data(Falling, 1);
        stance.Before(new(17), sits: true, ref other[0], in input[0], Blows);
        Assert.Equal(Falling, BitConverter.ToUInt64(other, 8));

        stance.Owes(Sitter);  // it runs again
        stance.Before(Sitter, sits: true, ref actor[0], in input[0], Blows);
        Assert.Equal(Falling | 1, BitConverter.ToUInt64(actor, 8));
    }

    [Fact]
    public void WhoGotOffIsStillTakenOffWhereTheStageAfterTheProgramStopped()
    {
        var stance = new RiderBlows.Stance();
        var (actor, input) = Data(Falling, 1);
        stance.Owes(Sitter);
        stance.Before(Sitter, sits: true, ref actor[0], in input[0], Blows);
        stance.Before(Sitter, sits: false, ref actor[0], in input[0], Blows);
        Assert.Equal(Falling, BitConverter.ToUInt64(actor, 8));
        Assert.False(stance.Holds);
    }

    [Fact]
    public void TheServerDoesItOnlyForAGameThatDoesItToo()
    {
        var (plays, was, now, newer) = (RiderBlows.Plays, SeatedRiders.Now, 1_000L, true);
        SeatedRiders.Now = () => now;
        RiderBlows.Plays = _ => newer;
        try
        {
            var strikes = new RiderSeated(Sitter, Mount, RiderSeated.GroundBlows);
            RiderBlows.Serve(strikes);
            Assert.True(RiderBlows.Serves(Sitter));
            Assert.False(RiderBlows.Serves(new(17)));
            now += 5_000;  // told of no more
            Assert.False(RiderBlows.Serves(Sitter));

            RiderBlows.Serve(strikes with { Flags = RiderSeated.GroundBlows | 1 << 6 });  // with a bit of a later Kiln
            Assert.True(RiderBlows.Serves(Sitter));
            RiderBlows.Serve(strikes with { Flags = RiderSeated.GroundBlows | RiderSeated.Over });
            Assert.False(RiderBlows.Serves(Sitter));

            RiderBlows.Serve(strikes);
            RiderBlows.Serve(strikes with { Flags = RiderSeated.Over });
            Assert.False(RiderBlows.Serves(Sitter));
            RiderBlows.Serve(strikes);
            RiderBlows.Serve(strikes with { Flags = 0 });  // a seat without the option
            Assert.False(RiderBlows.Serves(Sitter));

            newer = false;
            RiderBlows.Serve(strikes);
            Assert.False(RiderBlows.Serves(Sitter));
        }
        finally
        {
            RiderBlows.Serve(new(Sitter, Mount, RiderSeated.Over));
            (RiderBlows.Plays, SeatedRiders.Now) = (plays, was);
        }
    }

    [Fact]
    public void OnlyAGameThatSaysSoWorksOutItsBlowsLikeThat()
    {
        NetPeer Game(params (string, string)[] says) => new(5) { Properties = says.ToDictionary(p => p.Item1, p => p.Item2) };
        Assert.True(RiderBlows.Does(Game((RiderBlows.Property, "1"))));
        Assert.False(RiderBlows.Does(Game((RiderBlows.Property, ""))));  // a Kiln that knows it, on a game where it can't
        Assert.False(RiderBlows.Does(Game()));                            // an older Kiln, or none
        Assert.True(RiderBlows.Does(null));                               // a lab's bot: nobody's game
    }

    [Fact]
    public void WithoutTheGamesTypesNoBlowStageIsMade() => Assert.Null(RiderBlows.Layout.Read(static _ => null));

    private static (byte[] Actor, byte[] Input) Data(ulong states, ulong keys)
    {
        var (actor, input) = (new byte[24], new byte[32]);
        BitConverter.TryWriteBytes(actor.AsSpan(8), states);
        BitConverter.TryWriteBytes(input.AsSpan(16), keys);
        return (actor, input);
    }
}
