// SPDX-License-Identifier: MIT
// kiln#408: a box on the game's Character page for each slot a mod registered, while the player's Equipment Manager is on.
// While it is off the panel at the screen's edge (EquipmentPanel) shows the slots, and nothing here runs.
namespace Kiln;

internal static class EquipmentBoxes
{
    /// <summary><see cref="Spot.Slot"/> of the last box when not all slots have one.</summary>
    internal const int More = -1;

    // What the "more" box is selected as: never a slot's full id.
    private const string MoreKey = "";

    // The Character page's own slot grid in the game's UI units from the canvas middle, as the game draws it at 16:9
    // (docs/re/game-ui.md "The Character page's layout"). The boxes stand on that grid, left of the tool and ring slots:
    // column 1 is the first one left of them, rows 3 and 4 are theirs, and above those the stat labels reach 616 units out.
    // kiln-game-value: kept: measured on a picture of the page, not in the game's data; only places Kiln's boxes beside the game's (kiln#408, for the lane's review)
    private const float Side = 127, ColumnStep = 138, ToolColumn = -566, FirstRow = -401, RowStep = 173,
        ClearOfLabels = 640, UnderTabs = 80, EdgeMargin = 8, ClearOfMiddle = 160;

    private static readonly int[] RowOrder = [3, 4, 2, 1, 0];
    private static readonly Color Clear = new(0, 0, 0, 0);
    private const uint Flags = ImGuiFlags.NoTitleBar | ImGuiFlags.NoResize | ImGuiFlags.NoMove | ImGuiFlags.NoCollapse |
        ImGuiFlags.NoScrollbar | ImGuiFlags.NoScrollWithMouse | ImGuiFlags.NoBackground | ImGuiFlags.NoSavedSettings;

    /// <summary>One box: where it is in the overlay's pixels, the slot it shows (its index in the sheet, or
    /// <see cref="More"/>) and its cell of the page's grid.</summary>
    internal readonly record struct Spot(EquipmentPanel.Box Box, int Slot, int Column, int Row);

    // A box was chosen: the page opens once nothing is held down.
    private sealed record Wish(EquipmentPanel.Visit Visit, string Key, string Slot, bool Pad, long Until);
    // The page opened from a box: what to select again on the way back to the same menu.
    private sealed record Trip(string Key, bool Pad, ulong Generation);

    private static EquipmentPanel.Visit? _current;
    private static readonly Func<EquipmentPanel.Visit, bool> IsCurrent = static v => ReferenceEquals(v, Current);
    // render thread
    private static Wish? _wish;
    private static Trip? _trip;
    private static string? _said;
    private static long _saidUntil, _statusUntil;
    private static ulong? _panelAt;
    private static bool _noRoomSaid;

    /// <summary>The move gate the boxes submit to; null is <see cref="EquipmentMoves"/>' own (tests give their own).</summary>
    internal static EquipmentMoves.Gate? Moves;

    internal static EquipmentPanel.Visit? Current => Volatile.Read(ref _current);

    /// <summary>Render thread: the rectangle around the boxes of this overlay frame (null: none drawn), for the panels beside
    /// the game's page, which draw after them.</summary>
    internal static EquipmentPanel.Box? Drawn { get; private set; }

    private static EquipmentSheet? ValidSheet(EquipmentPanel.Visit visit) =>
        EquipmentOverlayHost.Installed && PlayerStorageMirror.Sheet is { Slots.Length: > 0 } s && s.View == visit.View ? s : null;

    internal static uint Demand => Current is { } v && ValidSheet(v) != null ? 1u : 0u;
    // None while the page is open over them: it has to be the only one holding input.
    internal static uint Capture =>
        Current is { Focused: true } v && !EquipmentOverlayVisit.Active && ValidSheet(v) != null ? 1u : 0u;

    internal static void Close() => Close(Current);

    private static void Close(EquipmentPanel.Visit? visit)
    {
        if (visit != null && Interlocked.CompareExchange(ref _current, null, visit) == visit)
            UiEngine.Recount();
    }

    internal static void SheetChanged()
    {
        if (Current is { } visit && ValidSheet(visit) == null) Close(visit);
    }

