// SPDX-License-Identifier: MIT
namespace Kiln;

// Called only for matching downs. Null leaves normal dispatch in charge. Both
// bool results end this binding's route, even if the menu closed during Signal.
internal static class EquipmentOverlayInput
{
    internal static bool? TryPress(KeyBinding b, uint vk, uint scan, KeyMods mods, bool pad, bool captured,
        bool repeat, uint physical) =>
        TryPress(b, vk, scan, mods, pad, captured, repeat, physical, EquipmentOverlay.Signal);

    internal static bool? TryPress(KeyBinding b, uint vk, uint scan, KeyMods mods, bool pad, bool captured,
        bool repeat, uint physical, Func<bool, bool> signal)
    {
        if (!EquipmentLauncher.IsBinding(b) || !EquipmentOverlayHost.Installed) return null;
        if (captured || (b.Scope is { } scope && scope.Context.Active != scope.Value)) return false;

        // Only a positive plain-HUD observation at the edge may take the normal
        // gameplay path. A stale/hidden launcher cannot turn into a pad post.
        var screen = EquipmentPanel.CurrentScreen();
        var key = new KeyChord(vk, mods);
        if (key.IsPad != pad || !EquipmentLauncher.CanSignal(b, key, scan)) return false;
        if (repeat || b.IsDown) return repeat && b.IsDown && b.Consume;
        if (NavigationVisit.PlayHud(screen)) return null;
        if (!EquipmentPanel.MenuHud(screen) || !b.Consume) return false;

        // Publish the physical hold before the render thread can accept the
        // edge and sample neutral. A declined signal leaves no phantom hold.
        // Inactive holds never dispatch a release callback, even on rebind.
        b.Hold(physical, active: false);
        bool accepted = false;
        try { return accepted = signal(pad); }
        finally { if (!accepted) b.LetGo(physical); }
    }
}
