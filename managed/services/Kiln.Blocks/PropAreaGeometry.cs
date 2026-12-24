// SPDX-License-Identifier: MIT
// Pure geometry and breakable-template classification for opt-in area prop hitting (since 1.0).
using System.Buffers.Binary;
using System.Numerics;

namespace Kiln;

internal enum PropAreaKind : byte
{
    Circle = 0,
    Ring = 1,
    Cone = 2,
    Line = 3,
    Beam = 4,
}

/// <summary>Shape and hit metadata registered at compile time for an area that hits props (<c>HitProps != None</c>).</summary>
internal sealed record PropAreaSpec(
    PropAreaKind Kind,
    PropTargets Targets,
    float Radius,
    float Inner,
    float Angle,
    float Length,
    float Width,
    bool Across,
    bool Grounded,
    float MaxGroundOffset,
    byte Category,
    bool Physical,
    Knockback Push,
    Flinch Reaction)
{
    internal string Key => FormattableString.Invariant(
        $"{(int)Kind}:{(int)Targets}:{Radius:R}:{Inner:R}:{Angle:R}:{Length:R}:{Width:R}:{Across}:{Grounded}:{MaxGroundOffset:R}:{Category}:{Physical}:{(byte)Push}:{(ushort)Reaction}");

    /// <summary>Geometry identity alone (independent of damage category/physical/push/reaction) so multiple damage
    /// effects from the same area burst merge into one combined hit per prop per step.</summary>
    internal string ShapeKey => FormattableString.Invariant(
        $"{(int)Kind}:{(int)Targets}:{Radius:R}:{Inner:R}:{Angle:R}:{Length:R}:{Width:R}:{Across}:{Grounded}:{MaxGroundOffset:R}");
}

internal static class PropAreaGeometry
{
    /// <summary>Horizontal/radial footprint allowance around a prop's origin, in metres.</summary>
    internal const float PropMargin = 0.75f;

    /// <summary>Vertical height allowance above a prop's foot origin, in metres (props stand on their foot).</summary>
    internal const float TallMargin = 1.0f;

    /// <summary>Template components that disqualify a prop from area prop hitting regardless of <see cref="PropTargets"/>:
    /// creatures/traps/dummies (<c>Faction</c>, <c>DamageSusceptibility</c>), trees/ore (<c>MiningNode</c>),
    /// crop growth roots (<c>DynamicUpgrade</c>), Flame Altars (<c>BaseIdComponent</c>), and containers/storage chests,
    /// display racks and loot chests (<c>InventorySetup</c>, <c>Inventory</c>) so area spells cannot destroy player items.</summary>
    internal static readonly string[] AlwaysExcludedComponents =
        ["DamageSusceptibility", "Faction", "MiningNode", "DynamicUpgrade", "BaseIdComponent", "InventorySetup", "Inventory"];

    /// <summary>Template component marking crops and wild plants (left untouched under <see cref="PropTargets.Props"/>;
    /// included under <see cref="PropTargets.PropsAndPlants"/>).</summary>
    internal const string PlantComponent = "SpawnTime";

    /// <summary>Whether a template with the given component predicate is a breakable prop for <paramref name="targets"/>.</summary>
    internal static bool IsBreakableTemplate(Func<string, bool> hasComponent, PropTargets targets)
    {
        if (targets == PropTargets.None) return false;
        if (!hasComponent("Destructible")) return false;
        for (var i = 0; i < AlwaysExcludedComponents.Length; i++)
            if (hasComponent(AlwaysExcludedComponents[i])) return false;
        if (targets == PropTargets.Props && hasComponent(PlantComponent)) return false;
        return true;
    }

    internal static Quaternion SafeRotation(Quaternion q) =>
        float.IsFinite(q.X) && float.IsFinite(q.Y) && float.IsFinite(q.Z) && float.IsFinite(q.W) && q.LengthSquared() > 1e-6f
            ? Quaternion.Normalize(q)
            : Quaternion.Identity;

