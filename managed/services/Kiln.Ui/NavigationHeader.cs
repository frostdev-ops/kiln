// SPDX-License-Identifier: MIT
// Managed navigation and the visual primitives shared with the native-menu launcher.
using static Kiln.EquipmentStyle;
namespace Kiln;

internal static class NavigationHeader
{
    private static readonly string[] LabelKeys =
        ["equipment_manager.heading_social", "equipment_manager.heading_world", "equipment_manager.heading_journal",
         "equipment_manager.heading_crafting", "equipment_manager.heading_backpack", "equipment_manager.heading_character",
         "equipment_manager.heading_equipment", "equipment_manager.heading_skills"];
    // Read at every draw: the player can change Kiln's language at any time.
    internal static string Label(NavigationPage page) => KilnText.T(LabelKeys[(int)page - 1]);
    internal static readonly UiKey[] Shortcuts =
        [UiKey.O, UiKey.M, UiKey.J, UiKey.V, UiKey.B, UiKey.N, default, UiKey.H];

    // These are local accelerators only while the manager owns keyboard input.
    // The stock game retains its own bindings everywhere else.
    internal static NavigationPage Pressed(UiDraw ui, NavigationPage selected, bool social)
    {
        if (ui.KeyPressed(UiKey.GamepadLB, claim: true)) return NavigationPages.Step(selected, false, social, true);
        if (ui.KeyPressed(UiKey.GamepadRB, claim: true)) return NavigationPages.Step(selected, true, social, true);
        if (ui.HeldMods != KeyMods.None) return NavigationPage.None;
        if (ui.KeyPressed(UiKey.Q, claim: true)) return NavigationPages.Step(selected, false, social, true);
        if (ui.KeyPressed(UiKey.E, claim: true)) return NavigationPages.Step(selected, true, social, true);
        for (var i = social ? 0 : 1; i < Shortcuts.Length; ++i)
            if (Shortcuts[i] != default && ui.KeyPressed(Shortcuts[i], claim: true)) return (NavigationPage)(i + 1);
        return NavigationPage.None;
    }

    private static readonly string[] Keys = ["O", "M", "J", "V", "B", "N", "", "H"];

    internal const float CaptionSize = 22, ShortcutSize = 15, DividerY = 77.5f;
    internal const float KeyPadding = 9, KeyHeightPadding = 3;
    [ThreadStatic] private static UiNineSliceOptions? _pattern;

    private static void Center(UiDraw ui, string text, float middle, float cy, float size, Color color)
    {
        var line = Measure(ui, text, size);
        Text(ui, UiLayer.Window, MathF.Round(middle - line.Width / 2), MathF.Round(cy - line.Height / 2), text, color, size);
    }

    internal static void KeyBackground(UiDraw ui, UiLayer layer, float x, float y, float w, float h)
    {
        // The game RoundedBox mask turns a wide chord into a pill. The stock
        // keycaps have a short corner radius independent of the label length.
        // kiln-game-value: not a game value: the corner radius of Kiln's own keycaps, a share of their height.
        ui.DrawRect(layer, x, y, x + w, y + h, Keycap, h * .16f);
    }

    // The native highlight fades horizontally and vertically from the rule.
    // Sample both gradients separately. Pairing each higher layer with the
    // next wider layer would recreate a visible outline around the caption.
    internal static void Bloom(UiDraw ui, UiLayer layer, float cx, float bottom, float width, float h, bool selected)
    {
        // Low alpha layers batch on the same ImGui draw list, with no texture
        // request or retained GPU resource. 17 and 44 are coprime, so each
        // horizontal sample occurs once. Bias the light down toward the rule.
        const int layers = 44;
        var tint = Ivory.WithAlpha(selected ? (byte)5 : (byte)4);
        for (int i = 0; i < layers; ++i)
        {
            float t = (i + .5f) / layers;
            float span = ((i * 17) % layers + .5f) / layers;
            float half = width * (.065f + 1.01f * span);
            float rise = h * (.025f + .96f * t * t);
            ui.DrawRect(layer, cx - half, bottom - rise, cx + half, bottom, tint, rise * .32f);
        }
    }

