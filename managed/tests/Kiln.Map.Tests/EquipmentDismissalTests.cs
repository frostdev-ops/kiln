// SPDX-License-Identifier: MIT
using Kiln;
using Xunit;

namespace MapTests;

// Exercise the managed interpretation of published frames. No UI input or
// native close is issued here. The game-side decision is covered separately
// by native/core/tests/ui_map_control_test.inc.
public sealed class EquipmentDismissalTests : MapTestBase, IDisposable
{
    private readonly Func<MapStateData?>? _previous = MapNative.StateOverride;
    private MapStateData? _frame;

    public EquipmentDismissalTests()
    {
        MapRuntime.IsClientOverride = () => true;
        MapNative.StateOverride = () => _frame;
    }

    [Theory]
    [InlineData(MapMenuTab.Character)]
    [InlineData(MapMenuTab.Inventory)]
    [InlineData(MapMenuTab.Skills)]
    [InlineData(MapMenuTab.Journal)]
    [InlineData(MapMenuTab.Crafting)]
    [InlineData(MapMenuTab.Social)]
    public void CloseCapabilityCanRemainTrueAcrossTwoDifferentNonMapTabs(MapMenuTab origin)
    {
        var first = EquipmentRoutesTests.State(MapNative.StateMenu, tab: (uint)origin);
        _frame = first;
        Assert.True(Map.CanControl(MapOperation.Close));
        Assert.False(Map.State.IsOpen);
        var handle = Map.State.Handle;
        var selected = MapRuntime.OverlayMenu();
        Assert.NotEqual(default, selected);
        Assert.Equal(0ul, MenuRoutes.HudFrame(3));

        // A tab key inside the shared HUD can change the selection without
        // replacing the menu. The same handle cannot identify both origins.
        var next = origin == MapMenuTab.Inventory ? MapMenuTab.Character : MapMenuTab.Inventory;
        _frame = first with { Frame = first.Frame + 1, Tab = (uint)next };
        Assert.Equal(next, Map.State.Tab);
        Assert.Equal(handle, Map.State.Handle);
        Assert.NotEqual(selected.Tab, MapRuntime.OverlayMenu().Tab);
        Assert.True(Map.CanControl(MapOperation.Close));
        Assert.False(Map.State.IsOpen);
        Assert.Equal(0ul, MenuRoutes.HudFrame(3));
    }

    [Theory]
    [InlineData(MapNative.ScreenStandalone)]
    [InlineData(MapNative.ScreenMenuTab)]
    public void EndOfMouseFilteringDoesNotAdmitAWorldHandoff(uint kind)
    {
        var world = EquipmentRoutesTests.State(MapNative.StateOpen | MapNative.StateMenu,
            screen: kind, tab: (uint)MapMenuTab.Map);
        _frame = world;
        Assert.Equal(HudScreen.Map, MapRuntime.OverlayMenu().Tab);
        Assert.True(Map.State.IsOpen);
        _frame = world with { Frame = 42, Flags = world.Flags | MapNative.StateClosing | MapNative.StateKilnClosing };
        Assert.True(MapControl.TakesPresses());
        Assert.Equal(default, MapRuntime.OverlayMenu());
        Assert.Equal(0ul, MenuRoutes.HudFrame(3));

        // The map service bounds its filter independently from the fade.
        _frame = world with { Frame = 500, Flags = world.Flags | MapNative.StateClosing };
        Assert.False(MapControl.TakesPresses());
        Assert.True(Map.State.Closing);
        Assert.Equal(default, MapRuntime.OverlayMenu());
        Assert.Equal(0ul, MenuRoutes.HudFrame(3));

        _frame = EquipmentRoutesTests.State(0) with { Frame = 501 }; // another HUD
        Assert.False(MapControl.TakesPresses());
        Assert.False(Map.State.Closing);
        Assert.Equal(0ul, MenuRoutes.HudFrame(3));
        _frame = EquipmentRoutesTests.State(MapNative.StateInGame, session: 4) with { Frame = 502 };
        Assert.Equal(0ul, MenuRoutes.HudFrame(3));
        Assert.Equal(502ul, MenuRoutes.HudFrame(4));
    }

    public new void Dispose()
    {
        MapNative.StateOverride = _previous;
        base.Dispose();
    }
}
