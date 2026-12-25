// SPDX-License-Identifier: MIT
// Teleport's casts (since 1.0): a player does the game's own travel action toward a place a mod chose, and every travel,
// the game's own too, can be followed, sent elsewhere and stopped (kiln.world.travel's casts). Embervale Teleport and Town
// Portals (Greeneye0, MIT) showed how a character is made to travel.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>Where a travel action (<see cref="TeleportCast"/>) is. Since 1.0.</summary>
public enum TeleportCastState
{
    /// <summary>Asked for; the game has not started it yet.</summary>
    Waiting = 1,
    /// <summary>The character plays the travel action.</summary>
    Casting = 2,
    /// <summary>The game moves the player in its next step: the last moment to change the target or to cancel.</summary>
    Landing = 3,
    /// <summary>The player was moved.</summary>
    Arrived = 4,
    /// <summary>Over without a move; <see cref="TeleportCast.End"/> says why.</summary>
    Canceled = 5,
}

/// <summary>Why a travel action ended without a move. Since 1.0.</summary>
public enum TeleportCastEnd
{
    /// <summary>It has not ended that way: it runs, or the player arrived.</summary>
    None = 0,
    /// <summary>The game would not start it: the character was busy, or a travel rule refused it
    /// (<see cref="TeleportCast.Refused"/>).</summary>
    Refused = 1,
    /// <summary>A mod stopped it: <see cref="TeleportCast.Cancel"/>, a cast that replaced it, or its mod unloaded.</summary>
    ByMod = 2,
    /// <summary>The game broke it off, and the player lost health meanwhile.</summary>
    Hit = 3,
    /// <summary>The game broke it off, and the player moved.</summary>
    Moved = 4,
    /// <summary>The game broke it off for no reason Kiln could see.</summary>
    Interrupted = 5,
    /// <summary>The player died.</summary>
    Died = 6,
    /// <summary>The player left the game.</summary>
    Left = 7,
    /// <summary>The player got on a creature.</summary>
    Mounted = 8,
    /// <summary>The server world stopped.</summary>
    Stopped = 9,
    /// <summary>It never started: the player already had a travel action running (see
    /// <see cref="TeleportCastOptions.Replace"/>).</summary>
    Busy = 10,
    /// <summary>With <see cref="TeleportCastOptions.WaitForGround"/>: the destination did not load in time, and the
    /// player stayed.</summary>
    NotLoaded = 11,
}

/// <summary>Options for <see cref="Teleport.Cast"/>. Since 1.0.</summary>
public sealed record TeleportCastOptions
{
    /// <summary>The defaults: a running cast is left alone, the game's travel rules don't apply, the player lands at the
    /// target and keeps their heading.</summary>
    public static readonly TeleportCastOptions Default = new();

    /// <summary>A travel action the player already has goes to this cast's target instead. Without it the new cast is
    /// refused (<see cref="TeleportCastEnd.Busy"/>).</summary>
    public bool Replace { get; init; }

    /// <summary>The game may refuse the cast as it refuses a travel from the map (in the Shroud, falling, under water).
    /// The player's own travel rules count. Off: the cast starts there too. On or off, a player who glides or has fallen
    /// for a while starts none without <c>PlayerRules.TravelWhileGliding</c> or <c>TravelWhileFalling</c>
    /// (<see cref="TeleportCast.Refused"/> says so).</summary>
    public bool RespectTravelRules { get; init; }

    /// <summary>The game's ground search near the target.</summary>
    public bool FindGround { get; init; }

    /// <summary>Face this heading (degrees about +Y) on arrival; null keeps the one the game gives.</summary>
    public double? YawDegrees { get; init; }

    /// <summary>After the travel action the player is moved only once the destination is loaded on the server. Without
    /// <see cref="Teleport.CanWaitForGround"/> the cast is refused.</summary>
    public bool WaitForGround { get; init; }

    /// <summary>With <see cref="WaitForGround"/>: the longest wait, as <see cref="TeleportOptions.GroundWait"/>. Null: 10 s.</summary>
    public TimeSpan? GroundWait { get; init; }

    /// <summary>With <see cref="WaitForGround"/>: what happens when the destination has not loaded in time.</summary>
    public TeleportGroundTimeout OnGroundTimeout { get; init; }
}

