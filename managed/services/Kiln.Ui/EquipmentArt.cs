// SPDX-License-Identifier: MIT
// Screen pixels throughout. These are paint operations only. The visit owns input and selection.
using System.Globalization;
using static Kiln.EquipmentStyle;

namespace Kiln;

public sealed partial class UiDraw
{
    // ItemImageAsShown is a deferred item view, not a texture with a fixed UiImage.Handle.
    // Use the same resolver as ItemSlotTile. Drawing directly leaves the cursor and LastItem alone.
    internal static bool PaintEquipmentImage(UiImage image, UiRect r, Color tint, UiNineSliceOptions options)
    {
        ulong handle = ImagePixels(image, MathF.Max(r.Width, r.Height));
        return handle != 0 && handle != ItemIcons.Placeholder() &&
            DrawNine(handle, r.X, r.Y, r.X + r.Width, r.Y + r.Height, tint, UiLayer.Window, options);
    }
}

internal static class EquipmentArt
{
    // The offline harness supplies its own illustrative items. Never read game art in that mode.
    internal static Action<UiDraw, UiRect, ItemId>? PreviewIcon { get; set; }

    private const UiLayer Layer = UiLayer.Window;
    private static readonly UiNineSliceOptions Stretch = new() { Stretch = true };
    private static readonly UiNineSliceOptions Rise = new() { Stretch = true, FlipY = true };

    private static UiRect Inset(UiRect r, float p) =>
        new(r.X + p, r.Y + p, r.Width - 2 * p, r.Height - 2 * p);
    private static UiRect Square(float x, float y, float radius) =>
        new(x - radius, y - radius, radius * 2, radius * 2);

    private static void Box(UiDraw ui, UiRect r, Color color, float round = 0, float stroke = 0) =>
        ui.DrawRect(Layer, r.X, r.Y, r.X + r.Width, r.Y + r.Height, color, round, stroke);

    private static void Ring(UiDraw ui, float x, float y, float radius, Color color, float stroke = 0) =>
        Box(ui, Square(x, y, radius), color, radius, stroke);

    private static UiGameArt? Art(UiArt art) => PreviewIcon == null ? UiGameLook.Art(art) : null;

    private static bool Mask(UiDraw ui, UiArt key, UiRect r, Color tint, UiNineSliceOptions? options = null) =>
        Art(key) is { State: UiArtState.Ready } art &&
        ui.NineSlice(art, r.X, r.Y, r.X + r.Width, r.Y + r.Height, tint, Layer, options ?? Stretch);

    // A wash rising from the bottom of the slot, not a round disc behind the artwork.
    private static void LightFromBelow(UiDraw ui, UiRect r, Color color, int steps)
    {
        if (Mask(ui, UiArt.GradientBottom, r, color, Rise)) return;
        float bottom = r.Y + r.Height;
        for (int i = 0; i < steps; i++)
        {
            float top = r.Y + r.Height * i / steps;
            ui.DrawRect(Layer, r.X, top, r.X + r.Width, bottom, color.WithAlpha((byte)(color.A / steps)));
        }
    }

    internal static void Separator(UiDraw ui, UiRect r, bool accent = false)
    {
        if (r.Width <= 0 || r.Height <= 0) return;
        Color color = accent ? Gold : Quiet;
        if (Mask(ui, accent ? UiArt.SeparatorLeft : UiArt.Separator,
            new(r.X, r.Y - r.Height, r.Width, 3 * r.Height), color.WithAlpha(212))) return;
        Box(ui, r, color.WithAlpha(70));
        for (int i = 1; i < 5; i++)
        {
            float cut = r.Width * .09f * i;
            Box(ui, new(r.X + (accent ? 0 : cut), r.Y, r.Width - 2 * cut, r.Height), color.WithAlpha(46));
        }
    }

