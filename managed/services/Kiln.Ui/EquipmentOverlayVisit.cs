// SPDX-License-Identifier: MIT
namespace Kiln;

// The native entry context stays above one exact Play menu visit. It shares
// NavigationVisit, EquipmentView, manager rendering and the authoritative move gate
// with gameplay.
internal sealed class EquipmentOverlayVisit
{
    private readonly EquipmentOverlayHost.Snapshot _origin;
    private readonly EquipmentView _body;
    private readonly EquipmentInputMonitor _inputs = new();
    private readonly EquipmentManager _owner;
    private readonly EquipmentMoves.Session _session;
    private readonly NavigationVisit _visit;
    private int _generation;
    // Closing waits until every key and button is up, so the game's menu does not get the end of a press. Not for ever:
    // a stuck button must not keep the game's input.
    private const int CloseWaitMs = 1500;
    private long _closing;  // when closing was asked for (TickCount64), 0 = not
    private string _closeReason = "Back";
    private (float Width, float Height, float Scale) _size;
    private NavigationPage _target;
    private long _requested;
    private bool _dispatched;
    private int _lastSlot = -1, _lastChoice = -2;
    private readonly Func<NavigationPage, bool> _canRoute;
    private volatile bool _armed;
    private int _epoch;
    private bool _suspended;
    private volatile bool _captured;
    private long _drawn = Environment.TickCount64;
    private static EquipmentOverlayVisit? _current;
    private static UiScreen? _screen;
    internal static bool Active => Volatile.Read(ref _current) != null;
    internal static bool Armed => Volatile.Read(ref _current)?._armed == true;
    internal static bool Owns(UiScreen screen) => ReferenceEquals(_screen, screen);

    internal static bool MayOffer(EquipmentOverlayHost.Snapshot live)
    {
        var owner = EquipmentManager.OverlayOwner;
        if (owner == null || Active) return false;
        var session = owner.OverlaySession();
        return session.World == live.World && session.World != 0 && !session.Player.IsNone &&
            session.State is ClientState.Hosting or ClientState.Remote &&
            EquipmentOverlayHost.PointerAvailable;
    }

    private EquipmentOverlayVisit(EquipmentOverlayHost.Snapshot live, EquipmentManager owner)
    {
        _owner = owner;
        _canRoute = page => (_target == NavigationPage.None || _target == page) &&
            EquipmentOverlayHost.CanSwitch(page, _origin);
        _origin = live;
        _epoch = EquipmentManager.OverlayEpoch;
        _session = owner.OverlaySession();
        _visit = new NavigationVisit(live.World, live.Sheet);
        _body = _visit.Body;
    }

    private static void Log(string text) => UiEngine.Log(LogLevel.Debug, $"Equipment overlay: {text}");

    // From the current render callback only. A rejected open is never retried.
    internal static bool TryOpen(EquipmentOverlayHost.Snapshot source, string device, string? slot = null)
    {
        EquipmentOverlayVisit? visit = null;
        try
        {
            if (EquipmentManager.OverlayOwner is not { } owner || !MayOffer(source) || EquipmentManager.Capturing ||
                !EquipmentOverlayHost.PointerClear() || !EquipmentOverlayHost.TryRead(out var now) ||
                source != now || UiEngine.CaptureWanted() != 0) return false;
            if (_screen == null)
            {
                _screen = Ui.Screen(KilnText.T("equipment_manager.equipment"), Draw, new UiScreenOptions
                {
                    FullScreen = true, CloseButton = false, CloseOnEscape = false, DimBackground = false
                });
                _screen.Closed += Closed;
            }
            var screen = _screen;
            visit = new EquipmentOverlayVisit(source, owner);
            visit._body.OpenAt(slot);
            if (Interlocked.CompareExchange(ref _current, visit, null) != null)
            {
                visit._inputs.Dispose();
                return false;
            }
            screen.Open();
            if (!screen.IsOpen || Volatile.Read(ref _current) != visit || !visit.Valid(EquipmentPanel.CurrentScreen(), out _))
            {
                visit.End("admission changed");
                if (!Active) screen.Close();
                return false;
            }
            UiEngine.Log(LogLevel.Debug, $"Equipment overlay opened from {source.Tab} via {device}, awaiting capture and neutral");
            return true;
        }
        catch (Exception ex)
        {
            visit?.End("admission error");
            Log($"declined {ex.GetType().Name}");
            return false;
        }
    }