    // From EquipmentPanel's tick while the Equipment Manager is installed.
    internal static void Tick(GameScreen screen, bool available)
    {
        var visit = Current;
        var sheet = PlayerStorageMirror.Sheet;
        var generation = available && sheet is { Slots.Length: > 0 } ? EquipmentPanel.TickMenu(screen) : 0;
        if (generation == 0 || sheet == null)
        {
            Close(visit);
            return;
        }
        if (visit?.Generation == generation && visit.View == sheet.View) return;
        var next = new EquipmentPanel.Visit(sheet.View, generation, IsCurrent);
        Interlocked.Exchange(ref _current, next);
        if (ValidSheet(next) == null) Close(next);
        else UiEngine.Recount();
    }

    /// <summary>A panel docked left of the page in overlay frame <paramref name="frame"/>: from the next one the boxes use
    /// only the two rows beside the tool and ring slots, and the panel stays above them (<see cref="KeepOff"/>).</summary>
    internal static void PanelBeside(ulong frame) => _panelAt = frame;

    /// <summary>A panel left of the page stays off the boxes: capped to the room above them, or put under them where nothing
    /// is left above. Returns its top and the height it may take (0: as tall as it likes).</summary>
    internal static (float Y, float Room) KeepOff(float x, float y, float w, float screenH, float scale, EquipmentPanel.Box boxes)
    {
        if (x + w <= boxes.X || x >= boxes.X + boxes.W) return (y, 0);
        float gap = 8 * scale, least = 96 * scale;
        var room = boxes.Y - gap - y;
        if (room >= least) return (y, room);
        y = boxes.Y + boxes.H + gap;
        return (y, Math.Max(least, screenH - y - gap));
    }

    /// <summary>The boxes for <paramref name="slots"/> slots on an overlay of <paramref name="screenW"/> x
    /// <paramref name="screenH"/> pixels with the game's canvas <paramref name="game"/>, in reading order, each the size of
    /// the game's own. As many as fit; then the last one is <see cref="More"/>. None where the game draws its page so large
    /// that nothing is free.</summary>
    internal static Spot[] Place(float screenW, float screenH, UiScaleInfo game, int slots, bool besidePanel = false)
    {
        if (slots <= 0 || !(screenW >= 1 && screenH >= 1)) return [];
        var (canvasW, canvasH) = EquipmentPanel.Canvas(screenW, screenH, game);
        float ux = screenW / canvasW, uy = screenH / canvasH;
        static float Left(int column) => ToolColumn - column * ColumnStep;
        static float Top(int row) => FirstRow + row * RowStep;
        var cells = new List<(int Column, int Row)>();
        void Take(int column, int row)
        {
            if (cells.Count >= slots || (besidePanel && row < 3)) return;
            float left = Left(column), top = Top(row);
            if (left < EdgeMargin - canvasW / 2 || top < UnderTabs - canvasH / 2 || top + Side > canvasH / 2 - EdgeMargin) return;
            if (row < 3 && left + Side > -ClearOfLabels) return;
            cells.Add((column, row));
        }
        // Best first: beside the tool and ring slots, then up the column clear of the labels, then further out.
        Take(1, 3);
        Take(2, 3);
        Take(1, 4);
        Take(2, 4);
        Take(2, 2);
        Take(2, 1);
        Take(2, 0);
        for (var column = 3; column <= 16; column++)
            foreach (var row in RowOrder)
                Take(column, row);
        cells.Sort(static (a, b) => a.Row != b.Row ? a.Row - b.Row : b.Column - a.Column);
        var spots = new Spot[cells.Count];
        for (var i = 0; i < spots.Length; i++)
        {
            var (column, row) = cells[i];
            var box = new EquipmentPanel.Box(screenW / 2 + Left(column) * ux, screenH / 2 + Top(row) * uy, Side * ux, Side * uy);
            spots[i] = new(box, i == spots.Length - 1 && slots > spots.Length ? More : i, column, row);
        }
        return spots;
    }

    private static bool Available(UiDraw ui) => !ui.MenuOpen && !Ui.MenuOpen && UiWidgets.Available && ui.HasLayout;

