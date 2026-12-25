// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>Kiln.Time (the clock, its speed, the weather) by the contract.</summary>
public sealed class TimeContractTests : ContractTest
{
    [Fact]
    public void With_no_service_every_row_is_off_with_the_reason()
    {
        StartRows(typeof(Time).Assembly);
        Assert.False(Time.Available);
        Assert.False(Time.Ready);
        Assert.False(Time.CanSetSpeed);
        AssertOffline("kiln.time");
        AssertOffOffline("time.speed", "needs kiln.time");
        foreach (var name in (string[])["time.read", "time.set", "time.scale", "time.weather"])
            AssertOffOffline(name, "needs kiln.time");
        // the game client's own clock (since 0.2.0-dev.32.12)
        AssertOffOffline("time.client", "needs kiln.time");
        Assert.False(ClientTime.Available);
        Assert.False(ClientTime.TryGetState(out _));
        Assert.Equal("kiln.time is not loaded", ClientTime.WhyNot());
        AssertUnavailable("time.client", () => _ = ClientTime.State);
        // the weather at the local player (since 1.0)
        AssertOffOffline("time.client_weather", "needs kiln.time");
        Assert.False(ClientWeather.Available);
        Assert.False(ClientWeather.TryGetState(out _));
        Assert.Equal("kiln.time is not loaded", ClientWeather.WhyNot());
        AssertUnavailable("time.client_weather", () => _ = ClientWeather.State);
    }

    [Fact]
    public void A_call_that_needs_the_service_throws_unavailable_naming_it()
    {
        AssertUnavailable("kiln.time", () => _ = Time.State);
        AssertUnavailable("kiln.time", () => Time.Set(7.5));
        AssertUnavailable("kiln.time", () => Time.ResetWeather());
        AssertUnavailable("time.speed", () => Time.SetSpeed(0));
        Assert.False(Time.TryGetState(out _));
    }

    [Fact]
    public void Members_carry_their_side_thread_and_capability()
    {
        AssertHas<ServerOnlyAttribute>(typeof(Time));
        AssertHas<AnyThreadAttribute>(Property(typeof(Time), "State"));
        AssertRequires(Property(typeof(Time), "State"), "kiln.time");
        var set = Method(typeof(Time), "Set", typeof(double), typeof(TimeSetMode));
        AssertHas<TickThreadOnlyAttribute>(set);
        AssertRequires(set, "kiln.time");
        AssertRequires(Method(typeof(Time), "SetSpeed", typeof(double?)), "time.speed");
        AssertHas<ClientOnlyAttribute>(typeof(ClientTime));
        AssertHas<AnyThreadAttribute>(Property(typeof(ClientTime), "State"));
        AssertRequires(Property(typeof(ClientTime), "State"), "time.client");
        AssertHas<AnyThreadAttribute>(Method(typeof(ClientTime), "TryGetState", typeof(ClientDayTime).MakeByRefType()));
        AssertHas<ClientOnlyAttribute>(typeof(ClientWeather));
        AssertHas<AnyThreadAttribute>(Property(typeof(ClientWeather), "State"));
        AssertRequires(Property(typeof(ClientWeather), "State"), "time.client_weather");
        AssertHas<AnyThreadAttribute>(Method(typeof(ClientWeather), "TryGetState", typeof(LocalWeather).MakeByRefType()));
    }
}

