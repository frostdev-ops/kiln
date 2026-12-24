// SPDX-License-Identifier: MIT
// The rider's own size after a ride (since 0.2.0-dev.33.31): a seat on a scaled body hands its size to the rider, and Kiln
// writes theirs back once nothing carries them any more.
using System.Numerics;
using Xunit;

namespace Kiln.ContractTests;

public sealed partial class RideSeatTests
{
    private static readonly Vector3 Own = new(1.2f), Mounts = new(2f);

    /// <summary>One rider whose size can be read and written, with the seats that owe it back.</summary>
    private sealed class Sized
    {
        public Vector3? Now = Own;
        public readonly List<Vector3> Written = [];
        public readonly List<string> Said = [];
        public readonly Queue<TaskCompletionSource<string?>> Answers = new();
        public readonly RiderSizes Sizes;
        public readonly RideSeatCoordinator Seats;

        public Sized()
        {
            Sizes = new(_ => Now, (_, size) =>
            {
                Written.Add(size);
                var answer = new TaskCompletionSource<string?>();
                Answers.Enqueue(answer);
                return answer.Task;
            }, Said.Add);
            Seats = new(sizes: Sizes);
        }

        public void Tick()
        {
            Step(Seats);
            Sizes.Step();
        }

        /// <summary>The write lands and is answered.</summary>
        public void Lands()
        {
            Now = Written[^1];
            Answers.Dequeue().SetResult(null);
        }

        /// <summary>Boards and sits: from here on the carry holds the mount's size on the rider.</summary>
        public (RideSessionId Id, Binding Binding) Sits(Binding? binding = null)
        {
            binding ??= new Binding { RiderSize = Now };
            var ride = Seats.Board(binding);
            Tick();
            binding.Attachment!.Status = AttachmentStatus.Active;
            Tick();
            Assert.Equal(RideStatus.Active, Seats.Inspect(ride.Id, 5).Status);
            Now = Mounts;
            return (ride.Id, binding);
        }

        /// <summary>The attachment is verified removed.</summary>
        public void LetsGo(Binding binding)
        {
            binding.Attachment!.Status = AttachmentStatus.Ended;
            Tick();
        }
    }

    [Theory]
    [InlineData("get off")]
    [InlineData("operator")]
    [InlineData("mod unloads")]
    [InlineData("died")]
    [InlineData("body gone")]
    public void TheRidersOwnSizeComesBackAfterEveryWayOff(string way)
    {
        var rider = new Sized();
        var (id, binding) = rider.Sits();
        switch (way)
        {
            case "get off": rider.Seats.End(id, 5); break;
            case "operator": rider.Seats.End(id, 0, forced: true); break;
            case "mod unloads": rider.Seats.EndOwner(5, error => throw error); break;
            default:
                binding.Reason = way == "died" ? RideReason.Stale : RideReason.AuthorityLost;
                rider.Tick();
                break;
        }
        rider.Tick();
        Assert.Empty(rider.Written);  // the carry is still on: a write now would be undone

        rider.LetsGo(binding);
        Assert.Equal([Own], rider.Written);
        rider.Lands();
        rider.Tick();
        rider.Tick();
        Assert.Equal([Own], rider.Written);
        Assert.True(rider.Sizes.Idle);
        Assert.Empty(rider.Said);
    }

    [Fact]
    public void ASizeThatIsBackAsItWasIsNotWritten()
    {
        var rider = new Sized();
        var (id, binding) = rider.Sits();
        rider.Now = Own;  // an unscaled mount: the carry left them as they are
        rider.Seats.End(id, 5);
        rider.LetsGo(binding);
        Assert.Empty(rider.Written);
        Assert.True(rider.Sizes.Idle);
    }

    [Fact]
    public void AWriteThatDidNotHoldIsMadeAgainAndGivenUpWithALine()
    {
        var rider = new Sized();
        var (id, binding) = rider.Sits();
        rider.Seats.End(id, 5);
        rider.LetsGo(binding);
        rider.Tick();
        Assert.Single(rider.Written);  // none while one is unanswered
        rider.Answers.Dequeue().SetResult("not now");
        rider.Tick();
        Assert.Equal(2, rider.Written.Count);
        for (var i = 0; i < 20 && rider.Answers.Count > 0; i++)
        {
            rider.Answers.Dequeue().SetResult("not now");
            rider.Tick();
        }
        Assert.Equal(8, rider.Written.Count);
        Assert.True(rider.Sizes.Idle);
        Assert.Contains("not now", Assert.Single(rider.Said));
    }

    [Fact]
    public void ASizeSomebodyElseSetAfterTheRideStays()
    {
        var rider = new Sized();
        var (id, binding) = rider.Sits();
        rider.Seats.End(id, 5);
        rider.LetsGo(binding);
        rider.Now = new Vector3(0.5f);
        rider.Answers.Dequeue().SetResult(null);
        rider.Tick();
        Assert.Single(rider.Written);
        Assert.True(rider.Sizes.Idle);
    }

    [Fact]
    public void ASizeAModSetsDuringTheRideIsTheOneTheyGet()
    {
        var rider = new Sized();
        var (id, binding) = rider.Sits();
        rider.Seats.Resized(new EntityId(16), new Vector3(0.7f));
        rider.Seats.Resized(new EntityId(17), new Vector3(3f));  // somebody else's
        rider.Seats.End(id, 5);
        rider.LetsGo(binding);
        Assert.Equal([new Vector3(0.7f)], rider.Written);
    }

    [Fact]
    public void GettingOnAgainBeforeTheSizeCameBackKeepsTheFirstSize()
    {
        var rider = new Sized();
        var (first, one) = rider.Sits();
        rider.Seats.End(first, 5);
        one.Attachment!.Status = AttachmentStatus.Ended;
        Step(rider.Seats);  // over, and the size not written yet

        var (second, two) = rider.Sits(new Binding(body: 9000) { RiderSize = Mounts });
        for (var i = 0; i < 5; i++) rider.Tick();
        Assert.Empty(rider.Written);
        rider.Seats.End(second, 5);
        rider.LetsGo(two);
        Assert.Equal([Own], rider.Written);
    }

    [Fact]
    public void ARideThatNeverHeldTheRiderWritesNothing()
    {
        var rider = new Sized();
        var binding = new Binding { RiderSize = Own, AttachmentFailure = RideReason.AttachmentRefused };
        rider.Seats.Board(binding);
        rider.Tick();
        rider.Now = new Vector3(0.5f);  // theirs to change
        rider.Tick();
        Assert.Empty(rider.Written);
        Assert.True(rider.Sizes.Idle);
    }

    [Fact]
    public void SomebodyElseInTheirPlaceGetsNoSize()
    {
        var rider = new Sized();
        var (id, binding) = rider.Sits();
        rider.Seats.End(id, 5);
        binding.RiderStays = false;  // the slot holds another player
        rider.LetsGo(binding);
        Assert.Empty(rider.Written);
        Assert.True(rider.Sizes.Idle);
        Assert.Empty(rider.Said);
    }

    [Fact]
    public void ARiderWhoLeftIsForgottenWithoutALine()
    {
        var rider = new Sized();
        var (id, binding) = rider.Sits();
        rider.Seats.End(id, 5);
        rider.Now = null;
        binding.RiderStays = null;
        rider.LetsGo(binding);
        for (var i = 0; i < 400; i++) rider.Tick();
        Assert.Empty(rider.Written);
        Assert.True(rider.Sizes.Idle);
        Assert.Empty(rider.Said);
    }
}
