// SPDX-License-Identifier: MIT
// ClientBases (1.0): the bases a game client knows, for a player who joined someone else's world as much as for a host.
// Native: kiln.bases.client (native/core/abi/services/kiln_client_bases.h, in kiln-items.dll), whose read is GreeneyeDS's
// Find's and Quick Deposit's (MIT, Copyright (c) 2026 Greeneye0).
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>Whether the local player stands in a base (<see cref="ClientBases.Standing"/>). Since 1.0.</summary>
public enum ClientBaseState
{
    /// <summary>This client cannot tell: no world yet, a dedicated server, or a game build Kiln has not measured. Never
    /// take it for "not in a base".</summary>
    Unknown = 0,

    /// <summary>The player stands in none of the bases the client knows.</summary>
    Outside = 1,

    /// <summary>The player stands in a base.</summary>
    Inside = 2,
}

/// <summary>A base as a game client knows it. Since 1.0.</summary>
/// <param name="Min">The corner of the base's box with the smallest coordinates.</param>
/// <param name="Max">The opposite corner.</param>
/// <param name="CraftingStorage">The containers the base's flame altar lists for crafting from storage, as entities of
/// the client's world (<see cref="ClientItems.Read"/> reads one, <see cref="ClientItems.ContainerName"/> names it): the
/// Magic storage chests, and the refilling trees and bushes players planted. Ordinary chests are never listed, and a
/// small flame altar lists none: find those with <see cref="ClientItems.FindInventories"/> and
/// <see cref="InBox"/>.</param>
/// <param name="PlayerInside">The local player stands in the box.</param>
public sealed record ClientBase(WorldPosition Min, WorldPosition Max, IReadOnlyList<EntityId> CraftingStorage, bool PlayerInside)
{
    /// <summary>Whether <paramref name="p"/> lies in the base's box.</summary>
    public bool InBox(WorldPosition p) => p.X >= Min.X && p.Y >= Min.Y && p.Z >= Min.Z && p.X < Max.X && p.Y < Max.Y && p.Z < Max.Z;

    /// <summary>What to show: "Base at 120, -340", by the middle of the box on the ground.</summary>
    public string DisplayName => string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"Base at {(Min.X + Max.X) / 2:0}, {(Min.Z + Max.Z) / 2:0}");
}

/// <summary>The bases this game client knows, hosting or joined, without Kiln or the mod on the server. A server mod has
/// <see cref="Bases"/>. Nothing is hooked or read until a mod asks; the first call answers unknown until the game has run
/// its next frame. Since 1.0.</summary>
public static unsafe class ClientBases
{
    /// <summary>The capability row: a game client's bases can be read on this game build. Since 1.0.</summary>
    public const string Capability = "bases.client";

    private const uint MaxBases = 1024, MaxChests = 4096;  // the native side's bounds

    // kiln_client_bases.h's KilnClientBase and KilnClientBasesApi
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeBase
    {
        public uint Size;
        public fixed float Min[3];
        public fixed float Max[3];
        public uint ChestCount;
        public byte Standing, Reserved0, Reserved1, Reserved2;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<NativeBase*, uint, uint*, int> List;
        public delegate* unmanaged[Cdecl]<uint, uint*, uint, uint*, int> Chests;
    }

    private const int Ok = 0, WrongThread = 4, BufferTooSmall = 5;
    private static Table* _table;

    /// <summary>Every base the client knows. False when it cannot tell (<see cref="ClientBaseState.Unknown"/>'s reasons);
    /// true with an empty list when it knows none. Each call reads the game's memory: ask when you need it, not from
    /// habit. The game's main thread (<see cref="Client.Tick"/>, <see cref="Client.Post"/>). Since 1.0.</summary>
    /// <exception cref="InvalidOperationException">Not on the game's main thread.</exception>
    [ClientMainThread, ClientOnly]
    public static bool TryGetAll(out IReadOnlyList<ClientBase> bases)
    {
        bases = [];
        var t = _table != null ? _table : (_table = Services.Get<Table>("kiln.bases.client", 1));
        if (t == null || t->List == null || t->Chests == null) return false;
        uint count = 0;
        var probe = new NativeBase { Size = (uint)sizeof(NativeBase) };
        var rc = t->List(&probe, 1, &count);
        if (rc == WrongThread) throw new InvalidOperationException(
            "ClientBases must be read on the game's main thread (Client.Tick or Client.Post)");
        if (rc != Ok && rc != BufferTooSmall) return false;
        if (count == 0) return true;
        if (count > MaxBases) return false;
        var native = new NativeBase[count];
        native[0].Size = (uint)sizeof(NativeBase);
        fixed (NativeBase* first = native)
            if (t->List(first, count, &count) != Ok || count > native.Length) return false;
        var list = new List<ClientBase>((int)count);
        for (uint i = 0; i < count; i++)
        {
            var chests = Array.Empty<EntityId>();
            var n = Math.Min(native[i].ChestCount, MaxChests);
            if (n != 0)
            {
                var ids = new uint[n];
                uint got = 0;
                fixed (uint* into = ids)
                    if (t->Chests(i, into, n, &got) != Ok || got > n) return false;
                chests = new EntityId[got];
                for (var c = 0; c < got; c++) chests[c] = new EntityId(ids[c]);
            }
            var b = native[i];
            list.Add(new ClientBase(new WorldPosition(b.Min[0], b.Min[1], b.Min[2]),
                new WorldPosition(b.Max[0], b.Max[1], b.Max[2]), chests, b.Standing != 0));
        }
        bases = list;
        return true;
    }

    /// <summary>The base the local player stands in, with <paramref name="base"/> set when the answer is
    /// <see cref="ClientBaseState.Inside"/>. The game's main thread. Since 1.0.</summary>
    /// <exception cref="InvalidOperationException">Not on the game's main thread.</exception>
    /// <example><code>
    /// if (ClientBases.Standing(out var home) == ClientBaseState.Inside)
    ///     foreach (var chest in home!.CraftingStorage)
    ///         Show(ClientItems.Read(chest));
    /// </code></example>
    [ClientMainThread, ClientOnly]
    public static ClientBaseState Standing(out ClientBase? @base)
    {
        @base = null;
        if (Client.LocalPlayer.IsNone || !TryGetAll(out var all)) return ClientBaseState.Unknown;
        foreach (var b in all)
            if (b.PlayerInside)
            {
                @base = b;
                return ClientBaseState.Inside;
            }
        return ClientBaseState.Outside;
    }
}
