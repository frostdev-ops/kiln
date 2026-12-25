// SPDX-License-Identifier: MIT
// Time.CloudDrift, Time.WeatherAt and Time.KilnWindAt by the contract, on a fake kiln.wind table. The wind's rule, the
// drift and the reads of the game are native (native/services/time/wind_test.cpp).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>With no kiln.wind.</summary>
public sealed class WindContractTests : ContractTest
{
    private static readonly WorldPosition Here = new(100, 20, -50);

    [Fact]
    public void Without_the_service_the_members_name_the_capability_and_a_bad_position_is_told_first()
    {
        StartRows(typeof(Time).Assembly);
        Assert.False(Time.WindAvailable);
        AssertOffOffline("time.wind", "needs kiln.wind");
        AssertUnavailable("time.wind", () => _ = Time.CloudDrift);
        AssertUnavailable("time.wind", () => Time.WeatherAt(Here));
        AssertUnavailable("time.wind", () => Time.KilnWindAt(Here));
        foreach (var bad in (WorldPosition[])[new(double.NaN, 0, 0), new(0, double.PositiveInfinity, 0), new(0, 0, 2e6)])
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => Time.WeatherAt(bad));
            Assert.Throws<ArgumentOutOfRangeException>(() => Time.KilnWindAt(bad));
        }
    }

    [Fact]
    public void Members_carry_their_thread_and_capability()
    {
        AssertHas<AnyThreadAttribute>(Property(typeof(Time), "CloudDrift"));
        AssertRequires(Property(typeof(Time), "CloudDrift"), "time.wind");
        AssertHas<AnyThreadAttribute>(Property(typeof(Time), "WindAvailable"));
        foreach (var name in (string[])["WeatherAt", "KilnWindAt"])
        {
            var m = Method(typeof(Time), name, typeof(WorldPosition));
            AssertHas<TickThreadOnlyAttribute>(m);
            AssertRequires(m, "time.wind");
        }
    }
}

