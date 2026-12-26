// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.EquipmentLayoutTests;

public sealed class LayoutTests
{
    private static float Right(UiRect r) => r.X + r.Width;
    private static float Bottom(UiRect r) => r.Y + r.Height;

    private static void Inside(UiRect outer, UiRect inner)
    {
        Assert.True(inner.Width > 0 && inner.Height > 0);
        Assert.True(inner.X >= outer.X && inner.Y >= outer.Y &&
                    Right(inner) <= Right(outer) && Bottom(inner) <= Bottom(outer));
    }

    private static void CheckGrid(EquipmentPageLayout plan, bool pack)
    {
        var title = pack ? plan.PackTitle : plan.SlotTitle;
        var grid = pack ? plan.Pack : plan.Slots;
        int cols = pack ? plan.PackColumns : plan.SlotColumns;
        int rows = pack ? plan.PackRows : plan.SlotRows;
        Assert.True(cols > 0 && rows > 0);
        Assert.Equal(title.X, grid.X);
        Assert.True(Bottom(title) < grid.Y);
        var first = plan.Cell(pack, 0);
        Assert.True(first.Width >= 40);
        Assert.Equal(grid.X, first.X);
        Assert.Equal(grid.Y, first.Y);
        var last = plan.Cell(pack, rows * cols - 1);
        Assert.Equal(Right(grid), Right(last));
        Assert.Equal(Bottom(grid), Bottom(last));
        Assert.Equal(default(UiRect), plan.Cell(pack, -1));
        Assert.Equal(default(UiRect), plan.Cell(pack, rows * cols));

        // Half-open tile hitboxes stay disjoint even with a focus ring.
        float gap = grid.Y - Bottom(title);
        Assert.True(Right(title) - Right(grid) >= 2 * gap);
        for (int i = 0; i < rows * cols; i++)
        {
            var cell = plan.Cell(pack, i);
            Inside(grid, cell);
            Assert.Equal(first.Width, cell.Width);
            Assert.Equal(first.Width, cell.Height);
            Assert.Equal(MathF.Floor(cell.X), cell.X);
            Assert.Equal(MathF.Floor(cell.Y), cell.Y);
            if (i % cols == 0) Assert.Equal(grid.X, cell.X);
            else Assert.Equal(Right(plan.Cell(pack, i - 1)) + gap, cell.X);
            if (i < cols) Assert.Equal(grid.Y, cell.Y);
            else Assert.Equal(Bottom(plan.Cell(pack, i - cols)) + gap, cell.Y);
        }
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1920, 1080)]
    [InlineData(1920, 1200)]
    [InlineData(2560, 1440)]
    [InlineData(3440, 1440)]
    [InlineData(3840, 2160)]
    [InlineData(5120, 1440)]
    public void WholeCellsAndInspectorFitTheClientBelowTheMeasuredHeader(int displayWidth, int displayHeight)
    {
        // Synthetic client area, effective UI/DPI scale, font and header inputs.
        // Wrapped headings model longer labels. Text measurement belongs to the draw tests.
        foreach (bool windowed in new[] { false, true })
        foreach (float factor in new[] { .8f, 1, 1.25f, 1.5f, 2 })
        foreach (float text in new[] { 1f, 1.2f, 1.35f })
        foreach (int lines in new[] { 1, 2 })
        foreach (int count in new[] { 0, 1, 2, 3, 5, 8, 12, 24, 32 })
        {
            float w = displayWidth - (windowed ? 16 : 0), h = displayHeight - (windowed ? 39 : 0);
            float scale = factor * MathF.Min(w / 1920, h / 1080);
            float font = Math.Clamp(19 * scale * text, 15, Math.Max(20, h / 36));
            float header = lines * MathF.Ceiling(MathF.Max(3 * font, h * .074f));
            var plan = EquipmentPageLayout.Create(w, h, header, scale, font, count);
            Assert.True(plan.Valid, $"Client {w}x{h}, scale {scale}, font {font}, header {header}, slots {count}");
            var body = new UiRect(0, header, w, h - header);
            Inside(body, plan.Left);
            Inside(body, plan.Right);
            Inside(body, plan.Footer);
            Assert.InRange(w - Right(plan.Right) - plan.Left.X, 0f, 1f);
            Assert.Equal(plan.Left.Y, plan.Right.Y);
            Assert.Equal(plan.Left.Height, plan.Right.Height);
            Assert.True(Right(plan.Left) < plan.Right.X);
            Assert.True(Bottom(plan.Left) < plan.Footer.Y);
            Assert.Equal(plan.Left.X, plan.Footer.X);
            Assert.Equal(Right(plan.Right), Right(plan.Footer));

            Inside(plan.Left, plan.SlotTitle);
            Inside(plan.Left, plan.Slots);
            Inside(plan.Left, plan.PackTitle);
            Inside(plan.Left, plan.Pack);
            Assert.True(plan.SlotTitle.Height >= 1.9f * font);
            Assert.Equal(plan.SlotTitle.Height, plan.PackTitle.Height);
            Assert.True(Bottom(plan.Slots) < plan.PackTitle.Y);
            Assert.InRange(plan.SlotRows, 1, 3);
            if (count <= plan.SlotColumns) Assert.Equal(1, plan.SlotRows);
            Assert.True(plan.PackRows * plan.PackColumns >= 8);
            CheckGrid(plan, false);
            CheckGrid(plan, true);

            Inside(plan.Right, plan.Icon);
            Inside(plan.Right, plan.Detail);
            Inside(plan.Right, plan.Action);
            Assert.Equal(plan.Icon.Width, plan.Icon.Height);
            Assert.True(Right(plan.Detail) - Right(plan.Icon) >= 10 * font);
            Assert.True(Bottom(plan.Icon) < plan.Detail.Y);
            Assert.True(plan.Detail.Height >= 8 * font);
            Assert.True(Bottom(plan.Detail) < plan.Action.Y);
            Assert.Equal(plan.Detail.Width, plan.Action.Width);
            Assert.True(plan.Action.Height >= 2.25f * font && plan.Footer.Height >= 2.25f * font);
        }
    }

    // The text size the screen really uses (NavigationHeader.BodyFont) up to Kiln's largest settings, on every shape of window.
    [Theory]
    [InlineData(1024, 768)]
    [InlineData(1280, 720)]
    [InlineData(1280, 800)]
    [InlineData(1280, 1024)]
    [InlineData(1600, 1200)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1080)]
    [InlineData(3440, 1440)]
    [InlineData(3840, 2160)]
    public void TheLargestSettingsStillShowEverySlotOnEveryShapeOfWindow(int w, int h)
    {
        foreach (float dpi in new[] { 1f, 1.5f, 2f })
        foreach (float text in new[] { .8f, 1f, 1.4f })
        foreach (int lines in new[] { 1, 2 })
        foreach (int slots in new[] { 1, 3, 8, 32 })
        {
            float fit = Math.Min(w / 1920f, h / 1080f);
            float font = Math.Clamp(Math.Max(18 * dpi, 19 * dpi * text), 15, Math.Max(20, h / 36f));
            var plan = EquipmentPageLayout.Create(w, h, lines * MathF.Ceiling(77.5f * fit), dpi, font, slots, slots, EquipmentSheet.MaxPack);
            Assert.True(plan.Valid, $"{w}x{h}, scale {dpi}, font {font}, {slots} slots");
            Assert.True(plan.Detail.Height >= 8 * font && Right(plan.Right) <= w && Bottom(plan.Footer) <= h);
        }
    }

    [Fact]
    public void SmallGroupsReturnUnusedRowsToTheBackpackWithoutMovingTheInspector()
    {
        static EquipmentPageLayout Layout(int count) => EquipmentPageLayout.Create(1920, 1080, 80, 1, 19, count);
        var one = Layout(1);
        Assert.Equal(one, Layout(one.SlotColumns));
        var twelve = Layout(12);
        var full = Layout(24);
        Assert.Equal(1, one.SlotRows);
        Assert.Equal(2, twelve.SlotRows);
        Assert.Equal(3, full.SlotRows);
        Assert.Equal(132f, one.Cell(false, 0).Width);
        Assert.InRange(full.Cell(false, 0).Width, 90f, 105f);
        Assert.True(one.PackRows > twelve.PackRows && twelve.PackRows > full.PackRows);
        Assert.True(full.SlotRows * full.SlotColumns >= 24);
        Assert.Equal(one.SlotTitle, full.SlotTitle);
        Assert.Equal(one.Right, full.Right);
        Assert.Equal(one.Action, full.Action);
        Assert.Equal(one.Footer, full.Footer);
        Assert.Equal(full, EquipmentPageLayout.Create(1920, 1080, 80, 1, 19));
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1920, 1080)]
    [InlineData(1920, 1200)]
    [InlineData(2560, 1440)]
    [InlineData(3440, 1440)]
    [InlineData(3840, 2160)]
    [InlineData(5120, 1440)]
    public void SparseSheetsFitWholeLabelsAndIconsWithoutChangingPanelsOnSelection(int w, int h)
    {
        foreach (int count in new[] { 1, 2, 3 })
        foreach (int choices in new[] { 0, 1, 4, 8, 16, EquipmentSheet.MaxPack })
        foreach (float factor in new[] { .8f, 1, 1.25f, 2 })
        {
            float scale = factor * h / 1080;
            float font = Math.Clamp(19 * scale * 1.35f, 15, Math.Max(20, h / 36));
            float header = MathF.Ceiling(MathF.Max(6 * font, h * .15f));
            var plan = EquipmentPageLayout.Create(w, h, header, scale, font, count, 3, choices);
            Assert.True(plan.Valid);
            var single = EquipmentPageLayout.Create(w, h, header, scale, font, 1, 3, choices);
            Assert.Equal(single.Left, plan.Left);
            Assert.Equal(single.Right, plan.Right);
            Assert.Equal(single.Action, plan.Action);
            Assert.Equal(single.Footer, plan.Footer);
            Assert.Equal(count, plan.SlotColumns);
            Assert.InRange(plan.PackRows, 1, 1 + (Math.Max(1, choices) - 1) / plan.PackColumns);
            Assert.Equal(1, plan.SlotRows);
            CheckGrid(plan, false);
            CheckGrid(plan, true);
            Inside(plan.Left, plan.Pack);
            Inside(plan.Right, plan.Action);
            Assert.True(plan.Detail.Height >= 8 * font);
            if (count > 1)
            {
                Inside(plan.Left, plan.SlotLabels);
                Assert.Equal(Bottom(plan.Slots), plan.SlotLabels.Y);
                Assert.True(plan.SlotLabels.Height > font);
                Assert.True(Bottom(plan.SlotLabels) < plan.PackTitle.Y);
            }
        }
    }

    [Theory]
    [InlineData(5)]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(24)]
    public void AdaptiveHeightAlsoFollowsDemandForMediumAndGroupedCollections(int count)
    {
        EquipmentPageLayout Plan(int group, int choices) =>
            EquipmentPageLayout.Create(1920, 1080, 80, 1, 19, group, count, choices);
        var first = Plan(count, 8);
        Assert.True(first.Valid);
        Assert.True(first.Left.Height < Plan(count, EquipmentSheet.MaxPack).Left.Height);
        Assert.True(first.PackColumns * first.PackRows >= 8);
        Assert.Equal(first.Left, Plan(3, 8).Left);
        Assert.Equal(first.Right, Plan(1, 8).Right);
        Assert.Equal(first.Footer, Plan(1, 8).Footer);
    }

    [Fact]
    public void FourKReferenceKeepsSpaceInsideTheVisibleFrameAndCollapsesUnusedRows()
    {
        static EquipmentPageLayout Plan(int choices) => EquipmentPageLayout.Create(3840, 2160, 160, 1.6f, 30, 1, 1, choices);
        var one = Plan(1);
        var full = Plan(EquipmentSheet.MaxPack);
        Assert.Equal(one, Plan(0));
        Assert.True(one.Left.Height < .65f * full.Left.Height);
        Assert.True(one.Left.Width < full.Left.Width);
        Assert.Equal(1, one.PackRows);
        Assert.Equal(default(UiRect), one.Cell(true, one.PackColumns));
        Assert.InRange(one.Cell(false, 0).Width, 200f, 216f);
        Assert.InRange(one.Cell(true, 0).Width, 150f, 166f);
        Assert.True(one.Action.Height >= 120);
        float frame = 15 * one.FrameScale;
        foreach (float inset in new[]
        {
            one.SlotTitle.X - one.Left.X, one.SlotTitle.Y - one.Left.Y, Right(one.Left) - Right(one.PackTitle),
            one.Icon.X - one.Right.X, one.Icon.Y - one.Right.Y, Bottom(one.Right) - Bottom(one.Action),
            Right(one.Right) - Right(one.Action)
        })
            Assert.InRange((inset - frame) / 1.6f, 20, 30);
    }

    [Fact]
    public void WiderDisplaysAddSideMarginsAndExtremeUiScaleStopsGrowingTiles()
    {
        static EquipmentPageLayout At(float w, float scale) => EquipmentPageLayout.Create(w, 1440, 107.5f, scale, 30);
        var normal = At(2560, 1.33f);
        foreach (int width in new[] { 3440, 5120 })
        {
            var wide = At(width, 1.33f);
            float shift = (width - 2560) / 2f;
            Assert.Equal(normal.Left with { X = normal.Left.X + shift }, wide.Left);
            Assert.Equal(normal.Right with { X = normal.Right.X + shift }, wide.Right);
            Assert.Equal(normal.PackColumns, wide.PackColumns);
            Assert.Equal(normal.SlotColumns, wide.SlotColumns);
            Assert.Equal(At(width, 2), At(width, 5));
        }
    }

    [Theory]
    [InlineData(30)]
    [InlineData(47)]
    public void FourKControlsReserveTheActualTextHeight(float font)
    {
        // The previous selector left a 19px strip for a 30px line.
        var plan = EquipmentPageLayout.Create(3840, 2160, 160, 1.6f, font);
        Assert.True(plan.Valid);
        Assert.True(font > 19);
        foreach (var r in new[] { plan.SlotTitle, plan.PackTitle, plan.Action, plan.Footer })
            Assert.True(r.Height >= font + 2 * 8 * 1.6f);
        Assert.False(EquipmentPageLayout.Create(3840, 2160, 2160 - 19, 1.6f, font).Valid);
    }

    [Fact]
    public void InvalidOrObstructedClientOffersNoTargets()
    {
        foreach (var invalid in new[] { 0f, -1, float.NaN, float.PositiveInfinity, float.NegativeInfinity })
        {
            Assert.False(EquipmentPageLayout.Create(invalid, 1080, 80, 1, 19).Valid);
            Assert.False(EquipmentPageLayout.Create(1920, invalid, 80, 1, 19).Valid);
            Assert.False(EquipmentPageLayout.Create(1920, 1080, 80, invalid, 19).Valid);
            Assert.False(EquipmentPageLayout.Create(1920, 1080, 80, 1, invalid).Valid);
        }
        foreach (var header in new[] { float.NaN, -1, 900, 1080, 2000 })
            Assert.False(EquipmentPageLayout.Create(1920, 1080, header, 1, 19).Valid);
        Assert.False(EquipmentPageLayout.Create(1920, 1080, 80, 1, 100).Valid);
        var hidden = EquipmentPageLayout.Create(320, 200, 19, 1, 20);
        Assert.False(hidden.Valid);
        Assert.Equal(default(UiRect), hidden.Cell(false, 0));
        Assert.Equal(default(UiRect), hidden.Cell(true, 0));
    }
}

