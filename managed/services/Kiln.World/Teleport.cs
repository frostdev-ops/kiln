// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>Options for <see cref="Teleport"/>.</summary>
public sealed record TeleportOptions
{
    /// <summary>The defaults: no ground search, the orientation is kept, no replication checkpoint.</summary>
    public static readonly TeleportOptions Default = new();

    /// <summary>The game's ground search: the nearest walkable spot within about 10 m (up or down) of the target.
    /// When none is found the entity lands exactly on the target (<see cref="TeleportFlags.RawTarget"/>).</summary>
    public bool FindGround { get; init; }

    /// <summary>Face this heading (degrees about +Y) on arrival; null keeps the current orientation.</summary>
    public double? YawDegrees { get; init; }

    /// <summary>Players: also set a replication checkpoint, as the game's fast travel does (for long moves).</summary>
    public bool Checkpoint { get; init; }

    /// <summary>Land exactly on the target: no ground search (<see cref="FindGround"/> is ignored), nothing beside the
    /// target (<see cref="Teleport.ToEntity"/>'s offset), and no landing pad of a spawn point
    /// (<see cref="Teleport.ToSpawnPoint"/> goes to the point itself). Since 1.0.</summary>
    public bool Exact { get; init; }

    /// <summary>The entity is moved only once the destination is loaded on the server, so that it is never put into
    /// unloaded ground. Without <see cref="Teleport.CanWaitForGround"/> the teleport is refused. The wait has a limit
    /// (<see cref="GroundWait"/>) and an end (<see cref="OnGroundTimeout"/>). Since 1.0.</summary>
    public bool WaitForGround { get; init; }

    /// <summary>With <see cref="WaitForGround"/>: the longest wait, from 1 ms. Null: 10 s. Above 60 s the log gets a line. Since
    /// 1.0.</summary>
    public TimeSpan? GroundWait { get; init; }

    /// <summary>With <see cref="WaitForGround"/>: what happens when the destination has not loaded in time. Since
    /// 1.0.</summary>
    public TeleportGroundTimeout OnGroundTimeout { get; init; }
}

/// <summary>What happens to a waiting traveller whose destination has not loaded in time. Since 1.0.</summary>
public enum TeleportGroundTimeout
{
    /// <summary>They stay where they are, and the travel fails.</summary>
    Stay = 0,
    /// <summary>The game moves them as it would have without the wait.</summary>
    Land = 1,
}

/// <summary>How a teleport ended.</summary>
public enum TeleportStatus
{
    /// <summary>Not moved: refused when checked, or given up (see <see cref="TeleportResult.Reason"/>).</summary>
    Failed = 0,
    /// <summary>Moved: <see cref="TeleportResult.Position"/> is where the entity is now.</summary>
    Moved = 1,
}

/// <summary>What was different about how a teleport ended; combine with the bitwise or.</summary>
[Flags]
public enum TeleportFlags
{
    /// <summary>Nothing out of the ordinary.</summary>
    None = 0,
    /// <summary>Ended more than 1 m from the target (25 m when aiming at a spawn point).</summary>
    OffTarget = 0x01,
    /// <summary>FindGround found no walkable spot: the entity stands exactly at the target.</summary>
    RawTarget = 0x02,
    /// <summary>Failed after 10 s without a move; the stuck Teleport component was removed.</summary>
    TimedOut = 0x04,
    /// <summary>Failed: the destination did not load within <see cref="TeleportOptions.GroundWait"/>; nothing moved.
    /// Since 1.0.</summary>
    NotLoaded = 0x08,
}

/// <summary>Outcome of one teleport.</summary>
/// <param name="Status">Whether the entity was moved.</param>
/// <param name="Entity">The entity that was asked to move.</param>
/// <param name="Position">Where the entity is now (when <see cref="TeleportStatus.Failed"/>: its last known position,
/// or 0).</param>
/// <param name="Target">The position that was asked for.</param>
/// <param name="Distance">Metres between <paramref name="Position"/> and <paramref name="Target"/>.</param>
/// <param name="Flags">What was different about how it ended.</param>
/// <param name="Steps">Simulation steps from the request to this result.</param>
/// <param name="Reason">When <see cref="TeleportStatus.Failed"/>: why, in words; otherwise "".</param>
public sealed record TeleportResult(TeleportStatus Status, EntityId Entity, WorldPosition Position, WorldPosition Target,
    double Distance, TeleportFlags Flags, int Steps, string Reason) : IKilnResult
{
    /// <summary>True when the entity was moved (<see cref="Status"/> is <see cref="TeleportStatus.Moved"/>).</summary>
    public bool Moved => Status == TeleportStatus.Moved;

    /// <summary>The entity was moved: <see cref="Moved"/> (the contract's name for it).</summary>
    public bool Ok => Moved;

    // IKilnResult's reason is null when the entity was moved; this record's own Reason keeps its text.
    string? IKilnResult.Reason => Moved ? null : Reason;
    /// <summary>A one-line description: where the entity was moved to and how close it got, or why it was not
    /// moved.</summary>
    public override string ToString() => Moved
        ? $"moved {Entity} to {Position} ({Distance:F2} m from {Target}, {Steps} steps{(Flags != 0 ? ", " + Flags : "")})"
        : $"{Entity} not moved: {Reason}";
}

