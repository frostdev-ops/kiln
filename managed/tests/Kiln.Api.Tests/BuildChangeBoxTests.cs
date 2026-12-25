// SPDX-License-Identifier: MIT
// BuildEvent.ChangedBox (1.0): empty for what changes no cell, kiln.gameplay's box where it works one out, the shape's
// placement box for a block placement, and null with a reason when it cannot be known.
using Xunit;

namespace Kiln.Api.Tests;

public sealed class BuildChangeBoxTests : IDisposable
{
    private readonly Func<uint, (double? Reach, string Reason)> _reach = BuildBoxes.ShapeReach;
    private static readonly WorldPosition At = new(10, 5, 20);

    public void Dispose() => BuildBoxes.ShapeReach = _reach;

    private static BuildEvent Event(BuildKind kind, BuildOutcome outcome = BuildOutcome.Done, BuildChangeBox? box = null) =>
        new() { Kind = kind, Outcome = outcome, Position = At, ItemId = 7, NativeBox = box };

    [Fact]
    public void A_prop_and_a_refusal_change_no_cell()
    {
        BuildBoxes.ShapeReach = _ => throw new InvalidOperationException("nothing asks for a shape here");
        foreach (var e in new[]
        {
            Event(BuildKind.PlaceProp), Event(BuildKind.PickUpProp), Event(BuildKind.PlaceBlock, BuildOutcome.DeniedByZone),
            Event(BuildKind.Terraform, BuildOutcome.DeniedByObject),
        })
        {
            Assert.Equal(new BuildChangeBox(At, At, true), e.ChangedBox);
            Assert.True(e.ChangedBox!.Value.IsEmpty);
            Assert.Equal("", e.ChangedBoxReason);
        }
    }

    [Fact]
    public void A_dismantle_and_a_dig_carry_the_box_kiln_gameplay_worked_out_or_say_why_not()
    {
        var box = new BuildChangeBox(new(9, 4, 19), new(11, 6, 21), false);
        Assert.Equal(box, Event(BuildKind.Dismantle, box: box).ChangedBox);
        Assert.False(box.IsEmpty);
        foreach (var kind in new[] { BuildKind.Dismantle, BuildKind.Terraform })
        {
            var e = Event(kind);
            Assert.Null(e.ChangedBox);
            Assert.NotEqual("", e.ChangedBoxReason);
        }
    }

    [Fact]
    public void A_block_placement_reaches_as_far_as_its_shape_and_a_failure_is_asked_again()
    {
        var ready = false;
        BuildBoxes.ShapeReach = item => ready && item == 7 ? (3.0, "") : (null, "not there yet");
        var e = Event(BuildKind.PlaceBlock, BuildOutcome.RefusedByGame);
        Assert.Null(e.ChangedBox);
        Assert.Equal("not there yet", e.ChangedBoxReason);
        ready = true;
        Assert.Equal(new BuildChangeBox(new(6, 1, 16), new(14, 9, 24), false), e.ChangedBox);
        Assert.Equal("", e.ChangedBoxReason);
    }
}
