// SPDX-License-Identifier: MIT
// kiln:body-parts: the parts in mods' places and the hidden regions, server -> Kiln clients.
namespace Kiln;

internal static class BodyPartSync
{
    /// <summary>Sends and draws the character's whole list (null: none).</summary>
    public static void Set(EntityId entity, PlacedDraw? draw) { }

    /// <summary>A new server world (or none): every character's list goes.</summary>
    public static void ClearAll() { }
}
