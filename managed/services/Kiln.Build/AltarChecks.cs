// SPDX-License-Identifier: MIT
// May an altar stand here (1.0): the game's zone checks (Build.CheckPlacement), the shroud by the game's sample with the
// build cursor's own test, the altar limit as the cursor counts it, water, and the bases the new zone would reach.
// docs/kiln/services/build.md "May an altar stand here"; docs/re/build.md section 7, "Placement checks".
using System.Numerics;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>A reason a Flame Altar may not stand at a spot (<see cref="Build.CheckAltarPlacement"/>). Since 1.0.</summary>
[Flags]
public enum AltarRefusal
{
    /// <summary>No reason.</summary>
    None = 0,

    /// <summary>A corner of the altar's placement box is outside the world's playable area.</summary>
    OutsidePlayableArea = 1,

    /// <summary>The altar's no-build box crosses one of the world's no-build zones.</summary>
    NoBuildZone = 2,

    /// <summary>The altar's no-build box crosses a no-build zone the game keeps around NPCs.</summary>
    NpcNoBuildZone = 4,

    /// <summary>The spot is in the Shroud.</summary>
    Shroud = 8,

    /// <summary>Water stands in the placement box, and the item does not allow water (the Flame Altar allows it).</summary>
    Water = 16,

    /// <summary>The world has as many Flame Altars as its Flame level allows.</summary>
    AltarLimit = 32,
}

/// <summary>Names for <see cref="AltarRefusal"/>. Since 1.0.</summary>
public static class AltarRefusals
{
    private static readonly (AltarRefusal Flag, string Name)[] Names =
    [
        (AltarRefusal.OutsidePlayableArea, "Outside the playable area"),
        (AltarRefusal.NoBuildZone, "In a no-build zone"),
        (AltarRefusal.NpcNoBuildZone, "In the no-build zone around an NPC"),
        (AltarRefusal.Shroud, "In the Shroud"),
        (AltarRefusal.Water, "In water"),
        (AltarRefusal.AltarLimit, "Altar limit reached"),
    ];

    /// <summary>What players call <paramref name="refusal"/>, every reason in it, separated by commas; never null or
    /// empty.</summary>
    /// <remarks>Any thread.</remarks>
    public static string DisplayName(AltarRefusal refusal)
    {
        if (refusal == AltarRefusal.None) return "Nothing against it";
        var names = Names.Where(n => (refusal & n.Flag) != 0).Select(n => n.Name).ToList();
        return names.Count == 0 ? $"Reason {(int)refusal}" : string.Join(", ", names);
    }
}

/// <summary>Whether a Flame Altar may stand at a spot, and every reason against it (<see cref="Build.CheckAltarPlacement"/>).
/// Since 1.0.</summary>
public sealed record AltarPlacementCheck
{
    /// <summary>The item, its boxes and the game's zone checks (<see cref="Build.CheckPlacement"/>).</summary>
    public PlacementCheck Placement { get; init; } = new();

    /// <summary>Every reason that applies; <see cref="AltarRefusal.None"/> when none was found.</summary>
    public AltarRefusal Refused { get; init; }

    /// <summary>The reasons that could not be judged here (the shroud there is not loaded, a count cannot be read ...).
    /// </summary>
    public AltarRefusal Unknown { get; init; }

    /// <summary>False when a reason applies; true when none does and each was judged; null when none was found but some
    /// could not be judged (<see cref="Unknown"/>). The slope and what only a player's own cursor checks are never part of
    /// it.</summary>
    public bool? Allowed => Refused != AltarRefusal.None ? false : Unknown != AltarRefusal.None ? null : true;

    /// <summary>The shroud reading at the spot (<c>Queries.ShroudAt</c>); null when the item is not refused in the shroud or
    /// the shroud cannot be read on this build.</summary>
    public ShroudReading? Shroud { get; init; }

    /// <summary>The altar count and limit read (<see cref="Build.BaseLimits"/>); null when they could not be.</summary>
    public BaseLimits? Limits { get; init; }

    /// <summary>How many altars the game allows now: its own answer at the world's Flame level, with every mod's change of
    /// it. <see cref="Kiln.BaseLimits.EffectiveCount"/> is the number in the game's table, and the game allows no more than
    /// 16 of it unless a mod raises that too. Null when the game could not be asked.</summary>
    public int? AltarLimit { get; init; }

