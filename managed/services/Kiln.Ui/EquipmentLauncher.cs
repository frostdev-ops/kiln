// SPDX-License-Identifier: MIT
namespace Kiln;

// A single Kiln Keys action. The manager sets availability from its current owner/view checks
// and independently rechecks them before opening. Neither a menu observation nor a close
// request grants input ownership.
internal sealed class EquipmentLauncher : IDisposable
{
    internal const string Id = "kiln.equipment";
    private readonly Action _request;
    private readonly KeyBinding? _binding;
    private volatile bool _available;

    internal EquipmentLauncher(Action request)
    {
        _request = request;
        if (KeyBindings.Find(Id) != null) return; // never take over another registration
        _binding = KeyBindings.Register(Id, "F8", Request, KilnText.T("equipment_manager.open_equipment"));
        Words();
        KilnText.Changed += Words;
    }

    // The Keys page in Kiln's language.
    private void Words()
    {
        if (_binding is not { } binding) return;
        binding.Description = KilnText.T("equipment_manager.open_equipment");
        binding.Help = KilnText.T("equipment_manager.key_help");
    }

    internal void SetAvailable(bool available) => _available = available;
    internal bool IsDown => _binding?.IsDown == true;

    private void Request()
    {
        if (_available && _binding is { Disposed: false } && Gameplay()) _request();
    }

    public void Dispose()
    {
        _available = false;
        KilnText.Changed -= Words;
        _binding?.Dispose();
    }

    // HudScreen is the opener, not necessarily the selected tab. Accept only positive evidence
    // of the plain HUD. The lifecycle must also confirm no menu in the current map state.
    private static bool Gameplay()
    {
        if (!UiNative.HasGameUi || Ui.MenuOpen || UiNative.ModKeysBlocked()) return false;
        var screen = Ui.Screens.Current;
        return NavigationVisit.PlayHud(screen) && EquipmentOverlayHost.TryReadClearFrame(out var popupFrame) &&
            popupFrame + 1 >= screen.Frame && popupFrame <= screen.Frame + 1;
    }

    internal static bool IsBinding(KeyBinding b) => b.Id == Id && b.OnPress?.Target is EquipmentLauncher;

    // UiEngine calls this only for a matching down event, before Hold, consumption and pad
    // dispatch. Releases still use its normal physical-key tracking after a rebind or close.
    internal static bool AllowPress(KeyBinding b, uint vk, uint scan, KeyMods mods, bool captured)
    {
        if (!IsBinding(b)) return true;
        return !captured && b.OnPress?.Target is EquipmentLauncher { _available: true } launcher &&
            ReferenceEquals(launcher._binding, b) && Gameplay() &&
            Usable(b, new KeyChord(vk, mods), scan);
    }

    // Reserve menu navigation and Back. There is no supported query for all of the player's
    // vanilla bindings. Do not claim a controller shortcut until the player picks a chord.
    private static readonly uint PadX = KeyChord.Parse("Pad:X").VirtualKey;
    private static readonly uint PadY = KeyChord.Parse("Pad:Y").VirtualKey;
    internal static bool Supported(KeyChord key) => key.IsPad
        ? key.Mods is KeyMods.PadLS or KeyMods.PadRS && (key.VirtualKey == PadX || key.VirtualKey == PadY)
        : (key.VirtualKey is >= 0x70 and <= 0x87 && key.Mods is KeyMods.None or KeyMods.Ctrl or KeyMods.Shift)
          || (key.Mods == KeyMods.None && key.VirtualKey == MouseKeys.Mouse5)
          || (key.Mods == KeyMods.Ctrl && key.VirtualKey is >= 'A' and <= 'Z');

    // Check the *actual* chord at use time, including late registrations, extra assignment
    // slots, held-modifier bindings and the Kiln menu. A clash on one device spares the other.
    private static bool Usable(KeyBinding b, KeyChord key, uint scan)
    {
        if (!Supported(key) || KeyBindings.MenuKey == key || UiInventoryBridge.HasSlotBinding(key)) return false;
        var pad = key.IsPad;
        var others = KeyBindings.All;
        for (var i = 0; i < others.Count; i++)
        {
            var other = others[i];
            if (ReferenceEquals(other, b) || other.Disposed || !other.Enabled || other.WindowOnly) continue;
            if (other.Matches(key.VirtualKey, scan, key.Mods, pad)) return false;
            if (pad && other.Matches(key.Mods == KeyMods.PadLS ? PadKeys.LS : PadKeys.RS, 0, KeyMods.None, true))
                return false;
        }
        return true;
    }