/// <summary>One travel action of one player: what the game does when a player travels from the map or an altar. Made by
/// <see cref="Teleport.Cast"/>, or met in a <see cref="TeleportCastEvent"/>. A player has one at a time. Since 1.0.</summary>
public sealed class TeleportCast
{
    private readonly record struct Snapshot(TeleportCastState State, TeleportCastEnd End, TravelRefusals Refused,
        WorldPosition? Target, WorldPosition From);

    private readonly object _lock = new();
    private readonly TaskCompletionSource<TeleportCast> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Snapshot _now;

    internal readonly ulong Id;  // 0: never started

    internal TeleportCast(ulong id, EntityId player, bool fromGame, TeleportCastState state, WorldPosition? target,
        TeleportCastEnd end = TeleportCastEnd.None, string reason = "")
    {
        Id = id;
        Player = player;
        FromGame = fromGame;
        Reason = reason;
        _now = new Snapshot(state, end, TravelRefusals.None, target, default);
        if (Over(state)) _done.TrySetResult(this);
    }

    private static bool Over(TeleportCastState s) => s is TeleportCastState.Arrived or TeleportCastState.Canceled;

    internal static TeleportCast NotStarted(EntityId player, WorldPosition target, TeleportCastEnd end, string reason) =>
        new(0, player, false, TeleportCastState.Canceled, target, end, reason);

    /// <summary>The player who travels.</summary>
    public EntityId Player { get; }

    /// <summary>True for the game's own travel (the map, an altar), false for one asked for with
    /// <see cref="Teleport.Cast"/>.</summary>
    public bool FromGame { get; }

    /// <summary>For a cast that never started: why, in words. Otherwise "".</summary>
    public string Reason { get; }

    /// <summary>Where it is now.</summary>
    public TeleportCastState State => Read().State;

    /// <summary>Why it ended without a move.</summary>
    public TeleportCastEnd End => Read().End;

    /// <summary>With <see cref="TeleportCastEnd.Refused"/>: what refused it, a travel rule of the game or the glide or fall
    /// the character was in (<see cref="TravelRefusals.None"/>: it was busy with something else).</summary>
    public TravelRefusals Refused => Read().Refused;

    /// <summary>Where it goes. Null for a travel of the game whose target is not known yet (known from
    /// <see cref="TeleportCastState.Landing"/>).</summary>
    public WorldPosition? Target => Read().Target;

    /// <summary>Where the player stood when it started (0 while <see cref="TeleportCastState.Waiting"/>).</summary>
    public WorldPosition From => Read().From;

    /// <summary>True until the player arrived or it was canceled.</summary>
    public bool Running => !Over(Read().State);

    /// <summary>Completes with this cast when the player arrived or it was canceled.</summary>
    public Task<TeleportCast> Completion => _done.Task;

    /// <summary>Sends the travel somewhere else, the game's own too. False when it is over, or the target is no place in
    /// the world.</summary>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // 1.0 reads the calling assembly of a late call
    public unsafe bool SetTarget(WorldPosition target)
    {
        var late = ModContext.LateNow ? ModContext.LateFromMod("TeleportCast.SetTarget", Assembly.GetCallingAssembly()) : null;
        if (late == true) return false;
        var t = TravelNative.T;
        if (t == null || Id == 0) return false;
        Services.RequireTickThread("TeleportCast.SetTarget");
        if (late is not null) return false;
        var to = new WorldNative.Vec3 { X = target.X, Y = target.Y, Z = target.Z };
        if (t->CastSetTarget(Id, &to) != TravelNative.Ok) return false;
        lock (_lock) _now = _now with { Target = target };
        return true;
    }

    /// <summary>Stops the travel: the player is not moved. The character plays the action to its end and stays, and the
    /// cast is <see cref="TeleportCastState.Canceled"/> then. False when it is over already.</summary>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public unsafe bool Cancel()
    {
        var late = ModContext.LateNow ? ModContext.LateFromMod("TeleportCast.Cancel", Assembly.GetCallingAssembly()) : null;
        if (late == true) return false;
        var t = TravelNative.T;
        if (t == null || Id == 0) return false;
        Services.RequireTickThread("TeleportCast.Cancel");
        return late is null && t->CastCancel(Id) == TravelNative.Ok;
    }

