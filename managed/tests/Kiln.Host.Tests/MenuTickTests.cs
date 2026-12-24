// SPDX-License-Identifier: MIT
using Kiln.Host;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Host.Tests;

/// <summary>Kiln's service tick in the main menu: it says how long it has been since the one before, so a limit Kiln means in
/// seconds (<see cref="TickInfo.LimitSeconds"/>) runs out there too. A pet's revive whose world closed while its cost was
/// being taken gets its answer from such a limit.</summary>
public sealed class MenuTickTests : ModsFixture
{
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nuint NoWorld(uint kind) => 0;

    [Fact]
    public unsafe void The_menus_service_tick_carries_its_real_time()
    {
        var api = new KilnApi { World = &NoWorld };
        using var mods = NewManager(new FakeHost());
        var host = (HostRuntime)RuntimeHelpers.GetUninitializedObject(typeof(HostRuntime));
        void Set(string field, object value) =>
            typeof(HostRuntime).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host, value);
        Set("_api", Pointer.Box(&api, typeof(KilnApi*)));
        Set("_hostedPause", new HostedPause());
        Set("_drive", new object());
        Set("_mods", mods);
        Set("_modsLoaded", true);
        var ticks = new List<(double Wall, double Limit)>();
        using var reg = ServiceTick.Add("menu tick test", (in TickInfo t) => ticks.Add((t.WallDeltaMs, t.LimitSeconds)));
        host.UiTick(1);
        Thread.Sleep(60);
        host.UiTick(2);
        host.UiTick(3);  // the next UI frame: not due yet
        Assert.Equal(2, ticks.Count);
        Assert.Equal((0, 0), ticks[0]);  // nothing before it to measure from
        Assert.InRange(ticks[1].Wall, 33, 60_000);
        Assert.InRange(ticks[1].Limit, 0.033, 0.04);
    }
}
