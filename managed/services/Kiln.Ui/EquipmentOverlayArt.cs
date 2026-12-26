// SPDX-License-Identifier: MIT
using Box = Kiln.EquipmentLauncher.Box;
using Placement = Kiln.EquipmentLauncher.Placement;

namespace Kiln;

// A viewport-relative sibling of the Play controls. No game widget traversal,
// click handling, window creation or ownership decisions belong in the painter.
internal static class EquipmentOverlayArt
{
    // The input window is deliberately smaller than the bloom. Keep all paint
    // on the same list so illumination never washes over the caption or chord.
    private const UiLayer Layer = UiLayer.Foreground;
    private static readonly Color Ink = EquipmentStyle.KeyInk;
    private static readonly Color Shadow = new(8, 13, 26, 194);

    // Only values live across frames in Gesture. Glyph readiness never moves the
    // target. A change of binding invalidates a held press even at the same size.
    internal readonly record struct Metrics(float Font, float Small, float Unit, bool Compact,
        string Label, string Prompt, bool Pad, (float Width, float Height) Hint,
        (float Width, float Height) Plus, float Glyph);

    internal static Placement? Layout(UiDraw ui, string label, string prompt, bool pad, UiScaleInfo game = default)
    {
        float width = ui.Width, height = ui.Height;
        if (!ui.HasLayout || string.IsNullOrWhiteSpace(label) ||
            !(float.IsFinite(width) && float.IsFinite(height) && width > 0 && height > 0)) return null;

        // Fit the 1080p design to the limiting axis. DPI / look scale already
        // includes some screen scaling, so do not multiply both scales together.
        float fit = MathF.Min(width / 1920, height / 1080);
        float look = ui.Scale;
        if (!float.IsFinite(look) || look <= 0) return null;
        float unit = Math.Clamp(look, .95f * fit, 1.10f * fit);
        // In the reference header the launcher capitals start four pixels below
        // Backpack. Enlarge the label alone, leaving scale, chord and icon
        // independent of this optical correction.
        unit = Math.Clamp(NavigationHeader.CaptionSize * unit, 13, MathF.Max(13, 26 * fit)) / NavigationHeader.CaptionSize;
        float font = 24 * unit;
        float small = MathF.Max(10, NavigationHeader.ShortcutSize * unit);
        var text = EquipmentStyle.Measure(ui, label, font);
        bool bound = !string.IsNullOrWhiteSpace(prompt);
        var hint = bound ? EquipmentStyle.Measure(ui, prompt, small) : default;
        var plus = bound && pad ? EquipmentStyle.Measure(ui, "+", small) : default;
        float glyph = bound && pad ? MathF.Ceiling(19.5f * unit) : 0;
        static bool Valid((float Width, float Height) m) =>
            m.Width > 0 && m.Height > 0 && float.IsFinite(m.Width) && float.IsFinite(m.Height);
        if (!Valid(text) || (bound && (!Valid(hint) || (pad && !Valid(plus))))) return null;

        // Keep the complete input surface inside the upper right lane. These
        // limits approximate the reference header, never the game's live bounds.
        // In the 2047-wide Character reference the E prompt ends about 585 canvas
        // units right of centre. Reserve another 25 units when the game enlarges UI.
        float pixel = game.FromGame && game.CanvasWidth > 0 ? width / game.CanvasWidth : fit;
        float left = MathF.Ceiling(MathF.Max(width * .84f, width / 2 + 610 * pixel));
        float right = MathF.Floor(width - 35 * fit);
        float top = MathF.Ceiling(3 * fit), bottom = MathF.Floor(73 * fit);
        float px = MathF.Ceiling(9 * unit), py = MathF.Ceiling(3 * unit);
        float icon = MathF.Ceiling(20 * unit);
        float lw = MathF.Ceiling(text.Width), lh = MathF.Ceiling(text.Height);
        bool compact = lw + 2 * px > right - left;  // a long word in the player's language: the icon instead
        if (compact) lw = lh = icon;
        float kw = 0, kh = 0;
        if (bound)
        {
            kh = MathF.Ceiling(MathF.Max(hint.Height + NavigationHeader.KeyHeightPadding * unit, MathF.Max(glyph, plus.Height)));
            kw = MathF.Ceiling(MathF.Max(kh, MathF.Max(hint.Width + NavigationHeader.KeyPadding * unit, 2 * glyph + plus.Width + 8 * unit)));
        }
        float gap = bound ? MathF.Max(MathF.Ceiling(3 * unit), MathF.Round(27.5f * fit - (kh + lh) / 2)) : 0;
        float w = MathF.Max(32, MathF.Max(lw, kw) + 2 * px);
        float h = MathF.Max(32, lh + gap + kh + 2 * py);
        if (!(w <= right - left && h <= bottom - top)) return null;

        float cx = width - 220 * fit;
        float cy = 55.5f * fit;
        float x = Math.Clamp(MathF.Round(cx - w / 2), left, right - w);
        float inset = MathF.Floor((h - lh - gap - kh) / 2);
        float y = Math.Clamp(MathF.Round(cy - lh / 2 - gap - kh - inset), top, bottom - h);
        float start = y + inset;
        var bounds = new Box(x, y, w, h);
        var caption = new Box(x + MathF.Round((w - lw) / 2), start + kh + gap, lw, lh);
        var badge = bound ? new Box(x + MathF.Round((w - kw) / 2), start, kw, kh) : default;
        return new Placement(bounds, caption, badge, true)
        {
            Overlay = new(font, small, unit, compact, label, prompt, pad, hint, plus, glyph)
        };
    }