public sealed class GridFocusTests
{
    [Fact]
    public void FocusedItemsStayInACompleteCellAcrossResizeAndScaleChanges()
    {
        EquipmentPageLayout[] plans = [
            EquipmentPageLayout.Create(3840, 2160, 160, 1.6f, 30),
            EquipmentPageLayout.Create(1280, 720, 120, 1, 20),
            EquipmentPageLayout.Create(5120, 1440, 107, 1.33f, 25),
            EquipmentPageLayout.Create(1920, 1200, 89, 1.25f, 26)
        ];
        foreach (bool pack in new[] { false, true })
        {
            int count = pack ? EquipmentSheet.MaxPack : EquipmentSheet.MaxSlots;
            int first = 0;
            for (int selected = count - 1; selected >= 0; selected--)
            foreach (var plan in plans)
            {
                Assert.True(plan.Valid);
                int cols = pack ? plan.PackColumns : plan.SlotColumns;
                int rows = pack ? plan.PackRows : plan.SlotRows;
                first = EquipmentPageLayout.Reveal(first, selected, cols, rows, count);
                int visible = selected - first * cols;
                Assert.InRange(visible, 0, cols * rows - 1);
                Assert.True(plan.Cell(pack, visible).Width > 0);
            }
        }
    }

    [Fact]
    public void EachDirectionStopsAtTheEdgeAndNeverTargetsAPaddingCell()
    {
        // All item counts through the sheet limit, including single-column
        // and short final rows. No wrap to the next category or another grid.
        for (int count = 1; count <= EquipmentSheet.MaxPack; count++)
        for (int columns = 1; columns <= 16; columns++)
        for (int i = 0; i < count; i++)
        {
            int x = i % columns;
            int nextRow = i - x + columns;
            Assert.Equal(x == 0 ? i : i - 1, EquipmentPageLayout.Step(i, count, columns, -1, 0));
            Assert.Equal(x == columns - 1 || i + 1 == count ? i : i + 1, EquipmentPageLayout.Step(i, count, columns, 1, 0));
            Assert.Equal(i < columns ? i : i - columns, EquipmentPageLayout.Step(i, count, columns, 0, -1));
            Assert.Equal(nextRow >= count ? i : Math.Min(count - 1, i + columns),
                EquipmentPageLayout.Step(i, count, columns, 0, 1));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(24)]
    [InlineData(32)]
    [InlineData(255)]
    [InlineData(256)]
    public void RevealMovesOnlyAsFarAsNecessaryEvenAfterReflow(int count)
    {
        for (int columns = 1; columns <= 16; columns++)
        for (int rows = 1; rows <= 10; rows++)
        {
            int last = Math.Max(0, (count + columns - 1) / columns - rows);
            for (int start = -1; start <= last + 1; start++)
            for (int item = 0; item < count; item++)
            {
                int first = Math.Clamp(start, 0, last);
                int expected = item < first * columns ? item / columns :
                    item >= (first + rows) * columns ? item / columns - rows + 1 : first;
                int actual = EquipmentPageLayout.Reveal(start, item, columns, rows, count);
                Assert.Equal(expected, actual);
            }
        }
    }

    [Fact]
    public void EmptyListsStaleSelectionAndLargeDeltasCannotEscapeTheCurrentList()
    {
        Assert.Equal(-1, EquipmentPageLayout.Step(0, 0, 4, 0, 1));
        Assert.Equal(-1, EquipmentPageLayout.Step(0, 7, 0, 1, 0));
        Assert.Equal(0, EquipmentPageLayout.Step(-1, 7, 4, 1, 0));
        Assert.Equal(6, EquipmentPageLayout.Step(11, 7, 4, 0, -1));
        Assert.Equal(6, EquipmentPageLayout.Step(2, 7, 4, int.MaxValue, int.MaxValue));
        Assert.Equal(0, EquipmentPageLayout.Step(6, 7, 4, int.MinValue, int.MinValue));
        Assert.Equal(0, EquipmentPageLayout.Reveal(5, 5, 3, 2, 0));
        Assert.Equal(0, EquipmentPageLayout.Reveal(5, 5, 0, 2, 8));
        Assert.Equal(0, EquipmentPageLayout.Reveal(5, 5, 3, 0, 8));
        Assert.Equal(0, EquipmentPageLayout.Reveal(5, -1, 3, 2, 8));
        Assert.Equal(1, EquipmentPageLayout.Reveal(5, 12, 3, 2, 8));
    }
}
