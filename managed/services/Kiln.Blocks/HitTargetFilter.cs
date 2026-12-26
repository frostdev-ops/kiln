// SPDX-License-Identifier: MIT
// Hit and kill trigger target filtering (since 1.0): tells creatures and players apart from objects (chests, furniture,
// traps, nests, training dummies) using the game's per-entity Movement component, because isEnemy answers true for any
// entity without a faction and traps/dummies carry a Faction component without Movement.
//
// Inside WielderProgram (perks, weapons, wands, armour, talents), programs with TriggerTargets.Creatures or Objects call
// Kiln's synchronous native kiln.HasMovement(entity). Programs with TriggerTargets.All (the default) do not call it and
// emit identical bytecode to prior versions.
namespace Kiln;

internal static class HitTargetFilter
{
    /// <summary>The native's name; Kiln's own (owner 0), so no mod can answer its calls (natives_core.h kKilnOwnedNatives).</summary>
    internal const string NativeName = "kiln.HasMovement";
    internal static readonly uint NativeHash = RunNatives.Fnv(NativeName);

    internal static readonly NativeArg[] NativeArgs =
    [
        new("ecs.EntityId"),  // args[0] target (or attacker for onHitTaken)
    ];

    internal static readonly uint MovementHash = World.ComponentHash("Movement");

    private static readonly object OwnerGate = new();
    private static ulong _reader;
    private static long _readerBinding = -1;

    /// <summary>Tests: whether an entity has the game's <c>Movement</c> component.</summary>
    internal static Func<EntityId, bool> HasMovementOf { get; set; } = ReadHasMovement;

    /// <summary>The native's handler (runs on the game's Impact job thread). Returns 1 if the entity is a creature or
    /// player (has <c>Movement</c>), 0 otherwise.</summary>
    internal static byte Call(ref NativeCall call)
    {
        var id = call.GetU32(0);
        return id != 0 && HasMovementOf(new EntityId(id)) ? (byte)1 : (byte)0;
    }

    internal static bool ReadHasMovement(EntityId entity)
    {
        if (entity.IsNone) return false;
        if (entity.IsPlayer) return true;
        try
        {
            var owner = EnsureReader();
            if (owner == 0) return false;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var opened = WorldConcurrent.OpenForService(owner, entity);
                if (opened.Status is ReadStatus.Unreadable or ReadStatus.Changed) continue;
                if (!opened.IsOk) return false;
                var has = WorldConcurrent.HasForService(owner, opened.Value, MovementHash);
                if (has is ReadStatus.Unreadable or ReadStatus.Stale or ReadStatus.Changed) continue;
                return has == ReadStatus.Ok;
            }
            return false;
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or KilnUnavailableException)
        {
            return false;
        }
    }

    private static ulong EnsureReader()
    {
        var binding = Capabilities.CurrentBinding.Epoch;
        var current = Volatile.Read(ref _reader);
        if (current != 0 && Volatile.Read(ref _readerBinding) == binding) return current;
        lock (OwnerGate)
        {
            if (_reader != 0 && _readerBinding == binding) return _reader;
            _reader = Backend.Current.OwnerCreate("kiln.blocks.targets");
            _readerBinding = binding;
            return _reader;
        }
    }

    // ---- native registration (server world tick thread, once a block asks) ----------------------------------------------

    /// <summary>Tests: false keeps the registration's service tick from starting when a test compiles a filtered trigger.</summary>
    internal static bool AutoStart = true;

    private static IDisposable? _tick;
    private static int _wanted, _registered;
    private static bool _warmed;

    internal static void Want()
    {
        if (!AutoStart || Interlocked.Exchange(ref _wanted, 1) != 0) return;
        _tick = BlocksBridge.AddTick("kiln blocks hit target filter", Tick);
    }

    internal static void Tick(ulong _)
    {
        if (!_warmed)
        {
            _warmed = true;
            Warm();
        }
        Register();
    }

    internal static void ResetTickForTest() => _warmed = false;

    private static readonly EntityId WarmTarget = new(0x7FFF_FFFE);

    internal static void Warm()
    {
        try
        {
            AbilitiesDispatch.Warm(Call, NativeArgs.Length);
            _ = HasMovementOf(WarmTarget);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
        }
    }

    private static void Register()
    {
        if (Volatile.Read(ref _registered) != 0 || !ServerWorldLinks.Here || !Capabilities.Is(AbilitiesCaps.NativesSync)) return;
        _registered = 1;
        try { _ = ImpactVariableLayout.Data.Get(); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException or NotSupportedException) { }
        try
        {
            if (!WorldConcurrent.IsAvailable)
                Backend.Current.Log(0, LogLevel.Warn, $"kiln.blocks: world.concurrent is off on this build: {NativeName} will treat non-player entities as objects");
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { }
        try
        {
            if (!Abilities.Natives.RegisterKiln(NativeName, Call, NativeArgs).Ok)
                Backend.Current.Log(0, LogLevel.Warn, $"kiln.blocks: {NativeName} was refused: hit and kill triggers with a target filter fail (their program stops)");
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"kiln.blocks: {NativeName} is not registered ({e.Message}): hit and kill triggers with a target filter fail (their program stops)");
        }
    }

    /// <summary>True where Kiln's synchronous natives are off (<c>abilities.natives.sync</c> unavailable, not merely pending):
    /// kiln.HasMovement cannot register there, so triggers compile unfiltered rather than faulting their program (0x1F). Tests set it.</summary>
    internal static Func<bool> NativesOff = static () =>
    {
        try { return Capabilities.Get(AbilitiesCaps.NativesSync).State == CapabilityState.Unavailable; }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { return false; }
    };

    private static int _withoutLogged;

    internal static void Without(string block)
    {
        if (Interlocked.Exchange(ref _withoutLogged, 1) != 0) return;
        try
        {
            Backend.Current.Log(0, LogLevel.Warn, $"kiln.blocks: {AbilitiesCaps.NativesSync} is off on this game build ({Capabilities.Why(AbilitiesCaps.NativesSync)}): " +
                $"hit/kill trigger target filters cannot run, triggers match all targets as before (first: {block})");
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { }
    }
}