/// <summary>Time.SetSpeed on a fake kiln.time table (its table structs are private: laid out by hand, header, three v1
/// functions, then set_time_scale and time_scale_hold).</summary>
public sealed unsafe class TimeSpeedChangeTests : FakeTableTest
{
    private static float _hold;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetScale(float v)
    {
        _hold = v < 0 ? -1 : v;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static float FakeHold() => _hold;

    private static bool _clock;
    private static nuint _world;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeGet(void* state) => _clock ? 0 : 3;  // unavailable: no clock bound

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nuint FakeServerWorld() => _world;

    public TimeSpeedChangeTests()
    {
        _hold = -1;  // the game decides
        _clock = false;
        _world = 0;
        var size = sizeof(ServiceHeader) + 5 * sizeof(nint);
        var t = (byte*)NativeMemory.AllocZeroed((nuint)size);
        *(ServiceHeader*)t = new ServiceHeader { Size = (uint)size, Version = 1 };
        *(delegate* unmanaged[Cdecl]<void*, int>*)(t + sizeof(ServiceHeader)) = &FakeGet;
        *(delegate* unmanaged[Cdecl]<float, int>*)(t + sizeof(ServiceHeader) + 3 * sizeof(nint)) = &FakeSetScale;
        *(delegate* unmanaged[Cdecl]<float>*)(t + sizeof(ServiceHeader) + 4 * sizeof(nint)) = &FakeHold;
        var f = typeof(Time).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        Swap(typeof(Time), "_table", Pointer.Box(null, f.FieldType));
        Backend.Tables["kiln.time"] = (nint)t;
    }

    [Fact]
    public void Setting_the_speed_posts_one_event_and_setting_it_again_none()
    {
        var seen = new List<TimeSpeedChangedEvent>();
        using var sub = Events.On<TimeSpeedChangedEvent>(seen.Add);
        Time.SetSpeed(0);
        Time.SetSpeed(0);
        Time.SetCycle(TimeCycle.Normal);  // gives the clock back to the game
        Assert.Equal(2, seen.Count);
        Assert.Equal(((double?)null, (double?)0, "writer"), (seen[0].Before, seen[0].After, seen[0].By));
        Assert.Equal(((double?)0, (double?)null), (seen[1].Before, seen[1].After));
    }

    [Fact]
    public void Time_speed_is_pending_until_the_server_world_s_clock_is_there()
    {
        var w = Alloc<WorldPrefix>();
        w->Header = new ServiceHeader { Size = (uint)sizeof(WorldPrefix), Version = 1 };
        w->ServerWorld = &FakeServerWorld;
        Backend.Tables["kiln.world"] = (nint)w;
        StartRows(typeof(Time).Assembly);  // a client in its menu: kiln.time can hold a speed, there is no server clock
        Assert.Equal(CapabilityState.Pending, Capabilities.Get("time.speed").State);
        _clock = true;
        _world = 0x1000;  // a server world runs and kiln.time bound its clock
        TimeCaps.Rows.Refresh();
        Assert.True(Capabilities.Is("time.speed"), Capabilities.Why("time.speed"));
    }
}

/// <summary>ClientTime (since 0.2.0-dev.32.12) on a fake kiln.time table laid out by hand: the header, the thirteen v1-v3
/// members (only get is filled: "no server clock") and v4's client_get, which writes KilnTimeClientState by its offsets
/// (size +0, is_day +4, game_client +5, hours +8, day start +16, night start +24, day length +32, night length +40, scale
/// +48, counter +52, step +56, detail +64; 160 bytes, as native/services/time/time_test.cpp pins them).</summary>
public sealed unsafe class ClientTimeTests : FakeTableTest
{
    private static int _rc;
    private static byte _gameClient;
    private static string _detail = "";

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeGet(void* state) => 3;  // no server world: a joined client

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeClientGet(byte* s)
    {
        if (s == null || *(uint*)s < 160) return 1;
        new Span<byte>(s, 160).Clear();
        *(uint*)s = 160;
        s[5] = _gameClient;
        if (_rc == 0)
        {
            s[4] = 0;  // night
            *(double*)(s + 8) = 19.5;
            *(double*)(s + 16) = 6;
            *(double*)(s + 24) = 18;
            *(double*)(s + 32) = 1800;
            *(double*)(s + 40) = 720;
            *(float*)(s + 48) = 1;
            *(uint*)(s + 52) = 7;
            *(ulong*)(s + 56) = 42;
        }
        else System.Text.Encoding.UTF8.GetBytes(_detail, new Span<byte>(s + 64, 95));
        return _rc;
    }

    private static float _rain;
    private static uint _revision;
    private static int _weatherUses, _weatherLooks;  // calls without look_only (they begin the sampling), and with it

    // KilnTimeClientWeather (kiln_time.h): 124 bytes
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeClientWeather(byte* s)
    {
        if (s == null || *(uint*)s < 124) return 1;
        if (s[25] == 0) _weatherUses++;
        else _weatherLooks++;
        new Span<byte>(s, 124).Clear();
        *(uint*)s = 124;
        *(uint*)(s + 4) = _revision;
        s[24] = _gameClient;
        if (_rc == 0)
        {
            *(float*)(s + 8) = 1 - _rain;
            *(float*)(s + 12) = _rain;
        }
        else System.Text.Encoding.UTF8.GetBytes(_detail, new Span<byte>(s + 28, 95));
        return _rc;
    }