/// <summary>On a fake kiln.wind table (its struct is private: laid out by hand, the header and three functions).</summary>
public sealed unsafe class WindTableTests : FakeTableTest
{
    private static int _rc;
    private static uint _hasDirection;
    private static (double X, double Y, double Z) _asked;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeDrift(Time.NativeDrift* d)
    {
        if (_rc != 0) return _rc;
        if (d->Size != 24) return 1;
        (d->Heading, d->Speed, d->DirX, d->DirZ) = (90, 25, 1, 0);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeWeatherAt(double x, double y, double z, Time.NativeWeatherAt* w)
    {
        _asked = (x, y, z);
        if (_rc != 0) return _rc;
        if (w->Size != 20) return 1;
        (w->Clear, w->Rain, w->Snow, w->Blizzard) = (0.25f, 0.5f, 0.25f, 0);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeWindAt(double x, double y, double z, Time.NativeWindAt* w)
    {
        _asked = (x, y, z);
        if (_rc != 0) return _rc;
        if (w->Size != 28) return 1;
        (w->Force, w->Strength, w->HasDirection, w->Heading, w->DirX, w->DirZ) =
            (2, 0.6f, _hasDirection, _hasDirection * 90, _hasDirection, 0);
        return 0;
    }

    public WindTableTests()
    {
        (_rc, _hasDirection, _asked) = (0, 1, default);
        var size = sizeof(ServiceHeader) + 3 * sizeof(nint);
        var t = (byte*)NativeMemory.AllocZeroed((nuint)size);
        *(ServiceHeader*)t = new ServiceHeader { Size = (uint)size, Version = 1 };
        *(delegate* unmanaged[Cdecl]<Time.NativeDrift*, int>*)(t + sizeof(ServiceHeader)) = &FakeDrift;
        *(delegate* unmanaged[Cdecl]<double, double, double, Time.NativeWeatherAt*, int>*)(t + sizeof(ServiceHeader) + sizeof(nint)) = &FakeWeatherAt;
        *(delegate* unmanaged[Cdecl]<double, double, double, Time.NativeWindAt*, int>*)(t + sizeof(ServiceHeader) + 2 * sizeof(nint)) = &FakeWindAt;
        var f = typeof(Time).GetField("_wind", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        Swap(typeof(Time), "_wind", System.Reflection.Pointer.Box(null, f.FieldType));
        Backend.Tables["kiln.wind"] = (nint)t;
    }

    [Fact]
    public void The_three_reads_say_what_the_table_answers()
    {
        Assert.True(Time.WindAvailable);
        Assert.Equal(new CloudDrift(new Vector3(1, 0, 0), 25, 90), Time.CloudDrift);
        var weather = Time.WeatherAt(new WorldPosition(1, 2, 3));
        Assert.Equal((1, 2, 3), _asked);
        Assert.Equal(new PlaceWeather(0.25f, 0.5f, 0.25f, 0), weather);
        Assert.Equal((PlaceWeatherKind.Rain, "Rain"), (weather!.Value.Kind, weather.Value.DisplayName));
        var wind = Time.KilnWindAt(new WorldPosition(4, 5, 6))!.Value;
        Assert.Equal((4, 5, 6), _asked);
        Assert.Equal(new KilnWind(0.6f, KilnWindForce.Strong, new Vector3(1, 0, 0), 90), wind);
        Assert.Equal("Strong", wind.DisplayName);
    }

    [Fact]
    public void No_drift_is_no_direction()
    {
        _hasDirection = 0;
        var wind = Time.KilnWindAt(new WorldPosition(0, 0, 0))!.Value;
        Assert.Null(wind.Direction);
        Assert.Null(wind.Heading);
    }

    [Theory]
    [InlineData(2)]  // no cloud layer
    [InlineData(3)]  // no server world, or its weather has not run
    public void Nothing_to_tell_is_null(int rc)
    {
        _rc = rc;
        Assert.Null(Time.CloudDrift);
        Assert.Null(Time.WeatherAt(new WorldPosition(0, 0, 0)));
        Assert.Null(Time.KilnWindAt(new WorldPosition(0, 0, 0)));
    }

    [Fact]
    public void Off_the_tick_thread_the_places_throw_and_the_drift_reads()
    {
        Backend.TickThread = false;
        Assert.NotNull(Time.CloudDrift);
        Assert.Throws<InvalidOperationException>(() => Time.WeatherAt(new WorldPosition(0, 0, 0)));
        Assert.Throws<InvalidOperationException>(() => Time.KilnWindAt(new WorldPosition(0, 0, 0)));
    }

    [Fact]
    public void A_native_fault_is_not_passed_off_as_nothing()
    {
        _rc = 7;  // KILN_ERR_INTERNAL
        Assert.Throws<InvalidOperationException>(() => Time.WeatherAt(new WorldPosition(0, 0, 0)));
    }

    [Fact]
    public void The_kind_is_the_weather_that_weighs_most_and_the_milder_of_two_equal_ones()
    {
        Assert.Equal((PlaceWeatherKind.Clear, "Clear"), Told(new(1, 0, 0, 0)));
        Assert.Equal((PlaceWeatherKind.Rain, "Rain"), Told(new(0.4f, 0.6f, 0, 0)));
        Assert.Equal((PlaceWeatherKind.Snow, "Snow"), Told(new(0.1f, 0.3f, 0.6f, 0)));
        Assert.Equal((PlaceWeatherKind.Blizzard, "Blizzard"), Told(new(0.2f, 0, 0.3f, 0.5f)));
        Assert.Equal((PlaceWeatherKind.Clear, "Clear"), Told(new(0.5f, 0.5f, 0, 0)));
        Assert.Equal((PlaceWeatherKind.Rain, "Rain"), Told(new(0, 0.5f, 0.5f, 0)));

        static (PlaceWeatherKind, string) Told(PlaceWeather w) => (w.Kind, w.DisplayName);
    }
}