    private static void Band(UiDraw ui, float w, float unit)
    {
        const UiLayer layer = UiLayer.Window;
        // TabBand contains its own inset rule. Use a crop of PanelPattern so the
        // circles keep their aspect and only a single divider meets the glow.
        ui.DrawRect(layer, 0, 0, w, Bottom, new Color(40, 40, 61, 226));
        for (int i = 1; i <= 10; ++i)
            ui.DrawRect(layer, 0, Bottom * i / 11, w, Bottom, Silver.WithAlpha(4));
        if (UiGameLook.Art(UiArt.PanelPattern) is { State: UiArtState.Ready, Width: > 0, Height: > 0 } pattern)
        {
            int count = Math.Max(1, (int)MathF.Round(w / (700 * unit)));
            float tile = w / count;
            var source = ConfirmPanel.PatternCrop(tile, Bottom, Math.Max(tile, Bottom * pattern.Width / pattern.Height),
                pattern.Width, pattern.Height);
            if (_pattern?.Source != source) _pattern = new() { Stretch = true, Source = source };
            for (int i = 0; i < count; i++)
                ui.NineSlice(pattern, tile * i, 0, tile * (i + 1), Bottom, Silver.WithAlpha(37), layer, _pattern);
        }
        else
        {
            float r = Math.Min(36 * unit, Bottom / 2);
            for (float x = 150 * unit; x < w; x += 310 * unit)
                ui.DrawRect(layer, x - r, 0, x + r, 2 * r, Silver.WithAlpha(14), r, Math.Max(1, unit));
        }
        float edge = Math.Max(1, 1.6f * unit);
        ui.DrawRect(layer, 0, Bottom - edge, w, Bottom + edge, Gold.WithAlpha(147));
        if (UiGameLook.Art(UiArt.Separator) is { } trim)
            ui.NineSlice(trim, 0, Bottom - edge * 2, w, Bottom + edge * 2, Light);
    }

    // Body and hit regions use the same measured header. Switching input device only
    // changes prompts, never the row heights, captions or their targets.
    [ThreadStatic] internal static float Bottom;
    internal static float BodyFont(UiDraw ui) =>
        Math.Clamp(Math.Max(18 * ui.Scale, ui.Cursor.FontSize), 15, Math.Max(20, ui.Height / 36f));