    private bool Valid(GameScreen screen, out bool synchronized)
    {
        synchronized = false;
        if (!EquipmentOverlayHost.Installed || _owner != EquipmentManager.OverlayOwner ||
            (_session.World == 0 || _session.World != _origin.World ||
                _session != _owner.OverlaySession()) ||
            EquipmentManager.ObservedWorld != _origin.World || Ui.MenuOpen || KilnShell.Visible ||
            !EquipmentManager.NoWheel || !UiEngine.HudReady || UiEngine.WaitsForKey ||
            UiEngine.CaptureWanted() != 1 || ConfirmPanel.Demand != 0 || UiNative.DrawingOffReason != null ||
            UiNative.ChatInput() != null || UiWidgets.Input.TextActive || UiNative.ModKeysBlocked() ||
            !EquipmentOverlayHost.EligibleScreen(screen) ||
            !EquipmentOverlayHost.TryReadClearFrame(out var popupFrame))
        {
            Log($"context lost, observed HUD={screen.Hud}, state={screen.State}, popup={screen.PopupOpen}, shell={Ui.MenuOpen}");
            return false;
        }
        var menu = EquipmentOverlayHost.ObserveMenu();
        if (menu.World != _origin.World || menu.Generation != _origin.Generation || menu.Tab != _origin.Tab)
        {
            Log($"native selection or generation changed, {_origin.Tab} to {menu.Tab}");
            return false;
        }
        var sheet = PlayerStorageMirror.Sheet;
        if (sheet is not null && (sheet.View != _visit.View || sheet.Seq == 0 || sheet.Slots.Length == 0)) return false;
        if (!_visit.WaitingForSheet(Environment.TickCount64, sheet == null) && sheet == null) return false;
        // Game, popup and selected-tab publications can straddle two threads.
        // Tolerate a single publication crossing only while input is disarmed.
        static bool Adjacent(ulong a, ulong b) => a != 0 && b != 0 && (a > b ? a - b : b - a) <= 1;
        synchronized = menu.Frame == screen.Frame && popupFrame == screen.Frame && sheet != null;
        return Adjacent(menu.Frame, screen.Frame) && Adjacent(popupFrame, screen.Frame);
    }

    internal static void Tick(GameScreen screen)
    {
        var p = Volatile.Read(ref _current);
        if (p == null) return;
        try
        {
            p._visit.CancelIntent();
            var now = Environment.TickCount64;
            if (!p.Valid(screen, out _) || (EquipmentManager.OverlayFocused &&
                (p._visit.Interruption != null ? p._visit.ReturnExpired(now) :
                    now - Interlocked.Read(ref p._drawn) > 2000)))
                p.End("native context or render lost");
        }
        catch { p.End("observation unavailable"); }
    }

    internal static void SuspendInput()
    {
        if (Volatile.Read(ref _current) is { } p)
        {
            p._armed = false;
            p._visit.Suspend();
            Interlocked.Increment(ref p._generation);
        }
    }

    internal static void Back(string reason)
    {
        if (Volatile.Read(ref _current) is not { } p) return;
        if (!p._owner.Focused()) return;
        p.CloseWhenNeutral(reason);
    }

    private void CloseWhenNeutral(string reason)
    {
        _closeReason = reason;
        Interlocked.CompareExchange(ref _closing, Environment.TickCount64, 0);
        _armed = false;
        Interlocked.Increment(ref _generation);
    }

    private static void Closed() => Cancel("screen closed");
    internal static void Cancel(string reason) => Volatile.Read(ref _current)?.End(reason);
    private void End(string reason)
    {
        if (Interlocked.CompareExchange(ref _current, null, this) != this) return;
        _armed = false;
        Interlocked.Increment(ref _generation);
        EquipmentMoves.Cancel();
        try
        {
            _screen?.Close();
            EquipmentOverlay.Reset();
            UiEngine.Log(LogLevel.Debug, $"Equipment overlay closed from {_origin.Tab}, {reason}, capture demand={UiEngine.CaptureWanted()}");
        }
        finally { _inputs.Dispose(); }
    }

    internal static void Shutdown()
    {
        Cancel("unload");
        if (Interlocked.Exchange(ref _screen, null) is { } s)
        {
            s.Closed -= Closed;
            s.Dispose();
        }
    }

    internal static void Draw(UiDraw ui)
    {
        var p = Volatile.Read(ref _current);
        if (p == null) return;
        try { p.Paint(ui); }
        catch (Exception ex) { p.End($"draw failed {ex.GetType().Name}"); }
    }

    private void Paint(UiDraw ui)
    {
        if (!ui.HasLayout || !Valid(EquipmentPanel.CurrentScreen(), out var current) ||
            (!EquipmentManager.Recent && _visit.Interruption == null))
        {
            End("invalid observation");
            return;
        }
        PaintEquipment(ui, current);
    }

