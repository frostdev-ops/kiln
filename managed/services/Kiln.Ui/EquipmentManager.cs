// SPDX-License-Identifier: MIT
// One gameplay entry point, one reusable Kiln screen and one fresh body per visit.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

internal sealed class EquipmentManager(Func<ulong> hudFrame, Action<NavigationPage, uint> openStock) : IDisposable
{
    internal EquipmentManager(Func<ulong> hudFrame, Action<NavigationPage> openStock)
        : this(hudFrame, (page, _) => openStock(page)) { }

    internal Func<uint> World = static () => Client.InGame ? Client.ClientWorldSession : 0;
    internal Func<GameScreen> Current = static () => Ui.Screens.Current;
    internal Func<bool> Focused = UrlOpener.GameHasFocus;  // live: a widget snapshot can survive alt-tab
    internal Func<EquipmentMoves.Session> OverlaySession = EquipmentMoves.ObserveSession;
    internal static EquipmentManager? OverlayOwner => Installed;
    internal static bool OverlayFocused => Installed is { } m && m.Focused();
    internal static uint ObservedWorld => Installed?.World() ?? 0;
    internal Action<Action> Dispatch = Client.Post;
    internal Func<EquipmentSheet?> Sheet = static () => PlayerStorageMirror.Sheet;
    internal Action<EquipmentView, UiDraw, EquipmentSheet, bool, bool, Func<bool>> Render =
        static (body, ui, sheet, pad, active, canAct) => body.Draw(ui, sheet, pad, active, canAct);
    private static EquipmentManager? _installed;
    private EquipmentLauncher? _binding;
    private UiScreen? _screen;
    private NavigationVisit? _visit;
    private int _generation;
    private int _lostKey;
    private ulong _focusHandle;
    private ulong _observedFrame;
    private long _lastTick;
    internal static uint OverlayWorld => Installed is { } manager && manager.Focused() ? manager.World() : 0;
    internal static int OverlayEpoch => Installed is { } manager ? Volatile.Read(ref manager._generation) : -1;
    internal static unsafe bool WheelSupported => UiNative.T2 != null && UiNative.T2->WheelActive != null;
    internal static bool NoWheel => WheelSupported && !UiWheel.IsAnyOpen;
    internal static bool Recent => Installed is { } m &&
        Environment.TickCount64 - Interlocked.Read(ref m._lastTick) is >= 0 and < 500;
    private volatile bool _available;
    private object? _opening;

    private static EquipmentManager? Installed => Volatile.Read(ref _installed);
    private NavigationVisit? Visit => Volatile.Read(ref _visit);
    internal static bool Capturing => Installed?._screen?.IsOpen == true || EquipmentOverlayVisit.Active;
    internal static bool Owns(UiScreen screen) => ReferenceEquals(Installed?._screen, screen);
    internal static string Prompt(bool pad) => Installed?._binding?.Prompt(pad) ?? "";

    // kiln.ui v5 subscribe_window_input. Observe only the size/kind prefix
    // of KilnUiWindowInput. A loss and return can pass between two frames.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void WindowInput(uint* record, void* user)
    {
        if (record != null && record[0] >= 8 && record[1] == 4) Installed?.FocusLost();
    }

    private unsafe void WatchFocus()
    {
        var t = UiNative.T6;
        if (t == null || t->SubscribeWindowInput == null || UiNative.T->Unsubscribe == null) return;
        var subscribe = (delegate* unmanaged[Cdecl]<ulong, delegate* unmanaged[Cdecl]<uint*, void*, void>, void*, ulong*, int>)t->SubscribeWindowInput;
        ulong handle = 0;
        if (subscribe(0, &WindowInput, null, &handle) == UiNative.Ok) _focusHandle = handle;
    }

    // Window thread. No ImGui access or equipment locks. Revoke every queued
    // callback immediately, including an opening or handoff awaiting dispatch.
    internal void FocusLost()
    {
        Interlocked.Exchange(ref _lostKey, 1);
        Visit?.Suspend();
        EquipmentOverlayVisit.SuspendInput();
        Invalidate();
    }