    internal static void Draw(UiDraw ui)
    {
        Drawn = null;
        if (Current is not { } visit) return;
        if (!(ui.Width >= 1 && ui.Height >= 1)) return;  // a minimised window: the visit goes on
        if (EquipmentOverlayVisit.Active) return;  // the page covers the menu; the visit and what was chosen wait
        var check = EquipmentPanel.LiveMenu(visit.Generation, Available(ui) && ValidSheet(visit) != null);
        var sheet = ValidSheet(visit);
        if (check == EquipmentPanel.MenuCheck.Closed || sheet == null)
        {
            Close(visit);
            return;
        }
        if (!ReferenceEquals(visit, Current)) return;
        Return(visit);
        var confirmed = check == EquipmentPanel.MenuCheck.Confirmed;
        var input = UiWidgets.Input;
        var mouseDown = ui.ButtonHeld() || ui.ButtonHeld(UiMouseButton.Right);
        var mousePressed = visit.Input(input.PadHeld, mouseDown, confirmed);
        if (OpenWished(visit, mouseDown || input.PadHeld != 0)) return;

        var panel = _panelAt is { } at && ui.FrameNumber - at <= 1;
        var spots = Place(ui.Width, ui.Height, UiGameLook.Scale, sheet.Slots.Length, panel);
        if (spots.Length == 0)
        {
            if (visit.Focused) visit.Focus(false);  // nothing to reach
            if (!_noRoomSaid)
                UiEngine.Log(LogLevel.Info, "Equipment boxes: no room on the Character page at this game UI size; " +
                    "the Equipment button and its key still open the page");
            _noRoomSaid = true;
            return;
        }
        var around = Around(spots);
        Drawn = around;
        var focused = visit.Focused && ReferenceEquals(visit, Current);
        var depth = ui.LookDepth;
        ui.PushWindowLook(null, UiStyle.Player, null);
        try
        {
            using var padding = ui.PushVar(UiStyleVar.WindowPadding, 0, 0);
            using var border = ui.PushVar(UiStyleVar.WindowBorderSize, 0);
            using var spacing = ui.PushVar(UiStyleVar.ItemSpacing, 0, 0);  // each box's hit area is exactly the box
            ui.NextWindowPos(around.X, around.Y, 1);
            ui.NextWindowSize(around.W, around.H, 1);
            var flags = Flags;
            if (!focused) flags |= ImGuiFlags.NoFocusOnAppearing | ImGuiFlags.NoNav;
            if (focused && visit.FocusFrames == 2) ui.FocusNextWindow();
            var show = ui.BeginWindowNoClose("###kiln.equipment.boxes", flags);
            string? name = null;
            try
            {
                if (show) name = Boxes(ui, visit, sheet, spots, around, confirmed, focused);
                if (visit.Focused && ReferenceEquals(visit, Current))
                {
                    if (show && visit.FocusFrames > 0 && --visit.FocusFrames == 0) ui.ShowFocus();
                    var back = ui.KeyPressed(UiKey.Escape) | ui.KeyPressed(UiKey.GamepadB, claim: true) | ui.MouseBackPressed();
                    var clickedOut = mousePressed && ui.Pointer is { } p && !Ui.Crafting.Inside(ui.WindowRect, p.X, p.Y);
                    if ((back && !UiWidgets.HeldBack(ui.FrameNumber)) || clickedOut) visit.Focus(false);
                }
            }
            finally { ui.EndWindow(); }
            Line(ui, sheet, around, name ?? (input.Device == UiInputDevice.Gamepad && !visit.Focused
                ? KilnText.T("equipment_manager.reach_slots") : null));
        }
        finally { ui.RestoreLooks(depth); }
    }

    // Back from the page to the same menu: the box it was opened from is selected, and the pad is on it again.
    private static void Return(EquipmentPanel.Visit visit)
    {
        if (_trip is not { } trip) return;
        _trip = null;
        if (trip.Generation != visit.Generation) return;
        visit.Selected = trip.Key;
        if (trip.Pad) visit.Focus(true);
    }

