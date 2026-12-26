// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>Player actions that Kiln can hold independently when their game gates are qualified.</summary>
[Flags]
public enum PlayerActions : uint
{
    /// <summary>No actions.</summary>
    None = 0,

    /// <summary>Stick movement, jump and movement speed inputs.</summary>
    Movement = 1,

    /// <summary>Glider deployment. An already deployed glider follows ordinary game rules unless cut.</summary>
    Glider = 2,

    /// <summary>The player's dodge input.</summary>
    Dodge = 4,

    /// <summary>The player's building actions.</summary>
    Building = 8,

    /// <summary>Melee swings, unarmed attacks, tool swings, bow draw and shot, and weapon special abilities.</summary>
    Attack = 16,

    /// <summary>Staff and wand casts.</summary>
    Cast = 32,

    /// <summary>Blocking and parrying.</summary>
    Block = 64,

    /// <summary>Using consumable items (food, drink, potions, bandages, scrolls) from hotbar, quick-use or inventory.</summary>
    UseItem = 128,

    /// <summary>All player actions Kiln can hold.</summary>
    All = Movement | Glider | Dodge | Building | Attack | Cast | Block | UseItem,
}

/// <summary>What a player action hold does when the player is already running one of the held actions.</summary>
public enum PlayerActionHoldInProgress
{
    /// <summary>Let an already-running action finish on its own; block any new start. The default.</summary>
    LetFinish = 0,

    /// <summary>Cancel an already-running held action right away (leaving hit reactions, death and respawn intact).</summary>
    Cut = 1,
}

/// <summary>Options for <see cref="Player.HoldActionsWith"/>.</summary>
public sealed record PlayerActionHoldOptions
{
    /// <summary>What to do when a held action is already running at acquisition. Default: <see cref="PlayerActionHoldInProgress.LetFinish"/>.</summary>
    public PlayerActionHoldInProgress InProgress { get; init; } = PlayerActionHoldInProgress.LetFinish;
}

/// <summary>The action gates available to a player and the actions held by any mod.</summary>
/// <param name="Available">The requested actions with a qualified hold gate for this connection.</param>
/// <param name="Held">The aggregate of actions currently held for this connection by any mod.</param>
/// <param name="Reason">Why a requested gate is unavailable, or an empty string when every requested gate is available.</param>
public readonly record struct PlayerActionHoldAvailability(PlayerActions Available, PlayerActions Held, string Reason);

/// <summary>A hold owned by the mod that acquired it. It ends when released, when the player leaves or when the mod unloads.</summary>
public sealed class PlayerActionHold : IDisposable
{
    private readonly ulong _owner;
    private long _handle;

    internal PlayerActionHold(ulong owner, ulong handle, PlayerActions actions, PlayerActionHoldInProgress inProgress)
    {
        _owner = owner;
        _handle = unchecked((long)handle);
        Actions = actions;
        InProgress = inProgress;
    }

    /// <summary>The actions this handle holds.</summary>
    public PlayerActions Actions { get; }

    /// <summary>Whether this handle lets already-running held actions finish or cuts them right away.</summary>
    public PlayerActionHoldInProgress InProgress { get; }

    /// <summary>Whether this live hold is installed on the local game or confirmed by its current joined client.</summary>
    /// <remarks>Check in server Pre or Post. A newly acquired remote hold can take time to install. Server-enforced
    /// actions (<see cref="PlayerActions.Attack"/>, <see cref="PlayerActions.Cast"/>, <see cref="PlayerActions.Block"/>,
    /// <see cref="PlayerActions.UseItem"/>) on a client that does not advertise them are active on the server immediately.</remarks>
    [ServerOnly]
    [TickThreadOnly]
    public bool IsInstalled
    {
        get
        {
            var handle = unchecked((ulong)Interlocked.Read(ref _handle));
            return handle != 0 && PlayerActionHoldsNative.IsInstalled(_owner, handle);
        }
    }

    /// <summary>Releases this hold once. Other mods' holds stay in effect.</summary>
    [AnyThread]
    public unsafe void Dispose()
    {
        var handle = unchecked((ulong)Interlocked.Exchange(ref _handle, 0));
        if (handle == 0) return;
        var table = PlayerActionHoldsNative.Table;
        if (table != null) table->Release(_owner, handle);
    }
}

public sealed partial record Player
{
    /// <summary>Checks the requested actions for this connection in server Pre or Post.</summary>
    /// <param name="actions">One or more actions.</param>
    /// <returns>The supported subset, the aggregate of active holds, and the reason if a requested gate is unavailable.</returns>
    [ServerOnly]
    [TickThreadOnly]
    public PlayerActionHoldAvailability GetActionHoldAvailability(PlayerActions actions)
    {
        PlayerActionHoldsNative.CheckActions(actions);
        return PlayerActionHoldsNative.Status(this, actions);
    }

