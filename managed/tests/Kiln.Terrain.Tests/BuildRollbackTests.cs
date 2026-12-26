// SPDX-License-Identifier: MIT
// BuildTransaction.Rollback (1.0): takes back what the open group wrote, with no history kept, leaves what others changed
// since, works after a write that failed partway, and keeps the rest when it stops.
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

[Collection(nameof(BuildGuardTests))]
public sealed class BuildRollbackTests
{
    private const uint Actor = 91300;
    private const string Owner = "player:91300";
    private static readonly CellBox Box = new(64, 104, 64, 4, 1, 1);   // air above the fake's ground
    private static BuildOptions Mine => new() { Actor = new EntityId(Actor) };

    private static KilnHarness Start()
    {
        FakeBuildTable.Use();
        var kiln = new KilnHarness();
        kiln.Step(2);
        FakeBuildTable.Reset();
        kiln.Run(() =>
        {
            Build.ConfigureHistory(new BuildHistoryDepth { Entries = 0 }, Owner);   // drops what another test left
            Build.ConfigureHistory(new BuildHistoryDepth(), Owner);
        });
        return kiln;
    }

    // The rollback goes at the job pace: step until it has answered.
    private static async Task<UndoResult> Done(KilnHarness kiln, Task<UndoResult?> rollback)
    {
        for (var i = 0; i < 40 && !rollback.IsCompleted; i++) kiln.Step(1);
        Assert.True(rollback.IsCompleted, "the rollback did not finish");
        var result = await rollback;
        Assert.NotNull(result);
        return result;
    }

    private static Voxel[] Row(params int[] materials) => Array.ConvertAll(materials, m => m == 0 ? Voxel.Air : Voxel.Of((byte)m));
    private static Voxel[] World() => Enumerable.Range(0, 4).Select(i => FakeBuildTable.Get(new CellPos(64 + i, 104, 64))).ToArray();

    [Fact]
    public async Task It_takes_back_the_group_with_no_history_kept_and_closes_it()
    {
        using var kiln = Start();
        var group = kiln.Run(() =>
        {
            Build.ConfigureHistory(new BuildHistoryDepth { Entries = 0 }, Owner);
            var t = Build.BeginTransaction(Mine);
            Build.Write(Box, Row(7, 7, 0, 0), t.Options);
            Build.Write(Box, Row(7, 8, 8, 0), t.Options);
            return t;
        });
        var result = await Done(kiln, kiln.Run(() => group.Rollback()));
        Assert.True(result.Complete, result.Reason);
        Assert.Equal((0L, 3L, 0L), (result.Id, result.CellsRestored, result.CellsKept));
        Assert.Equal(Row(0, 0, 0, 0), World());
        kiln.Run(() =>
        {
            Assert.Equal(0, group.Commit());   // closed: nothing left to commit
            Assert.Throws<InvalidOperationException>(() => Build.Write(Box, Row(1, 1, 1, 1), group.Options));
            group.Dispose();
            Assert.Empty(Build.History(Owner));
        });
    }

    [Fact]
    public async Task A_cell_someone_else_changed_since_is_left_alone_and_said()
    {
        using var kiln = Start();
        var result = await Done(kiln, kiln.Run(() =>
        {
            var t = Build.BeginTransaction(Mine);
            Build.Write(Box, Row(7, 7, 0, 0), t.Options);
            Build.Write(Box, Row(9, 7, 0, 0), new BuildOptions { Journal = false });   // someone else's cell 0
            return t.Rollback();
        }));
        Assert.False(result.Complete);
        Assert.Equal((1L, 1L), (result.CellsRestored, result.CellsKept));
        Assert.Contains("changed since", result.Reason);
        Assert.Equal(Row(9, 0, 0, 0), World());
    }

    [Fact]
    public async Task It_takes_back_what_a_failed_write_had_done()
    {
        using var kiln = Start();
        var result = await Done(kiln, kiln.Run(() =>
        {
            var t = Build.BeginTransaction(Mine);
            Build.Write(Box, Row(7, 0, 0, 0), t.Options);
            FakeBuildTable.FailAfterFirstCell = true;
            Assert.Throws<BuildException>(() => Build.Write(Box, Row(7, 8, 8, 8), t.Options));
            Assert.Equal(Row(7, 8, 0, 0), World());
            return t.Rollback();
        }));
        Assert.True(result.Complete, result.Reason);
        Assert.Equal(Row(0, 0, 0, 0), World());
    }

    [Fact]
    public async Task A_canceled_rollback_keeps_the_group_and_commit_keeps_the_rest()
    {
        using var kiln = Start();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var (result, id) = await kiln.Run(async () =>
        {
            var t = Build.BeginTransaction(Mine);
            Build.Write(Box, Row(7, 7, 0, 0), t.Options);
            var r = await t.Rollback(new BuildHistoryOptions { CancellationToken = canceled.Token });
            Build.Write(Box, Row(7, 7, 8, 0), t.Options);   // nothing was taken back: the group still takes parts
            return (r, t.Commit());
        });
        Assert.NotNull(result);
        Assert.Equal((false, BuildRefusal.Canceled, 0L), (result.Complete, result.Refusal, result.CellsRestored));
        Assert.NotEqual(0, id);
        Assert.Equal(Row(7, 7, 8, 0), World());
    }

