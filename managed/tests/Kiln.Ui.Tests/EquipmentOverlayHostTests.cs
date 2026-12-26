// SPDX-License-Identifier: MIT
using Kiln.FakeUi;
using Xunit;

namespace Kiln.EquipmentOverlayTests;

[Collection(UiSerial.Name)]
public sealed class EquipmentOverlayHostTests : IDisposable
{
    private readonly Func<GameScreen> _oldScreen = EquipmentPanel.CurrentScreen;
    private readonly Func<(ulong Generation, ulong Frame)>? _oldTab = EquipmentPanel.CharacterTab;
    private readonly Action? _oldChanged = PlayerStorageMirror.SheetChanged;
    private GameScreen _screen = GameScreen.None with { State = GameUiState.Play, Hud = HudScreen.Backpack, Frame = 45 };
    private EquipmentOverlayHost.Menu _menu = new(HudScreen.Character, 45, 2, 15);
    private (uint World, ulong PopupFrame) _context = (2, 45);
    private static EquipmentSheet Sheet(uint view, uint sequence) => new(view, sequence,
        [new("test:ring", "Ring", "Accessories", new(11), default, 0, 0)], [], ItemsStatus.Done);

    public EquipmentOverlayHostTests()
    {
        PlayerStorageMirror.ResetForTests();
        PlayerStorageMirror.SheetChanged = EquipmentPanel.SheetChanged;
        PlayerStorageMirror.ReceiveSheet(Sheet(9, 1));
        EquipmentPanel.CurrentScreen = () => _screen;
        EquipmentPanel.CharacterTab = () => (15, 45);
        EquipmentOverlayHost.Install(() => _menu, () => _context);
        EquipmentPanel.Tick(_screen);
    }

    [Fact]
    public void AllSevenTabsCanChangeUnderOneOpeningHudWithoutClassicFocus()
    {
        foreach (var tab in new[] { HudScreen.Character, HudScreen.Backpack, HudScreen.PlayerCrafting, HudScreen.Map,
            HudScreen.Journal, HudScreen.Social, HudScreen.SkillTree })
        {
            _menu = _menu with { Tab = tab };
            if (tab == HudScreen.PlayerCrafting)
                _screen = _screen with { Crafting = new CraftingScreen(false, 0, 0, false) };
            EquipmentPanel.Tick(_screen);
            Assert.Equal(1u, EquipmentOverlayHost.Demand);
            Assert.True(EquipmentOverlayHost.TryRead(out var live));
            Assert.Equal(tab, live.Tab);
            Assert.Same(PlayerStorageMirror.Sheet, live.Sheet);
            Assert.Null(EquipmentPanel.Current);
            Assert.Equal(0u, EquipmentPanel.Capture);
            Assert.Equal(0u, EquipmentPanel.Demand);
        }
        EquipmentOverlayHost.Shutdown();
        Assert.Equal(0u, EquipmentOverlayHost.Demand);
        EquipmentPanel.Tick(_screen with { Crafting = null });
        Assert.Equal(1u, EquipmentPanel.Demand);
    }

    [Fact]
    public void AdjacentLagKeepsDemandButOnlyMatchingFramesMayDraw()
    {
        _screen = _screen with { Frame = 46 };
        EquipmentPanel.Tick(_screen);
        Assert.Equal(1u, EquipmentOverlayHost.Demand);
        Assert.False(EquipmentOverlayHost.TryRead(out _));
        _menu = new(HudScreen.Backpack, 46, 2, 16);
        Assert.False(EquipmentOverlayHost.TryRead(out _));
        _context = (2, 46);
        Assert.True(EquipmentOverlayHost.TryRead(out var current));
        Assert.Equal(16ul, current.Generation);
        Assert.Equal(HudScreen.Backpack, current.Tab);
        _screen = _screen with { Frame = 48 };
        EquipmentPanel.Tick(_screen);
        Assert.Equal(0u, EquipmentOverlayHost.Demand);
        Assert.False(EquipmentOverlayHost.TryRead(out _));
    }

    [Fact]
    public void WorldAndSheetAreRecheckedWithoutRelyingOnAnotherDraw()
    {
        _context = (3, 45);
        Assert.False(EquipmentOverlayHost.TryRead(out _));
        _menu = _menu with { World = 3 };
        Assert.False(EquipmentOverlayHost.TryRead(out _));
        EquipmentPanel.Tick(_screen);
        var newer = Sheet(9, 2);
        PlayerStorageMirror.ReceiveSheet(newer);
        Assert.True(EquipmentOverlayHost.TryRead(out var live));
        Assert.Same(newer, live.Sheet);
        PlayerStorageMirror.ReceiveSheet(Sheet(10, 1));
        Assert.Equal(0u, EquipmentOverlayHost.Demand);
        Assert.False(EquipmentOverlayHost.TryRead(out _));
        EquipmentPanel.Tick(_screen);
        Assert.Equal(1u, EquipmentOverlayHost.Demand);
        PlayerStorageMirror.ReceiveSheet(Sheet(10, 2) with { Slots = [] });
        Assert.Equal(0u, EquipmentOverlayHost.Demand);
        Assert.False(EquipmentOverlayHost.TryRead(out _));
    }

    [Fact]
    public void PopupsUnsupportedContextsAndUnrelatedScreensRetireDemand()
    {
        var good = _screen;
        foreach (var bad in new[] { good with { PopupOpen = true }, good with { State = GameUiState.Load },
            good with { Hud = HudScreen.InGame }, good with { Hud = HudScreen.SystemMenu },
            good with { Hud = HudScreen.TextChat }, good with { Hud = HudScreen.StorageChest },
            good with { Crafting = new CraftingScreen(true, 5, 0, false) } })
        {
            _screen = bad;
            Assert.False(EquipmentOverlayHost.TryRead(out _));
            EquipmentPanel.Tick(bad);
            Assert.Equal(0u, EquipmentOverlayHost.Demand);
            _screen = good;
            EquipmentPanel.Tick(good);
            Assert.Equal(1u, EquipmentOverlayHost.Demand);
        }
        _context = default;
        Assert.False(EquipmentOverlayHost.TryRead(out _));
        EquipmentPanel.Tick(good);
        Assert.Equal(0u, EquipmentOverlayHost.Demand);
        Assert.Null(EquipmentPanel.Current);
    }

    public void Dispose()
    {
        EquipmentOverlayHost.Shutdown();
        EquipmentPanel.Tick(GameScreen.None);
        EquipmentPanel.CurrentScreen = _oldScreen;
        EquipmentPanel.CharacterTab = _oldTab;
        PlayerStorageMirror.ResetForTests();
        PlayerStorageMirror.SheetChanged = _oldChanged;
    }
}
