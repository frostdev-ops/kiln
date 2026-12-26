// SPDX-License-Identifier: MIT
// Kiln.Skills (1.0, kiln#393 c): SKILLS page overlay for named point pools — shows each active pool's spent/total
// summary panel on the open SKILLS page, and a pool-cost badge next to the hovered node card when hovering a node paid
// from a named pool (node id observed by look.cpp hk_tooltip). Layout math is pure and unit-tested offline.
using System.Numerics;

namespace Kiln;

internal static class GameSkillPoolsUi
{
    internal const long HoverMaxAgeMs = 180;

    // kiln-game-value: not a game value: Kiln overlay RGBA palette
    internal static readonly Color DefaultAccent = new(0xd8, 0xb2, 0x5c, 0xff);
    // kiln-game-value: not a game value: Kiln overlay RGBA palette
    internal static readonly Color PanelBackground = new(0x12, 0x15, 0x1d, 0xd8);
    // kiln-game-value: not a game value: Kiln overlay RGBA palette
    internal static readonly Color PanelBorder = new(0xb8, 0x96, 0x56, 0xc8);
    // kiln-game-value: not a game value: Kiln overlay RGBA palette
    internal static readonly Color HeaderColor = new(0xe0, 0xc4, 0x80, 0xff);
    // kiln-game-value: not a game value: Kiln overlay RGBA palette
    internal static readonly Color TextColor = new(0xf0, 0xed, 0xe4, 0xff);
    // kiln-game-value: not a game value: Kiln overlay RGBA palette
    internal static readonly Color MutedColor = new(0xb2, 0xb7, 0xc2, 0xff);
    // kiln-game-value: not a game value: Kiln overlay RGBA palette
    internal static readonly Color WarningColor = new(0xf0, 0x70, 0x62, 0xff);

    internal readonly record struct PoolRowLayout(
        string Name,
        string CountText,
        string DetailText,
        Color Accent,
        bool HighlightWarning,
        float Y);

    internal readonly record struct PanelLayout(
        UiRect Bounds,
        float FontSize,
        float HeaderY,
        IReadOnlyList<PoolRowLayout> Rows);

    internal readonly record struct HoverBadgeLayout(
        UiRect Bounds,
        float FontSize,
        string Text,
        Color Accent,
        Color TextInk);

    // Lightweight cache of nodeId -> cost from ClientSkills (refreshed at most once per 2 s when available).
    private static Dictionary<uint, int> _costCache = new();
    private static long _costCacheAt;

    /// <summary>Computes the named point pools summary box anchored near the top-right of the SKILLS page's visible
    /// area. Pure math for offline testing.</summary>
    internal static PanelLayout ComputePanelLayout(UiRect visible, Vector2 clientSize, IReadOnlyList<GamePoolPoints> pools)
    {
        var area = visible.Width > 80 && visible.Height > 80
            ? visible
            : new UiRect(0, 0, Math.Max(320f, clientSize.X), Math.Max(240f, clientSize.Y));
        var scale = Math.Clamp(area.Height / 1080f, 0.75f, 1.5f);
        var fontSize = MathF.Round(15f * scale);
        var pad = MathF.Round(12f * scale);
        var headerH = MathF.Round(22f * scale);
        var rowH = MathF.Round(24f * scale);
        var baseWidth = MathF.Round(Math.Clamp(260f * scale, 210f, Math.Max(210f, area.Width * 0.34f)));
        var maxPanelW = Math.Max(baseWidth, area.Width * 0.45f);
        var height = pad * 2f + headerH + pools.Count * rowH;

        var marginRight = MathF.Round(24f * scale);
        // kiln-game-value: not a game value: Kiln overlay top margin in pixels below the SKILLS tab bar
        var marginTop = MathF.Round(76f * scale);
        var y = Math.Clamp(area.Y + marginTop, area.Y + 8f, Math.Max(area.Y + 8f, area.Y + area.Height - height - 8f));

        var rows = new PoolRowLayout[pools.Count];
        var width = baseWidth;
        var y0 = y + pad + headerH;
        for (var i = 0; i < pools.Count; ++i)
        {
            var p = pools[i];
            var name = string.IsNullOrWhiteSpace(p.DisplayName) ? p.PoolId : p.DisplayName;
            var count = $"{p.Spent} / {p.Total}";
            var detail = p.OverBudget ? KilnText.T("talents.pools.over") : KilnText.T("talents.pools.left", p.Available);
            var estRowW = 26f + name.Length * fontSize * 0.56f + 16f + (count.Length + 4 + detail.Length) * fontSize * 0.52f + 12f;
            if (estRowW > width) width = MathF.Ceiling(Math.Min(estRowW, maxPanelW));
            rows[i] = new PoolRowLayout(name, count, detail, p.Color ?? DefaultAccent, p.OverBudget, y0 + i * rowH);
        }
        var x = Math.Clamp(area.X + area.Width - width - marginRight, area.X + 8f, Math.Max(area.X + 8f, area.X + area.Width - width - 8f));
        return new PanelLayout(new UiRect(x, y, width, height), fontSize, y + pad, rows);
    }

