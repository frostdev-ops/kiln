// SPDX-License-Identifier: MIT
// Kiln.Markers' records and enums (chapter 04 §5). Session only: nothing here is saved.
namespace Kiln;

/// <summary>Where a marker is shown. A marker asks for one or more; it is shown on every surface it asks for or, when one
/// of them is off in this process, refused as a whole (nothing is drawn partly).</summary>
[Flags]
public enum MarkerSurface
{
    /// <summary>A native icon on the game's map (capability <c>markers.map</c>); needs an icon of the catalog.</summary>
    Map = 1,
    /// <summary>A glyph and its text on Kiln's drawn compass strip (capability <c>markers.compass</c>). Not the game's
    /// own compass.</summary>
    Compass = 2,
    /// <summary>A drawn label at the marker's position in the world (capability <c>markers.world</c>).</summary>
    World = 4,
}

/// <summary>What the native map shows for a marker's text.</summary>
public enum MarkerMapLabel
{
    /// <summary>The icon only (the default): the map's tooltip is the game's own for that icon type (the custom-pin types
    /// say "Custom marker"); the text is drawn on the compass and world surfaces.</summary>
    None = 0,
    /// <summary>The text is also the title of the game's own map tooltip, shown when the map's cursor is on the icon
    /// (capability <c>markers.map_text</c>: <c>markers.map</c> on, on a game build whose tooltip Kiln has checked). The
    /// game shows it as a name a player typed: its text filter may apply, and markup shows as typed. Two icon types name
    /// themselves: on <c>tower_locked</c> (Ancient Spire) the text is the line under the type's name, and on
    /// <c>playerwatersource</c> (Water Source) the tooltip keeps the type's name.</summary>
    NativeTooltip = 1,
}

/// <summary>Named game text appearances for a marker's world label. Since 0.2.0-dev.32.2.</summary>
public enum MarkerTextStyle : uint
{
    /// <summary>The existing marker label: its Rgba, Kiln-scaled size and outline, not a game style.</summary>
    None = 0,
    /// <summary>HUD player names: small regular text with a dark outline.</summary>
    PlayerName = 1,
    /// <summary>Player names on the map: bold text with a dark outline.</summary>
    MapPlayerName = 2,
    /// <summary>Map marker labels: plain regular white text.</summary>
    MapLabel = 3,
    /// <summary>Map location names: spaced uppercase text in muted warm grey with an outline.</summary>
    PlaceName = 4,
    /// <summary>HUD boss names: bold, spaced uppercase text with a dark outline.</summary>
    BossName = 5,
    /// <summary>Menu titles: large bold, spaced uppercase text.</summary>
    Title = 6,
    /// <summary>HUD celebration headlines: bold, spaced uppercase text with an outline.</summary>
    Notice = 7,
    /// <summary>Menu button hints: small regular white text.</summary>
    Hint = 8,
}

/// <summary>Whose record a marker is.</summary>
public enum MarkerSource
{
    /// <summary>A client mod's own marker (<see cref="Markers.Set"/>).</summary>
    Local,
    /// <summary>A server's marker for every player (the broadcast layer).</summary>
    ServerBroadcast,
    /// <summary>A server's marker for one player (the per-player layer).</summary>
    ServerTarget,
    /// <summary>A marker this client received from the server.</summary>
    Received,
}

/// <summary>What a <see cref="MarkerChangedEvent"/> reports.</summary>
public enum MarkerChangeKind
{
    /// <summary>A new key.</summary>
    Added,
    /// <summary>A key's value changed.</summary>
    Updated,
    /// <summary>A key was removed.</summary>
    Removed,
    /// <summary>Every key of one publisher and source went at once; <see cref="MarkerChangedEvent.Affected"/> says how many.</summary>
    Cleared,
}

/// <summary>A marker type of the game's icon catalog (<see cref="Markers.Icons"/>), by its id. Icons are drawn on the map
/// only.</summary>
/// <param name="Id">The game's marker type id; 0 is <see cref="None"/>.</param>
public readonly record struct MarkerIcon(uint Id)
{
    /// <summary>No icon: for markers without the <see cref="MarkerSurface.Map"/> surface (a map marker needs one).</summary>
    public static MarkerIcon None { get; } = default;
}

/// <summary>The world-label glyph. Since mod API 0.2.47.</summary>
public enum MarkerShape
{
    /// <summary>A diamond.</summary>
    Diamond = 0,
    /// <summary>A circle.</summary>
    Circle = 1,
    /// <summary>A square.</summary>
    Square = 2,
    /// <summary>No glyph.</summary>
    None = 3,
}