    internal static void Panel(UiDraw ui, UiRect r, float scale)
    {
        float size = MathF.Min(r.Width, r.Height);
        if (size < 8) return;
        float u = scale, hair = MathF.Max(1, u);
        // Keep the panel and its outer rings at their existing screen coordinates.
        r = Inset(r, 10 * u + hair);
        float x = r.X, y = r.Y, w = r.Width, h = r.Height;
        bool openSides = Art(UiArt.Frame) is { State: UiArtState.Ready, Border.Top: > 0, Border.Bottom: > 0 } &&
                         Art(UiArt.PanelShape) is { State: UiArtState.Ready };
        var shape = openSides ? UiArt.PanelShape : UiArt.PanelShapeFull;
        var frame = openSides ? UiArt.Frame : UiArt.FrameFull;
        // At a 48-unit frame edge with six units of overhang, the visible
        // rule in 43-arcanist is 19 units inside the body's texture box.
        // Neither the gradient nor the rings inherit the body's alpha mask.
        // Keep both inside that rule, including while the body art loads.
        bool framed = Art(frame) is { State: UiArtState.Ready };
        var inside = Inset(r, (framed ? 20 : 5) * u);
        if (!(inside.Width > 0 && inside.Height > 0)) return;
        if (!Mask(ui, shape, r, PanelBlue, Cuts(shape, 30 * u)))
            Box(ui, framed ? inside : r, PanelBlue, 5 * u);

        if (!Mask(ui, UiArt.GradientBottom, inside, Silver.WithAlpha(21)))
        {
            for (int i = 0; i < 12; i++)
                Box(ui, new(inside.X, inside.Y, inside.Width, inside.Height * (.96f - .078f * i)), Silver.WithAlpha(2), 5 * u);
        }
        Pattern(ui, inside, u, hair);
        if (Mask(ui, frame, Inset(r, -6 * u), Color.White, Cuts(frame, 48 * u))) return;

        // Open sides, paired fillets and asymmetric ring finials like the Character pane.
        for (int i = 0; i < 2; i++)
        {
            float cy = y + i * h;
            ui.DrawRect(Layer, x + 5 * u, cy - hair, x + w - 5 * u, cy + hair, Gold.WithAlpha(208));
            Separator(ui, new(x + 6 * u, cy + (i == 0 ? 2 : -3) * hair, w - 12 * u, hair), true);
            float peak = x + w * (i == 0 ? .28f : .72f);
            for (int j = 1; j <= 4; j++)
                ui.DrawRect(Layer, peak - w * j * .054f, cy - hair, peak + w * j * .054f, cy + hair, Ivory.WithAlpha(69));
            for (int side = 0; side < 2; side++)
            {
                float cx = x + side * w, a = (i == side ? 8 : 5) * u;
                Ring(ui, cx, cy, a, Night);
                Ring(ui, cx, cy, a, Gold, hair * 1.6f);
                Ring(ui, cx, cy, a * .32f, Light);
                if (i == side) Ring(ui, cx, cy, a * 1.25f, Gold.WithAlpha(104), hair);
            }
        }
    }

    // Two panels (three sets of cuts each) and two button sizes. Keep only the geometry,
    // never a texture, sheet or item reference. Reuse it on subsequent renders at this size.
    [ThreadStatic] private static (UiArt Kind, UiNineSliceOptions? Options)[]? _cuts;
    [ThreadStatic] private static int _next;

    private static UiNineSliceOptions? Cuts(UiArt kind, float edge = 0, float half = 0,
        (float, float, float, float) source = default)
    {
        if (PreviewIcon != null || !UiGameLook.Available) return null;
        var cuts = _cuts ??= new (UiArt Kind, UiNineSliceOptions? Options)[8];
        var y = kind == UiArt.Button ? half : edge;
        var bounds = (edge, y, edge, y);
        foreach (var slot in cuts)
            if (slot.Kind == kind && slot.Options is { } found && found.Edge == bounds && found.Source == source)
                return found;
        var options = new UiNineSliceOptions
        {
            Border = kind == UiArt.Button ? (.25f, .47f, .25f, .47f) : default,
            Edge = bounds,
            NoCenter = kind is UiArt.FrameFull or UiArt.Frame,
            Stretch = kind == UiArt.PanelPattern,
            Source = source
        };
        cuts[_next] = (kind, options);
        _next = (_next + 1) % cuts.Length;
        return options;
    }

