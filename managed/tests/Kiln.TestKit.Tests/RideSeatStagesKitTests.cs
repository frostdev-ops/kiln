// SPDX-License-Identifier: MIT
// The stage for a rider's blows (RideSeat.GroundBlows, since 0.2.0-dev.33.31) as it is put into the game's program and runs
// around it: the real Kiln.Systems over a declared program that writes and reads what the game's does.
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class RideSeatStagesKitTests
{
    private const ulong Falling = 1UL << 32, Ground = 1, Blow = 1, Skill = 1UL << 9;
    private static readonly RiderBlows.Layout At = new(States: 8, Ground, Keys: 16, Blow: 0b1111, Skill: 0b111UL << 9, Count: 2);
    private static readonly FakeProgramLists Lists = new() { Read = ["PlayerInput"], Write = ["Actor", "PlayerState"] };

    private static EntityId Player(KilnHarness kiln, ulong keys, byte count = 0)
    {
        var who = kiln.Entities.Create();
        kiln.Entities.SetBytes(who, "Actor", [.. new byte[8], .. BitConverter.GetBytes(Falling)]);
        kiln.Entities.SetBytes(who, "PlayerState", [7, 7, count, 7]);
        Holds(kiln, who, keys);
        return who;
    }

    private static void Holds(KilnHarness kiln, EntityId who, ulong keys) =>
        kiln.Entities.SetBytes(who, "PlayerInput", [.. new byte[16], .. BitConverter.GetBytes(keys)]);

    private static ulong States(KilnHarness kiln, EntityId who) => BitConverter.ToUInt64(kiln.Entities.GetBytes(who, "Actor")!, 8);

    private static byte Count(KilnHarness kiln, EntityId who) => kiln.Entities.GetBytes(who, "PlayerState")![2];

    private static SeatStages Stages(Func<EntityId, bool> rides)
    {
        SeatStages? stages = null;
        return stages = new(RiderBlows.Program, WorldKind.Server,
            () => wrap => RiderBlows.Add(wrap, stages!, static () => true, rides, At), "riders do without");
    }

    [Fact]
    public void A_rider_stands_for_the_program_alone_and_their_count_goes_back()
    {
        using var kiln = new KilnHarness();
        kiln.Step(1);
        var (seen, looks) = (new Dictionary<EntityId, (ulong States, byte Count)>(), true);
        kiln.Programs.Add(RiderBlows.Program, Lists, slice =>
        {
            if (!looks) return;  // the harness steps on as it stops
            foreach (var who in slice.Entities) seen[who] = (States(kiln, who), Count(kiln, who));
        });
        var (rider, walker, skilled) = (Player(kiln, Blow, count: 1), Player(kiln, Blow, count: 1), Player(kiln, Skill, count: 1));
        var changes = new List<ComponentWrittenEvent>();
        using var _ = kiln.Run(() => Events.On<ComponentWrittenEvent>(e => changes.Add(e)));
        var stages = Stages(who => who != walker);
        kiln.Run(() => stages.Want());
        kiln.Step(5);

        Assert.Equal((Falling | Ground, 0), seen[rider]);
        Assert.Equal((Falling, 1), seen[walker]);
        Assert.Equal((Falling, 0), seen[skilled]);  // no ground for a weapon's own skill, but another try
        Assert.All([rider, walker, skilled], who => Assert.Equal(Falling, States(kiln, who)));
        Assert.Equal([7, 7, 0, 7], kiln.Entities.GetBytes(rider, "PlayerState"));

        // the count is sent on, once; that somebody stood for a moment is nobody's news
        Assert.Equal([rider, skilled], kiln.Programs.Marks.Select(m => m.Entity).OrderBy(e => e.Value));
        Assert.All(kiln.Programs.Marks, m => Assert.Equal("PlayerState", m.Component));
        Assert.DoesNotContain(changes, c => c.Component == "Actor");

        Holds(kiln, rider, 0);
        kiln.Step(1);
        looks = false;
        Assert.Equal((Falling, 0), seen[rider]);
    }

    [Fact]
    public void A_program_that_comes_later_gets_its_stage_and_nothing_is_said()
    {
        using var kiln = new KilnHarness();
        kiln.Step(1);
        var stages = Stages(static _ => true);
        kiln.Run(() => stages.Want());
        kiln.Step(2);  // no such program yet
        var (stood, looks) = (false, true);
        EntityId rider = default;
        kiln.Programs.Add(RiderBlows.Program, Lists, _ => stood |= looks && (States(kiln, rider) & Ground) != 0);
        rider = Player(kiln, Blow);
        kiln.Run(() => stages.Want());
        kiln.Step(5);
        looks = false;
        Assert.True(stood);
        Assert.DoesNotContain(kiln.Logs, l => l.Text.Contains("kiln rides"));
    }

    [Fact]
    public void A_stage_that_meets_nobody_seated_says_so_once()
    {
        var (was, now) = (SeatedRiders.Now, 1_000L);
        SeatedRiders.Now = () => now;
        try
        {
            using var kiln = new KilnHarness();
            kiln.Step(1);
            kiln.Programs.Add(RiderBlows.Program, Lists);
            Player(kiln, Blow);
            var (met, others, none) = (Stages(static _ => true), Stages(static _ => false), Stages(static _ => false));
            for (var i = 0; i < 12; i++)
            {
                kiln.Run(() => met.Want());
                kiln.Run(() => others.Want(meets: false));  // somebody who may be too far away
                kiln.Run(() => none.Want());
                kiln.Step(3);
                now += 2_000;
            }
            Assert.Contains("has met nobody seated", Assert.Single(kiln.Logs, l => l.Text.Contains("kiln rides")).Text);
        }
        finally
        {
            SeatedRiders.Now = was;
        }
    }

    [Fact]
    public void One_half_that_is_switched_off_stops_both_and_leaves_nobody_standing()
    {
        using var kiln = new KilnHarness();
        kiln.Step(1);
        kiln.Programs.Add(RiderBlows.Program, Lists);
        var rider = Player(kiln, Blow);
        long clock = 0;
        KitFakes.State<SystemsState>(kiln).Timestamp = () => clock;
        var stages = Stages(_ => { clock += System.Diagnostics.Stopwatch.Frequency / 500; return true; });  // over its budget each time
        kiln.Run(() => stages.Want());
        kiln.Step(20);
        Assert.True(stages.Off);
        Assert.Equal(Falling, States(kiln, rider));
        Assert.Contains("budget", Assert.Single(kiln.Logs, l => l.Text.Contains("kiln rides")).Text);
    }
}
