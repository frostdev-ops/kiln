// SPDX-License-Identifier: MIT
namespace Kiln;

// Shares the Character panel's tick and mirror notifications. Kiln.Map owns the
// selected tab reader and the session-bound handoff for this registration.
internal static class EquipmentOverlayHost
{
    internal readonly record struct Menu(HudScreen Tab, ulong Frame, uint World, ulong Generation);
    internal readonly record struct Snapshot(HudScreen Tab, ulong Frame, uint World, ulong Generation, EquipmentSheet Sheet);
    private sealed record Reader(Func<Menu> Menu, Func<(uint World, ulong PopupFrame)>? Context,
        Func<NavigationPage, Menu, bool, bool>? Route);
    private sealed record Visit(Reader Owner, uint World, uint View);
    private static Reader? _reader;
    private static Visit? _visit;
    internal static bool Installed => Volatile.Read(ref _reader) != null;
    internal static uint Demand => Volatile.Read(ref _visit) is { } v && Current(v) ? 1u : 0u;

    internal static void Install(Func<Menu> menu, Func<(uint World, ulong PopupFrame)>? context = null,
        Func<NavigationPage, Menu, bool, bool>? route = null)
    {
        Interlocked.CompareExchange(ref _reader, new Reader(menu, context, route), null);
        EquipmentPanel.SheetChanged(); // the panel on the Character page closes and gives its focus back
    }

    internal static void Shutdown()
    {
        EquipmentOverlayVisit.Shutdown();
        Interlocked.Exchange(ref _reader, null);
        EquipmentBoxes.Close();
        EquipmentOverlay.Reset();
        if (Interlocked.Exchange(ref _visit, null) != null) UiEngine.Recount();
    }

    // Observe the selected tab while the Equipment Manager is open over the menu.
    internal static Menu ObserveMenu() => Volatile.Read(ref _reader)?.Menu() ?? default;

    // The native HUD may still name the original opener. It can disqualify
    // a screen (e.g. customization) but never chooses the destination.
    internal static bool EligibleScreen(GameScreen screen) =>
        screen.Frame != 0 && EquipmentPanel.MenuHud(screen) &&
        screen.Crafting is not ({ AtStation: true } or { IsFactory: true }) &&
        !UiConfirm.GameDialogUp && UiEntityScreens.Open == 0 && !HudPanels.Arranging;

    internal static unsafe bool PointerAvailable
    {
        get
        {
            var table = UiNative.Drag;
            return table != null && table->PointerFn != null;
        }
    }

    // Render callback only. A release must finish before either a pointer
    // activation or a simultaneous key/pad shortcut can cross into Equipment.
    internal static unsafe bool PointerClear()
    {
        var table = UiNative.Drag;
        if (table == null || table->PointerFn == null) return false;
        var p = new UiNative.Pointer { Size = (uint)sizeof(UiNative.Pointer) };
        return table->PointerFn(&p) != 0 && p.Held == 0 && (p.Flags & UiNative.PointerDragging) == 0;
    }

    // From dev.33.23 the popup feed also carries passive item tooltips.
    // A tooltip can have no rectangle on its first frame. Reject missing,
    // inconsistent and mixed observations, including unknown future flags.
    internal static bool TryReadClearFrame(out ulong frame)
    {
        frame = 0;
        if (UiNative.ReadPopups() is not { Frame: > 0 } p) return false;
        if (p is not ({ Flags: 0, Count: 0 } or
            { Flags: UiNative.PopupTooltip, Count: <= UiNative.PopupsMax })) return false;
        frame = p.Frame;
        return true;
    }

    private static (uint World, ulong PopupFrame) ReadContext(bool tick, bool open = false)
    {
        if (EquipmentOverlayVisit.Active != open || !EquipmentManager.Recent || !UiEngine.HudReady || !UiNative.HasGameUi || !UiWidgets.Available ||
            UiEngine.CaptureWanted() != (open ? 1u : 0u) || (!open && UiNative.ReadStatus() is not { Capturing: 0 }) ||
            !EquipmentManager.NoWheel || UiNative.DrawingOffReason != null ||
            Ui.MenuOpen || KilnShell.Visible || UiEngine.WaitsForKey || ConfirmPanel.Demand != 0 ||
            UiNative.ModKeysBlocked() || UiNative.ChatInput() != null ||
            !TryReadClearFrame(out var popupFrame)) return default;
        // Tick must be able to establish initial demand before widgets publish
        // their first frame. Only live input may offer a shortcut or a draw.
        var input = UiWidgets.Input;
        if (input.TextActive || (!tick && !input.Live)) return default;
        return (EquipmentManager.OverlayWorld, popupFrame);
    }

    internal static bool IsOrigin(NavigationPage target, HudScreen origin) => (target, origin) is
        (NavigationPage.Character, HudScreen.Character) or (NavigationPage.Backpack, HudScreen.Backpack) or
        (NavigationPage.Skills, HudScreen.SkillTree) or (NavigationPage.World, HudScreen.Map) or
        (NavigationPage.Journal, HudScreen.Journal) or (NavigationPage.Crafting, HudScreen.PlayerCrafting);