    [Fact]
    public void A_joined_client_reads_the_weather_where_it_stands()
    {
        Serve(6);
        (_rc, _gameClient, _rain, _revision) = (0, 1, 0.75f, 3);
        Assert.True(ClientWeather.Available);
        Assert.True(ClientWeather.TryGetState(out var w));
        Assert.Equal(new LocalWeather(0.25f, 0.75f, 0, 0, 3), w);
        Assert.Equal((PlaceWeatherKind.Rain, 0.75f), (w.Kind, w.Strength));
        Assert.Equal("Rain", w.DisplayName);
        Assert.Equal(w, ClientWeather.State);
        Assert.Null(ClientWeather.WhyNot());
        StartRows(typeof(Time).Assembly);
        Assert.True(Capabilities.Is("time.client_weather"), Capabilities.Why("time.client_weather"));

        // the largest share, the earlier one when two are equal
        Assert.Equal(PlaceWeatherKind.Clear, new LocalWeather(0.5f, 0.5f, 0, 0, 1).Kind);
        Assert.Equal(PlaceWeatherKind.Snow, new LocalWeather(0.2f, 0.1f, 0.4f, 0.3f, 1).Kind);
        Assert.Equal((PlaceWeatherKind.Blizzard, 0.7f), (new LocalWeather(0.3f, 0, 0, 0.7f, 1).Kind, new LocalWeather(0.3f, 0, 0, 0.7f, 1).Strength));
    }

    [Fact]
    public void Weather_without_a_player_in_a_world_waits_with_the_reason()
    {
        Serve(6);
        (_rc, _gameClient, _detail) = (3, 1, "no local player yet");
        Assert.False(ClientWeather.Available);
        Assert.False(ClientWeather.TryGetState(out _));
        Assert.Equal(_detail, ClientWeather.WhyNot());
        StartRows(typeof(Time).Assembly);
        Assert.Equal(CapabilityState.Pending, Capabilities.Get("time.client_weather").State);
        var e = Assert.Throws<KilnUnavailableException>(() => _ = ClientWeather.State);
        Assert.Equal("time.client_weather", e.Capability);
        Assert.Contains("no local player", e.Message);
    }

    [Fact]
    public void The_weather_row_is_no_user_of_the_weather()
    {
        Serve(6);
        (_rc, _gameClient, _detail) = (3, 1, "no mod reads it yet");
        (_weatherUses, _weatherLooks) = (0, 0);
        StartRows(typeof(Time).Assembly);
        Assert.Equal(CapabilityState.Pending, Capabilities.Get("time.client_weather").State);
        Assert.Equal(0, _weatherUses);  // a game no mod reads the weather in samples none
        Assert.True(_weatherLooks > 0);
        Assert.False(ClientWeather.TryGetState(out _));
        Assert.Equal(1, _weatherUses);
    }

    [Fact]
    public void A_dedicated_server_has_no_local_weather()
    {
        Serve(6);
        (_rc, _gameClient, _detail) = (3, 0, "not a game client");
        StartRows(typeof(Time).Assembly);
        Assert.Equal(CapabilityReason.WrongSide, Capabilities.Get("time.client_weather").Reason);
    }

    [Fact]
    public void A_table_before_v6_has_no_local_weather()
    {
        Serve(4);
        Assert.False(ClientWeather.Available);
        Assert.Equal("kiln.time cannot read the client's weather (an older Kiln)", ClientWeather.WhyNot());
        StartRows(typeof(Time).Assembly);
        Assert.Equal(CapabilityReason.ServiceOlder, Capabilities.Get("time.client_weather").Reason);
        AssertUnavailable("time.client_weather", () => _ = ClientWeather.State);
    }

    private void Serve(int version)
    {
        var size = sizeof(ServiceHeader) + (version >= 6 ? 21 : version >= 4 ? 14 : 13) * sizeof(nint);
        var t = (byte*)NativeMemory.AllocZeroed((nuint)size);  // left allocated, as Alloc's blocks
        *(ServiceHeader*)t = new ServiceHeader { Size = (uint)size, Version = (uint)version };
        *(delegate* unmanaged[Cdecl]<void*, int>*)(t + sizeof(ServiceHeader)) = &FakeGet;
        if (version >= 4) *(delegate* unmanaged[Cdecl]<byte*, int>*)(t + sizeof(ServiceHeader) + 13 * sizeof(nint)) = &FakeClientGet;
        if (version >= 6) *(delegate* unmanaged[Cdecl]<byte*, int>*)(t + sizeof(ServiceHeader) + 20 * sizeof(nint)) = &FakeClientWeather;
        foreach (var owner in (Type[])[typeof(Time), typeof(ClientTime), typeof(ClientWeather)])
            Swap(owner, "_table", Pointer.Box(null, owner.GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!.FieldType));
        Backend.Tables["kiln.time"] = (nint)t;
    }

