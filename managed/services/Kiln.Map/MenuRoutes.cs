// SPDX-License-Identifier: MIT
// The player's Equipment Manager (Settings > Kiln, off by default): starts it while it is on and everything it needs is
// here, else the panel on the Character page stays. And the ways from it to the game's own menu: opening a tab from play,
// and switching tabs in the menu that is open.
namespace Kiln;

internal static class MenuRoutes
{
    internal const string Capability = "ui.equipment_manager";
    private static readonly object Lock = new();
    private static EquipmentManager? _manager;
    private static bool _reported;
    private static string? _said, _missing;

    /// <summary>Why the Equipment Manager cannot run here (<see cref="CapabilityReason.None"/>: it can). Tests replace it.</summary>
    internal static Func<(CapabilityReason Reason, string Why)> Missing = Look;

    internal static bool Running
    {
        get { lock (Lock) return _manager != null; }
    }

    internal static void Start()
    {
        PlayerLook.EquipmentManagerChanged += Refresh;
        var context = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(typeof(MenuRoutes).Assembly);
        if (context != null) context.Unloading += static _ => Shutdown();
        Refresh();
    }

    /// <summary>Follows the player's setting and what is here now. Any thread. Also runs with every report of Kiln.Map's
    /// capability rows: the game's names can load after the start, and a fault can take a part away.</summary>
    internal static void Refresh()
    {
        lock (Lock)
        {
            var on = PlayerLook.Current.EquipmentManager;
            if (!on && !_reported) return;  // never switched on: nothing runs and no row says so
            var (reason, why) = on ? Missing() : (CapabilityReason.Policy, "switched off in Settings > Kiln");
            try
            {
                if (reason == CapabilityReason.None) Install();
                else Remove();
            }
            catch (Exception e)
            {
                (reason, why) = (CapabilityReason.Faulted, $"{e.GetType().Name}: {e.Message}");
                Remove();
            }
            _reported = true;
            ServiceCaps.Report(Capability, reason == CapabilityReason.None ? CapabilityState.Available : CapabilityState.Unavailable,
                reason, why);
            var line = !on ? "The Equipment Manager is off." : reason == CapabilityReason.None ? "The Equipment Manager is on."
                : $"The Equipment Manager cannot run here, the Character page keeps its equipment panel: {why}";
            // The game's names can load a little after the start: a missing part is news when it is still missing next time.
            var missing = on && reason != CapabilityReason.None ? why : null;
            var again = missing == _missing;
            _missing = missing;
            if (line == _said || (missing != null && !again)) return;
            _said = line;
            MapCalls.Log(missing != null ? LogLevel.Warn : LogLevel.Info, line);
        }
    }

    private static unsafe (CapabilityReason Reason, string Why) Look()
    {
        if (!Client.Available || !Client.IsClient) return (CapabilityReason.WrongSide, "it is part of the game client");
        if (UiNative.T == null) return ServiceCaps.MissingService("kiln.ui", "Kiln's overlay (kiln.ui) is not here");
        if (UiNative.DrawingOffReason is { } off) return (CapabilityReason.Faulted, off);
        if (!UiNative.HasGameUi || UiNative.T3 == null || UiNative.PopupsSlot == null || !UiWidgets.Available ||
            !EquipmentManager.WheelSupported || !EquipmentOverlayHost.PointerAvailable)
            return (CapabilityReason.ServiceOlder, "this kiln-ui is older than Kiln's other files");
        var needs = ServiceCaps.Cause(CapabilityReason.None, "", "ui.screens", "ui.popups", "map.open", "map.tabs");
        if (needs.Reason != CapabilityReason.None) return needs;
        if (MapNative.ReadState(out var why) is not { } state) return (CapabilityReason.ServiceMissing, why);
        return state.Has(MapNative.OpOpenMenu) && state.Has(MapNative.OpSwitchTab)
            ? (CapabilityReason.None, "")
            : (CapabilityReason.SymbolMissing, state.Reason.Length > 0 ? state.Reason : "Kiln cannot open the game's menu tabs here");
    }

    private static void Install()
    {
        if (_manager != null) return;
        using var scope = MapRuntime.AsKiln();
        _manager = new EquipmentManager(() => HudFrame(Client.ClientWorldSession), (page, world) => _ = Request(page, world));
        _manager.Install();
        EquipmentMoves.Install();
        EquipmentOverlayHost.Install(MapRuntime.OverlayMenu, route: OverlayRoute);
    }