    private unsafe Snapshot Read()
    {
        lock (_lock)
        {
            var t = TravelNative.T;
            if (Over(_now.State) || t == null || Id == 0) return _now;
            TravelNative.CastRecord r = new() { Size = (uint)sizeof(TravelNative.CastRecord) };
            if (t->CastRead(Id, &r) == TravelNative.Ok) Apply(r);
            return _now;
        }
    }

    // What the native side says of it now. A cast that is over stays as it ended.
    internal void Apply(in TravelNative.CastRecord r)
    {
        lock (_lock)
        {
            if (Over(_now.State)) return;
            var state = (TeleportCastState)r.State;
            WorldPosition? target = (r.Flags & TravelNative.CastHasTarget) != 0
                ? new WorldPosition(r.Target.X, r.Target.Y, r.Target.Z)
                : _now.Target;
            _now = new Snapshot(state, (TeleportCastEnd)r.End, (TravelRefusals)r.Refusal, target,
                new WorldPosition(r.From.X, r.From.Y, r.From.Z));
            if (Over(state)) _done.TrySetResult(this);
        }
    }

    // Its mod unloads: nothing of that mod may wait on it any longer.
    internal void Drop() => _done.TrySetCanceled();

    /// <summary>A one-line description: who travels, where it is, and why it ended.</summary>
    public override string ToString()
    {
        var s = Read();
        return $"{(FromGame ? "travel" : "cast")} of {Player}: {s.State}" +
               (s.End == TeleportCastEnd.None ? "" : $" ({s.End}{(Reason.Length > 0 ? ": " + Reason : "")})") +
               (s.Target is { } to ? $" to {to}" : "");
    }
}

/// <summary>A player's travel action changed: it started, reached its landing, arrived or was canceled. Every one comes
/// through here, the game's own from the map and the altars too. At <see cref="TeleportCastState.Landing"/> a handler can
/// still send it elsewhere (<see cref="TeleportCast.SetTarget"/>) or stop it (<see cref="TeleportCast.Cancel"/>). Tick
/// thread. Since 1.0.</summary>
public sealed class TeleportCastEvent : KilnEvent, IEntityEvent
{
    static TeleportCastEvent() => TeleportCasts.EnsureProducer();

    internal TeleportCastEvent(TeleportCast cast, TeleportCastState state)
    {
        Cast = cast;
        State = state;
    }

    /// <summary>The travel action.</summary>
    public TeleportCast Cast { get; }

    /// <summary>What this event reports (<see cref="TeleportCast.State"/> is where it is now).</summary>
    public TeleportCastState State { get; }

    /// <summary>The player who travels.</summary>
    public EntityId Player => Cast.Player;

    /// <summary>True when <paramref name="entity"/> is <see cref="Player"/>.</summary>
    public bool Involves(EntityId entity) => !entity.IsNone && entity == Player;

    /// <inheritdoc/>
    public override string ToString() => $"player {Player} travel {State}" +
        (State == TeleportCastState.Canceled ? $" ({Cast.End})" : "");
}

public static partial class Teleport
{
    /// <summary>True when <see cref="Cast"/> and <see cref="TeleportCastEvent"/> work on this game build. Since 1.0.</summary>
    public static bool CanCast => (TravelNative.Parts & TravelNative.CastPart) != 0;

    /// <summary>Makes <paramref name="player"/> do the game's own travel action toward <paramref name="target"/>: the
    /// character casts for a few seconds as after picking a place on the map, can be interrupted as then, and arrives. A
    /// player without Kiln sees it too. The returned cast reports how it goes; one that could not be asked for is
    /// <see cref="TeleportCastState.Canceled"/> already, with <see cref="TeleportCast.Reason"/>. Since 1.0.</summary>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static TeleportCast Cast(EntityId player, WorldPosition target, TeleportCastOptions? options = null)
    {
        if (!ModContext.TryCallerOrRetired("Teleport.Cast", Assembly.GetCallingAssembly(), out var mod))
            return TeleportCast.NotStarted(player, target, TeleportCastEnd.Refused, TeleportCasts.Unloaded);
        return TeleportCasts.Start(player, target, options ?? TeleportCastOptions.Default, mod);
    }