    // A keyboard or side-button up can go to the other foreground window.
    // Retire only our own interrupted hold. Kiln delivers pad releases even
    // while captured, and the physical pad snapshot still gates restoration.
    private void ReleaseLostKey()
    {
        if (Volatile.Read(ref _lostKey) == 0 || Interlocked.Exchange(ref _lostKey, 0) == 0 ||
            _binding?.IsDown != true || KeyBindings.Find(EquipmentLauncher.Id) is not { } binding ||
            !EquipmentLauncher.IsBinding(binding)) return;
        foreach (var assignment in binding.Assignments)
            if (!assignment.Key.IsPad && !assignment.Key.IsNone)
                binding.LetGo(assignment.Key.VirtualKey);
    }

    internal static bool BlockBack() => Installed is { } m && m.Visit is { } visit &&
        (visit.Interruption != null || !m.Focused());

    internal void Install()
    {
        if (_binding != null) return;
        if (Interlocked.CompareExchange(ref _installed, this, null) != null)
            throw new InvalidOperationException("Equipment is already registered");
        try
        {
            _binding = new EquipmentLauncher(Request);
            _binding.SetAvailable(false);
            WatchFocus();
            // No successful tick means no entry, including when the hook is missing.
            Ui.Screens.UiTick += Tick;
        }
        catch { Dispose(); throw; }
    }

    private void Invalidate()
    {
        Interlocked.Increment(ref _generation);
        Interlocked.Exchange(ref _opening, null);
    }

    // Pad presses wait for UiKeyDispatch. Capture the generation at the physical
    // press, before a cancellation or a trip through a menu can invalidate it.
    internal static Action GuardPad(Action press)
    {
        if (Installed is not { } owner || !owner.Focused()) return static () => { };
        var generation = Volatile.Read(ref owner._generation);
        var world = owner.World();
        var view = owner.Sheet()?.View;
        var start = Environment.TickCount64;
        return () =>
        {
            if (owner == Installed && owner.Focused() && generation == Volatile.Read(ref owner._generation) &&
                Environment.TickCount64 - start < 500 && world != 0 && owner.World() == world &&
                view is > 0 && owner.Sheet() is { Slots.Length: > 0 } sheet && sheet.View == view) press();
        };
    }

    internal static void CancelPending()
    {
        if (Installed is not { } owner) return;
        owner.Invalidate();
        if (owner.Visit is { } visit) owner.Leave(visit);
    }

    internal void Request()
    {
        var generation = Volatile.Read(ref _generation);
        if (UiNative.ReadStatus() is { Capturing: not 0 } || !_available || Visit != null || Installed != this || Sheet() is not { Slots.Length: > 0 } sheet) return;
        var world = World();
        if (world == 0 || Validate(Current(), false) == NavigationVisit.State.Closed) return;
        var start = Environment.TickCount64;
        var token = new object();
        if (Interlocked.CompareExchange(ref _opening, token, null) != null) return;
        try
        {
            Dispatch(() =>
            {
                if (Interlocked.CompareExchange(ref _opening, null, token) != token) return;
                try
                {
                    if (_available && generation == Volatile.Read(ref _generation) && Environment.TickCount64 - start < 500 &&
                        Installed == this && Visit == null && world == World() &&
                        Sheet() is { Slots.Length: > 0 } live && live.View == sheet.View && UiNative.ReadStatus() is not { Capturing: not 0 } &&
                        Validate(Current(), false) == NavigationVisit.State.Ready)
                        Enter(new NavigationVisit(world, live), generation);
                }
                catch (Exception e) { UiEngine.Log(LogLevel.Warn, $"Equipment unavailable: {e.Message}"); }
            });
        }
        catch
        {
            Interlocked.CompareExchange(ref _opening, null, token);
            throw;
        }
    }

    // Only Kiln's own standalone menu has this synchronous exit contract. Never
    // close a game page, activate while paused, or enqueue an eventual reopen.
    internal static EquipmentSheet? ShellSheet()
    {
        if (Installed is not { } m || m.Visit != null || EquipmentOverlayVisit.Active || !Ui.MenuOpen ||
            m.Sheet() is not { Slots.Length: > 0 } sheet || m.World() == 0) return null;
        return m.Validate(m.Current(), false, true) == NavigationVisit.State.Ready ? sheet : null;
    }

