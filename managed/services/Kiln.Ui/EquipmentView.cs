// SPDX-License-Identifier: MIT
namespace Kiln;

// Visit-local presentation. Group slices and the choice index list refer directly
// to the owner's immutable sheet. Never join an item to a native inventory cell.
internal sealed partial class EquipmentView
{
    internal Func<EquipmentSheet, int, int, Func<bool>, bool> SubmitMove = EquipmentMoves.Submit;
    private EquipmentSheet? _sheet;
    private int _slot, _group, _start, _end, _groups, _packCount, _choice = -1;
    private readonly int[] _choices = new int[EquipmentSheet.MaxPack];
    private int _slotRow, _packRow;
    private string _note = "";
    private string? _openAt;
    internal int Slot => _slot;
    internal int Choice => _choice < 0 ? -1 : _choices[_choice];
    internal int Matching => _packCount;
    internal int GroupSize => _end - _start;
    internal int Groups => _groups;

    // The slot (by its full id) to start at. One that is not in the sheet: the first slot, as always.
    internal void OpenAt(string? slot) => _openAt = slot;

    internal bool Bind(EquipmentSheet sheet)
    {
        if (ReferenceEquals(_sheet, sheet)) return false;
        var old = _openAt ?? _sheet?.Slots.ElementAtOrDefault(_slot)?.FullId;
        _openAt = null;
        _sheet = sheet;
        _slotRow = _group = _groups = _slot = 0;
        _choice = -1;
        _note = "";
        ResetGesture();
        if (sheet.Slots.Length == 0) { _start = _end = _packCount = 0; return true; }
        string? group = null;
        for (int i = 0; i < sheet.Slots.Length; i++)
        {
            var s = sheet.Slots[i];
            if (group != s.Group) { group = s.Group; _groups++; }
            if (s.FullId == old) { _slot = i; _group = _groups - 1; }
        }
        SelectSlot(_slot);
        return true;
    }

    private void SelectSlot(int index)
    {
        var sheet = _sheet!;
        _start = _slot = index;
        _end = index + 1;
        var group = sheet.Slots[index].Group;
        while (_start > 0 && sheet.Slots[_start - 1].Group == group) _start--;
        while (_end < sheet.Slots.Length && sheet.Slots[_end].Group == group) _end++;
        _packCount = _packRow = 0;
        _choice = -1;
        _note = "";
        for (int j = 0; j < sheet.Pack.Length; j++)
            if ((sheet.Pack[j].Fits & (1u << index)) != 0) _choices[_packCount++] = j;
    }

    internal void ChangeGroup(int dir)
    {
        if (_groups < 2) return;
        var n = _sheet!.Slots.Length;
        _group = (_group + dir + _groups) % _groups;
        _slotRow = 0;
        int next = dir > 0 ? _end % n : (_start - 1 + n) % n;
        while (next > 0 && _sheet.Slots[next - 1].Group == _sheet.Slots[next].Group) next--;
        SelectSlot(next);
    }

    internal void FocusPack(bool pack)
    {
        _choice = pack && _packCount > 0 ? 0 : -1;
        _note = "";
    }

    internal void Move(int dx, int dy, EquipmentPageLayout l)
    {
        _note = "";
        if (_choice >= 0)
            _choice = EquipmentPageLayout.Step(_choice, _packCount, l.PackColumns, dx, dy);
        else
        {
            var next = _start + EquipmentPageLayout.Step(_slot - _start, GroupSize, l.SlotColumns, dx, dy);
            if (next != _slot) SelectSlot(next);
        }
    }

    internal void Reveal(EquipmentPageLayout l)
    {
        _slotRow = EquipmentPageLayout.Reveal(_slotRow, _slot - _start, l.SlotColumns, l.SlotRows, GroupSize);
        _packRow = EquipmentPageLayout.Reveal(_packRow, _choice, l.PackColumns, l.PackRows, _packCount);
    }

    internal enum Zone { None, Slot, Pack, GroupPrev, GroupNext, SlotPrev, SlotNext, PackPrev, PackNext, Action, ReturnArea, Close }
    internal readonly record struct Hit(Zone Area, int Index = -1);
    private Hit _origin;
    private bool _left, _right, _armed, _a;
    private EquipmentPageLayout _layout;
    private bool _pad, _writable, _connected;
    private ulong _deviceFrame;
    internal EquipmentInputMonitor? Observer { get; set; }
    private (long Time, Hit Target, bool Right, System.Numerics.Vector2? At)? _lastActionClick;
    internal void ResetGesture()
    {
        _armed = false;
        _origin = default;
        _left = _right = _a = false;
    }