    private static bool OpenWished(EquipmentPanel.Visit visit, bool held)
    {
        if (_wish is not { } wish) return false;
        if (!ReferenceEquals(wish.Visit, visit))
        {
            _wish = null;
            return false;
        }
        if (Environment.TickCount64 > wish.Until)
        {
            _wish = null;
            (_said, _saidUntil) = (KilnText.T("equipment_manager.cannot_open"), Environment.TickCount64 + 1400);
            return false;
        }
        if (held) return false;
        // The page opens only while nothing else holds the input: let go first, and ask again in a later frame.
        if (visit.Focused)
        {
            visit.Focus(false);
            return false;
        }
        if (!EquipmentOverlay.TryOpenAt(wish.Slot, "slot box")) return false;
        _wish = null;
        _trip = new(wish.Key, wish.Pad, visit.Generation);
        return true;
    }

    // Returns the name of the box the pad or the keyboard is on.
    private static string? Boxes(UiDraw ui, EquipmentPanel.Visit visit, EquipmentSheet sheet, Spot[] spots,
        EquipmentPanel.Box around, bool confirmed, bool focused)
    {
        var active = visit.Armed && confirmed;
        var names = EquipmentView.SlotNames(sheet.Slots);
        var pack = visit.DragKind(sheet, true);
        var hidden = sheet.Slots.Length - spots.Length + 1;
        // A slot that went away while the page is open leaves no box selected.
        if (visit.Selected is { } was && !Array.Exists(spots, s => Key(sheet, s) == was)) visit.Selected = null;
        using var row = ui.PushColor(UiColorSlot.Header, Clear);
        using var over = ui.PushColor(UiColorSlot.HeaderHovered, Clear);
        using var held = ui.PushColor(UiColorSlot.HeaderActive, Clear);
        using var ring = ui.PushColor(UiColorSlot.NavCursor, Clear);  // the box draws its own focus
        string? focusedName = null;
        foreach (var spot in spots)
        {
            var more = spot.Slot == More;
            var index = more ? spots.Length - 1 : spot.Slot;  // the "more" box opens the page at the first hidden slot
            var s = sheet.Slots[index];
            var key = Key(sheet, spot);
            var empty = more || s.Item.IsNone;
            ui.SetCursor(spot.Box.X - around.X, spot.Box.Y - around.Y);
            if (focused && visit.FocusFrames > 0 && key == (visit.Selected ?? Key(sheet, spots[0]))) ui.FocusKeyboardHere();
            var hit = ui.Selectable($"###equipment.box.{(more ? "more" : s.FullId)}", false, spot.Box.W, spot.Box.H);
            var item = ui.LastItem;
            var onIt = focused && item.Focused;
            if (onIt && visit.FocusFrames == 0) visit.Selected = key;  // not while the focus is still being placed
            var rect = new UiRect(spot.Box.X, spot.Box.Y, spot.Box.W, spot.Box.H);
            EquipmentArt.Tile(ui, rect, more ? default : empty ? s.Icon : s.Item, !empty, empty,  // shown as by the painter
                visit.Selected == key, item.Hovered, true, empty ? 0 : s.Count, onIt, quiet: true, bare: more);
            var label = more ? KilnText.T("equipment_manager.more_slots", hidden) : names[index];
            var holds = more ? "" : empty ? KilnText.T("equipment_manager.empty") : ItemText(s);
            if (more)
            {
                var count = $"+{hidden}";
                var font = spot.Box.H * .3f;
                var size = EquipmentStyle.Measure(ui, count, font);
                EquipmentStyle.Text(ui, UiLayer.Window, rect.X + (rect.Width - size.Width) / 2,
                    rect.Y + (rect.Height - size.Height) / 2, count, EquipmentStyle.Ivory, font);
            }
            else
            {
                // The same gate and server checks as on the page: a drag names an item of this very sheet.
                if (active && int.TryParse(ui.DropTarget(pack), out var choice)) Move(visit, sheet, index, choice);
                if (active && !empty && ui.ItemClicked(UiMouseButton.Right)) Move(visit, sheet, index, -1);
            }
            if (item.Hovered)
                ui.Tooltip(more ? label : empty ? $"{label}\n{holds}"
                    : $"{label}\n{holds}\n{KilnText.T("equipment_manager.right_click_to_unequip")}");
            if (onIt) focusedName = more ? label : $"{label} · {holds}";
            if (active && hit)
            {
                visit.Selected = key;
                _wish = new(visit, key, s.FullId, visit.Focused, Environment.TickCount64 + 1500);
            }
        }
        return focusedName;
    }

