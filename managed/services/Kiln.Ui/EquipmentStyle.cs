// SPDX-License-Identifier: MIT
namespace Kiln;

// One colour and type vocabulary for both the launcher and the manager.
// All measurements and positions are in screen pixels, including the optional fallback stroke.
internal static class EquipmentStyle
{
    internal static readonly Color Ink = new(255, 251, 236);
    internal static readonly Color Ivory = new(255, 244, 199);
    internal static readonly Color Quiet = new(203, 205, 215);
    internal static readonly Color Silver = new(187, 189, 201);
    internal static readonly Color Active = Color.White;
    internal static readonly Color Inactive = new(168, 169, 183);
    internal static readonly Color Keycap = Color.White;
    internal static readonly Color KeyInk = new(14, 16, 25);
    internal static readonly Color PanelBlue = new(49, 49, 74, 199);
    internal static readonly Color Night = new(17, 19, 34);
    internal static readonly Color Gold = new(230, 198, 127);
    internal static readonly Color Light = new(255, 236, 169);
    internal static readonly Color Sky = new(167, 213, 237);
    internal static readonly Color Good = new(168, 225, 190);
    internal static readonly Color Warn = new(255, 191, 147);

    // A partial host can expose a layout table without the optional font slots.
    // Never push unless we can also restore the caller's face.
    private static unsafe UiDraw.FontChoice Face(UiDraw ui, bool strong, out bool reinforce)
    {
        reinforce = false;
        var table = UiNative.T4;
        if (table == null || table->PushFont == null || table->PopFont == null) return default;
        if (strong)
        {
            var bold = ui.Font(UiFont.GameBold);
            if (bold.Pushed)
            {
                reinforce = false;
                return bold;
            }
        }
        var regular = ui.Font(UiFont.Game);
        reinforce = strong && regular.Pushed;
        return regular;
    }

    // Keep the same line breaks in layout and paint. Only the missing-bold fallback
    // needs a pixel of extra ink. Do not widen tiny key labels or their counters.
    private static float Stroke(bool reinforce, string text, float size, float wrap) =>
        reinforce && text.Length > 0 && size >= 12 && (wrap <= 0 || wrap > 1) ? 1 : 0;

    internal static (float Width, float Height) Measure(UiDraw ui, string text, float size,
        float wrap = 0, bool strong = true)
    {
        using var face = Face(ui, strong, out bool reinforce);
        float edge = Stroke(reinforce, text, size, wrap);
        var m = ui.MeasureText(text, size, MathF.Max(0, wrap - edge));
        return (m.Width + edge, m.Height);
    }

    internal static void Text(UiDraw ui, UiLayer layer, float x, float y, string text, Color color,
        float size, bool strong = true, float wrap = 0)
    {
        using var face = Face(ui, strong, out bool reinforce);
        float edge = Stroke(reinforce, text, size, wrap);
        float width = MathF.Max(0, wrap - edge);
        if (reinforce)
        {
            // Small text gets denser antialiasing on the original baseline.
            byte opacity = (byte)(color.A * (size < 17 ? .52f : .78f));
            ui.DrawText(layer, x + edge, y, text, color.WithAlpha(opacity), size, width);
        }
        ui.DrawText(layer, x, y, text, color, size, width);
    }
}