    /// <summary>The travel action <paramref name="player"/> runs now, or null. The game's own travels are known only
    /// while a <see cref="TeleportCastEvent"/> handler is subscribed. Since 1.0.</summary>
    [TickThreadOnly]
    public static TeleportCast? CurrentCast(EntityId player)
    {
        Services.RequireTickThread("Teleport.CurrentCast");
        return TeleportCasts.Current(player);
    }
}

// The managed side of the casts: one native watcher for everybody, and one object per running cast.
internal static unsafe class TeleportCasts
{
    internal const string Unloaded = "the calling mod has unloaded";

    private static readonly object Gate = new();
    private static readonly Dictionary<ulong, TeleportCast> Live = new();
    private static readonly Dictionary<ModContext, HashSet<ulong>> ByMod = new(ReferenceEqualityComparer.Instance);
    private static object? _backend;
    private static ulong _owner;
    private static bool _watching;
    private static int _producer;

    internal static void EnsureProducer()
    {
        if (Interlocked.Exchange(ref _producer, 1) != 0) return;
        EventProducers.Register(typeof(TeleportCastEvent), TravelNative.CastCapability);
        Events.SubscriptionTypeAdded += static type =>
        {
            if (type != typeof(TeleportCastEvent)) return;
            if (Backend.Current.IsTickThread && SliceGuard.Depth == 0)
            {
                Watch();
                return;
            }
            IDisposable? once = null;
            once = ServiceTick.Add("kiln.world casts", (in TickInfo _) =>
            {
                Watch();
                once?.Dispose();
            });
        };
    }

    // Another process's casts and watcher are gone (a test's next harness).
    private static void FollowBackend()
    {
        if (ReferenceEquals(_backend, Backend.Current)) return;
        _backend = Backend.Current;
        _owner = 0;
        _watching = false;
        Live.Clear();
        ByMod.Clear();
    }

    // Tick thread. The hooks go in with the first watcher.
    private static void Watch()
    {
        var t = TravelNative.T;
        if (t == null) return;
        lock (Gate)
        {
            FollowBackend();
            if (_watching) return;
            if (_owner == 0) _owner = Backend.Current.OwnerCreate("kiln.world.casts");
            if (_owner != 0) _watching = t->CastWatch(_owner, &OnCast, null) == TravelNative.Ok;
        }
    }

    internal static TeleportCast Start(EntityId player, WorldPosition target, TeleportCastOptions o, ModContext? mod)
    {
        TeleportCast No(string reason, TeleportCastEnd end = TeleportCastEnd.Refused) =>
            TeleportCast.NotStarted(player, target, end, reason);
        var t = TravelNative.T;
        if (t == null || (t->Parts() & TravelNative.CastPart) == 0)
            return No("travel actions don't work on this game build or in this Kiln (world.travel_casts)");
        Services.RequireTickThread("Teleport.Cast");
        if (player.IsNone) return No("no player");
        var waitMs = o.WaitForGround ? Teleport.GroundWaitMs(o.GroundWait, "options") : 0;
        if (ModContext.LateCall("Teleport.Cast", mod)) return No(Unloaded);
        if (o.WaitForGround && !Teleport.CanWaitForGround) return No(Teleport.NoGroundWait);
        Watch();
        TravelNative.CastRequest req = new()
        {
            Size = (uint)sizeof(TravelNative.CastRequest),
            Flags = (o.Replace ? TravelNative.CastReplace : 0) | (o.RespectTravelRules ? TravelNative.CastRespectRules : 0) |
                    (o.FindGround ? TravelNative.CastFindGround : 0) | (o.YawDegrees.HasValue ? TravelNative.CastFaceYaw : 0) |
                    (o.WaitForGround ? TravelNative.CastWaitForGround : 0) |
                    (o.WaitForGround && o.OnGroundTimeout == TeleportGroundTimeout.Land ? TravelNative.CastLandAnyway : 0),
            Player = player.Value,
            YawDeg = (float)(o.YawDegrees ?? 0),
            Target = new WorldNative.Vec3 { X = target.X, Y = target.Y, Z = target.Z },
            WaitMs = waitMs,
        };
        ulong id = 0;
        // the mod's, so it goes at its unload, also from its own await
        var rc = t->Cast(mod?.Owner is { } own && own != 0 ? own : Services.CallerOwner, &req, &id);
        if (rc != TravelNative.Ok)
            return id != 0
                ? No("the player already travels (TeleportCastOptions.Replace takes it over)", TeleportCastEnd.Busy)
                : rc != WorldNative.InvalidArgument ? No(WorldNative.Describe(rc))
                : Mounted(t, player) ? No("the player sits on a creature", TeleportCastEnd.Mounted)
                : No("the target is no place in the world (x and z -1000 to 12000, y -1000 to 5000), or an option is not a number");
        var cast = new TeleportCast(id, player, fromGame: false, TeleportCastState.Waiting, target);
        lock (Gate)
        {
            FollowBackend();
            Live[id] = cast;
            if (mod is not null)
            {
                if (!ByMod.TryGetValue(mod, out var set) && mod.TryOnRetiring(() => Retire(mod))) ByMod[mod] = set = [];
                set?.Add(id);
            }
        }
        return cast;
    }

