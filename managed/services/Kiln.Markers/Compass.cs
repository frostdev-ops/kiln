// SPDX-License-Identifier: MIT
// Kiln's drawn compass strip controls (since 1.0, kiln#427): strip-wide scale and marker count/distance limit across all
// mods' compass markers. Applies to Kiln's own drawn compass strip only, never the game's own compass.
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>A strip-wide limit for Kiln's drawn compass strip across all mods' compass markers (never the game's own
/// compass). Markers whose <see cref="MarkerSpec.Priority"/> is at least <see cref="KeepPriorityAtLeast"/> stay shown
/// even when over the limit; all other compass markers are filtered by <see cref="MaxDistance"/> and then kept by
/// <see cref="MarkerSpec.Priority"/> first, then distance, up to <see cref="MaxCount"/>. Since 1.0.</summary>
/// <param name="MaxCount">Maximum number of compass markers to show on the strip (0 hides all non-exempt markers), or
/// null for no count limit (Kiln's 64-marker surface budget still applies).</param>
/// <param name="MaxDistance">Maximum distance from the camera in metres for non-exempt compass markers, or null for no
/// strip-wide distance limit (each marker's own <see cref="MarkerSpec.MaxDistance"/> still applies).</param>
/// <param name="KeepPriorityAtLeast">Markers with <see cref="MarkerSpec.Priority"/> greater than or equal to this value
/// stay shown even when over <paramref name="MaxCount"/> or <paramref name="MaxDistance"/>. Defaults to 1 so markers
/// explicitly marked important stay visible while normal (priority 0) markers are limited; pass null to let the limit
/// apply to every marker regardless of priority.</param>
public sealed record CompassStripLimit(int? MaxCount = null, float? MaxDistance = null, int? KeepPriorityAtLeast = 1);

public static unsafe partial class Markers
{
    /// <summary>Size and visibility limit for Kiln's own drawn compass strip (never the game's own compass). Session
    /// only: nothing is saved; every hold ends with its handle, its mod's unload, or the game session. Since 1.0.</summary>
    /// <remarks>
    /// <para>Kiln draws its compass strip on top of its DPI/Size UI scale (<c>Kiln menu &gt; Size</c>);
    /// <see cref="SetScale"/> multiplies on top of that base without changing the look for players who never set a
    /// scale. Individual markers can further scale their own glyph and text with <see cref="MarkerSpec.Scale"/>.</para>
    /// <para>When several mods set a scale or a limit, the newest call wins; when that hold ends, the previous mod's
    /// hold returns, and with none left Kiln returns to defaults (scale 1, no limit). Read <see cref="ScaleHolder"/> and
    /// <see cref="LimitHolder"/> to see whose hold is active.</para>
    /// </remarks>
    [ClientOnly]
    public static class Compass
    {
        /// <summary>Kiln's compass strip controls work here (capability <c>markers.compass</c> on a 1.0 or later
        /// <c>kiln.markers</c>). Any thread.</summary>
        [AnyThread, CapabilityGuard("markers.compass")]
        public static bool Available => CompassControlCalls.Can(out _);

        /// <summary>Why the compass strip controls cannot be used here, or "" when <see cref="Available"/> is true. Any
        /// thread.</summary>
        [AnyThread]
        public static string UnavailableReason => CompassControlCalls.Can(out var why) ? "" : why;

        /// <summary>The compass strip scale multiplier in force (1 = default size, also when <see cref="Available"/> is
        /// false). Any thread.</summary>
        [AnyThread]
        public static double Scale
        {
            get
            {
                if (!CompassControlCalls.Can(out _)) return 1;
                var t = MarkersNative.Compass;
                double scale = 1;
                return t != null && t->GetCompassScale(&scale, null) == MarkersNative.Ok ? scale : 1;
            }
        }

        /// <summary>Whose scale hold <see cref="Scale"/> is: the holding mod's id (<c>"kiln"</c> when no C# mod is behind
        /// it), or null when no hold is active (default scale 1) or <see cref="Available"/> is false. Any thread.</summary>
        [AnyThread]
        public static string? ScaleHolder
        {
            get
            {
                if (!CompassControlCalls.Can(out _)) return null;
                var t = MarkersNative.Compass;
                double scale = 1;
                ulong owner = 0;
                if (t == null || t->GetCompassScale(&scale, &owner) != MarkersNative.Ok || owner == 0) return null;
                return ModContext.ModOfOwner(owner)?.Id ?? "kiln";
            }
        }

        /// <summary>Sets this mod's scale multiplier for Kiln's drawn compass strip (never the game's own compass),
        /// replacing any scale hold this mod already held, until the returned handle is disposed or the mod unloads.
        /// Takes effect live on the next rendered frame. Any thread.</summary>
        /// <param name="scale">A scale multiplier (e.g. 0.75 smaller, 1.5 larger). Values of 0, negative or NaN log a
        /// warning and fall back to 1; values below 0.1 or above 8 (including infinity) log a warning and clamp into
        /// [0.1, 8].</param>
        /// <returns>Dispose to release this mod's scale hold (if it is still this mod's newest).</returns>
        /// <exception cref="KilnUnavailableException"><c>markers.compass</c> is off here or <c>kiln.markers</c> is older
        /// than 1.0.</exception>
        /// <seealso cref="Scale"/>
        /// <seealso cref="ScaleHolder"/>
        [AnyThread, RequiresCapability("markers.compass")]
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the mod whose hold this is
        public static IDisposable SetScale(double scale)
        {
            var late = !ModContext.TryCallerOrRetired("Markers.Compass.SetScale", Assembly.GetCallingAssembly(), out var mod);
            return CompassControlCalls.SetScale(scale, mod, late);
        }

        /// <summary>The active strip-wide compass marker limit, or null when no limit hold is active or
        /// <see cref="Available"/> is false. Any thread.</summary>
        [AnyThread]
        public static CompassStripLimit? Limit
        {
            get
            {
                if (!CompassControlCalls.Can(out _)) return null;
                var t = MarkersNative.Compass;
                if (t == null) return null;
                var lim = new MarkersNative.CompassLimit { Size = (uint)sizeof(MarkersNative.CompassLimit) };
                ulong owner = 0;
                uint hidden = 0;
                if (t->GetCompassLimit(&lim, &owner, &hidden) != MarkersNative.Ok || owner == 0) return null;
                return new CompassStripLimit(
                    (lim.Flags & MarkersNative.CompassMaxCount) != 0 ? (int)lim.MaxCount : null,
                    (lim.Flags & MarkersNative.CompassMaxDistance) != 0 ? lim.MaxDistance : null,
                    (lim.Flags & MarkersNative.CompassKeepPriority) != 0 ? lim.KeepPriorityAtLeast : null);
            }
        }

        /// <summary>Whose limit hold <see cref="Limit"/> is: the holding mod's id (<c>"kiln"</c> when no C# mod is behind
        /// it), or null when no limit is active or <see cref="Available"/> is false. Any thread.</summary>
        [AnyThread]
        public static string? LimitHolder
        {
            get
            {
                if (!CompassControlCalls.Can(out _)) return null;
                var t = MarkersNative.Compass;
                if (t == null) return null;
                ulong owner = 0;
                if (t->GetCompassLimit(null, &owner, null) != MarkersNative.Ok || owner == 0) return null;
                return ModContext.ModOfOwner(owner)?.Id ?? "kiln";
            }
        }

        /// <summary>How many otherwise-eligible compass markers across all mods are currently hidden by the active
        /// <see cref="Limit"/> (updated on every client step). 0 when no limit is active or <see cref="Available"/> is
        /// false. Any thread.</summary>
        [AnyThread]
        public static int HiddenCount
        {
            get
            {
                if (!CompassControlCalls.Can(out _)) return 0;
                var t = MarkersNative.Compass;
                if (t == null) return 0;
                uint hidden = 0;
                return t->GetCompassLimit(null, null, &hidden) == MarkersNative.Ok ? (int)hidden : 0;
            }
        }

        /// <summary>Sets this mod's strip-wide limit across all mods' compass markers on Kiln's drawn compass strip
        /// (never the game's own compass), replacing any limit hold this mod already held, until the returned handle is
        /// disposed or the mod unloads. Takes effect at the next client step. Any thread.</summary>
        /// <param name="limit">The limit to apply.</param>
        /// <returns>Dispose to release this mod's limit hold (if it is still this mod's newest).</returns>
        /// <exception cref="ArgumentNullException"><paramref name="limit"/> is null.</exception>
        /// <exception cref="ArgumentException">A field is outside its valid range (<c>MaxCount &lt; 0</c>,
        /// <c>MaxDistance</c> not finite or &lt;= 0, or <c>KeepPriorityAtLeast</c> outside [-32768, 32767]).</exception>
        /// <exception cref="KilnUnavailableException"><c>markers.compass</c> is off here or <c>kiln.markers</c> is older
        /// than 1.0.</exception>
        /// <seealso cref="Limit"/>
        /// <seealso cref="LimitHolder"/>
        /// <seealso cref="HiddenCount"/>
        [AnyThread, RequiresCapability("markers.compass")]
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the mod whose hold this is
        public static IDisposable SetLimit(CompassStripLimit limit)
        {
            ArgumentNullException.ThrowIfNull(limit);
            if (limit.MaxCount is < 0)
                throw new ArgumentException("MaxCount must be 0 or greater", nameof(limit));
            if (limit.MaxDistance is { } dist && (!float.IsFinite(dist) || !(dist > 0)))
                throw new ArgumentException("MaxDistance must be a finite number above 0", nameof(limit));
            if (limit.KeepPriorityAtLeast is { } pri && (pri < -32768 || pri > 32767))
                throw new ArgumentException("KeepPriorityAtLeast must be in [-32768, 32767]", nameof(limit));
            var late = !ModContext.TryCallerOrRetired("Markers.Compass.SetLimit", Assembly.GetCallingAssembly(), out var mod);
            return CompassControlCalls.SetLimit(limit, mod, late);
        }
    }
}

internal static unsafe class CompassControlCalls
{
    private static readonly object Lock = new();
    private static readonly Dictionary<ulong, object> NewestScale = new();
    private static readonly Dictionary<ulong, object> NewestLimit = new();
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static ulong _owner;

    internal static bool Can(out string why)
    {
        MarkersCaps.Rows.Ensure();
        if (MarkersNative.T == null)
        {
            why = Capabilities.Why(MarkersCaps.Compass) is { Length: > 0 } w ? w : "kiln.markers is not loaded";
            return false;
        }
        if (MarkersNative.Compass == null)
        {
            why = "this kiln.markers is older than 1.0 (no compass strip controls)";
            return false;
        }
        if (Capabilities.Is(MarkersCaps.Compass))
        {
            why = "";
            return true;
        }
        MarkersCaps.Rows.Refresh();
        if (Capabilities.Is(MarkersCaps.Compass))
        {
            why = "";
            return true;
        }
        why = Capabilities.Why(MarkersCaps.Compass) is { Length: > 0 } reason ? reason : $"{MarkersCaps.Compass} is off";
        return false;
    }

    private static ulong Own()
    {
        if (_owner == 0) _owner = Backend.Current.OwnerCreate("kiln.markers.compass");
        return _owner;
    }

    private static void Retire(ModContext mod)
    {
        lock (Lock)
        {
            Watched.Remove(mod);
            if (mod.Owner != 0)
            {
                NewestScale.Remove(mod.Owner);
                NewestLimit.Remove(mod.Owner);
            }
        }
    }

    private sealed class Nothing : IDisposable
    {
        internal static readonly Nothing Handle = new();
        public void Dispose() { }
    }

    internal static IDisposable SetScale(double scale, ModContext? mod, bool late)
    {
        const string api = "Markers.Compass.SetScale";
        lock (Lock)
        {
            if (late) return Nothing.Handle;
            if (mod is { Alive: false } && !ModContext.RunsHere(mod))
            {
                ModContext.LateCall(api, mod);
                return Nothing.Handle;
            }
            if (!Can(out var why)) throw new KilnUnavailableException(MarkersCaps.Compass, why);
            if (mod is { Alive: false } || (mod is not null && !Watched.Contains(mod) && !mod.TryOnRetiring(() => Retire(mod))))
            {
                if (ModContext.RunsHere(mod)) throw new KilnUnavailableException(MarkersCaps.Compass, "the mod is unloading");
                ModContext.LateCall(api, mod);
                return Nothing.Handle;
            }
            if (mod is not null) Watched.Add(mod);
            var owner = mod is { Owner: not 0 } ? mod.Owner : Own();
            scale = MarkerScale.NormalizeDouble(scale, api, owner, mod?.Info.Id);
            var t = MarkersNative.Compass;
            var rc = t == null ? MarkersNative.Unavailable : t->SetCompassScale(owner, scale);
            CheckResult(rc, api, mod, nameof(scale));
            if (rc == MarkersNative.Revoked) return Nothing.Handle;
            var h = new ScaleHandle(owner);
            NewestScale[owner] = h;
            return h;
        }
    }

    internal static IDisposable SetLimit(CompassStripLimit limit, ModContext? mod, bool late)
    {
        const string api = "Markers.Compass.SetLimit";
        lock (Lock)
        {
            if (late) return Nothing.Handle;
            if (mod is { Alive: false } && !ModContext.RunsHere(mod))
            {
                ModContext.LateCall(api, mod);
                return Nothing.Handle;
            }
            if (!Can(out var why)) throw new KilnUnavailableException(MarkersCaps.Compass, why);
            if (mod is { Alive: false } || (mod is not null && !Watched.Contains(mod) && !mod.TryOnRetiring(() => Retire(mod))))
            {
                if (ModContext.RunsHere(mod)) throw new KilnUnavailableException(MarkersCaps.Compass, "the mod is unloading");
                ModContext.LateCall(api, mod);
                return Nothing.Handle;
            }
            if (mod is not null) Watched.Add(mod);
            var owner = mod is { Owner: not 0 } ? mod.Owner : Own();
            var native = new MarkersNative.CompassLimit
            {
                Size = (uint)sizeof(MarkersNative.CompassLimit),
                Flags = (limit.MaxCount.HasValue ? MarkersNative.CompassMaxCount : 0u)
                      | (limit.MaxDistance.HasValue ? MarkersNative.CompassMaxDistance : 0u)
                      | (limit.KeepPriorityAtLeast.HasValue ? MarkersNative.CompassKeepPriority : 0u),
                MaxCount = (uint)(limit.MaxCount ?? 0),
                MaxDistance = limit.MaxDistance ?? 0f,
                KeepPriorityAtLeast = limit.KeepPriorityAtLeast ?? 0,
            };
            var t = MarkersNative.Compass;
            var rc = t == null ? MarkersNative.Unavailable : t->SetCompassLimit(owner, &native);
            CheckResult(rc, api, mod, nameof(limit));
            if (rc == MarkersNative.Revoked) return Nothing.Handle;
            var h = new LimitHandle(owner);
            NewestLimit[owner] = h;
            return h;
        }
    }

    private static void CheckResult(int rc, string api, ModContext? mod, string param)
    {
        switch (rc)
        {
            case MarkersNative.Ok:
                return;
            case MarkersNative.InvalidArgument:
                throw new ArgumentException("kiln.markers refused the compass strip setting", param);
            case MarkersNative.Revoked:
                if (mod is { Gone: true } && ModContext.LateCall(api, mod)) return;
                throw new KilnUnavailableException(MarkersCaps.Compass, "the mod is unloading");
            default:
                throw new KilnUnavailableException(MarkersCaps.Compass, Can(out var w) ? $"kiln.markers answered {rc}" : w);
        }
    }

    private sealed class ScaleHandle(ulong owner) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            lock (Lock)
            {
                if (!NewestScale.TryGetValue(owner, out var h) || !ReferenceEquals(h, this)) return;
                NewestScale.Remove(owner);
                var t = MarkersNative.Compass;
                if (t == null) return;
                var rc = t->SetCompassScale(owner, 0);
                if (rc != MarkersNative.Ok && rc != MarkersNative.Revoked)
                    Backend.Current.Log(0, LogLevel.Warn, $"Markers.Compass: dropping compass strip scale answered {rc}");
            }
        }
    }

    private sealed class LimitHandle(ulong owner) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            lock (Lock)
            {
                if (!NewestLimit.TryGetValue(owner, out var h) || !ReferenceEquals(h, this)) return;
                NewestLimit.Remove(owner);
                var t = MarkersNative.Compass;
                if (t == null) return;
                var rc = t->SetCompassLimit(owner, null);
                if (rc != MarkersNative.Ok && rc != MarkersNative.Revoked)
                    Backend.Current.Log(0, LogLevel.Warn, $"Markers.Compass: dropping compass strip limit answered {rc}");
            }
        }
    }

    internal static void ResetForTests()
    {
        lock (Lock)
        {
            NewestScale.Clear();
            NewestLimit.Clear();
            Watched.Clear();
            _owner = 0;
        }
        MarkerScale.ResetForTests();
    }
}