    internal static void Draw(UiDraw ui, Placement plan, string label, string prompt, bool pad, bool hot)
    {
        var m = plan.Overlay;
        if (m.Label != label || m.Prompt != prompt || m.Pad != pad) return;
        var (_, caption, key, _) = plan;
        float u = m.Unit;
        Color ink = hot ? EquipmentStyle.Active : EquipmentStyle.Inactive;
        if (hot)
        {
            float divider = MathF.Min(ui.Width / 1920, ui.Height / 1080) * NavigationHeader.DividerY;
            NavigationHeader.Bloom(ui, Layer, caption.X + caption.W / 2, divider,
                caption.W + 38 * u, divider, false);
        }
        if (m.Compact) Helmet(ui, caption, ink);
        else
        {
            // Match the native capital baseline without moving the shortcut
            // or the configured anchor. Keep the ink inside the press target.
            float top = MathF.Max(key.Bottom, caption.Y - MathF.Round(1.25f * u));
            EquipmentStyle.Text(ui, Layer, caption.X, top, label, ink, m.Font);
        }
        if (key == default) return;
        float cx = key.X + key.W / 2, cy = key.Y + key.H / 2;
        if (pad && DrawChord(ui, prompt, cx, cy, m, Color.White)) return;

        // The textual alternative is the same assigned chord, including while
        // the player's controller family textures are still being loaded.
        NavigationHeader.KeyBackground(ui, Layer, key.X, key.Y, key.W, key.H);
        EquipmentStyle.Text(ui, Layer, MathF.Round(cx - m.Hint.Width / 2), MathF.Round(cy - m.Hint.Height / 2),
            prompt, Ink, m.Small);
    }

    private static bool DrawChord(UiDraw ui, string prompt, float cx, float cy, in Metrics m, Color ink)
    {
        // Canonical strings returned by EquipmentLauncher.Prompt for supported bindings.
        if (prompt is not ("LS+X" or "LS+Y" or "RS+X" or "RS+Y")) return false;
        var stick = UiGameLook.PadGlyph(UiPadFamily.Current,
            prompt[0] == 'L' ? UiPadButton.LeftStickPress : UiPadButton.RightStickPress);
        var face = UiGameLook.PadGlyph(UiPadFamily.Current,
            prompt[^1] == 'X' ? UiPadButton.FaceLeft : UiPadButton.FaceTop);
        if (stick is not { State: UiArtState.Ready } || face is not { State: UiArtState.Ready }) return false;
        float g = m.Glyph, half = m.Plus.Width / 2 + 2 * m.Unit;
        if (!ui.NineSlice(stick, cx - half - g, cy - g / 2, cx - half, cy + g / 2, layer: Layer) ||
            !ui.NineSlice(face, cx + half, cy - g / 2, cx + half + g, cy + g / 2, layer: Layer)) return false;
        EquipmentStyle.Text(ui, Layer, cx - m.Plus.Width / 2, cy - m.Plus.Height / 2, "+", ink, m.Small);
        return true;
    }

    // Domed helm with cheek plates, a dark visor and a central nose guard.
    private static void Helmet(UiDraw ui, Box b, Color ink)
    {
        float s = b.W / 20;
        void Part(float x, float y, float w, float h, float radius, Color c) =>
            ui.DrawRect(Layer, b.X + x * s, b.Y + y * s, b.X + (x + w) * s, b.Y + (y + h) * s, c, radius * s);
        Part(1, 0, 18, 20, 8, Shadow);
        Part(2, 1, 16, 16, 8, ink);
        Part(2, 9, 5, 10, 1, ink);
        Part(13, 9, 5, 10, 1, ink);
        Part(7, 10, 6, 10, 1, Ink);
        Part(4, 8, 12, 3, 1, Ink);
        Part(9, 7, 2, 8, 1, ink);
    }
}
