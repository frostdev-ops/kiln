// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace Kiln.Hooks.Tests;

/// <summary>Memory.PatchGroup over a fake kiln.hooks table: what each place passes to the service, what Set and State
/// answer, how a refusal's reason reaches the mod, and a core without patch groups. The writing itself is the native
/// service's (native/core/tests/hooks_v2_test.cpp, test_patch_groups).</summary>
[Collection("kiln.hooks state")]
public sealed unsafe class PatchGroupTests : IDisposable
{
    static HooksNative.GroupsTable* _table;

    record Place(nuint Address, byte[] Bytes, byte[]? Expected);

    static readonly List<(string Member, ulong Value)> Calls = [];
    static readonly List<Place> Places = [];
    static ulong _owner;
    static int _rc;
    static uint _state;
    static string _why = "";

    public PatchGroupTests()
    {
        if (_table == null) _table = (HooksNative.GroupsTable*)NativeMemory.AllocZeroed((nuint)sizeof(HooksNative.GroupsTable));
        var v1 = &_table->Owned.Modules.Checked.Typed.V1;
        v1->Patch = &Patch;
        v1->Unpatch = &Unpatch;
        v1->RevokeOwner = &RevokeOwner;
        _table->PatchGroup = &MakeGroup;
        _table->GroupSet = &GroupSet;
        _table->GroupState = &GroupState;
        _table->LastRefusal = &LastRefusal;
        Calls.Clear();
        Places.Clear();
        _rc = HooksNative.Ok;
        _state = (uint)PatchGroupState.Off;
        _why = "";
    }

    public void Dispose() => HooksNative.UseForTests(null);

    static void Install(uint size = HooksNative.GroupsSize)
    {
        *(uint*)_table = size;
        HooksNative.UseForTests(&_table->Owned.Modules.Checked.Typed.V1);
    }

