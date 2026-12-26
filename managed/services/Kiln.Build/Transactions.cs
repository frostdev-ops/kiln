// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>An explicit group of Build calls (cells, shapes, props and pastes) recorded as one edit. Pass
/// <see cref="Options"/> to each call, or set its Transaction option. Dispose commits even a partially executed scope;
/// this is not an automatic rollback on exception: <see cref="Rollback"/> takes the group back, when you ask (since 1.0).
/// Since 0.2.0-dev.32.16.</summary>
public sealed class BuildTransaction : IDisposable
{
    private readonly JournalEntry _entry;
    private readonly string _caller;
    // The mod whose unload closes it: the one that opened it, also from an await that had no mod on its thread.
    private readonly ModContext? _mod;
    private readonly long _session = Lifecycle.ServerSession;
    private bool _closed, _sealed;
    // What a late call gets (Kiln 1.0, services/README.md "Late calls"): no edit joins it, no member of it throws.
    private readonly bool _inert;
    internal bool IsInert => _inert;
    private readonly bool _jobOwned;
    private int _pendingWater;
    private bool _retiring;
    // A Rollback is running or waiting for its turn: no edit joins and Commit refuses; a Dispose or an unload that comes
    // meanwhile keeps what it leaves once it ends.
    private bool _rollingBack, _disposed;
    internal bool IsOpen => !_closed;
    // The server world it was written in is gone: its cells and entity ids mean nothing in the next one.
    private bool WorldEnded => Lifecycle.ServerSession != _session;
    internal bool PendingWater => _pendingWater != 0;
    internal IDisposable HoldWater()
    {
        _pendingWater++;
        return new WaterLease(this);
    }
    private sealed class WaterLease(BuildTransaction transaction) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (--transaction._pendingWater == 0 && transaction._retiring) transaction.CloseIfLive();
        }
    }
    internal BuildTransaction(BuildOptions options, ModContext? mod, bool jobOwned = false)
    {
        Check(options);
        _caller = Build.Caller;
        _jobOwned = jobOwned;
        _mod = mod;
        _entry = new(BuildEditKind.Transaction, Journal.OwnerOf(options)) { Label = options.Label ?? "transaction" };
        Options = Joined(options);
        if (!jobOwned) _mod?.TryOnRetiring(Retire);
        JournalStates.Opened(this);
    }
    private BuildTransaction(BuildOptions options, bool jobOwned)
    {
        _inert = true;
        _jobOwned = jobOwned;
        _caller = Build.Caller;
        _entry = new(BuildEditKind.Transaction, Journal.OwnerOf(options)) { Label = options.Label ?? "transaction" };
        Options = Joined(options);
    }
    /// <summary>A late call's transaction: its <see cref="Options"/> make every Build call answer "canceled".</summary>
    internal static BuildTransaction Inert(BuildOptions? options, bool jobOwned = false) =>
        new(options ?? BuildOptions.Default, jobOwned);
    /// <summary>The checks the options of a new transaction must pass.</summary>
    internal static void Check(BuildOptions options)
    {
        if (options.Transaction is not null) throw new ArgumentException("a transaction cannot contain another transaction", nameof(options));
        if (!options.Journal) throw new ArgumentException("transactions require journaling", nameof(options));
    }
    private BuildOptions Joined(BuildOptions options) => new() { Actor = options.Actor, Flags = options.Flags, Label = options.Label,
        LoadTimeout = options.LoadTimeout, KeepFilledContainers = options.KeepFilledContainers, Loot = options.Loot,
        LootNode = options.LootNode, Transaction = this };
    /// <summary>Options carrying this transaction and the original actor, flags, label, timeout,
    /// <see cref="BuildOptions.KeepFilledContainers"/> (since 0.2.0-dev.32.18), <see cref="BuildOptions.Loot"/> and
    /// <see cref="BuildOptions.LootNode"/> (since 1.0). Set a scale on the call that places the prop.</summary>
    public BuildOptions Options { get; }
    /// <summary>The journal owner.</summary>
    public string Owner => _entry.Owner;
    /// <summary>Never-null label for a UI.</summary>
    public string DisplayName => _entry.Label;
    /// <summary>The journal id after commit (0 for an empty/uncommitted transaction).</summary>
    public long JournalId => _entry.Id;
    internal JournalEntry Entry => _entry;
    internal void Validate(BuildOptions options)
    {
        if (_inert) return;
        if (_closed) throw new InvalidOperationException("the build transaction has already committed or was rolled back");
        if (WorldEnded) throw new InvalidOperationException("the server world of the build transaction has ended");
        // (a rollback that stopped partway has its progress with the entry: a part added now would not be in it)
        if (_rollingBack || _entry.Reversal is not null)
            throw new InvalidOperationException("the build transaction is rolling back; no more edits can join it");
        CheckOwner(options);
    }
    private void CheckOwner(BuildOptions options)
    {
        if (_sealed) throw new InvalidOperationException("the build job is canceling or rolling back; no more edits can join it");
        if (_caller != Build.Caller || Journal.OwnerOf(options) != Owner)
            throw new InvalidOperationException("the build transaction belongs to another caller or actor");
        if (!options.Journal) throw new ArgumentException("a transaction requires Journal=true", nameof(options));
    }
    internal void Append(JournalEntry entry)
    {
        if (_inert) return;
        if (_closed) throw new InvalidOperationException("the build transaction has already committed");
        _entry.Append(entry);
    }
    /// <summary>Closes the group and records one history entry; idempotent. Tick thread. In a later server world (a game
    /// client that hosts one world after another) it records nothing and answers 0 (since 1.0).</summary>
    [TickThreadOnly]
    public long Commit()
    {
        if (_inert) return 0;
        Services.RequireTickThread("BuildTransaction.Commit");
        if (_closed) return JournalId;
        if (_jobOwned) throw new InvalidOperationException("the build job controls this transaction; await its Completed task instead");
        if (WorldEnded && !_rollingBack) { Abandon(); return 0; }
        if (PendingWater) throw new InvalidOperationException("await the transaction's water edits before committing it");
        if (_rollingBack) throw new InvalidOperationException("await the transaction's Rollback before committing it");
        CheckOwner(Options);
        return Close();
    }

    /// <summary>Takes back what the group has written so far and closes it: no history entry is made, so it also works with
    /// no history kept (<see cref="BuildHistoryDepth.Entries"/> 0). It takes back as an undo does
    /// (<see cref="Build.Undo(string?, TimeSpan?)"/>): at the job pace, in turn with undos and redos, cells, props, water
    /// and recorded state. What someone else changed since is left alone and counted in <see cref="UndoResult.CellsKept"/>
    /// and <see cref="UndoResult.Reason"/>. What could not be put back is said there too, and the group is closed all the
    /// same. It works after a write that failed partway. An empty group answers complete with nothing restored; one whose
    /// server world has ended answers not complete and writes nothing.
    /// <para><paramref name="options"/> ask protected zones and player bases first and can cancel, as
    /// <see cref="Build.UndoWith"/> does; null asks nothing. A run that is refused, canceled or fails leaves the group
    /// open with what is left of it: call Rollback again to go on, or <see cref="Commit"/> (or dispose) to keep the rest
    /// as one history entry. Once it has begun to write, no more edits join the group. Since 1.0.</para></summary>
    /// <param name="options">Zones, bases, cancellation and pace; null for none.</param>
    /// <param name="timeout">How long to wait for voxel tiles and water; 20 seconds when null.</param>
    /// <returns>What was taken back (<see cref="UndoResult.Id"/> 0); null for a late call of an unloaded mod.</returns>
    /// <remarks>Tick thread. The result's task finishes on a later tick when the group is large; do not block on it.</remarks>
    /// <exception cref="InvalidOperationException">The group has committed, is rolling back already, belongs to a build job
    /// (cancel the job) or has a water edit still running (await it first).</exception>
    [TickThreadOnly, RequiresCapability("build.transactions"), MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public Task<UndoResult?> Rollback(BuildHistoryOptions? options = null, TimeSpan? timeout = null)
    {
        if (_inert || !ModContext.TryCallerOrRetired("BuildTransaction.Rollback", Assembly.GetCallingAssembly(), out var caller))
            return Task.FromResult<UndoResult?>(null);
        Services.RequireTickThread("BuildTransaction.Rollback");
        var gate = options is null ? null : new HistoryGate(options);
        gate?.CheckArguments();
        if (ModContext.LateCall("BuildTransaction.Rollback", caller)) return Task.FromResult<UndoResult?>(null);  // the retired instance
        if (_jobOwned) throw new InvalidOperationException("the build job controls this transaction; cancel the job instead");
        if (_closed) throw new InvalidOperationException("the build transaction has already committed; undo it with Build.UndoEntry(JournalId)");
        if (_rollingBack) throw new InvalidOperationException("the build transaction is already rolling back");
        if (WorldEnded)
        {
            Abandon();
            return Task.FromResult<UndoResult?>(new UndoResult(0, _entry.Label, 0, 0, 0, 0, false)
                { Reason = "the server world the group was written in has ended" });
        }
        if (PendingWater) throw new InvalidOperationException("await the transaction's water edits before rolling it back");
        CheckOwner(Options);
        if (_entry.HasContent) return Build.RollBack(this, timeout, caller, gate);
        Abandon();
        return Task.FromResult<UndoResult?>(new UndoResult(0, _entry.Label, 0, 0, 0, 0, true));
    }

    internal void RollbackStarted() => _rollingBack = true;
    // The rollback took everything it can: the group is over, and nothing of it goes into history.
    internal void RolledBack() => Abandon();
    internal void RollbackEnded()
    {
        _rollingBack = false;
        // A run that ended before it wrote anything left nothing to go on with: the group takes parts as before.
        if (!_closed && _entry.Reversal?.Partial() is null) _entry.Reversal = null;
        if (!_closed && (_disposed || _retiring) && !PendingWater) CloseIfLive();
    }
    private long Close()
    {
        _closed = true;
        JournalStates.Closed(this);
        if (_mod is not null) _mod.Retiring -= Retire;
        return _entry.HasContent ? Journal.Commit(_entry, _entry.Label) : 0;
    }
    private void CloseIfLive()
    {
        if (Lifecycle.ServerSession == _session && Lifecycle.Phase is not (ServerPhase.Stopping or ServerPhase.Idle))
            Close();
        else Abandon();
    }
    private void Retire()
    {
        if (_closed) return;
        _retiring = true; _sealed = true;
        if (!PendingWater && !_rollingBack) CloseIfLive();
    }
    internal void Seal() => _sealed = true;
    internal long FinishJob(bool retain)
    {
        if (_closed) return JournalId;
        if (retain) return Close();
        Abandon();
        return 0;
    }
    internal void Abandon()
    {
        _closed = true;
        JournalStates.Closed(this);
        if (_mod is not null) _mod.Retiring -= Retire;
    }
    /// <summary>Commits the group. Tick thread. While a <see cref="Rollback"/> still runs it does not commit at once: what
    /// the rollback leaves, if anything, is committed when it ends.</summary>
    [TickThreadOnly]
    public void Dispose()
    {
        if (_rollingBack) { _disposed = true; return; }
        Commit();
    }
}

