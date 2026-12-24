// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.EquipmentLauncherTests;

public sealed class HeaderTests
{
    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1920, 1080)]
    [InlineData(1920, 1200)]
    [InlineData(2560, 1440)]
    [InlineData(3440, 1440)]
    [InlineData(3840, 2160)]
    [InlineData(5120, 1440)]
    public void MeasuredContentStaysBetweenNextPromptAndSafeEdge(int width, int height)
    {
        // Fixture reservations in client pixels, not an estimate of native geometry.
        foreach (bool inset in new[] { false, true })
        foreach (float scale in new[] { .8f, 1f, 1.25f })
        foreach (float text in new[] { 1f, 1.35f })
        foreach (bool pad in new[] { false, true })
        foreach (bool longer in new[] { false, true })
        {
            var s = MathF.Min(width / 1920f, height / 1080f) * scale;
            float top = inset ? 9 : 0, limit = width - (inset ? 64 : 32);
            float next = limit - 560 * s, divider = top + 96 * s;
            var label = ((longer ? 238 : 126) * s * text, 23 * s * text);
            var hint = ((pad ? 68 : 25) * s * text, (pad ? 26 : 18) * s * text);
            var p = Assert.IsType<EquipmentLauncher.Placement>(EquipmentLauncher.Layout(
                width, height, next, limit, top, divider, s, label, hint));
            var box = p.Bounds;
            Assert.True(box.X > next && box.Right < limit && box.Y > top && box.Bottom < divider);
            Assert.True(p.Caption.W >= label.Item1 && p.Caption.H >= label.Item2);
            Assert.True(p.Key.W >= hint.Item1 && p.Key.H >= hint.Item2);
            Assert.True(p.Stacked ? p.Key.Bottom < p.Caption.Y : p.Caption.Right < p.Key.X);
            foreach (var part in new[] { p.Key, p.Caption })
                Assert.True(part.X > box.X && part.Y > box.Y && part.Right < box.Right && part.Bottom < box.Bottom);
            Assert.True(box.Contains(box.X, box.Y));
            Assert.False(box.Contains(box.Right, box.Y));
            Assert.False(box.Contains(box.X, box.Bottom));
        }
    }

    [Fact]
    public void StackAboveCaptionOrSuppressWithoutClippingOrGuessing()
    {
        static EquipmentLauncher.Placement? At(float next, float divider, float width = 256) =>
            EquipmentLauncher.Layout(3840, 2160, next, 3750, 10, divider, 2, (width, 60), (80, 35));
        Assert.False(At(3000, 210)!.Value.Stacked);
        Assert.True(At(3410, 210)!.Value.Stacked);
        Assert.Null(At(3410, 145)); // room for the caption but no space for two rows
        Assert.Null(At(3600, 230));
        Assert.Null(At(3000, 29)); // 4K regression: a 19-pixel strip cannot hold a 60-pixel caption
        Assert.Null(At(float.NaN, 210));
        Assert.Null(At(0, 210));
        Assert.Null(At(3000, 2300));
        Assert.Null(At(3000, 210, float.PositiveInfinity));
    }

    [Fact]
    public void ActivationRequiresNeutralThenAnOwnedPressAndReleaseInsideStableBounds()
    {
        var p = EquipmentLauncher.Layout(1920, 1080, 1550, 1880, 10, 100, 1, (120, 22), (28, 18))!.Value;
        var x = p.Caption.X;
        var y = p.Caption.Y;
        var gesture = new EquipmentLauncher.Gesture();
        Assert.False(gesture.Update(p, true, true, x, y)); // held on first draw
        Assert.False(gesture.Update(p, true, false, x, y));
        Assert.False(gesture.Update(p, true, true, x, y));
        Assert.True(gesture.Update(p, true, false, x, y));
        Assert.False(gesture.Update(p, true, false, x, y));
        Assert.False(gesture.Update(p, true, true, 10, y));
        Assert.False(gesture.Update(p, true, false, x, y));
        Assert.False(gesture.Update(p, true, true, x, y));
        Assert.False(gesture.Update(p, true, true, p.Bounds.Right, y));
        Assert.False(gesture.Update(p, true, false, x, y));
        Assert.False(gesture.Update(p, true, true, x, y));
        Assert.False(gesture.Update(p, false, false, x, y));
        Assert.False(gesture.Update(p, true, false, x, y));
        Assert.False(gesture.Update(p, true, true, x, y));
        Assert.False(gesture.Update(p with { Stacked = true }, true, false, x, y));
        Assert.False(gesture.Update(null, true, false, x, y));
    }
}