    /// <summary>Holds all requested actions before the game consumes them, letting already-running actions finish.
    /// The player's raw input remains readable. Call from this mod's server Pre or Post. Dispose the handle to release
    /// this mod's hold.</summary>
    /// <exception cref="KilnUnavailableException">Any requested gate is unavailable for this player.</exception>
    /// <exception cref="InvalidOperationException">Called outside a mod's server tick, or this player has left.</exception>
    [ServerOnly]
    [TickThreadOnly]
    public PlayerActionHold HoldActions(PlayerActions actions)
    {
        PlayerActionHoldsNative.CheckActions(actions);
        var owner = PlayerActionHoldsNative.RunningOwner();
        return PlayerActionHoldsNative.Acquire(this, actions, owner, PlayerActionHoldInProgress.LetFinish);
    }

    /// <summary>Holds all requested actions with options controlling already-running actions (<see cref="PlayerActionHoldInProgress.LetFinish"/>
    /// or <see cref="PlayerActionHoldInProgress.Cut"/>). The player's raw input remains readable. Call from this mod's server
    /// Pre or Post. Dispose the handle to release this mod's hold.</summary>
    /// <param name="actions">One or more actions to hold.</param>
    /// <param name="options">Hold options. Null uses the default (<see cref="PlayerActionHoldInProgress.LetFinish"/>).</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="actions"/> has no named action or an unknown bit, or
    /// <see cref="PlayerActionHoldOptions.InProgress"/> is not a defined <see cref="PlayerActionHoldInProgress"/> value.</exception>
    /// <exception cref="KilnUnavailableException">Any requested gate (or the cut gate when <see cref="PlayerActionHoldInProgress.Cut"/>
    /// is chosen) is unavailable for this player.</exception>
    /// <exception cref="InvalidOperationException">Called outside a mod's server tick, or this player has left.</exception>
    [ServerOnly]
    [TickThreadOnly]
    public PlayerActionHold HoldActionsWith(PlayerActions actions, PlayerActionHoldOptions? options = null)
    {
        PlayerActionHoldsNative.CheckActions(actions);
        var inProgress = options?.InProgress ?? PlayerActionHoldInProgress.LetFinish;
        if (!Enum.IsDefined(inProgress))
            throw new ArgumentOutOfRangeException(nameof(options), inProgress, "Choose LetFinish or Cut for InProgress.");
        var owner = PlayerActionHoldsNative.RunningOwner();
        return PlayerActionHoldsNative.Acquire(this, actions, owner, inProgress);
    }
}

