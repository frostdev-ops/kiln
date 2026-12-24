// SPDX-License-Identifier: MIT
// How a stage a seat needs gets into the game's program (since 0.2.0-dev.33.31), and what kiln.log says where it can't. The
// stages themselves run in Kiln.TestKit.Tests (RideSeatStagesKitTests).
using Kiln.Contract.Tests;
using Xunit;

namespace Kiln.ContractTests;

public sealed class SeatStagesTests : ContractTest
{
    private readonly Func<long> _was = SeatedRiders.Now;
    private long _now = 1_000;

    public SeatStagesTests() => SeatedRiders.Now = () => _now;

    public override void Dispose()
    {
        SeatedRiders.Now = _was;
        base.Dispose();
    }

    private string[] Said => [.. Backend.Lines.Where(l => l.Contains("kiln rides"))];

    // Somebody sits: told of now, and again every two seconds.
    private void Sits(SeatStages stages, int seconds, bool meets = true)
    {
        for (var i = 0; i < seconds; i += 2)
        {
            stages.Want(meets);
            Step(3);
            _now += 2_000;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]  // somebody else's ride, on this screen
    public void WhatIsNotThereYetIsAskedForAgainAndSaidOnce(bool meets)
    {
        var asked = 0;
        var stages = new SeatStages("some_program", WorldKind.Server, () => { asked++; return null; }, "riders do without");
        Sits(stages, 10, meets);
        Assert.Equal(5, asked);
        Assert.Empty(Said);
        Sits(stages, 20, meets);
        Assert.Equal(15, asked);
        Assert.Contains("riders do without: some_program (Server): the game's data", Assert.Single(Said));
        Assert.False(stages.Off);
    }

    [Fact]
    public void ManyShortRidesAreNoReasonToSayAnything()
    {
        var stages = new SeatStages("some_program", WorldKind.Server, () => null, "riders do without");
        for (var i = 0; i < 10; i++)
        {
            Sits(stages, 6);
            _now += 60_000;
        }
        Assert.Empty(Said);
    }

    [Fact]
    public void ACapabilityThatIsOffIsAskedAgainTooAndNamed()
    {
        var asked = 0;
        var stages = new SeatStages("some_program", WorldKind.Prediction, () => { asked++; return _ => { }; }, "riders do without");
        Sits(stages, 14);
        Assert.Equal(7, asked);
        Assert.Contains(Systems.PredictionCapability, Assert.Single(Said));
    }
}
