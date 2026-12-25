// SPDX-License-Identifier: MIT
// kiln.wind (native/core/abi/services/kiln_wind.h): the server weather's cloud drift, the weather at a place and Kiln's own
// wind number. Capability time.wind. docs/kiln/services/time.md "How windy is it"; docs/re/wind.md.
using System.Numerics;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>Kiln's word for its own wind number (<see cref="KilnWind.Force"/>). The game has no wind: see
/// <see cref="Time.KilnWindAt"/>. Since 0.2.0-dev.33.34.</summary>
public enum KilnWindForce
{
    /// <summary>Strength below 0.25.</summary>
    Calm = 0,
    /// <summary>Strength from 0.25 to below 0.55.</summary>
    Breezy = 1,
    /// <summary>Strength from 0.55 to below 0.75.</summary>
    Strong = 2,
    /// <summary>Strength from 0.75.</summary>
    Storm = 3,
}

/// <summary>One of the game's four weathers (its <c>WeatherState</c>). Since 0.2.0-dev.33.34.</summary>
public enum PlaceWeatherKind
{
    /// <summary>Nothing falls.</summary>
    Clear = 0,
    /// <summary>Rain.</summary>
    Rain = 1,
    /// <summary>Snow: the rain above the snow line.</summary>
    Snow = 2,
    /// <summary>A blizzard. The game never rolls one by itself on 27410843.</summary>
    Blizzard = 3,
}

/// <summary>Where the cloud layer over the whole world drifts and how fast: the game's own numbers
/// (<see cref="Time.CloudDrift"/>). It is not a wind the game has. Since 0.2.0-dev.33.34.</summary>
/// <param name="Direction">Unit vector of where the clouds go TO: x east, y 0, z north.</param>
/// <param name="Speed">Metres per second of the weather's clock (the day/night clock); 10 to 35 in the game's data.</param>
/// <param name="Heading">The same direction as a compass heading in degrees: 0 north (+z), 90 east (+x), below 360.</param>
public readonly record struct CloudDrift(Vector3 Direction, float Speed, float Heading);

/// <summary>The game's weather at one place (<see cref="Time.WeatherAt"/>): the four weights its own fires and wet players
/// ask for, 0..1 each, adding up to 1. A roof or a cave is not in them. Since 0.2.0-dev.33.34.</summary>
/// <param name="Clear">What is left without rain, snow or blizzard. Clouds and fog are not part of the game's sample: an
/// overcast sky without rain is clear here.</param>
/// <param name="Rain">How much rain.</param>
/// <param name="Snow">How much snow.</param>
/// <param name="Blizzard">How much blizzard.</param>
public readonly record struct PlaceWeather(float Clear, float Rain, float Snow, float Blizzard)
{
    /// <summary>The weather with the largest weight there (of two equal ones the first in the order clear, rain, snow,
    /// blizzard). Light rain under a mostly clear weight is <see cref="PlaceWeatherKind.Clear"/>: ask <see cref="Rain"/>
    /// for "does it rain at all".</summary>
    public PlaceWeatherKind Kind =>
        Blizzard > Snow && Blizzard > Rain && Blizzard > Clear ? PlaceWeatherKind.Blizzard
        : Snow > Rain && Snow > Clear ? PlaceWeatherKind.Snow
        : Rain > Clear ? PlaceWeatherKind.Rain
        : PlaceWeatherKind.Clear;

    /// <summary>The name of <see cref="Kind"/>, in English: "Clear", "Rain", "Snow" or "Blizzard".</summary>
    public string DisplayName => Kind switch
    {
        PlaceWeatherKind.Blizzard => "Blizzard",
        PlaceWeatherKind.Snow => "Snow",
        PlaceWeatherKind.Rain => "Rain",
        _ => "Clear",
    };
}

