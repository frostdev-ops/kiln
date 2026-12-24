// SPDX-License-Identifier: MIT

using Kiln;
using Xunit;

namespace MapTests;

public sealed class EquipmentRoutesTests : MapTestBase, IDisposable
{
    internal MapStateData? StateData;
    internal readonly List<MapNative.Request> Asked = new();
    internal readonly List<Action<MapNative.Result>> Dones = new();


    private const uint LegacyOps = (1u << 1) | (1u << 2) | (1u << 3) | (1u << 4);
    private const uint AllOps = LegacyOps | (1u << (int)MapNative.OpOpenMenu);

    public EquipmentRoutesTests()
    {
        MapRuntime.IsClientOverride = () => true;
        MapControl.ResetForTests();
        MapControl.MainThreadOverride = () => true;
        StateData = State(MapNative.StateOpen | MapNative.StateMenu, screen: MapNative.ScreenStandalone, tab: 1);
        MapNative.StateOverride = () => StateData;
        MapControl.RequestOverride = (_, q, done) =>
        {
            Asked.Add(q);
            Dones.Add(done);
            return (MapNative.Ok, (ulong)Asked.Count);
        };
    }

    internal static MapStateData State(uint flags, ulong gen = 12, ulong session = 3, uint screen = 0, uint tab = 0,
        uint ops = AllOps, string reason = "") =>
        new(flags | MapNative.StateZoom, 41, session, gen, screen, tab, ops, 0, reason) { ZoomStep = 2, ZoomSteps = 4 };

    [Fact]
    public async Task EquipmentRequiresFreshPlayableHudAndNoPendingRequest()
    {
        var hud = State(MapNative.StateInGame);
        StateData = hud;
        Assert.Equal(41ul, MenuRoutes.HudFrame(3));
        foreach (var s in new[] { State(MapNative.StateMenu), State(MapNative.StateOpen), hud with { Pending = 1 },
            hud with { Frame = 0 }, hud with { Session = 0 }, hud with { Ops = LegacyOps }, hud with { Tab = 6 },
            hud with { Screen = MapNative.ScreenStandalone }, hud with { Screen = MapNative.ScreenMenuTab },
            State(MapNative.StateInGame | MapNative.StateClosing), State(MapNative.StateInGame | MapNative.StateKilnClosing), null })
        {
            StateData = s;
            Assert.Equal(0ul, MenuRoutes.HudFrame(3));
            var request = MenuRoutes.Request(NavigationPage.Character, 3);
            Assert.Empty(Asked);
            await request;
        }
    }

    [Fact]
    public async Task ObservingAnyNativeTabNeverQueuesATransfer()
    {
        foreach (var tab in new[] { MapMenuTab.Social, MapMenuTab.Map, MapMenuTab.Journal, MapMenuTab.Crafting,
            MapMenuTab.Inventory, MapMenuTab.Character, MapMenuTab.Skills, MapMenuTab.Other })
        {
            StateData = tab == MapMenuTab.Map
                ? State(MapNative.StateMenu | MapNative.StateOpen, screen: MapNative.ScreenMenuTab, tab: (uint)tab)
                : State(MapNative.StateMenu, tab: (uint)tab);
            Assert.Equal(0ul, MenuRoutes.HudFrame(3));
            var request = MenuRoutes.Request(NavigationPage.Backpack, 3);
            Assert.Empty(Asked);
            await request;
        }
    }

    [Fact]
    public async Task WorldCloseSuccessAloneCannotAdmitEquipment()
    {
        var world = State(MapNative.StateOpen | MapNative.StateMenu, screen: MapNative.ScreenStandalone,
            tab: (uint)MapMenuTab.Map);
        StateData = world;
        // A separate caller asks to close World. Success can arrive while the native menu fades.
        var close = Map.Close(new MapScreen(world.Session, world.Generation));
        Assert.Equal(MapNative.OpClose, Assert.Single(Asked).Op);
        StateData = world with { Flags = world.Flags | MapNative.StateClosing | MapNative.StateKilnClosing };
        Assert.Single(Dones)(Result(MapNative.Done, 0, "closing"));
        Assert.True((await close).Ok);
        Assert.Equal(0ul, MenuRoutes.HudFrame(3));
        StateData = State(0); // The map can return to a non-playable screen.
        Assert.Equal(0ul, MenuRoutes.HudFrame(3));
        StateData = State(MapNative.StateInGame);
        Assert.Equal(41ul, MenuRoutes.HudFrame(3));
        Assert.Single(Asked);
    }

    private static unsafe MapNative.Result Result(uint status, uint why, string text)
    {
        var r = new MapNative.Result { Size = (uint)sizeof(MapNative.Result), Status = status, Why = why };
        var b = System.Text.Encoding.UTF8.GetBytes(text);
        for (var i = 0; i < b.Length && i < MapNative.ReasonBytes - 1; i++) r.Reason[i] = b[i];
        return r;
    }

    [Fact]
    public async Task EquipmentRoutesOnlySixUnchangedDestinationsThroughOpenMenu()
    {
        StateData = State(MapNative.StateInGame);
        foreach (var (page, stock) in new[] { (NavigationPage.World, MapMenuTab.Map), (NavigationPage.Journal, MapMenuTab.Journal),
            (NavigationPage.Crafting, MapMenuTab.Crafting), (NavigationPage.Backpack, MapMenuTab.Inventory),
            (NavigationPage.Character, MapMenuTab.Character), (NavigationPage.Skills, MapMenuTab.Skills) })
        {
            var result = MenuRoutes.Request(page, 3);
            var r = Assert.Single(Asked);
            Assert.Equal(MapNative.OpOpenMenu, r.Op);
            Assert.Equal((uint)stock, r.Tab);
            Assert.Equal(MapNative.ScreenMenuTab, r.Screen);
            Assert.Equal(3ul, r.Session);
            Assert.Equal(0ul, r.Generation);
            Assert.False(result.IsCompleted);
            Assert.Single(Dones)(Result(MapNative.Done, 0, "selected"));
            await result;
            Asked.Clear();
            Dones.Clear();
        }
        foreach (var page in new[] { NavigationPage.None, NavigationPage.Social, NavigationPage.Equipment, (NavigationPage)100 })
            await MenuRoutes.Request(page, 3);
        Assert.Empty(Asked);
        StateData = null;
        await MenuRoutes.Request(NavigationPage.Character, 3);
        Assert.Empty(Asked);
    }

    [Fact]
    public async Task SessionChangeAfterRequestNeverRetriesInReplacementWorld()
    {
        StateData = State(MapNative.StateInGame, session: 15);
        var result = MenuRoutes.Request(NavigationPage.Backpack, 15);
        Assert.Equal(15ul, Assert.Single(Asked).Session);
        StateData = State(MapNative.StateInGame, session: 16);
        Assert.Single(Dones)(Result(MapNative.Refused, (uint)MapControlRefusal.StaleSession, "world changed"));
        await result;
        Assert.Single(Asked);
        Assert.Equal(0, MapControl.Open);
    }

    [Fact]
    public async Task StaleVisitCannotOpenInAnotherPositiveSession()
    {
        StateData = State(MapNative.StateInGame, session: 19);
        Assert.Equal(0ul, MenuRoutes.HudFrame(18));
        await MenuRoutes.Request(NavigationPage.Character, 18);
        Assert.Empty(Asked);
        Assert.Equal(41ul, MenuRoutes.HudFrame(19));
    }

    public new void Dispose()
    {
        MapNative.StateOverride = null;
        MapControl.ResetForTests();
        base.Dispose();
    }
}
