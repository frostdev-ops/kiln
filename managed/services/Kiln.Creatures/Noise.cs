// SPDX-License-Identifier: MIT
// Creatures.MakeNoise and CreatureRef.LastNoise (since 1.0, kiln#425): emit keen::ecs::NoiseEvent at a world position
// with range, optional source entity (copying EntityTagContainer tags), awareness (game default 0.1), and sneaking flag;
// read back an enemy01 creature's last heard noise from DynamicEnemy01BehaviorState.
using System.Globalization;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>The last noise an <c>enemy01</c> creature heard, read from its <c>DynamicEnemy01BehaviorState</c> via
/// <see cref="CreatureRef.LastNoise"/>. A snapshot of one read. Since 1.0.</summary>
public sealed record CreatureNoiseInfo
{
    /// <summary>The creature that heard the noise.</summary>
    public required EntityId Creature { get; init; }

    /// <summary>World position of the last noise this creature heard (<c>lastNoisePosition</c>), in metres.</summary>
    public required WorldPosition Position { get; init; }

    /// <summary>Position the creature turned or reacted to (<c>reactToNoisePosition</c>), or null when none is recorded.</summary>
    public WorldPosition? ReactPosition { get; init; }

    /// <summary>Who made the noise (<c>noiseEntityId</c>), or <see cref="EntityId.None"/> when anonymous, unset, or no
    /// longer in the world.</summary>
    public EntityId Source { get; init; }

    /// <summary>True when a noise is the most recent suspicious event recorded in <c>awarenessData</c> (false if a later
    /// attacker, hookshot, or call-for-help event superseded it).</summary>
    public bool IsLatestSuspicion { get; init; }

    private readonly string _name = "";

    /// <summary>Plain-English label for this heard noise (never null or empty).</summary>
    public string DisplayName
    {
        get => _name.Length > 0 ? _name : FormatName(Source, Position);
        init => _name = value ?? "";
    }

    internal static string FormatName(EntityId source, WorldPosition pos)
    {
        var where = string.Create(CultureInfo.InvariantCulture, $"({pos.X:0.#}, {pos.Y:0.#}, {pos.Z:0.#})");
        if (source.IsNone) return $"Noise at {where}";
        var (who, _) = ControlledTargetInfo.NameOf(source);
        return $"Noise from {who} at {where}";
    }
}

/// <summary>kiln.creatures' <c>make_noise</c> and <c>last_noise</c> rows (since 1.0, kiln#425), appended at offset 576.</summary>
internal static unsafe class NoiseNative
{
    public const uint FlagSneaking = 1u;
    public const uint OutHeard = 1u, OutLatestSuspicion = 2u, OutHasReactPos = 4u, OutSourceGone = 8u;

    /// <summary>KilnCreatureNoiseRequest (48 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Request
    {
        public uint Size;
        public uint Source;
        public double X, Y, Z;
        public float Range;
        public float Awareness;
        public uint Flags;
        public uint Reserved;
    }

    /// <summary>KilnCreatureLastNoise (72 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct LastNoiseOut
    {
        public uint Size;
        public uint Flags;
        public uint Source;
        public uint Reserved;
        public double PosX, PosY, PosZ;
        public double ReactX, ReactY, ReactZ;
        public long LastSuspiciousTime;
    }

    [StructLayout(LayoutKind.Explicit, Size = 592)]
    internal struct Table
    {
        [FieldOffset(0)] public ServiceHeader Header;
        [FieldOffset(576)] public delegate* unmanaged[Cdecl]<Request*, int> MakeNoise;
        [FieldOffset(584)] public delegate* unmanaged[Cdecl]<uint, LastNoiseOut*, int> LastNoise;
    }

    internal static Table* T
    {
        get
        {
            var t = (Table*)CreaturesNative.T;
            return t != null && t->Header.Size >= (uint)sizeof(Table) && t->MakeNoise != null && t->LastNoise != null ? t : null;
        }
    }
}

public static unsafe partial class Creatures
{
    /// <summary>The game's default awareness added by a noise event (0.1). Since 1.0.</summary>
    public const float DefaultNoiseAwareness = 0.1f;  // kiln-game-value: not a game value: caller-overridable API default awareness for MakeNoise

