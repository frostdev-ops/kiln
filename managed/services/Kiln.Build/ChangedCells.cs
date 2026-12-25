// SPDX-License-Identifier: MIT
// The box of cells a change touched (1.0): on BuildEditEvent for Kiln's own edits, and in cells for a BuildEvent of the
// game's building.
namespace Kiln;

internal static class BuildCells
{
    // For an edit that just ran: the box and whether it is the smallest one; null when no cell changed. Exact when the write
    // read back as asked and the history entry holds what each cell was.
    internal static (CellBox Box, bool Exact)? Changed(CellBox box, BuildResult? r, JournalEntry? entry)
    {
        if (r is null || r.Refusal != BuildRefusal.None) return null;   // props, or nothing was written (refused, dry run)
        if (!r.Verified) return (box, false);                   // not read back, or a write that stopped partway
        CellBox? around = null;
        if (entry is not null)
            foreach (var (cells, before, after) in entry.Cells)
                if (HistoryPart.Round(cells, cells, i => before[i] != after[i]) is { } c)
                    around = around is { } a ? BoxSet.Join(a, c) : c;
        if (around is { } exact) return (exact, true);
        return r.Changed ? (box, false) : null;                 // changed, with no history to say where
    }
}

/// <summary>The cells of a building action of the game.</summary>
public static class BuildEventCells
{
    /// <summary><see cref="BuildEvent.ChangedBox"/> in cells: the box a mod that counts or watches blocks has to look at.
    /// Empty (<see cref="CellBox.IsEmpty"/>) for a prop or a refused action. Null when it cannot be known
    /// (<see cref="BuildEvent.ChangedBoxReason"/> says why) or the server world's grid is not there. Tick thread.
    /// Since 1.0.</summary>
    /// <param name="e">The event.</param>
    public static CellBox? ChangedCells(this BuildEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (e.ChangedBox is not { } box) return null;
        try
        {
            var low = Build.CellOf(box.Min);
            if (box.IsEmpty) return new CellBox(low.X, low.Y, low.Z, 0, 0, 0);
            // the box's high corner is outside it: the last cell is the one just below
            const double Inside = 1e-6;
            var high = Build.CellOf(new WorldPosition(box.Max.X - Inside, box.Max.Y - Inside, box.Max.Z - Inside));
            return CellBox.FromCorners(low, high);
        }
        catch (Exception x) when (x is BuildException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }
}
