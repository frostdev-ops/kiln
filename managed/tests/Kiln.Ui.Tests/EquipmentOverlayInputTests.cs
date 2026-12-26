// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.EquipmentOverlayTests;

[Collection(UiSerial.Name)]
public sealed unsafe class EquipmentOverlayInputTests : IDisposable
{
    private readonly IKilnBackend _backend = Backend.Current;
    private readonly delegate* unmanaged[Cdecl]<UiNative.Popups*, int> _popups = UiNative.PopupsOverride;
    private readonly Func<GameScreen> _previous = EquipmentPanel.CurrentScreen;
    private readonly string _config = KilnPaths.Config;
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("kiln-overlay-input-");
    private readonly EquipmentLauncher _launcher;
    private readonly KeyBinding _binding;
    private int _opened, _released;
    private readonly List<bool> _signals = [];
    private static readonly GameScreen Hud = GameScreen.None with
    {
        State = GameUiState.Play, Hud = HudScreen.InGame, Kind = ScreenKind.InGame, Frame = 41
    };
    private GameScreen _screen = Hud with { Hud = HudScreen.Character };

    public EquipmentOverlayInputTests()
    {
        KilnPaths.Config = _temp.FullName;
        FakeUiTable.Install();
        Backend.Current = new HudReflectionBackend(new FakeUiTable.Backend(), FakeHudTypes.Default);
        UiNative.ResetForTests();
        FakeUiTable.Table->Base.Base.Base.SubscribeUiTick = &Subscribe;
        FakeUiTable.Table->Base.Base.Base.GetScreen = &Gameplay;
        UiNative.PopupsOverride = &Popups;
        EquipmentPanel.CurrentScreen = () => _screen;
        EquipmentOverlayHost.Install(static () => default);
        _launcher = new EquipmentLauncher(() => _opened++);
        _launcher.SetAvailable(true);
        _binding = Assert.IsType<KeyBinding>(KeyBindings.Find(EquipmentLauncher.Id));
        _binding.OnRelease = () => _released++;
    }