    private static void Pattern(UiDraw ui, UiRect r, float u, float hair)
    {
        // Crop instead of stretching the rings into ellipses on an ultrawide layout.
        if (Art(UiArt.PanelPattern) is { State: UiArtState.Ready, Width: > 0, Height: > 0 } art)
        {
            float width = MathF.Max(r.Width, r.Height * art.Width / art.Height);
            var source = ConfirmPanel.PatternCrop(r.Width, r.Height, width, art.Width, art.Height);
            if (ui.NineSlice(art, r.X, r.Y, r.X + r.Width, r.Y + r.Height, Quiet.WithAlpha(56), Layer,
                Cuts(UiArt.PanelPattern, source: source))) return;
        }
        // Overlapping, offset circles at a fixed aspect even on the short single-slot pane.
        float span = MathF.Min(r.Width, r.Height);
        for (int i = 0; i < 7; i++)
        {
            float radius = MathF.Min(.46f * span, (110 + (i * 61 % 108)) * u);
            float x = r.X + radius + (r.Width - 2 * radius) * (i / 6f);
            float y = r.Y + radius + (r.Height - 2 * radius) * (i * 3 % 7) / 6;
            Ring(ui, x, y, radius, Silver.WithAlpha(14), hair);
            Ring(ui, x + radius * .26f, y - radius * .24f, radius * .66f, Silver.WithAlpha(11), hair);
            Ring(ui, x, y, radius * .46f, Silver.WithAlpha(19), hair);
        }
    }

    internal static void Tile(UiDraw ui, UiRect r, ItemId icon, bool equipped, bool empty, bool selected,
        bool hover, bool enabled, int count, bool focused = true)
    {
        float size = MathF.Min(r.Width, r.Height);
        if (size < 8) return;
        float unit = size / 96, hair = MathF.Max(1, unit);
        bool focus = selected && focused;
        // The sheet has no instance rarity. The game slot masks remain neutral, and
        // gold means selection only. Occupied destinations block movement, not inspection.
        Color trim = focus ? Ink : hover ? Light : selected ? Gold :
            equipped ? Good : Silver.WithAlpha(enabled ? (byte)168 : (byte)96);
        var baseColor = empty ? Night.WithAlpha(116) : new Color(32, 31, 39, 208);
        if (!Mask(ui, UiArt.Slot, r, baseColor)) Box(ui, r, baseColor);
        if (focus || hover || !empty)
        {
            var pool = new UiRect(r.X + unit, r.Y + .33f * size, size - 2 * unit, .67f * size - unit);
            var light = focus ? Gold.WithAlpha(126) : hover ? Light.WithAlpha(95) :
                Quiet.WithAlpha(enabled ? (byte)91 : (byte)65);
            LightFromBelow(ui, pool, light, 6);
            if (focus || hover) Mask(ui, UiArt.InnerGlow, r, Light.WithAlpha(focus ? (byte)102 : (byte)62));
        }

        float x = r.X + r.Width / 2, y = r.Y + r.Height / 2;
        PaintIcon(ui, Square(x, y, size * (empty ? .39f : .47f)), icon, empty);
        if (!Mask(ui, UiArt.SlotOutline, r, trim)) Box(ui, r, trim, 0, hair);
        if (selected || hover)
        {
            float t = focus ? 1.75f * hair : hair;
            if (!Mask(ui, UiArt.SlotOutline, Inset(r, t), trim.WithAlpha(173)))
                Box(ui, Inset(r, t), trim.WithAlpha(158), 2 * unit, t);
            if (focus)
            {
                // Short, warm corner strokes distinguish focus in greyscale as well.
                for (int i = 0; i < 4; i++)
                {
                    float len = size * .16f;
                    float cx = r.X + (i % 2) * size, cy = r.Y + (i / 2) * size;
                    Box(ui, new(cx - (i % 2) * len, cy - (i / 2) * t, len, t), Ivory);
                    Box(ui, new(cx - (i % 2) * t, cy - (i / 2) * len, t, len), Ivory);
                }
            }
        }
        if (empty || equipped) Badge(ui, r.X + .13f * size, r.Y + .13f * size, size * .096f, empty);
        else if (!enabled)
        {
            // A small minus over the corner, never a veil over the entire item.
            float cx = r.X + size * .89f, cy = r.Y + size * .11f;
            Ring(ui, cx, cy, 8 * unit, Night.WithAlpha(199));
            Box(ui, new(cx - 5 * unit, cy - hair, 10 * unit, 2 * hair), Warn);
        }
        if (!empty && count > 1) Count(ui, r, size, count);
    }