    [Fact]
    public void A_joined_client_reads_the_clock_its_hud_shows()
    {
        Serve(4);
        (_rc, _gameClient) = (0, 1);
        Assert.True(ClientTime.Available);
        Assert.True(ClientTime.TryGetState(out var c));
        Assert.Equal(new ClientDayTime(19.5, false, 6, 18, TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(12), 1, 7, 42), c);
        Assert.Equal("19:30", c.Clock);
        Assert.Equal(c, ClientTime.State);
        Assert.Null(ClientTime.WhyNot());
        StartRows(typeof(Time).Assembly);
        Assert.True(Capabilities.Is("time.client"), Capabilities.Why("time.client"));
        Assert.False(Time.TryGetState(out _));  // the server's clock is not this one: no server world here
    }

    [Fact]
    public void A_client_in_its_menu_waits_with_the_reason()
    {
        Serve(4);
        (_rc, _gameClient, _detail) = (3, 1, "no client world (the main menu, or loading)");
        Assert.False(ClientTime.Available);  // a guard of time.client must not admit State in the menu
        Assert.False(ClientTime.TryGetState(out _));
        Assert.Equal(_detail, ClientTime.WhyNot());
        StartRows(typeof(Time).Assembly);
        Assert.Equal(CapabilityState.Pending, Capabilities.Get("time.client").State);
        Assert.Equal(_detail, Capabilities.Get("time.client").ReasonText);
        var e = Assert.Throws<KilnUnavailableException>(() => _ = ClientTime.State);
        Assert.Equal("time.client", e.Capability);
        Assert.Contains("main menu", e.Message);
        _rc = 0;  // a client world's clock has a day phase now
        TimeCaps.Rows.Refresh();
        Assert.True(ClientTime.Available);
        Assert.True(Capabilities.Is("time.client"), Capabilities.Why("time.client"));
        (_rc, _detail) = (3, "the client world stopped");
        Assert.False(ClientTime.Available);
        Assert.False(ClientTime.TryGetState(out _));
        TimeCaps.Rows.Refresh();
        Assert.Equal(CapabilityState.Pending, Capabilities.Get("time.client").State);
        Assert.Contains("stopped", ClientTime.WhyNot());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_short_v4_table_or_missing_slot_is_an_older_service(bool shortTable)
    {
        Serve(shortTable ? 3 : 4);
        var t = (byte*)Backend.Tables["kiln.time"];
        ((ServiceHeader*)t)->Version = 4;
        if (!shortTable) *(nint*)(t + sizeof(ServiceHeader) + 13 * sizeof(nint)) = 0;
        Assert.False(ClientTime.Available);
        Assert.False(ClientTime.TryGetState(out _));
        Assert.Equal("kiln.time has no client clock (an older Kiln)", ClientTime.WhyNot());
        StartRows(typeof(Time).Assembly);
        Assert.Equal(CapabilityReason.ServiceOlder, Capabilities.Get("time.client").Reason);
        AssertUnavailable("time.client", () => _ = ClientTime.State);
    }

    [Fact]
    public void Missing_lifecycle_is_unavailable_not_pending_even_with_a_v4_table()
    {
        Serve(4);
        (_rc, _gameClient, _detail) = (3, 1, "world.lifecycle unavailable: cannot follow the client world's lifetime");
        ServiceCaps.Report("world.lifecycle", CapabilityState.Unavailable, CapabilityReason.SymbolMissing, "WorldDestroy missing");
        StartRows(typeof(Time).Assembly);
        Assert.False(ClientTime.Available);
        Assert.False(ClientTime.TryGetState(out _));
        var row = Capabilities.Get("time.client");
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.SymbolMissing), (row.State, row.Reason));
        Assert.Contains("needs world.lifecycle", row.ReasonText);
        Assert.Equal(_detail, ClientTime.WhyNot());
    }

    [Fact]
    public void A_dedicated_server_has_none_for_good()
    {
        Serve(4);
        (_rc, _gameClient, _detail) = (3, 0, "not a game client: a dedicated server has no client world (read Time.State there)");
        Assert.False(ClientTime.Available);
        Assert.Equal(_detail, ClientTime.WhyNot());
        StartRows(typeof(Time).Assembly);
        var row = Capabilities.Get("time.client");
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.WrongSide), (row.State, row.Reason));
    }

    [Fact]
    public void An_older_kiln_time_says_so()
    {
        Serve(3);
        Assert.False(ClientTime.Available);
        Assert.False(ClientTime.TryGetState(out _));
        Assert.Equal("kiln.time has no client clock (an older Kiln)", ClientTime.WhyNot());
        StartRows(typeof(Time).Assembly);
        var row = Capabilities.Get("time.client");
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.ServiceOlder), (row.State, row.Reason));
    }
}