    internal static bool CanSignal(KeyBinding b, KeyChord key, uint scan) =>
        b is { Disposed: false, Enabled: true } && b.OnPress?.Target is EquipmentLauncher launcher &&
        ReferenceEquals(launcher._binding, b) && b.Keys.On(key.IsPad) == key && Usable(b, key, scan);

    // Display only an assigned chord that remains usable on the active device.
    internal string Prompt(bool pad)
    {
        if (_binding is not { Disposed: false, Enabled: true } b) return "";
        var key = b.Keys.On(pad);
        return !Usable(b, key, 0) ? "" : pad ? key.ToString()[PadKeys.Prefix.Length..] : KeyLayout.Show(key);
    }

    internal readonly record struct Box(float X, float Y, float W, float H)
    {
        internal float Right => X + W;
        internal float Bottom => Y + H;
        internal bool Contains(float x, float y) => x >= X && x < Right && y >= Y && y < Bottom;
    }

    internal readonly record struct Placement(Box Bounds, Box Caption, Box Key, bool Stacked)
    {
        internal EquipmentOverlayArt.Metrics Overlay { get; init; }
    }

    // All values are in display pixels. Callers must supply the rightmost native control edge
    // (including Next), the safe-area edge and the actual top and divider, all in the same frame.
    // Prefer an inline prompt, then stack it. Never scale the caption below its measured size.
    internal static Placement? Layout(float width, float height, float nextPromptRight, float safeRight,
        float top, float dividerY, float scale, (float Width, float Height) label, (float Width, float Height) key)
    {
        if (!(float.IsFinite(width) && float.IsFinite(height) && width > 0 && height > 0 &&
              nextPromptRight > 0 && safeRight <= width && safeRight > nextPromptRight &&
              top >= 0 && dividerY <= height && dividerY > top && scale > 0 &&
              label.Width > 0 && label.Height > 0 && key.Width > 0 && key.Height > 0)) return null;
        float u = MathF.Max(1, MathF.Ceiling(scale * 2));
        float left = MathF.Ceiling(nextPromptRight + 5 * u), right = MathF.Floor(safeRight - 2 * u);
        float y0 = MathF.Ceiling(top + 2 * u), y1 = MathF.Floor(dividerY - 2 * u);
        float lw = MathF.Ceiling(label.Width), lh = MathF.Ceiling(label.Height);
        float kw = MathF.Ceiling(key.Width) + 6 * u, kh = MathF.Ceiling(key.Height) + 3 * u;
        float available = right - left, row = lw + kw + 12 * u;
        bool stack = row > available;
        float w = stack ? MathF.Max(lw, kw) + 8 * u : row;
        float h = MathF.Max(20 * u, (stack ? kh + lh + 2 * u : MathF.Max(lh, kh)) + 6 * u);
        if (!(w <= available && h <= y1 - y0)) return null;
        float x = right - w, y = MathF.Floor((y0 + y1 - h) * .5f);
        var bounds = new Box(x, y, w, h);
        var cap = new Box(stack ? MathF.Floor(x + (w - lw) * .5f) : x + 4 * u,
            MathF.Floor(y + (h - lh + (stack ? kh + 2 * u : 0)) * .5f), lw, lh);
        var badge = new Box(stack ? MathF.Floor(x + (w - kw) * .5f) : right - kw - 4 * u,
            MathF.Floor(y + (h - kh - (stack ? lh + 2 * u : 0)) * .5f), kw, kh);
        return new Placement(bounds, cap, badge, stack);
    }

    // Press and release inside the same continuously eligible target, after a neutral frame.
    // A caller must already own the gesture. Observing a native click is never sufficient.
    internal struct Gesture
    {
        private Placement? _target;
        private bool _held, _armed;
        internal bool Update(Placement? target, bool owned, bool down, float x, float y)
        {
            if (!owned || target is not { } p) { this = default; return false; }
            bool inside = p.Bounds.Contains(x, y);
            if (_target != p) { _target = p; _held = down; _armed = false; return false; }
            if (!inside) _armed = false;
            if (down && !_held) _armed = inside;
            bool fire = !down && _held && _armed && inside;
            _held = down;
            if (!down) _armed = false;
            return fire;
        }
    }