    internal static bool CanSwitch(NavigationPage target, Snapshot origin) => Route(target, origin, false);
    internal static bool TrySwitch(NavigationPage target, Snapshot origin) => Route(target, origin, true);

    // An original-tab selection is a local collapse only. The caller owns
    // gestures, dispatch, and cancellation. Recheck observations at dispatch,
    // while the manager is still the sole capture owner. Never post a retry.
    private static bool Route(NavigationPage target, Snapshot origin, bool dispatch)
    {
        if (target is not (NavigationPage.Character or NavigationPage.Backpack or NavigationPage.Skills or NavigationPage.World or
                NavigationPage.Journal or NavigationPage.Crafting) || origin is { World: 0 } or { Generation: 0 } or { Frame: 0 } ||
            Volatile.Read(ref _reader) is not { } reader) return false;
        try
        {
            var screen = EquipmentPanel.CurrentScreen();
            if (screen.Frame < origin.Frame || !EligibleScreen(screen) ||
                PlayerStorageMirror.Sheet is not { View: > 0, Seq: > 0, Slots.Length: > 0 } live ||
                origin.Sheet?.View != live.View) return false;
            if (dispatch)
            {
                if (ReadContext(false, open: true) != (origin.World, screen.Frame)) return false;
            }
            else if (EquipmentManager.OverlayWorld != origin.World) return false;
            var expected = new Menu(origin.Tab, screen.Frame, origin.World, origin.Generation);
            if (IsOrigin(target, origin.Tab)) return !dispatch && reader.Menu() == expected;
            return ReferenceEquals(reader, Volatile.Read(ref _reader)) && reader.Route?.Invoke(target, expected, dispatch) == true;
        }
        catch (Exception e)
        {
            if (dispatch) UiEngine.Log(LogLevel.Warn, $"Equipment tab handoff unavailable: {e.GetType().Name}");
            return false;
        }
    }

    private static bool Current(Visit visit) => ReferenceEquals(visit.Owner, Volatile.Read(ref _reader)) &&
        PlayerStorageMirror.Sheet is { Slots.Length: > 0 } sheet && sheet.View == visit.View;

    internal static void SheetChanged()
    {
        if (Volatile.Read(ref _visit) is { } visit && !Current(visit)) Retire(visit);
    }

    private static void Retire(Visit? visit)
    {
        if (visit != null && ReferenceEquals(Interlocked.CompareExchange(ref _visit, null, visit), visit))
        {
            EquipmentOverlay.Reset();
            UiEngine.Recount();
        }
    }

    // At priority 0 kiln.map may still publish the preceding UI frame. Keep
    // demand through that handoff without retaining any actionable tab or sheet.
    internal static void Tick(GameScreen screen, bool available)
    {
        var visit = Volatile.Read(ref _visit);
        if (!available || Volatile.Read(ref _reader) is not { } reader ||
            !Read(reader, screen, true, out var observed))
        {
            Retire(visit);
            return;
        }
        EquipmentOverlay.Observe(observed);
        if (visit != null && ReferenceEquals(visit.Owner, reader) && visit.World == observed.World &&
            visit.View == observed.Sheet.View) return;
        var next = new Visit(reader, observed.World, observed.Sheet.View);
        Interlocked.Exchange(ref _visit, next);
        if (!Current(next)) Retire(next);
        else UiEngine.Recount();
    }

    internal static bool TryRead(out Snapshot snapshot)
    {
        snapshot = default;
        if (Volatile.Read(ref _visit) is not { } visit || !Current(visit)) return false;
        // One bounded retry if priority 90 or the next screen raced the reads.
        for (var attempt = 0; attempt < 2; ++attempt)
        {
            var screen = EquipmentPanel.CurrentScreen();
            if (!Read(visit.Owner, screen, false, out var live)) continue;
            if (live.World != visit.World || live.Sheet.View != visit.View ||
                !ReferenceEquals(live.Sheet, PlayerStorageMirror.Sheet) ||
                !ReferenceEquals(visit, Volatile.Read(ref _visit)) || !Current(visit)) return false;
            snapshot = live;
            return true;
        }
        return false;
    }

    private static bool Read(Reader reader, GameScreen screen, bool tick, out Snapshot snapshot)
    {
        snapshot = default;
        if (!EligibleScreen(screen) ||
            PlayerStorageMirror.Sheet is not { View: > 0, Seq: > 0, Slots.Length: > 0 } sheet) return false;
        try
        {
            var (world, popupFrame) = reader.Context?.Invoke() ?? ReadContext(tick);
            if (world == 0 || !Fresh(popupFrame, screen.Frame, tick)) return false;
            var menu = reader.Menu();
            if (menu.World != world || menu.Generation == 0 || !Fresh(menu.Frame, screen.Frame, tick) ||
                menu.Tab is not (HudScreen.Character or HudScreen.Backpack or HudScreen.Map or HudScreen.Journal
                    or HudScreen.PlayerCrafting or HudScreen.SkillTree or HudScreen.Social)) return false;
            snapshot = new(menu.Tab, screen.Frame, world, menu.Generation, sheet);
            return true;
        }
        catch { return false; }
    }

    private static bool Fresh(ulong observed, ulong frame, bool tick) =>
        observed != 0 && (observed == frame || (tick && observed == frame - 1));
}