    static ModContext Mod(ulong owner) => TestMods.Make("group-mod", advanced: true, owner);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int MakeGroup(ulong owner, HooksNative.PatchItemRaw* items, uint count, ulong* handle)
    {
        _owner = owner;
        for (var i = 0; i < count; i++)
        {
            var it = items[i];
            if (it.Size != (uint)sizeof(HooksNative.PatchItemRaw)) return HooksNative.InvalidArgument;
            Places.Add(new Place(it.Address, new ReadOnlySpan<byte>(it.Bytes, (int)it.N).ToArray(),
                it.Expected == null ? null : new ReadOnlySpan<byte>(it.Expected, (int)it.N).ToArray()));
        }
        if (_rc == HooksNative.Ok) *handle = 41;
        return _rc;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int GroupSet(ulong handle, uint on)
    {
        Calls.Add((on != 0 ? "on" : "off", handle));
        return _rc;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static uint GroupState(ulong handle) => _state;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int LastRefusal(byte* buf, nuint cap, nuint* len)
    {
        var text = Encoding.UTF8.GetBytes(_why);
        *len = (nuint)text.Length;
        if (buf == null || cap <= (nuint)text.Length) return HooksNative.BufferTooSmall;
        text.CopyTo(new Span<byte>(buf, (int)cap));
        buf[text.Length] = 0;
        return HooksNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int Patch(ulong owner, nuint address, void* bytes, nuint n, ulong* handle) => _rc;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int Unpatch(ulong handle) { Calls.Add(("unpatch", handle)); return HooksNative.Ok; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int RevokeOwner(ulong owner) { Calls.Add(("revoke_owner", owner)); return HooksNative.Ok; }

    [Fact]
    public void The_groups_table_is_appended_after_note_owned_and_raw_detour_ex()
    {
        Assert.Equal(40, sizeof(HooksNative.PatchItemRaw));
        Assert.Equal(HooksNative.GroupsSize, (uint)sizeof(HooksNative.GroupsTable));
        var t = default(HooksNative.GroupsTable);
        Assert.Equal(344, (int)((byte*)&t.NoteOwned - (byte*)&t));
        Assert.Equal(352, (int)((byte*)&t.RawDetourEx - (byte*)&t));
        Assert.Equal(360, (int)((byte*)&t.PatchGroup - (byte*)&t));
        Assert.Equal(368, (int)((byte*)&t.GroupSet - (byte*)&t));
        Assert.Equal(376, (int)((byte*)&t.GroupState - (byte*)&t));
        Assert.Equal(384, (int)((byte*)&t.LastRefusal - (byte*)&t));
    }

    [Fact]
    public void A_group_passes_every_place_and_its_owner_and_answers_where_it_stands()
    {
        Install();
        var mod = Mod(90);
        var bytes = new byte[] { 1, 2, 3 };
        var first = new PatchPlace(0x1000, bytes, [9, 9, 9]);
        bytes[0] = 7;  // the place holds a copy
        var group = TestMods.As(mod, () => Memory.PatchGroup(first, new PatchPlace(0x2000, [4])));

        Assert.Equal(90ul, _owner);
        Assert.Equal(2, Places.Count);
        Assert.Equal((nuint)0x1000, Places[0].Address);
        Assert.Equal(new byte[] { 1, 2, 3 }, Places[0].Bytes);
        Assert.Equal(new byte[] { 9, 9, 9 }, Places[0].Expected);
        Assert.Equal((nuint)0x2000, Places[1].Address);
        Assert.Equal(new byte[] { 4 }, Places[1].Bytes);
        Assert.Null(Places[1].Expected);
        Assert.Empty(Calls);  // made off: nothing is switched
        Assert.Equal(PatchGroupState.Off, group.State);

        _state = (uint)PatchGroupState.WaitingOn;
        Assert.Equal(PatchGroupState.WaitingOn, group.Set(true));
        _state = (uint)PatchGroupState.Off;
        Assert.Equal(PatchGroupState.Off, group.Set(false));
        Assert.Equal(new[] { ("on", 41ul), ("off", 41ul) }, Calls);
    }

    [Fact]
    public void A_refusal_carries_the_services_reason()
    {
        Install();
        var mod = Mod(91);
        _rc = HooksNative.Unavailable;
        _why = "rva 0x1234 is already in a patch group of other-mod";
        var made = Assert.Throws<InvalidOperationException>(() =>
            TestMods.As(mod, () => Memory.PatchGroup(new PatchPlace(0x1000, [1]))));
        Assert.Equal("Memory.PatchGroup: " + _why, made.Message);

        _why = "a patch group of other-mod holds some of the bytes at rva 0x1234";
        var patched = Assert.Throws<InvalidOperationException>(() => TestMods.As(mod, () => Memory.Patch(0x1000, 1)));
        Assert.EndsWith(_why, patched.Message);

        _why = "";  // a refusal with no reason from the service is said in words
        patched = Assert.Throws<InvalidOperationException>(() => TestMods.As(mod, () => Memory.Patch(0x1000, 1)));
        Assert.EndsWith(": unavailable", patched.Message);
    }

    [Fact]
    public void A_switch_the_service_refuses_throws_and_a_gone_group_says_removed()
    {
        Install();
        var group = TestMods.As(Mod(92), () => Memory.PatchGroup(new PatchPlace(0x1000, [1])));
        _rc = HooksNative.Unavailable;
        _why = "the memory is no longer what it was when the group was made";
        Assert.Equal("PatchGroup.Set: " + _why, Assert.Throws<InvalidOperationException>(() => group.Set(true)).Message);
        _rc = HooksNative.NotFound;
        Assert.Equal(PatchGroupState.Removed, group.Set(true));
    }

    [Fact]
    public void Remove_ends_the_group_once_and_it_stays_removed()
    {
        Install();
        var group = TestMods.As(Mod(93), () => Memory.PatchGroup(new PatchPlace(0x1000, [1])));
        _state = (uint)PatchGroupState.On;
        group.Remove();
        group.Dispose();
        Assert.Equal(new[] { ("unpatch", 41ul) }, Calls);
        Assert.Equal(PatchGroupState.Removed, group.State);
        Assert.Equal(PatchGroupState.Removed, group.Set(false));
        Assert.Single(Calls);
    }

    [Fact]
    public void The_mods_unload_revokes_its_owner()
    {
        Install();
        var mod = Mod(94);
        TestMods.As(mod, () => Memory.PatchGroup(new PatchPlace(0x1000, [1])));
        TestMods.Retire(mod);
        Assert.Contains(("revoke_owner", 94ul), Calls);
    }

    // A place may hold a jump into the mod's own code: that code must outlive the bytes.
    [Fact]
    public void The_unload_turns_the_groups_off_and_waits_while_a_thread_keeps_one_on()
    {
        Install();
        var mod = Mod(97);
        var group = TestMods.As(mod, () => Memory.PatchGroup(new PatchPlace(0x1000, [1])));
        _state = (uint)PatchGroupState.WaitingOff;
        Assert.Contains("1 patch group(s)", TestMods.BeginUnload(mod));
        Assert.Contains(("off", 41ul), Calls);
        Assert.Contains("kiln.hooks", TestMods.UnloadWaitsFor(mod));

        // nothing of the mod switches it on again behind the unload, and it makes no new one
        Calls.Clear();
        Assert.Contains("is unloading", Assert.Throws<InvalidOperationException>(() => group.Set(true)).Message);
        Assert.Contains("is unloading", Assert.Throws<InvalidOperationException>(() =>
            TestMods.As(mod, () => Memory.PatchGroup(new PatchPlace(0x2000, [1])))).Message);
        Assert.Empty(Calls);
        Assert.Single(Places);

        _state = (uint)PatchGroupState.Off;
        Assert.Null(TestMods.UnloadWaitsFor(mod));
        TestMods.Retire(mod);
        Assert.Contains(("revoke_owner", 97ul), Calls);
    }

    [Fact]
    public void The_unload_waits_for_a_removed_group_whose_bytes_are_still_on()
    {
        Install();
        var mod = Mod(98);
        var group = TestMods.As(mod, () => Memory.PatchGroup(new PatchPlace(0x1000, [1])));
        _state = (uint)PatchGroupState.WaitingOff;
        group.Remove();
        Assert.Equal(PatchGroupState.Removed, group.State);
        Assert.Contains("1 patch group(s)", TestMods.BeginUnload(mod));
        _state = (uint)PatchGroupState.Removed;
        Assert.Null(TestMods.UnloadWaitsFor(mod));

        // one that was put back at once is forgotten
        var other = Mod(99);
        group = TestMods.As(other, () => Memory.PatchGroup(new PatchPlace(0x1000, [1])));
        group.Remove();
        Calls.Clear();
        Assert.Null(TestMods.BeginUnload(other));
        Assert.Empty(Calls);
    }

    [Fact]
    public void A_core_without_patch_groups_refuses_by_name_and_still_patches()
    {
        Install(HooksNative.OwnedSize);
        var mod = Mod(95);
        var refused = Assert.Throws<KilnUnavailableException>(() =>
            TestMods.As(mod, () => Memory.PatchGroup(new PatchPlace(0x1000, [1]))));
        Assert.Contains("older than 1.0", refused.Message);
        Assert.Empty(Places);
        _rc = HooksNative.Unavailable;
        var patched = Assert.Throws<InvalidOperationException>(() => TestMods.As(mod, () => Memory.Patch(0x1000, 1)));
        Assert.EndsWith(": unavailable", patched.Message);  // last_refusal is past the older table's end
    }

    [Fact]
    public void Places_and_groups_that_cannot_be_are_refused_before_the_service()
    {
        Install();
        Assert.Throws<ArgumentException>(() => new PatchPlace(0x1000, []));
        Assert.Throws<ArgumentException>(() => new PatchPlace(0x1000, new byte[4097]));
        Assert.Throws<ArgumentException>(() => new PatchPlace(0x1000, [1, 2], [1]));
        Assert.Throws<ArgumentNullException>(() => new PatchPlace(0x1000, null!));
        var mod = Mod(96);
        Assert.Throws<ArgumentException>(() => TestMods.As(mod, () => Memory.PatchGroup()));
        Assert.Throws<ArgumentException>(() => TestMods.As(mod, () => Memory.PatchGroup(null!, null!)));
        var tooMany = Enumerable.Range(0, 65).Select(i => new PatchPlace((nuint)(0x1000 + i), [1])).ToArray();
        Assert.Throws<ArgumentException>(() => TestMods.As(mod, () => Memory.PatchGroup(tooMany)));
        Assert.Empty(Places);
    }
}