    /// <summary>Computes the pool-cost callout badge for a hovered game-tree node paid from a named pool, clamped inside
    /// the SKILLS page's visible area. Pure math for offline testing.</summary>
    internal static HoverBadgeLayout ComputeHoverBadgeLayout(UiRect visible, Vector2 clientSize, Vector2 nodeScreen,
        GamePoolPoints pool, int? nodeCost)
    {
        var area = visible.Width > 80 && visible.Height > 80
            ? visible
            : new UiRect(0, 0, Math.Max(320f, clientSize.X), Math.Max(240f, clientSize.Y));
        var scale = Math.Clamp(area.Height / 1080f, 0.75f, 1.5f);
        var fontSize = MathF.Round(15f * scale);
        var name = string.IsNullOrWhiteSpace(pool.DisplayName) ? pool.PoolId : pool.DisplayName;
        var text = nodeCost is int c && c > 0
            ? KilnText.T("talents.pools.node_cost", ("pool", name), ("cost", c), ("available", pool.Available))
            : KilnText.T("talents.pools.node_pool", ("pool", name), ("spent", pool.Spent), ("total", pool.Total));
        var shortOfPoints = pool.OverBudget || (nodeCost is int req && req > 0 && pool.Available < req);
        var padX = MathF.Round(14f * scale);
        var height = MathF.Round(30f * scale);
        // Conservative width estimate (~0.56 em per char + left accent bar + padding)
        var estWidth = MathF.Round(Math.Max(150f * scale, text.Length * fontSize * 0.56f + padX * 2f + 8f));
        var width = Math.Min(estWidth, Math.Max(160f, area.Width - 16f));

        var rawX = float.IsFinite(nodeScreen.X) ? nodeScreen.X - width * 0.5f : area.X + (area.Width - width) * 0.5f;
        var rawY = float.IsFinite(nodeScreen.Y) ? nodeScreen.Y + MathF.Round(42f * scale) : area.Y + area.Height - height - 24f;
        var x = Math.Clamp(rawX, area.X + 8f, Math.Max(area.X + 8f, area.X + area.Width - width - 8f));
        var y = Math.Clamp(rawY, area.Y + 8f, Math.Max(area.Y + 8f, area.Y + area.Height - height - 8f));

        return new HoverBadgeLayout(
            new UiRect(x, y, width, height),
            fontSize,
            text,
            pool.Color ?? DefaultAccent,
            shortOfPoints ? WarningColor : TextColor);
    }