    /// <summary>Axis-aligned bounding box enclosing <paramref name="spec"/> placed at (<paramref name="origin"/>,
    /// <paramref name="rotation"/>), clamped to <see cref="Queries.MaxColliderExtent"/> per axis.</summary>
    internal static (WorldPosition Center, WorldPosition HalfExtents) BoundingBox(PropAreaSpec spec, WorldPosition origin, Quaternion rotation)
    {
        static double Clamp(double v) => Math.Clamp(double.IsFinite(v) ? v : 0, 0, Queries.MaxColliderExtent);
        var q = SafeRotation(rotation);
        var forward = Vector3.Transform(Vector3.UnitZ, q);
        var right = Vector3.Transform(Vector3.UnitX, q);

        switch (spec.Kind)
        {
            case PropAreaKind.Circle:
            case PropAreaKind.Ring:
            {
                var r = Clamp(spec.Radius + PropMargin);
                return (origin, new WorldPosition(r, Clamp(spec.Radius + PropMargin + TallMargin), r));
            }
            case PropAreaKind.Cone:
            {
                var reach = spec.Radius + PropMargin;
                if (spec.Angle > 180f)
                {
                    var r = Clamp(reach);
                    return (origin, new WorldPosition(r, Clamp(reach + TallMargin), r));
                }
                var halfLen = spec.Radius * 0.5;
                var center = new WorldPosition(origin.X + forward.X * halfLen, origin.Y + forward.Y * halfLen, origin.Z + forward.Z * halfLen);
                var side = spec.Radius * MathF.Sin(Math.Clamp(spec.Angle, 0f, 180f) * MathF.PI / 360f) + PropMargin;
                var hx = Clamp(Math.Abs(forward.X) * (halfLen + PropMargin) + side);
                var hy = Clamp(Math.Abs(forward.Y) * (halfLen + PropMargin) + side + TallMargin);
                var hz = Clamp(Math.Abs(forward.Z) * (halfLen + PropMargin) + side);
                return (center, new WorldPosition(hx, hy, hz));
            }
            case PropAreaKind.Beam:
            {
                var halfLen = spec.Radius * 0.5;
                var hw = spec.Width * 0.5 + PropMargin;
                var center = new WorldPosition(origin.X + forward.X * halfLen, origin.Y + forward.Y * halfLen, origin.Z + forward.Z * halfLen);
                var hx = Clamp(Math.Abs(forward.X) * (halfLen + PropMargin) + hw);
                var hy = Clamp(Math.Abs(forward.Y) * (halfLen + PropMargin) + hw + TallMargin);
                var hz = Clamp(Math.Abs(forward.Z) * (halfLen + PropMargin) + hw);
                return (center, new WorldPosition(hx, hy, hz));
            }
            case PropAreaKind.Line:
            {
                var hw = spec.Width * 0.5 + PropMargin;
                var verticalReach = spec.Grounded
                    ? Math.Min(spec.MaxGroundOffset > 0 ? spec.MaxGroundOffset : ZoneBlock.DefaultGroundOffset, ZoneLineTable.LongestReach) + hw + TallMargin
                    : hw + TallMargin;
                var halfLen = spec.Length * 0.5;
                var dir = spec.Across ? right : forward;
                var center = spec.Across
                    ? origin
                    : new WorldPosition(origin.X + dir.X * halfLen, origin.Y + dir.Y * halfLen, origin.Z + dir.Z * halfLen);
                var hx = Clamp(Math.Abs(dir.X) * (halfLen + PropMargin) + hw);
                var hy = Clamp(Math.Max(Math.Abs(dir.Y) * (halfLen + PropMargin) + hw + TallMargin, verticalReach));
                var hz = Clamp(Math.Abs(dir.Z) * (halfLen + PropMargin) + hw);
                return (center, new WorldPosition(hx, hy, hz));
            }
            default:
                return (origin, new WorldPosition(PropMargin, PropMargin + TallMargin, PropMargin));
        }
    }

