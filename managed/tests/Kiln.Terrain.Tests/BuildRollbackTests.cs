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
            Assert.Throws<InvalidOperationException>(() => { group.Rollback(); });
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
}
