// SPDX-License-Identifier: MIT
// Broad-phase collider and prop proximity queries (since 1.0): bounded by the overlapping registered colliders in
// ecs::ColliderSystem (kiln.queries colliders_by, offset 224) rather than scanning every loaded entity in the world.
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe partial class QueriesNative
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct CollidersTail
    {
        public UsageTail Previous;
        public delegate* unmanaged[Cdecl]<ulong, EntityRequest*, uint*, uint, EntityResult*, int> CollidersBy;
    }

    internal static CollidersTail* Colliders
    {
        get
        {
            var t = (CollidersTail*)T;
            return t != null && ((Table*)t)->Header.Size >= (uint)sizeof(CollidersTail) && t->CollidersBy != null ? t : null;
        }
    }
}

public static unsafe partial class Queries
{
    /// <summary>The largest radius or half-extent, in metres, accepted by <see cref="CollidersInSphere"/>,
    /// <see cref="CollidersInBox"/>, <see cref="PropsInSphere"/> and <see cref="PropsInBox"/>. Since 1.0.</summary>
    public const double MaxColliderExtent = 256.0;

    private const int MaxParentHops = 4;

    /// <summary>The entities with a registered collider overlapping the closed axis-aligned box around
    /// <paramref name="center"/> reaching <paramref name="halfExtents"/> along each world axis, nearest origin first.
    /// Queries the game's broad-phase physics scene (<c>ecs::ColliderSystem</c>), so its cost is bounded by the
    /// overlapping colliders rather than every loaded entity in the world. World and terrain contacts are omitted, and
    /// multi-collider entities appear once. Entities in unstreamed chunks or with no registered collider are not
    /// returned. The returned list is a snapshot of one read; if an entity dies while iterating, check
    /// <see cref="World.Exists"/> before acting on it. A late call after mod unload returns <c>Ok = false</c>,
    /// <c>OwnerRetired</c> without throwing. Tick thread, server world. Since 1.0.</summary>
    /// <exception cref="ArgumentException">A coordinate is not finite, a half extent is below 0 or above
    /// <see cref="MaxColliderExtent"/>, or <paramref name="max"/> is not 1 to <see cref="MaxEntities"/>.</exception>
    /// <exception cref="KilnUnavailableException"><c>queries.collider_volume</c> is off, or kiln.queries is older than 1.0.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or inside a world program's update, a wrap
    /// stage or a game system hook.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability("queries.collider_volume")]
    public static EntityQueryResult CollidersInBox(WorldPosition center, WorldPosition halfExtents, EntityId exclude = default, int max = MaxEntities)
    {
        const string api = "Queries.CollidersInBox";
        if (!ModContext.TryCaller(api, out _)) return LateColliderResult;
        if (!RayRules.Finite(halfExtents) || halfExtents.X < 0 || halfExtents.Y < 0 || halfExtents.Z < 0 ||
            halfExtents.X > MaxColliderExtent || halfExtents.Y > MaxColliderExtent || halfExtents.Z > MaxColliderExtent)
            throw new ArgumentException($"{api}: half extents {halfExtents} must be finite numbers from 0 to {MaxColliderExtent}", nameof(halfExtents));
        return ColliderOverlap(
            new QueriesNative.EntityRequest { Shape = QueriesNative.Box, Center = new(center), HalfExtents = new(halfExtents), Exclude = exclude.Value },
            center, max, api);
    }

    /// <summary>The entities with a registered collider whose origin is at most <paramref name="radius"/> metres from
    /// <paramref name="center"/>, nearest first. Queries the sphere's enclosing box in the game's broad-phase physics
    /// scene (<c>ecs::ColliderSystem</c>) and filters only the overlapping candidates by distance, so its cost is
    /// bounded by nearby colliders rather than every loaded entity in the world. For collider-extent overlap regardless
    /// of origin position (such as large furniture whose edge reaches the area), use <see cref="CollidersInBox"/>.
    /// The returned list is a snapshot of one read; if an entity dies while iterating, check <see cref="World.Exists"/>
    /// before acting on it. A late call after mod unload returns <c>Ok = false</c>, <c>OwnerRetired</c> without
    /// throwing. Tick thread, server world. Since 1.0.</summary>
    /// <exception cref="ArgumentException">A number is not finite, <paramref name="radius"/> is below 0 or above
    /// <see cref="MaxColliderExtent"/>, or <paramref name="max"/> is not 1 to <see cref="MaxEntities"/>.</exception>
    /// <exception cref="KilnUnavailableException"><c>queries.collider_volume</c> is off, or kiln.queries is older than 1.0.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or inside a world program's update, a wrap
    /// stage or a game system hook.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability("queries.collider_volume")]
    public static EntityQueryResult CollidersInSphere(WorldPosition center, double radius, EntityId exclude = default, int max = MaxEntities)
    {
        const string api = "Queries.CollidersInSphere";
        if (!ModContext.TryCaller(api, out _)) return LateColliderResult;
        if (!double.IsFinite(radius) || radius < 0 || radius > MaxColliderExtent)
            throw new ArgumentException($"{api}: radius {radius} must be a finite number from 0 to {MaxColliderExtent}", nameof(radius));
        return ColliderOverlap(
            new QueriesNative.EntityRequest { Shape = QueriesNative.Sphere, Center = new(center), Radius = radius, Exclude = exclude.Value },
            center, max, api);
    }