/// <summary>
/// Moves entities the way the game's own fast travel does (the engine's Teleport component): players, villagers,
/// animals and creatures. The move happens 2-3 server steps after the call (longer while FindGround waits for the
/// destination to load); the task completes on the tick thread.
/// </summary>
/// <remarks>Refused (a Failed result, no exception): props/chests/altars (no TeleportCount), dead entities, an entity
/// with a teleport already in flight. Enemies moved far from every player are removed by the game shortly after.</remarks>
[ServerOnly]
public static unsafe partial class Teleport
{
    private sealed class Pending
    {
        public required TaskCompletionSource<TeleportResult> Source;
        public required ModContext? Mod;
        public ulong NativeId;
        public EntityId Entity;
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<long, Pending> PendingById = new();
    private static readonly Dictionary<ModContext, HashSet<long>> ByMod = new();
    private static long _nextCookie;

    /// <summary>True when teleport works on this build and the server world is running.</summary>
    public static bool Available => WorldNative.T != null && World.Status.Teleport;

    /// <summary>True when <see cref="TeleportOptions.WaitForGround"/>, <see cref="TeleportCastOptions.WaitForGround"/>
    /// and <c>PlayerRules.TravelWaitForGround</c> work on this game build. Since 1.0.</summary>
    public static bool CanWaitForGround => (TravelNative.Parts & TravelNative.WaitPart) != 0;

    internal const string NoGroundWait = "waiting for the ground doesn't work on this game build or in this Kiln (world.teleport_wait)";

    private static int _longWaitSaid;

    // The wait's limit in milliseconds: 0 for the default.
    internal static uint GroundWaitMs(TimeSpan? wait, string parameter)
    {
        if (wait is not { } w) return 0;
        if (w < TimeSpan.FromMilliseconds(1)) throw new ArgumentOutOfRangeException(parameter, w, "a wait for the ground is 1 ms or longer");
        if (w > TimeSpan.FromSeconds(60) && Interlocked.Exchange(ref _longWaitSaid, 1) == 0)
            Backend.Current.Log(0, LogLevel.Warn, $"kiln.world: a teleport waits up to {w.TotalSeconds:0} s for its destination " +
                "(GroundWait): a place that never loads keeps it open that long (said once)");
        return (uint)Math.Min(w.TotalMilliseconds, uint.MaxValue);
    }

    /// <summary>Teleports <paramref name="entity"/> to <paramref name="target"/> (metres).</summary>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // 1.0 reads the calling assembly of a late call
    public static Task<TeleportResult> To(EntityId entity, WorldPosition target, TeleportOptions? options = null)
    {
        var late = ModContext.LateNow ? ModContext.LateFromMod("Teleport.To", Assembly.GetCallingAssembly()) : null;
        if (late == true) return Unloaded(entity, target);
        return Start(entity, target, EntityId.None, options ?? TeleportOptions.Default, late is not null);
    }

    /// <summary>Teleports <paramref name="entity"/> onto a landing pad of a spawn point (an entity with
    /// PlayerSpawnPoint: flame altar, spire), as when respawning there. With <see cref="TeleportOptions.Exact"/> to the
    /// spawn point's own position instead.</summary>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static Task<TeleportResult> ToSpawnPoint(EntityId entity, EntityId spawnPoint, TeleportOptions? options = null)
    {
        var late = ModContext.LateNow ? ModContext.LateFromMod("Teleport.ToSpawnPoint", Assembly.GetCallingAssembly()) : null;
        if (late == true) return Unloaded(entity, default);
        var o = options ?? TeleportOptions.Default;
        if (!o.Exact) return Start(entity, default, spawnPoint, o, late is not null);
        Services.RequireTickThread("Teleport.ToSpawnPoint");
        if (!World.TryGetPosition(spawnPoint, out var p))
            return Task.FromResult(Fail(entity, default, $"spawn point {spawnPoint} has no position"));
        return Start(entity, p, EntityId.None, o, late is not null);
    }

    /// <summary>Teleports <paramref name="entity"/> next to <paramref name="target"/> (e.g. a player to another player):
    /// <paramref name="offset"/> metres beside it along +X, with the ground search on unless options say otherwise. With
    /// <see cref="TeleportOptions.Exact"/> onto the entity's own position: the offset is not used.</summary>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static Task<TeleportResult> ToEntity(EntityId entity, EntityId target, double offset = 1.5,
        TeleportOptions? options = null)
    {
        var late = ModContext.LateNow ? ModContext.LateFromMod("Teleport.ToEntity", Assembly.GetCallingAssembly()) : null;
        if (late == true) return Unloaded(entity, default);
        Services.RequireTickThread("Teleport.ToEntity");
        if (!World.TryGetPosition(target, out var p))
            return Task.FromResult(Fail(entity, default, $"target entity {target} has no position"));
        return Start(entity, options is { Exact: true } ? p : p with { X = p.X + offset }, EntityId.None,
            options ?? new TeleportOptions { FindGround = true }, late is not null);
    }