    private void Disarm()
    {
        _armed = false;
        _visit.InterruptGestures();
        Interlocked.Increment(ref _generation);
        _target = NavigationPage.None;
        _dispatched = false;
        EquipmentMoves.Cancel();
    }

    private bool OwnsInput(int generation, EquipmentSheet sheet)
    {
        // May run at the next hosted server step. No ImGui calls here.
        return Volatile.Read(ref _current) == this && _captured && !_suspended &&
            Volatile.Read(ref _closing) == 0 && _screen?.IsOpen == true &&
            generation == Volatile.Read(ref _generation) && _epoch == EquipmentManager.OverlayEpoch &&
            EquipmentManager.Recent && _owner.Focused() && ReferenceEquals(sheet, PlayerStorageMirror.Sheet) &&
            UiNative.ReadStatus() is { Capturing: not 0 } && UiWidgets.Input.Live &&
            Valid(EquipmentPanel.CurrentScreen(), out var frame) && frame;
    }

    private void FinishRoute(NavigationPage page, int generation, EquipmentSheet sheet)
    {
        if (Volatile.Read(ref _current) != this || generation != Volatile.Read(ref _generation)) return;
        try
        {
            if (Environment.TickCount64 - _requested is >= 0 and < 500 &&
                OwnsInput(generation, sheet) && _visit.Queued && _inputs.Neutral &&
                EquipmentOverlayHost.TrySwitch(page, _origin))
            {
                End($"switch requested to {page}");
                return;
            }
            // A key can arrive after dispatch. Retire the request without
            // releasing capture into the native menu during the new hold.
            if (!_inputs.Neutral) CloseWhenNeutral("handoff interrupted");
            else End("handoff declined");
        }
        catch { End("handoff unavailable"); }
    }

