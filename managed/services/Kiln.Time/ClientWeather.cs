// SPDX-License-Identifier: MIT
// The weather at the local player, as the game's client has it (kiln.time v6, client_weather; since 1.0).
// docs/kiln/services/time.md "On a game client: the weather where you are"; docs/re/time.md "The weather at a place".
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>The four parts of the game's weather sample. Since 1.0.</summary>
public enum LocalWeatherKind
{
    /// <summary>None of the other three.</summary>
    Clear = 0,
    /// <summary>Rain.</summary>
    Rain = 1,
    /// <summary>Snow: rain where it is cold.</summary>
    Snow = 2,
    /// <summary>A blizzard where it is cold.</summary>
    Blizzard = 3,
}

/// <summary>What the game's client shows at the local player (<see cref="ClientWeather.State"/>): four shares of 0 to 1
/// that add up to 1. Since 1.0.</summary>
/// <param name="Clear">What is left when there is no rain, snow or blizzard. Clouds and fog are not part of the game's
/// sample: an overcast sky without rain is clear here.</param>
/// <param name="Rain">How much it rains here.</param>
/// <param name="Snow">How much it snows here.</param>
/// <param name="Blizzard">How strong a blizzard is here.</param>
/// <param name="Revision">Goes up when <see cref="Kind"/> changes, one of the four moves by 0.01 or more, or the read
/// starts or stops. Keep it and compare: no event is needed.</param>
public readonly record struct LocalWeather(float Clear, float Rain, float Snow, float Blizzard, uint Revision)
{
    /// <summary>The largest of the four (the earlier one in this order when two are equal). Light rain under a mostly
    /// clear share is <see cref="LocalWeatherKind.Clear"/>: ask <see cref="Rain"/> for "does it rain at all".</summary>
    public LocalWeatherKind Kind
    {
        get
        {
            var (kind, best) = (LocalWeatherKind.Clear, Clear);
            if (Rain > best) (kind, best) = (LocalWeatherKind.Rain, Rain);
            if (Snow > best) (kind, best) = (LocalWeatherKind.Snow, Snow);
            if (Blizzard > best) kind = LocalWeatherKind.Blizzard;
            return kind;
        }
    }

    /// <summary>The share of <see cref="Kind"/>, 0 to 1.</summary>
    public float Strength => Kind switch
    {
        LocalWeatherKind.Rain => Rain,
        LocalWeatherKind.Snow => Snow,
        LocalWeatherKind.Blizzard => Blizzard,
        _ => Clear,
    };

    /// <summary><see cref="Kind"/> in words, to show: "Clear", "Rain", "Snow" or "Blizzard"; never null.</summary>
    public string DisplayName => Kind switch
    {
        LocalWeatherKind.Rain => "Rain",
        LocalWeatherKind.Snow => "Snow",
        LocalWeatherKind.Blizzard => "Blizzard",
        _ => "Clear",
    };

    /// <summary>A one-line description.</summary>
    public override string ToString() => $"{Kind} {Strength:P0} (rain {Rain:P0}, snow {Snow:P0}, blizzard {Blizzard:P0})";
}

/// <summary>
/// The weather where the local player stands, on a game client: one that joined a server (a vanilla one too) or hosts its
/// own world (service <c>kiln.time</c>, capability <see cref="Capability"/>). Since 1.0.
/// </summary>
/// <remarks>
/// <para><b>What it is.</b> The game's own weather sample of the client's weather system at the player's position: the
/// server says which weather runs, the client works out what that means here (cold places turn rain into snow). Kiln takes
/// it a few times a second and only reads, and only while an installed mod uses this class. Choosing and holding weather is
/// the server's: <see cref="Time.Weather"/>.</para>
/// <para><b>When.</b> While a client world runs and the local player is in it: not in the main menu, not while loading,
/// never on a dedicated server. <see cref="TryGetState"/> and <see cref="WhyNot"/> never throw.</para>
/// <para><b>Threads.</b> Any thread: every read answers from the last sample.</para>
/// </remarks>
[ClientOnly]
public static unsafe class ClientWeather
{
    /// <summary>The capability row: the weather at the local player can be read here (pending without a player in a
    /// world and while no mod reads it; off on a dedicated server and with an older kiln.time). Since 1.0.</summary>
    public const string Capability = "time.client_weather";

    private const int Ok = 0, Unavailable = 3;
    private const uint Version = 6;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeState
    {
        public uint Size, Revision;
        public float Clear, Rain, Snow, Blizzard;
        public byte GameClient, LookOnly, R0, R1;
        public fixed byte Detail[96];
    }