    [Fact]
    public async Task A_dispose_while_it_runs_waits_for_it_and_an_empty_group_answers_complete()
    {
        using var kiln = Start();
        BuildTransaction? group = null;
        var rolled = kiln.Run(() =>
        {
            group = Build.BeginTransaction(Mine);
            Build.Write(Box, Row(7, 7, 7, 7), group.Options);
            var r = group.Rollback(new BuildHistoryOptions { CellsPerTick = 1 });
            Assert.Throws<InvalidOperationException>(() => group.Commit());
            Action again = () => group.Rollback();   // refused at once, not in its task
            Assert.Throws<InvalidOperationException>(again);
            group.Dispose();
            return r;
        });
        var result = await Done(kiln, rolled);
        Assert.True(result.Complete, result.Reason);
        Assert.Equal(Row(0, 0, 0, 0), World());
        kiln.Run(() => Assert.Empty(Build.History(Owner)));

        var empty = await Done(kiln, kiln.Run(() => Build.BeginTransaction(Mine).Rollback()));
        Assert.Equal((true, 0L), (empty.Complete, empty.CellsRestored));
    }

    // A game client can host one world after another in one process: a group left open from the first writes nothing into
    // the second.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_group_of_a_world_that_has_ended_is_closed_and_writes_nothing(bool rollback)
    {
        using var kiln = Start();
        var group = kiln.Run(() =>
        {
            var t = Build.BeginTransaction(Mine);
            Build.Write(Box, Row(7, 7, 0, 0), t.Options);
            Lifecycle.Phase = ServerPhase.Booting;
            Lifecycle.Phase = ServerPhase.Running;
            Assert.Throws<InvalidOperationException>(() => Build.Write(Box, Row(1, 1, 1, 1), t.Options));
            return t;
        });
        if (rollback)
        {
            var result = await Done(kiln, kiln.Run(() => group.Rollback()));
            Assert.Equal((false, 0L), (result.Complete, result.CellsRestored));
            Assert.Contains("world", result.Reason);
        }
        else kiln.Run(() => Assert.Equal(0, group.Commit()));
        Assert.Equal(Row(7, 7, 0, 0), World());
        kiln.Run(() => Assert.Empty(Build.History(Owner)));
    }

    // Canceled at the first step, after every check before it: nothing was written, so the group still takes parts.
    [Fact]
    public async Task A_rollback_that_stops_before_it_writes_leaves_the_group_open_for_more()
    {
        using var kiln = Start();
        using var cancel = new CancellationTokenSource();
        var (result, id) = await kiln.Run(async () =>
        {
            var t = Build.BeginTransaction(Mine);
            Build.Write(Box, Row(7, 7, 0, 0), t.Options);
            FakeBuildTable.WaterBases = [new(new(777), new(33, 52, 32), new(20, 20, 20), false)];
            var r = await t.Rollback(new BuildHistoryOptions
            {
                CancellationToken = cancel.Token,
                BasePermission = _ => { cancel.Cancel(); return true; },
            });
            FakeBuildTable.WaterBases = [];
            Build.Write(Box, Row(7, 7, 8, 0), t.Options);
            return (r, t.Commit());
        });
        Assert.NotNull(result);
        Assert.Equal((false, 0L), (result.Complete, result.CellsRestored));
        Assert.NotEqual(0, id);
    }

    // A paste that clears props: the engine destroys the prop and answers an error, so the paste throws with its cells
    // written. All of it is the group's.
    [Fact]
    public async Task It_takes_back_a_paste_that_failed_between_its_props()
    {
        using var kiln = Start();
        var items = new FakeJournalItems();
        JournalItems.IO = items;
        var chest = Guid.NewGuid();
        items.ContainerTemplates.Add(chest);
        var wood = new ItemId(0x1001);
        var lo = kiln.Run(() => Build.CornerOf(Box.Min));
        var at = new WorldPosition(lo.X + 0.3, lo.Y + 0.3, lo.Z + 0.3);
        var prop = kiln.Run(() => Build.PlaceProp(chest, at, itemId: 0x7001, options: new BuildOptions { Journal = false }));
        items.Of(prop);
        items.Put(prop, 0, wood, 5);
        var schematic = new Schematic(4, 1, 1, Row(7, 7, 7, 7));
        var heard = new List<BuildEditEvent>();
        var group = kiln.Run(() => Build.BeginTransaction(Mine));
        using (kiln.Run(() => Events.On<BuildEditEvent>(heard.Add)))
        {
            FakeBuildTable.FailRemoveAfter = 0;
            await Assert.ThrowsAsync<BuildException>(() => kiln.Run(() => schematic.PasteAt(Box.Min,
                new PasteOptions { ClearProps = true, Actor = new EntityId(Actor), Transaction = group })));
        }
        Assert.Equal(Row(7, 7, 7, 7), World());
        Assert.Null(kiln.Run(() => Build.Prop(prop)));
        var told = Assert.Single(heard);
        Assert.Equal((Box, true), (told.ChangedCells, told.ChangedCellsExact));
        Assert.Equal(prop, Assert.Single(told.PropsRemoved));

        var rollback = kiln.Run(() => group.Rollback());
        kiln.StepUntil(() => rollback.IsCompleted, 40);
        var result = (await rollback)!;
        Assert.True(result.Complete, result.Reason);
        Assert.Equal(1, result.PropsRestored);
        Assert.Equal(Row(0, 0, 0, 0), World());
        Assert.Equal(5, items.Of(FakeBuildTable.LastPlaced).Slots[0].Count);
    }
}