    // retired: the retired instance's own call, which makes every check and then moves nobody
    private static Task<TeleportResult> Start(EntityId entity, WorldPosition target, EntityId spawnPoint, TeleportOptions o, bool retired)
    {
        var t = WorldNative.Require("Teleport");
        Services.RequireTickThread("Teleport");
        if (entity.IsNone) return Task.FromResult(Fail(entity, target, "no entity"));
        var waitMs = o.WaitForGround ? GroundWaitMs(o.GroundWait, "options") : 0;
        if (retired) return Unloaded(entity, target);
        if (o.WaitForGround && !CanWaitForGround) return Task.FromResult(Fail(entity, target, NoGroundWait));
        var mod = ModContext.CurrentMod;
        var cookie = Interlocked.Increment(ref _nextCookie);
        var pending = new Pending
        {
            Source = new TaskCompletionSource<TeleportResult>(TaskCreationOptions.RunContinuationsAsynchronously),
            Mod = mod,
            Entity = entity,
        };
        WorldNative.TeleportRequest req;
        req.Size = (uint)sizeof(WorldNative.TeleportRequest);
        req.Entity = entity.Value;
        req.Target = new WorldNative.Vec3 { X = target.X, Y = target.Y, Z = target.Z };
        req.YawDeg = (float)(o.YawDegrees ?? 0);
        req.SpawnPoint = spawnPoint.Value;
        req.Flags = (o.FindGround && !o.Exact ? 1u : 0) | (o.YawDegrees.HasValue ? 2u : 0) | (o.Checkpoint ? 4u : 0) |
                    (o.WaitForGround ? 8u : 0) | (o.WaitForGround && o.OnGroundTimeout == TeleportGroundTimeout.Land ? 16u : 0);
        req.WaitMs = waitMs;
        req.Callback = &OnResult;
        req.User = (void*)cookie;
        lock (Gate)
        {
            PendingById[cookie] = pending;  // before the call: the callback never runs synchronously, but be safe
            if (mod is not null)
            {
                // a gone mod is on the thread only for a Kiln service's teleport in its cleanup: that one is not tracked
                if (!ByMod.TryGetValue(mod, out var set) && mod.TryOnRetiring(() => Retire(mod))) ByMod[mod] = set = new HashSet<long>();
                set?.Add(cookie);
            }
        }
        ulong id = 0;
        var rc = t->Teleport(Services.CallerOwner, &req, &id);
        if (rc != WorldNative.Ok)
        {
            Forget(cookie);
            return Task.FromResult(Fail(entity, target, WorldNative.Describe(rc)));
        }
        pending.NativeId = id;
        return pending.Source.Task;
    }

    private static Task<TeleportResult> Unloaded(EntityId e, WorldPosition target) =>
        Task.FromResult(Fail(e, target, "the calling mod has unloaded"));

    private static TeleportResult Fail(EntityId e, WorldPosition target, string reason) =>
        new(TeleportStatus.Failed, e, default, target, 0, TeleportFlags.None, 0, reason);

    private static Pending? Forget(long cookie)
    {
        lock (Gate)
        {
            if (!PendingById.Remove(cookie, out var p)) return null;
            if (p.Mod is not null && ByMod.TryGetValue(p.Mod, out var set)) set.Remove(cookie);
            return p;
        }
    }

    // The mod unloads: drop its pending requests (and the continuations that point into its load context).
    private static void Retire(ModContext mod)
    {
        List<Pending> drop = [];
        lock (Gate)
        {
            if (!ByMod.Remove(mod, out var set)) return;
            foreach (var c in set)
                if (PendingById.Remove(c, out var p)) drop.Add(p);
        }
        var t = WorldNative.T;
        foreach (var p in drop)
        {
            if (t != null && p.NativeId != 0) t->TeleportCancel(p.NativeId);
            p.Source.TrySetCanceled();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnResult(WorldNative.TeleportResult* r, void* user)
    {
        try
        {
            var p = Forget((long)user);
            if (p is null) return;
            var result = new TeleportResult((TeleportStatus)r->Status, new EntityId(r->Entity),
                new WorldPosition(r->Position.X, r->Position.Y, r->Position.Z),
                new WorldPosition(r->Target.X, r->Target.Y, r->Target.Z), r->Distance, (TeleportFlags)r->Flags,
                (int)r->Steps, r->Reason.ToString());
            p.Source.TrySetResult(result);
        }
        catch
        {
            // never let an exception cross back into native code
        }
    }
}