    internal static void Draw(RenderFrameEvent f, in SkillTreeCanvasMath.Frame frame,
        IReadOnlyList<SkillTreeCanvasNative.Node> nodes, IReadOnlyList<GamePoolPoints> pools)
    {
        if (pools.Count == 0) return;
        var visible = SkillTreeCanvasMath.VisibleRect(frame);
        var client = new Vector2(f.Width, f.Height);

        // 1. Named point pools summary panel (spent / total per pool); widen if localized text needs room.
        var panel = ComputePanelLayout(visible, client, pools);
        var b = panel.Bounds;
        var neededW = b.Width;
        foreach (var row in panel.Rows)
        {
            var leftW = f.Draw.MeasureText(row.Name, panel.FontSize).Width;
            var rightW = f.Draw.MeasureText($"{row.CountText}  ({row.DetailText})", panel.FontSize * 0.92f).Width;
            var rowNeed = 26f + leftW + 16f + rightW + 12f;
            if (rowNeed > neededW) neededW = rowNeed;
        }
        var area = visible.Width > 80 && visible.Height > 80 ? visible : new UiRect(0, 0, Math.Max(320f, client.X), Math.Max(240f, client.Y));
        var maxPanelW = Math.Max(b.Width, area.Width * 0.45f);
        if (neededW > b.Width)
        {
            var w = MathF.Ceiling(Math.Min(neededW, maxPanelW));
            var nx = Math.Clamp(b.X + b.Width - w, area.X + 8f, Math.Max(area.X + 8f, area.X + area.Width - w - 8f));
            b = new UiRect(nx, b.Y, w, b.Height);
        }
        f.Draw.FillRect(b.X, b.Y, b.X + b.Width, b.Y + b.Height, PanelBackground, rounding: 4f);
        f.Draw.Rect(b.X, b.Y, b.X + b.Width, b.Y + b.Height, PanelBorder, thickness: 1f, rounding: 4f);
        f.Draw.Text(b.X + 12f, panel.HeaderY, KilnText.T("talents.pools.header"), HeaderColor, panel.FontSize * 0.88f, TextAlign.Left, TextStyle.Shadow);

        foreach (var row in panel.Rows)
        {
            var midY = row.Y + panel.FontSize * 0.6f;
            f.Draw.FillCircle(b.X + 16f, midY, Math.Max(3.5f, panel.FontSize * 0.28f), row.Accent);
            f.Draw.Text(b.X + 26f, row.Y, row.Name, TextColor, panel.FontSize, TextAlign.Left, TextStyle.Shadow);
            var valColor = row.HighlightWarning ? WarningColor : TextColor;
            f.Draw.Text(b.X + b.Width - 12f, row.Y, $"{row.CountText}  ({row.DetailText})", valColor,
                panel.FontSize * 0.92f, TextAlign.Right, TextStyle.Shadow);
        }

        // 2. Hovered node pool badge (shows which pool the hovered node costs)
        var (hoveredId, ageMs) = GameSkillPoolsRuntime.ReadHoveredNode();
        if (hoveredId == 0 || ageMs < 0 || ageMs > HoverMaxAgeMs) return;
        if (GameSkillPoolsRuntime.ClientPoolForNode(hoveredId) is not { } hoveredPool) return;

        var screenPos = new Vector2(float.NaN, float.NaN);
        for (var i = 0; i < nodes.Count; ++i)
        {
            if (nodes[i].Id == hoveredId)
            {
                screenPos = SkillTreeCanvasMath.ToScreen(frame, new Vector2(nodes[i].X, nodes[i].Y));
                break;
            }
        }
        var cost = LookupNodeCost(hoveredId);
        var badge = ComputeHoverBadgeLayout(visible, client, screenPos, hoveredPool, cost);
        var bb = badge.Bounds;
        var measured = f.Draw.MeasureText(badge.Text, badge.FontSize);
        if (measured.Width > 0)
        {
            var exactW = measured.Width + 28f;
            var cx = bb.X + bb.Width * 0.5f;
            var nx = Math.Clamp(cx - exactW * 0.5f, area.X + 8f, Math.Max(area.X + 8f, area.X + area.Width - exactW - 8f));
            bb = new UiRect(nx, bb.Y, exactW, bb.Height);
        }
        f.Draw.FillRect(bb.X, bb.Y, bb.X + bb.Width, bb.Y + bb.Height, PanelBackground, rounding: 4f);
        f.Draw.FillRect(bb.X, bb.Y + 2f, bb.X + 4f, bb.Y + bb.Height - 2f, badge.Accent, rounding: 2f);
        f.Draw.Rect(bb.X, bb.Y, bb.X + bb.Width, bb.Y + bb.Height, badge.Accent with { A = 0xcc }, thickness: 1f, rounding: 4f);
        f.Draw.Text(bb.X + 12f, bb.Y + bb.Height * 0.5f, badge.Text, badge.TextInk, badge.FontSize,
            TextAlign.Left, TextStyle.Shadow, middle: true);
    }

    internal static void ClearCache()
    {
        _costCache = new();
        _costCacheAt = 0;
    }

    private static int? LookupNodeCost(uint nodeId)
    {
        var now = Environment.TickCount64;
        if (now - _costCacheAt > 2000)
        {
            _costCacheAt = now;
            try
            {
                if (ClientSkills.Available)
                {
                    var map = new Dictionary<uint, int>();
                    foreach (var n in ClientSkills.Nodes) map[n.Id] = n.Cost;
                    _costCache = map;
                }
            }
            catch
            {
                // optional enrichment only
            }
        }
        return _costCache.TryGetValue(nodeId, out var c) ? c : null;
    }
}
