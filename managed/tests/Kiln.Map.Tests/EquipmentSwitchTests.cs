// SPDX-License-Identifier: MIT
using Kiln;
using Xunit;

namespace MapTests;

/// <summary>The player's Equipment Manager setting: starts and stops at once, says what is missing, and leaves the panel on
/// the Character page in place whenever it does not run.</summary>
public sealed class EquipmentSwitchTests : MapTestBase, IDisposable
{
    private readonly LookSettings _look = PlayerLook.Current;
    private readonly Func<(CapabilityReason, string)> _missing = MenuRoutes.Missing;
    private (CapabilityReason, string) _need = (CapabilityReason.None, "");

    public EquipmentSwitchTests()
    {
        MenuRoutes.Missing = () => _need;
        // Once, also after a test whose tick started Kiln.Map (MenuRoutes.Start listens too).
        PlayerLook.EquipmentManagerChanged -= MenuRoutes.Refresh;
        PlayerLook.EquipmentManagerChanged += MenuRoutes.Refresh;
        Set(false);
    }

    private static void Set(bool on) => PlayerLook.Use(PlayerLook.Current with { EquipmentManager = on });

    private static void Runs(bool on)
    {
        Assert.Equal(on, MenuRoutes.Running);
        Assert.Equal(on, EquipmentOverlayHost.Installed);
        Assert.Equal(on, KeyBindings.Find(EquipmentLauncher.Id) != null);
    }

    [Fact]
    public void TheSettingStartsAndStopsItWithoutARestart()
    {
        Runs(false);
        MenuRoutes.Refresh();
        Runs(false);
        Set(true);
        Runs(true);
        MenuRoutes.Refresh();
        Runs(true);
        Set(false);
        Runs(false);
        Set(true);
        Runs(true);
    }

    [Fact]
    public void AMissingPartKeepsThePanelAndItStartsWhenThePartIsThere()
    {
        _need = (CapabilityReason.SymbolMissing, "needs map.tabs: not known on this game build");
        Set(true);
        Runs(false);
        _need = (CapabilityReason.None, "");
        MenuRoutes.Refresh();
        Runs(true);
        _need = (CapabilityReason.Faulted, "opening the menu faulted: off for this session");
        MenuRoutes.Refresh();
        Runs(false);
    }

    [Fact]
    public void AMissingPartIsSaidOnceAndOnlyWhenItStaysMissing()
    {
        _need = (CapabilityReason.SymbolMissing, "needs map.tabs");
        Set(true);
        Assert.DoesNotContain(Logs, l => l.Contains("needs map.tabs"));
        for (var i = 0; i < 3; i++) MenuRoutes.Refresh();
        Assert.Single(Logs, l => l.Contains("needs map.tabs"));
    }

    void IDisposable.Dispose()
    {
        Set(false);
        PlayerLook.EquipmentManagerChanged -= MenuRoutes.Refresh;
        MenuRoutes.Missing = _missing;
        PlayerLook.Use(_look);
        base.Dispose();
    }
}
