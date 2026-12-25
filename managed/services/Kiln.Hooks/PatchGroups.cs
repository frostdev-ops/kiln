// SPDX-License-Identifier: MIT
// Patch groups: several code patches switched together, all or none (kiln_hooks.h patch_group, group_set, group_state).
// Kiln stops the other threads for the write and tries a place a thread stands in again by itself; this side only asks.
namespace Kiln;

/// <summary>One place of a <see cref="Kiln.PatchGroup"/>: the bytes an address holds while the group is on. Since 1.0.</summary>
public sealed class PatchPlace
{
    /// <summary>A place at <paramref name="address"/> that holds <paramref name="bytes"/> while the group is on; off, it
    /// holds what was there when the group was made. With <paramref name="expected"/> (as long as
    /// <paramref name="bytes"/>), the group is refused unless exactly those bytes are there when it is made. Both arrays
    /// are copied. Since 1.0.</summary>
    /// <exception cref="ArgumentException"><paramref name="bytes"/> is empty or longer than 4096, or
    /// <paramref name="expected"/> has another length.</exception>
    public PatchPlace(nuint address, byte[] bytes, byte[]? expected = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length is 0 or > 4096) throw new ArgumentException("a place takes 1 to 4096 bytes", nameof(bytes));
        if (expected != null && expected.Length != bytes.Length)
            throw new ArgumentException("expected must be as long as bytes", nameof(expected));
        Address = address;
        Bytes = (byte[])bytes.Clone();
        Expected = expected == null ? default(ReadOnlyMemory<byte>?) : (byte[])expected.Clone();
    }

    /// <summary>Where the bytes go. Since 1.0.</summary>
    public nuint Address { get; }

    /// <summary>The bytes the place holds while the group is on. Since 1.0.</summary>
    public ReadOnlyMemory<byte> Bytes { get; }

    /// <summary>The bytes that must be there when the group is made, or null when the group takes what it finds. Since
    /// 1.0.</summary>
    public ReadOnlyMemory<byte>? Expected { get; }
}

/// <summary>Where a <see cref="Kiln.PatchGroup"/> stands. Since 1.0.</summary>
public enum PatchGroupState
{
    /// <summary>Removed, by <see cref="Kiln.PatchGroup.Remove"/> or because its mod unloaded. The game's own bytes are
    /// back, or are put back as soon as no thread stands in a place. Since 1.0.</summary>
    Removed = 0,

    /// <summary>Every place holds the game's own bytes. Since 1.0.</summary>
    Off = 1,

    /// <summary>Every place holds the group's bytes. Since 1.0.</summary>
    On = 2,

    /// <summary>Switched on, but a thread stands in one of the places: nothing is written yet. Kiln tries again by itself.
    /// It ends as <see cref="Off"/> when the memory has changed meanwhile. Since 1.0.</summary>
    WaitingOn = 3,

    /// <summary>Switched off, but a thread stands in one of the places: every place is still patched. Kiln tries again by
    /// itself. Since 1.0.</summary>
    WaitingOff = 4,
}

/// <summary>Several code patches switched together: every place gets its new bytes, or none does. Made by
/// <see cref="Memory.PatchGroup"/>, off until <see cref="Set"/> switches it on. Kiln stops the game's other threads for
/// the write, so a mod stops none itself; that stops the game for a moment, so switch it for a key or a setting, not every
/// frame. Any thread may use it. Kiln removes it when the mod unloads, and the mod's code stays loaded until the game's own
/// bytes are back. Since 1.0.</summary>
[RequiresCapability(HooksCaps.Service)]
public sealed unsafe class PatchGroup : IDisposable
{
    private ulong _native;
    private readonly ModContext _mod;
    private readonly HooksGate.ModHooks _tracker;

    internal PatchGroup(ulong native, ModContext mod, HooksGate.ModHooks tracker)
    {
        _native = native;
        _mod = mod;
        _tracker = tracker;
    }

    /// <summary>Where the group stands now. <see cref="PatchGroupState.WaitingOn"/> and
    /// <see cref="PatchGroupState.WaitingOff"/> turn into On and Off by themselves. Since 1.0.</summary>
    public PatchGroupState State
    {
        get
        {
            var handle = Volatile.Read(ref _native);
            var t = HooksNative.Groups;
            return handle == 0 || t == null ? PatchGroupState.Removed : (PatchGroupState)t->GroupState(handle);
        }
    }

    /// <summary>Switches the group on or off and returns where it stands: <see cref="PatchGroupState.On"/> or
    /// <see cref="PatchGroupState.Off"/> when it was written at once; <see cref="PatchGroupState.WaitingOn"/> or
    /// <see cref="PatchGroupState.WaitingOff"/> when a thread stands in one of the places (nothing is half written; read
    /// <see cref="State"/> later); <see cref="PatchGroupState.Removed"/> when the group is gone (nothing is written).
    /// The call never waits for the thread. Since 1.0.</summary>
    /// <exception cref="InvalidOperationException">Switching on was refused: the memory is no longer what it was when the
    /// group was made, a place cannot be written, or the mod is unloading. The group stays off.</exception>
    public PatchGroupState Set(bool on)
    {
        if (!on) return Switch(false);
        lock (HooksGate.Lifecycle)  // not between the unload turning the group off and the mod's code going
        {
            if (_mod.Alive && _mod.Unloading) throw HooksGate.Unloading("PatchGroup.Set", _mod);
            return Switch(true);
        }
    }

    private PatchGroupState Switch(bool on)
    {
        var handle = Volatile.Read(ref _native);
        var t = HooksNative.Groups;
        if (handle == 0 || t == null) return PatchGroupState.Removed;
        var rc = t->GroupSet(handle, on ? 1u : 0u);
        if (rc == HooksNative.NotFound) return PatchGroupState.Removed;
        if (rc != HooksNative.Ok)
            throw new InvalidOperationException($"PatchGroup.Set: {HooksNative.Refusal(t, rc)}");
        return State;
    }

    /// <summary>Ends the group and frees its places. The game's own bytes are put back at once, or, when a thread stands in
    /// a place, as soon as it has left (the call does not wait; the places stay taken until then). Calling it again does
    /// nothing. Since 1.0.</summary>
    public void Remove()
    {
        var handle = Interlocked.Exchange(ref _native, 0);
        var t = HooksNative.T;
        if (handle == 0 || t == null) return;
        t->Unpatch(handle);
        _tracker.GroupRemoved(HooksNative.Groups, handle);
    }

    /// <summary>Ends the group, like <see cref="Remove"/>. Since 1.0.</summary>
    public void Dispose() => Remove();
}