/// <summary>Shared scale normalization for <see cref="Markers.Compass.SetScale"/> and <see cref="MarkerSpec.Scale"/>:
/// 0, negative, NaN or huge scales emit one warning per owner/source and normalize into [0.1, 8.0] (0, negative or NaN
/// fall back to 1.0) instead of crashing or throwing.</summary>
internal static class MarkerScale
{
    public const double Min = 0.1, Max = 8.0, Default = 1.0;
    public const float MinF = 0.1f, MaxF = 8.0f, DefaultF = 1.0f;

    private static readonly object Lock = new();
    private static readonly HashSet<(string Source, string Owner)> Warned = new();
    internal static Action<string>? WarnOverride;

    public static double NormalizeDouble(double scale, string source, ulong owner, string? modId)
    {
        double result;
        if (double.IsNaN(scale) || scale <= 0) result = Default;
        else if (scale > Max) result = Max;
        else if (scale < Min) result = Min;
        else return scale + 0.0;
        WarnOnce(source, owner, modId, scale, result);
        return result;
    }

    public static float NormalizeFloat(float scale, string source, ulong owner, string? modId)
    {
        float result;
        if (float.IsNaN(scale) || scale <= 0f) result = DefaultF;
        else if (scale > MaxF) result = MaxF;
        else if (scale < MinF) result = MinF;
        else return scale + 0.0f;
        WarnOnce(source, owner, modId, scale, result);
        return result;
    }

