// SPDX-License-Identifier: MIT
// Private destinations for managed navigation. No enum value here is a native tab number.

namespace Kiln;

internal enum NavigationPage { None, Social, World, Journal, Crafting, Backpack, Character, Equipment, Skills }

internal static class NavigationPages
{
    internal static ReadOnlySpan<NavigationPage> Visible(bool social, bool equipment)
    {
        ReadOnlySpan<NavigationPage> pages = equipment
            ? [NavigationPage.Social, NavigationPage.World, NavigationPage.Journal, NavigationPage.Crafting,
               NavigationPage.Backpack, NavigationPage.Character, NavigationPage.Equipment, NavigationPage.Skills]
            : [NavigationPage.Social, NavigationPage.World, NavigationPage.Journal, NavigationPage.Crafting,
               NavigationPage.Backpack, NavigationPage.Character, NavigationPage.Skills];
        return social ? pages : pages[1..];
    }

    internal static NavigationPage Step(NavigationPage current, bool forward, bool social, bool equipment)
    {
        var pages = Visible(social, equipment);
        for (int i = 0; i < pages.Length; ++i)
            if (pages[i] == current)
                return pages[(i + (forward ? 1 : pages.Length - 1)) % pages.Length];
        return NavigationPage.None;
    }
}

// A visit is never reused. Only the render thread updates gesture state.
internal sealed class NavigationVisit(uint world, EquipmentSheet initial)
{
    internal readonly uint World = world;
    internal readonly uint View = initial.View;
    internal readonly EquipmentView Body = new();
    internal EquipmentHud? Hud;
    internal EquipmentSheet LastSheet = initial;
    internal long LastDraw = Environment.TickCount64;
    internal volatile bool Captured;
    // A loss can occur entirely between two overlay frames. Only the render
    // thread may retire its token, and only after observing neutral input.
    private object? _interruption;
    internal object? Interruption => Volatile.Read(ref _interruption);
    private int _cancelMoves;
    private long _returningSince;
    internal void Suspend()
    {
        Interlocked.Exchange(ref _returningSince, 0);
        Interlocked.Exchange(ref _missingSince, 0);
        Interlocked.Exchange(ref _cancelMoves, 1);
        Interlocked.Exchange(ref _interruption, new object());
    }

    internal bool ReturnExpired(long now)
    {
        var start = Interlocked.CompareExchange(ref _returningSince, now, 0);
        return start != 0 && now - start >= 2000;
    }

    internal void ReturnDrawing() => Interlocked.Exchange(ref _returningSince, 0);

    internal void CancelIntent()
    {
        if (Interlocked.Exchange(ref _cancelMoves, 0) != 0) EquipmentMoves.Cancel();
    }

    internal void InterruptGestures()
    {
        Active = _armed = _held = false;
        _pressed = NavigationPage.None;
        _layout = null;
        Interlocked.Exchange(ref _queued, 0);
        Body.ResetGesture();
    }

    internal bool Resume(object token) => Interlocked.CompareExchange(ref _interruption, null, token) == token;
    private long _missingSince;
    internal bool WaitingForSheet(long now, bool missing)
    {
        if (!missing)
        {
            if (Interlocked.Read(ref _missingSince) != 0) Interlocked.Exchange(ref _missingSince, 0);
            return false;
        }
        var start = Interlocked.CompareExchange(ref _missingSince, now, 0);
        return start == 0 || now - start < 2000;
    }
    private bool _armed, _held;
    private NavigationPage _pressed;
    private (UiInputDevice Device, float W, float H, float Scale)? _layout;
    private int _queued;
    internal bool Queued => Volatile.Read(ref _queued) != 0;
    internal bool TryQueue() => Interlocked.CompareExchange(ref _queued, 1, 0) == 0;
    internal bool Active { get; private set; }

    // A release must belong to a press on the same control. Never arm on a
    // carried input or count the release frame as a new action.
    internal NavigationPage Input(NavigationPage hover, bool held, bool right, PadButtons pad, UiInputDevice device,
        float w, float h, float scale, NavigationPage key, bool confirmed, bool openingHeld)
    {
        // Accept a fresh edge on a different device, never a release or a drag
        // carried across devices. KeyPressed does not repeat.
        var switchTap = _layout is { } old && old.Device != device && old.W == w && old.H == h &&
            old.Scale == scale && _armed && !_held && !held && !right && key != NavigationPage.None;
        if ((_layout != (device, w, h, scale) && !switchTap) || !confirmed || openingHeld || Queued)
        {
            _armed = false;
            _pressed = NavigationPage.None;
        }
        _layout = (device, w, h, scale);
        var wasHeld = _held;
        _held = held;
        Active = _armed;
        if (!_armed)
        {
            _armed = confirmed && !openingHeld && !Queued && !held && !right && pad == PadButtons.None && key == NavigationPage.None;
            return NavigationPage.None;
        }
        if (held && !wasHeld) _pressed = hover;
        if (right) _pressed = NavigationPage.None;
        if (_pressed != NavigationPage.None) Active = false;
        if (held || right) return NavigationPage.None;
        var target = wasHeld ? (_pressed == hover ? hover : NavigationPage.None) : key;
        _pressed = NavigationPage.None;
        if (target is NavigationPage.Equipment or NavigationPage.Social) return NavigationPage.None;
        if (target != NavigationPage.None) Active = false;
        return target;
    }

    internal enum State { Closed, Waiting, Ready, Suspended }

    internal static bool PlayHud(GameScreen screen) =>
        screen is { State: GameUiState.Play, Hud: HudScreen.InGame, Kind: ScreenKind.InGame, Frame: > 0, PopupOpen: false, Crafting: null, StationWorkshop: 0 };

    // Map publishes at UI priority 90, after the priority 0 screen callback.
    // A one-frame lag keeps the visit alive but cannot authorize an action.
    internal static State Check(GameScreen screen, ulong hudFrame)
    {
        if (!PlayHud(screen) || hudFrame == 0) return State.Closed;
        if (hudFrame == screen.Frame) return State.Ready;
        return hudFrame == screen.Frame - 1 ? State.Waiting : State.Closed;
    }
}
