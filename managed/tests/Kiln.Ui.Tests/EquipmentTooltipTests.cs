// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.EquipmentOverlayTests;

public sealed unsafe partial class EquipmentOverlayIntegrationTests
{
    private uint _popupRects;

    [Theory]
    [InlineData(HudScreen.Character, 0u)]
    [InlineData(HudScreen.Character, 1u)]
    [InlineData(HudScreen.Backpack, 1u)]
    [InlineData(HudScreen.Backpack, 2u)]
    public void ItemTooltipDoesNotBlockAdmission(HudScreen origin, uint count)
    {
        Functional();
        _popup = UiNative.PopupTooltip;
        _popupRects = count;
        OpenFunctional(origin);
        NoTransaction();
        BackToMenu();
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    public void ItemTooltipAloneKeepsTheVisit(uint count)
    {
        Functional();
        OpenFunctional(HudScreen.Character);
        _popup = UiNative.PopupTooltip;
        _popupRects = count;
        Tick();
        Assert.True(EquipmentOverlayVisit.Active);
        Frame();
        Assert.True(EquipmentOverlayVisit.Armed);
        NoTransaction();
        BackToMenu();
    }

    [Theory]
    [InlineData(1u, 1u)]
    [InlineData(9u, 2u)]
    [InlineData(10u, 0u)]
    [InlineData(12u, 0u)]
    [InlineData(16u, 0u)]
    [InlineData(0u, 1u)]
    [InlineData(8u, 5u)]
    public void ItemTooltipCannotExcuseOtherPopups(uint flags, uint count)
    {
        Functional();
        OpenFunctional(HudScreen.Backpack);
        _popup = flags;
        _popupRects = count;
        Tick();
        Collapsed();
        NoTransaction();
    }
}