    // A check and a plus remain distinguishable without colour. Neither depends on font coverage.
    private static void Badge(UiDraw ui, float x, float y, float a, bool empty)
    {
        Color color = empty ? Silver : Good;
        Ring(ui, x, y, a, Night);
        Ring(ui, x, y, a, color, MathF.Max(1, a * .12f));
        if (empty)
        {
            ui.DrawRect(Layer, x - a * .5f, y - a * .1f, x + a * .5f, y + a * .1f, color);
            ui.DrawRect(Layer, x - a * .1f, y - a * .5f, x + a * .1f, y + a * .5f, color);
            return;
        }
        for (int i = -3; i <= 5; i++)
            Ring(ui, x + (i - 1) * a * .13f, y + (.34f - Math.Abs(i) * .14f) * a, a * .15f, color);
    }

    internal static void Icon(UiDraw ui, UiRect r, ItemId icon, bool empty = false) => PaintIcon(ui, r, icon, empty);

    private static void PaintIcon(UiDraw ui, UiRect r, ItemId icon, bool empty)
    {
        float s = MathF.Min(r.Width, r.Height);
        if (s <= 0) return;
        float x = r.X + r.Width / 2, y = r.Y + r.Height / 2;
        var square = Square(x, y, s / 2);
        if (!empty)
        {
            var shadow = new UiRect(x - .38f * s, y + .28f * s, .76f * s, .21f * s);
            if (!Mask(ui, UiArt.SoftGlow, shadow, Night.WithAlpha(156)))
                Box(ui, shadow, Night.WithAlpha(62), s * .11f);
        }
        if (!icon.IsNone && PreviewIcon is { } preview)
        {
            preview(ui, square, icon);
            if (empty) Box(ui, square, Night.WithAlpha(76), s * .13f);
            return;
        }
        if (!icon.IsNone && UiGameLook.Available && Ui.ItemImageAsShown(icon) is { } image &&
            UiDraw.PaintEquipmentImage(image, square, empty ? Silver.WithAlpha(135) : Color.White, Stretch)) return;

        // Original neutral clasp, including the first frame while the game's icon is loading.
        var metal = empty ? Silver.WithAlpha(185) : Gold;
        float p = s / 32;
        Box(ui, Square(x, y, 11 * p), metal.WithAlpha(50), 0, p);
        Box(ui, Square(x, y, 8 * p), metal, 0, 1.5f * p);
        Box(ui, Square(x, y - 9 * p, 2 * p), Night, p);
        Box(ui, Square(x, y - 9 * p, 2 * p), metal, p, p);
        for (int j = -3; j <= 3; j++)
        {
            float span = (4 - Math.Abs(j)) * p;
            ui.DrawRect(Layer, x - span, y + (j - .5f) * 1.5f * p, x + span, y + (j + .5f) * 1.5f * p, metal);
        }
    }

