// SPDX-License-Identifier: MIT
namespace Kiln;

internal sealed partial class EquipmentView
{
    private static readonly Color Ink = EquipmentStyle.Ink, Gold = EquipmentStyle.Gold,
        Quiet = EquipmentStyle.Quiet, Good = EquipmentStyle.Good, Warn = EquipmentStyle.Warn;
    internal Func<EquipmentSheet, (bool Enabled, string Message)> MoveStatus = EquipmentMoves.Status;
    private const UiLayer Layer = UiLayer.Window;
    // Isolated renderer injects metadata, never a production item or move.
    internal Func<ItemId, string> Name = static id => Items.DisplayName(Items.ShownAs(id)) ?? KilnText.T("equipment_manager.unknown_item");
    internal Func<ItemId, string?> Description = static id => Items.Description(Items.ShownAs(id));
    internal Func<ItemId, string> Bonuses = static id =>
        string.Join("   ·   ", Attributes.ItemBonuses(id).Where(b => b.Known).Select(b => b.Text));
    private ItemId _infoId;
    private string _title = "", _description = "", _bonuses = "";
    private long _refresh;
    private ExtraEquipmentSlotView[]? _namedSlots;
    private string[] _slotNames = [];

    // Only the sheet's display fields are captions. A raw key in an authored
    // label gets a neutral fallback. Never derive a name from a registration.
    internal static string PlayerLabel(string? label, string fallback)
    {
        if (string.IsNullOrWhiteSpace(label)) return fallback;
        var value = Clean(label);
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
            ulong.TryParse(value, out _) || Guid.TryParse(value, out _) || value.Contains('_')) return fallback;
        int colon = value.IndexOf(':');
        if (colon >= 0 && colon + 1 < value.Length && !char.IsWhiteSpace(value[colon + 1])) return fallback;
        // "Ring/Amulet" and "戒指/护符" are names, "my-mod/ring" is a key.
        if (value.AsSpan().ContainsAny(".-/\\") && value.All(char.IsAscii) && !value.Contains(' ') && value == value.ToLowerInvariant()) return fallback;
        return value;
    }

    private string ItemName(ItemId item) => PlayerLabel(Name(item), KilnText.T("equipment_manager.unknown_item"));

    // Compare the resolved labels before fitting them. Preserve punctuation, accents,
    // word boundaries and slot ordinals. No new strings per frame for comparisons.
    internal static string InspectorSubtitle(string? title, string? slot, int level)
    {
        var name = string.IsNullOrWhiteSpace(slot) || SameWords(title, slot) ? "" : slot;
        if (level <= 0) return name;
        var rank = KilnText.T("equipment_manager.level", level);
        return name.Length == 0 ? rank : $"{rank}   ·   {name}";

        static bool SameWords(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
        {
            left = left.TrimStart();
            right = right.TrimStart();
            while (!left.IsEmpty && !right.IsEmpty)
            {
                int a = 0, b = 0;
                while (a < left.Length && !char.IsWhiteSpace(left[a])) ++a;
                while (b < right.Length && !char.IsWhiteSpace(right[b])) ++b;
                if (!left[..a].Equals(right[..b], StringComparison.OrdinalIgnoreCase)) return false;
                left = left[a..].TrimStart();
                right = right[b..].TrimStart();
            }
            return left.IsEmpty && right.IsEmpty;
        }
    }

    // Number only ambiguous display labels, in authoritative sheet order.
    // A prefix stays visible even when a long translated name is ellipsized.
    internal static string[] SlotNames(ExtraEquipmentSlotView[] slots)
    {
        string[] names = new string[slots.Length];
        var copies = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < names.Length; i++)
        {
            names[i] = PlayerLabel(slots[i].DisplayName, KilnText.T("equipment_manager.equipment_slot"));
            copies[names[i]] = copies.GetValueOrDefault(names[i]) + 1;
        }
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < names.Length; i++)
        {
            string name = names[i];
            if (copies[name] == 1) continue;
            seen[name] = seen.GetValueOrDefault(name) + 1;
            names[i] = $"{seen[name]} · {name}";
        }
        return names;
    }
    private Hit _hot;
    private long _hoverTime;
    private static bool Inside(UiRect r, System.Numerics.Vector2? p) =>
        p is { } v && v.X >= r.X && v.Y >= r.Y && v.X < r.X + r.Width && v.Y < r.Y + r.Height;

    internal static string Fit(UiDraw ui, string text, float width, float font)
    {
        if (string.IsNullOrEmpty(text) || width < font * 1.1f) return "";
        if (EquipmentStyle.Measure(ui, text, font, 0).Width <= width) return text;
        if (EquipmentStyle.Measure(ui, "...", font, 0).Width > width) return "";
        int lo = 0, hi = text.Length;
        while (lo + 1 < hi)
        {
            int n = (lo + hi) / 2;
            var end = char.IsHighSurrogate(text[n - 1]) ? n - 1 : n;
            if (EquipmentStyle.Measure(ui, text[..end] + "...", font, 0).Width <= width) lo = n;
            else hi = n;
        }
        if (lo > 0 && char.IsHighSurrogate(text[lo - 1])) lo--;
        return text[..lo] + "...";
    }

    private static string Clean(string text) => text.Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ').Trim();

    private static void Text(UiDraw ui, string value, UiRect r, float font, Color color, bool center = false)
    {
        font = MathF.Min(font, r.Height - 2);
        if (font < 8) return;
        var text = Fit(ui, value, r.Width - 3, font);
        if (text.Length == 0) return;
        var m = EquipmentStyle.Measure(ui, text, font, 0);
        if (m.Height > r.Height || m.Width > r.Width) return;
        EquipmentStyle.Text(ui, Layer, MathF.Round(r.X + (center ? (r.Width - m.Width) / 2 : 1)), MathF.Round(r.Y + (r.Height - m.Height) / 2), text, color, font);
    }

    private static UiRect End(UiRect r, int index)
        => new(r.X + r.Width - index * r.Height, r.Y, r.Height, r.Height);

    internal Hit Target(EquipmentPageLayout l, System.Numerics.Vector2? p)
    {
        if (Inside(l.Action, p)) return new(Zone.Action);
        float fw = l.Footer.Width / (_groups > 1 ? 4 : 3);
        if (Inside(new(l.Footer.X + l.Footer.Width - fw, l.Footer.Y, fw, l.Footer.Height), p)) return new(Zone.Close);
        if (_groups > 1)
        {
            if (Inside(End(l.SlotTitle, 2), p)) return new(Zone.GroupPrev);
            if (Inside(End(l.SlotTitle, 1), p)) return new(Zone.GroupNext);
        }
        foreach (bool pack in Both)
        {
            int width = pack ? l.PackColumns : l.SlotColumns;
            int page = width * (pack ? l.PackRows : l.SlotRows);
            int first = width * (pack ? _packRow : _slotRow);
            int count = pack ? _packCount : GroupSize;
            var title = pack ? l.PackTitle : l.SlotTitle;
            if (count > page)
            {
                var right = !pack && _groups > 1 ? 3 : 1;
                if (Inside(End(title, right + 1), p)) return new(pack ? Zone.PackPrev : Zone.SlotPrev);
                if (Inside(End(title, right), p)) return new(pack ? Zone.PackNext : Zone.SlotNext);
            }
            if (!Inside(pack ? l.Pack : l.Slots, p)) continue;
            for (int j = 0; j < page && first + j < count; j++)
                if (Inside(l.Cell(pack, j), p)) return new(pack ? Zone.Pack : Zone.Slot, first + j + (pack ? 0 : _start));
            if (pack) return new(Zone.ReturnArea);
        }
        return default;
    }

    private static readonly bool[] Both = [false, true];
    internal void Draw(UiDraw ui, EquipmentSheet sheet, bool pad, bool active, Func<bool> canAct)
    {
        if (sheet.Slots.Length == 0) return;
        bool changed = Bind(sheet);
        float font = NavigationHeader.BodyFont(ui);
        var l = EquipmentPageLayout.Create(ui.Width, ui.Height, NavigationHeader.Bottom, ui.Scale, font, GroupSize, sheet.Slots.Length, sheet.Pack.Length);
        if (!l.Valid) throw new InvalidOperationException("Cannot fit equipment at this scale");
        bool enabled = MoveStatus(sheet).Enabled;
        Reveal(l);
        var hit = Target(l, pad ? null : ui.Pointer);
        Input(ui, l, hit, pad, active && !changed, enabled, canAct);
        l = EquipmentPageLayout.Create(ui.Width, ui.Height, NavigationHeader.Bottom, ui.Scale, font, GroupSize, sheet.Slots.Length, sheet.Pack.Length);
        if (!l.Valid) throw new InvalidOperationException("Cannot fit this group");
        Reveal(l);
        var latest = MoveStatus(sheet);
        Paint(ui, l, font, pad, latest.Enabled, latest.Message);
    }

    internal void Paint(UiDraw ui, EquipmentPageLayout l, float f, bool pad, bool writable, string message)
    {
        var sheet = _sheet!;
        Reveal(l);
        var s = sheet.Slots[_slot];
        var p = pad ? null : ui.Pointer;
        var hit = Target(l, p);
        if (hit != _hot) { _hot = hit; _hoverTime = Environment.TickCount64; }
        EquipmentArt.Panel(ui, l.Left, l.FrameScale);
        EquipmentArt.Panel(ui, l.Right, l.FrameScale);
        if (!ReferenceEquals(_namedSlots, sheet.Slots))
        {
            _namedSlots = sheet.Slots;
            _slotNames = SlotNames(sheet.Slots);
            _refresh = 0;
        }
        Grid(false);
        Grid(true);
        Details(ui, l, f, s, hit, pad, writable, _note.Length > 0 && writable ? _note : message);
        Footer(ui, l.Footer, f, pad);
        if (_origin.Area is Zone.Slot or Zone.Pack && _left && p is { } cursor && !pad)
        {
            var icon = _origin.Area == Zone.Pack ? sheet.Pack[_choices[_origin.Index]].Item : sheet.Slots[_origin.Index].Item;
            if (!icon.IsNone)
            {
                var side = 2.5f * f;
                EquipmentArt.Icon(ui, new(Math.Clamp(cursor.X + f, 0, ui.Width - side), Math.Clamp(cursor.Y + f, 0, ui.Height - side), side, side), icon);
            }
        }
        else if (p is { } q && hit.Area is Zone.Pack or Zone.Slot && Environment.TickCount64 - _hoverTime >= 300)
        {
            var text = hit.Area == Zone.Pack ? ItemName(sheet.Pack[_choices[hit.Index]].Item) : _slotNames[hit.Index];
            var w = Math.Min(ui.Width * .46f, EquipmentStyle.Measure(ui, text, f, 0).Width + 2 * f);
            var x = Math.Clamp(q.X + f, 0, ui.Width - w);
            var y = Math.Clamp(q.Y + f, 0, ui.Height - 2.2f * f);
            ui.DrawRect(Layer, x, y, x + w, y + 2.2f * f, new Color(16, 19, 34, 250), f * .2f);
            ui.DrawRect(Layer, x, y, x + w, y + 2.2f * f, Gold.WithAlpha(165), f * .2f, 1);
            Text(ui, text, new(x + f * .45f, y, w - f * .9f, 2.2f * f), f, Ink, true);
        }

        void Arrow(UiRect r, Zone zone)
        {
            bool hot = hit.Area == zone;
            ui.DrawRect(Layer, r.X + 1, r.Y + 2, r.X + r.Width - 1, r.Y + r.Height - 2,
                hot ? Gold.WithAlpha(60) : new Color(13, 18, 34, 130), 4);
            // Horizontal chevrons change categories. Vertical chevrons page
            // the visible grid. Paths make both work without arrow glyphs.
            bool horizontal = zone is Zone.GroupPrev or Zone.GroupNext;
            float sign = zone is Zone.GroupPrev or Zone.PackPrev or Zone.SlotPrev ? -1 : 1;
            float d = r.Height * .04f, cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2;
            for (int j = -4; j <= 4; j++)
            {
                float along = (2 - Math.Abs(j)) * sign * d;
                float x = cx + (horizontal ? along : j * d), y = cy + (horizontal ? j * d : along);
                ui.DrawRect(Layer, x - d, y - d, x + d, y + d, hot ? Ink : Gold, d);
            }
        }
        void Grid(bool pack)
        {
            int cols = pack ? l.PackColumns : l.SlotColumns;
            int rows = pack ? l.PackRows : l.SlotRows;
            int offset = (pack ? _packRow : _slotRow) * cols;
            int count = pack ? _packCount : GroupSize;
            int capacity = cols * rows;
            var r = pack ? l.PackTitle : l.SlotTitle;
            var grid = pack ? l.Pack : l.Slots;
            var focused = pack == (_choice >= 0);
            int controls = 0;
            if (!pack && _groups > 1)
            {
                Arrow(End(r, 2), Zone.GroupPrev);
                Arrow(End(r, 1), Zone.GroupNext);
                controls = 2;
            }
            if (count > capacity)
            {
                Arrow(End(r, controls + 2), pack ? Zone.PackPrev : Zone.SlotPrev);
                Arrow(End(r, controls + 1), pack ? Zone.PackNext : Zone.SlotNext);
                controls += 2;
                var x = r.X + r.Width - .27f * f;
                ui.DrawRect(Layer, x, grid.Y, x + f * .15f, grid.Y + grid.Height, Quiet.WithAlpha(64));
                ui.DrawRect(Layer, x, grid.Y + grid.Height * offset / count, x + f * .15f,
                    grid.Y + grid.Height * Math.Min(count, offset + capacity) / count, Gold);
            }
            var label = pack ? KilnText.T("equipment_manager.compatible_equipment") : PlayerLabel(s.Group, KilnText.T("equipment_manager.equipment"));
            string counter = pack ? count.ToString() : _groups > 1 ? $"{_group + 1} / {_groups}"
                : count > 1 ? $"{_slot + 1} / {count}" : "";
            float width = r.Width - controls * r.Height;
            float badge = counter.Length == 0 ? 0 : Math.Min(width * .38f, EquipmentStyle.Measure(ui, counter, f, 0).Width + 1.2f * f);
            Text(ui, label, new(r.X, r.Y, width - badge, r.Height), 1.23f * f, focused ? Ink : EquipmentStyle.Silver);
            Text(ui, counter, new(r.X + width - badge, r.Y, badge, r.Height), f, Gold, true);
            float line = MathF.Max(1, MathF.Round(l.FrameScale));
            EquipmentArt.Separator(ui, new(r.X, r.Y + r.Height - line, width, line), focused);
            if (focused)
                ui.DrawRect(Layer, r.X, r.Y + r.Height - 2 * line, r.X + 2.4f * f, r.Y + r.Height, Gold);

            bool returning = pack && !pad && _left && _origin.Area == Zone.Slot && writable &&
                !sheet.Slots[_origin.Index].Item.IsNone;
            if (returning)
            {
                var color = hit.Area is Zone.Pack or Zone.ReturnArea ? Good : Gold;
                ui.DrawRect(Layer, grid.X, grid.Y, grid.X + grid.Width, grid.Y + grid.Height, color.WithAlpha(23), .18f * f);
                ui.DrawRect(Layer, grid.X, grid.Y, grid.X + grid.Width, grid.Y + grid.Height, color, .18f * f, line);
            }
            if (count == 0)
            {
                var h = l.Cell(true, 0).Height;
                ui.DrawRect(Layer, grid.X, grid.Y, grid.X + grid.Width, grid.Y + h, new(13, 17, 36, 68), f * .18f);
                Text(ui, returning ? KilnText.T("equipment_manager.drop_here_to_unequip") : KilnText.T("equipment_manager.no_compatible_items"),
                    new(grid.X + f, grid.Y, grid.Width - 2 * f, h), f, returning ? Good : Quiet, true);
                return;
            }
            if (count == 1)
            {
                var cell = l.Cell(pack, 0);
                float start = cell.X + cell.Width + f, h = MathF.Min(1.7f * f, cell.Height / 2);
                var name = pack ? ItemName(sheet.Pack[_choices[0]].Item) : _slotNames[_slot];
                var detail = pack ? (!s.Item.IsNone ? KilnText.T("equipment_manager.in_backpack") : !writable || pad ? KilnText.T("equipment_manager.compatible") : KilnText.T("equipment_manager.right_click_to_equip"))
                    : s.Item.IsNone ? KilnText.T("equipment_manager.empty") : ItemName(s.Item);
                var bounds = new UiRect(start, cell.Y + cell.Height / 2 - h, r.X + r.Width - start, h);
                Text(ui, name, bounds, f * 1.1f, Ink);
                Text(ui, detail, bounds with { Y = bounds.Y + h }, f, !pack && !s.Item.IsNone ? Good : Quiet);
            }
            for (int j = 0; j < capacity && j + offset < count; j++)
            {
                int i = j + offset;
                var cell = l.Cell(pack, j);
                if (pack)
                {
                    var item = sheet.Pack[_choices[i]];
                    EquipmentArt.Tile(ui, cell, item.Item, false, false, i == _choice, hit == new Hit(Zone.Pack, i), s.Item.IsNone, item.Count);
                }
                else
                {
                    var row = sheet.Slots[_start + i];
                    bool selected = _start + i == _slot;
                    EquipmentArt.Tile(ui, cell, row.Item.IsNone ? row.Icon : row.Item, !row.Item.IsNone, row.Item.IsNone,
                        selected, hit == new Hit(Zone.Slot, _start + i), true, row.Count, focused);
                    if (l.SlotLabels.Height > 0)
                        Text(ui, _slotNames[_start + i], l.SlotLabels with { X = cell.X, Width = cell.Width },
                            .92f * f, selected ? Gold : Quiet, true);
                }
            }
        }
    }

    private void Details(UiDraw ui, EquipmentPageLayout l, float f, ExtraEquipmentSlotView slot, Hit hit, bool pad, bool writable, string note)
    {
        var choice = Choice;
        var item = choice < 0 ? slot.Item : _sheet!.Pack[choice].Item;
        var level = choice < 0 ? slot.Level : _sheet!.Pack[choice].Level;
        var equipped = !slot.Item.IsNone;
        var d = l.Detail;
        var i = l.Icon;
        var gap = MathF.Min(f * 1.2f, i.Width * .18f);
        var head = new UiRect(i.X + i.Width + gap, i.Y, d.Width - i.Width - gap, i.Height);
        if (_infoId != item || Environment.TickCount64 >= _refresh)
        {
            _refresh = Environment.TickCount64 + 1500;
            _infoId = item;
            _title = item.IsNone ? "" : ItemName(item);
            _description = item.IsNone ? "" : (Description(item) ?? "").Trim();
            _bonuses = item.IsNone ? "" : Clean(Bonuses(item));
        }
        EquipmentArt.Icon(ui, i, item.IsNone ? slot.Icon : item, empty: item.IsNone);
        bool blocked = equipped && choice >= 0;
        var state = item.IsNone ? KilnText.T("equipment_manager.heading_empty_slot") : blocked ? KilnText.T("equipment_manager.heading_slot_occupied") : equipped ? KilnText.T("equipment_manager.heading_equipped") : KilnText.T("equipment_manager.heading_compatible");
        var title = item.IsNone ? _slotNames[_slot] : _title;
        // A level is an explicit sheet field. Rarity, tier and rolled perks
        // are not. Preserve the author's prose and only show known type bonuses.
        string summary = item.IsNone ? "" : InspectorSubtitle(title, _slotNames[_slot], level);
        float line = MathF.Min(f * 1.55f, head.Height * .26f);
        float start = head.Y + (summary.Length == 0 ? line / 2 : 0);
        Text(ui, state, head with { Y = start, Height = line }, f * .88f, blocked ? Warn : equipped ? Good : Gold);
        var titleBox = head with { Y = start + line, Height = head.Height - 2 * line };
        float titleSize = Math.Min(1.62f * f, titleBox.Height - 2);
        if (EquipmentStyle.Measure(ui, title, titleSize, 0).Width > head.Width - 3 && titleBox.Height >= 2 * f)
        {
            titleSize = Math.Min(titleSize, (titleBox.Height - 2) / 2);
            // Keep long localized names on a word boundary where possible.
            // Fit an indivisible word with an ellipsis instead of splitting it.
            float limit = titleBox.Width - 4;
            int split = -1;
            float best = float.MaxValue;
            for (int n = 1; n < title.Length - 1 && n <= 120; ++n)
            {
                if (!char.IsWhiteSpace(title[n])) continue;
                float first = EquipmentStyle.Measure(ui, title[..n], titleSize).Width;
                if (first > limit) break;
                float second = EquipmentStyle.Measure(ui, title[(n+1)..], titleSize).Width;
                float score = Math.Abs(second - first);
                if (score < best) { best = score; split = n; }
            }
            if (split < 0) Text(ui, title, titleBox, titleSize, Ink);
            else
            {
                var row = titleBox with { Height = titleBox.Height * .5f };
                Text(ui, title[..split].TrimEnd(), row, titleSize, Ink);
                Text(ui, title[(split+1)..].TrimStart(), row with { Y = row.Y + row.Height }, titleSize, Ink);
            }
        }
        else Text(ui, title, titleBox, titleSize, Ink);
        Text(ui, summary, head with { Y = head.Y + head.Height - line, Height = line }, f, Quiet);

        float hair = MathF.Max(1, MathF.Round(l.FrameScale));
        EquipmentArt.Separator(ui, new(d.X, d.Y, d.Width, hair), true);
        var reason = note.Length > 0 ? note : blocked ? KilnText.T("equipment_manager.unequip_first") :
            equipped ? KilnText.T("equipment_manager.unequip_about") : "";
        float reasonH = reason.Length > 0 ? 2.3f * f : 0;
        float y = d.Y + .85f * f;
        float last = d.Y + d.Height;
        string info = !item.IsNone ? _description :
            _packCount == 0 ? KilnText.T("equipment_manager.nothing_to_equip") :
            pad || !writable ? KilnText.T("equipment_manager.select_item_about") :
            KilnText.T("equipment_manager.select_or_drag_item_about");
        float room = last - reasonH - y;
        float bonusReserve = _bonuses.Length == 0 ? 0 : Math.Min(3.4f * f, room * .56f);
        if (info.Length > 0)
        {
            var body = new UiRect(d.X, y, d.Width, room - bonusReserve);
            y += Wrapped(ui, info, body, f * 1.08f, Ink) + .65f * f;
        }
        if (_bonuses.Length > 0 && last - reasonH - y >= 2.35f * f)
        {
            Text(ui, KilnText.T("equipment_manager.heading_item_type_bonuses"), new(d.X, y, d.Width, 1.3f * f), .85f * f, Gold);
            y += 1.3f * f;
            Wrapped(ui, _bonuses, new(d.X, y, d.Width, last - reasonH - y), f, Ink);
        }
        if (reasonH > 0)
            Wrapped(ui, reason, new(d.X, last - reasonH, d.Width, reasonH), .95f * f,
                note.Length > 0 || blocked ? Warn : Quiet, center: true);
        bool enabled = writable && (choice >= 0 ? !equipped : equipped || _packCount > 0);
        string action = choice >= 0 ? KilnText.T("equipment_manager.equip") : equipped ? KilnText.T("equipment_manager.unequip") : KilnText.T("equipment_manager.select_item");
        EquipmentArt.Button(ui, l.Action, action, hit.Area == Zone.Action, enabled,
            f * 1.16f, _left && _origin.Area == Zone.Action && hit.Area == Zone.Action, pad && enabled);
    }

    // Measure and paint with exactly the same wrap width. The action and
    // current refusal retain their space even for a very long translation.
    private static float Wrapped(UiDraw ui, string text, UiRect bounds, float font, Color tint, bool center = false, bool strong = false)
    {
        float width = bounds.Width - 4;
        if (width <= 0 || bounds.Height < font) return 0;
        var size = EquipmentStyle.Measure(ui, text, font, width, strong);
        if (size.Width > width || size.Height > bounds.Height)
        {
            int lo = 0, hi = text.Length;
            while (lo + 1 < hi)
            {
                int n = (lo + hi) / 2;
                var end = char.IsHighSurrogate(text[n - 1]) ? n - 1 : n;
                var part = EquipmentStyle.Measure(ui, text[..end] + "...", font, width, strong);
                if (part.Width <= width && part.Height <= bounds.Height) lo = n;
                else hi = n;
            }
            if (lo > 0 && char.IsHighSurrogate(text[lo - 1])) lo--;
            text = text[..lo] + "...";
            size = EquipmentStyle.Measure(ui, text, font, width, strong);
        }
        if (size.Width > width || size.Height > bounds.Height) return 0;
        float y = bounds.Y + (center ? (bounds.Height - size.Height) / 2 : 0);
        EquipmentStyle.Text(ui, Layer, bounds.X + 1, MathF.Round(y), text, tint, font, strong, width);
        return size.Height;
    }

    private void Footer(UiDraw ui, UiRect r, float f, bool pad)
    {
        int n = _groups > 1 ? 4 : 3;
        float block = r.Width / n;
        for (int j = 0; j < n; j++)
        {
            int k = j == n - 1 ? 3 : j;
            bool hover = k == 3 && _hot.Area == Zone.Close;
            float side = MathF.Min(r.Height * .78f, 1.56f * f);
            float keyFont = f * .83f;
            string keys = pad ? PadHints[k] : KeyHints[k];
            float keyWidth = MathF.Max(pad && k == 2 ? 2 * side : side, EquipmentStyle.Measure(ui, keys, keyFont, 0).Width + f * .8f);
            float gap = f * .54f;
            float wordWidth = Math.Min(block - f - keyWidth - gap, EquipmentStyle.Measure(ui, KilnText.T(WordKeys[k]), f, 0).Width + 5);
            float x = r.X + j * block + (block - keyWidth - gap - wordWidth) / 2;
            float y = r.Y + (r.Height - side) / 2;
            bool glyph = false;
            if (pad && EquipmentArt.PreviewIcon == null)
            {
                float span = k == 2 ? 2 * side : side;
                float start = x + (keyWidth - span) / 2;
                var art = UiGameLook.PadGlyph(UiPadFamily.Current, Buttons[k]);
                var other = k == 2 ? UiGameLook.PadGlyph(UiPadFamily.Current, UiPadButton.TriggerRight) : null;
                if (art is { State: UiArtState.Ready } && (k != 2 || other is { State: UiArtState.Ready }))
                {
                    glyph = ui.NineSlice(art, start, y, start + side, y + side);
                    if (glyph && other != null)
                        glyph = ui.NineSlice(other, start + side, y, start + span, y + side);
                }
            }
            if (!glyph)
            {
                var key = new UiRect(x, y, keyWidth, side);
                float radius = pad ? side / 2 : side * .18f;
                ui.DrawRect(Layer, x, y, x + keyWidth, y + side, EquipmentStyle.Keycap, radius);
                Text(ui, keys, key, keyFont, EquipmentStyle.KeyInk, true);
            }
            var label = new UiRect(x + keyWidth + gap, r.Y, wordWidth, r.Height);
            var word = KilnText.T(WordKeys[k]);
            // Protect only the glyphs over bright gameplay. No label plates.
            float edge = Math.Clamp(f * .065f, 1, 3);
            var shadow = EquipmentStyle.Night.WithAlpha(215);
            Text(ui, word, label with { X = label.X - edge }, f, shadow);
            Text(ui, word, label with { X = label.X + edge }, f, shadow);
            Text(ui, word, label with { Y = label.Y - edge }, f, shadow);
            Text(ui, word, label with { Y = label.Y + edge }, f, shadow);
            Text(ui, word, label, f, hover ? EquipmentStyle.Ivory : Ink);
        }
    }

    private static readonly UiPadButton[] Buttons = [UiPadButton.FaceTop, UiPadButton.FaceBottom, UiPadButton.TriggerLeft, UiPadButton.FaceRight];
    private static readonly string[] WordKeys = ["equipment_manager.switch_grid", "equipment_manager.confirm",
        "equipment_manager.category", "equipment_manager.close"];
    private static readonly string[] PadHints = ["Y", "A", "LT / RT", "B"];
    private static readonly string[] KeyHints = ["Tab", "Enter", "PgUp / PgDn", "Esc"];
}
