// SPDX-License-Identifier: MIT
// kiln#393 (c): SKILLS page UI layout tests for named point pools panel and hovered node pool badge.
using System.Numerics;
using Xunit;

namespace Kiln.PlayerTests;

public sealed class GameSkillPoolsUiTests
{
    [Fact]
    public void PanelLayoutRendersAllPoolsWithinVisibleBoundsAndFlagsOverBudget()
    {
        var visible = new UiRect(100, 50, 1720, 980);
        var pools = new[]
        {
            new GamePoolPoints("utility", "Utility", 10, 4, new Color(0x40, 0xc8, 0xff)),
            new GamePoolPoints("craft", "Crafting", 6, 8, null),
        };

        var layout = GameSkillPoolsUi.ComputePanelLayout(visible, new Vector2(1920, 1080), pools);

        Assert.Equal(2, layout.Rows.Count);
        Assert.True(layout.Bounds.X >= visible.X);
        Assert.True(layout.Bounds.X + layout.Bounds.Width <= visible.X + visible.Width);
        Assert.True(layout.Bounds.Y >= visible.Y);
        Assert.True(layout.Bounds.Y + layout.Bounds.Height <= visible.Y + visible.Height);

        Assert.Equal("Utility", layout.Rows[0].Name);
        Assert.Equal("4 / 10", layout.Rows[0].CountText);
        Assert.Equal("6 left", layout.Rows[0].DetailText);
        Assert.False(layout.Rows[0].HighlightWarning);
        Assert.Equal(new Color(0x40, 0xc8, 0xff), layout.Rows[0].Accent);

        Assert.Equal("Crafting", layout.Rows[1].Name);
        Assert.Equal("8 / 6", layout.Rows[1].CountText);
        Assert.Equal("over", layout.Rows[1].DetailText);
        Assert.True(layout.Rows[1].HighlightWarning);
        Assert.Equal(GameSkillPoolsUi.DefaultAccent, layout.Rows[1].Accent);
    }

    [Fact]
    public void HoverBadgeFormatsPoolCostAndClampsInsideVisibleArea()
    {
        var visible = new UiRect(0, 0, 1920, 1080);
        var pool = new GamePoolPoints("utility", "Utility", 5, 3, new Color(0x40, 0xc8, 0xff));

        // Affordable (cost 2, 2 available)
        var affordable = GameSkillPoolsUi.ComputeHoverBadgeLayout(visible, new Vector2(1920, 1080),
            new Vector2(900, 500), pool, nodeCost: 2);
        Assert.Equal("Utility points: 2  (2 left)", affordable.Text);
        Assert.Equal(GameSkillPoolsUi.TextColor, affordable.TextInk);

        // Short of points (cost 3, 2 available) near bottom-right corner -> clamped inside bounds + warning ink
        var tooCostly = GameSkillPoolsUi.ComputeHoverBadgeLayout(visible, new Vector2(1920, 1080),
            new Vector2(1910, 1070), pool, nodeCost: 3);
        Assert.Equal("Utility points: 3  (2 left)", tooCostly.Text);
        Assert.Equal(GameSkillPoolsUi.WarningColor, tooCostly.TextInk);
        Assert.True(tooCostly.Bounds.X + tooCostly.Bounds.Width <= visible.Width);
        Assert.True(tooCostly.Bounds.Y + tooCostly.Bounds.Height <= visible.Height);

        // Unknown cost fallback shows pool spent / total
        var fallback = GameSkillPoolsUi.ComputeHoverBadgeLayout(visible, new Vector2(1920, 1080),
            new Vector2(float.NaN, float.NaN), pool, nodeCost: null);
        Assert.Equal("Utility  (3 / 5)", fallback.Text);
        Assert.True(fallback.Bounds.X >= 0 && fallback.Bounds.Y >= 0);
    }

    [Fact]
    public void PanelWidensForLongLocalizedPoolNamesWithoutOverflowingVisibleBounds()
    {
        var visible = new UiRect(40, 40, 1840, 1000);
        var shortLayout = GameSkillPoolsUi.ComputePanelLayout(visible, new Vector2(1920, 1080),
            [new GamePoolPoints("u", "Util", 5, 2, null)]);
        var longLayout = GameSkillPoolsUi.ComputePanelLayout(visible, new Vector2(1920, 1080),
            [new GamePoolPoints("craft", "Handwerkspunkte für Spezialisierung", 120, 45, null)]);

        Assert.True(longLayout.Bounds.Width > shortLayout.Bounds.Width);
        Assert.True(longLayout.Bounds.X >= visible.X);
        Assert.True(longLayout.Bounds.X + longLayout.Bounds.Width <= visible.X + visible.Width);
    }
}