    // A press cannot survive a refresh, reflow, device switch or interruption.
    internal (Hit Start, Hit End, bool Right) Gesture(Hit target, bool left, bool right, bool allowed)
    {
        if (!allowed || (left && right)) { ResetGesture(); return default; }
        if (!_armed) { _armed = !left && !right; return default; }
        if ((_left && right) || (_right && left)) { ResetGesture(); return default; }
        // Only left item drags may leave their starting control. A right
        // drag or a cancelled button press stays cancelled on re-entry.
        if ((_right || (_left && _origin.Area is not (Zone.Slot or Zone.Pack))) && target != _origin)
        {
            ResetGesture();
            return default;
        }
        if ((_left || _right) && !left && !right)
        {
            var result = (_origin, target, _right);
            _origin = default;
            _left = _right = false;
            return result;
        }
        if ((left || right) && !_left && !_right) _origin = target;
        (_left, _right) = (left, right);
        return default;
    }

    private void Page(bool pack, int direction, EquipmentPageLayout l)
    {
        var step = pack ? l.PackColumns * l.PackRows : l.SlotColumns * l.SlotRows;
        if (pack && _packCount != 0)
            _choice = Math.Clamp(Math.Max(0, _choice) + step * direction, 0, _packCount - 1);
        if (!pack) SelectSlot(Math.Clamp(_slot + step * direction, _start, _end - 1));
        _note = "";
    }

    internal void Act(Hit start, Hit end, bool right, EquipmentPageLayout l, bool writable, Func<bool> canAct)
    {
        if (start.Area == Zone.None || (right && start != end)) return;
        if (start == end)
        {
            switch (start.Area)
            {
                case Zone.Slot:
                    SelectSlot(start.Index);
                    if (right && !_sheet!.Slots[_slot].Item.IsNone) Submit(_slot, -1);
                    break;
                case Zone.Pack:
                    _choice = start.Index;
                    _note = "";
                    if (right) Submit(_slot, Choice);
                    break;
                case Zone.Action:
                    if (!right)
                    {
                        if (_choice < 0 && _sheet!.Slots[_slot].Item.IsNone) FocusPack(true);
                        else Submit(_slot, Choice);
                    }
                    break;
                case Zone.GroupPrev: ChangeGroup(-1); break;
                case Zone.GroupNext: ChangeGroup(1); break;
                case Zone.SlotPrev: Page(false, -1, l); break;
                case Zone.SlotNext: Page(false, 1, l); break;
                case Zone.PackPrev: Page(true, -1, l); break;
                case Zone.PackNext: Page(true, 1, l); break;
            }
        }
        else if (start.Area == Zone.Pack && end.Area == Zone.Slot)
            Submit(end.Index, _choices[start.Index]);
        else if (start.Area == Zone.Slot && end.Area is Zone.Pack or Zone.ReturnArea)
            Submit(start.Index, -1);

        void Submit(int slot, int choice)
        {
            if (!writable) return;
            var sheet = _sheet!;
            if (!sheet.Allows(slot, choice))
            {
                _note = choice < 0 ? KilnText.T("equipment_manager.slot_empty") : !sheet.Slots[slot].Item.IsNone
                    ? KilnText.T("equipment_manager.unequip_first") : KilnText.T("equipment_manager.does_not_fit");
                return;
            }
            _note = "";
            SubmitMove(sheet, slot, choice, canAct);
        }
    }