    public static MarkerSpec NormalizeSpec(MarkerSpec marker, string source, ulong owner, string? modId)
    {
        if (marker.Scale is { } s) marker = marker with { Scale = NormalizeFloat(s, source, owner, modId) };
        if (marker.MapScale is { } m) marker = marker with { MapScale = NormalizeMap(m, source, owner, modId) };
        return marker;
    }

    /// <summary><see cref="MarkerSpec.MapScale"/>: a value that is no size draws at the game's; any other is used as given,
    /// with a warning outside [0.1, 8].</summary>
    public static float NormalizeMap(float scale, string source, ulong owner, string? modId)
    {
        if (!float.IsFinite(scale) || scale <= 0f)
        {
            WarnMap(source + " (map scale)", owner, modId, scale, "is no size; using 1");
            return DefaultF;
        }
        if (scale > MaxF || scale < MinF) WarnMap(source + " (map scale, far from 1)", owner, modId, scale, "is untried; drawn as asked");
        return scale + 0.0f;
    }

    private static void WarnMap(string source, ulong owner, string? modId, float given, string what)
    {
        var who = string.IsNullOrEmpty(modId) ? "kiln" : modId;
        var msg = $"{source}: {given.ToString("G6", System.Globalization.CultureInfo.InvariantCulture)} for '{who}' {what}";
        Say(source, owner, who, msg);
    }

    private static void WarnOnce(string source, ulong owner, string? modId, double given, double applied)
    {
        var who = string.IsNullOrEmpty(modId) ? "kiln" : modId;
        var msg = $"{source}: scale {given.ToString("G6", System.Globalization.CultureInfo.InvariantCulture)} for '{who}' is outside [{Min}, {Max}]; using {applied.ToString("G6", System.Globalization.CultureInfo.InvariantCulture)}";
        Say(source, owner, who, msg);
    }

    private static void Say(string source, ulong owner, string who, string msg)
    {
        if (WarnOverride is { } hook) { hook(msg); return; }
        lock (Lock)
            if (!Warned.Add((source, who))) return;
        Backend.Current.Log(owner, LogLevel.Warn, msg + " (further scale warnings for this mod suppressed)");
    }

    internal static void ResetForTests()
    {
        lock (Lock) Warned.Clear();
        WarnOverride = null;
    }
}