    private static (float Width, float Height) Fit(UiDraw ui, string label, ref float font, float width, float height)
    {
        var m = Measure(ui, label, font);
        for (int i = 0; i < 2 && (m.Width > width || m.Height > height); i++)
        {
            font *= .98f * MathF.Min(width / m.Width, height / m.Height);
            m = Measure(ui, label, font);
        }
        return m;
    }

    private static void Count(UiDraw ui, UiRect r, float size, int count)
    {
        string label = count.ToString(CultureInfo.InvariantCulture);
        float font = size * .24f, pad = size * .04f;
        var m = Fit(ui, label, ref font, r.Width - 6 * pad, size * .26f);
        float x = r.X + r.Width - 2.5f * pad - m.Width, y = r.Y + r.Height - 2.5f * pad - m.Height;
        ui.DrawRect(Layer, x - pad, y - pad / 2, x + m.Width + pad, y + m.Height + pad / 2, Night.WithAlpha(208), pad);
        Text(ui, Layer, x, y, label, Ink, font);
    }

    internal static void Button(UiDraw ui, UiRect r, string label, bool hover, bool enabled, float font,
        bool pressed = false, bool focused = false)
    {
        if (r.Width < 8 || r.Height < 8) return;
        float h = r.Height, w = r.Width, hair = MathF.Max(1, h / 48);
        bool down = pressed && enabled;
        bool hot = (hover || focused) && enabled && !down;
        var edge = !enabled ? Silver.WithAlpha(107) : down ? Gold.WithAlpha(175) : hot ? Light : Gold;
        if (hot)
        {
            var glow = Inset(r, -h * .10f);
            if (!Mask(ui, UiArt.ButtonGlow, glow, Gold.WithAlpha(hover ? (byte)147 : (byte)84)))
                Box(ui, glow, Gold.WithAlpha(hover ? (byte)49 : (byte)28), h / 2);
        }
        if (down)
        {
            r = new(r.X, r.Y + hair, w, h - hair);
            h = r.Height;
        }

        // Use the primary stone's cap cuts from Kiln's widgets_core.cpp.
        float cap = MathF.Min(h * .62f, w / 4);
        var options = Cuts(UiArt.Button, cap, h / 2);
        var stone = !enabled ? Silver.WithAlpha(124) : down ? Silver : Color.White;
        if (!Mask(ui, UiArt.Button, r, stone, options))
        {
            Box(ui, r, !enabled ? Night.WithAlpha(118) : down ? PanelBlue : new Color(63, 63, 84), h * .32f);
            if (enabled && !down)
                LightFromBelow(ui, Inset(r, h * .09f), Ivory.WithAlpha(hot ? (byte)68 : (byte)39), 8);
        }
        if (!Mask(ui, UiArt.ButtonOrnament, r, edge, options))
        {
            Box(ui, r, Silver.WithAlpha(124), h * .32f, hair);
            Box(ui, Inset(r, h * .105f), edge.WithAlpha((byte)(edge.A * .72f)), h * .25f, hair);
            for (int side = 0; side < 2; side++)
            {
                float cx = r.X + cap * .49f + side * (w - cap * .98f);
                Ring(ui, cx, r.Y + h / 2, cap * .35f, edge, hair);
                Ring(ui, cx, r.Y + h / 2, cap * .09f, edge);
            }
        }
        if (string.IsNullOrWhiteSpace(label)) return;
        font = font > 0 ? font : h * .47f;
        var m = Fit(ui, label, ref font, w - 2 * cap, h * .74f);
        float x = MathF.Round(r.X + (w - m.Width) / 2), y = MathF.Round(r.Y + (h - m.Height) / 2);
        Text(ui, Layer, x, y + hair, label, Night.WithAlpha(208), font);
        Text(ui, Layer, x, y, label, !enabled ? Inactive : hot ? Active : Ivory, font);
    }
}