    /// <summary>Props with a registered collider overlapping the closed axis-aligned box around
    /// <paramref name="center"/> reaching <paramref name="halfExtents"/> along each world axis, nearest first. Uses the
    /// game's broad-phase physics scene (<see cref="CollidersInBox"/>) and omits players, creatures, NPCs, pickups and
    /// factioned entities (traps, nests, training dummies), resolving multi-part collider hits to their root prop once.
    /// Cost is bounded by overlapping colliders rather than every loaded entity. The returned list is a snapshot of one
    /// read; if an entity dies while iterating, check <see cref="World.Exists"/> before acting on it. A late call after
    /// mod unload returns <c>Ok = false</c>, <c>OwnerRetired</c> without throwing. Tick thread, server world. Since 1.0.</summary>
    /// <exception cref="ArgumentException">A coordinate is not finite, a half extent is below 0 or above
    /// <see cref="MaxColliderExtent"/>, or <paramref name="max"/> is not 1 to <see cref="MaxEntities"/>.</exception>
    /// <exception cref="KilnUnavailableException"><c>queries.collider_volume</c> is off, or kiln.queries is older than 1.0.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or inside a world program's update, a wrap
    /// stage or a game system hook.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability("queries.collider_volume")]
    public static EntityQueryResult PropsInBox(WorldPosition center, WorldPosition halfExtents, EntityId exclude = default, int max = MaxEntities)
    {
        const string api = "Queries.PropsInBox";
        if (!ModContext.TryCaller(api, out _)) return LateColliderResult;
        if (!RayRules.Finite(halfExtents) || halfExtents.X < 0 || halfExtents.Y < 0 || halfExtents.Z < 0 ||
            halfExtents.X > MaxColliderExtent || halfExtents.Y > MaxColliderExtent || halfExtents.Z > MaxColliderExtent)
            throw new ArgumentException($"{api}: half extents {halfExtents} must be finite numbers from 0 to {MaxColliderExtent}", nameof(halfExtents));
        if (max is < 1 or > MaxEntities)
            throw new ArgumentException($"{api}: max {max} is not 1 to {MaxEntities}", nameof(max));
        var raw = ColliderOverlap(
            new QueriesNative.EntityRequest { Shape = QueriesNative.Box, Center = new(center), HalfExtents = new(halfExtents), Exclude = exclude.Value },
            center, MaxEntities, api);
        return FilterProps(raw, exclude, max);
    }

    /// <summary>Props with a registered collider whose origin is at most <paramref name="radius"/> metres from
    /// <paramref name="center"/>, nearest first. Uses the game's broad-phase physics scene
    /// (<see cref="CollidersInSphere"/>) and omits players, creatures, NPCs, pickups and factioned entities (traps,
    /// nests, training dummies), resolving multi-part collider hits to their root prop once. Cost is bounded by nearby
    /// colliders rather than every loaded entity. The returned list is a snapshot of one read; if an entity dies while
    /// iterating, check <see cref="World.Exists"/> before acting on it. A late call after mod unload returns
    /// <c>Ok = false</c>, <c>OwnerRetired</c> without throwing. Tick thread, server world. Since 1.0.</summary>
    /// <exception cref="ArgumentException">A number is not finite, <paramref name="radius"/> is below 0 or above
    /// <see cref="MaxColliderExtent"/>, or <paramref name="max"/> is not 1 to <see cref="MaxEntities"/>.</exception>
    /// <exception cref="KilnUnavailableException"><c>queries.collider_volume</c> is off, or kiln.queries is older than 1.0.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or inside a world program's update, a wrap
    /// stage or a game system hook.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability("queries.collider_volume")]
    public static EntityQueryResult PropsInSphere(WorldPosition center, double radius, EntityId exclude = default, int max = MaxEntities)
    {
        const string api = "Queries.PropsInSphere";
        if (!ModContext.TryCaller(api, out _)) return LateColliderResult;
        if (!double.IsFinite(radius) || radius < 0 || radius > MaxColliderExtent)
            throw new ArgumentException($"{api}: radius {radius} must be a finite number from 0 to {MaxColliderExtent}", nameof(radius));
        if (max is < 1 or > MaxEntities)
            throw new ArgumentException($"{api}: max {max} is not 1 to {MaxEntities}", nameof(max));
        var raw = ColliderOverlap(
            new QueriesNative.EntityRequest { Shape = QueriesNative.Sphere, Center = new(center), Radius = radius, Exclude = exclude.Value },
            center, MaxEntities, api);
        return FilterProps(raw, exclude, max);
    }

