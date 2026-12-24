// SPDX-License-Identifier: MIT
using Kiln;
using Xunit;

namespace MapTests;

public sealed class EquipmentOverlayMenuTests : MapTestBase, IDisposable
{
    private readonly Func<MapStateData?>? _previous = MapNative.StateOverride;
    private MapStateData? _state;

    public EquipmentOverlayMenuTests() => MapNative.StateOverride = () => _state;

    [Theory]
    [InlineData(MapMenuTab.Character, HudScreen.Character)]
    [InlineData(MapMenuTab.Inventory, HudScreen.Backpack)]
    [InlineData(MapMenuTab.Crafting, HudScreen.PlayerCrafting)]
    [InlineData(MapMenuTab.Skills, HudScreen.SkillTree)]
    [InlineData(MapMenuTab.Journal, HudScreen.Journal)]
    [InlineData(MapMenuTab.Social, HudScreen.Social)]
    [InlineData(MapMenuTab.Map, HudScreen.Map)]
    public void SelectedTabCarriesTheNativeFrameGenerationAndWorld(MapMenuTab tab, HudScreen expected)
    {
        _state = EquipmentRoutesTests.State(MapNative.StateMenu, tab: (uint)tab);
        Assert.Equal(new EquipmentOverlayHost.Menu(expected, 41, 3, 12), MapRuntime.OverlayMenu());
        if (tab != MapMenuTab.Map) return;
        foreach (var kind in new[] { MapNative.ScreenMenuTab, MapNative.ScreenStandalone })
        {
            _state = _state with { Flags = MapNative.StateOpen | MapNative.StateMenu, Screen = kind };
            Assert.Equal(HudScreen.Map, MapRuntime.OverlayMenu().Tab);
        }
    }

    [Fact]
    public void UnknownOrChangingMenuAndMissingOpenerNeverProduceATarget()
    {
        var state = EquipmentRoutesTests.State(MapNative.StateMenu, tab: (uint)MapMenuTab.Character);
        foreach (var bad in new[] { state with { Flags = 0 }, state with { Pending = 1 }, state with { Ops = 0 },
            state with { Tab = 0 }, state with { Tab = (uint)MapMenuTab.Other }, state with { Tab = 1000 },
            state with { Flags = state.Flags | MapNative.StateClosing },
            state with { Flags = state.Flags | MapNative.StateKilnClosing },
            state with { Flags = state.Flags | MapNative.StateInGame },
            state with { Flags = state.Flags | MapNative.StateOpen, Screen = MapNative.ScreenMenuTab },
            state with { Screen = MapNative.ScreenStandalone }, state with { Frame = 0 }, state with { Session = 0 },
            state with { Session = uint.MaxValue + 1ul }, state with { Generation = 0 }, null })
        {
            _state = bad;
            Assert.Equal(default, MapRuntime.OverlayMenu());
        }
    }

    public new void Dispose()
    {
        MapNative.StateOverride = _previous;
        base.Dispose();
    }
}