    private void PaintEquipment(UiDraw ui, bool current)
    {
        var visit = _visit;
        var interrupted = visit.Interruption;
        current &= EquipmentManager.Recent;
        var input = UiWidgets.Input;
        var pad = input.Device == UiInputDevice.Gamepad;
        var now = Environment.TickCount64;
        var epoch = EquipmentManager.OverlayEpoch;
        bool focus = _owner.Focused();
        if (!focus && interrupted == null) visit.Suspend();
        if (interrupted != null || epoch != _epoch || !focus)
        {
            // Focus can leave again before the first neutral return. An up
            // delivered to another foreground window cannot clear our hold.
            if (!_suspended || epoch != _epoch || !focus) _inputs.ForgetHeldKeys();
            if (!_suspended)
            {
                Disarm();
                UiEngine.Log(LogLevel.Debug, "Equipment overlay suspended");
            }
            _suspended = true;
            _epoch = epoch;
        }
        if (Volatile.Read(ref _current) != this) return;
        if (!ui.Capturing && (_captured || now - Interlocked.Read(ref _drawn) > 1500))
        {
            End("capture unavailable");
            return;
        }
        if (ui.Capturing)
        {
            _captured = true;
            Interlocked.Exchange(ref _drawn, now);
        }

        // The native status can lose capture before the next frame publication.
        // Even a transient disagreement retires both halves of any old gesture.
        current &= ui.Capturing && UiNative.ReadStatus() is { Capturing: not 0 };
        if (interrupted != null && current && focus) visit.ReturnDrawing();

        // Keep the backing opaque through refresh, disarm and return to focus.
        Backing(ui);
        bool neutral = focus && ui.Capturing && _inputs.Sample(ui);
        // Never take input when we cannot observe held keys or
        // invalidate a pending handoff on a new edge.
        if (_inputs.ObservationFailed)
        {
            End("keyboard monitor unavailable");
            return;
        }
        _body.Observer = _inputs;
        if (focus && (ui.KeyPressed(UiKey.Escape) || ui.MouseBackPressed() ||
            ui.KeyPressed(UiKey.GamepadB, claim: true) || ui.KeyPressed(UiKey.GamepadBack, claim: true)))
            Back("back edge");

        var size = (ui.Width, ui.Height, ui.Scale);
        var sheet = PlayerStorageMirror.Sheet;
        var changed = !ReferenceEquals(sheet, visit.LastSheet);
        if (changed || _size != size || _inputs.Changed || _inputs.Interrupted ||
            !input.Live || !current || !_captured || !focus)
        {
            if (_armed || _target != NavigationPage.None || (changed && sheet != null) || _size != size) Disarm();
            _size = size;
        }
        if (sheet != null && sheet.View == visit.View && sheet.Slots.Length > 0 && sheet.Seq != 0)
            visit.LastSheet = sheet;
        else current = false;
        if (Volatile.Read(ref _closing) is not 0 and var asked)
        {
            if ((neutral && _inputs.Neutral) || now - asked >= CloseWaitMs) { End(_closeReason); return; }
            _armed = false;
            _target = NavigationPage.None;
            visit.InterruptGestures();
        }
        else if (!_armed && focus && neutral && current && !_inputs.Interrupted)
        {
            if (interrupted != null && !visit.Resume(interrupted)) return;
            if (_suspended || !_readyLogged)
                UiEngine.Log(LogLevel.Debug, $"Equipment overlay capture acquired and neutral on {_origin.Tab}");
            _readyLogged = true;
            _suspended = false;
            _armed = true;
        }

        var hover = NavigationHeader.Draw(ui, pad, canRoute: _canRoute);
        if (UiNative.IsWindowHovered() != true) hover = NavigationPage.None;
        int token = Volatile.Read(ref _generation);
        if (sheet != null && _target == NavigationPage.None && _armed)
        {
            var request = visit.Input(hover, ui.ButtonHeld(), ui.ButtonHeld(UiMouseButton.Right), input.PadHeld,
                input.Device, ui.Width, ui.Height, ui.Scale, NavigationHeader.Pressed(ui, NavigationPage.Equipment, false),
                current && !_suspended, false);
            if (request != NavigationPage.None && _canRoute(request) && visit.TryQueue())
            {
                _target = request;
                _requested = now;
                _body.ResetGesture();
                EquipmentMoves.Cancel();
            }
        }
        if (_target != NavigationPage.None)
        {
            if (!_dispatched && neutral && _inputs.Neutral && current && sheet != null)
            {
                if (EquipmentOverlayHost.IsOrigin(_target, _origin.Tab)) { End("origin selected"); return; }
                _dispatched = true;
                _requested = now;
                var page = _target;
                _owner.Dispatch(() => FinishRoute(page, token, sheet));
            }
            else if (_dispatched && now - _requested >= 500)
            {
                if (neutral && _inputs.Neutral) End("handoff expired");
                else CloseWhenNeutral("handoff expired");
            }
            if (Volatile.Read(ref _current) != this) return;
        }
        bool active = current && _armed && !visit.Queued && visit.Active && sheet != null && !_suspended;
        bool CanAct() => active && _armed && !visit.Queued && OwnsInput(token, sheet!);
        _owner.Render(_body, ui, visit.LastSheet, pad, active, CanAct);
        if (sheet == null || Volatile.Read(ref _closing) != 0)
        {
            var msg = sheet == null ? KilnText.T("equipment_manager.loading") : KilnText.T("equipment_manager.let_go_to_close");
            Banner(ui, msg);
        }
        if (_body.Slot != _lastSlot || _body.Choice != _lastChoice)
        {
            _lastSlot = _body.Slot;
            _lastChoice = _body.Choice;
            UiEngine.Log(LogLevel.Debug, $"Equipment selection slot={_lastSlot}, compatible={_lastChoice >= 0}");
        }
    }

    private bool _readyLogged;

    internal static void Backing(UiDraw ui)
    {
        // Cover even the area outside the window's content clip, then add a
        // second opaque base within the window, above earlier managed draws.
        float w = ui.Width, h = ui.Height;
        ui.DrawRect(UiLayer.Background, 0, 0, w, h, EquipmentStyle.Night);
        ui.DrawRect(UiLayer.Window, 0, 0, w, h, EquipmentStyle.Night);
        for (int j = 0; j < 64; ++j)
        {
            float t = j / 63f;
            ui.DrawRect(UiLayer.Window, 0, j * h / 64, w, (j + 1) * h / 64 + 1,
                new Color((byte)(37 - 22*t), (byte)(44 - 24*t), (byte)(65 - 33*t)));
        }
        for (int n = 0; n < 10; ++n)
        {
            float r = h * (.12f + n * .054f), x = w * (.15f + .7f * (n % 2)), y = h * (.24f + .05f*n);
            ui.DrawRect(UiLayer.Window, x-r, y-r, x+r, y+r, EquipmentStyle.Sky.WithAlpha(16), r, Math.Max(1, h/950));
        }
    }

    private static void Banner(UiDraw ui, string summary)
    {
        float f = Math.Min(ui.Height / 1080, ui.Width / 1920) * 15;
        float w = ui.Width * .96f;
        var text = EquipmentView.Fit(ui, summary, w, f);
        var size = EquipmentStyle.Measure(ui, text, f);
        EquipmentStyle.Text(ui, UiLayer.Window, (ui.Width - size.Width) / 2, NavigationHeader.Bottom + .23f*f,
            text, EquipmentStyle.Ivory, f);
    }
}