    private static bool Mounted(TravelNative.Table* t, EntityId player)
    {
        TravelNative.Check c = new() { Size = (uint)sizeof(TravelNative.Check) };
        return t->Read != null && t->Read(player.Value, &c) == TravelNative.Ok && c.Mounted != 0;
    }

    internal static TeleportCast? Current(EntityId player)
    {
        var t = TravelNative.T;
        if (t == null || player.IsNone || (t->Parts() & TravelNative.CastPart) == 0) return null;
        TravelNative.CastRecord r = new() { Size = (uint)sizeof(TravelNative.CastRecord) };
        if (t->CastOf(player.Value, &r) != TravelNative.Ok) return null;
        TeleportCast? cast;
        lock (Gate)
        {
            FollowBackend();
            if (!Live.TryGetValue(r.Id, out cast))
            {
                cast = Make(r);
                if (_watching) Live[r.Id] = cast;
            }
        }
        cast.Apply(r);
        return cast;
    }

    private static TeleportCast Make(in TravelNative.CastRecord r) =>
        new(r.Id, new EntityId(r.Player), (r.Flags & TravelNative.CastFromGame) != 0, TeleportCastState.Waiting, null);

    // Tick thread, from the native watcher. A handler of the event acts on the cast within this call.
    internal static void Report(in TravelNative.CastRecord r)
    {
        var listening = Events.HasSubscribers<TeleportCastEvent>();
        var state = (TeleportCastState)r.State;
        var over = state is TeleportCastState.Arrived or TeleportCastState.Canceled;
        TeleportCast? cast;
        lock (Gate)
        {
            FollowBackend();
            if (!Live.TryGetValue(r.Id, out cast) && listening) cast = Make(r);
            if (cast is not null)
            {
                if (!over) Live[r.Id] = cast;
                else
                {
                    Live.Remove(r.Id);
                    foreach (var set in ByMod.Values) set.Remove(r.Id);
                }
            }
        }
        cast?.Apply(r);
        if (cast is not null && listening) Events.Post(new TeleportCastEvent(cast, state));
        if (listening) return;
        // nobody listens and no cast of a mod waits for its end: stop following the game's travels
        lock (Gate)
        {
            var t = TravelNative.T;
            if (_watching && Live.Count == 0 && t != null && t->CastWatch(_owner, null, null) == TravelNative.Ok) _watching = false;
        }
    }

    private static void Retire(ModContext mod)
    {
        List<TeleportCast> drop = [];
        lock (Gate)
        {
            if (!ByMod.Remove(mod, out var set)) return;
            foreach (var id in set)
                if (Live.Remove(id, out var cast)) drop.Add(cast);
        }
        foreach (var cast in drop) cast.Drop();  // the native side cancels its owner's casts itself
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnCast(TravelNative.CastRecord* r, void* user)
    {
        try
        {
            Report(*r);
        }
        catch
        {
            // never let an exception cross back into native code
        }
    }
}