public static partial class Build
{
    /// <summary>Whether the managed transaction/redo API is present (kiln.build must also support the underlying edits).
    /// Since 0.2.0-dev.32.16.</summary>
    [AnyThread]
    [CapabilityGuard("build.transactions")]
    public static bool TransactionsAvailable { get { Rows.Ensure(); return Available; } }
    /// <summary>Opens an explicit transaction. Existing calls with no Transaction option remain independent edits.
    /// Since 0.2.0-dev.32.16.</summary>
    /// <remarks>A late call (the calling mod has unloaded: its thread, timer or an await that resumed after the unload) opens
    /// nothing: every Build call made with the returned transaction's options answers "canceled". Since 1.0.</remarks>
    [TickThreadOnly, RequiresCapability("build.transactions"), MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static BuildTransaction BeginTransaction(BuildOptions? options = null)
    {
        if (!ModContext.TryCallerOrRetired("Build.BeginTransaction", Assembly.GetCallingAssembly(), out var mod))
            return BuildTransaction.Inert(options);
        Ensure("Build.BeginTransaction");
        var o = options ?? BuildOptions.Default;
        BuildTransaction.Check(o);
        if (ModContext.LateCall("Build.BeginTransaction", mod)) return BuildTransaction.Inert(o);  // the retired instance
        return new(o, mod);
    }
}