    internal static bool FromShell(EquipmentSheet expected, Action close)
    {
        if (Installed is not { } m || !ReferenceEquals(expected, ShellSheet())) return false;
        var world = m.World();
        m.Invalidate();
        var generation = Volatile.Read(ref m._generation);
        close();
        if (world == 0 || m.World() != world || !ReferenceEquals(expected, m.Sheet()) || Installed != m ||
            m.Validate(m.Current(), false) != NavigationVisit.State.Ready) return false;
        m.Enter(new NavigationVisit(world, expected), generation);
        return Capturing;
    }

    private unsafe NavigationVisit.State Validate(GameScreen screen, bool open, bool fromShell = false)
    {
        if ((!open && !fromShell && UiNative.ReadStatus() is { Capturing: not 0 }) || !Recent || !NoWheel || !NavigationVisit.PlayHud(screen) || !UiEngine.HudReady || !UiNative.HasGameUi || UiNative.T3 == null ||
            !UiWidgets.Available || (!fromShell && (Ui.MenuOpen || KilnShell.Visible || UiNative.ModKeysBlocked())) || UiEngine.WaitsForKey || ConfirmPanel.Demand != 0 ||
            UiNative.DrawingOffReason != null || !EquipmentOverlayHost.TryReadClearFrame(out var popupFrame) ||
            popupFrame + 1 < screen.Frame || popupFrame > screen.Frame + 1 || UiNative.ChatInput() != null ||
            UiWidgets.Input.TextActive || UiEngine.CaptureWanted() != (open ? 1u : 0u) || (!open && !Focused()))
            return NavigationVisit.State.Closed;
        var state = NavigationVisit.Check(screen, hudFrame());
        return state == NavigationVisit.State.Ready && popupFrame != screen.Frame ? NavigationVisit.State.Waiting : state;
    }

    private NavigationVisit.State Check(NavigationVisit visit, GameScreen screen)
    {
        if (Visit != visit || _screen?.IsOpen != true || World() != visit.World ||
            !NavigationVisit.PlayHud(screen) || UiEngine.CaptureWanted() != 1 || Ui.MenuOpen ||
            UiNative.DrawingOffReason != null) return NavigationVisit.State.Closed;
        var sheet = Sheet();
        if (sheet != null && (sheet.View != visit.View || sheet.Slots.Length == 0)) return NavigationVisit.State.Closed;
        var now = Environment.TickCount64;
        if (!Focused())
        {
            if (visit.Interruption == null) FocusLost();
            return NavigationVisit.State.Suspended;
        }
        if (visit.Interruption != null)
        {
            // The first draw may precede a fresh UI tick after minimization.
            if (visit.ReturnExpired(now)) return NavigationVisit.State.Closed;
            if (!Recent || !UiWidgets.Input.Live) return NavigationVisit.State.Suspended;
        }
        else if (now - Interlocked.Read(ref visit.LastDraw) > 2000) return NavigationVisit.State.Closed;
        // Capture demand and the last published frame can outlive native
        // ownership. Recheck before accepting input or a queued host action.
        if (visit.Captured && visit.Interruption == null && UiNative.ReadStatus() is not { Capturing: not 0 })
            return NavigationVisit.State.Closed;
        var state = Validate(screen, true);
        if (state == NavigationVisit.State.Closed) return state;
        if (visit.WaitingForSheet(now, sheet == null)) return NavigationVisit.State.Waiting;
        return sheet == null ? NavigationVisit.State.Closed : state;
    }

    private void Enter(NavigationVisit visit, int generation)
    {
        _available = false;
        _binding?.SetAvailable(false);
        if (_screen == null)
        {
            _screen = Ui.Screen(KilnText.T("equipment_manager.equipment"), Draw, new UiScreenOptions
            {
                FullScreen = true,
                CloseButton = false,
                CloseOnEscape = true,
                DimBackground = true
            });
            _screen.Closed += OnClosed;
        }
        visit.Hud = EquipmentHud.Acquire();
        Volatile.Write(ref _visit, visit);
        try
        {
            if (generation == Volatile.Read(ref _generation)) _screen.Open();
            if (!_screen.IsOpen || Visit != visit || Check(visit, Current()) == NavigationVisit.State.Closed)
            {
                Leave(visit);
                _screen.Close();
            }
        }
        catch { Leave(visit); throw; }
    }