    // Kiln's own shell supplies the exact space available for its inline action.
    // The separate Play launcher uses EquipmentOverlayArt with a viewport anchor.
    internal static Placement? DrawInStrip(UiDraw ui, float nextPromptRight, float safeRight, float top, float dividerY,
        string label, string prompt, bool pad, bool focused)
    {
        if (!ui.HasLayout || string.IsNullOrWhiteSpace(label) || string.IsNullOrWhiteSpace(prompt)) return null;
        float s = ui.Scale;
        float font = MathF.Max(20 * s, ui.Cursor.FontSize);
        float small = MathF.Max(14 * s, font * .76f);
        var text = ui.MeasureText(label, font, 0);
        var hint = ui.MeasureText(prompt, small, 0);
        UiGameArt? stick = null, face = null;
        if (pad && KeyChord.TryParse(PadKeys.Prefix + prompt, out var chord) && Supported(chord))
        {
            stick = UiGameLook.PadGlyph(UiPadFamily.Current,
                chord.Mods == KeyMods.PadLS ? UiPadButton.LeftStickPress : UiPadButton.RightStickPress);
            face = UiGameLook.PadGlyph(UiPadFamily.Current,
                chord.VirtualKey == PadX ? UiPadButton.FaceLeft : UiPadButton.FaceTop);
        }
        float glyph = MathF.Ceiling(font * 1.2f);
        var plus = pad ? ui.MeasureText("+", small, 0) : default;
        float gap = MathF.Max(small, plus.Width + 2 * s);
        var slot = pad ? (MathF.Max(hint.Width, 2 * glyph + gap), MathF.Max(MathF.Max(hint.Height, plus.Height), glyph)) : hint;
        var layout = Layout(ui.Width, ui.Height, nextPromptRight, safeRight, top, dividerY, s, text, slot);
        if (layout is not { } plan) return null;

        var (box, caption, key, _) = plan;
        bool hot = focused || (!pad && ui.Pointer is { } p && box.Contains(p.X, p.Y));
        var ink = hot ? GameColors.GoldBright : GameColors.Text;
        var trim = hot ? GameColors.GoldBright : GameColors.Gold;
        float unit = MathF.Max(1, s);
        const UiLayer layer = UiLayer.Window;
        if (hot)
        {
            var glow = UiGameLook.Art(UiArt.TabGlow);
            if (glow == null || !ui.NineSlice(glow, box.X, box.Y, box.Right, box.Bottom))
            {
                for (int i = 0; i < 10; i++)
                {
                    float inset = box.W * i * .042f;
                    ui.DrawRect(layer, box.X + inset, box.Y + box.H * i * .054f,
                        box.Right - inset, box.Bottom, trim.WithAlpha(7), 3 * unit);
                }
            }
            ui.DrawRect(layer, box.X + box.W * .18f, box.Bottom - unit, box.Right - box.W * .18f, box.Bottom, trim);
        }
        ui.DrawText(layer, caption.X, caption.Y + unit, label, GameColors.Night, font);
        ui.DrawText(layer, caption.X, caption.Y, label, ink, font);
        float cx = key.X + key.W * .5f, cy = key.Y + key.H * .5f;
        if (stick is { State: UiArtState.Ready } && face is { State: UiArtState.Ready })
        {
            ui.NineSlice(stick, cx - gap / 2 - glyph, cy - glyph / 2, cx - gap / 2, cy + glyph / 2);
            ui.NineSlice(face, cx + gap / 2, cy - glyph / 2, cx + gap / 2 + glyph, cy + glyph / 2);
            ui.DrawText(layer, cx - plus.Width / 2, cy - plus.Height / 2, "+", trim, small);
        }
        else
        {
            float round = pad ? key.H * .5f : 3 * s;
            ui.DrawRect(layer, key.X, key.Y, key.Right, key.Bottom, GameColors.Night.WithAlpha(170), round);
            ui.DrawRect(layer, key.X, key.Y, key.Right, key.Bottom, trim.WithAlpha(195), round, unit);
            ui.DrawText(layer, MathF.Round(cx - hint.Width / 2), MathF.Round(cy - hint.Height / 2), prompt,
                ink, small);
        }
        return plan;
    }
}