    /// <summary>Whether a prop whose foot stands at <paramref name="propPos"/> is inside <paramref name="spec"/>
    /// placed at (<paramref name="origin"/>, <paramref name="rotation"/>).</summary>
    internal static bool Contains(PropAreaSpec spec, WorldPosition origin, Quaternion rotation, WorldPosition propPos,
        Func<Vector3, bool?>? groundedHit = null)
    {
        if (!double.IsFinite(propPos.X) || !double.IsFinite(propPos.Y) || !double.IsFinite(propPos.Z)) return false;

        if (spec.Kind == PropAreaKind.Line && spec.Grounded && groundedHit is not null)
        {
            var probe = new Vector3((float)propPos.X, (float)propPos.Y, (float)propPos.Z);
            if (groundedHit(probe) is { } onGround) return onGround;
        }

        // Measure to the nearest vertical point along the prop's standing height [foot, foot + TallMargin].
        var dx = (float)(propPos.X - origin.X);
        var low = (float)(propPos.Y - origin.Y);
        var dy = low > 0f ? low : MathF.Min(0f, low + TallMargin);
        var dz = (float)(propPos.Z - origin.Z);
        var rel = new Vector3(dx, dy, dz);
        var q = SafeRotation(rotation);

        switch (spec.Kind)
        {
            case PropAreaKind.Circle:
            {
                var r = spec.Radius + PropMargin;
                return rel.LengthSquared() <= r * r;
            }
            case PropAreaKind.Ring:
            {
                var outer = spec.Radius + PropMargin;
                if (rel.LengthSquared() > outer * outer) return false;
                var inner = MathF.Max(0f, spec.Inner - PropMargin);
                return dx * dx + dz * dz >= inner * inner;
            }
            case PropAreaKind.Cone:
            {
                var dist = rel.Length();
                if (dist > spec.Radius + PropMargin) return false;
                if (spec.Angle >= 360f || dist <= PropMargin) return true;
                var forward = Vector3.Normalize(Vector3.Transform(Vector3.UnitZ, q));
                var along = Vector3.Dot(rel, forward);
                var perp = MathF.Sqrt(MathF.Max(0f, dist * dist - along * along));
                var theta = MathF.Atan2(perp, along);
                var halfRad = Math.Clamp(spec.Angle, 0f, 360f) * MathF.PI / 360f;
                var angularSlack = MathF.Asin(MathF.Min(1f, PropMargin / dist));
                return theta <= halfRad + angularSlack;
            }
            case PropAreaKind.Beam:
            {
                var forward = Vector3.Normalize(Vector3.Transform(Vector3.UnitZ, q));
                var along = Vector3.Dot(rel, forward);
                if (along < -PropMargin || along > spec.Radius + PropMargin) return false;
                var clamped = Math.Clamp(along, 0f, spec.Radius);
                var perpSq = (rel - forward * clamped).LengthSquared();
                var hw = spec.Width * 0.5f + PropMargin;
                return perpSq <= hw * hw;
            }
            case PropAreaKind.Line:
            {
                var dir = Vector3.Normalize(Vector3.Transform(spec.Across ? Vector3.UnitX : Vector3.UnitZ, q));
                var tMin = spec.Across ? -spec.Length * 0.5f : 0f;
                var tMax = spec.Across ? spec.Length * 0.5f : spec.Length;
                var along = Vector3.Dot(rel, dir);
                if (along < tMin - PropMargin || along > tMax + PropMargin) return false;
                var clamped = Math.Clamp(along, tMin, tMax);
                var perpSq = (rel - dir * clamped).LengthSquared();
                var hw = spec.Width * 0.5f + PropMargin;
                return perpSq <= hw * hw;
            }
            default:
                return false;
        }
    }

    /// <summary>Combines two 52-byte <c>keen::impact::DamageSetup</c> payloads weighted by their attack modifiers into
    /// a single normalized (<c>attackMod = 1</c>) payload.</summary>
    internal static byte[] CombineDamage(ReadOnlySpan<byte> a, float modA, ReadOnlySpan<byte> b, float modB)
    {
        var result = new byte[52];
        for (var i = 0; i < 9; i++)
        {
            var va = BinaryPrimitives.ReadSingleLittleEndian(a[(i * 4)..]);
            var vb = BinaryPrimitives.ReadSingleLittleEndian(b[(i * 4)..]);
            BinaryPrimitives.WriteSingleLittleEndian(result.AsSpan(i * 4), va * modA + vb * modB);
        }
        for (var i = 9; i < 13; i++)
        {
            var va = BinaryPrimitives.ReadInt32LittleEndian(a[(i * 4)..]);
            var vb = BinaryPrimitives.ReadInt32LittleEndian(b[(i * 4)..]);
            var sum = Math.Clamp(Math.Round((double)va * modA + (double)vb * modB, MidpointRounding.AwayFromZero), int.MinValue, int.MaxValue);
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(i * 4), (int)sum);
        }
        return result;
    }
}