    internal static NavigationPage Draw(UiDraw ui, bool pad, string? previewKey = null, string? previewPad = null,
        Func<NavigationPage, bool>? canRoute = null)
    {
        var pages = NavigationPages.Visible(social: false, equipment: true);
        var mappedKey = previewKey ?? EquipmentManager.Prompt(false);
        var mappedPad = previewPad ?? EquipmentManager.Prompt(true);
        float w = ui.Width, h = ui.Height;
        float fit = Math.Min(w / 1920, h / 1080);
        if (!(fit > 0 && float.IsFinite(fit))) throw new InvalidOperationException("Missing header viewport");
        float s = Math.Clamp(ui.Scale, .95f * fit, 1.1f * fit);
        float font = CaptionSize * s, gap = 3 * s, keySize = ShortcutSize * s;
        var button = Math.Max(50 * s, Measure(ui, "RB", keySize).Width + 10 * s);
        Span<float> widths = stackalloc float[8];
        Span<float> rows = stackalloc float[8];
        rows.Clear();
        Span<int> line = stackalloc int[8];
        int last = 0;
        float padX = 2.4f * font;
        float available = w * .96f - 2 * (button + gap);
        float textH = font, keyH = keySize;
        for (int i = 0; i < pages.Length; ++i)
        {
            int index = (int)pages[i] - 1;
            var t = Measure(ui, Label(pages[i]), font);
            var k = Measure(ui, Keys[index], keySize);
            if (pages[i] == NavigationPage.Equipment)
            {
                // Reserve both prompts even on a device change. Wide bindings are
                // omitted if the active device would need another header row.
                k.Width = Math.Min(t.Width, Math.Max(Measure(ui, mappedKey, keySize).Width,
                    Measure(ui, mappedPad, keySize).Width));
                k.Height = keySize;
            }
            textH = Math.Max(textH, t.Height);
            keyH = Math.Max(keyH, k.Height);
            float cell = widths[i] = MathF.Ceiling(Math.Max(t.Width, k.Width) + padX);
            if (cell > available) throw new InvalidOperationException("Equipment heading too wide");
            if (rows[last] > 0 && rows[last] + gap + cell > available) last++;
            line[i] = last;
            rows[last] += (rows[last] > 0 ? gap : 0) + cell;
        }
        float cellH = MathF.Ceiling(Math.Max(keyH + textH + 18 * s, DividerY * fit));
        Bottom = cellH * (last + 1);
        if (Bottom > h * .4f) throw new InvalidOperationException("Equipment header needs more room");
        Band(ui, w, fit);
        var hover = NavigationPage.None;
        var pointer = ui.Pointer;
        // Wide falloff can reach a neighbouring cell. Paint every highlight
        // first so neither a label nor a disabled heading gets tinted.
        Span<float> starts = stackalloc float[8];
        Span<bool> enabled = stackalloc bool[8];
        const NavigationPage current = NavigationPage.Equipment;
        float x = 0;
        for (int i = 0; i < pages.Length; ++i)
        {
            var p = pages[i];
            var y = line[i] * cellH;
            if (i == 0 || line[i] != line[i - 1]) x = (w - rows[line[i]]) / 2;
            starts[i] = x;
            enabled[i] = p == NavigationPage.Equipment || canRoute == null || canRoute(p);
            bool hot = enabled[i] && !pad && pointer is { } pt && Inside(pt.X, pt.Y, x, y, widths[i], cellH);
            if (hot) hover = p;
            if (p == current || hot) Bloom(ui, UiLayer.Window, x + widths[i] / 2, y + cellH, widths[i], cellH, p == current);
            x += widths[i] + gap;
        }
        var hotPage = hover;
        for (int i = 0; i < pages.Length; ++i)
        {
            var p = pages[i];
            int idx = (int)p - 1;
            float y = line[i] * cellH, cx = starts[i] + widths[i] / 2;
            bool availableHere = enabled[i];
            float center = y + cellH * (55.5f / DividerY);
            var key = p == NavigationPage.Equipment ? (pad ? mappedPad : mappedKey) : pad ? "" : Keys[idx];
            bool fits = availableHere && key.Length > 0 && Measure(ui, key, keySize).Width + KeyPadding * s <= widths[i];
            if (fits)
            {
                float ky = y + cellH * (28 / DividerY);
                if (!pad || !Chord(cx, ky, key)) Cap(cx, ky, key);
            }
            Center(ui, Label(p), cx, center, font, p == current || p == hotPage ? Active : availableHere ? Inactive : Inactive.WithAlpha(130));
            if (i == 0) Arrow(starts[i] - button - gap, center, false);
            if (i == pages.Length - 1) Arrow(starts[i] + widths[i] + gap, center, true);
        }
        return hover;

        bool Chord(float cx, float cy, string key)
        {
            if (!KeyChord.TryParse(PadKeys.Prefix + key, out var chord) || !EquipmentLauncher.Supported(chord)) return false;
            var stick = UiGameLook.PadGlyph(UiPadFamily.Current, chord.Mods == KeyMods.PadLS ? UiPadButton.LeftStickPress : UiPadButton.RightStickPress);
            var face = UiGameLook.PadGlyph(UiPadFamily.Current, chord.VirtualKey == KeyChord.Parse("Pad:X").VirtualKey ? UiPadButton.FaceLeft : UiPadButton.FaceTop);
            if (stick is not { State: UiArtState.Ready } || face is not { State: UiArtState.Ready }) return false;
            float r = keySize * .65f;
            if (!ui.NineSlice(stick, cx - 3*r, cy-r, cx-r, cy+r) ||
                !ui.NineSlice(face, cx+r, cy-r, cx+3*r, cy+r)) return false;
            Center(ui, "+", cx, cy, keySize, Active);
            return true;
        }
        void Cap(float cx, float cy, string key)
        {
            var m = Measure(ui, key, keySize);
            float height = keyH + KeyHeightPadding * s;
            float width = Math.Max(height, m.Width + KeyPadding * s);
            KeyBackground(ui, UiLayer.Window, cx - width / 2, cy - height / 2, width, height);
            Center(ui, key, cx, cy, keySize, KeyInk);
        }
        void Arrow(float x0, float cy, bool next)
        {
            var cx = x0 + button / 2;
            if (!pad && pointer is { } q && Inside(q.X, q.Y, x0, next ? Bottom - cellH : 0, button, cellH))
                hover = next ? NavigationPage.Skills : NavigationPage.Character;
            if (!pad) { Cap(cx, cy, next ? "E" : "Q"); return; }
            var glyph = UiGameLook.PadGlyph(UiPadFamily.Current, next ? UiPadButton.ShoulderRight : UiPadButton.ShoulderLeft);
            float r = Math.Min(.85f * font, cellH * .26f);
            if (glyph == null || !ui.NineSlice(glyph, cx - r, cy - r, cx + r, cy + r))
                Cap(cx, cy, next ? "RB" : "LB");
        }
    }
    private static bool Inside(float px, float py, float x, float y, float w, float h) =>
        px >= x && py >= y && px < x + w && py < y + h;
}