    // kiln_time.h's KilnTimeApi up to v6's client_weather; the members before it are Time's and ClientTime's (never
    // called from here)
    [StructLayout(LayoutKind.Sequential)]
    private struct Table
    {
        public ServiceHeader Header;
        public nint Get, SetTimeOfDay, ResetWeather, SetTimeScale, TimeScaleHold, WeatherTable, WeatherLayers, WeatherSet,
            WeatherRoom, WeatherChangeSeq, WeatherChanges, SetTimeOfDayBy, SetTimeScaleBy, ClientGet, TimeScaleHolder,
            TimeScaleHeldBy, ReleaseTimeScales, WeatherHolder, WeatherChangeOwner, ResetWeatherBy;
        public delegate* unmanaged[Cdecl]<NativeState*, int> ClientWeather;
    }

    private static Table* _table;
    private static Table* T => _table != null ? _table : (_table = Services.Get<Table>(TimeCaps.Service, Version));

    private static bool Has => T != null && T->Header.Size >= (uint)sizeof(Table) && T->ClientWeather != null;

    /// <summary>The weather here is readable now (capability <c>time.client_weather</c>). Since 1.0.</summary>
    [AnyThread, CapabilityGuard(Capability)]
    public static bool Available => Read(out _) == Ok;

    /// <summary>The weather at the local player. Since 1.0.</summary>
    /// <exception cref="KilnUnavailableException">There is none to read here now (<see cref="Capability"/>; the message
    /// says why).</exception>
    [AnyThread]
    [RequiresCapability(Capability)]
    public static LocalWeather State
    {
        get
        {
            if (TryGetState(out var state)) return state;
            throw TimeCaps.Off(Capability, "ClientWeather.State: " + WhyNot());
        }
    }

    /// <summary>Like <see cref="State"/>, without throwing: false when there is none now (<see cref="WhyNot"/>). Since
    /// 1.0.</summary>
    [AnyThread]
    public static bool TryGetState(out LocalWeather state)
    {
        state = default;
        if (Read(out var s) != Ok) return false;
        state = new LocalWeather(s.Clear, s.Rain, s.Snow, s.Blizzard, s.Revision);
        return true;
    }

    /// <summary>Why there is no weather to read now; null when there is. Since 1.0.</summary>
    [AnyThread]
    public static string? WhyNot()
    {
        if (!Has)
            return Services.Get<ServiceHeader>(TimeCaps.Service, 1) == null
                ? "kiln.time is not loaded"
                : "kiln.time cannot read the client's weather (an older Kiln)";
        var rc = Read(out var s);
        if (rc == Ok) return null;
        var detail = Text(s);
        return detail.Length > 0 ? detail : $"kiln.time answered {rc}";
    }

    // the capability row (TimeCaps.Report: at Kiln.Time's start, then every 25 service steps)
    internal static void Report()
    {
        if (!Has)
        {
            var missing = Services.Get<ServiceHeader>(TimeCaps.Service, 1) == null;
            ServiceCaps.Static(Capability, false, missing ? CapabilityReason.ServiceMissing : CapabilityReason.ServiceOlder,
                missing ? "kiln.time is not loaded" : "kiln.time cannot read the client's weather (an older Kiln)",
                TimeCaps.Service);
            return;
        }
        var rc = Read(out var s, lookOnly: true);  // the row is no user: Kiln samples only for a mod that reads
        if (rc != Ok && s.GameClient == 0)
        {
            ServiceCaps.Report(Capability, CapabilityState.Unavailable, CapabilityReason.WrongSide,
                "a dedicated server has no local player: the server's weather is Time.Weather");
            return;
        }
        ServiceCaps.Session(Capability, rc == Ok, rc == Ok ? "" : Text(s) is { Length: > 0 } t ? t : "no weather read yet",
            TimeCaps.Service, "time.weather", "weather.sample", "world.lifecycle");
    }

    private static int Read(out NativeState s, bool lookOnly = false)
    {
        s = default;
        if (!Has) return Unavailable;
        s.Size = (uint)sizeof(NativeState);
        s.LookOnly = lookOnly ? (byte)1 : (byte)0;
        fixed (NativeState* p = &s) return T->ClientWeather(p);
    }

    private static string Text(NativeState s)
    {
        var n = 0;
        while (n < 96 && s.Detail[n] != 0) n++;
        return System.Text.Encoding.UTF8.GetString(s.Detail, n);
    }
}
