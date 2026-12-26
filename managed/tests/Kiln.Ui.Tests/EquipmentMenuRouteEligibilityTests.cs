// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ConfirmTestSuite;
using EntityScreenTestSuite;
using Kiln.FakeUi;
using Xunit;

using Kiln;

namespace EquipmentOverlayRouteTests;

[Collection(UiSerial.Name)]
public sealed class EquipmentMenuRouteEligibilityTests
{
    private static readonly GameScreen Menu = GameScreen.None with
    {
        State = GameUiState.Play, Hud = HudScreen.Backpack, Kind = ScreenKind.Inventory, Frame = 44
    };

    [Fact]
    public void OnlyKnownSharedMenuScreensMayHostLaunchOrReturn()
    {
        foreach (var hud in new[] { HudScreen.Character, HudScreen.Backpack, HudScreen.SkillTree, HudScreen.Map,
                     HudScreen.Journal, HudScreen.Social, HudScreen.InGameMenu, HudScreen.PlayerCrafting })
            Assert.True(EquipmentOverlayHost.EligibleScreen(Menu with { Hud = hud }));
        Assert.True(EquipmentOverlayHost.EligibleScreen(Menu with { Crafting = new CraftingScreen(false, 0, 9, true) }));
        foreach (var bad in new[] { Menu with { State = GameUiState.Load }, Menu with { PopupOpen = true },
                     Menu with { Hud = HudScreen.TextChat }, Menu with { Hud = HudScreen.SkillTreeRespec },
                     Menu with { Hud = HudScreen.CharacterCustomization }, Menu with { Hud = HudScreen.SystemMenu },
                     Menu with { Hud = HudScreen.NpcDialog }, Menu with { Hud = HudScreen.StorageChest },
                     Menu with { Frame = 0 }, Menu with { Crafting = new CraftingScreen(true, 8, 9, false) },
                     Menu with { Crafting = new CraftingScreen(false, 0, 0, false) { IsFactory = true } } })
            Assert.False(EquipmentOverlayHost.EligibleScreen(bad));
    }

    [Fact]
    public async Task PendingNativeQuestionOrEntityScreenBlocksTheSharedMenuEvenBeforeItDraws()
    {
        var previous = Backend.Current;
        FakeUiTable.Install();
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        FakeConfirm.Install();
        FakeEntityScreens.Install();
        UiConfirm.ResetForTests();
        UiEntityScreens.ResetForTests();
        UiKeyDispatch.ResetForTests();
        ConfirmPanel.ResetForTests();
        try
        {
            Assert.True(EquipmentOverlayHost.EligibleScreen(Menu));
            var ask = Ui.Confirm("Title", "Question", "Yes", "No", TestContext.Current.CancellationToken);
            Assert.Single(FakeConfirm.Requests);
            Assert.False(EquipmentOverlayHost.EligibleScreen(Menu));
            FakeConfirm.Deliver(UiConfirm.No);
            UiKeyDispatch.Drain();
            Assert.False(await ask);
            Assert.True(EquipmentOverlayHost.EligibleScreen(Menu));

            var open = Ui.OpenEntityScreen(new EntityId(500), EntityScreenKind.NpcCrafting, TestContext.Current.CancellationToken);
            Assert.Single(FakeEntityScreens.Requests);
            Assert.False(EquipmentOverlayHost.EligibleScreen(Menu));
            FakeEntityScreens.Deliver(UiEntityScreens.NotOpened, 6);
            UiKeyDispatch.Drain();
            Assert.False((await open).Ok);
            Assert.True(EquipmentOverlayHost.EligibleScreen(Menu));
        }
        finally
        {
            ConfirmPanel.ResetForTests();
            UiConfirm.ResetForTests();
            UiEntityScreens.ResetForTests();
            UiKeyDispatch.ResetForTests();
            Backend.Current = previous;
            UiNative.ResetForTests();
            FakeEntityScreens.Free();
            FakeConfirm.Free();
            FakeUiTable.Free();
        }
    }

    private static uint _flags, _held;
    private static byte _response;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe byte Pointer(UiNative.Pointer* p)
    {
        p->Flags = _flags;
        p->Held = _held;
        return _response;
    }

    [Fact]
    public unsafe void LaunchRequiresReleasedButtonsAndNoManagedDragEvenIfTheCursorIsHidden()
    {
        var previous = UiNative.DragOverride;
        UiNative.TableDrag table = default;
        UiNative.DragOverride = &table;
        try
        {
            Assert.False(EquipmentOverlayHost.PointerAvailable);
            Assert.False(EquipmentOverlayHost.PointerClear());
            table.PointerFn = &Pointer;
            Assert.True(EquipmentOverlayHost.PointerAvailable);
            (_flags, _held, _response) = (0, 0, 0);
            Assert.False(EquipmentOverlayHost.PointerClear());
            _response = 1;
            Assert.True(EquipmentOverlayHost.PointerClear());
            _flags = UiNative.PointerValid;
            Assert.True(EquipmentOverlayHost.PointerClear());
            for (_held = 1; _held < 8; ++_held) Assert.False(EquipmentOverlayHost.PointerClear());
            _held = 0;
            _flags |= UiNative.PointerDragging;
            Assert.False(EquipmentOverlayHost.PointerClear());
        }
        finally { UiNative.DragOverride = previous; }
    }
}