    /// <summary>The bases whose build zone the new altar's first zone would meet. The game does not refuse that: it makes
    /// them one base. Null when the zones or the first level's size could not be read.</summary>
    public IReadOnlyList<PlayerBase>? OverlappingBases { get; init; }

    /// <summary>The answer as players read it; never null or empty.</summary>
    public string DisplayName => Allowed switch
    {
        true => "An altar may stand here",
        false => AltarRefusals.DisplayName(Refused),
        _ => $"Not known: {AltarRefusals.DisplayName(Unknown)}",
    };
}

public static partial class Build
{
    // The item that founds a base, once found by its data.
    private static string? s_altarItem;

    /// <summary>Places nothing: says whether a Flame Altar may stand at <paramref name="position"/> turned by
    /// <paramref name="rotation"/>, with every reason against it. The game's own zone checks
    /// (<see cref="CheckPlacement"/>), the shroud at the spot by the game's sample and its build cursor's test, the altar
    /// limit at the world's Flame level, and water where the item allows none. Also lists the bases the new altar's zone
    /// would meet. Not judged, because only a player's own cursor does: the slope (checked on the player's computer alone),
    /// reach, permission, materials, enemies near and what occupies the spot. Since 1.0.</summary>
    /// <param name="position">Where the altar's origin goes (world metres).</param>
    /// <param name="rotation">Its rotation (identity when zero).</param>
    /// <param name="item">An item that founds a base, as <see cref="CheckPlacement"/> takes it; null: the first item whose
    /// data says <c>equipment.requiresAltarSlot</c> (the Flame Altar).</param>
    /// <exception cref="ArgumentException"><paramref name="item"/> is no item or founds no base, or a coordinate is NaN or
    /// infinite.</exception>
    /// <exception cref="KilnUnavailableException"><see cref="PlacementCapability"/> or <c>kiln.gamedata</c> is off here.</exception>
    /// <exception cref="BuildException">No server world runs, or the game's code faulted (see kiln.log).</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(PlacementCapability)]
    public static AltarPlacementCheck CheckAltarPlacement(WorldPosition position, Quaternion rotation = default, string? item = null)
    {
        const string operation = "Build.CheckAltarPlacement";
        Services.RequireTickThread(operation);
        var placement = CheckPlacement(item ?? AltarItem(), position, rotation);
        if (!placement.RequiresAltarSlot)
            throw new ArgumentException($"{operation}: {placement.DisplayName} founds no base (equipment.requiresAltarSlot is false)", nameof(item));

        ShroudReading? shroud = null;
        bool? stops = null;
        if (AltarRules.AsksShroud(placement.InhibitCheck) && Capabilities.Is("queries.shroud"))
            (shroud, stops) = Queries.ShroudSample(position, operation);

        var water = placement.WaterAllowed ? false : WaterIn(placement.BoundsMin, placement.BoundsMax);

        BaseLimits? limits = null;
        IReadOnlyList<PlayerBase>? bases = null;
        try
        {
            limits = BaseLimits;
        }
        catch (KilnUnavailableException) { }  // off on this build: the limit stays unknown
        try
        {
            bases = Bases;
        }
        catch (KilnUnavailableException) { }

        return AltarRules.Judge(placement, position, shroud, stops, water, limits, bases, AltarLimitNative.Read());
    }

    private static string AltarItem()
    {
        if (s_altarItem is { } known && FoundsBase(Content.ItemData.Get(known))) return known;
        foreach (var e in Content.ItemData)
            if (FoundsBase(e)) return s_altarItem = e.Name;
        throw new BuildException("no item of this game's data founds a base (equipment.requiresAltarSlot)");
    }

    private static bool FoundsBase(GameDataEntry? e)
    {
        try
        {
            return e is not null && e.Get("equipment.requiresAltarSlot").Bool;
        }
        catch (Exception x) when (x is KeyNotFoundException or ArgumentException or InvalidOperationException)
        {
            return false;  // an item without the field
        }
    }

    // Whether simulated water stands in the box; null when it cannot be read.
    private static bool? WaterIn(WorldPosition min, WorldPosition max)
    {
        if (!Kiln.Water.Available) return null;
        var box = BoxBetween(min, max);
        for (var x = box.X; x < box.X + box.SizeX; x++)
        for (var z = box.Z; z < box.Z + box.SizeZ; z++)
        {
            var column = Kiln.Water.Column(x, z, box.Y, box.Y + box.SizeY);
            if (!column.Ok) return null;
            if (column.Units.Any(u => u > 0)) return true;
        }
        return false;
    }
}

