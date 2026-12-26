// SPDX-License-Identifier: MIT
using Kiln;
using Xunit;

namespace MapTests;

public sealed class EquipmentMenuRouteTests : MapTestBase, IDisposable
{
    private readonly List<MapNative.Request> _asked = [];
    private MapStateData? _state;
    private static readonly (NavigationPage Page, HudScreen Tab, MapMenuTab Native)[] Routes =
    [
        (NavigationPage.Character, HudScreen.Character, MapMenuTab.Character),
        (NavigationPage.Backpack, HudScreen.Backpack, MapMenuTab.Inventory),
        (NavigationPage.World, HudScreen.Map, MapMenuTab.Map),
        (NavigationPage.Skills, HudScreen.SkillTree, MapMenuTab.Skills),
        (NavigationPage.Crafting, HudScreen.PlayerCrafting, MapMenuTab.Crafting),
        (NavigationPage.Journal, HudScreen.Journal, MapMenuTab.Journal)
    ];

    public EquipmentMenuRouteTests()
    {
        MapRuntime.IsClientOverride = () => true;
        MapControl.ResetForTests();
        MapControl.MainThreadOverride = () => true;
        MapNative.StateOverride = () => _state;
        MapControl.RequestOverride = (_, request, done) =>
        {
            _asked.Add(request);
            done(new MapNative.Result { Status = MapNative.Done });
            return (MapNative.Ok, (ulong)_asked.Count);
        };
    }

    [Fact]
    public void EveryOriginAndDestinationUseOnlyTheExistingMenuOrCollapseLocally()
    {
        foreach (var (_, origin, native) in Routes.Append((NavigationPage.Social, HudScreen.Social, MapMenuTab.Social)))
        {
            _state = EquipmentRoutesTests.State(MapNative.StateMenu, tab: (uint)native);
            if (origin == HudScreen.Map)
                _state = _state with { Flags = _state.Flags | MapNative.StateOpen, Screen = MapNative.ScreenStandalone };
            var expected = new EquipmentOverlayHost.Menu(origin, 41, 3, 12);
            Assert.Equal(expected, MapRuntime.OverlayMenu());
            foreach (var (page, tab, target) in Routes)
            {
                Assert.Equal(tab == origin, EquipmentOverlayHost.IsOrigin(page, origin));
                Assert.Equal(tab != origin, MenuRoutes.OverlayRoute(page, expected, false));
                Assert.Empty(_asked);
                Assert.Equal(tab != origin, MenuRoutes.OverlayRoute(page, expected, true));
                if (tab == origin) Assert.Empty(_asked);
                else
                {
                    var request = Assert.Single(_asked);
                    Assert.Equal(MapNative.OpSwitchTab, request.Op);
                    Assert.Equal((uint)target, request.Tab);
                    Assert.Equal(12ul, request.Generation);
                    Assert.Equal(3ul, request.Session);
                    _asked.Clear();
                }
            }
            foreach (var target in new[] { NavigationPage.None, NavigationPage.Social, NavigationPage.Equipment, (NavigationPage)999 })
            {
                Assert.False(EquipmentOverlayHost.IsOrigin(target, origin));
                Assert.False(MenuRoutes.OverlayRoute(target, expected, false));
                Assert.False(MenuRoutes.OverlayRoute(target, expected, true));
            }
            Assert.Empty(_asked);
            Assert.Equal(0, MapControl.Open);
        }
    }

    [Fact]
    public void AValidQueryDoesNotAuthorizeAStaleOrAmbiguousDispatch()
    {
        var good = EquipmentRoutesTests.State(MapNative.StateMenu, tab: (uint)MapMenuTab.Character);
        _state = good;
        var expected = MapRuntime.OverlayMenu();
        const NavigationPage to = NavigationPage.World;
        Assert.True(MenuRoutes.OverlayRoute(to, expected, false));
        foreach (var change in new[] { good with { Session = 4 }, good with { Generation = 13 },
            good with { Tab = (uint)MapMenuTab.Inventory }, good with { Frame = 40 }, good with { Frame = 42 },
            good with { Pending = 1 }, good with { Flags = good.Flags | MapNative.StateClosing },
            good with { Flags = good.Flags | MapNative.StateKilnClosing }, good with { Flags = MapNative.StateInGame },
            good with { Ops = 1u << (int)MapNative.OpOpenMenu }, good with { Ops = 0 }, null })
        {
            _state = change;
            Assert.False(MenuRoutes.OverlayRoute(to, expected, false));
            Assert.False(MenuRoutes.OverlayRoute(to, expected, true));
        }
        _state = good;
        foreach (var bad in new[] { expected with { World = 0 }, expected with { Generation = 0 },
            expected with { Frame = 0 }, expected with { Tab = HudScreen.Invalid }, default })
            Assert.False(MenuRoutes.OverlayRoute(to, bad, true));
        Assert.Empty(_asked);
    }

