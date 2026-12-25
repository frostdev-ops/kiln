// SPDX-License-Identifier: MIT
// This game's native tables for parts in mods' places (kiln.visuals, body_places.cpp): the loaded mods' parts, each
// character's list, and what native says about a place. Colours become the game's values (0xAABBGGRR) here.
namespace Kiln;

internal static unsafe class BodyPartNative
{
    /// <summary>The most parts, and the most regions, one character's list holds.</summary>
    internal const int MaxList = 255;

    private static readonly object Gate = new();
    private static ulong _owner;
    private static int _noTableLogged, _refusedLogged;

    private static ulong Owner()
    {
        lock (Gate)
        {
            if (_owner == 0) _owner = Backend.Current.OwnerCreate("kiln.visuals.body_parts");
            return _owner;
        }
    }

    /// <summary>Replaces the parts native draws from (after a commit of blocks; an empty list: none).</summary>
    internal static void SetDefs(IReadOnlyList<PlacedPartDef> defs)
    {
        var t = VisualsNative.TPlaced;
        if (t == null)
        {
            if (defs.Count != 0)
                Once(ref _noTableLogged, "native kiln.visuals has no table for parts in mods' places (an older core): " +
                                         "they are not drawn here");
            return;
        }
        var models = new VisualsNative.PlacedModelData[defs.Sum(d => d.Models.Count)];
        var regions = new VisualsNative.GuidBytes[defs.Sum(d => d.Regions.Count)];
        var rows = new VisualsNative.PlacedPartDefData[defs.Count];
        fixed (VisualsNative.PlacedModelData* m = models)
        fixed (VisualsNative.GuidBytes* g = regions)
        fixed (VisualsNative.PlacedPartDefData* r = rows)
        {
            var (model, region) = (0, 0);
            for (var i = 0; i < defs.Count; i++)
            {
                var d = defs[i];
                r[i] = new VisualsNative.PlacedPartDefData
                {
                    Item = d.Item, Place = d.Place, HiddenWith = d.HiddenWith, HiddenBy = d.HiddenBy,
                    HiddenFor = d.HiddenFor, Flags = d.Flags, Hides = d.Hides, AddsFits = d.AddsFits,
                    Models = m + model, ModelCount = (uint)d.Models.Count,
                    Regions = g + region, RegionCount = (uint)d.Regions.Count,
                };
                foreach (var v in d.Models)
                    m[model++] = new VisualsNative.PlacedModelData
                    {
                        Fits = v.Fits, Model = VisualsNative.GuidBytes.Of(v.Model), BoneSet = v.BoneSet,
                    };
                foreach (var shape in d.Regions) g[region++] = VisualsNative.GuidBytes.Of(shape);
            }
            var code = t->PlacedPartDefs(Owner(), r, (uint)rows.Length, (uint)sizeof(VisualsNative.PlacedPartDefData));
            if (code != VisualsNative.Ok)
                Once(ref _refusedLogged, $"native kiln.visuals refused the parts of the loaded mods (result {code})");
        }
    }

    /// <summary>Writes one character's whole list into native's table (null: none). False when native can't take it.</summary>
    internal static bool Write(uint entity, PlacedDraw? draw)
    {
        var t = VisualsNative.TPlaced;
        if (t == null) return false;
        var rows = new VisualsNative.PlacedPartData[Math.Min(draw?.Parts.Count ?? 0, MaxList)];
        for (var i = 0; i < rows.Length; i++) rows[i] = Row(draw!.Parts[i]);
        var regions = new VisualsNative.GuidBytes[Math.Min(draw?.Regions.Count ?? 0, MaxList)];
        for (var i = 0; i < regions.Length; i++) regions[i] = VisualsNative.GuidBytes.Of(draw!.Regions[i]);
        fixed (VisualsNative.PlacedPartData* r = rows)
        fixed (VisualsNative.GuidBytes* g = regions)
            return t->PlacedParts(Owner(), entity, r, (uint)rows.Length, (uint)sizeof(VisualsNative.PlacedPartData),
                g, (uint)regions.Length) == VisualsNative.Ok;
    }

    /// <summary>What native says about the part in one place of a character.</summary>
    internal static PlacedPartState State(uint entity, uint place)
    {
        var t = VisualsNative.TPlaced;
        if (t == null) return PlacedPartState.Unavailable;
        var rows = new VisualsNative.PlacedStateData[MaxList];
        uint count = 0;
        fixed (VisualsNative.PlacedStateData* r = rows)
            if (t->PlacedPartState(entity, r, MaxList, &count) != VisualsNative.Ok) return PlacedPartState.Unavailable;
        for (var i = 0; i < Math.Min(count, MaxList); i++)
            if (rows[i].Place == place)
                return rows[i].State <= (uint)PlacedPartState.Unavailable
                    ? (PlacedPartState)rows[i].State
                    : PlacedPartState.Unavailable;
        return PlacedPartState.NotLoaded;
    }

    /// <summary>A row as native takes it: the colours that are set, in the game's order.</summary>
    internal static VisualsNative.PlacedPartData Row(in PlacedRow r) => new()
    {
        Place = r.Place, Item = r.Item, Flags = r.Flags & 7,
        Color0 = (r.Flags & 1) != 0 ? Keen(r.Color0) : 0,
        Color1 = (r.Flags & 2) != 0 ? Keen(r.Color1) : 0,
        Color2 = (r.Flags & 4) != 0 ? Keen(r.Color2) : 0,
    };

    /// <summary>0xRRGGBB as the game keeps a colour (0xAABBGGRR), opaque.</summary>
    internal static uint Keen(uint rgb) => 0xFF000000u | (rgb & 0x0000FF00u) | (rgb >> 16 & 0xFF) | ((rgb & 0xFF) << 16);

    private static void Once(ref int logged, string text)
    {
        if (Interlocked.Exchange(ref logged, 1) == 0) Backend.Current.Log(0, LogLevel.Warn, "looks: " + text);
    }
}