    private static EntityQueryResult LateColliderResult => new(false, "OwnerRetired", [], 0, false);

    private static EntityQueryResult ColliderOverlap(QueriesNative.EntityRequest request, WorldPosition center, int max, string api)
    {
        Services.RequireTickThread(api);
        if (!RayRules.Finite(center)) throw new ArgumentException($"{api}: centre {center} is not finite", nameof(center));
        if (max is < 1 or > MaxEntities) throw new ArgumentException($"{api}: max {max} is not 1 to {MaxEntities}", nameof(max));
        QueriesCaps.Require(QueriesCaps.ColliderVolume);
        var table = QueriesNative.Colliders;
        if (table == null) throw QueriesCaps.Off(QueriesCaps.ColliderVolume);
        request.Size = (uint)sizeof(QueriesNative.EntityRequest);
        var result = new QueriesNative.EntityResult { Size = (uint)sizeof(QueriesNative.EntityResult) };
        var ids = new uint[max];
        int rc;
        fixed (uint* p = ids)
            rc = table->CollidersBy(Services.CallerOwner, &request, p, (uint)max, &result);
        switch (rc)
        {
            case QueriesNative.Ok: break;
            case QueriesNative.InvalidArgument: throw new ArgumentException($"{api}: kiln.queries refused the shape");
            case QueriesNative.WrongThread: throw WrongThread(api, result.Reason);
            case QueriesNative.Unavailable: throw QueriesCaps.Off(QueriesCaps.ColliderVolume);
            default: throw new InvalidOperationException($"{api}: kiln.queries failed ({rc})");
        }
        if (result.Ok == 0) return new EntityQueryResult(false, Reason(result.Reason), [], 0, false);
        var written = (int)Math.Min(result.Written, (uint)max);
        var list = new EntityId[written];
        for (var i = 0; i < written; i++) list[i] = new EntityId(ids[i]);
        // When Ok == 1, a non-empty native Reason (ColliderBufferTruncated) signals broad-phase scratch overflow.
        var truncated = result.Total > result.Written || result.Reason.Len > 0;
        return new EntityQueryResult(true, null, list, (int)result.Total, truncated);
    }

    private static EntityQueryResult FilterProps(EntityQueryResult raw, EntityId exclude, int max)
    {
        if (!raw.Ok) return raw;
        if (raw.Entities.Count == 0) return new EntityQueryResult(true, null, [], 0, raw.Truncated);
        var seen = new HashSet<EntityId>();
        var list = new List<EntityId>(Math.Min(raw.Entities.Count, max));
        var total = 0;
        for (var i = 0; i < raw.Entities.Count; i++)
        {
            var e = raw.Entities[i];
            if (e.IsNone || e.IsPlayer || e == exclude) continue;
            EntityInfo? info = null;
            try { info = Spawn.Inspect(e); }
            catch (Exception ex) when (ex is KilnUnavailableException or InvalidOperationException or NotSupportedException) { }
            var skip = false;
            for (var hop = 0; hop < MaxParentHops && info is { Parent.IsNone: false }; hop++)
            {
                var parent = info.Parent;
                if (parent == e) break;
                if (parent.IsPlayer || parent == exclude) { skip = true; break; }
                e = parent;
                try { info = Spawn.Inspect(e); }
                catch (Exception ex) when (ex is KilnUnavailableException or InvalidOperationException or NotSupportedException) { info = null; break; }
            }
            if (skip) continue;
            if (!seen.Add(e)) continue;
            if (info?.Template is { } tpl && Spawn.Template(tpl) is { Kind: TemplateKind.Creature or TemplateKind.Npc or TemplateKind.Pickup })
                continue;
            if (World.Has(e, "Movement") || World.Has(e, "Faction")) continue;
            total++;
            if (list.Count < max) list.Add(e);
        }
        return new EntityQueryResult(true, null, list, total, total > list.Count || raw.Truncated);
    }
}
