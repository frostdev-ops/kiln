// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.EquipmentOverlayTests;

// Use the production host context and draw path. Only the native publications,
// storage transport and manager destinations are substitutes.
[Collection(UiSerial.Name)]
public sealed unsafe partial class EquipmentOverlayIntegrationTests : IStorageMirrorLink, IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly string _config = KilnPaths.Config;
    private readonly bool _hudReady = UiEngine.HudReady;
    private readonly float _scale = UiWindowChrome.ContentScale;
    private readonly Func<GameScreen> _oldScreen = EquipmentPanel.CurrentScreen;
    private readonly Func<(ulong Generation, ulong Frame)>? _oldTab = EquipmentPanel.CharacterTab;
    private readonly Action? _oldChanged = PlayerStorageMirror.SheetChanged;
    private readonly FakeUiTable.Backend _backend = new();
    private readonly WidgetsNative.Table* _widgets = (WidgetsNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(WidgetsNative.Table));
    private readonly UiNative.TableDrag* _drag = (UiNative.TableDrag*)NativeMemory.AllocZeroed((nuint)sizeof(UiNative.TableDrag));
    private readonly EquipmentManager _manager;
    private readonly List<Action> _posted = [];
    private readonly List<NavigationPage> _routes = [];
    private readonly List<EquipmentPick> _picks = [];
    private readonly UiDraw _ui = new();
    private readonly long _before = EquipmentOverlay.RecognitionCount;
    private GameScreen _screen = GameScreen.None with
    {
        State = GameUiState.Play, Hud = HudScreen.Character, Kind = ScreenKind.Character, Frame = 41
    };
    private EquipmentOverlayHost.Menu _menu = new(HudScreen.Character, 41, 2, 7);
    private EquipmentSheet _sheet = new(9, 1, [new("test:ring", "Ring", "Accessories", new(11), default, 0, 0)],
        [new(new(42), 1, 1, 1)], ItemsStatus.Done);
    private bool _focused = true, _shown = true, _hovered, _pad, _typing, _resetInPaint;
    private uint _held, _popup, _capture, _currentCapture, _padHeld;
    private float _x = 1700, _y = 55;
    private bool _opaqueBackground, _opaqueWindow;
    private int _windows, _rects;
    private uint _windowFlags;             // of the last window begun
    private UiNative.PopupRect _popupAt;   // the first of _popupRects
    private UiRect? _front;                // the last rectangle drawn over the windows
    private static EquipmentOverlayIntegrationTests _fake = null!;

    public EquipmentOverlayIntegrationTests()
    {
        // Keep profile reads isolated. Assign the controller in memory without scheduling a save.
        KilnPaths.Config = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        _fake = this;
        FakeUiTable.Install();
        Backend.Current = new HudReflectionBackend(_backend, FakeHudTypes.Default);
        UiNative.ResetForTests();
        WidgetsNative.ResetForTests();
        ref var table = ref FakeUiTable.Table->Base.Base.Base;
        table.Begin = &Begin;
        table.End = &End;
        table.SetCapture = &Capture;
        FakeUiTable.Table->Base.DrawRectIn = &Rect;
        FakeUiTable.Table->Base.Base.WheelActive = &Idle;
        _widgets->Header = new ServiceHeader { Version = 1, Size = (uint)sizeof(WidgetsNative.Table) };
        _widgets->GetInput = &Input;
        FakeUiTable.Other[WidgetsNative.Service] = (nint)_widgets;
        _drag->PointerFn = &Pointer;
        UiNative.DragOverride = _drag;
        UiNative.WindowHoveredOverride = &Hovered;
        UiNative.PopupsOverride = &Popups;
        UiEngine.HudReady = true;
        UiWindowChrome.ContentScale = 1;
        PlayerStorageMirror.ResetForTests();
        PlayerStorageMirror.UseLinkForTests(this);
        PlayerStorageMirror.SheetChanged = EquipmentPanel.SheetChanged;
        PlayerStorageMirror.ReceiveSheet(_sheet);
        EquipmentPanel.CurrentScreen = () => _screen;
        EquipmentPanel.CharacterTab = () => (_menu.Generation, _menu.Frame);
        _manager = new EquipmentManager(() => _screen.Frame, _routes.Add)
        {
            World = () => _menu.World, Current = () => _screen, Focused = () => _focused, Dispatch = _posted.Add,
            OverlaySession = () => new(ClientState.Remote, _menu.World, 0, new(1)),
        };
        _manager.Install();
        EquipmentOverlayHost.Install(() => _menu);
    }

    public void Dispose()
    {
        EquipmentOverlayHost.Shutdown();
        _manager.Dispose();
        EquipmentPanel.Tick(GameScreen.None);
        EquipmentBoxes.ResetForTests();
        EquipmentPanel.CurrentScreen = _oldScreen;
        EquipmentPanel.CharacterTab = _oldTab;
        PlayerStorageMirror.ResetForTests();
        PlayerStorageMirror.SheetChanged = _oldChanged;
        UiEngine.HudReady = _hudReady;
        UiWindowChrome.ContentScale = _scale;
        UiNative.PopupsOverride = null;
        UiNative.DragOverride = null;
        UiNative.ResetForTests();
        WidgetsNative.ResetForTests();
        Backend.Current = _previous;
        FakeUiTable.Free();
        NativeMemory.Free(_widgets);
        NativeMemory.Free(_drag);
        _fake = null!;
        KilnPaths.Config = _config == Path.Combine(KilnPaths.Root, "config") ? null! : _config;
    }

    bool IStorageMirrorLink.Hosting => false;
    EntityId IStorageMirrorLink.LocalPlayer => new(1);
    IReadOnlyList<StorageMirrorViewer> IStorageMirrorLink.Viewers() => [];
    bool IStorageMirrorLink.CanSend(EntityId player) => false;
    bool IStorageMirrorLink.Send(EntityId player, StorageMirrorUpdate update) => false;
    bool IStorageMirrorLink.SendPick(StorageAmmoPick pick) => false;
    bool IStorageMirrorLink.SendEquipmentPick(EquipmentPick pick) { _picks.Add(pick); return true; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Subscribe(ulong owner, delegate* unmanaged[Cdecl]<UiNative.Screen*, void*, void> tick,
        void* user, ulong* handle) { *handle = 1; return UiNative.Ok; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SubscribeProbeKey(ulong owner, delegate* unmanaged[Cdecl]<UiNative.Key*, void*, byte> key,
        void* user, ulong* handle) { *handle = 72; return UiNative.Ok; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Begin(NativeStr name, byte* open, uint flags) { ++_fake._windows; _fake._windowFlags = flags; return _fake._shown ? (byte)1 : (byte)0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void End() => --_fake._windows;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Capture(uint value)
    {
        _fake._capture |= value; // preserve any transient capture in the original header-only tests
        _fake._currentCapture = value;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Idle() => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Hovered() => _fake._hovered ? (byte)1 : (byte)0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Popups(UiNative.Popups* p)
    {
        p->Available = 1;
        p->Frame = _fake._screen.Frame;
        p->Flags = _fake._popup;
        p->Count = _fake._popupRects;
        p->R0 = _fake._popupAt;
        return UiNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Input(WidgetsNative.Input* input)
    {
        input->Frame = _fake._screen.Frame;
        input->Flags = WidgetsNative.InputLive | (_fake._typing ? WidgetsNative.InputTextActive : 0u)
            | (_fake._pad ? WidgetsNative.InputPadConnected : 0u);
        input->Device = _fake._pad ? WidgetsNative.DeviceGamepad : WidgetsNative.DeviceKeyboard;
        input->PadHeld = _fake._padHeld;
        return UiNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Pointer(UiNative.Pointer* p)
    {
        p->Flags = UiNative.PointerValid;
        p->X = _fake._x;
        p->Y = _fake._y;
        p->Held = _fake._held;
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Rect(uint layer, float x0, float y0, float x1, float y1, uint c, float r, float t)
    {
        ++_fake._rects;
        if (layer == (uint)UiLayer.Foreground) _fake._front = new(x0, y0, x1 - x0, y1 - y0);
        if (x0 <= 0 && y0 <= 0 && x1 >= _fake._ui.Width && y1 >= _fake._ui.Height &&
            r == 0 && t == 0 && (c & 255) == 255)
        {
            _fake._opaqueBackground |= layer == (uint)UiLayer.Background;
            _fake._opaqueWindow |= layer == (uint)UiLayer.Window;
        }
        if (!_fake._resetInPaint) return;
        _fake._resetInPaint = false;
        EquipmentOverlay.Reset();
    }

    private void Tick(bool current = true)
    {
        _screen = _screen with { Frame = _screen.Frame + 1 };
        if (current) _menu = _menu with { Frame = _screen.Frame };
        _manager.Tick(_screen);
        EquipmentOverlayHost.Tick(_screen, true);
    }

    private void Draw(uint held = 0, bool visible = true)
    {
        _held = held;
        _rects = 0;
        FakeUiTable.Texts.Clear();
        _ui.Frame = new UiNative.Frame { Width = 1920, Height = 1080, DpiScale = 1, Number = _ui.FrameNumber + 1 };
        EquipmentOverlay.Draw(_ui);
        Assert.Equal(0, _windows);
        Assert.Equal(0, _ui.LookDepth);
        if (visible) Assert.Contains("EQUIPMENT", FakeUiTable.Texts);
        else Assert.Empty(FakeUiTable.Texts);
    }

    private void NoTransaction()
    {
        Assert.Empty(_posted);
        Assert.Empty(_routes);
        Assert.Empty(_picks);
        Assert.Same(_sheet, PlayerStorageMirror.Sheet);
        Assert.False(EquipmentMoves.Pending(_sheet));
    }

    private void OpenAndCancel()
    {
        Draw(visible: false);
        Assert.True(EquipmentOverlayVisit.Active);
        Assert.Equal(1u, _currentCapture);
        EquipmentOverlayVisit.Cancel("fixture close");
        Assert.Equal(0u, _currentCapture);
        _capture = 0; // the deliberate open above is the only allowed capture
        Assert.False(EquipmentOverlayVisit.Active);
    }

    private void AssertIdle()
    {
        NoTransaction();
        Assert.Empty(UiEngine.OpenScreens());
        Assert.False(EquipmentManager.Capturing);
        Assert.Equal(0u, UiEngine.CaptureWanted());
        Assert.Equal(0u, _capture);
    }

    private void PaintScreen(uint held, bool capture, int width, int height)
    {
        Tick();
        _held = held;
        _opaqueBackground = _opaqueWindow = false;
        FakeUiTable.Texts.Clear();
        _ui.Frame = new UiNative.Frame
        {
            Width = width, Height = height, DpiScale = 1, Number = _ui.FrameNumber + 1,
            Capturing = capture ? (byte)1 : (byte)0
        };
        UiEngine.DrawScreens(_ui);
        Assert.Equal(0, _windows);
        Assert.Equal(0, _ui.LookDepth);
    }

    private void Released()
    {
        Assert.False(EquipmentOverlayVisit.Active);
        Assert.False(EquipmentOverlayVisit.Armed);
        Assert.False(EquipmentManager.Capturing);
        Assert.Equal(0u, UiEngine.CaptureWanted());
        Assert.Equal(0u, _currentCapture);
        Assert.Empty(UiEngine.OpenScreens());
        Assert.False(EquipmentOverlay.Signal(false));
        NoTransaction();
    }
    private void PointAt(UiRect r) => (_x, _y) = (r.X + r.Width / 2, r.Y + r.Height / 2);

    private EquipmentPageLayout ProbeLayout() => EquipmentPageLayout.Create(_ui.Width, _ui.Height, NavigationHeader.Bottom,
        _ui.Scale, NavigationHeader.BodyFont(_ui), 1, _sheet.Slots.Length, _sheet.Pack.Length);


    [Theory]
    [InlineData("F8", "F8", "binding")]
    [InlineData("Shift+F8", "Shift+F8", "binding")]
    [InlineData("Pad:LS+Y", "LS+Y", "controller")]
    public void RealKeyDispatchRecognizesOnceAtTheNextDraw(string chord, string prompt, string device)
    {
        var binding = Assert.IsType<KeyBinding>(KeyBindings.Find(EquipmentLauncher.Id));
        var key = KeyChord.Parse(chord);
        _pad = key.IsPad;
        if (_pad)
        {
            FakeUiTable.Table->Base.Base.Base.SubscribeUiTick = &Subscribe;
            var slots = KeyBindings.DefineSlots(binding.KeyboardKey, new Dictionary<string, string> { ["controller"] = chord });
            binding.Keys = new(binding.KeyboardKey, key) { Items = Array.AsReadOnly(slots) };
        }
        else if (key != binding.KeyboardKey)
            binding.Keys = KeySlots.Of(key) with { Items = Array.AsReadOnly(KeyBindings.DefineSlots(key, null)) };
        var input = new UiNative.Key { Vk = key.VirtualKey, Mods = (uint)key.Mods, Down = 1 };
        Tick();
        Assert.False(UiEngine.Key(input, 1)); // no painted target yet
        Draw();
        Assert.Contains(prompt, FakeUiTable.Texts);
        Assert.True(UiEngine.Key(input, 1));
        Assert.True(UiEngine.Key(input with { Repeat = 1 }, 1));
        Assert.True(binding.IsDown);
        UiEngine.Key(input with { Down = 0 }, 1);
        UiKeyDispatch.Drain();
        Assert.False(binding.IsDown);
        Assert.Equal(0, binding.TakePresses());
        Assert.Equal(_before, EquipmentOverlay.RecognitionCount);
        Tick();
        OpenAndCancel();
        Assert.Equal(_pad ? "controller" : "binding", device);
        Assert.Equal(_before + 1, EquipmentOverlay.RecognitionCount);
        AssertIdle();
    }

    [Fact]
    public void MouseRequiresNeutralAndAnUninterruptedHoveredPressAndRelease()
    {
        _hovered = true;
        Tick();
        Draw(1); // held as the menu appeared
        Draw();
        Draw(1);
        _x = 20;
        Draw(1);
        _x = 1700;
        Draw();
        Draw(1);
        _hovered = false; // another window covers the launcher
        Draw();
        _hovered = true;
        Draw();
        Draw(3); // left and right
        Draw();
        Assert.Equal(_before, EquipmentOverlay.RecognitionCount);
        Draw(1);
        Tick();
        Draw(1);
        Assert.Equal(_before, EquipmentOverlay.RecognitionCount);
        OpenAndCancel();
        Assert.Equal(_before + 1, EquipmentOverlay.RecognitionCount);
        Assert.False(EquipmentOverlayVisit.Active);
        AssertIdle();
    }

    [Fact]
    public void InterruptionsDiscardBothAHeldClickAndAnOfferedEdge()
    {
        _hovered = true;
        void Interrupt(Action interrupt)
        {
            Tick();
            Draw();
            Draw(1);
            Assert.True(EquipmentOverlay.Signal(false));
            interrupt();
            Tick();
            Draw();
            Assert.Equal(_before, EquipmentOverlay.RecognitionCount);
            AssertIdle();
        }
        Interrupt(EquipmentOverlay.Reset);
        Interrupt(_manager.FocusLost); // lost and restored entirely between draws
        Interrupt(() => _menu = _menu with { Tab = HudScreen.Backpack });
        Interrupt(() => _menu = _menu with { Generation = _menu.Generation + 1 });
        Interrupt(() => _menu = _menu with { World = _menu.World + 1 });
        Interrupt(() => PlayerStorageMirror.ReceiveSheet(_sheet = _sheet with { Seq = _sheet.Seq + 1 }));
        Interrupt(() => PlayerStorageMirror.ReceiveSheet(_sheet = _sheet with { View = _sheet.View + 1, Seq = 1 }));
        Assert.True(EquipmentOverlay.Signal(false));
        OpenAndCancel();
        Assert.Equal(_before + 1, EquipmentOverlay.RecognitionCount);
        AssertIdle();
    }

    [Fact]
    public void LeavingAndReturningBetweenDrawsRetiresTheClickAndKey()
    {
        _hovered = true;
        Tick();
        Draw();
        Draw(1);
        Assert.True(EquipmentOverlay.Signal(false));
        _menu = _menu with { Tab = HudScreen.Backpack };
        Tick();
        _menu = _menu with { Tab = HudScreen.Character };
        Tick();
        Assert.False(EquipmentOverlay.Signal(false));
        Draw();
        Assert.Equal(_before, EquipmentOverlay.RecognitionCount);
        AssertIdle();
    }

    [Fact]
    public void SettingsDeepLinkTakesPrecedenceOverAnOfferedLauncherEdge()
    {
        // 33.11 adds Ui.OpenSettings. Use the upstream test shim for the real API.
        var prior = ModsBackend.Current;
        KilnShell.ResetForTests();
        try
        {
            ModsBackend.Current = null;
            _hovered = true;
            Tick();
            Draw();
            Draw(1);
            Assert.True(EquipmentOverlay.Signal(false));
            Assert.True(UiOpenSettingsTests.UiApi.OpenSettings());
            Assert.Equal(ShellSection.Settings, KilnShell.PendingForTests?.Section);
            Assert.Equal(PageSettings.DirectoryTarget, KilnShell.PendingForTests?.Target);
            Assert.False(EquipmentOverlay.Signal(false));
            Draw(visible: false);
            Tick();
            Assert.Equal(0u, EquipmentOverlayHost.Demand);
            Assert.Equal(_before, EquipmentOverlay.RecognitionCount);
            Assert.Equal(ShellSection.Settings, KilnShell.PendingForTests?.Section);
            AssertIdle();
            KilnShell.ResetForTests();
            FakeUiTable.MenuOpen = false;
            Tick();
            Draw();
            Assert.Equal(_before, EquipmentOverlay.RecognitionCount);
            Assert.True(EquipmentOverlay.Signal(false));
            OpenAndCancel();
            Assert.Equal(_before + 1, EquipmentOverlay.RecognitionCount);
            AssertIdle();
        }
        finally
        {
            FakeUiTable.MenuOpen = false;
            KilnShell.ResetForTests();
            ModsBackend.Current = prior;
        }
    }

    [Fact]
    public void DelayedOrUnavailableMenuCannotRetainOrAcceptARequest()
    {
        Tick();
        Draw();
        Assert.True(EquipmentOverlay.Signal(false));
        Tick(current: false);
        Assert.Equal(1u, EquipmentOverlayHost.Demand);
        Assert.False(EquipmentOverlayHost.TryRead(out _));
        Draw(visible: false);
        Assert.False(EquipmentOverlay.Signal(false));
        Tick();
        Draw();
        void Block(Action<bool> change)
        {
            Assert.True(EquipmentOverlay.Signal(false));
            change(true);
            Assert.False(EquipmentOverlayHost.TryRead(out _));
            Draw(visible: false);
            change(false);
            Tick();
            Assert.False(EquipmentOverlay.Signal(false));
            Draw();
        }
        Block(value => _focused = !value);
        Block(value => _popup = value ? UiNative.PopupPanel : 0u);
        Block(value => _typing = value);
        Block(value => FakeUiTable.MenuOpen = value);
        _shown = false;
        Draw(visible: false);
        Assert.False(EquipmentOverlay.Signal(false));
        Assert.Equal(_before, EquipmentOverlay.RecognitionCount);
        AssertIdle();
    }

    [Fact]
    public void ResetDuringPaintingCannotRepublishAnOldTarget()
    {
        Tick();
        Draw();
        _resetInPaint = true;
        Draw();
        Assert.False(_resetInPaint);
        Assert.False(EquipmentOverlay.Signal(false));
        Draw();
        Assert.True(EquipmentOverlay.Signal(false));
        OpenAndCancel();
        Assert.Equal(_before + 1, EquipmentOverlay.RecognitionCount);
        AssertIdle();
    }

    [Fact]
    public void ShutdownCancelsThePendingEdgeAndBringsThePanelBack()
    {
        Tick();
        Draw();
        Assert.True(EquipmentOverlay.Signal(false));
        EquipmentOverlayHost.Shutdown();
        _manager.Dispose();
        Assert.False(EquipmentOverlayHost.Installed);
        Assert.Equal(0u, EquipmentOverlayHost.Demand);
        Assert.Null(KeyBindings.Find(EquipmentLauncher.Id));
        EquipmentPanel.Tick(_screen);
        Assert.Equal(1u, EquipmentPanel.Demand);
        Draw(visible: false);
        Assert.False(EquipmentOverlay.Signal(false));
        _manager.Install();
        EquipmentOverlayHost.Install(() => _menu);
        Tick();
        Assert.Equal(0u, EquipmentPanel.Demand);
        Assert.False(EquipmentOverlay.Signal(false));
        Draw();
        Assert.Equal(_before, EquipmentOverlay.RecognitionCount);
        AssertIdle();
    }

    [Fact]
    public void ThousandPlayTabVisitsReleaseCaptureWithoutPostingWork()
    {
        HudScreen[] tabs = [HudScreen.Character, HudScreen.Backpack, HudScreen.Journal, HudScreen.Map,
            HudScreen.SkillTree, HudScreen.PlayerCrafting, HudScreen.Social];
        var binding = Assert.IsType<KeyBinding>(KeyBindings.Find(EquipmentLauncher.Id));
        for (int i = 0; i < 1000; ++i)
        {
            _menu = _menu with { Tab = tabs[i % tabs.Length], Generation = _menu.Generation + 1 };
            Tick();
            Assert.True(EquipmentOverlayHost.TryRead(out var live));
            Assert.Equal(_menu.Tab, live.Tab);
            Assert.Equal(1u, EquipmentOverlayHost.Demand);
            Assert.False(EquipmentOverlay.Signal(false));
            Draw();
            Assert.True(EquipmentOverlay.Signal(false));
            Assert.False(EquipmentOverlay.Signal(false));
            OpenAndCancel();
            Assert.Equal(_before + i + 1, EquipmentOverlay.RecognitionCount);
            _screen = _screen with { Hud = HudScreen.InGame, Kind = ScreenKind.InGame };
            Tick();
            Assert.Equal(0u, EquipmentOverlayHost.Demand);
            Assert.False(EquipmentOverlayHost.TryRead(out _));
            Assert.Same(binding, KeyBindings.Find(EquipmentLauncher.Id));
            AssertIdle();
            _screen = _screen with { Hud = HudScreen.Character, Kind = ScreenKind.Character };
        }
    }
}
