// SPDX-License-Identifier: MIT
// Unified lookup of placed things in the shipped world (since 1.0): chests, pearl clams, fishing spots, lore notes,
// secret doors, or any game template / component. Indexed once off the game thread (WorldIndex.cs) and answered from
// memory without blocking the tick thread. Works on both dedicated servers and game clients from the game data on disk;
// live entity state (Opened, Looted, Toggled) is populated automatically when called on the server tick thread while the
// area is loaded. Evidence: docs/re/world-status.md §13.
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>An axis-aligned horizontal (or 3D) box in world coordinates, in metres. Since 1.0.</summary>
/// <param name="MinX">West bound (metres east).</param>
/// <param name="MinZ">South bound (metres north).</param>
/// <param name="MaxX">East bound (metres east).</param>
/// <param name="MaxZ">North bound (metres north).</param>
/// <param name="MinY">Optional lower height bound (metres); null means any height.</param>
/// <param name="MaxY">Optional upper height bound (metres); null means any height.</param>
public readonly record struct WorldBox(double MinX, double MinZ, double MaxX, double MaxZ, double? MinY = null, double? MaxY = null)
{
    /// <summary>The whole shipped world (0 to 10,240 m in X and Z, any height).</summary>
    public static WorldBox WholeWorld => new(0, 0, 10240, 10240);

    /// <summary>Horizontal width along X, in metres.</summary>
    public double Width => MaxX - MinX;

    /// <summary>Horizontal depth along Z, in metres.</summary>
    public double Depth => MaxZ - MinZ;

    /// <summary>True when all coordinates are finite and min bounds do not exceed max bounds.</summary>
    public bool IsValid =>
        double.IsFinite(MinX) && double.IsFinite(MinZ) && double.IsFinite(MaxX) && double.IsFinite(MaxZ)
        && MaxX >= MinX && MaxZ >= MinZ
        && (MinY is null || double.IsFinite(MinY.Value))
        && (MaxY is null || double.IsFinite(MaxY.Value))
        && (MinY is null || MaxY is null || MaxY.Value >= MinY.Value);

    /// <summary>Creates a square box centred on <paramref name="center"/> extending <paramref name="radius"/> metres in X and Z
    /// (and optionally <paramref name="halfHeight"/> metres above and below in Y).</summary>
    public static WorldBox Around(WorldPosition center, double radius, double? halfHeight = null)
    {
        if (!double.IsFinite(radius) || radius < 0)
            throw new ArgumentOutOfRangeException(nameof(radius), radius, "radius must be finite and non-negative");
        if (halfHeight is { } h && (!double.IsFinite(h) || h < 0))
            throw new ArgumentOutOfRangeException(nameof(halfHeight), halfHeight, "halfHeight must be finite and non-negative");
        return new(center.X - radius, center.Z - radius, center.X + radius, center.Z + radius,
            halfHeight is { } hy ? center.Y - hy : null, halfHeight is { } hy2 ? center.Y + hy2 : null);
    }

    /// <summary>True when (<paramref name="x"/>, <paramref name="y"/>, <paramref name="z"/>) lies inside this box (inclusive).</summary>
    public bool Contains(double x, double y, double z) =>
        x >= MinX && x <= MaxX && z >= MinZ && z <= MaxZ
        && (MinY is null || y >= MinY.Value) && (MaxY is null || y <= MaxY.Value);

    /// <summary>True when <paramref name="position"/> lies inside this box (inclusive).</summary>
    public bool Contains(WorldPosition position) => Contains(position.X, position.Y, position.Z);

    /// <summary>The box bounds as text.</summary>
    public override string ToString() => MinY is not null || MaxY is not null
        ? $"[{MinX:0.#}..{MaxX:0.#}, {MinY?.ToString("0.#") ?? "-inf"}..{MaxY?.ToString("0.#") ?? "+inf"}, {MinZ:0.#}..{MaxZ:0.#}]"
        : $"[{MinX:0.#}..{MaxX:0.#}, {MinZ:0.#}..{MaxZ:0.#}]";
}

