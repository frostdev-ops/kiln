// SPDX-License-Identifier: MIT
namespace Kiln;

// Client pixels throughout. Drawing and picking share complete cells, including
// after a resize, a change of category or a change of text size.
internal readonly record struct EquipmentPageLayout
{
    internal UiRect Left { get; private init; }
    internal UiRect Right { get; private init; }
    internal UiRect SlotTitle { get; private init; }
    internal UiRect Slots { get; private init; }
    internal UiRect PackTitle { get; private init; }
    internal UiRect Pack { get; private init; }
    internal UiRect Icon { get; private init; }
    internal UiRect Detail { get; private init; }
    internal UiRect Action { get; private init; }
    internal UiRect Footer { get; private init; }
    internal int SlotColumns { get; private init; }
    internal int SlotRows { get; private init; }
    internal int PackColumns { get; private init; }
    internal int PackRows { get; private init; }
    internal float FrameScale { get; private init; }
    internal UiRect SlotLabels { get; private init; }
    private float Gap { get; init; }
    internal bool Valid => SlotColumns > 0;

    internal static EquipmentPageLayout Create(float width, float height, float headerBottom, float scale, float font,
        int slotCount = int.MaxValue, int registrations = int.MaxValue, int choices = int.MaxValue)
    {
        // A single-precision coordinate must distinguish neighboring pixels.
        if (!(width > 0 && height > 0 && width <= 1 << 24 && height <= 1 << 24 &&
              headerBottom >= 0 && headerBottom < height && scale > 0 && float.IsFinite(scale) &&
              font > 0 && float.IsFinite(font))) return default;

        // Size the panel pair from the whole sheet. Selecting a different slot must
        // not make either panel chase the pointer as the compatibility filter changes.
        bool small = registrations is >= 1 and <= 3;
        bool narrow = small && choices <= 4;
        float canvas = MathF.Min(width / 1760, height / 1080);
        float unit = Math.Clamp(scale, .8f * canvas, 1.25f * canvas);
        float gutter = MathF.Ceiling(16 * canvas), gap = MathF.Ceiling(10 * unit);
        // The decorative edge of FrameFull lies about 15 units INSIDE the
        // texture rectangle. Keep the same corner dimensions on both panels.
        float pad = gutter + MathF.Ceiling(24 * unit);
        float span = MathF.Floor((narrow ? 1392 : 1640) * canvas);
        float x = MathF.Floor((width - span) / 2);
        float y = MathF.Ceiling(headerBottom + 24 * canvas);
        float leftWidth = MathF.Floor((span - gutter) * (narrow ? .50f : .57f));
        float rightWidth = span - gutter - leftWidth;
        float footHeight = MathF.Ceiling(MathF.Max(56 * unit, 2.25f * font));
        float bottomGap = MathF.Ceiling(14 * canvas);
        float available = MathF.Floor(height - 16 * canvas) - footHeight - bottomGap - y;

        float rightX = x + leftWidth + gutter;
        float innerWidth = rightWidth - 2 * pad;
        float actionHeight = MathF.Ceiling(MathF.Max(76 * unit, 2.8f * font));
        float fixedHeight = 2 * pad + actionHeight + 4 * gap;
        float icon = MathF.Floor(MathF.Min(MathF.Max(156 * unit, 5 * font),
            MathF.Min(innerWidth - 11 * font, available - fixedHeight - 8 * font)));
        if (icon < Math.Max(40, 4 * font)) return default;

        float heading = MathF.Ceiling(MathF.Max(46 * unit, 1.9f * font));
        float titleWidth = leftWidth - 2 * pad;
        float gridWidth = titleWidth - 2 * gap; // scroll rail
        float labelHeight = slotCount is 2 or 3 ? MathF.Ceiling(1.65f * font) : 0;
        float separation = MathF.Ceiling(28 * unit);
        float overhead = 2 * pad + separation + 2 * (heading + gap);
        float room = available - overhead - labelHeight;
        const float minCell = 40;
        if (gridWidth < minCell || room < 2 * minCell) return default;
        int maxColumns = (int)((gridWidth + gap) / (minCell + gap));
        int Columns(float target) =>
            Math.Clamp((int)MathF.Round((gridWidth + gap) / (target * unit + gap)), 1, maxColumns);
        float Side(int columns) => MathF.Floor((gridWidth + gap) / columns) - gap;

        int packColumns = Columns(100);
        float packSide = MathF.Min(Side(packColumns), MathF.Floor(MathF.Min(96 * unit, room * .44f)));
        int slotColumns = slotCount is >= 1 and <= 8
            ? Math.Min(slotCount, Columns(92)) : Columns(100);
        float slotSide = MathF.Min(Side(slotColumns), MathF.Floor(132 * unit));
        // Do not stretch short rows. Allow a second row of inventory at large
        // UI scales where fewer than eight choices fit across the panel.
        float packReserve = !narrow && packColumns < 8 ? 2 * packSide + gap : packSide;
        slotSide = MathF.Min(slotSide, room - packReserve);
        if (slotSide < minCell || packSide < minCell) return default;
        int needed = 1 + (Math.Max(1, slotCount) - 1) / slotColumns;
        float slotRoom = MathF.Min(room * .58f, room - packReserve);
        int allowance = Math.Max(1, (int)((slotRoom + gap) / (slotSide + gap)));
        int slotRows = Math.Min(needed, Math.Min(3, allowance));
        float slotHeight = slotRows * (slotSide + gap) - gap;

        float panelHeight = available;
        int inventoryRows = 1 + (Math.Max(1, choices) - 1) / packColumns;
        if (registrations is >= 1 and <= EquipmentSheet.MaxSlots && choices is >= 0 and <= EquipmentSheet.MaxPack)
        {
            // Reserve a stable upper bound across categories. A short row can
            // have larger icons plus captions, while a dense group wraps.
            float slotNeed = MathF.Floor(132 * unit) + MathF.Ceiling(1.65f * font);
            int columns = Columns(registrations <= 8 ? 92 : 100);
            int rows = Math.Min(3, 1 + (registrations - 1) / columns);
            slotNeed = MathF.Max(slotNeed, rows * (Side(columns) + gap) - gap);
            float gridNeed = overhead + slotNeed + inventoryRows * (packSide + gap) - gap;
            float infoNeed = fixedHeight + icon + MathF.Ceiling(11 * font);
            panelHeight = MathF.Min(available, MathF.Max(gridNeed, infoNeed));
            y += MathF.Floor((available - panelHeight) * .44f);
        }
        // Inspector text can make the panels taller than the lists. Do not
        // introduce invisible extra drop rows below the last inventory row.
        int capacity = (int)((panelHeight - overhead - labelHeight - slotHeight + gap) / (packSide + gap));
        int packRows = Math.Min(inventoryRows, capacity);
        if (packRows < 1) return default;

        float slotY = y + pad + heading + gap;
        float packTitleY = slotY + slotHeight + labelHeight + separation;
        float actionY = y + panelHeight - pad - actionHeight;
        float detailY = y + pad + icon + 2 * gap;
        float detailHeight = actionY - 2 * gap - detailY;
        float footY = y + panelHeight + bottomGap;
        return new EquipmentPageLayout
        {
            Left = new(x, y, leftWidth, panelHeight),
            Right = new(rightX, y, rightWidth, panelHeight),
            Footer = new(x, footY, span, footHeight),
            SlotTitle = new(x + pad, y + pad, titleWidth, heading),
            Slots = new(x + pad, slotY, slotColumns * (slotSide + gap) - gap, slotHeight),
            PackTitle = new(x + pad, packTitleY, titleWidth, heading),
            Pack = new(x + pad, packTitleY + heading + gap,
                packColumns * (packSide + gap) - gap, packRows * (packSide + gap) - gap),
            Icon = new(rightX + pad, y + pad, icon, icon),
            Detail = new(rightX + pad, detailY, innerWidth, detailHeight),
            Action = new(rightX + pad, actionY, innerWidth, actionHeight),
            SlotLabels = new(x + pad, slotY + slotHeight, gridWidth, labelHeight),
            FrameScale = canvas,
            SlotColumns = slotColumns,
            SlotRows = slotRows,
            PackColumns = packColumns,
            PackRows = packRows,
            Gap = gap
        };
    }

    internal UiRect Cell(bool pack, int visibleIndex)
    {
        var grid = pack ? Pack : Slots;
        int columns = pack ? PackColumns : SlotColumns, rows = pack ? PackRows : SlotRows;
        if (visibleIndex < 0 || visibleIndex >= columns * rows) return default;
        float pitch = (grid.Width + Gap) / columns;
        return new(grid.X + visibleIndex % columns * pitch, grid.Y + visibleIndex / columns * pitch,
            pitch - Gap, pitch - Gap);
    }

    // Absolute item indices. Horizontal input stops at an edge. Vertical
    // movement keeps the column where possible, including in a short last row.
    internal static int Step(int selected, int count, int columns, int dx, int dy)
    {
        if (count <= 0 || columns <= 0) return -1;
        if (selected < 0 || selected >= count) return Math.Clamp(selected, 0, count - 1);
        long row = Math.Clamp((long)(selected / columns) + dy, 0, (count - 1) / columns);
        long column = Math.Clamp((long)(selected % columns) + dx, 0, columns - 1);
        return (int)Math.Min(count - 1, row * columns + column);
    }

    // Scroll in whole rows by the minimum needed to expose the selection.
    // Recompute both bounds even if the item did not change (resize/removal).
    internal static int Reveal(int firstRow, int selected, int columns, int rows, int count)
    {
        if (count <= 0 || columns <= 0 || rows <= 0) return 0;
        int row = Math.Clamp(selected, 0, count - 1) / columns;
        int lastStart = Math.Max(0, (count - 1) / columns + 1 - rows);
        return Math.Clamp(firstRow, Math.Max(0, row + 1 - rows), Math.Min(row, lastStart));
    }
}