/// <summary>One marker, by key. Defaults and units are the same in C#, the native ABI and JSON
/// (<see cref="FromJson(string)"/>).</summary>
/// <param name="Id">The key: 1 to 64 characters of <c>A-Z a-z 0-9 _ . : -</c>. One record per key and mod; setting a key
/// again replaces it.</param>
/// <param name="Position">Where it is, in metres: x and z in [-1000, 12000], y in [-1000, 5000]. Ignored (but finite) when
/// <paramref name="Follow"/> is set.</param>
/// <param name="Text">The text drawn on the compass and world surfaces, and with <see cref="MarkerMapLabel.NativeTooltip"/>
/// in the map's tooltip: at most 128 bytes of UTF-8 on one line, no control characters; may be empty.</param>
/// <param name="Icon">The map icon, from <see cref="Markers.Icons"/>: required with <see cref="MarkerSurface.Map"/>, and
/// <see cref="MarkerIcon.None"/> without it.</param>
/// <param name="Surfaces">Where it is shown (default map and compass).</param>
/// <param name="Follow">An entity to follow instead of a fixed position (a lease from <c>CaptureAnchorAsync</c>); null
/// for a fixed marker.</param>
/// <param name="Height">Metres above the point for the world label, in [-128, 128].</param>
/// <param name="MaxDistance">Metres from the camera beyond which it is not shown, in [0, 100000]; 0 = unlimited.</param>
/// <param name="Priority">Higher first when a surface has no room, in [-32768, 32767].</param>
/// <param name="Rgba">Colour of the compass glyph, the world label and a custom-pin map icon, 0xRRGGBBAA (other map icons
/// keep the game's colours). On the map it is the nearest of the game's 8 pin colours (white, green, pink, lavender, gold,
/// purple, teal, grey; alpha ignored) for the custom-pin icon types (<c>icon_chest</c> and the other <c>icon_*</c> pins,
/// <c>MarkerIconInfo.Flags</c> 16), where <c>markers.map_color</c> is on; where it is off, map pins stay white. The nearest
/// is by look, not by the game's names (its "Red" is a pale pink, its "Blue" a pale lavender): a red, orange or brown pin is
/// gold, a strong blue or navy one purple. For an exact pin colour set one of the 8 values (gold <c>0x9A732BFF</c>, pink
/// <c>0xF2C4C4FF</c>, ...: the table in docs/kiln/services/markers.md, "Map colours").</param>
/// <param name="MapLabel">What the map shows for the text: <see cref="MarkerMapLabel.NativeTooltip"/> makes it the title of
/// the game's own map tooltip. <see cref="MarkerMapLabel.None"/> by default.</param>
public sealed partial record MarkerSpec(string Id, WorldPosition Position, string Text, MarkerIcon Icon,
    MarkerSurface Surfaces = MarkerSurface.Map | MarkerSurface.Compass, MarkerAnchor? Follow = null, float Height = 0,
    float MaxDistance = 0, int Priority = 0, uint Rgba = 0xffffffff, MarkerMapLabel MapLabel = MarkerMapLabel.None)
{
    /// <summary>The world label's named game text style. None keeps the existing colour, size and outline.
    /// Map and compass are unchanged. Since 0.2.0-dev.32.2.</summary>
    public MarkerTextStyle TextStyle { get; init; } = MarkerTextStyle.None;

    /// <summary>Whether the world label draws its diamond (default true). Map and compass are unchanged.
    /// Since 0.2.0-dev.32.2.</summary>
    public bool ShowIcon { get; init; } = true;

    /// <summary>Show distance below the world label (camera to point, metres). Since mod API 0.2.47.</summary>
    public bool ShowDistance { get; init; }

    /// <summary>A graphical world-label bar in [0,1], or null for none. Since mod API 0.2.47.</summary>
    public float? Bar { get; init; }

    /// <summary>The world glyph, or null for the legacy diamond. Since mod API 0.2.47.</summary>
    public MarkerShape? Shape { get; init; }

    /// <summary>A multiplier on the drawn size of this marker's glyph and text on Kiln's compass strip and in the world,
    /// or null for 1 (normal size). Values of 0, negative or NaN log a warning and fall back to 1; values below 0.1 or
    /// above 8 (including infinity) log a warning and clamp into [0.1, 8]. Multiplies on top of
    /// <see cref="Markers.Compass.Scale"/> on the compass strip. Does not change native map icons. Since 1.0 (kiln#427).</summary>
    public float? Scale { get; init; }

    /// <summary>The size of this marker's icon on the game's map, as a multiple of the size the game draws that icon
    /// (0.5 = half), or null for the game's size. Read each time the marker is set, so setting it again changes it at
    /// once. Any positive number is used as given (far from 1 logs a warning: untried); 0, negative, NaN and infinity
    /// log a warning and use 1. The icon's hover and click area keep the game's size. It needs the capability
    /// <c>markers.map_pin_size</c> on the player who sees the map; without it the icon keeps the game's size. The
    /// compass and world sizes are <see cref="Scale"/>; the player's own pins are <c>Kiln.Map</c>'s
    /// <c>MapPinSize</c>. Since 1.0 (kiln#330).</summary>
    public float? MapScale { get; init; }
}

/// <summary>What became of a marker request, by Kiln's error rule: a bad argument throws <see cref="ArgumentException"/>, a
/// capability that is off throws <see cref="KilnUnavailableException"/> naming it, and a refusal by the current state comes
/// back here with <see cref="Ok"/> false and a <see cref="Reason"/>.</summary>
/// <param name="Ok">True when the request was stored and, for a server send, every connected recipient took it.</param>
/// <param name="Reason">Why not, starting with the refusal's name (<c>NotFound</c>, <c>Full</c>, <c>NotReady</c>,
/// <c>CatalogNotReady</c>, <c>RequiresClient</c>, <c>Partial</c>, ...); null when <see cref="Ok"/>.</param>
/// <param name="Committed">The store holds the request (also when it was identical to what it held). A server send can be
/// committed and still not <see cref="Ok"/> (<c>Partial</c>): do not treat that as a rollback.</param>
/// <param name="Queued">Server sends: connected recipients whose update was admitted to their link (0 for local markers).</param>
/// <param name="Refused">Server sends: connected recipients that cannot take it (a vanilla client, a pending handshake).</param>
/// <param name="Affected">Records changed: 0 for a value identical to the stored one or an empty clear.</param>
public sealed record MarkerResult(bool Ok, string? Reason, bool Committed, int Queued, int Refused, int Affected) : IKilnResult;
