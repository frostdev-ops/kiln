// SPDX-License-Identifier: MIT
// The cells an edit changed, on BuildEditEvent (1.0): the smallest box when the history holds what each cell was, the
// edit's own box when it does not, and empty when nothing changed.
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

[Collection(nameof(BuildGuardTests))]
public sealed class BuildChangedCellsTests
{
    private static readonly CellBox Box = new(64, 104, 64, 4, 1, 1);   // air above the fake's ground

    private static KilnHarness Start()
    {
        FakeBuildTable.Use();
        var kiln = new KilnHarness();
        kiln.Step(2);
        FakeBuildTable.Reset();
        return kiln;
    }

    private static Voxel[] Row(params int[] materials) => Array.ConvertAll(materials, m => m == 0 ? Voxel.Air : Voxel.Of((byte)m));

    [Fact]
    public void A_write_reports_the_smallest_box_of_the_cells_that_differ_also_inside_a_transaction()
    {
        using var kiln = Start();
        var heard = new List<BuildEditEvent>();
        kiln.Run(() =>
        {
            using var on = Events.On<BuildEditEvent>(heard.Add);
            Build.Write(Box, Row(0, 7, 7, 0));
            Build.Write(Box, Row(0, 7, 7, 0));                      // the same again: nothing changes
            using var t = Build.BeginTransaction();
            Build.Write(Box, Row(0, 9, 7, 0), new BuildOptions { Transaction = t });
            // the second write of one cell of the group: its box is its own, whatever the group held before
            Build.Write(Box, Row(0, 9, 7, 9), new BuildOptions { Transaction = t });
        });
        Assert.Equal(new CellBox(65, 104, 64, 2, 1, 1), heard[0].ChangedCells);
        Assert.True(heard[0].ChangedCellsExact);
        Assert.True(heard[1].ChangedCells.IsEmpty);
        Assert.True(heard[1].ChangedCellsExact);
        Assert.Equal(new CellBox(65, 104, 64, 1, 1, 1), heard[2].ChangedCells);
        Assert.Equal(new CellBox(67, 104, 64, 1, 1, 1), heard[3].ChangedCells);
    }

    [Fact]
    public void Without_history_the_whole_box_stands_and_a_dry_run_changes_nothing()
    {
        using var kiln = Start();
        var heard = new List<BuildEditEvent>();
        kiln.Run(() =>
        {
            using var on = Events.On<BuildEditEvent>(heard.Add);
            Build.Write(Box, Row(0, 7, 0, 0), new BuildOptions { Journal = false });
            Build.Write(Box, Row(8, 8, 8, 8), new BuildOptions { Flags = BuildFlags.DryRun });
        });
        Assert.Equal((Box, false), (heard[0].ChangedCells, heard[0].ChangedCellsExact));
        Assert.True(heard[1].ChangedCells.IsEmpty);
    }

    [Fact]
    public async Task An_undo_reports_the_cells_it_put_back()
    {
        using var kiln = Start();
        var heard = new List<BuildEditEvent>();
        using var on = kiln.Run(() => Events.On<BuildEditEvent>(heard.Add));
        kiln.Run(() => { Build.Write(Box, Row(0, 0, 7, 7), new BuildOptions { Actor = new EntityId(91200) }); });
        var result = await kiln.Run(() => Build.Undo("player:91200"));
        Assert.True(result is { Complete: true }, result?.Reason);
        var run = Assert.Single(heard, e => e.Kind == BuildEditKind.Undo);
        Assert.Equal((new CellBox(66, 104, 64, 2, 1, 1), true), (run.ChangedCells, run.ChangedCellsExact));
    }
}