    [Fact]
    public void PendingMapInteractionAndExistingMapMenuBlockAdmissionAndHandoff()
    {
        _state = EquipmentRoutesTests.State(MapNative.StateOpen | MapNative.StateMenu, screen: MapNative.ScreenMenuTab,
            tab: (uint)MapMenuTab.Map);
        var origin = MapRuntime.OverlayMenu();
        Assert.Equal(HudScreen.Map, origin.Tab);
        MapPopup.Open(Click(), []);
        Assert.Equal(default, MapRuntime.OverlayMenu());
        Assert.False(MenuRoutes.OverlayRoute(NavigationPage.Backpack, origin, true));
        MapPopup.Close();
        Assert.Equal(origin, MapRuntime.OverlayMenu());
        MapRuntime.Press(MapButton.Left, KeyMods.None, new(600, 500));
        Assert.Equal(default, MapRuntime.OverlayMenu());
        Assert.False(MenuRoutes.OverlayRoute(NavigationPage.Backpack, origin, true));
        MapRuntime.Dispatch();
        Assert.Equal(origin, MapRuntime.OverlayMenu());
        Assert.Empty(_asked);
    }

    [Fact]
    public void OffThreadAndImmediateRefusalsDoNotClaimAnAcceptedHandoff()
    {
        _state = EquipmentRoutesTests.State(MapNative.StateMenu, tab: (uint)MapMenuTab.Inventory);
        var origin = MapRuntime.OverlayMenu();
        MapControl.MainThreadOverride = () => false;
        Assert.False(MenuRoutes.OverlayRoute(NavigationPage.Character, origin, true));
        Assert.Empty(_asked);
        MapControl.MainThreadOverride = () => true;
        MapControl.RequestOverride = (_, request, _) =>
        {
            _asked.Add(request);
            return (MapNative.BufferTooSmall, 0);
        };
        Assert.False(MenuRoutes.OverlayRoute(NavigationPage.Character, origin, true));
        Assert.Equal(MapNative.OpSwitchTab, Assert.Single(_asked).Op);
        Assert.Equal(0, MapControl.Open);
        Assert.Contains(Logs, s => s.Contains("WrongThread"));
        Assert.Contains(Logs, s => s.Contains("QueueFull"));
    }

    [Theory]
    [InlineData(MapControlRefusal.StaleScreen)]
    [InlineData(MapControlRefusal.StaleSession)]
    [InlineData(MapControlRefusal.Closing)]
    public async Task DelayedRefusalDoesNotRetryOrCrossSessions(MapControlRefusal reason)
    {
        _state = EquipmentRoutesTests.State(MapNative.StateMenu, tab: (uint)MapMenuTab.Character);
        var origin = MapRuntime.OverlayMenu();
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        MapCalls.TestLog = (_, message) =>
        {
            if (message.Contains("Equipment tab")) completion.TrySetResult(message);
        };
        Action<MapNative.Result>? finish = null;
        MapControl.RequestOverride = (_, request, done) =>
        {
            _asked.Add(request);
            finish = done;
            return (MapNative.Ok, 1);
        };
        Assert.True(MenuRoutes.OverlayRoute(NavigationPage.Backpack, origin, true));
        Assert.False(MenuRoutes.OverlayRoute(NavigationPage.Backpack, origin, true));
        Assert.Equal(1, MapControl.Open);
        Assert.False(completion.Task.IsCompleted);
        _state = _state with { Session = 4, Generation = 13 };
        Assert.NotNull(finish);
        finish(new MapNative.Result { Status = MapNative.Refused, Why = (uint)reason });
        var log = await completion.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Contains(reason.ToString(), log);
        Assert.Single(_asked);
        Assert.Equal(0, MapControl.Open);
    }

    public new void Dispose()
    {
        MapNative.StateOverride = null;
        MapControl.ResetForTests();
        base.Dispose();
    }
}