    private static void Remove()
    {
        if (_manager is not { } manager) return;
        _manager = null;
        try { EquipmentOverlayHost.Shutdown(); }
        finally
        {
            try { manager.Dispose(); }
            finally { EquipmentMoves.Uninstall(); }
        }
    }

    // Only with the assembly: a hosted world can stop while the game and its runtime go on.
    internal static void Shutdown()
    {
        PlayerLook.EquipmentManagerChanged -= Refresh;
        try
        {
            lock (Lock) Remove();
        }
        catch (Exception e) { MapCalls.Log(LogLevel.Warn, $"Equipment Manager: {e.Message}"); }
    }

    // This method is called on the game thread. The completion only logs.
    internal static async Task Request(NavigationPage page, uint world)
    {
        var target = Target(page);
        if (target == MapMenuTab.None) return;
        try
        {
            // OpenMenu's public convenience overload uses session zero (whatever world is
            // live when Kiln acts). Bind this one-shot handoff to the validated HUD instead.
            if (PlayableHud(world) is not { } hud) return;
            var result = await MapControl.Run(MapOperation.OpenMenu, new MapScreen(hud.Session, 0),
                MapScreenKind.MenuTab, target);
            MapCalls.Log(result.Ok ? LogLevel.Info : LogLevel.Warn, $"Equipment handoff {target}: {result}");
        }
        catch (Exception e) { MapCalls.Log(LogLevel.Warn, $"Equipment handoff failed: {e.Message}"); }
    }

    internal static MapMenuTab Target(NavigationPage page) => page switch
    {
        NavigationPage.World => MapMenuTab.Map,
        NavigationPage.Journal => MapMenuTab.Journal,
        NavigationPage.Crafting => MapMenuTab.Crafting,
        NavigationPage.Backpack => MapMenuTab.Inventory,
        NavigationPage.Character => MapMenuTab.Character,
        NavigationPage.Skills => MapMenuTab.Skills,
        _ => MapMenuTab.None
    };

    // A query is draw-safe. For a dispatch the caller has revalidated focus,
    // capture, the HUD, popup and world on the client thread. Match the exact
    // selected tab and publication once more before handing off to kiln.map.
    internal static bool OverlayRoute(NavigationPage page, EquipmentOverlayHost.Menu expected, bool dispatch)
    {
        var target = Target(page);
        if (target == MapMenuTab.None || expected.World == 0 || expected.Generation == 0 || expected.Frame == 0 ||
            EquipmentOverlayHost.IsOrigin(page, expected.Tab) ||
            MapNative.ReadState(out _) is not { } state || !state.Has(MapNative.OpSwitchTab) ||
            MapRuntime.OverlayMenuFrom(state) != expected) return false;
        if (!dispatch) return true;
        using var scope = MapRuntime.AsKiln();
        var result = Map.SwitchTab(target, new MapScreen(expected.World, expected.Generation));
        _ = ObserveSwitch(target, result);
        // Synchronous refusal (unsupported, wrong thread, full queue) must
        // not masquerade as an accepted request. Never wait on a UI thread.
        return !result.IsCompleted || (result.IsCompletedSuccessfully && result.GetAwaiter().GetResult().Ok);
    }

    private static async Task ObserveSwitch(MapMenuTab target, Task<MapControlResult> request)
    {
        try
        {
            var result = await request;
            MapCalls.Log(result.Ok ? LogLevel.Info : LogLevel.Warn, $"Equipment tab {target}: {result}");
        }
        catch (Exception e) { MapCalls.Log(LogLevel.Warn, $"Equipment tab {target} ended: {e.GetType().Name}"); }
    }

    internal static ulong HudFrame(uint world) => PlayableHud(world)?.Frame ?? 0;

    private static MapStateData? PlayableHud(uint world) =>
        MapNative.ReadState(out _) is { Menu: false, Open: false, Closing: false, KilnClosing: false,
            Screen: MapNative.ScreenNone, Tab: 0, Frame: > 0, Session: > 0, Pending: 0 } state &&
        state.Session == world && (state.Flags & MapNative.StateInGame) != 0 && state.Has(MapNative.OpOpenMenu) ? state : null;
}
