// SPDX-License-Identifier: MIT
// Kiln's HUD lines (Hud.Show) in the game look (0.2.0-dev.32.2, the approved design's plate 10), drawn by kiln.ui.chrome
// (kiln_ui_chrome.h hud): one box per anchor with the anchor's lines, on the surface of Kiln's notices with a gold-grey
// edge, at places that clear the game's own HUD (the status bars at the top left, the compass, the quest list and minimap
// at the right, the hotbar). A line's own colour stays; the default (white) is the look's ink. In another look the lines
// stay as they were (UiEngine.DrawHud).
namespace Kiln;

/// <summary>One line of a HUD box as kiln.ui.chrome draws it: the text, its colour, the icon before it and the bold value after
/// it (<see cref="HudLine.Icon"/>, <see cref="HudLine.Value"/>).</summary>
internal readonly record struct HudRow(string Text, Color Color, UiImage? Icon = null, string? Value = null);

/// <summary>Pixel bounds of one anchor group, measured with and without its override. Both scales are pixels per unit.</summary>
internal readonly record struct HudBox(UiRect Rect, UiRect Original, float Scale, float BaseScale);

internal static unsafe class UiHudLook
{
    [ThreadStatic] private static byte[]? _text;

    /// <summary>The HUD lines take the game look (the toasts' rule).</summary>
    internal static bool Active => UiToastsLook.Active;

    /// <summary>A line's colour for kiln.ui.chrome: 0 (the look's ink) for the default white, else its own.</summary>
    internal static uint ColorOf(Color c) => c == Color.White ? 0u : c.Rgba;

    /// <summary>A HUD line's text as the box's lines: a text with line breaks is several lines of its colour (it was in the
    /// look before: ImGui's text), the icon on the first and the value on the last, at most 32 in all.</summary>
    internal static IReadOnlyList<HudRow> Split(IReadOnlyList<HudRow> lines)
    {
        var breaks = false;
        foreach (var l in lines) breaks |= l.Text.AsSpan().IndexOfAny('\n', '\r') >= 0;
        if (!breaks) return lines;  // every frame: no copy
        var all = new List<HudRow>(lines.Count + 2);
        foreach (var l in lines)
        {
            if (l.Text.AsSpan().IndexOfAny('\n', '\r') < 0) all.Add(l);
            else
            {
                var parts = l.Text.Replace("\r\n", "\n").Split('\n', '\r');
                for (var k = 0; k < parts.Length; k++)
                    all.Add(new HudRow(parts[k], l.Color, k == 0 ? l.Icon : null, k == parts.Length - 1 ? l.Value : null));
            }
            if (all.Count >= 32) break;
        }
        return all.Count > 32 ? all.GetRange(0, 32) : all;
    }