    private bool Leave(NavigationVisit visit)
    {
        if (Interlocked.CompareExchange(ref _visit, null, visit) != visit) return false;
        Invalidate();
        try { EquipmentMoves.Cancel(); }
        finally
        {
            Interlocked.Exchange(ref visit.Hud, null)?.Dispose();
            _screen?.Close();
        }
        return true;
    }

    private void OnClosed()
    {
        if (Visit is { } visit) Leave(visit);
    }

    internal void Tick(GameScreen screen)
    {
        if (screen.Frame > 0 && _observedFrame != screen.Frame)
        {
            _observedFrame = screen.Frame;
            Interlocked.Exchange(ref _lastTick, Environment.TickCount64);
        }
        var visit = Visit;
        try
        {
            EquipmentOverlayVisit.Tick(screen);
            if (visit != null)
            {
                if (Check(visit, screen) == NavigationVisit.State.Closed) Leave(visit);
                else if (visit.Interruption != null) visit.CancelIntent();
                return;
            }
            ReleaseLostKey();
            var available = !EquipmentOverlayVisit.Active && Sheet() is { Slots.Length: > 0 } && World() != 0 &&
                Validate(screen, false) != NavigationVisit.State.Closed;
            if (_available && !available) Invalidate();
            _available = available;
            _binding?.SetAvailable(available);
        }
        catch
        {
            _available = false;
            Invalidate();
            if (visit != null) Leave(visit);
            _binding?.SetAvailable(false);
        }
    }

    private void Draw(UiDraw ui)
    {
        if (Visit is not { } visit) return;
        try
        {
            var generation = Volatile.Read(ref _generation);
            var state = Check(visit, Current());
            var input = UiWidgets.Input;
            if (state == NavigationVisit.State.Closed || ui.MenuOpen) { Leave(visit); return; }
            if (visit.Interruption is { } interruption)
            {
                visit.CancelIntent();
                visit.InterruptGestures();
                if (!ui.HasLayout || !ui.Capturing || UiNative.ReadStatus() is not { Capturing: not 0 }) return;
                if (state == NavigationVisit.State.Ready) visit.ReturnDrawing();
                if (state != NavigationVisit.State.Ready || !input.Live || input.TextActive ||
                    !Neutral(ui, input) || !Focused() || !visit.Resume(interruption))
                {
                    bool controller = input.Device == UiInputDevice.Gamepad;
                    NavigationHeader.Draw(ui, controller);
                    Render(visit.Body, ui, visit.LastSheet, controller, false, static () => false);
                    return;
                }
                ReleaseLostKey();
                Interlocked.Exchange(ref visit.LastDraw, Environment.TickCount64);
            }
            if (!ui.HasLayout || !input.Live || input.TextActive ||
                ui.KeyPressed(UiKey.Escape) || ui.KeyPressed(UiKey.GamepadB, claim: true) ||
                ui.KeyPressed(UiKey.GamepadBack, claim: true) || ui.MouseBackPressed())
            {
                Leave(visit);
                return;
            }
            if (!ui.Capturing)
            {
                if (visit.Captured) Leave(visit);
                return;
            }
            if (!visit.Captured && UiNative.ReadStatus() is not { Capturing: not 0 })
            {
                Leave(visit);
                return;
            }
            visit.Captured = true;
            Interlocked.Exchange(ref visit.LastDraw, Environment.TickCount64);
            var sheet = Sheet();
            if (sheet != null && (sheet.View != visit.View || sheet.Slots.Length == 0)) { Leave(visit); return; }
            var pad = input.Device == UiInputDevice.Gamepad;
            var hover = NavigationHeader.Draw(ui, pad);
            if (UiNative.IsWindowHovered() == false) hover = NavigationPage.None;
            var target = visit.Input(hover, ui.ButtonHeld(), ui.ButtonHeld(UiMouseButton.Right), input.PadHeld,
                input.Device, ui.Width, ui.Height, ui.Scale, NavigationHeader.Pressed(ui, NavigationPage.Equipment, false),
                state == NavigationVisit.State.Ready && sheet != null && visit.Interruption == null, _binding?.IsDown == true);
            if (target != NavigationPage.None && visit.TryQueue())
            {
                var at = Environment.TickCount64;
                Dispatch(() => Commit(visit, target, at, generation));
                return;
            }
            if (sheet != null) visit.LastSheet = sheet;
            // Also called from an authoritative local tick. Never capture the
            // render context or read ImGui on that thread.
            var active = visit.Active && visit.Interruption == null;
            bool CanAct() => active && sheet != null && visit.Captured && !visit.Queued && ReferenceEquals(sheet, Sheet()) &&
                Check(visit, Current()) == NavigationVisit.State.Ready && Visit == visit &&
                visit.Interruption == null && generation == Volatile.Read(ref _generation);
            Render(visit.Body, ui, visit.LastSheet, pad, active, CanAct);
            if (sheet == null)
            {
                ui.DrawRect(UiLayer.Window, 0, 0, ui.Width, ui.Height, new Color(9, 20, 32, 210));
                ui.DrawText(UiLayer.Window, ui.Width * .2f, ui.Height * .45f,
                    KilnText.T("equipment_manager.loading"), GameColors.Text, 22 * ui.Scale);
            }
        }
        catch (Exception e)
        {
            Leave(visit);
            UiEngine.Log(LogLevel.Warn, $"Equipment closed: {e.Message}");
        }
    }