internal static unsafe class PlayerActionHoldsNative
{
    internal const string Service = "kiln.player_action_holds";
    private const PlayerActions All = PlayerActions.All;
    private const uint FlagNone = 0, FlagCutRunning = 1;
    private const int Ok = 0, NotFound = 2, Unavailable = 3, WrongThread = 4, Full = 5, Revoked = 6;
    private static readonly ConcurrentDictionary<string, ulong> ServiceOwners = new(StringComparer.Ordinal);

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeStatus
    {
        public uint Size;
        public PlayerActions Available, Held;
        public uint Reserved;
        public fixed byte Reason[160];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeTable
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<uint, ulong, PlayerActions, NativeStatus*, int> Status;
        public delegate* unmanaged[Cdecl]<ulong, uint, ulong, PlayerActions, ulong*, int> Acquire;
        public delegate* unmanaged[Cdecl]<ulong, ulong, int> Release;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct InstalledTable
    {
        public NativeTable Base;
        public delegate* unmanaged[Cdecl]<ulong, ulong, uint*, int> IsInstalled;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AcquireExTable
    {
        public InstalledTable Base;
        public delegate* unmanaged[Cdecl]<ulong, uint, ulong, PlayerActions, uint, ulong*, int> AcquireEx;
    }

    // For unit tests without a game: replaces the native service lookup.
    private static nint _override;
    internal static void UseTable(NativeTable* table) => Volatile.Write(ref _override, (nint)table);

    private static NativeTable* RawTable
    {
        get
        {
            var ov = Volatile.Read(ref _override);
            if (ov != 0) return (NativeTable*)ov;
            return Services.Get<NativeTable>(Service, 1);
        }
    }

    internal static bool IsInstalled(ulong owner, ulong handle)
    {
        var raw = RawTable;
        if (raw == null || raw->Header.Size < (uint)sizeof(InstalledTable)) return false;
        var table = (InstalledTable*)raw;
        if (table->IsInstalled == null) return false;
        uint installed;
        var code = table->IsInstalled(owner, handle, &installed);
        if (code == WrongThread) throw WrongThreadException();
        return code == Ok && installed != 0;
    }

    internal static NativeTable* Table
    {
        get
        {
            var t = RawTable;
            return t != null && t->Header.Size >= (uint)sizeof(NativeTable) &&
                   t->Status != null && t->Acquire != null && t->Release != null ? t : null;
        }
    }

    internal static void CheckActions(PlayerActions actions)
    {
        if (actions == PlayerActions.None || (actions & ~All) != 0)
            throw new ArgumentOutOfRangeException(nameof(actions), actions, "Choose one or more named player actions.");
    }

    internal static PlayerActionHoldAvailability Status(Player player, PlayerActions actions)
    {
        var table = Table;
        if (table == null) return new(0, 0, "The player action hold service is unavailable.");
        var status = new NativeStatus { Size = (uint)sizeof(NativeStatus) };
        var rc = table->Status(player.Entity.Value, PlayerIdentity.StampOf(player), actions, &status);
        return rc switch
        {
            Ok => new(status.Available, status.Held, Marshal.PtrToStringUTF8((nint)status.Reason) ?? ""),
            NotFound => new(0, 0, "That player session has ended."),
            WrongThread => throw WrongThreadException(),
            _ => new(0, 0, $"The game could not check action hold availability ({rc})."),
        };
    }

    internal static PlayerActionHold Acquire(Player player, PlayerActions actions, ulong owner,
                                             PlayerActionHoldInProgress inProgress)
    {
        var table = Table;
        if (table == null) throw ServiceCaps.Unavailable(Service, "The player action hold service is unavailable.");
        var flags = inProgress == PlayerActionHoldInProgress.Cut ? FlagCutRunning : FlagNone;
        ulong handle = 0;
        int rc;
        if (table->Header.Size >= (uint)sizeof(AcquireExTable) && ((AcquireExTable*)table)->AcquireEx != null)
        {
            rc = ((AcquireExTable*)table)->AcquireEx(owner, player.Entity.Value, PlayerIdentity.StampOf(player),
                actions, flags, &handle);
        }
        else if (inProgress == PlayerActionHoldInProgress.Cut)
        {
            throw ServiceCaps.Unavailable(Service,
                "Cutting an already-running action requires a newer kiln-players native library.");
        }
        else
        {
            rc = table->Acquire(owner, player.Entity.Value, PlayerIdentity.StampOf(player), actions, &handle);
        }
        return rc switch
        {
            Ok when handle != 0 => new(owner, handle, actions, inProgress),
            NotFound => throw new InvalidOperationException("That player session has ended."),
            Unavailable => throw ServiceCaps.Unavailable(Service, UnavailableReason(player, actions, inProgress)),
            WrongThread => throw WrongThreadException(),
            Full => throw new InvalidOperationException("The server has reached the active player action hold limit."),
            Revoked => throw new InvalidOperationException("The mod that requested the hold has unloaded."),
            _ => throw new InvalidOperationException($"Could not acquire the player action hold ({rc})."),
        };
    }

    internal static ulong RunningOwner() =>
        ModContext.CurrentMod?.Owner ?? throw new InvalidOperationException("Action holds require a running mod.");

    // Internal entry point for Kiln's own services (such as Kiln.Blocks' StatusControl.Stun on players).
    internal static PlayerActionHold AcquireForService(string ownerName, Player player, PlayerActions actions,
                                                       PlayerActionHoldInProgress inProgress)
    {
        CheckActions(actions);
        // The core makes an owner from its name alone, so the mod on the thread does not matter here.
        var owner = ServiceOwners.GetOrAdd(ownerName, static name => Backend.Current.OwnerCreate(name));
        if (owner == 0) throw ServiceCaps.Unavailable(Service, "Could not create a Kiln owner for player action holds.");
        return Acquire(player, actions, owner, inProgress);
    }

    private static string UnavailableReason(Player player, PlayerActions actions, PlayerActionHoldInProgress inProgress)
    {
        var st = Status(player, actions);
        if (!string.IsNullOrEmpty(st.Reason)) return st.Reason;
        if (inProgress == PlayerActionHoldInProgress.Cut)
            return "Cutting an already-running action requires qualified cancel gates on this build.";
        return "A requested action hold gate is unavailable for this player.";
    }

    private static InvalidOperationException WrongThreadException() =>
        new("Player action holds must be checked and acquired in server Pre or Post.");
}