[Collection(UiSerial.Name)]
public sealed unsafe class LauncherBindingTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly string _root = KilnPaths.Root;
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "kiln-launcher-" + Guid.NewGuid().ToString("N"));
    private static HudScreen _hud;
    private static uint _popup;

    public LauncherBindingTests()
    {
        Directory.CreateDirectory(Path.Combine(_temp, "config"));
        KilnPaths.Root = _temp;
        KilnPaths.Config = null!;
        FakeUiTable.Install();
        Backend.Current = new HudReflectionBackend(new FakeUiTable.Backend(), FakeHudTypes.Default);
        UiNative.ResetForTests();
        _hud = HudScreen.InGame;
        _popup = 0;
        FakeUiTable.Table->Base.Base.Base.GetScreen = &Screen;
        UiNative.PopupsOverride = &Popups;
    }

    public void Dispose()
    {
        UiNative.PopupsOverride = null;
        UiNative.ResetForTests();
        FakeUiTable.Free();
        Backend.Current = _previous;
        KilnPaths.Root = _root;
        KilnPaths.Config = null!;
        Directory.Delete(_temp, true);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Screen(UiNative.Screen* s)
    {
        s->UiState = (byte)GameUiState.Play;
        s->HudScreen = (byte)_hud;
        s->Frame = 123;
        s->Available = 1;
        return UiNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Popups(UiNative.Popups* p)
    {
        p->Flags = _popup;
        p->Available = 1;
        p->Frame = 123;
        return UiNative.Ok;
    }

    private static UiNative.Key Key(string chord)
    {
        var k = KeyChord.Parse(chord);
        return new UiNative.Key { Size = (uint)sizeof(UiNative.Key), Vk = k.VirtualKey, Mods = (uint)k.Mods, Down = 1 };
    }

    [Fact]
    public void OnlyLiveGameplayConsumesFreshF8AndReleaseStillClearsAfterAdmissionEnds()
    {
        var count = 0;
        var key = Key("F8");
        using (var launcher = new EquipmentLauncher(() => count++))
        {
            Assert.False(UiEngine.Key(key)); // no slots
            launcher.SetAvailable(true);
            Assert.Equal("F8", launcher.Prompt(false));
            Assert.Empty(launcher.Prompt(true));
            Assert.False(UiEngine.Key(key with { TextInput = 1 }));
            Assert.False(UiEngine.Key(key with { Captured = 1 }));
            FakeUiTable.MenuOpen = true;
            Assert.False(UiEngine.Key(key));
            FakeUiTable.MenuOpen = false;
            UiNative.PopupsOverride = null;
            Assert.False(UiEngine.Key(key));
            UiNative.PopupsOverride = &Popups;
            _popup = 1;
            Assert.False(UiEngine.Key(key));
            _popup = 0;
            Assert.True(UiEngine.Key(key));
            Assert.True(UiEngine.Key(key with { Repeat = 1 }));
            Assert.Equal(1, count);
            launcher.SetAvailable(false);
            Assert.True(launcher.IsDown);
            UiEngine.Key(key with { Down = 0 });
            Assert.False(launcher.IsDown);
            Assert.False(UiEngine.Key(key));
        }
        Assert.Null(KeyBindings.Find(EquipmentLauncher.Id));
    }

    [Theory]
    [InlineData(HudScreen.Social)]
    [InlineData(HudScreen.Map)]
    [InlineData(HudScreen.Journal)]
    [InlineData(HudScreen.PlayerCrafting)]
    [InlineData(HudScreen.Backpack)]
    [InlineData(HudScreen.Character)]
    [InlineData(HudScreen.SkillTree)]
    [InlineData(HudScreen.InGameMenu)]
    [InlineData(HudScreen.CharacterCustomization)]
    [InlineData(HudScreen.SkillTreeRespec)]
    [InlineData(HudScreen.TextChat)]
    [InlineData(HudScreen.Rename)]
    [InlineData(HudScreen.InfoPopup)]
    [InlineData(HudScreen.StorageChest)]
    [InlineData(HudScreen.Invalid)]
    [InlineData(HudScreen.NoUi)]
    public void NativeAndNestedScreensCannotEnterEvenBeforeTheNextTick(HudScreen screen)
    {
        int count = 0;
        using var launcher = new EquipmentLauncher(() => count++);
        launcher.SetAvailable(true);
        _hud = screen;
        Assert.False(UiEngine.Key(Key("F8")));
        Assert.False(launcher.IsDown);
        Assert.Equal(0, count);
    }

    [Fact]
    public void ConflictsAndRemapsTrackBothDevicesWithoutChangingOtherActions()
    {
        int opened = 0, existing = 0;
        using var launcher = new EquipmentLauncher(() => opened++);
        launcher.SetAvailable(true);
        var b = Assert.IsType<KeyBinding>(KeyBindings.Find(EquipmentLauncher.Id));
        using var other = KeyBindings.RegisterSlots("fixture.equipment.other", "F7",
            new Dictionary<string, string> { ["keyboard.alt"] = "F8" }, () => existing++);
        Assert.Empty(launcher.Prompt(false));
        Assert.True(UiEngine.Key(Key("F8")));
        UiEngine.Key(Key("F8") with { Down = 0 });
        Assert.Equal(1, existing);
        Assert.Equal(0, opened);
        Assert.True(KeyBindings.RebindSlot(b.Id, "controller", "Pad:LS+Y"));
        var pad = Key("Pad:LS+Y");
        Assert.Equal("LS+Y", launcher.Prompt(true));
        Assert.True(EquipmentLauncher.AllowPress(b, pad.Vk, 0, (KeyMods)pad.Mods, false));
        Assert.False(EquipmentLauncher.AllowPress(b, pad.Vk, 0, (KeyMods)pad.Mods, true));
        using var padConflict = KeyBindings.Register("fixture.equipment.pad", "Pad:LS+Y", null);
        Assert.Empty(launcher.Prompt(true));
        Assert.False(EquipmentLauncher.AllowPress(b, pad.Vk, 0, (KeyMods)pad.Mods, false));
        Assert.True(KeyBindings.RebindSlot(b.Id, "keyboard", "Ctrl+K"));
        Assert.Equal("Ctrl+K", launcher.Prompt(false));
        Assert.True(UiEngine.Key(Key("Ctrl+K")));
        UiEngine.Key(Key("Ctrl+K") with { Down = 0 });
        Assert.Equal(1, opened);
        Assert.True(KeyBindings.RebindSlot(b.Id, "keyboard", "None"));
        Assert.Empty(launcher.Prompt(false));
        Assert.False(UiEngine.Key(Key("Ctrl+K")));
        Assert.Equal("F8", other.Assignments[1].Key.ToString());
    }

    [Theory]
    [InlineData("Pad:LS+Y", true)]
    [InlineData("Pad:RS+X", true)]
    [InlineData("Pad:LB+Y", false)]
    [InlineData("Pad:RB", false)]
    [InlineData("Pad:B", false)]
    [InlineData("Pad:LS+Back", false)]
    [InlineData("Pad:X", false)]
    [InlineData("E", false)]
    [InlineData("N", false)]
    [InlineData("Alt+F4", false)]
    [InlineData("Ctrl+K", true)]
    [InlineData("Shift+F8", true)]
    [InlineData("Mouse5", true)]
    public void ReservedAndAccidentalInputsStayWithTheGame(string chord, bool expected) =>
        Assert.Equal(expected, EquipmentLauncher.Supported(KeyChord.Parse(chord)));

    [Fact]
    public void RenderUsesOnlyMeasuredCaptionAndPromptAndWithdrawsWhenSpaceIsLost()
    {
        var ui = new UiDraw { Frame = new UiNative.Frame { Width = 3840, Height = 2160, DpiScale = 2 } };
        Assert.Null(EquipmentLauncher.DrawInStrip(ui, 3700, 3750, 10, 30, "Equipment", "F8", false, false));
        Assert.Empty(FakeUiTable.Texts);
        Assert.NotNull(EquipmentLauncher.DrawInStrip(ui, 3100, 3750, 10, 205, "Equipment", "F8", false, true));
        Assert.Contains("Equipment", FakeUiTable.Texts);
        Assert.Contains("F8", FakeUiTable.Texts);
        Assert.DoesNotContain("Character", FakeUiTable.Texts);
        FakeUiTable.Texts.Clear();
        Assert.NotNull(EquipmentLauncher.DrawInStrip(ui, 3100, 3750, 10, 205, "Ausrüstung", "LS+Y", true, false));
        Assert.Contains("LS+Y", FakeUiTable.Texts);
        Assert.Contains("Ausrüstung", FakeUiTable.Texts);
    }
}