    public void Dispose()
    {
        _launcher.Dispose();
        EquipmentOverlayHost.Shutdown();
        EquipmentPanel.CurrentScreen = _previous;
        UiNative.PopupsOverride = _popups;
        UiNative.ResetForTests();
        Backend.Current = _backend;
        FakeUiTable.Free();
        KilnPaths.Config = _config == Path.Combine(KilnPaths.Root, "config") ? null! : _config;
        _temp.Delete(true);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Subscribe(ulong owner, delegate* unmanaged[Cdecl]<UiNative.Screen*, void*, void> tick,
        void* user, ulong* handle) { *handle = 1; return UiNative.Ok; }

    // Any later gameplay check sees a valid HUD. A menu edge still has to
    // terminate in the launcher route when the overlay declines the signal.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Gameplay(UiNative.Screen* p)
    {
        p->Available = 1;
        p->Frame = Hud.Frame;
        p->UiState = (byte)Hud.State;
        p->HudScreen = (byte)Hud.Hud;
        return UiNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Popups(UiNative.Popups* p)
    {
        p->Available = 1;
        p->Frame = Hud.Frame;
        return UiNative.Ok;
    }

    private KeyChord Assign(string name)
    {
        var key = KeyChord.Parse(name);
        Assert.True(KeyBindings.RebindSlot(_binding.Id, key.IsPad ? "controller" : "keyboard", name));
        return key;
    }

    private bool? Press(KeyChord key, bool repeat = false, bool captured = false) =>
        EquipmentOverlayInput.TryPress(_binding, key.VirtualKey, 0, key.Mods, key.IsPad, captured, repeat,
            key.IsPad ? key.VirtualKey | (1u << 16) : key.VirtualKey, pad => { _signals.Add(pad); return true; });

    [Theory]
    [InlineData("Shift+F8")]
    [InlineData("Mouse5")]
    [InlineData("Pad:LS+X")]
    [InlineData("Pad:LS+Y")]
    [InlineData("Pad:RS+X")]
    [InlineData("Pad:RS+Y")]
    public void OneSignalUntilPhysicalReleaseEvenAfterClosingAndRebinding(string name)
    {
        var key = Assign(name);
        _launcher.SetAvailable(false); // a native menu disables the gameplay launcher
        Assert.False(Press(key, captured: true));
        Assert.False(Press(key, repeat: true));
        Assert.Empty(_signals);
        Assert.True(Press(key));
        Assert.True(_binding.IsDown);
        Assert.True(Press(key, repeat: true));
        Assert.False(Press(key));
        Assert.Equal(key.IsPad, Assert.Single(_signals));
        _screen = Hud;
        _launcher.SetAvailable(true);
        var input = new UiNative.Key { Vk = key.VirtualKey, Mods = (uint)key.Mods, Down = 1 };
        Assert.False(UiEngine.Key(input, 1));
        Assert.True(UiEngine.Key(input with { Repeat = 1 }, 1));
        Assert.True(KeyBindings.RebindSlot(_binding.Id, key.IsPad ? "controller" : "keyboard", "None"));
        var up = input with { Down = 0, Mods = 0, Captured = 1 };
        if (key.IsPad)
        {
            Assert.False(UiEngine.Key(up, 0));
            Assert.True(_binding.IsDown);
        }
        Assert.False(UiEngine.Key(up, 1));
        UiKeyDispatch.Drain();
        Assert.False(_binding.IsDown);
        Assert.Equal(0, _binding.TakePresses());
        Assert.Equal(0, _opened);
        Assert.Equal(0, _released);
    }

    [Theory]
    [InlineData("Shift+F8")]
    [InlineData("Mouse5")]
    [InlineData("Pad:RS+Y")]
    public void HiddenLauncherNeverFallsThroughToAnAlreadyRestoredHud(string name)
    {
        var key = Assign(name);
        var input = new UiNative.Key { Vk = key.VirtualKey, Mods = (uint)key.Mods, Down = 1 };
        Assert.True(EquipmentLauncher.AllowPress(_binding, key.VirtualKey, 0, key.Mods, false));
        Assert.False(UiEngine.Key(input, 1));
        _screen = Hud;
        UiKeyDispatch.Drain();
        Assert.False(_binding.IsDown);
        Assert.Equal(0, _binding.TakePresses());
        Assert.Equal(0, _opened);
        Assert.Null(Press(key)); // only a fresh gameplay edge can use normal dispatch
        if (!key.IsPad)
        {
            Assert.True(UiEngine.Key(input));
            Assert.Equal(1, _opened);
            UiEngine.Key(input with { Down = 0 });
        }
    }

    [Fact]
    public void RemappedReservedInputsConflictsAndUnrelatedActionsStayOutOfTheLauncher()
    {
        Assert.Empty(_launcher.Prompt(true));
        var key = Assign("Shift+F8");
        Assert.False(Press(KeyChord.Parse("F8")));
        using var other = KeyBindings.RegisterSlots("fixture.overlay.other", "F7",
            new Dictionary<string, string> { ["keyboard.alt"] = "Shift+F8", ["controller"] = "Pad:RS" }, null);
        Assert.Null(EquipmentOverlayInput.TryPress(other, key.VirtualKey, 0, key.Mods, false, false, false,
            key.VirtualKey, _ => throw new InvalidOperationException()));
        Assert.False(Press(key));
        Assert.False(Press(Assign("Pad:RS+Y")));
        foreach (var name in new[] { "Escape", "Mouse4", "Q", "E", "Pad:RS", "Pad:LS", "Pad:A", "Pad:B",
            "Pad:Back", "Pad:LB", "Pad:RB", "Pad:X", "Pad:Y", "Pad:LB+Y" })
            Assert.False(Press(Assign(name)));
        var supported = Assign("Mouse5");
        _screen = Hud with { Hud = HudScreen.Backpack, PopupOpen = true };
        Assert.False(Press(supported));
        _screen = Hud with { Hud = HudScreen.Backpack };
        _binding.Enabled = false;
        Assert.False(Press(supported));
        Assert.Empty(_signals);
        Assert.False(_binding.IsDown);
    }
}