/// <summary>Selects which placed things <see cref="WorldFinds.InBox"/> and <see cref="WorldFinds.Near"/> return:
/// a ready-made preset (<see cref="Chests"/>, <see cref="PearlClams"/>, <see cref="FishingSpots"/>, <see cref="LoreNotes"/>,
/// <see cref="SecretDoors"/>), any component (<see cref="ByComponent"/>), any template name/pattern or GUID
/// (<see cref="ByTemplate(string)"/>, <see cref="ByTemplate(Guid)"/>), or combinations (<see cref="Any"/>, <see cref="All"/>).
/// Since 1.0.</summary>
public sealed class WorldFindKind
{
    private readonly Func<TemplateData, bool> _templateMatch;
    private readonly Func<TemplateData, uint, bool> _placementMatch;

    private WorldFindKind(string displayName, Func<TemplateData, bool> templateMatch, Func<TemplateData, uint, bool>? placementMatch = null)
    {
        DisplayName = displayName;
        _templateMatch = templateMatch;
        _placementMatch = placementMatch ?? (static (_, _) => true);
    }

    /// <summary>A short readable description of what this kind selects. Never null or empty.</summary>
    public string DisplayName { get; }

    /// <summary>Loot chests placed in the world (same 3,364 chests as <see cref="WorldProgress.Chests"/>: loot container with
    /// inventory and a scene loot id).</summary>
    public static WorldFindKind Chests { get; } = new("Chests", static t => t.IsChest, static (_, lootId) => lootId != 0);

    /// <summary>Pearl clams placed in the world (the 99 <c>LootChest_Random_shell</c> placements: loot container with inventory
    /// placed without a scene loot id, which is why they do not appear in <see cref="WorldProgress.Chests"/>).</summary>
    public static WorldFindKind PearlClams { get; } = new("Pearl Clams", static t => t.IsChest, static (_, lootId) => lootId == 0);

    /// <summary>Placed fishing spots (templates carrying the <c>FishingSpot</c> component; 38 in the shipped world).</summary>
    public static WorldFindKind FishingSpots { get; } = new("Fishing Spots", static t => t.IsFishingSpot);

    /// <summary>Placed lore notes and readable monuments (templates carrying <c>LoreReading</c>; 589 in the shipped world).</summary>
    public static WorldFindKind LoreNotes { get; } = new("Lore Notes", static t => t.IsLoreNote);

    /// <summary>Interactive secret doors, shelves and hatches (templates carrying <c>InteractionToggle</c> and
    /// <c>ServerToggleState</c> with <c>Secret</c> in their template name; 257 in the shipped world).</summary>
    public static WorldFindKind SecretDoors { get; } = new("Secret Doors", static t => t.IsSecretDoor);

    /// <summary>Every placed entity whose template carries the named ECS component (case-insensitive; accepts either short names
    /// like <c>"FishingSpot"</c> / <c>"fishingSpot"</c> or qualified names like <c>"keen::ecs::FishingSpot"</c>).</summary>
    public static WorldFindKind ByComponent(string componentName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(componentName);
        var clean = componentName.Trim();
        return new($"Component {clean}", t => t.HasComponent(clean));
    }