/// <summary>The answer put together from what was read (pure; the offline tests use it).</summary>
internal static class AltarRules
{
    // The build cursor looks at the shroud only for an item that checks both kinds of no-build zone (Strict, or a value
    // Kiln does not know): docs/re/build.md section 7.
    public static bool AsksShroud(string inhibitCheck) => inhibitCheck is not ("None" or "Lenient");

    // The most altars the game's own check allows, whatever its table says (docs/re/build.md section 13).
    private const int BuiltInCap = 16;

    // allowed: the game's own altar limit now; null when it could not be asked.
    public static AltarPlacementCheck Judge(PlacementCheck placement, WorldPosition position, ShroudReading? shroud, bool? shroudStops,
        bool? water, BaseLimits? limits, IReadOnlyList<PlayerBase>? bases, int? allowed)
    {
        var refused = AltarRefusal.None;
        var unknown = AltarRefusal.None;
        if ((placement.Refused & PlacementZones.OutsidePlayableArea) != 0) refused |= AltarRefusal.OutsidePlayableArea;
        if ((placement.Refused & PlacementZones.NoBuild) != 0) refused |= AltarRefusal.NoBuildZone;
        if ((placement.Refused & PlacementZones.NoBuildStrict) != 0) refused |= AltarRefusal.NpcNoBuildZone;
        if (AsksShroud(placement.InhibitCheck))
        {
            if (shroudStops == true) refused |= AltarRefusal.Shroud;
            else if (shroudStops is null) unknown |= AltarRefusal.Shroud;
        }
        if (!placement.WaterAllowed)
        {
            if (water == true) refused |= AltarRefusal.Water;
            else if (water is null) unknown |= AltarRefusal.Water;
        }
        // The game allows min(the table's number, 16), and a mod can raise that 16. With no answer from the game, a table
        // above 16 leaves it open from 16 altars on.
        if (limits is null) unknown |= AltarRefusal.AltarLimit;
        else if (limits.CurrentAltars >= (allowed ?? limits.EffectiveCount)) refused |= AltarRefusal.AltarLimit;
        else if (allowed is null && limits.CurrentAltars >= BuiltInCap) unknown |= AltarRefusal.AltarLimit;

        IReadOnlyList<PlayerBase>? overlapping = null;
        if (bases is not null && limits?.EffectiveSizes.FirstOrDefault(s => s.AltarLevel == 1)?.Size is { } size)
        {
            var half = size / 2;
            overlapping = [.. bases.Where(b => Math.Abs(b.Center.X - position.X) <= b.Half.X + half.X &&
                                               Math.Abs(b.Center.Y - position.Y) <= b.Half.Y + half.Y &&
                                               Math.Abs(b.Center.Z - position.Z) <= b.Half.Z + half.Z)];
        }
        return new AltarPlacementCheck
        {
            Placement = placement, Refused = refused, Unknown = unknown, Shroud = shroud, Limits = limits, AltarLimit = allowed,
            OverlappingBases = overlapping,
        };
    }
}

/// <summary>The altar limit as the game's own check answers it now, from kiln.rules.base_count
/// (native/core/abi/services/kiln_base_count.h).</summary>
internal static unsafe class AltarLimitNative
{
    [StructLayout(LayoutKind.Sequential)]
    private struct State  // KilnBaseCountState, 208 bytes
    {
        public uint Size, Status;
        public int Limit, Hard, Room, Counted, LeftOut;
        public uint Named;
        public ulong Steps, Skipped;
        public fixed byte Detail[160];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<uint*, uint, int> SetFn;
        public delegate* unmanaged[Cdecl]<State*, int> StateFn;
    }

    private static Table* s_table;

    /// <summary>Null without kiln.rules, on a game build where it cannot ask, and before the world runs. Tick thread.</summary>
    internal static int? Read()
    {
        if (s_table == null) s_table = Services.Get<Table>("kiln.rules.base_count", 1);
        if (s_table == null || s_table->Header.Size < sizeof(Table) || s_table->StateFn == null) return null;
        var s = new State { Size = (uint)sizeof(State) };
        return s_table->StateFn(&s) == BuildNative.Ok && s.Limit >= 0 ? s.Limit : null;
    }
}