    private void Input(UiDraw ui, EquipmentPageLayout l, Hit hit, bool pad, bool active, bool writable, Func<bool> canAct)
    {
        var input = UiWidgets.Input;
        if (_layout != l || _pad != pad || _writable != writable || _connected != input.PadConnected ||
            _deviceFrame != input.DeviceFrame || Observer?.Changed == true)
        {
            _writable = writable;
            _layout = l;
            _pad = pad;
            _connected = input.PadConnected;
            _deviceFrame = input.DeviceFrame;
            ResetGesture();
        }
        bool left = ui.ButtonHeld(), right = ui.ButtonHeld(UiMouseButton.Right);
        bool pointer = left || right || _left || _right;
        // Alt+Tab and Win+Shift+S can arrive before the focus loss. Check
        // modifiers, capture and live input even on the mouse release frame.
        if (!ui.Capturing || !input.Live || input.TextActive || ui.HeldMods != 0 ||
            Observer?.Interrupted == true || ui.ButtonHeld(UiMouseButton.Middle) ||
            (pad && !input.PadConnected) || (!pad && input.PadHeld != 0) ||
            (pointer && (pad || UiNative.IsWindowHovered() != true || (Observer != null && ui.Pointer == null))))
        {
            ResetGesture();
            return;
        }
        bool Key(UiKey k) => ui.KeyPressed(k, repeat: false, claim: true);
        bool enter = Key(UiKey.Enter);
        bool down = (input.PadHeld & PadButtons.A) != 0;
        if (!active)
        {
            ResetGesture();
            // The navigation host consumes its first neutral frame. Let the
            // same fresh sample prime the body without dispatching anything.
            _armed = !pointer && !enter && Observer?.NeutralAt(ui.FrameNumber) == true;
            return;
        }
        if ((pointer && enter) || (down && (enter || input.PadHeld != PadButtons.A)))
        {
            ResetGesture();
            return;
        }
        // Never submit on the arming frame, including an Enter edge
        // coincident with a sheet refresh, display change or new device.
        // Standalone navigation may still step between differently sized
        // categories with consecutive trigger edges.
        if (!_armed)
        {
            _armed = !pointer && !enter && input.PadHeld == 0 && Observer?.Neutral != false;
            if (!_armed || Observer != null) return;
        }
        bool wasA = _a;
        var press = Gesture(hit, left, right, active);
        _a = down;
        if (!_armed) return;
        if (pointer)
        {
            if (press.Start.Area == Zone.Close && press.Start == press.End && !press.Right) { ui.CloseScreen(); return; }
            // A fast refresh can change Equip into Unequip or move another
            // item under a right click. Keep this guard across Bind().
            if (press.Start == press.End && (press.Start.Area == Zone.Action ||
                (press.Right && press.Start.Area is Zone.Slot or Zone.Pack)))
            {
                var now = Environment.TickCount64;
                // A refusal or publication may reset paging and put a different
                // source under the very same physical click. Guard both identities.
                var at = ui.Pointer;
                float slop = 8 * Math.Max(1, ui.Scale);
                bool duplicate = _lastActionClick is { } prior && prior.Right == press.Right &&
                    now - prior.Time <= PageMods.DoubleClickMs && (prior.Target == press.Start ||
                        (prior.At is { } before && at is { } after &&
                         System.Numerics.Vector2.DistanceSquared(before, after) <= slop * slop));
                _lastActionClick = (now, press.Start, press.Right, at);
                if (duplicate) return;
            }
            else if (press.Start.Area != Zone.None) _lastActionClick = null;
            if (press.Start.Area != Zone.None) Act(press.Start, press.End, press.Right, l, writable, canAct);
            return;
        }
        if (!pad && Observer is { Wheel: not 0 } observer)
        {
            if (UiNative.IsWindowHovered() != true) return;
            if (Inside(l.Pack, ui.Pointer) && _packCount > l.PackColumns * l.PackRows) Page(true, observer.Wheel, l);
            else if (Inside(l.Slots, ui.Pointer) && GroupSize > l.SlotColumns * l.SlotRows) Page(false, observer.Wheel, l);
            return;
        }
        if (Key(pad ? UiKey.GamepadY : UiKey.Tab)) FocusPack(_choice < 0);
        else if (Key(pad ? UiKey.GamepadLT : UiKey.PageUp)) ChangeGroup(-1);
        else if (Key(pad ? UiKey.GamepadRT : UiKey.PageDown)) ChangeGroup(1);
        else if (Key(pad ? UiKey.GamepadDpadUp : UiKey.Up)) Move(0, -1, l);
        else if (Key(pad ? UiKey.GamepadDpadDown : UiKey.Down)) Move(0, 1, l);
        else if (Key(pad ? UiKey.GamepadDpadLeft : UiKey.Left)) Move(-1, 0, l);
        else if (Key(pad ? UiKey.GamepadDpadRight : UiKey.Right)) Move(1, 0, l);
        else if (pad ? down && !wasA : enter)
            Act(new(Zone.Action), new(Zone.Action), false, l, writable, canAct);
    }
}