    /// <summary>Every placed entity whose template name matches <paramref name="nameOrPattern"/> (case-insensitive; supports
    /// <c>*</c> and <c>?</c> wildcards, e.g. <c>"LootChest_Random_shell"</c> or <c>"Door_Secret_*"</c>).</summary>
    public static WorldFindKind ByTemplate(string nameOrPattern)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nameOrPattern);
        var pattern = nameOrPattern.Trim();
        var hasWild = pattern.Contains('*') || pattern.Contains('?');
        return hasWild
            ? new($"Template {pattern}", t => WildcardMatch(t.Name, pattern))
            : new($"Template {pattern}", t => string.Equals(t.Name, pattern, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Every placed entity of the template with <paramref name="templateGuid"/>.</summary>
    public static WorldFindKind ByTemplate(Guid templateGuid)
    {
        if (templateGuid == Guid.Empty) throw new ArgumentException("template GUID cannot be empty", nameof(templateGuid));
        return new($"Template {templateGuid:D}", t => t.Guid == templateGuid);
    }

    /// <summary>Matches any placement accepted by at least one of <paramref name="kinds"/>.</summary>
    public static WorldFindKind Any(params WorldFindKind[] kinds)
    {
        ArgumentNullException.ThrowIfNull(kinds);
        var copy = kinds.Where(static k => k is not null).ToArray();
        if (copy.Length == 0) throw new ArgumentException("provide at least one kind", nameof(kinds));
        if (copy.Length == 1) return copy[0];
        return new(
            string.Join(" or ", copy.Select(static k => k.DisplayName)),
            t => copy.Any(k => k.MatchesTemplate(t)),
            (t, lootId) => copy.Any(k => k.MatchesTemplate(t) && k.MatchesPlacement(t, lootId)));
    }

    /// <summary>Matches only placements accepted by every one of <paramref name="kinds"/>.</summary>
    public static WorldFindKind All(params WorldFindKind[] kinds)
    {
        ArgumentNullException.ThrowIfNull(kinds);
        var copy = kinds.Where(static k => k is not null).ToArray();
        if (copy.Length == 0) throw new ArgumentException("provide at least one kind", nameof(kinds));
        if (copy.Length == 1) return copy[0];
        return new(
            string.Join(" and ", copy.Select(static k => k.DisplayName)),
            t => copy.All(k => k.MatchesTemplate(t)),
            (t, lootId) => copy.All(k => k.MatchesPlacement(t, lootId)));
    }

    internal bool MatchesTemplate(TemplateData t) => _templateMatch(t);
    internal bool MatchesPlacement(TemplateData t, uint lootId) => _placementMatch(t, lootId);

    internal static bool WildcardMatch(string text, string pattern)
    {
        int ti = 0, pi = 0, star = -1, match = 0;
        while (ti < text.Length)
        {
            if (pi < pattern.Length && (pattern[pi] == '?' || char.ToUpperInvariant(pattern[pi]) == char.ToUpperInvariant(text[ti])))
            {
                ti++;
                pi++;
            }
            else if (pi < pattern.Length && pattern[pi] == '*')
            {
                star = pi++;
                match = ti;
            }
            else if (star != -1)
            {
                pi = star + 1;
                ti = ++match;
            }
            else
            {
                return false;
            }
        }
        while (pi < pattern.Length && pattern[pi] == '*') pi++;
        return pi == pattern.Length;
    }

    /// <summary><see cref="DisplayName"/>.</summary>
    public override string ToString() => DisplayName;
}

/// <summary>One placed thing found in the shipped world (<see cref="WorldFinds.InBox"/>, <see cref="WorldFinds.Near"/>).
/// Positions and template data come from the game data on disk (available on both server and client); live state
/// (<see cref="Entity"/>, <see cref="Opened"/>, <see cref="Looted"/>, <see cref="Toggled"/>) is filled when read on the
/// server tick thread while the area is loaded, and null otherwise. Since 1.0.</summary>
/// <param name="Position">Where the thing is placed in the shipped world.</param>
/// <param name="Template">The placement's template name.</param>
/// <param name="TemplateGuid">The placement's template GUID.</param>
/// <param name="NameTag">LocaTag hash from the template's lore, loca, map marker, or boss bar component; 0 when none.</param>
/// <param name="LootId">The placement's scene loot container id, or 0 when it has none (for example pearl clams).</param>
/// <param name="Entity">The live entity while its area is loaded on the server; <see cref="EntityId.None"/> otherwise.</param>
/// <param name="Opened">For chests and pearl clams: whether loot was generated. For toggleable secret doors: whether opened/toggled.
/// Null when unloaded, on a client, or not applicable.</param>
/// <param name="Looted">For chests and pearl clams: opened and emptied. Null when unloaded, on a client, or not applicable.</param>
/// <param name="Toggled">For toggleable objects (such as secret doors): current toggle state. Null when unloaded, on a client,
/// or not applicable.</param>
public sealed record WorldFind(WorldPosition Position, string Template, Guid TemplateGuid, uint NameTag, uint LootId,
    EntityId Entity, bool? Opened, bool? Looted, bool? Toggled)
{
    /// <summary>True when a live entity exists for this placement (area loaded on the server), so state fields can be read.</summary>
    public bool Loaded => !Entity.IsNone;

    /// <summary>Readable display name, never null or empty: localized game text of <see cref="NameTag"/> when available,
    /// otherwise a clean name derived from <see cref="Template"/> (or its GUID if unnamed).</summary>
    public string DisplayName => DisplayNames.OfTag(NameTag, FallbackName).Name;

    /// <summary>Where <see cref="DisplayName"/> comes from.</summary>
    public DisplayNameSource DisplayNameSource => DisplayNames.OfTag(NameTag, FallbackName).Source;

    /// <summary>The display name in <paramref name="language"/> (e.g. <c>"de-de"</c>; null or empty for the current language),
    /// never null or empty.</summary>
    public string DisplayNameIn(string? language) => DisplayNames.OfTag(NameTag, FallbackName, null, language).Name;

    private string FallbackName => string.IsNullOrWhiteSpace(Template) ? $"object {TemplateGuid:N}"[..15] : Template;

    /// <summary>Short summary for logs.</summary>
    public override string ToString()
    {
        var state = !Loaded ? "not loaded"
            : Looted == true ? "looted"
            : Toggled == true ? "toggled"
            : Opened == true ? "opened"
            : "loaded";
        return $"{DisplayName} ({Template}) at {Position}: {state}";
    }
}

/// <summary>Unified lookups over the shipped world: placed things (chests, pearl clams, fishing spots, lore notes, secret
/// doors, or any game template / component), shipped water, and shipped terrain roofs / caves. Everything reads from the
/// game data on disk without loading world areas and works on both servers and clients; live entity state for placed things
/// is filled on the server tick thread when the area is loaded. Since 1.0.</summary>
public static partial class WorldFinds
{
    /// <summary>True once the background index has finished reading every template and chunk of the shipped world.</summary>
    [AnyThread]
    public static bool Ready => WorldIndex.BossesState == WorldIndexState.Ready;

    /// <summary>Current state of the background index (<see cref="WorldIndexState"/>).</summary>
    [AnyThread]
    public static WorldIndexState State
    {
        get
        {
            WorldIndex.EnsureStarted();
            return WorldIndex.BossesState;
        }
    }

    /// <summary>Waits off the tick thread until the background index is ready (or failed). False on timeout or failure.</summary>
    [AnyThread]
    public static Task<bool> WhenReady(TimeSpan? timeout = null)
    {
        WorldIndex.EnsureStarted();
        return Task.Run(() => WorldIndex.Wait(bosses: true, timeout ?? TimeSpan.FromMinutes(2)));
    }

    /// <summary>True while any chunk intersecting <paramref name="box"/> is still being indexed in the background (prioritizes
    /// those chunks for the background worker). Never waits.</summary>
    [AnyThread]
    public static bool Pending(WorldBox box)
    {
        if (!box.IsValid) throw new ArgumentException("box must be finite with min <= max", nameof(box));
        return WorldIndex.BoxPending(box);
    }

    /// <summary>Every placed thing matching <paramref name="kind"/> inside <paramref name="box"/>. Any thread; never reads
    /// chunks synchronously on the calling thread (if the background index has not reached a chunk yet, it prioritizes that area
    /// and returns only indexed chunks until <see cref="Ready"/>). When <paramref name="includeState"/> is true and called on
    /// the server tick thread, live state (<see cref="WorldFind.Opened"/>, <see cref="WorldFind.Looted"/>,
    /// <see cref="WorldFind.Toggled"/>) is read for loaded entities; off the tick thread or on a client, shipped placements are
    /// returned with <see cref="WorldFind.Loaded"/> false and null state.</summary>
    /// <exception cref="ArgumentException"><paramref name="box"/> is invalid.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="kind"/> is null.</exception>
    /// <exception cref="InvalidDataException">A chunk inside <paramref name="box"/> failed to read.</exception>
    [AnyThread]
    public static IReadOnlyList<WorldFind> InBox(WorldBox box, WorldFindKind kind, bool includeState = true)
    {
        if (!box.IsValid) throw new ArgumentException("box must be finite with min <= max", nameof(box));
        ArgumentNullException.ThrowIfNull(kind);
        var raw = WorldIndex.FindInBox(box, kind);
        var readLive = includeState && CanReadLiveState();
        var list = new List<WorldFind>(raw.Count);
        foreach (var (p, t) in raw)
            list.Add(BuildFind(new WorldPosition(p.X, p.Y, p.Z), t, p.LootId, readLive));
        return list;
    }

    /// <summary>Every placed thing matching <paramref name="kind"/> within <paramref name="radius"/> metres (horizontally) of
    /// <paramref name="at"/>, ordered nearest first. Any thread; see <see cref="InBox"/> for indexing and live-state rules.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="radius"/> is negative or not finite.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="kind"/> is null.</exception>
    /// <exception cref="InvalidDataException">A chunk in range failed to read.</exception>
    [AnyThread]
    public static IReadOnlyList<WorldFind> Near(WorldPosition at, double radius, WorldFindKind kind, bool includeState = true)
    {
        if (!double.IsFinite(radius) || radius < 0)
            throw new ArgumentOutOfRangeException(nameof(radius), radius, "radius must be finite and non-negative");
        ArgumentNullException.ThrowIfNull(kind);
        var box = WorldBox.Around(at, radius);
        var raw = WorldIndex.FindInBox(box, kind);
        var readLive = includeState && CanReadLiveState();
        var hits = new List<(double Dist, WorldFind Find)>();
        foreach (var (p, t) in raw)
        {
            var pos = new WorldPosition(p.X, p.Y, p.Z);
            var dist = WorldCatalogBuilder.Horizontal(pos, at);
            if (dist <= radius) hits.Add((dist, BuildFind(pos, t, p.LootId, readLive)));
        }
        hits.Sort((a, b) => a.Dist.CompareTo(b.Dist));
        return [.. hits.Select(static x => x.Find)];
    }

    /// <summary>Reads current server-side live state (<see cref="WorldFind.Entity"/>, <see cref="WorldFind.Opened"/>,
    /// <see cref="WorldFind.Looted"/>, <see cref="WorldFind.Toggled"/>) for a previously found placement. Tick thread.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="find"/> is null.</exception>
    /// <exception cref="InvalidOperationException">Not called on the tick thread.</exception>
    [ServerOnly, TickThreadOnly]
    public static WorldFind RefreshState(WorldFind find)
    {
        ArgumentNullException.ThrowIfNull(find);
        Services.RequireTickThread("WorldFinds.RefreshState");
        if (!CanReadLiveState())
            return find with { Entity = EntityId.None, Opened = null, Looted = null, Toggled = null };
        var tpl = WorldIndex.TemplateOf(find.TemplateGuid);
        ReadLiveState(find.TemplateGuid, find.Position, tpl, out var entity, out var opened, out var looted, out var toggled);
        return find with { Entity = entity, Opened = opened, Looted = looted, Toggled = toggled };
    }

    private static bool CanReadLiveState() =>
        Backend.Current.IsTickThread && SliceGuard.Depth == 0 && World.Available && Spawn.Available;

    private static WorldFind BuildFind(WorldPosition pos, TemplateData t, uint lootId, bool readLive)
    {
        EntityId entity = EntityId.None;
        bool? opened = null, looted = null, toggled = null;
        if (readLive) ReadLiveState(t.Guid, pos, t, out entity, out opened, out looted, out toggled);
        return new WorldFind(pos, t.Name, t.Guid, t.PrimaryNameTag, lootId, entity, opened, looted, toggled);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct ServerToggleState
    {
        public byte State;
    }

    private static void ReadLiveState(Guid templateGuid, WorldPosition pos, TemplateData? tpl,
        out EntityId entity, out bool? opened, out bool? looted, out bool? toggled)
    {
        entity = EntityId.None;
        opened = looted = toggled = null;
        foreach (var c in Spawn.Find(templateGuid, pos, 1.5, 2))
            if (!c.IsNone) { entity = c; break; }
        if (entity.IsNone) return;
        if ((tpl is null || tpl.IsChest) && WorldProgress.ReadChest(entity, out var chestOpened, out var chestLooted))
        {
            opened = chestOpened;
            looted = chestLooted;
        }
        if ((tpl is null || tpl.IsToggleable) && World.TryRead<ServerToggleState>(entity, "ServerToggleState", out var toggle))
        {
            var isOn = toggle.State != 0;
            toggled = isOn;
            opened ??= isOn;
        }
    }
}
