// SPDX-License-Identifier: MIT
namespace Kiln;

// One launcher for all selected Play tabs. A visible target never performs a move.
// Capture, release and fresh-input checks belong to EquipmentOverlayVisit.
internal static class EquipmentOverlay
{
    private static string Label => KilnText.T("equipment_manager.heading_equipment");
    private const uint Flags = ImGuiFlags.NoTitleBar | ImGuiFlags.NoResize | ImGuiFlags.NoMove |
        ImGuiFlags.NoScrollbar | ImGuiFlags.NoScrollWithMouse | ImGuiFlags.NoBackground |
        ImGuiFlags.NoSavedSettings | ImGuiFlags.NoFocusOnAppearing | ImGuiFlags.NoNav;

    private sealed class Target(EquipmentOverlayHost.Snapshot snapshot, long version, int epoch, string keyboard, string controller)
    {
        internal readonly EquipmentOverlayHost.Snapshot View = snapshot;
        internal readonly int Epoch = epoch;
        internal readonly string Keyboard = keyboard, Controller = controller;
        internal long Painted;
        internal long DeclinedUntil;
        internal EquipmentLauncher.Gesture Click;

        internal bool Matches(EquipmentOverlayHost.Snapshot current) =>
            version == Interlocked.Read(ref _revision) && View.Tab == current.Tab && View.Generation == current.Generation && View.World == current.World &&
            ReferenceEquals(View.Sheet, current.Sheet) && Epoch == EquipmentManager.OverlayEpoch &&
            Environment.TickCount64 - Interlocked.Read(ref Painted) is >= 0 and < 500;
    }

    private sealed record Edge(Target Visit, bool Pad);
    private static Target? _visible;
    private static Edge? _edge;
    private static long _recognized, _revision;
    internal static long RecognitionCount => Interlocked.Read(ref _recognized);

    internal static void Reset()
    {
        Interlocked.Increment(ref _revision);
        Interlocked.Exchange(ref _visible, null);
        Interlocked.Exchange(ref _edge, null);
    }

    // A complete trip to a different tab and back can happen between paints.
    // An older priority-zero sample must not invalidate a newer presentation.
    internal static void Observe(EquipmentOverlayHost.Snapshot next)
    {
        if (Volatile.Read(ref _visible) is { } t && next.Frame >= t.View.Frame && !t.Matches(next))
            Reset();
    }

    // Input callbacks only offer a single edge against an already painted target.
    // The UI thread rechecks the native snapshot, including any focus cancellation.
    internal static bool Signal(bool pad)
    {
        var t = Volatile.Read(ref _visible);
        return t != null && EquipmentOverlayHost.TryRead(out var live) && t.Matches(live) &&
            ReferenceEquals(t, Volatile.Read(ref _visible)) &&
            Interlocked.CompareExchange(ref _edge, new Edge(t, pad), null) == null;
    }

    // For a slot's own box in the game's menu (render callback only): the same screen, at that slot. False: not now.
    internal static bool TryOpenAt(string slot, string device) =>
        EquipmentOverlayHost.TryRead(out var live) && EquipmentOverlayVisit.TryOpen(live, device, slot);

    internal static void Draw(UiDraw ui)
    {
        var version = Interlocked.Read(ref _revision);
        if (!EquipmentOverlayHost.TryRead(out var live) || !EquipmentOverlayVisit.MayOffer(live))
        {
            if (Volatile.Read(ref _visible) != null) Reset();
            return;
        }
        var depth = ui.LookDepth;
        try
        {
            ui.PushWindowLook(null, UiStyle.Player, null);
            if (!Paint(ui, live, version)) Reset();
        }
        catch (Exception e)
        {
            Reset();
            UiEngine.Log(LogLevel.Warn, $"Equipment header unavailable: {e.Message}");
        }
        finally { ui.RestoreLooks(depth); }
    }

    private static void Notice(UiDraw ui, EquipmentLauncher.Box box, string message)
    {
        float f = .8f * NavigationHeader.BodyFont(ui);
        float y = Math.Max(box.Bottom + 2, Math.Min(ui.Width / 1920, ui.Height / 1080) * 86);
        var size = EquipmentStyle.Measure(ui, message, f);
        float x = Math.Clamp(box.X + (box.W - size.Width) / 2, f, Math.Max(f, ui.Width - size.Width - f));
        ui.DrawRect(UiLayer.Foreground, x - f * .55f, y, x + size.Width + f * .55f, y + size.Height + f * .5f,
            EquipmentStyle.Night.WithAlpha(238), 3);
        EquipmentStyle.Text(ui, UiLayer.Foreground, x, y + .25f * f, message, EquipmentStyle.Silver, f);
    }

    private static bool Paint(UiDraw ui, EquipmentOverlayHost.Snapshot live, long version)
    {
        var pad = UiWidgets.Input.Device == UiInputDevice.Gamepad;
        var keyboard = EquipmentManager.Prompt(false);
        var controller = EquipmentManager.Prompt(true);
        var prompt = pad ? controller : keyboard;
        if (EquipmentOverlayArt.Layout(ui, Label, prompt, pad, UiGameLook.Scale) is not { } plan) return false;
        var box = plan.Bounds;
        using var inset = ui.PushVar(UiStyleVar.WindowPadding, 0, 0);
        using var border = ui.PushVar(UiStyleVar.WindowBorderSize, 0);
        ui.NextWindowPos(box.X, box.Y, 1);
        ui.NextWindowSize(box.W, box.H, 1);
        var show = ui.BeginWindowNoClose("###kiln.equipment.overlay", Flags);
        try
        {
            if (!show) return false;
            var t = Volatile.Read(ref _visible);
            if (t == null || !t.Matches(live) || t.Keyboard != keyboard || t.Controller != controller)
                t = new Target(live, version, EquipmentManager.OverlayEpoch, keyboard, controller);

            var pointer = ui.Pointer;
            var over = !pad && pointer is { } at && box.Contains(at.X, at.Y) && UiNative.IsWindowHovered() == true;
            bool click = t.Click.Update(plan, over && !ui.ButtonHeld(UiMouseButton.Right), ui.ButtonHeld(),
                pointer?.X ?? -1, pointer?.Y ?? -1);
            var edge = Interlocked.Exchange(ref _edge, null);
            if ((click || ReferenceEquals(edge?.Visit, t)) && ReferenceEquals(t, Volatile.Read(ref _visible)) &&
                EquipmentOverlayHost.TryRead(out var check) && t.Matches(check))
            {
                string device = click ? "pointer" : edge!.Pad ? "controller" : "binding";
                Interlocked.Increment(ref _recognized);
                if (EquipmentOverlayVisit.TryOpen(check, device)) return false;
                t.DeclinedUntil = Environment.TickCount64 + 1400;
            }
            EquipmentOverlayArt.Draw(ui, plan, Label, prompt, pad, over);
            if (t.DeclinedUntil > Environment.TickCount64)
                Notice(ui, box, KilnText.T("equipment_manager.cannot_open"));
            Interlocked.Exchange(ref t.Painted, Environment.TickCount64);
            if (version != Interlocked.Read(ref _revision)) return false;
            Volatile.Write(ref _visible, t);
            return true;
        }
        finally { ui.EndWindow(); }
    }
}