    /// <summary>One anchor's box with its lines (render thread), stepping aside from <paramref name="panels"/> when supplied.</summary>
    internal static HudBox? Draw(HudAnchor anchor, IReadOnlyList<HudRow> given, HudPanelLayout? layout = null,
        IReadOnlyList<UiRect>? panels = null)
    {
        var t = ChromeNative.T;
        if (t == null || given.Count == 0) return null;
        var lines = Split(given);
        var n = Math.Min(lines.Count, 32);
        var bytes = 0;
        for (var i = 0; i < n; i++)
            bytes += System.Text.Encoding.UTF8.GetByteCount(lines[i].Text) + System.Text.Encoding.UTF8.GetByteCount(lines[i].Value ?? "");
        if (_text == null || _text.Length < bytes) _text = GC.AllocateArray<byte>(Math.Max(512, bytes * 2), pinned: true);
        var native = stackalloc ChromeNative.Line[n];
        fixed (byte* buf = _text)
        {
            var at = 0;
            for (var i = 0; i < n; i++)
            {
                var l = lines[i];
                var len = System.Text.Encoding.UTF8.GetBytes(l.Text, 0, l.Text.Length, _text, at);
                var text = new NativeStr { Ptr = buf + at, Len = (nuint)len };
                at += len;
                var value = default(NativeStr);
                if (!string.IsNullOrEmpty(l.Value))
                {
                    len = System.Text.Encoding.UTF8.GetBytes(l.Value, 0, l.Value.Length, _text, at);
                    value = new NativeStr { Ptr = buf + at, Len = (nuint)len };
                    at += len;
                }
                native[i] = new ChromeNative.Line { Text = text, Color = ColorOf(l.Color), Icon = l.Icon?.Handle ?? 0, Value = value };
            }
            var ext = (ChromeNative.Extended*)t;
            var hasAvoid = panels is { Count: > 0 } && t->Header.Size >= ChromeNative.HudLayoutAvoidingMinSize && ext->HudLayoutAvoiding != null;
            var hasLayout = t->Header.Size >= ChromeNative.HudLayoutMinSize && ext->HudLayout != null;
            if (!hasAvoid && !hasLayout)
            {
                if (layout is not { Hidden: true }) t->Hud((uint)anchor, native, (uint)n);
                return null;  // legacy host, no measurements
            }
            var box = new ChromeNative.HudLayout { Size = (uint)sizeof(ChromeNative.HudLayout) };
            if (layout is { } placed)
            {
                box.Flags = ChromeNative.HudPlaced | (placed.Hidden ? ChromeNative.HudHidden : 0);
                box.Anchor = (uint)placed.Anchor;
                box.OffsetX = placed.OffsetX;
                box.OffsetY = placed.OffsetY;
                box.Scale = placed.Scale;
            }
            if (hasAvoid)
            {
                if (panels is List<UiRect> list)
                {
                    var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list);
                    fixed (UiRect* p = span) ext->HudLayoutAvoiding((uint)anchor, native, (uint)n, &box, p, (uint)span.Length);
                }
                else if (panels is UiRect[] arr)
                {
                    fixed (UiRect* p = arr) ext->HudLayoutAvoiding((uint)anchor, native, (uint)n, &box, p, (uint)arr.Length);
                }
                else
                {
                    var rects = panels!.ToArray();
                    fixed (UiRect* p = rects) ext->HudLayoutAvoiding((uint)anchor, native, (uint)n, &box, p, (uint)rects.Length);
                }
            }
            else ext->HudLayout((uint)anchor, native, (uint)n, &box);
            return box.AppliedScale > 0 && box.BaseScale > 0 ? new HudBox(box.Rect, box.Original, box.AppliedScale, box.BaseScale) : null;
        }
    }

    /// <summary>Moves a HUD line box clear of visible registered panels and earlier line boxes. Nothing moves when no
    /// obstacle overlaps <paramref name="home"/>. Mirrors <c>kui::skin::avoid_hud_box</c> in <c>window_skin.h</c>.</summary>
    internal static UiRect AvoidPanels(UiRect home, IReadOnlyList<UiRect> panels, float viewWidth, float viewHeight,
        float gap, bool preferUp)
    {
        if (panels.Count == 0 || !(home.Width > 0 && home.Height > 0 && float.IsFinite(home.X + home.Y + home.Width + home.Height)))
            return home;
        if (!(gap >= 0 && float.IsFinite(gap))) gap = 0;
        static bool Overlaps(float ax, float ay, float aw, float ah, UiRect b)
        {
            var bx1 = b.X + b.Width;
            var by1 = b.Y + b.Height;
            return b.Width > 0 && b.Height > 0 && float.IsFinite(bx1) && float.IsFinite(by1) &&
                   bx1 > ax && b.X < ax + aw && by1 > ay && b.Y < ay + ah;
        }
        var hit = false;
        for (var i = 0; i < panels.Count; i++)
            if (Overlaps(home.X, home.Y, home.Width, home.Height, panels[i])) { hit = true; break; }
        if (!hit) return home;
        var cx = Math.Clamp(home.X, 0, Math.Max(0, viewWidth - home.Width));
        var cy = Math.Clamp(home.Y, 0, Math.Max(0, viewHeight - home.Height));
        float Find(bool vertical, bool positive)
        {
            var at = vertical ? cy : cx;
            var end = vertical ? viewHeight - home.Height : viewWidth - home.Width;
            for (var pass = 0; pass <= panels.Count && at >= 0 && at <= end; pass++)
            {
                var next = at;
                var left = vertical ? cx : at;
                var top = vertical ? at : cy;
                for (var i = 0; i < panels.Count; i++)
                {
                    var b = panels[i];
                    if (!Overlaps(left, top, home.Width, home.Height, b)) continue;
                    next = positive ? Math.Max(next, (vertical ? b.Y + b.Height : b.X + b.Width) + gap)
                        : Math.Min(next, (vertical ? b.Y - home.Height : b.X - home.Width) - gap);
                }
                if (next == at) return at;
                at = next;
            }
            return float.NaN;
        }
        var y1 = Find(true, !preferUp);
        if (float.IsFinite(y1)) return new UiRect(cx, y1, home.Width, home.Height);
        var y2 = Find(true, preferUp);
        if (float.IsFinite(y2)) return new UiRect(cx, y2, home.Width, home.Height);
        var right = Find(false, true);
        var leftEdge = Find(false, false);
        if (float.IsFinite(leftEdge) && (!float.IsFinite(right) || cx - leftEdge < right - cx))
            return new UiRect(leftEdge, cy, home.Width, home.Height);
        return float.IsFinite(right) ? new UiRect(right, cy, home.Width, home.Height) : new UiRect(cx, cy, home.Width, home.Height);
    }

    // Other looks use the active font and the original text-only foreground drawing. Apply a group override once to
    // the measured box, including the line gaps and padding. The offsets use the look's original pixels per UI unit.
    internal static HudBox DrawFallback(UiDraw ui, HudAnchor anchor,
        IReadOnlyList<(string Text, Color Color, float W, float H)> lines, HudPanelLayout? layout,
        IReadOnlyList<UiRect>? panels = null)
    {
        var viewport = UiViewport.Of(ui);
        if (!viewport.Valid) return default;
        var scale = viewport.SafeScale;
        var pad = 10 * scale;
        var lineGap = 2 * scale;
        var boxW = lines.Max(l => l.W) + pad;
        var boxH = lines.Sum(l => l.H + lineGap) + pad * 0.5f;
        var (ax, ay) = Anchor(anchor);
        var x0 = ax switch { 0 => pad, 1 => (ui.Width - boxW) / 2, _ => ui.Width - boxW - pad };
        var y0 = ay switch { 0 => pad * 4, 1 => (ui.Height - boxH) / 2, _ => ui.Height - boxH - pad * 4 };
        var original = new UiRect(x0, y0, boxW, boxH);
        var box = new HudBox(original, original, scale, scale);
        var effectiveAnchor = anchor;
        if (layout is { } placed)
        {
            var options = new HudPanelOptions { Width = boxW / scale, Height = boxH / scale, Anchor = anchor };
            var plan = HudLayout.Plan(options, placed, viewport);
            box = new HudBox(plan.Rect, original, plan.Scale, scale);
            if (placed.Hidden) return box;
            effectiveAnchor = placed.Anchor;
            (ax, _) = Anchor(placed.Anchor);
        }
        if (panels is { Count: > 0 })
        {
            var preferUp = effectiveAnchor >= HudAnchor.MiddleLeft;
            box = box with { Rect = AvoidPanels(box.Rect, panels, ui.Width, ui.Height, 8 * scale, preferUp) };
        }
        var rect = box.Rect;
        var ratio = box.Scale / scale;
        // Measure one single-line glyph for the actual font height, even when the first line is multiline.
        var font = ratio == 1 ? 0 : ui.MeasureText("M").Height * ratio;
        ui.DrawRect(rect.X, rect.Y, rect.X + rect.Width, rect.Y + rect.Height, GameColors.Night.WithAlpha(110), 4 * box.Scale);
        var y = rect.Y + pad * 0.25f * ratio;
        foreach (var l in lines)
        {
            var x = ax switch
            {
                0 => rect.X + pad * 0.5f * ratio,
                1 => rect.X + (rect.Width - l.W * ratio) / 2,
                _ => rect.X + rect.Width - l.W * ratio - pad * 0.5f * ratio,
            };
            ui.DrawText(x, y, l.Text, l.Color, font);
            y += (l.H + lineGap) * ratio;
        }
        return box;
    }

    private static (int, int) Anchor(HudAnchor a) => a switch
    {
        HudAnchor.TopLeft => (0, 0), HudAnchor.TopCenter => (1, 0), HudAnchor.TopRight => (2, 0),
        HudAnchor.MiddleLeft => (0, 1), HudAnchor.Center => (1, 1), HudAnchor.MiddleRight => (2, 1),
        HudAnchor.BottomLeft => (0, 2), HudAnchor.BottomCenter => (1, 2), _ => (2, 2),
    };
}