    private static bool Neutral(UiDraw ui, UiWidgetInput input) =>
        input.PadHeld == PadButtons.None && ui.HeldMods == KeyMods.None &&
        !ui.ButtonHeld() && !ui.ButtonHeld(UiMouseButton.Right) &&
        !ui.KeyPressed(UiKey.Escape) && !ui.KeyPressed(UiKey.GamepadB) &&
        !ui.KeyPressed(UiKey.GamepadBack) && !ui.MouseBackPressed() &&
        !ui.KeyPressed(UiKey.Enter) && NavigationHeader.Pressed(ui, NavigationPage.Equipment, false) == NavigationPage.None;

    private void Commit(NavigationVisit visit, NavigationPage target, long at, int generation)
    {
        if (Visit != visit) return;
        try
        {
            if (generation != Volatile.Read(ref _generation)) return;
            var ready = Environment.TickCount64 - at < 500 && Check(visit, Current()) == NavigationVisit.State.Ready;
            if (visit.Interruption != null || generation != Volatile.Read(ref _generation)) return;
            if (Leave(visit) && ready && World() == visit.World && Sheet() is { Slots.Length: > 0 } sheet &&
                sheet.View == visit.View && Validate(Current(), false) == NavigationVisit.State.Ready &&
                unchecked(generation + 1) == Volatile.Read(ref _generation))
                openStock(target, visit.World);
        }
        catch (Exception e)
        {
            Leave(visit);
            UiEngine.Log(LogLevel.Warn, $"Equipment handoff unavailable: {e.Message}");
        }
    }

    public unsafe void Dispose()
    {
        if (Installed != this) return;
        _available = false;
        Invalidate();
        Ui.Screens.UiTick -= Tick;
        EquipmentOverlayVisit.Shutdown();
        if (_focusHandle != 0)
        {
            if (UiNative.T != null && UiNative.T->Unsubscribe != null && UiNative.T->Unsubscribe(_focusHandle) != UiNative.Ok)
                UiEngine.Log(LogLevel.Warn, "Equipment focus observer could not retire");
            _focusHandle = 0;
        }
        _binding?.Dispose();
        _binding = null;
        if (Visit is { } visit) Leave(visit);
        if (Interlocked.Exchange(ref _screen, null) is { } screen)
        {
            screen.Closed -= OnClosed;
            screen.Dispose();
        }
        Interlocked.CompareExchange(ref _installed, null, this);
    }
}