/// <summary>Kiln's own "how windy is it" at one place (<see cref="Time.KilnWindAt"/>). The game has no wind, and its trees
/// and grass do not follow this number. Since 0.2.0-dev.33.34.</summary>
/// <param name="Strength">0..1 by the rule under <see cref="Time.KilnWindAt"/>.</param>
/// <param name="Force">The word for <paramref name="Strength"/>.</param>
/// <param name="Direction">Unit vector of where the wind blows TO: x east, y 0, z north. It is the cloud drift's; null when
/// there is no drift.</param>
/// <param name="Heading">The same direction as a compass heading in degrees: 0 north (+z), 90 east (+x), below 360. A wind
/// "from the west" has 90 here. Null when there is no drift.</param>
public readonly record struct KilnWind(float Strength, KilnWindForce Force, Vector3? Direction, float? Heading)
{
    /// <summary>The word for <see cref="Force"/>, in English: "Calm", "Breezy", "Strong" or "Storm".</summary>
    public string DisplayName => Force switch
    {
        KilnWindForce.Storm => "Storm",
        KilnWindForce.Strong => "Strong",
        KilnWindForce.Breezy => "Breezy",
        _ => "Calm",
    };
}

public static unsafe partial class Time
{
    /// <summary>The capability row of <see cref="CloudDrift"/>, <see cref="WeatherAt"/> and <see cref="KilnWindAt"/>.
    /// Since 0.2.0-dev.33.34.</summary>
    internal const string WindCapability = "time.wind";

