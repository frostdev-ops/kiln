// SPDX-License-Identifier: MIT
// Who uses WorldFinds (since 1.0). What it keeps in memory (the placed index, PlacedIndex.cs; the water and terrain blobs,
// ShippedWater.cs and ShippedCaves.cs) is there for the mods that asked: it goes when the last of them unloads, and a late
// call of a mod that is gone gets "nothing" and starts nothing.
using System.Collections.Concurrent;
using System.Reflection;

namespace Kiln;

internal static class WorldFindsUsers
{
    /// <summary>Held to start or keep something, and to drop it all: nothing is kept that the last mod's unload missed.
    /// Only for short steps: the unload takes it on the tick thread.</summary>
    internal static readonly object Gate = new();

    private static readonly ConcurrentDictionary<ModContext, byte> Users = new(ReferenceEqualityComparer.Instance);
    private static bool _kiln;   // asked with no mod in sight (Kiln's own code)

    /// <summary>Whether anyone is there to keep something for. Under <see cref="Gate"/>.</summary>
    internal static bool Any => _kiln || !Users.IsEmpty;

    /// <summary>True when the mod whose callback runs on this thread asked before: the cheap check in front of
    /// <see cref="Enter"/>, which needs the member's calling assembly. False for a late call.</summary>
    internal static bool Knows(string api) =>
        ModContext.TryCaller(api, out var mod) && mod is not null && Users.ContainsKey(mod);

    /// <summary>Notes the calling mod. False for a mod that is gone (logged once): the member answers with nothing.</summary>
    internal static bool Enter(string api, Assembly calling)
    {
        if (!ModContext.TryReader(api, calling, out var mod)) return false;
        lock (Gate)
        {
            if (mod is null) return _kiln = true;
            if (Users.ContainsKey(mod)) return true;
            if (!mod.TryOnRetiring(() => Leave(mod))) return !ModContext.LateCall(api, mod);
            Users[mod] = 0;
        }
        return true;
    }

    private static void Leave(ModContext mod)
    {
        lock (Gate)
        {
            if (!Users.TryRemove(mod, out _) || !Users.IsEmpty) return;
            PlacedIndex.Drop();
            ShippedWaterRuntime.Drop();
            ShippedCavesRuntime.Drop();
        }
    }

    /// <summary>Tests: nobody asked yet.</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            Users.Clear();
            _kiln = false;
        }
    }
}