    private static string Key(EquipmentSheet sheet, Spot spot) => spot.Slot == More ? MoreKey : sheet.Slots[spot.Slot].FullId;

    private static string ItemText(ExtraEquipmentSlotView s)
    {
        var name = EquipmentView.PlayerLabel(Items.DisplayName(Items.ShownAs(s.Item)), KilnText.T("equipment_manager.unknown_item"));
        return s.Level > 0 ? $"{name} · {KilnText.T("equipment_manager.level", s.Level)}" : name;
    }

    private static EquipmentPanel.Box Around(Spot[] spots)
    {
        float left = float.MaxValue, top = float.MaxValue, right = 0, bottom = 0;
        foreach (var s in spots)
        {
            left = Math.Min(left, s.Box.X);
            top = Math.Min(top, s.Box.Y);
            right = Math.Max(right, s.Box.X + s.Box.W);
            bottom = Math.Max(bottom, s.Box.Y + s.Box.H);
        }
        return new(left, top, right - left, bottom - top);
    }

    private static void Move(EquipmentPanel.Visit visit, EquipmentSheet sheet, int slot, int choice)
    {
        // Asked again when it is sent, on a host from the server's tick: nothing here may draw.
        bool CanAct() => ReferenceEquals(visit, Current) && visit.Armed && !EquipmentOverlayVisit.Active &&
            ReferenceEquals(PlayerStorageMirror.Sheet, sheet) && ValidSheet(visit) != null &&
            EquipmentPanel.LiveMenu(visit.Generation, true) != EquipmentPanel.MenuCheck.Closed;
        if (Moves is { } gate) gate.Submit(sheet, slot, choice, CanAct);
        else EquipmentMoves.Submit(sheet, slot, choice, CanAct);
        _statusUntil = Environment.TickCount64 + 4000;  // say what became of it, a refusal too
    }

    // One line under the boxes: what became of the last click or move, else the name of the box the pad is on or how to
    // reach the boxes with it. It ends before the middle of the page, where the game's own button is.
    private static void Line(UiDraw ui, EquipmentSheet sheet, EquipmentPanel.Box around, string? other)
    {
        var now = Environment.TickCount64;
        var line = now < _saidUntil ? _said
            : now < _statusUntil ? (Moves?.Status(sheet) ?? EquipmentMoves.Status(sheet)).Message : null;
        if (string.IsNullOrEmpty(line)) line = other;
        if (string.IsNullOrEmpty(line)) return;
        var font = .8f * NavigationHeader.BodyFont(ui);
        var (canvasW, _) = EquipmentPanel.Canvas(ui.Width, ui.Height, UiGameLook.Scale);
        float ux = ui.Width / canvasW, pad = font * .4f;
        var wrap = Math.Max(font * 6, ui.Width / 2 - ClearOfMiddle * ux - around.X - 2 * pad);
        var size = EquipmentStyle.Measure(ui, line, font, wrap);
        var y = Math.Min(around.Y + around.H + pad, ui.Height - size.Height - 2 * pad);
        ui.DrawRect(UiLayer.Foreground, around.X, y, around.X + size.Width + 2 * pad, y + size.Height + pad,
            EquipmentStyle.Night.WithAlpha(238), 3);
        EquipmentStyle.Text(ui, UiLayer.Foreground, around.X + pad, y + pad / 2, line, EquipmentStyle.Silver, font, wrap: wrap);
    }

    internal static void ResetForTests()
    {
        Volatile.Write(ref _current, null);
        Drawn = null;
        Moves = null;
        _wish = null;
        _trip = null;
        _said = null;
        _saidUntil = _statusUntil = 0;
        _panelAt = null;
        _noRoomSaid = false;
    }
}