    private const int NotFound = 2;

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeDrift
    {
        public uint Size, Reserved;
        public float Heading, Speed, DirX, DirZ;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeWeatherAt
    {
        public uint Size;
        public float Clear, Rain, Snow, Blizzard;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeWindAt
    {
        public uint Size, Force;
        public float Strength;
        public uint HasDirection;
        public float Heading, DirX, DirZ;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindTable
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<NativeDrift*, int> Drift;
        public delegate* unmanaged[Cdecl]<double, double, double, NativeWeatherAt*, int> WeatherAt;
        public delegate* unmanaged[Cdecl]<double, double, double, NativeWindAt*, int> WindAt;
    }

    private static WindTable* _wind;
    private static WindTable* W => _wind != null ? _wind : (_wind = Services.Get<WindTable>("kiln.wind", 1));

    /// <summary>True when this game build can answer <see cref="CloudDrift"/>, <see cref="WeatherAt"/> and
    /// <see cref="KilnWindAt"/> (capability <c>time.wind</c>). They still answer null while there is no server world. Since
    /// 0.2.0-dev.33.34.</summary>
    [AnyThread, CapabilityGuard(WindCapability)]
    public static bool WindAvailable
    {
        get
        {
            TimeCaps.Rows.Ensure();
            return W != null;
        }
    }

    /// <summary>The drift of the cloud layer over the whole world: the game's own numbers, a new heading and speed with each
    /// cloud weather it rolls, turned over its own fade. As of the server's last weather update. Null when there is nothing
    /// to tell: no server world (a player who joined another server), its weather has not run yet, or no cloud layer
    /// runs. It is not a wind: the game has none, and every player's picture shows one fixed breeze. Capability
    /// <c>time.wind</c>. Any thread. Since 0.2.0-dev.33.34; not yet seen in a real game.</summary>
    /// <exception cref="KilnUnavailableException">This game build cannot answer it (<c>time.wind</c>).</exception>
    [AnyThread]
    [RequiresCapability(WindCapability)]
    public static CloudDrift? CloudDrift
    {
        get
        {
            var t = Wind("Time.CloudDrift");
            var d = new NativeDrift { Size = (uint)sizeof(NativeDrift) };
            return Answered(t->Drift(&d), "Time.CloudDrift") ? DriftOf(in d) : null;
        }
    }

    /// <summary>The game's own weather at a world position: clear, rain, snow and blizzard weights, as its fires and wet
    /// players sample them. A roof or a cave changes nothing here. Null while there is no server world or its weather has
    /// not run yet. Capability <c>time.wind</c>. Tick thread. Since 0.2.0-dev.33.34; not yet seen in a real game.</summary>
    /// <param name="position">Metres; y is up.</param>
    /// <exception cref="ArgumentOutOfRangeException">A position that is not finite, or farther than 1,000,000 m from the
    /// origin.</exception>
    /// <exception cref="KilnUnavailableException">This game build cannot answer it (<c>time.wind</c>).</exception>
    [TickThreadOnly]
    [RequiresCapability(WindCapability)]
    public static PlaceWeather? WeatherAt(WorldPosition position)
    {
        CheckPosition(position);
        var t = Wind("Time.WeatherAt");
        Services.RequireTickThread("Time.WeatherAt");
        var w = new NativeWeatherAt { Size = (uint)sizeof(NativeWeatherAt) };
        return Answered(t->WeatherAt(position.X, position.Y, position.Z, &w), "Time.WeatherAt") ? WeatherOf(in w) : null;
    }

    /// <summary>
    /// Kiln's OWN "how windy is it here". The game has no wind: this is a number Kiln works out from the cloud drift and the
    /// weather at the place, the same for every player there, and the game's trees and grass do not follow it.
    /// <code>
    /// d        = clamp01((drift - 10) / 25), and 0 when there is no drift
    /// strength = clamp01(0.10 + 0.40 * d + 0.30 * (rain + snow) + 0.65 * blizzard)
    /// force    = Calm below 0.25, Breezy below 0.55, Strong below 0.75, Storm from 0.75
    /// </code>
    /// <c>drift</c> is <see cref="CloudDrift"/>'s speed; <c>rain</c>, <c>snow</c> and <c>blizzard</c> are
    /// <see cref="WeatherAt"/>'s weights there. The direction is the drift's: where the wind blows TO, and null without a
    /// drift. A roof or a cave is not in it: ask the player's <c>Sheltered</c> state. Null while there is no server world or
    /// its weather has not run yet.
    /// Capability <c>time.wind</c>. Tick thread. Since 0.2.0-dev.33.34; not yet seen in a real game.
    /// </summary>
    /// <param name="position">Metres; y is up.</param>
    /// <exception cref="ArgumentOutOfRangeException">A position that is not finite, or farther than 1,000,000 m from the
    /// origin.</exception>
    /// <exception cref="KilnUnavailableException">This game build cannot answer it (<c>time.wind</c>).</exception>
    [TickThreadOnly]
    [RequiresCapability(WindCapability)]
    public static KilnWind? KilnWindAt(WorldPosition position)
    {
        CheckPosition(position);
        var t = Wind("Time.KilnWindAt");
        Services.RequireTickThread("Time.KilnWindAt");
        var w = new NativeWindAt { Size = (uint)sizeof(NativeWindAt) };
        return Answered(t->WindAt(position.X, position.Y, position.Z, &w), "Time.KilnWindAt") ? WindOf(in w) : null;
    }

    private static WindTable* Wind(string api)
    {
        var t = W;
        if (t == null) throw TimeCaps.Off(WindCapability, $"{api}: kiln.wind is unavailable on this game build (see kiln.log)");
        return t;
    }

    private static void CheckPosition(WorldPosition p)
    {
        static bool Ok(double v) => double.IsFinite(v) && Math.Abs(v) <= 1_000_000;
        if (!Ok(p.X) || !Ok(p.Y) || !Ok(p.Z))
            throw new ArgumentOutOfRangeException("position", p, "finite, at most 1,000,000 m from the origin");
    }

    // true: the call answered. false: nothing to tell now (no server world, no weather update yet, no cloud layer).
    internal static bool Answered(int rc, string api)
    {
        if (rc is NotFound or Unavailable) return false;
        Check(rc, api);
        return true;
    }

    internal static CloudDrift DriftOf(in NativeDrift d) => new(new Vector3(d.DirX, 0, d.DirZ), d.Speed, d.Heading);

    internal static PlaceWeather WeatherOf(in NativeWeatherAt w) => new(w.Clear, w.Rain, w.Snow, w.Blizzard);

    internal static KilnWind WindOf(in NativeWindAt w) => w.HasDirection != 0
        ? new KilnWind(w.Strength, (KilnWindForce)w.Force, new Vector3(w.DirX, 0, w.DirZ), w.Heading)
        : new KilnWind(w.Strength, (KilnWindForce)w.Force, null, null);
}