    private const double MaxNoiseCoordinate = 1_000_000.0;

    /// <summary>Emits a game noise event (<c>keen::ecs::NoiseEvent</c>) at <paramref name="position"/> audible up to
    /// <paramref name="range"/> metres (before each creature's <c>listenRangeFactor</c>, sleeping factor, and weather or
    /// sound occlusion). Enemies with hearing enabled (<c>enemy01</c>) and wildlife (<c>wildlife</c>) process it in the
    /// next simulation step: enemies that hear it raise awareness, update <see cref="CreatureRef.LastNoise"/>, and may
    /// turn to investigate (<see cref="EnemyState.ReactToNoise"/> / <see cref="StateCondition.NoiseHeard"/>). Values
    /// beyond the game's tested ranges (<paramref name="range"/> &gt; 50 m or <paramref name="awareness"/> &gt; 1.0)
    /// log one warning per world and still emit. Server world, tick thread. Since 1.0.</summary>
    /// <param name="position">World position of the noise in metres (finite, within +/- 1,000,000 m).</param>
    /// <param name="range">Audible range in metres (finite and greater than 0).</param>
    /// <param name="source">Optional entity credited with making the noise (<see cref="EntityId.None"/> = anonymous).
    /// When set, the entity's <c>EntityTagContainer</c> tags are copied into the event and the creature ignores noises
    /// from itself or the entity it is guarding.</param>
    /// <param name="awareness">Awareness added to listening enemies (finite, 0 or more; default
    /// <see cref="DefaultNoiseAwareness"/> = 0.1).</param>
    /// <param name="sneaking">True to set the game's <c>IsSneaking</c> noise flag.</param>
    /// <exception cref="ArgumentException">A coordinate is not finite or outside representable world bounds,
    /// <paramref name="range"/> is not finite or not greater than 0, or <paramref name="awareness"/> is not finite or
    /// negative.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <exception cref="KilnUnavailableException">kiln.creatures is missing, older than 1.0, or the noise event path is
    /// unavailable on this build (no active server world, <c>creatures.commands</c> / <c>kiln_creatures_noise</c>
    /// inactive, or <c>NoiseEvent</c> reflection missing).</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public static void MakeNoise(WorldPosition position, float range, EntityId source = default,
        float awareness = DefaultNoiseAwareness, bool sneaking = false)
    {
        if (!ModContext.TryCaller("Creatures.MakeNoise", out _)) return;
        _ = Tick("Creatures.MakeNoise");
        if (!ValidCoord(position.X) || !ValidCoord(position.Y) || !ValidCoord(position.Z))
            throw new ArgumentException($"Creatures.MakeNoise: position {position} must have finite coordinates within +/- {MaxNoiseCoordinate:0} m", nameof(position));
        if (!float.IsFinite(range) || range <= 0f)
            throw new ArgumentException($"Creatures.MakeNoise: range {range} must be a finite number greater than 0", nameof(range));
        if (!float.IsFinite(awareness) || awareness < 0f)
            throw new ArgumentException($"Creatures.MakeNoise: awareness {awareness} must be a finite number 0 or greater", nameof(awareness));
        var t = NoiseNative.T;
        if (t == null) throw CreaturesCaps.Older("Creatures.MakeNoise: this kiln.creatures is older than 1.0");
        var req = new NoiseNative.Request
        {
            Size = (uint)sizeof(NoiseNative.Request),
            Source = source.Value,
            X = position.X, Y = position.Y, Z = position.Z,
            Range = range,
            Awareness = awareness,
            Flags = sneaking ? NoiseNative.FlagSneaking : 0u,
            Reserved = 0u,
        };
        var rc = t->MakeNoise(&req);
        if (rc == CreaturesNative.Unavailable)
            throw CreaturesCaps.Off(CreaturesCaps.Service, "Creatures.MakeNoise: the noise event path is unavailable (no active server world, noise program inactive, or NoiseEvent reflection missing; kiln.log says why)");
        Check(rc, "make noise");

        static bool ValidCoord(double v) => double.IsFinite(v) && float.IsFinite((float)v) && Math.Abs(v) <= MaxNoiseCoordinate;
    }
}
